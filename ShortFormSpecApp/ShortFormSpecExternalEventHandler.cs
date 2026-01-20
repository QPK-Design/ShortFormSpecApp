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

                // 1) Read Word text
                string specText = ReadWordAsPlainText(WordPath);
                specText = Normalize(specText);

                // 2) Get the sheet
                var sheet = doc.GetElement(TargetSheetId) as ViewSheet;
                if (sheet == null)
                {
                    TaskDialog.Show("Short Form Spec", "Selected sheet could not be found.");
                    return;
                }

                // 3) Place on sheet
                using (Transaction t = new Transaction(doc, "Place Short Form Spec Text"))
                {
                    t.Start();

                    // Text type
                    ElementId textTypeId = doc.GetDefaultElementTypeId(ElementTypeGroup.TextNoteType);
                    if (textTypeId == ElementId.InvalidElementId)
                        throw new InvalidOperationException("No TextNoteType found in project.");

                    // Location + width (tweak later)
                    XYZ insertionPoint = new XYZ(0.5, 0.5, 0);  // feet
                    double wrapWidth = 2.5;                     // feet (~30") adjust to your titleblock

                    var opts = new TextNoteOptions(textTypeId)
                    {
                        HorizontalAlignment = HorizontalTextAlignment.Left
                    };

                    TextNote.Create(doc, sheet.Id, insertionPoint, wrapWidth, specText, opts);

                    t.Commit();
                }
            }
            catch (Exception ex)
            {
                TaskDialog.Show("Short Form Spec - Error", ex.ToString());
            }
        }

        public string GetName() => "Short Form Spec External Event Handler";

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
