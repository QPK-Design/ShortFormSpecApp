using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace ShortFormSpecApp
{
    /// <summary>
    /// MULTI-SPEC handler only.
    /// Places one TextNote per spec (stacked vertically), and starts a new column if the next note would exceed PageHeightFt.
    /// Uses the same docx parsing + formatting behavior as single (indent/bold), but runs independently.
    /// </summary>
    public class MultiSpecExternalEventHandler : IExternalEventHandler
    {
        public ElementId TargetSheetId { get; set; } = ElementId.InvalidElementId;

        // Wrap width in feet (Revit internal)
        public double WrapWidthFt { get; set; } = 2.5;

        // Maximum column height (feet)
        public double PageHeightFt { get; set; } = 7.5;

        // Files to import
        public IList<string> BatchWordPaths { get; set; } = new List<string>();

        // Layout tuning
        public double LeftMarginFt { get; set; } = 0.5;
        public double TopMarginFt { get; set; } = 0.5;

        // Gap between notes vertically (1/4")
        public double VerticalGapFt { get; set; } = 0.25 / 12.0;

        // Gap between columns horizontally (1/4")
        public double ColumnGapFt { get; set; } = 0.25 / 12.0;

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

                using (Transaction t = new Transaction(doc, "Place Multiple Specs"))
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

                    // Column origin
                    double colX = LeftMarginFt;
                    double cursorYFromTop = 0.0; // how far down we are in current column

                    foreach (var path in paths)
                    {
                        ParsedSpec parsed = DocxSpecParser.Parse(path);
                        if (parsed == null || string.IsNullOrWhiteSpace(parsed.Text) || parsed.Paragraphs == null || parsed.Paragraphs.Count == 0)
                            continue;

                        // Build and place this spec at current column/cursor.
                        // If it doesn't fit, move to next column and try again.
                        bool placed = TryPlaceOneSpec(
                            doc, sheet, textTypeId, opts,
                            parsed,
                            colX,
                            cursorYFromTop,
                            wrapWidth,
                            pageHeight,
                            out double noteHeightFt);

                        if (!placed)
                        {
                            // Move to next column and reset to top
                            colX += wrapWidth + ColumnGapFt;
                            cursorYFromTop = 0.0;

                            // Try again in the new column
                            placed = TryPlaceOneSpec(
                                doc, sheet, textTypeId, opts,
                                parsed,
                                colX,
                                cursorYFromTop,
                                wrapWidth,
                                pageHeight,
                                out noteHeightFt);

                            // If it STILL can’t be placed, skip it (prevents infinite loops)
                            if (!placed)
                                continue;
                        }

                        // Advance down in current column
                        cursorYFromTop += noteHeightFt + VerticalGapFt;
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

        public string GetName() => "Multiple Spec External Event Handler";

        private bool TryPlaceOneSpec(
            Document doc,
            ViewSheet sheet,
            ElementId textTypeId,
            TextNoteOptions opts,
            ParsedSpec parsed,
            double colX,
            double cursorYFromTop,
            double wrapWidthFt,
            double pageHeightFt,
            out double noteHeightFt)
        {
            noteHeightFt = 0;

            // Build the full text (keep paragraph breaks the parser produced)
            string text = (parsed.Text ?? "").Trim('\r', '\n');
            if (string.IsNullOrWhiteSpace(text))
                return false;

            // Place point in sheet coords: (x, y)
            // We'll keep X increasing to the right, and Y increasing upward.
            // To "stack downward", we reduce the Y coordinate.
            // We'll interpret TopMarginFt as the top baseline.
            XYZ insert = new XYZ(colX, TopMarginFt - cursorYFromTop, 0);

            // Create note
            TextNote note = TextNote.Create(doc, sheet.Id, insert, wrapWidthFt, text, opts);

            // Apply formatting safely (indent clamp + bold headings)
            ApplyFormattingSafely(note, parsed);

            // Measure height
            BoundingBoxXYZ bb = note.get_BoundingBox(sheet);
            if (bb == null)
            {
                // If no bounding box, assume it fits.
                noteHeightFt = 0;
                return true;
            }

            noteHeightFt = bb.Max.Y - bb.Min.Y;

            // Check fit inside the column height.
            // We consider used height from top as cursorYFromTop, and new height adds noteHeightFt.
            bool fits = (cursorYFromTop + noteHeightFt) <= pageHeightFt;

            if (!fits)
            {
                // Delete this note because it doesn't fit here
                doc.Delete(note.Id);
                noteHeightFt = 0;
                return false;
            }

            return true;
        }

        private static void ApplyFormattingSafely(TextNote note, ParsedSpec parsed)
        {
            if (note == null || parsed?.Paragraphs == null || parsed.Paragraphs.Count == 0)
                return;

            FormattedText ft = note.GetFormattedText();
            string full = ft.GetPlainText() ?? "";

            // Revit paragraphs are \r separated
            var ranges = GetParagraphRanges(full);

            int count = Math.Min(parsed.Paragraphs.Count, ranges.Count);

            // Clamp indent so it never throws
            const int MAX_REVT_INDENT_LEVEL = 7;

            for (int idx = 0; idx < count; idx++)
            {
                var meta = parsed.Paragraphs[idx];
                var range = ranges[idx];

                int indent = Math.Max(0, meta.IndentLevel);
                if (indent > MAX_REVT_INDENT_LEVEL)
                    indent = MAX_REVT_INDENT_LEVEL;

                try { ft.SetIndentLevel(range, indent); } catch { }

                if (meta.Style == SpecStyle.SectionTitle ||
                    meta.Style == SpecStyle.PartTitle ||
                    meta.Style == SpecStyle.MajorHeading)
                {
                    try { ft.SetBoldStatus(range, true); } catch { }
                }
            }

            note.SetFormattedText(ft);
        }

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
    }
}
