using System;
using System.Collections.Generic;
using System.Linq;

namespace RPGCompiler.Core.Classic
{
    // Parses fixed-format (column-oriented) RPG source: Control (H), Extension (E) and
    // Calculation (C) Specifications plus compile-time vector data. Other specification types are
    // recognized and reported as not yet supported.
    public static class ClassicParser
    {
        static readonly Dictionary<char, string> UnsupportedForms = new()
        {
            ['F'] = "File Description",
            ['I'] = "Input",
            ['O'] = "Output-Format",
            ['L'] = "Line Counter / Library",
            ['T'] = "Telecommunications",
            ['A'] = "Attribute"
        };

        // Fixed-format source has blanks or a sequence number in columns 1-5 and a form type in
        // column 6; the free-form DSL starts statements in column 1
        public static bool LooksLikeFixedFormat(IEnumerable<string> lines)
        {
            int fixedLines = 0, otherLines = 0;
            foreach (var line in lines)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                if (line.StartsWith("**") || IsSpecLine(line)) fixedLines++;
                else otherLines++;
            }
            return fixedLines > 0 && fixedLines >= otherLines * 4;
        }

        static bool IsSpecLine(string line)
        {
            if (line.Length < 6) return false;
            for (int i = 0; i < 5; i++)
                if (line[i] != ' ' && !char.IsAsciiDigit(line[i])) return false;
            return "HFEILCOTAV".IndexOf(char.ToUpperInvariant(line[5])) >= 0;
        }

        // Columns `from`..`to` (1-based, inclusive) of a line, padded with blanks
        public static string Col(string line, int from, int to)
        {
            var start = from - 1;
            if (start >= line.Length) return new string(' ', to - from + 1);
            var len = Math.Min(to - from + 1, line.Length - start);
            return line.Substring(start, len).PadRight(to - from + 1);
        }

        static char Col(string line, int col) => col - 1 < line.Length ? line[col - 1] : ' ';

        public static ClassicSource Parse(IReadOnlyList<string> lines)
        {
            var src = new ClassicSource();
            var calcLines = new List<(int line, string text)>();
            List<string>? data = null;
            var dataSeq = false;

            for (int i = 0; i < lines.Count; i++)
            {
                var lineNo = i + 1;
                var raw = (lines[i] ?? string.Empty).TrimEnd('\r', '\n');
                var text = raw.Replace('\t', ' ');

                // compile-time vector data: "** " records or VVECTOR [SEQ] records start each group
                if (text.StartsWith("**") && (text.Length < 3 || text[2] == ' '))
                {
                    data = new List<string>();
                    dataSeq = false;
                    src.CompileTimeData.Add(data);
                    continue;
                }
                if (text.Length >= 12 && char.ToUpperInvariant(Col(text, 6)) == 'V' && Col(text, 7, 12).ToUpperInvariant() == "VECTOR")
                {
                    data = new List<string>();
                    dataSeq = Col(text, 14, 16).ToUpperInvariant() == "SEQ";
                    src.CompileTimeData.Add(data);
                    continue;
                }
                if (data != null)
                {
                    // with SEQ the data occupy columns 6-80; otherwise the whole record
                    data.Add(dataSeq ? (text.Length > 5 ? text.Substring(5) : string.Empty) : raw);
                    continue;
                }

                if (string.IsNullOrWhiteSpace(text)) continue;
                if (Col(text, 7) == '*') continue; // comment
                if (Col(text, 7) == '$' || text.StartsWith("$"))
                {
                    src.Diagnostics.Add(new(lineNo, 1, Math.Max(1, text.Length), ClassicSeverity.Information,
                        "Compiler control records are not supported yet; this record is ignored."));
                    continue;
                }

                var form = char.ToUpperInvariant(Col(text, 6));
                switch (form)
                {
                    case 'H':
                        ParseControl(src, lineNo, text);
                        break;
                    case 'E':
                        ParseExtension(src, lineNo, text);
                        break;
                    case 'C':
                        calcLines.Add((lineNo, text));
                        break;
                    default:
                        src.Diagnostics.Add(UnsupportedForms.TryGetValue(form, out var what)
                            ? new ClassicDiagnostic(lineNo, 6, 6, ClassicSeverity.Warning, $"{what} Specifications are not supported yet; this line is ignored.")
                            : new ClassicDiagnostic(lineNo, 6, 6, ClassicSeverity.Error, $"Unknown form type '{Col(text, 6)}' in column 6."));
                        break;
                }
            }

            GroupCalcs(src, calcLines);
            return src;
        }

