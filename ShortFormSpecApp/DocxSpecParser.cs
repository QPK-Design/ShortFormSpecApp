using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using WLevel = DocumentFormat.OpenXml.Wordprocessing.Level;

namespace ShortFormSpecApp
{
    /// <summary>
    /// One paragraph in the flattened ParsedSpec.Text, with metadata for Revit FormattedText.
    /// Start/Length refer to the paragraph text ONLY (excluding the trailing '\n' that Parse appends).
    /// </summary>
    public class ParsedParagraph
    {
        public int Start { get; set; }       // start index in ParsedSpec.Text
        public int Length { get; set; }      // length excluding newline
        public int IndentLevel { get; set; } // 0,1,2...
        public Autodesk.Revit.DB.ListType ListType { get; set; } = Autodesk.Revit.DB.ListType.None;
        public SpecStyle Style { get; set; } = SpecStyle.None; // for bold headers etc.
    }

    public class ParsedSpec
    {
        public string Text { get; set; } = "";
        public List<ParsedParagraph> Paragraphs { get; set; } = new();
    }

    public enum SpecStyle
    {
        None,
        SectionTitle,   // "SECTION 031000 - ..."
        PartTitle,      // "PART 1 - ..."
        MajorHeading    // "1.1 SUMMARY" etc. (heuristic)
    }

    public static class DocxSpecParser
    {
        public static ParsedSpec Parse(string path)
        {
            using var doc = WordprocessingDocument.Open(path, false);
            var main = doc.MainDocumentPart ?? throw new InvalidOperationException("DOCX missing MainDocumentPart.");
            var body = main.Document?.Body ?? throw new InvalidOperationException("DOCX missing Body.");

            var numInfo = NumberingResolver.TryCreate(main);

            var sb = new StringBuilder();
            var paragraphs = new List<ParsedParagraph>();

            foreach (var p in body.Elements<Paragraph>())
            {
                string raw = GetParagraphPlainText(p).TrimEnd();

                // Preserve blank lines
                if (string.IsNullOrWhiteSpace(raw))
                {
                    AppendLine(sb, "");
                    continue;
                }

                int startIdx = sb.Length;
                AppendLine(sb, raw);
                int len = raw.Length;

                int indentLevel = 0;
                Autodesk.Revit.DB.ListType revitListType = Autodesk.Revit.DB.ListType.None;

                // If Word paragraph is numbered/bulleted, map that to Revit list formatting.
                var np = p.ParagraphProperties?.NumberingProperties;
                if (numInfo != null && np?.NumberingId?.Val != null && np.NumberingLevelReference?.Val != null)
                {
                    int numId = (int)np.NumberingId.Val.Value;
                    int ilvl = (int)np.NumberingLevelReference.Val.Value;

                    indentLevel = ilvl;

                    // Word format at this level -> Revit list type
                    var fmt = numInfo.GetFormat(numId, ilvl);
                    revitListType = MapToRevitListType(fmt);
                }

                var style = ClassifyLine(raw);

                paragraphs.Add(new ParsedParagraph
                {
                    Start = startIdx,
                    Length = len,
                    IndentLevel = indentLevel,
                    ListType = revitListType,
                    Style = style
                });
            }

            return new ParsedSpec
            {
                Text = sb.ToString(),
                Paragraphs = paragraphs
            };
        }

        private static void AppendLine(StringBuilder sb, string line)
        {
            sb.Append(line);
            sb.Append('\n'); // Revit likes '\n'
        }

        private static string GetParagraphPlainText(Paragraph p)
        {
            // Simple text extraction (run-level bold/italic is ignored for now)
            return string.Concat(
                p.Descendants<DocumentFormat.OpenXml.Wordprocessing.Text>()
                 .Select(t => t.Text)
            );
        }

        private static SpecStyle ClassifyLine(string line)
        {
            string s = line.Trim();

            if (s.StartsWith("SECTION ", StringComparison.OrdinalIgnoreCase))
                return SpecStyle.SectionTitle;

            if (s.StartsWith("PART ", StringComparison.OrdinalIgnoreCase))
                return SpecStyle.PartTitle;

            // e.g. "1.1    SUMMARY" or "2.3   EXECUTION"
            // If line begins with a digit sequence containing a '.', treat as major heading (light heuristic)
            if (s.Length >= 3 && char.IsDigit(s[0]) && s.Contains('.'))
            {
                if (s.TakeWhile(c => char.IsDigit(c) || c == '.').Count() >= 3)
                    return SpecStyle.MajorHeading;
            }

            return SpecStyle.None;
        }

        private static Autodesk.Revit.DB.ListType MapToRevitListType(NumberFormatValues fmt)
        {
            // Revit supports: Bullet, ArabicNumbers, LowerCaseLetters, UpperCaseLetters
            // Map Word formats to those.
            if (fmt == NumberFormatValues.Bullet)
                return Autodesk.Revit.DB.ListType.Bullet;

            if (fmt == NumberFormatValues.UpperLetter)
                return Autodesk.Revit.DB.ListType.UpperCaseLetters;

            if (fmt == NumberFormatValues.LowerLetter)
                return Autodesk.Revit.DB.ListType.LowerCaseLetters;

            // Treat everything else as Arabic numbers (Decimal, Roman, etc.)
            return Autodesk.Revit.DB.ListType.ArabicNumbers;
        }
    }

