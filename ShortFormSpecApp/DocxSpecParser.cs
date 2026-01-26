using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Autodesk.Revit.DB;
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
            var counters = new Dictionary<int, int>();

            foreach (var p in body.Descendants<Paragraph>())
            {
                // raw text EXACTLY as runs provide it (no Trim yet)
                string rawDebug = GetParagraphPlainText(p);

                var effPPr = GetEffectiveParagraphProperties(p, main);
                var numPr = effPPr?.NumberingProperties;
                var ind = effPPr?.Indentation;
                

                int? numIdVal = numPr?.NumberingId?.Val?.Value != null ? (int?)numPr.NumberingId.Val.Value : null;
                int? ilvlVal = numPr?.NumberingLevelReference?.Val?.Value != null ? (int?)numPr.NumberingLevelReference.Val.Value : null;


                var left = ind?.Left?.Value;
                var hanging = ind?.Hanging?.Value;
                var firstLine = ind?.FirstLine?.Value;

                System.Diagnostics.Debug.WriteLine(
                    $"P: '{rawDebug.Replace("\t", "\\t")}' | numId={numIdVal} ilvl={ilvlVal} left={left} hanging={hanging} first={firstLine}");

                // ADD RIGHT HERE: inspect what paragraph structure actually contains
                var runs = p.Descendants<Run>().ToList();
                var tabs = p.Descendants<TabChar>().Count();
                var numPropsExists = (numPr != null);
                var indentExists = (ind != null);

                System.Diagnostics.Debug.WriteLine(
                    $"   runs={runs.Count} tabs={tabs} hasNumPr={numPropsExists} hasIndent={indentExists}");


                // now trim ONLY trailing whitespace for stored text
                string raw = rawDebug.TrimEnd();

                // blank line handling
                if (string.IsNullOrWhiteSpace(raw))
                {
                    int startBlank = sb.Length;
                    AppendLine(sb, ""); // will append \r
                    paragraphs.Add(new ParsedParagraph
                    {
                        Start = startBlank,
                        Length = 0,
                        IndentLevel = 0,
                        ListType = Autodesk.Revit.DB.ListType.None,
                        Style = SpecStyle.None
                    });
                    continue;
                }

                // Determine indent level (priority: numbering ilvl, then paragraph indent)
                int indentLevel = 0;

                if (ilvlVal.HasValue)
                {
                    indentLevel = ilvlVal.Value; // list nesting level
                }
                else
                {
                    indentLevel = GetWordIndentLevelFromParagraphIndent(effPPr); // ✅ use effPPr
                }

                // If you’re only doing indent right now, keep list type None
                Autodesk.Revit.DB.ListType revitListType = Autodesk.Revit.DB.ListType.None;

                // 🔹 NEW: build prefix from indent level
                string prefix = GetPrefixForLevel(indentLevel, raw, counters);

                // 🔹 Combine prefix + text
                string finalText = prefix + raw;

                // 🔹 Append combined text
                int startIdx = sb.Length;
                AppendLine(sb, finalText);
                int len = finalText.Length;

                // Style should be based on the *actual visible text*
                var style = ClassifyLine(finalText);


                paragraphs.Add(new ParsedParagraph
                {
                    Start = startIdx,
                    Length = len,
                    IndentLevel = indentLevel,
                    ListType = revitListType,
                    Style = style
                });
            }

            return new ParsedSpec { Text = sb.ToString(), Paragraphs = paragraphs };
        }

        private static void ResetDeeperLevels(Dictionary<int, int> counters, int currentLevel)
        {
            // Example: currentLevel = 1 => reset 2..8
            for (int lvl = currentLevel + 1; lvl <= 8; lvl++)
                counters[lvl] = 0;
        }


        private static string GetPrefixForLevel(int indentLevel, string raw, Dictionary<int, int> counters)
        {
            EnsureCounterKeys(counters);

            var trimmed = raw.TrimStart();

            // SECTION line: no prefix, no counter changes
            if (trimmed.StartsWith("SECTION", StringComparison.OrdinalIgnoreCase))
                return "";

            bool isPartLine = trimmed.StartsWith("PART ", StringComparison.OrdinalIgnoreCase);

            bool isAllCapsHeading =
                trimmed.Length >= 3 &&
                trimmed == trimmed.ToUpperInvariant() &&
                trimmed.Any(char.IsLetter) &&
                !isPartLine;

            // Convert indentLevel (0-based) to prefix level (1..8)
            int level = Math.Clamp(indentLevel + 1, 1, 8);

            // ALL CAPS headings like GENERAL / PRODUCTS / EXECUTION:
            // treat as a "new bucket" -> reset deeper levels so A starts back at A
            // but do not print a prefix on the heading itself
            if (isAllCapsHeading && level == 1)
            {
                ResetDeeperLevels(counters, 1);  // resets 2..8
                return "";
            }

            // Level 1: only show PART prefix for actual PART lines
            if (level == 1)
            {
                if (!isPartLine)
                    return "";

                counters[1]++;               // PART number
                ResetDeeperLevels(counters, 1);
                return $"PART {counters[1]} ";
            }

            // Levels 2..8: increment current level and reset deeper levels
            counters[level]++;
            ResetDeeperLevels(counters, level);

            return level switch
            {
                2 => $"{ToAlpha(counters[2], upper: true)}. ",
                3 => $"{ToAlpha(counters[3], upper: false)}. ",
                4 => $"{counters[4]}. ",
                5 => $"{ToAlpha(counters[5], upper: false)}. ",
                6 => $"{counters[6]}. ",
                7 => $"{ToAlpha(counters[7], upper: false)}. ",
                8 => $"{counters[8]}. ",
                _ => ""
            };
        }



        private static void EnsureCounterKeys(Dictionary<int, int> counters)
        {
            for (int i = 1; i <= 8; i++)
                if (!counters.ContainsKey(i)) counters[i] = 0;
        }
        private static string ToAlpha(int n, bool upper)
        {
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
            var map = new (int v, string s)[]
            {
        (1000,"M"),(900,"CM"),(500,"D"),(400,"CD"),
        (100,"C"),(90,"XC"),(50,"L"),(40,"XL"),
        (10,"X"),(9,"IX"),(5,"V"),(4,"IV"),(1,"I")
            };

            var sb = new StringBuilder();
            foreach (var (v, s) in map)
                while (n >= v) { sb.Append(s); n -= v; }

            return sb.ToString();
        }



        private static void AppendLine(StringBuilder sb, string line)
        {
            sb.Append(line);
            sb.Append('\r'); // CR to match Revit FormattedText paragraph breaks
        }

        private static int GetWordIndentLevelFromParagraphIndent(ParagraphProperties? pPr)
        {
            var ind = pPr?.Indentation;
            if (ind?.Left?.Value == null) return 0;

            // OpenXML indent values are in twips (1/20 pt). 720 twips = 0.5"
            // Revit “indent level” is number of tab stops; start with 1 per 0.5"
            int leftTwips;
            if (!int.TryParse(ind.Left.Value, out leftTwips)) return 0;

            return Math.Max(0, (int)Math.Round(leftTwips / 720.0));
        }



        private enum PrefixKind { None, HeadingDecimal, UpperLetter, LowerLetter, Arabic }

        private static ParagraphProperties? GetEffectiveParagraphProperties(
    Paragraph p,
    MainDocumentPart main)
        {
            // 1) Direct properties on the paragraph
            var direct = p.ParagraphProperties;
            if (direct == null) return null;

            // If it already has numbering or indentation directly, we're done
            if (direct.NumberingProperties != null || direct.Indentation != null)
                return direct;

            // 2) If not, try style-based paragraph properties
            var stylesPart = main.StyleDefinitionsPart;
            var styles = stylesPart?.Styles;
            if (styles == null) return direct;

            var styleId = direct.ParagraphStyleId?.Val?.Value;
            if (string.IsNullOrWhiteSpace(styleId)) return direct;

            // Walk "basedOn" chain until we find numbering/indentation
            Style? cur = styles.Elements<Style>().FirstOrDefault(s => s.StyleId == styleId);
            while (cur != null)
            {
                var spPr = cur.StyleParagraphProperties;
                if (spPr != null && (spPr.NumberingProperties != null || spPr.Indentation != null))
                {
                    // Return the style paragraph properties as the effective source
                    // (You can merge direct+style later if needed)
                    return new ParagraphProperties(spPr.OuterXml);
                }

                var basedOnId = cur.BasedOn?.Val?.Value;
                if (string.IsNullOrWhiteSpace(basedOnId)) break;

                cur = styles.Elements<Style>().FirstOrDefault(s => s.StyleId == basedOnId);
            }

            return direct;
        }


        private static int GetWordIndentLevel(Paragraph p)
        {
            // Word stores indentation in "twips" (1/20 pt). In OpenXML these are strings.
            // We will approximate: every 0.5" left indent = 1 Revit indent level.
            // 0.5" = 36 pt = 720 twips.
            const double twipsPerIndentLevel = 720.0;

            var ind = p.ParagraphProperties?.Indentation;
            if (ind == null) return 0;

            // Left can be in "left" or "start" depending on doc
            string? leftStr = ind.Left?.Value ?? ind.Start?.Value;

            if (string.IsNullOrWhiteSpace(leftStr)) return 0;
            if (!double.TryParse(leftStr, out double leftTwips)) return 0;

            int level = (int)Math.Round(leftTwips / twipsPerIndentLevel, MidpointRounding.AwayFromZero);
            return Math.Max(0, level);
        }

        private static bool TryParsePrefix(
            string raw,
            out string cleaned,
            out PrefixKind kind,
            out int? explicitIndentSuggestion)
        {
            cleaned = raw;
            kind = PrefixKind.None;
            explicitIndentSuggestion = null;

            var s = raw.TrimStart();

            // Headings like "1.1 SUMMARY" (keep as-is; don't convert to Revit list)
            // You may still bold these via SpecStyle.MajorHeading.
            // Pattern: digits '.' digits at start
            int i = 0;
            while (i < s.Length && char.IsDigit(s[i])) i++;
            if (i < s.Length && i > 0 && s[i] == '.')
            {
                int j = i + 1;
                if (j < s.Length && char.IsDigit(s[j]))
                {
                    // It's at least "1.1"
                    kind = PrefixKind.HeadingDecimal;
                    cleaned = raw; // keep prefix
                    return true;
                }
            }

            // Upper letter list: "A.  Something"
            if (s.Length >= 3 && char.IsUpper(s[0]) && s[1] == '.' && char.IsWhiteSpace(s[2]))
            {
                kind = PrefixKind.UpperLetter;
                cleaned = s.Substring(3).TrimStart(); // remove "A. "
                return true;
            }

            // Lower letter list: "a.  Something"
            if (s.Length >= 3 && char.IsLower(s[0]) && s[1] == '.' && char.IsWhiteSpace(s[2]))
            {
                kind = PrefixKind.LowerLetter;
                cleaned = s.Substring(3).TrimStart(); // remove "a. "
                return true;
            }

            // Arabic list: "1.  Something"
            // (but NOT "1.1", handled above)
            if (s.Length >= 3 && char.IsDigit(s[0]))
            {
                int k = 0;
                while (k < s.Length && char.IsDigit(s[k])) k++;
                if (k < s.Length && s[k] == '.' && k + 1 < s.Length && char.IsWhiteSpace(s[k + 1]))
                {
                    kind = PrefixKind.Arabic;
                    cleaned = s.Substring(k + 2).TrimStart(); // remove "12. "
                    return true;
                }
            }

            return false;
        }

        private static Autodesk.Revit.DB.ListType ToListType(PrefixKind kind)
        {
            return kind switch
            {
                PrefixKind.UpperLetter => Autodesk.Revit.DB.ListType.UpperCaseLetters,
                PrefixKind.LowerLetter => Autodesk.Revit.DB.ListType.LowerCaseLetters,
                PrefixKind.Arabic => Autodesk.Revit.DB.ListType.ArabicNumbers,
                _ => Autodesk.Revit.DB.ListType.None
            };
        }


        private static string GetParagraphPlainText(Paragraph p)
        {
            var sb = new StringBuilder();

            foreach (var el in p.Descendants())
            {
                if (el is DocumentFormat.OpenXml.Wordprocessing.Text t)
                    sb.Append(t.Text);
                else if (el is TabChar)
                    sb.Append('\t'); // THIS is the Word tab
            }

            return sb.ToString();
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