        static void ParseControl(ClassicSource src, int lineNo, string text)
        {
            if (src.ControlLine != null)
            {
                src.Diagnostics.Add(new(lineNo, 6, 6, ClassicSeverity.Warning, $"Only one Control Specification is allowed; the one on line {src.ControlLine} is used."));
                return;
            }
            src.ControlLine = lineNo;
            char Opt(int col, string valid, string what)
            {
                var c = char.ToUpperInvariant(Col(text, col));
                if (c == ' ' || valid.IndexOf(c) >= 0) return c;
                src.Diagnostics.Add(new(lineNo, col, col, ClassicSeverity.Warning, $"Invalid {what} entry '{c}' in column {col}; treated as blank."));
                return ' ';
            }
            src.Options = new ControlOptions
            {
                Debug = Opt(15, "1DC", "Debug"),
                InvertedPrint = Opt(21, "IJD", "Inverted Print"),
                DateFormat = Opt(23, "MDY", "Date Format"),
                Collating = Opt(26, "EASN", "Collating Sequence"),
                RunTimeError = Opt(49, "SG", "Run-Time Error"),
                HaltIndicator = Opt(50, "SG", "Halt Indicator"),
                Dialect = Opt(51, "1", "Source Input Dialect")
            };
            if (src.Options.Collating is 'A' or 'N')
                src.Diagnostics.Add(new(lineNo, 26, 26, ClassicSeverity.Warning, "Alternate and localized collating sequences are not supported yet; EBCDIC is used."));
        }

        static int? Number(string s) => int.TryParse(s.Trim(), out var n) ? n : null;

        static void ParseExtension(ClassicSource src, int lineNo, string text)
        {
            var spec = new ExtensionSpec
            {
                Line = lineNo,
                FromFile = Col(text, 11, 18).Trim(),
                ToFile = Col(text, 19, 26).Trim(),
                Name = Col(text, 27, 32).Trim(),
                PerRecord = Number(Col(text, 33, 35)),
                PerVector = Number(Col(text, 36, 39)) ?? 0,
                Length = Number(Col(text, 40, 42)) ?? 0,
                Packed = char.ToUpperInvariant(Col(text, 43)),
                Decimals = Number(Col(text, 44, 44)),
                Sequence = char.ToUpperInvariant(Col(text, 45)),
                AltName = Col(text, 46, 51).Trim(),
                AltLength = Number(Col(text, 52, 54)) ?? 0,
                AltPacked = char.ToUpperInvariant(Col(text, 55)),
                AltDecimals = Number(Col(text, 56, 56)),
                AltSequence = char.ToUpperInvariant(Col(text, 57))
            };
            if (spec.Name.Length == 0)
            {
                if (spec.FromFile.Length > 0)
                    src.Diagnostics.Add(new(lineNo, 11, 26, ClassicSeverity.Warning, "Record-address files are not supported yet; this line is ignored."));
                else
                    src.Diagnostics.Add(new(lineNo, 27, 32, ClassicSeverity.Error, "A vector name is required in columns 27-32."));
                return;
            }
            if (spec.PerVector <= 0)
                src.Diagnostics.Add(new(lineNo, 36, 39, ClassicSeverity.Error, "Entries per Vector (columns 36-39) must be a number from 1 to 9999."));
            if (spec.Length <= 0)
                src.Diagnostics.Add(new(lineNo, 40, 42, ClassicSeverity.Error, "Length of Entry (columns 40-42) is required."));
            if (spec.FromFile.Length > 0)
                src.Diagnostics.Add(new(lineNo, 11, 18, ClassicSeverity.Warning, "Preexecution-time vectors need File Description Specifications, which are not supported yet; the vector starts empty."));
            if (spec.ToFile.Length > 0)
                src.Diagnostics.Add(new(lineNo, 19, 26, ClassicSeverity.Warning, "Writing vectors at end of job is not supported yet."));
            if (spec.Packed != ' ' && spec.IsCompileTime && spec.Packed is 'P' or 'J' or 'B')
                src.Diagnostics.Add(new(lineNo, 43, 43, ClassicSeverity.Error, "Compile-time vectors cannot be packed or binary."));
            if ("AD ".IndexOf(spec.Sequence) < 0 || "AD ".IndexOf(spec.AltSequence) < 0)
                src.Diagnostics.Add(new(lineNo, 45, 45, ClassicSeverity.Error, "Sequence must be A, D or blank."));
            src.Extensions.Add(spec);
        }