    internal class NumberingResolver
    {
        private readonly Dictionary<int, AbstractNum> _abstractById = new();
        private readonly Dictionary<int, int> _numToAbstract = new();
        private readonly Dictionary<(int numId, int ilvl), int> _counters = new();

        private NumberingResolver() { }

        public static NumberingResolver? TryCreate(MainDocumentPart main)
        {
            var part = main.NumberingDefinitionsPart;
            var numbering = part?.Numbering;
            if (numbering == null) return null;

            var r = new NumberingResolver();

            // Abstract numbering definitions (templates)
            foreach (var abs in numbering.Elements<AbstractNum>())
            {
                var absId = abs.AbstractNumberId?.Value;
                if (absId.HasValue)
                    r._abstractById[absId.Value] = abs;
            }

            // Concrete numbering instances map NumId -> AbstractNumId
            foreach (var inst in numbering.Elements<NumberingInstance>())
            {
                var numId = inst.NumberID?.Value;           // concrete list instance id
                var absId = inst.AbstractNumId?.Val?.Value; // template id

                if (numId.HasValue && absId.HasValue)
                    r._numToAbstract[numId.Value] = absId.Value;
            }

            return r;
        }

        /// <summary>
        /// Returns the Word numbering format for a given list instance (numId) and level (ilvl).
        /// </summary>
        public NumberFormatValues GetFormat(int numId, int ilvl)
        {
            if (!_numToAbstract.TryGetValue(numId, out int absId)) return NumberFormatValues.Decimal;
            if (!_abstractById.TryGetValue(absId, out var abs)) return NumberFormatValues.Decimal;

            var lvl = abs.Elements<WLevel>().FirstOrDefault(l => l.LevelIndex != null && l.LevelIndex.Value == ilvl);
            if (lvl == null) return NumberFormatValues.Decimal;

            return lvl.NumberingFormat?.Val?.Value ?? NumberFormatValues.Decimal;
        }

        /// <summary>
        /// Optional: Renders a prefix like "A." or "1." etc from lvlText/format.
        /// Not used by the current "Revit list" approach, but kept for future outline numbering.
        /// </summary>
        public string GetPrefix(int numId, int ilvl)
        {
            if (!_numToAbstract.TryGetValue(numId, out int absId)) return "";
            if (!_abstractById.TryGetValue(absId, out var abs)) return "";

            var lvl = abs.Elements<WLevel>().FirstOrDefault(l => l.LevelIndex != null && l.LevelIndex.Value == ilvl);
            if (lvl == null) return "";

            var fmt = lvl.NumberingFormat?.Val?.Value ?? NumberFormatValues.Decimal;
            var lvlText = lvl.LevelText?.Val?.Value ?? "%1.";

            int next = NextCounter(numId, ilvl);

            string token = $"%{ilvl + 1}";
            string rendered = lvlText.Replace(token, FormatNumber(next, fmt));

            rendered = rendered.Replace("\t", "").Trim();
            return rendered;
        }

        private int NextCounter(int numId, int ilvl)
        {
            // Reset deeper levels when a higher level increments:
            var keysToReset = _counters.Keys.Where(k => k.numId == numId && k.ilvl > ilvl).ToList();
            foreach (var k in keysToReset) _counters.Remove(k);

            var key = (numId, ilvl);
            if (!_counters.TryGetValue(key, out int cur)) cur = 0;

            cur++;
            _counters[key] = cur;
            return cur;
        }

        private static string FormatNumber(int n, NumberFormatValues fmt)
        {
            // Some OpenXML SDK builds model NumberFormatValues in a way that breaks switch constants.
            // Use if/else instead (always works).
            if (fmt == NumberFormatValues.Decimal)
                return n.ToString();

            if (fmt == NumberFormatValues.UpperLetter)
                return ToAlpha(n, upper: true);

            if (fmt == NumberFormatValues.LowerLetter)
                return ToAlpha(n, upper: false);

            if (fmt == NumberFormatValues.UpperRoman)
                return ToRoman(n).ToUpperInvariant();

            if (fmt == NumberFormatValues.LowerRoman)
                return ToRoman(n).ToLowerInvariant();

            return n.ToString();
        }

        private static string ToAlpha(int n, bool upper)
        {
            // 1->A, 2->B ... 26->Z, 27->AA ...
            n = Math.Max(1, n);
            var sb = new StringBuilder();
            while (n > 0)
            {
                n--;
                sb.Insert(0, (char)('A' + (n % 26)));
                n /= 26;
            }

            var s = sb.ToString();
            return upper ? s : s.ToLowerInvariant();
        }

        private static string ToRoman(int n)
        {
            n = Math.Max(1, n);
            var map = new (int value, string sym)[]
            {
                (1000,"M"),(900,"CM"),(500,"D"),(400,"CD"),
                (100,"C"),(90,"XC"),(50,"L"),(40,"XL"),
                (10,"X"),(9,"IX"),(5,"V"),(4,"IV"),(1,"I")
            };

            var sb = new StringBuilder();
            foreach (var (value, sym) in map)
            {
                while (n >= value)
                {
                    sb.Append(sym);
                    n -= value;
                }
            }
            return sb.ToString();
        }
    }
}
