using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using System;
using System.Collections.Generic;
using System.Linq;

namespace ShortFormSpecApp
{
    /// <summary>
    /// SINGLE-SPEC handler (line-based column breaks).
    /// - Reads DOCX via DocxSpecParser.Parse(WordPath)
    /// - Estimates how many wrapped lines fit within PageHeightFt based on the active TextNoteType TEXT_SIZE
    /// - Creates as many TextNotes (columns) as needed
    /// - Offsets each new column by (wrapWidth + 1/4")
    /// </summary>
    public class ShortFormSpecExternalEventHandler : IExternalEventHandler
    {
        public string WordPath { get; set; }
        public ElementId TargetSheetId { get; set; } = ElementId.InvalidElementId;

        // Wrap width in feet (Revit internal length)
        public double WrapWidthFt { get; set; } = 2.5;

        // Page height in feet (Revit internal length)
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
                if (parsed == null || string.IsNullOrWhiteSpace(parsed.Text) || parsed.Paragraphs == null || parsed.Paragraphs.Count == 0)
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

                    // 1/4" gap between columns
                    double colGapFt = 0.25 / 12.0;

                    // Build paragraph strings in the same order as parsed.Paragraphs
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

                        while (paraIndex < paraTexts.Count)
                        {
                            string candidateText =
                                string.Join("\r", paraTexts.Skip(start).Take(paraIndex - start + 1))
                                      .Trim('\r', '\n');

                            int estLines = EstimateWrappedLines(candidateText, wrapWidthIn);

                            if (estLines > maxLines && paraIndex > start)
                                break; // previous set fits best

                            if (estLines > maxLines && paraIndex == start)
                            {
                                // Even a single paragraph is "too tall" by estimate—still place it so we don't infinite-loop.
                                paraIndex++;
                                break;
                            }

                            paraIndex++;
                        }

                        int count = paraIndex - start;
                        if (count < 1) count = 1;

                        CreateFormattedNote(
                            doc, sheet, textTypeId, opts,
                            colPoint, wrapWidth,
                            paraTexts, parsed, start, count);

                        // Move to next column: width + 1/4"
                        colPoint = new XYZ(colPoint.X + wrapWidth + colGapFt, colPoint.Y, 0);
                    }

                    t.Commit();
                }
            }
            catch (Exception ex)
            {
                TaskDialog.Show("Short Form Spec – Error", ex.ToString());
            }
        }

        // ---------------- NOTE CREATION + FORMATTING ----------------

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
            // Build this column's text (\r = paragraph break in Revit text notes)
            string text = string.Join("\r", paraTexts.Skip(startParaIndex).Take(count))
                .Trim('\r', '\n');

            TextNote note = TextNote.Create(doc, sheet.Id, insertionPoint, wrapWidth, text, opts);

            ApplyFormattingSafely(note, parsed, startParaIndex, count);

            return note;
        }

        private static void ApplyFormattingSafely(TextNote note, ParsedSpec parsed, int startParaIndex, int count)
        {
            if (note == null || parsed?.Paragraphs == null || parsed.Paragraphs.Count == 0)
                return;

            FormattedText ft = note.GetFormattedText();
            string full = ft.GetPlainText() ?? "";

            // Paragraph ranges from Revit’s actual text
            var ranges = GetParagraphRanges(full, includeEmpty: false);

            int localCount = Math.Min(count,
                Math.Min(parsed.Paragraphs.Count - startParaIndex, ranges.Count));

            // Revit has a max indent level; clamp to avoid:
            // Autodesk.Revit.Exceptions.ArgumentException: This level is too large to set on a paragraph.
            const int MAX_REVT_INDENT_LEVEL = 7;

            for (int i = 0; i < localCount; i++)
            {
                var meta = parsed.Paragraphs[startParaIndex + i];
                var range = ranges[i];

                int indent = Math.Max(0, meta.IndentLevel);
                if (indent > MAX_REVT_INDENT_LEVEL)
                    indent = MAX_REVT_INDENT_LEVEL;

                try { ft.SetIndentLevel(range, indent); } catch { /* ignore */ }

                if (meta.Style == SpecStyle.SectionTitle ||
                    meta.Style == SpecStyle.PartTitle ||
                    meta.Style == SpecStyle.MajorHeading)
                {
                    try { ft.SetBoldStatus(range, true); } catch { /* ignore */ }
                }
            }

            note.SetFormattedText(ft);
        }

        // ---------------- LINE ESTIMATION HELPERS ----------------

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

        // ---------------- PARAGRAPH RANGE HELPERS ----------------

        private static List<TextRange> GetParagraphRanges(string full, bool includeEmpty = false)
        {
            var ranges = new List<TextRange>();
            if (full == null) return ranges;

            int start = 0;

            for (int i = 0; i <= full.Length; i++)
            {
                bool atEnd = (i == full.Length);
                bool atBreak = (!atEnd && full[i] == '\r');

                if (atEnd || atBreak)
                {
                    int len = i - start; // paragraph text length (excluding \r)
                    if (includeEmpty || len > 0)
                        ranges.Add(new TextRange(start, len));

                    start = i + 1; // skip the \r
                }
            }

            return ranges;
        }

        public string GetName() => "Short Form Spec External Event Handler (Single)";
    }
}