        // Folds AN/OR continuation lines into the condition of the operation that ends the group
        static void GroupCalcs(ClassicSource src, List<(int line, string text)> lines)
        {
            List<List<IndicatorCondition>>? pending = null;
            var pendingLevel = "";
            var pendingLine = 0;

            foreach (var (lineNo, text) in lines)
            {
                var level = Col(text, 7, 8).Trim().ToUpperInvariant();
                var inds = ParseIndicators(src, lineNo, text);
                var op = Col(text, 28, 32).Trim().ToUpperInvariant();

                if (level is "AN" or "OR")
                {
                    if (pending == null)
                    {
                        src.Diagnostics.Add(new(lineNo, 7, 8, ClassicSeverity.Error, $"An {level} line must follow a line with conditioning indicators."));
                        pending = new List<List<IndicatorCondition>> { new() };
                        pendingLevel = "";
                    }
                    if (level == "OR") pending.Add(new List<IndicatorCondition>(inds));
                    else pending[^1].AddRange(inds);
                    if (op.Length == 0) continue;
                    src.Calcs.Add(MakeCalc(src, lineNo, text, pendingLevel, pending));
                    pending = null;
                    continue;
                }

                if (pending != null)
                    src.Diagnostics.Add(new(pendingLine, 28, 32, ClassicSeverity.Error, "Conditioning indicators without an operation must be followed by AN/OR lines ending in an operation."));
                pending = null;

                if (level.Length > 0 && level != "SR" && level != "LR" && !(level.Length == 2 && level[0] == 'L' && char.IsAsciiDigit(level[1])))
                    src.Diagnostics.Add(new(lineNo, 7, 8, ClassicSeverity.Error, $"Invalid Control Level '{level}': use L0-L9, LR, SR, AN, OR or blank."));

                if (op.Length == 0)
                {
                    if (inds.Count > 0)
                    {
                        pending = new List<List<IndicatorCondition>> { inds };
                        pendingLevel = level;
                        pendingLine = lineNo;
                    }
                    else if (Col(text, 9, 74).Trim().Length > 0)
                    {
                        src.Diagnostics.Add(new(lineNo, 28, 32, ClassicSeverity.Error, "An operation code is required in columns 28-32."));
                    }
                    continue;
                }
                src.Calcs.Add(MakeCalc(src, lineNo, text, level, inds.Count > 0 ? new List<List<IndicatorCondition>> { inds } : new()));
            }
            if (pending != null)
                src.Diagnostics.Add(new(pendingLine, 28, 32, ClassicSeverity.Error, "Conditioning indicators without an operation."));
        }

