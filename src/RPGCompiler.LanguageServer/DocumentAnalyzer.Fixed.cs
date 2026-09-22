using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using RPGCompiler.Core.Classic;

namespace RPGCompiler.LanguageServer
{
    // Fixed-format (column-oriented) RPG: diagnostics and symbols come from the classic front end,
    // and hovers/completions work by coding-form column
    public static partial class DocumentAnalyzer
    {
        // Calculation Specification fields: name and 1-based column range
        static readonly (string name, int from, int to)[] CalcFields =
        {
            ("Sequence Number", 1, 5), ("Form Type", 6, 6), ("Control Level", 7, 8), ("Indicators", 9, 17),
            ("Factor 1", 18, 27), ("Operation", 28, 32), ("Factor 2", 33, 42), ("Result Field", 43, 48),
            ("Field Length", 49, 51), ("Decimal Positions", 52, 52), ("Half Adjust", 53, 53),
            ("Resulting Indicators", 54, 59), ("Comments", 60, 74), ("Program Identification", 75, 80)
        };

        static readonly (string name, int from, int to, string help)[] ExtensionFields =
        {
            ("Sequence Number", 1, 5, ""), ("Form Type", 6, 6, "E: Extension Specification"),
            ("From Filename", 11, 18, "File a preexecution-time vector is loaded from (blank for compile-time and execution-time vectors)."),
            ("To Filename", 19, 26, "File the vector is written to at end of job."),
            ("Vector Name", 27, 32, "The array (or table, if it begins with TAB) being declared."),
            ("Entries per Record", 33, 35, "Entries in each compile-time/preexecution-time data record; blank for an execution-time vector."),
            ("Entries per Vector", 36, 39, "Number of elements (1-9999)."),
            ("Length of Entry", 40, 42, "Length of each element (digits for numeric elements)."),
            ("Packed", 43, 43, "External data format: blank (unpacked/alphanumeric), P, J, L, R or B."),
            ("Decimal Positions", 44, 44, "0-9 for numeric elements; blank for alphanumeric elements."),
            ("Sequence", 45, 45, "A ascending, D descending, blank unordered (LOKUP high/low searches need A or D)."),
            ("Alternating Vector Name", 46, 51, "A second vector loaded alternately with the first."),
            ("Alternating Length", 52, 54, "Element length of the alternating vector."),
            ("Alternating Packed", 55, 55, "External format of the alternating vector."),
            ("Alternating Decimals", 56, 56, "Decimal positions of the alternating vector."),
            ("Alternating Sequence", 57, 57, "Sequence of the alternating vector."),
            ("Comments", 58, 74, "")
        };

        static readonly Dictionary<int, (string name, string help)> ControlColumns = new()
        {
            [15] = ("Debug", "1: DEBUG operations are compiled into the program."),
            [21] = ("Inverted Print", "Blank: domestic (MM/DD/YY). I, J: international. D: United Kingdom (DD/MM/YY)."),
            [23] = ("Date Format", "Order of UDATE: M (MMDDYY), D (DDMMYY), Y (YYMMDD); blank follows column 21."),
            [26] = ("Collating Sequence", "Blank/E: EBCDIC. S: ASCII. A: alternate (not supported yet). N: localized (not supported yet)."),
            [49] = ("Run-Time Error", "Blank/S: a run-time error ends the program. G: report it and continue."),
            [50] = ("Halt Indicator", "Blank/S: a halt indicator ends the program in an orderly manner. G: continue."),
            [51] = ("Source Input Dialect", "Blank: RPG II. 1: RPG I."),
        };

        static void AnalyzeFixed(DocumentAnalysis a, bool compile)
        {
            ClassicCompilation comp;
            try
            {
                comp = ClassicGenerator.Compile(a.Lines, "RpgAnalysis", sourcePath: SourcePathMarker);
            }
            catch (Exception ex)
            {
                a.Diagnostics.Add(LineDiagnostic(a, 0, RpgSeverity.Error, $"Compiler error: {ex.Message}"));
                return;
            }
            a.Classic = comp;

            foreach (var s in comp.Symbols)
            {
                var line = s.Line - 1;
                if (line < 0 || line >= a.Lines.Length) continue;
                // the name's exact position within its columns
                var text = a.Lines[line];
                var from = Math.Min(s.StartColumn - 1, text.Length);
                var at = text.IndexOf(s.Name, from, StringComparison.Ordinal);
                var start = at >= 0 ? at : from;
                var kind = s.Kind switch
                {
                    "subroutine" => RpgSymbolKind.Subroutine,
                    "label" => RpgSymbolKind.Label,
                    _ => RpgSymbolKind.Variable
                };
                a.Symbols.Add(new RpgSymbol(s.Name, kind, line, start, start + s.Name.Length, s.Description));
            }
            a.Indicators.AddRange(comp.Source.Calcs
                .SelectMany(c => c.Conditions.SelectMany(g => g.Select(i => i.Indicator)).Concat(c.Resulting.Where(r => r != null)!))
                .Concat(new[] { "LR" })
                .Distinct()
                .OrderBy(i => i, StringComparer.Ordinal)!);

            if (!compile) return;
            foreach (var d in comp.Diagnostics)
            {
                var severity = d.Severity switch
                {
                    ClassicSeverity.Error => RpgSeverity.Error,
                    ClassicSeverity.Warning => RpgSeverity.Warning,
                    _ => RpgSeverity.Information
                };
                a.Diagnostics.Add(new RpgDiagnostic(d.Line - 1, d.StartColumn - 1, d.EndColumn, severity, d.Message));
            }
            // the generated C# only reveals anything new once the RPG itself is error-free
            if (!comp.HasErrors)
                CompileAndMapDiagnostics(a, comp.CSharp);
        }

