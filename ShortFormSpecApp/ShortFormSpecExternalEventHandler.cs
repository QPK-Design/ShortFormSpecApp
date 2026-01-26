using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using System;
using System.Linq;
using System.Collections.Generic;

namespace ShortFormSpecApp
{
    public class ShortFormSpecExternalEventHandler : IExternalEventHandler
    {
        public string WordPath { get; set; }
        public ElementId TargetSheetId { get; set; } = ElementId.InvalidElementId;
        public double WrapWidthFt { get; set; } = 2.5;
        public double PageHeightFt { get; set; } = 7.5;

        public void Execute(UIApplication app)
        {
            try
            {
                var uidoc = app.ActiveUIDocument;
                var doc = uidoc?.Document;
                if (doc == null) return;

                if (TargetSheetId == ElementId.InvalidElementId)
                {
                    TaskDialog.Show("Short Form Spec", "No sheet selected.");
                    return;
                }

                if (string.IsNullOrWhiteSpace(WordPath))
                {
                    TaskDialog.Show("Short Form Spec", "No Word file selected.");
                    return;
                }

                ParsedSpec parsed = DocxSpecParser.Parse(WordPath);
                if (parsed == null || string.IsNullOrWhiteSpace(parsed.Text))
                {
                    TaskDialog.Show("Short Form Spec", "The selected DOCX contained no readable text.");
                    return;
                }

                var sheet = doc.GetElement(TargetSheetId) as ViewSheet;
                if (sheet == null)
                {
                    TaskDialog.Show("Short Form Spec", "Selected sheet could not be found.");
                    return;
                }

                using (Transaction t = new Transaction(doc, "Place Short Form Spec Text"))
                {
                    t.Start();

                    ElementId textTypeId = doc.GetDefaultElementTypeId(ElementTypeGroup.TextNoteType);
                    if (textTypeId == ElementId.InvalidElementId)
                        throw new InvalidOperationException("No TextNoteType found in project.");

                    var opts = new TextNoteOptions(textTypeId)
                    {
                        HorizontalAlignment = HorizontalTextAlignment.Left
                    };

                    // Placement + layout settings
                    XYZ basePoint = new XYZ(0.5, 0.5, 0);   // feet
                    double wrapWidth = WrapWidthFt > 0 ? WrapWidthFt : 2.5;
                    double pageHeight = PageHeightFt > 0 ? PageHeightFt : 7.5;
                    double colGapFt = 0.25 / 12.0;          // 1/4" gap

                    // Build paragraph strings
                    var paraTexts = parsed.Paragraphs
                        .Select(p =>
                            (p.Length > 0 &&
                             p.Start >= 0 &&
                             p.Start + p.Length <= parsed.Text.Length)
                                ? parsed.Text.Substring(p.Start, p.Length)
                                : "")
                        .ToList();

                    // --- LINE-BASED COLUMN BREAK LOGIC (replaces bounding-box fit) ---

                    double wrapWidthIn = wrapWidth * 12.0;
                    double pageHeightIn = pageHeight * 12.0;

                    // Read actual text size from TextNoteType (e.g. 3/32")
                    double textSizeIn = GetTextSizeInches(doc, textTypeId);

                    // Approximate line spacing (tunable)
                    double linePitchIn = textSizeIn * 1.2;

                    // Max lines that fit in the page height
                    int maxLines = Math.Max(1, (int)Math.Floor(pageHeightIn / linePitchIn));

                    int paraIndex = 0;
                    XYZ colPoint = basePoint;

                    while (paraIndex < paraTexts.Count)
                    {
                        int start = paraIndex;
                        int usedLines = 0;

                        while (paraIndex < paraTexts.Count)
                        {
                            string candidateText =
                                string.Join("\r", paraTexts.Skip(start).Take(paraIndex - start + 1))
                                      .Trim('\r', '\n');

                            int estLines = EstimateWrappedLines(candidateText, wrapWidthIn);

                            if (estLines > maxLines && paraIndex > start)
                                break;

                            if (estLines > maxLines && paraIndex == start)
                            {
                                // Single paragraph too tall — still place it
                                paraIndex++;
                                break;
                            }

                            usedLines = estLines;
                            paraIndex++;
                        }

                        int count = paraIndex - start;

                        CreateFormattedNote(
                            doc, sheet, textTypeId, opts,
                            colPoint, wrapWidth,
                            paraTexts, parsed, start, count);

                        // Move to next column: width + 1/4"
                        colPoint = new XYZ(
                            colPoint.X + wrapWidth + colGapFt,
                            colPoint.Y,
                            0);
                    }


                    t.Commit();
                }
            }
            catch (Exception ex)
            {
                TaskDialog.Show("Short Form Spec – Error", ex.ToString());
            }
        }

        // ---------------- COLUMN FIT LOGIC ----------------

