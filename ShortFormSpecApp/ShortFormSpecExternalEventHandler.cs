using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using System;
using System.Runtime.InteropServices;
using Word = Microsoft.Office.Interop.Word;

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

                // 1) Read DOCX + build text + formatting spans
                // (Requires your DocxSpecParser + ParsedSpec + SpecStyle classes)
                ParsedSpec parsed = DocxSpecParser.Parse(WordPath);
                string specText = parsed.Text ?? string.Empty;

                if (string.IsNullOrWhiteSpace(specText))
                {
                    TaskDialog.Show("Short Form Spec", "The selected DOCX contained no readable text.");
                    return;
                }

                // 2) Get the sheet
                var sheet = doc.GetElement(TargetSheetId) as ViewSheet;
                if (sheet == null)
                {
                    TaskDialog.Show("Short Form Spec", "Selected sheet could not be found.");
                    return;
                }

                // 3) Place on sheet + apply formatting
                using (Transaction t = new Transaction(doc, "Place Short Form Spec Text"))
                {
                    t.Start();

                    // Text type
                    ElementId textTypeId = doc.GetDefaultElementTypeId(ElementTypeGroup.TextNoteType);
                    if (textTypeId == ElementId.InvalidElementId)
                        throw new InvalidOperationException("No TextNoteType found in project.");

                    // Location + width (tweak later)
                    XYZ insertionPoint = new XYZ(0.5, 0.5, 0);  // feet
                    double wrapWidth = WrapWidthFt > 0 ? WrapWidthFt : 2.5;

                    var opts = new TextNoteOptions(textTypeId)
                    {
                        HorizontalAlignment = HorizontalTextAlignment.Left
                    };

                    specText = (specText ?? "").Trim('\r', '\n');

                    TextNote note = TextNote.Create(doc, sheet.Id, insertionPoint, wrapWidth, specText, opts);

                    var ft0 = note.GetFormattedText();
                    var full0 = ft0.GetPlainText();

                    TaskDialog.Show("Debug",
                        $"StartsWithCRs={full0.TakeWhile(c => c == '\r').Count()}\n" +
                        $"AllParas={GetParagraphRanges(full0, true).Count}\n" +
                        $"NonEmptyParas={GetParagraphRanges(full0, false).Count}");



                    FormattedText ft = note.GetFormattedText();
                    string full = ft.GetPlainText();

                    // Build paragraph ranges from Revit’s actual text
                    var ranges = GetParagraphRanges(full);

                    // Now apply based on paragraph order
                    // IMPORTANT: parsed.Paragraphs must be in the same order as the paragraphs you appended.
                    int count = Math.Min(parsed.Paragraphs.Count, ranges.Count);

                    for (int idx = 0; idx < count; idx++)
                    {
                        var meta = parsed.Paragraphs[idx];
                        var range = ranges[idx];

                        // Indent only (per your current simplification)
                        ft.SetIndentLevel(range, Math.Max(0, meta.IndentLevel));



                        // If you want list type too (later), do it here:
                        // ft.SetListType(range, meta.ListType);

                        if (meta.Style == SpecStyle.SectionTitle ||
                            meta.Style == SpecStyle.PartTitle ||
                            meta.Style == SpecStyle.MajorHeading)
                        {
                            ft.SetBoldStatus(range, true);
                        }
                    }

                    note.SetFormattedText(ft);




                    t.Commit();
                }
            }
            catch (Exception ex)
            {
                TaskDialog.Show("Short Form Spec - Error", ex.ToString());
            }
        }


        public string GetName() => "Short Form Spec External Event Handler";

        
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
                    int len = i - start; // paragraph text length (excluding the \r)

                    if (includeEmpty || len > 0)
                        ranges.Add(new TextRange(start, len));

                    start = i + 1; // skip the \r
                }
            }

            return ranges;
        }

        // Put this INSIDE ShortFormSpecExternalEventHandler class (same level as Normalize/ReadWordAsPlainText)

        private static TextRange ParagraphRangeIncludingNewline(string fullText, int start, int lengthExcludingNewline)
        {
            if (start < 0) start = 0;
            if (start > fullText.Length) start = fullText.Length;

            int end = start + Math.Max(0, lengthExcludingNewline);
            if (end > fullText.Length) end = fullText.Length;

            // include newline if present
            if (end < fullText.Length && fullText[end] == '\n')
                end++;

            return new TextRange(start, Math.Max(0, end - start));
        }

        private static bool IsEmptyRange(TextRange r) => r == null || r.Length <= 0;


        private static string ReadWordAsPlainText(string path)
        {
            Word.Application wordApp = null;
            Word.Document wordDoc = null;

            try
            {
                wordApp = new Word.Application { Visible = false };
                object fileName = path;
                object readOnly = true;
                object missing = Type.Missing;

                wordDoc = wordApp.Documents.Open(
                    ref fileName,
                    ref missing,
                    ref readOnly,
                    ref missing,
                    ref missing,
                    ref missing,
                    ref missing,
                    ref missing,
                    ref missing,
                    ref missing,
                    ref missing,
                    ref missing,
                    ref missing,
                    ref missing,
                    ref missing,
                    ref missing
                );

                return wordDoc.Content.Text ?? "";
            }
            finally
            {
                if (wordDoc != null)
                {
                    try { wordDoc.Close(false); } catch { }
                    Marshal.FinalReleaseComObject(wordDoc);
                }

                if (wordApp != null)
                {
                    try { wordApp.Quit(false); } catch { }
                    Marshal.FinalReleaseComObject(wordApp);
                }
            }
        }

        private static string Normalize(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";

            // Word uses \r for paragraph breaks
            s = s.Replace("\r", "\n");

            // collapse excessive blank lines
            while (s.Contains("\n\n\n"))
                s = s.Replace("\n\n\n", "\n\n");

            return s.Trim();
        }
    }
}