        static string ColumnText(string line, int from, int to) => ClassicParser.Col(line, from, to).Trim();

        static char FormType(string line) => line.Length >= 6 ? char.ToUpperInvariant(line[5]) : ' ';

        static bool IsComment(string line) => line.Length >= 7 && line[6] == '*';

        static string? GetHoverFixed(DocumentAnalysis a, int line, int character)
        {
            var text = a.Lines[line];
            var col = character + 1;
            if (IsComment(text) || text.StartsWith("**")) return null;
            var sb = new StringBuilder();
            switch (FormType(text))
            {
                case 'C':
                    {
                        var field = CalcFields.FirstOrDefault(f => col >= f.from && col <= f.to);
                        if (field.name == null) return null;
                        var op = ColumnText(text, 28, 32).ToUpperInvariant();
                        var info = ClassicOpcodeCatalog.Find(op);
                        var value = ColumnText(text, field.from, field.to);
                        sb.Append($"**{field.name}** ({Columns(field.from, field.to)})");
                        if (value.Length > 0 && field.name != "Operation") sb.Append($": `{value}`");
                        sb.Append("\n\n");
                        switch (field.name)
                        {
                            case "Operation":
                                if (info == null) { sb.Append(op.Length > 0 ? $"`{op}` is not an RPG operation code." : "The operation code."); break; }
                                AppendOpInfo(sb, info);
                                break;
                            case "Factor 1":
                            case "Factor 2":
                            case "Result Field":
                                {
                                    var role = field.name switch { "Factor 1" => info?.Factor1, "Factor 2" => info?.Factor2, _ => info?.Result };
                                    if (info != null) sb.Append(role == null ? $"Must be blank for {info.Op}." : $"{info.Op}: {role}.");
                                    var sym = SymbolAt(a, line, character);
                                    if (sym != null) sb.Append($"\n\n**{sym.Name}**: {sym.Detail} (defined on line {sym.Line + 1})");
                                    break;
                                }
                            case "Resulting Indicators":
                                if (info != null) sb.Append(info.Resulting == null ? $"Must be blank for {info.Op}." : $"{info.Op}: {info.Resulting}.");
                                break;
                            case "Control Level":
                                sb.Append(value switch
                                {
                                    "" => "Blank: a detail calculation (or a line inside a subroutine).",
                                    "SR" => "SR: part of a subroutine.",
                                    "AN" or "OR" => $"{value}: continues the conditioning indicators of the line above ({(value == "AN" ? "AND" : "OR")}).",
                                    "LR" => "LR: a total calculation performed at end of job, after the last record.",
                                    "L0" => "L0: a total calculation performed every program cycle (after the first).",
                                    _ => $"{value}: a total calculation performed after a level-{value.Substring(1)} control break."
                                });
                                break;
                            case "Indicators":
                                sb.Append("Up to three conditioning indicators, all of which must match (N in columns 9, 12, 15 means the indicator must be off).");
                                break;
                            case "Field Length":
                                sb.Append(op == "DEFN" ? "+n or -n: the new field is n longer or shorter than Factor 2." : "Defines the Result Field's length (digits, or characters when Decimal Positions is blank).");
                                break;
                            case "Decimal Positions":
                                sb.Append("0-9: the Result Field is numeric with this many decimal positions. Blank: alphanumeric.");
                                break;
                            case "Half Adjust":
                                sb.Append("H: round the result (add 5 at the first dropped digit) instead of truncating.");
                                break;
                        }
                        return sb.ToString();
                    }
                case 'E':
                    {
                        var field = ExtensionFields.FirstOrDefault(f => col >= f.from && col <= f.to);
                        if (field.name == null) return null;
                        var value = ColumnText(text, field.from, field.to);
                        sb.Append($"**{field.name}** ({Columns(field.from, field.to)})");
                        if (value.Length > 0) sb.Append($": `{value}`");
                        if (field.help.Length > 0) sb.Append("\n\n").Append(field.help);
                        var sym = SymbolAt(a, line, character);
                        if (sym != null) sb.Append($"\n\n**{sym.Name}**: {sym.Detail}");
                        return sb.ToString();
                    }
                case 'H':
                    {
                        if (col == 6) return "**Form Type**: H (Control Specification)";
                        if (!ControlColumns.TryGetValue(col, out var entry)) return null;
                        var value = col - 1 < text.Length ? text[col - 1] : ' ';
                        return $"**{entry.name}** (column {col}): `{(value == ' ' ? "blank" : value.ToString())}`\n\n{entry.help}";
                    }
                default:
                    return null;
            }
        }