        static List<IndicatorCondition> ParseIndicators(ClassicSource src, int lineNo, string text)
        {
            var list = new List<IndicatorCondition>();
            for (int k = 0; k < 3; k++)
            {
                var notCol = 9 + 3 * k;
                var not = char.ToUpperInvariant(Col(text, notCol));
                var ind = Col(text, notCol + 1, notCol + 2).Trim().ToUpperInvariant();
                if (ind.Length == 0)
                {
                    if (not != ' ')
                        src.Diagnostics.Add(new(lineNo, notCol, notCol, ClassicSeverity.Error, "N must be followed by an indicator."));
                    continue;
                }
                if (not != ' ' && not != 'N')
                    src.Diagnostics.Add(new(lineNo, notCol, notCol, ClassicSeverity.Error, $"Column {notCol} must be N or blank."));
                if (!Indicators.IsValid(ind) || ind == "1P")
                    src.Diagnostics.Add(new(lineNo, notCol + 1, notCol + 2, ClassicSeverity.Error, $"'{ind}' is not a valid conditioning indicator."));
                list.Add(new IndicatorCondition(not == 'N', Indicators.Normalize(ind)));
            }
            return list;
        }

        static CalcSpec MakeCalc(ClassicSource src, int lineNo, string text, string level, List<List<IndicatorCondition>> conditions)
        {
            var lengthText = Col(text, 49, 51);
            var op = Col(text, 28, 32).Trim().ToUpperInvariant();
            int? length = null;
            if (op != "DEFN" && lengthText.Trim().Length > 0)
            {
                length = Number(lengthText);
                if (length is null or <= 0)
                    src.Diagnostics.Add(new(lineNo, 49, 51, ClassicSeverity.Error, "Field Length (columns 49-51) must be a positive number."));
            }
            var decChar = Col(text, 52);
            int? decimals = null;
            if (char.IsAsciiDigit(decChar)) decimals = decChar - '0';
            else if (decChar != ' ' && op != "SORTA")
                src.Diagnostics.Add(new(lineNo, 52, 52, ClassicSeverity.Error, "Decimal Positions (column 52) must be 0-9 or blank."));
            var half = char.ToUpperInvariant(Col(text, 53));
            if (half != ' ' && half != 'H' && op != "SORTA")
                src.Diagnostics.Add(new(lineNo, 53, 53, ClassicSeverity.Error, "Half Adjust (column 53) must be H or blank."));

            var resulting = new string?[3];
            for (int k = 0; k < 3; k++)
            {
                var col = 54 + 2 * k;
                var ind = Col(text, col, col + 1).Trim().ToUpperInvariant();
                if (ind.Length == 0) continue;
                if (!Indicators.IsValid(ind))
                    src.Diagnostics.Add(new(lineNo, col, col + 1, ClassicSeverity.Error, $"'{ind}' is not a valid resulting indicator."));
                resulting[k] = Indicators.Normalize(ind);
            }

            CheckLeftJustified(src, lineNo, text, 18, 27, "Factor 1");
            CheckLeftJustified(src, lineNo, text, 28, 32, "Operation");
            CheckLeftJustified(src, lineNo, text, 33, 42, "Factor 2");
            CheckLeftJustified(src, lineNo, text, 43, 48, "Result Field");

            return new CalcSpec
            {
                Line = lineNo,
                ControlLevel = level,
                Conditions = conditions,
                Factor1 = Col(text, 18, 27).Trim(),
                Op = op,
                Factor2 = Col(text, 33, 42).Trim(),
                Result = Col(text, 43, 48).Trim(),
                LengthText = lengthText,
                Length = length,
                Decimals = decimals,
                HalfAdjust = half == 'H',
                Resulting = resulting
            };
        }

        static void CheckLeftJustified(ClassicSource src, int lineNo, string text, int from, int to, string what)
        {
            var field = Col(text, from, to);
            if (field.Trim().Length > 0 && field[0] == ' ')
                src.Diagnostics.Add(new(lineNo, from, to, ClassicSeverity.Warning, $"{what} (columns {from}-{to}) should be left-justified."));
        }
    }
}