        private static int FindMaxParagraphsThatFit(
            Document doc,
            ViewSheet sheet,
            ElementId textTypeId,
            TextNoteOptions opts,
            XYZ insertionPoint,
            double wrapWidth,
            double maxHeightFt,
            List<string> paraTexts,
            ParsedSpec parsed,
            int startParaIndex)
        {
            int remaining = paraTexts.Count - startParaIndex;
            if (remaining <= 0) return 0;

            if (Fits(doc, sheet, textTypeId, opts, insertionPoint,
                     wrapWidth, maxHeightFt,
                     paraTexts, parsed, startParaIndex, remaining))
                return remaining;

            int lo = 1, hi = remaining, best = 0;

            while (lo <= hi)
            {
                int mid = (lo + hi) / 2;
                if (Fits(doc, sheet, textTypeId, opts, insertionPoint,
                         wrapWidth, maxHeightFt,
                         paraTexts, parsed, startParaIndex, mid))
                {
                    best = mid;
                    lo = mid + 1;
                }
                else
                {
                    hi = mid - 1;
                }
            }

            return best;
        }

        private static bool Fits(
            Document doc,
            ViewSheet sheet,
            ElementId textTypeId,
            TextNoteOptions opts,
            XYZ insertionPoint,
            double wrapWidth,
            double maxHeightFt,
            List<string> paraTexts,
            ParsedSpec parsed,
            int startParaIndex,
            int count)
        {
            TextNote temp = null;
            try
            {
                temp = CreateFormattedNote(
                    doc, sheet, textTypeId, opts,
                    insertionPoint, wrapWidth,
                    paraTexts, parsed, startParaIndex, count);

                BoundingBoxXYZ bb = temp.get_BoundingBox(sheet);
                if (bb == null) return true;

                double height = bb.Max.Y - bb.Min.Y;
                return height <= maxHeightFt;
            }
            finally
            {
                if (temp != null)
                    doc.Delete(temp.Id);
            }
        }

        // ---------------- NOTE CREATION ----------------

        private static TextNote CreateFormattedNote(
            Document doc,
            ViewSheet sheet,
            ElementId textTypeId,
            TextNoteOptions opts,
            XYZ insertionPoint,
            double wrapWidth,
            List<string> paraTexts,
            ParsedSpec parsed,
            int startParaIndex,
            int count)
        {
            string text = string.Join(
                "\r",
                paraTexts.Skip(startParaIndex).Take(count))
                .Trim('\r', '\n');

            TextNote note = TextNote.Create(
                doc, sheet.Id,
                insertionPoint,
                wrapWidth,
                text,
                opts);

            FormattedText ft = note.GetFormattedText();
            string full = ft.GetPlainText();

            var ranges = GetParagraphRanges(full);
            int localCount = Math.Min(
                count,
                Math.Min(parsed.Paragraphs.Count - startParaIndex, ranges.Count));

            for (int i = 0; i < localCount; i++)
            {
                var meta = parsed.Paragraphs[startParaIndex + i];
                var range = ranges[i];

                ft.SetIndentLevel(range, Math.Max(0, meta.IndentLevel));

                if (meta.Style == SpecStyle.SectionTitle ||
                    meta.Style == SpecStyle.PartTitle ||
                    meta.Style == SpecStyle.MajorHeading)
                {
                    ft.SetBoldStatus(range, true);
                }
            }

            note.SetFormattedText(ft);
            return note;
        }

        private static double GetTextSizeInches(Document doc, ElementId textTypeId)
        {
            var tt = doc.GetElement(textTypeId) as TextNoteType;
            if (tt == null) return 0.09375; // fallback 3/32"

            var p = tt.get_Parameter(BuiltInParameter.TEXT_SIZE);
            if (p == null) return 0.09375;

            // TEXT_SIZE is stored in internal units (feet)
            double textSizeFt = p.AsDouble();
            return textSizeFt * 12.0;
        }

        private static int EstimateWrappedLines(string text, double wrapWidthInches, double avgCharsPerInch = 10.0)
        {
            // Simple approximation:
            // - split by paragraph breaks (\r)
            // - each paragraph consumes ceil(chars / charsPerLine)
            // avgCharsPerInch is a tunable heuristic for Arial-ish fonts
            if (string.IsNullOrEmpty(text)) return 0;

            int charsPerLine = Math.Max(10, (int)Math.Floor(wrapWidthInches * avgCharsPerInch));
            int lines = 0;

            foreach (var para in text.Split('\r'))
            {
                var s = para ?? "";
                if (s.Length == 0)
                {
                    lines += 1; // blank line still takes vertical space
                    continue;
                }

                lines += (int)Math.Ceiling((double)s.Length / charsPerLine);
            }

            return Math.Max(1, lines);
        }


        // ---------------- PARAGRAPH HELPERS ----------------

        private static List<TextRange> GetParagraphRanges(string full)
        {
            var ranges = new List<TextRange>();
            if (string.IsNullOrEmpty(full)) return ranges;

            int start = 0;

            for (int i = 0; i <= full.Length; i++)
            {
                bool atEnd = i == full.Length;
                bool atBreak = !atEnd && full[i] == '\r';

                if (atEnd || atBreak)
                {
                    int len = i - start;
                    if (len > 0)
                        ranges.Add(new TextRange(start, len));
                    start = i + 1;
                }
            }

            return ranges;
        }

        public string GetName() => "Short Form Spec External Event Handler";
    }
}