        static string Columns(int from, int to) => from == to ? $"column {from}" : $"columns {from}-{to}";

        static void AppendOpInfo(StringBuilder sb, ClassicOpInfo info)
        {
            sb.Append($"**{info.Op}**{(info.Supported ? "" : " (not supported yet)")}: {info.Summary}\n\n");
            sb.Append($"- Factor 1: {info.Factor1 ?? "blank"}\n");
            sb.Append($"- Factor 2: {info.Factor2 ?? "blank"}\n");
            sb.Append($"- Result Field: {info.Result ?? "blank"}\n");
            sb.Append($"- Resulting indicators: {info.Resulting ?? "blank"}");
        }

        static RpgSymbol? SymbolAt(DocumentAnalysis a, int line, int character)
        {
            var w = WordAt(a, line, character);
            return w == null ? null : MatchingSymbols(a, w.Value.word).FirstOrDefault();
        }

        static RpgCompletionList GetCompletionsFixed(DocumentAnalysis a, int line, int character)
        {
            var items = new List<RpgCompletion>();
            var text = line >= 0 && line < a.Lines.Length ? a.Lines[line] : string.Empty;
            character = Math.Clamp(character, 0, text.Length);
            var empty = new RpgCompletionList(line, character, character, items);
            if (FormType(text) != 'C' || IsComment(text) || character == 0) return empty;

            // the field holding the character just before the cursor
            var col = character;
            var field = CalcFields.FirstOrDefault(f => col >= f.from && col <= f.to);
            if (field.name == null) return empty;
            var start = character;
            while (start > field.from - 1 && start > 0 && text[start - 1] != ' ') start--;

            // replacing the blanks after the cursor too keeps the following columns aligned
            int EndFor(string insert)
            {
                var end = character;
                while (end < text.Length && end < start + insert.Length && end < field.to && text[end] == ' ') end++;
                return end;
            }
            void Add(string label, string kind, string? detail, string? doc, string sort)
                => items.Add(new RpgCompletion(label, kind, detail, doc, label, sort, EndFor(label)));

            var op = ColumnText(text, 28, 32).ToUpperInvariant();
            switch (field.name)
            {
                case "Operation":
                    foreach (var info in ClassicOpcodeCatalog.All)
                        Add(info.Op, "keyword", info.Summary.Length > 80 ? info.Summary.Substring(0, 77) + "..." : info.Summary, null, (info.Supported ? "0" : "1") + info.Op);
                    break;
                case "Factor 1":
                case "Factor 2":
                case "Result Field":
                    {
                        RpgSymbolKind? only =
                            (op == "GOTO" && field.name == "Factor 2") ? RpgSymbolKind.Label
                            : (op == "EXSR" && field.name == "Factor 2") || (op.StartsWith("CAS") && op != "CASE" && field.name == "Result Field") ? RpgSymbolKind.Subroutine
                            : null;
                        foreach (var s in a.Symbols.GroupBy(s => s.Name).Select(g => g.First()))
                        {
                            if (only != null && s.Kind != only) continue;
                            if (only == null && s.Kind is RpgSymbolKind.Label or RpgSymbolKind.Subroutine) continue;
                            Add(s.Name, s.Kind.ToString().ToLowerInvariant(), s.Detail, null, "0" + s.Name);
                        }
                        if (only == null)
                        {
                            foreach (var w in new[] { "*BLANKS", "*ZEROS", "*IN", "UDATE", "UMONTH", "UDAY", "UYEAR", "JDATE", "UTIME", "UDAYNM" })
                                Add(w, "constant", null, null, "1" + w);
                            if (op == "DEFN" && field.name == "Factor 1") Add("*LIKE", "keyword", null, null, "0");
                            if (op == ":" && field.name == "Factor 1") Add("*ELSE", "keyword", null, null, "0");
                        }
                        break;
                    }
                case "Indicators":
                case "Resulting Indicators":
                    foreach (var ind in a.Indicators.Concat(new[] { "LR", "H1", "L1" }).Distinct())
                        Add(ind, "indicator", "indicator", null, ind);
                    break;
                case "Control Level":
                    foreach (var lvl in new[] { "SR", "AN", "OR", "LR", "L0", "L1", "L2", "L3", "L4", "L5", "L6", "L7", "L8", "L9" })
                        Add(lvl, "keyword", null, null, lvl);
                    break;
            }
            return new RpgCompletionList(line, start, character, items);
        }
    }
}
