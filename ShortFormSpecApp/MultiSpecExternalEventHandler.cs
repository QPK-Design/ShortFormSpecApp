using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace ShortFormSpecApp
{
    /// <summary>
    /// MULTI-SPEC handler (SINGLE-style line-based columns, across many DOCX).
    ///
    /// Behavior:
    /// - Reads each DOCX via DocxSpecParser.Parse(...)
    /// - Treats the end of each DOCX as the end of a "spec section"
    /// - Inserts 3 blank rows between specs
    /// - Uses the SAME line-based column breaking logic as the single handler:
    ///     * maxLines = floor(PageHeight / linePitch)
    ///     * linePitch uses TextNoteType TEXT_SIZE * 1.2
    ///     * columns advance by (wrapWidth + 1/4")
    /// - Uses PageWidthFt to compute how many columns fit in one "page region"
    /// - When columns exceed columns-per-page:
    ///     * X resets back to left margin
    ///     * Y moves down by (PageHeight + 1") to represent a new sheet region
    /// </summary>
    public class MultiSpecExternalEventHandler : IExternalEventHandler
    {
        public ElementId TargetSheetId { get; set; } = ElementId.InvalidElementId;

        // Wrap width in feet (Revit internal)
        public double WrapWidthFt { get; set; } = 2.5;

        // Page height in feet (Revit internal)
        public double PageHeightFt { get; set; } = 7.5;

        // Page width in feet (Revit internal) - used to compute columns-per-page
        public double PageWidthFt { get; set; } = 3.0; // default 36" = 3'-0"

        // Files to import
        public IList<string> BatchWordPaths { get; set; } = new List<string>();

        // Layout tuning
        public double LeftMarginFt { get; set; } = 0.5;
        public double TopMarginFt { get; set; } = 0.5;

        // Gap between columns horizontally (1/4")
        public double ColumnGapFt { get; set; } = 0.25 / 12.0;

        // Gap between "pages" vertically (1")
        public double PageGapFt { get; set; } = 1.0 / 12.0;

        public void Execute(UIApplication app)
        {
            try
            {
                var uidoc = app.ActiveUIDocument;
                var doc = uidoc?.Document;
                if (doc == null) return;

                if (TargetSheetId == ElementId.InvalidElementId)
                {
                    TaskDialog.Show("Multiple Spec", "No sheet selected.");
                    return;
                }

                var sheet = doc.GetElement(TargetSheetId) as ViewSheet;
                if (sheet == null)
                {
                    TaskDialog.Show("Multiple Spec", "Selected sheet could not be found.");
                    return;
                }

                var paths = (BatchWordPaths ?? new List<string>())
                    .Where(p => !string.IsNullOrWhiteSpace(p) && File.Exists(p))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                if (paths.Count == 0)
                {
                    TaskDialog.Show("Multiple Spec", "No valid DOCX files found.");
                    return;
                }

                using (Transaction t = new Transaction(doc, "Place Multiple Specs (Columns)"))
                {
                    t.Start();

                    ElementId textTypeId = doc.GetDefaultElementTypeId(ElementTypeGroup.TextNoteType);
                    if (textTypeId == ElementId.InvalidElementId)
                        throw new InvalidOperationException("No TextNoteType found in project.");

                    var opts = new TextNoteOptions(textTypeId)
                    {
                        HorizontalAlignment = HorizontalTextAlignment.Left
                    };

                    double wrapWidth = WrapWidthFt > 0 ? WrapWidthFt : 2.5;
                    double pageHeight = PageHeightFt > 0 ? PageHeightFt : 7.5;
                    double pageWidth = PageWidthFt > 0 ? PageWidthFt : 3.0;

                    // Build one combined paragraph list across all DOCX,
                    // with 3 blank rows between specs.
                    var allParas = new List<string>();
                    var allMeta = new List<ParaMeta>();

                    foreach (var path in paths)
                    {
                        ParsedSpec parsed;
                        try { parsed = DocxSpecParser.Parse(path); }
                        catch { continue; }

                        if (parsed == null || string.IsNullOrWhiteSpace(parsed.Text) || parsed.Paragraphs == null || parsed.Paragraphs.Count == 0)
                            continue;

                        // Extract paragraph text segments exactly like single handler
                        var paraTexts = parsed.Paragraphs
                            .Select(p =>
                                (p.Length > 0 &&
                                 p.Start >= 0 &&
                                 p.Start + p.Length <= parsed.Text.Length)
                                    ? parsed.Text.Substring(p.Start, p.Length)
                                    : "")
                            .ToList();

                        // Append these paragraphs
                        for (int i = 0; i < paraTexts.Count; i++)
                        {
                            allParas.Add(paraTexts[i] ?? "");
                            allMeta.Add(new ParaMeta
                            {
                                IndentLevel = parsed.Paragraphs[i].IndentLevel,
                                Style = parsed.Paragraphs[i].Style
                            });
                        }

                        // Add 3 blank rows between specs
                        // (these are true blank paragraphs)
                        for (int k = 0; k < 3; k++)
                        {
                            allParas.Add("");
                            allMeta.Add(new ParaMeta
                            {
                                IndentLevel = 0,
                                Style = 0   // default / non-heading
                            });
                        }
                    }

                    if (allParas.Count == 0)
                    {
                        TaskDialog.Show("Multiple Spec", "No readable text found in DOCX files.");
                        t.RollBack();
                        return;
                    }

                    // --- SINGLE-style line-based column breaking ---
                    double wrapWidthIn = wrapWidth * 12.0;
                    double pageHeightIn = pageHeight * 12.0;

                    double textSizeIn = GetTextSizeInches(doc, textTypeId);
                    double linePitchIn = textSizeIn * 1.2;
                    int maxLines = Math.Max(1, (int)Math.Floor(pageHeightIn / linePitchIn));

                    // Columns per page region (floor(pageWidth / (wrapWidth + 1/4")))
                    double colPitchFt = wrapWidth + ColumnGapFt;
                    int colsPerPage = Math.Max(1, (int)Math.Floor(pageWidth / colPitchFt));

                    int paraIndex = 0;

                    int pageIndex = 0;      // which "sheet region" down the sheet
                    int colOnPage = 0;      // which column within the current page region

                    // Origin for current page region (Y decreases to go "down")
                    XYZ pageOrigin = new XYZ(LeftMarginFt, TopMarginFt - pageIndex * (pageHeight + PageGapFt), 0);

                    while (paraIndex < allParas.Count)
                    {
                        int start = paraIndex;

                        while (paraIndex < allParas.Count)
                        {
                            string candidateText =
                                string.Join("\r", allParas.Skip(start).Take(paraIndex - start + 1))
                                      .Trim('\r', '\n');

                            int estLines = EstimateWrappedLines(candidateText, wrapWidthIn);

                            if (estLines > maxLines && paraIndex > start)
                                break;

                            if (estLines > maxLines && paraIndex == start)
                            {
                                // one paragraph too tall by estimate, still place it to prevent infinite loops
                                paraIndex++;
                                break;
                            }

                            paraIndex++;
                        }

                        int count = paraIndex - start;
                        if (count < 1) count = 1;

                        // If we’ve filled the page width in columns, start a new "sheet region"
                        if (colOnPage >= colsPerPage)
                        {
                            pageIndex++;
                            colOnPage = 0;
                            pageOrigin = new XYZ(LeftMarginFt, TopMarginFt - pageIndex * (pageHeight + PageGapFt), 0);
                        }

                        // Column insertion point in this page region
                        XYZ colPoint = new XYZ(
                            pageOrigin.X + colOnPage * colPitchFt,
                            pageOrigin.Y,
                            0);

                        CreateFormattedNote(
                            doc, sheet, textTypeId, opts,
                            colPoint, wrapWidth,
                            allParas, allMeta, start, count);

                        colOnPage++;
                    }

                    // Clear batch after run
                    BatchWordPaths = new List<string>();

                    t.Commit();
                }
            }
            catch (Exception ex)
            {
                TaskDialog.Show("Multiple Spec - Error", ex.ToString());
            }
        }

        public string GetName() => "Multiple Spec External Event Handler (Column-Based)";

        // ---------------- NOTE CREATION + FORMATTING ----------------

        private static TextNote CreateFormattedNote(
            Document doc,
            ViewSheet sheet,
            ElementId textTypeId,
            TextNoteOptions opts,
            XYZ insertionPoint,
            double wrapWidth,
            List<string> paraTexts,
            List<ParaMeta> meta,
            int startParaIndex,
            int count)
        {
            string text = string.Join("\r", paraTexts.Skip(startParaIndex).Take(count))
                .Trim('\r', '\n');

            TextNote note = TextNote.Create(doc, sheet.Id, insertionPoint, wrapWidth, text, opts);

            ApplyFormattingSafely(note, meta, startParaIndex, count);

            return note;
        }

        private static void ApplyFormattingSafely(TextNote note, List<ParaMeta> meta, int startParaIndex, int count)
        {
            if (note == null || meta == null || meta.Count == 0)
                return;

            FormattedText ft = note.GetFormattedText();
            string full = ft.GetPlainText() ?? "";

            var ranges = GetParagraphRanges(full, includeEmpty: false);

            int localCount = Math.Min(count,
                Math.Min(meta.Count - startParaIndex, ranges.Count));

            const int MAX_REVT_INDENT_LEVEL = 7;

            for (int i = 0; i < localCount; i++)
            {
                var m = meta[startParaIndex + i];
                var range = ranges[i];

                int indent = Math.Max(0, m.IndentLevel);
                if (indent > MAX_REVT_INDENT_LEVEL)
                    indent = MAX_REVT_INDENT_LEVEL;

                try { ft.SetIndentLevel(range, indent); } catch { }

                if (m.Style == SpecStyle.SectionTitle ||
                    m.Style == SpecStyle.PartTitle ||
                    m.Style == SpecStyle.MajorHeading)
                {
                    try { ft.SetBoldStatus(range, true); } catch { }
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

            double textSizeFt = p.AsDouble();
            return textSizeFt * 12.0;
        }

        private static int EstimateWrappedLines(string text, double wrapWidthInches, double avgCharsPerInch = 10.0)
        {
            if (string.IsNullOrEmpty(text)) return 0;

            int charsPerLine = Math.Max(10, (int)Math.Floor(wrapWidthInches * avgCharsPerInch));
            int lines = 0;

            foreach (var para in text.Split('\r'))
            {
                var s = para ?? "";
                if (s.Length == 0)
                {
                    lines += 1;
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
                    int len = i - start;
                    if (includeEmpty || len > 0)
                        ranges.Add(new TextRange(start, len));

                    start = i + 1;
                }
            }

            return ranges;
        }

        private struct ParaMeta
        {
            public int IndentLevel;
            public SpecStyle Style;
        }
    }
}
