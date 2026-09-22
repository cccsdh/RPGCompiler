using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using RPGCompiler.Core;
using RPGCompiler.Core.Classic;

namespace RPGCompiler.LanguageServer
{
    public enum RpgSymbolKind { Variable, File, Subroutine, Label }

    // Line and character positions are 0-based, as in LSP
    public record RpgSymbol(string Name, RpgSymbolKind Kind, int Line, int StartChar, int EndChar, string Detail);

    public enum RpgSeverity { Error = 1, Warning = 2, Information = 3, Hint = 4 }

    public record RpgDiagnostic(int Line, int StartChar, int EndChar, RpgSeverity Severity, string Message, string? Code = null);

    // EndChar, when set, overrides the list's replacement end for this item (fixed-format
    // completions also overwrite the blanks after the cursor so later columns stay aligned)
    public record RpgCompletion(string Label, string Kind, string? Detail, string? Documentation, string InsertText, string SortText, int? EndChar = null);

    public record RpgCompletionList(int Line, int StartChar, int EndChar, List<RpgCompletion> Items);

    public class DocumentAnalysis
    {
        public string[] Lines { get; init; } = Array.Empty<string>();
        // column-oriented RPG specifications rather than the free-form DSL
        public bool IsFixedFormat { get; init; }
        public ClassicCompilation? Classic { get; set; }
        public List<RpgSymbol> Symbols { get; } = new();
        public List<string> Indicators { get; } = new();
        public List<RpgDiagnostic> Diagnostics { get; } = new();
    }

    // Protocol-independent analysis of an .rpg document: symbols (declarations), diagnostics (from
    // block structure, the generator, and a Roslyn compile of the generated C# mapped back to .rpg
    // lines via #line), completions, go-to-definition and hovers
    public static partial class DocumentAnalyzer
    {
        // #line target used for the generated code; only compared against, never opened
        const string SourcePathMarker = "document.rpg";

        static readonly RegexOptions Opts = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
        static readonly Regex DclPattern = new(@"^\s*DCL-\s*(?<name>[^\s(]+)\s+(?<type>\S+)(?<rest>.*)$", Opts);
        static readonly Regex DclfPattern = new(@"^\s*DCLF-\s*(?<name>\S+)(?<rest>.*)$", Opts);
        static readonly Regex DefnPattern = new(@"^\s*DEFN-?\s+(?<src>\S+)\s+(?<name>\S+)", Opts);
        static readonly Regex BegsrPattern = new(@"^\s*BEGSR(?:-|\s)\s*(?<name>\S+)", Opts);
        static readonly Regex TagPattern = new(@"^\s*TAG(?:-|\s)\s*(?<name>\S+)", Opts);
        static readonly Regex IndClausePattern = new(@"\bIND\s*\((?<list>[^)]*)\)", Opts);
        static readonly Regex SetIndPattern = new(@"^\s*SETO(?:N|FF?)\s+(?<list>.+)$", Opts);
        static readonly Regex IndRefPattern = new(@"\*IN\(?(?<name>[A-Za-z0-9]{1,4})\)?", Opts);

        static readonly HashSet<string> SubroutineOps = new(StringComparer.OrdinalIgnoreCase) { "EXSR", "CALL", "CAS", "BEGSR" };
        static readonly HashSet<string> LabelOps = new(StringComparer.OrdinalIgnoreCase) { "GOTO", "TAG" };
        static readonly HashSet<string> FileOps = new(StringComparer.OrdinalIgnoreCase)
            { "CHAIN", "READ", "READE", "READP", "SETLL", "DELET", "CLOSE", "WRITE", "EXCPT" };

        static readonly Lazy<List<MetadataReference>> References = new(LoadReferences);

        public static DocumentAnalysis Analyze(string text, bool compile = true)
        {
            var lines = text.Replace("\r\n", "\n").Split('\n');
            if (ClassicParser.LooksLikeFixedFormat(lines))
            {
                var fixedAnalysis = new DocumentAnalysis { Lines = lines, IsFixedFormat = true };
                AnalyzeFixed(fixedAnalysis, compile);
                return fixedAnalysis;
            }
            var analysis = new DocumentAnalysis { Lines = lines };
            CollectSymbols(analysis);
            if (compile)
                CollectDiagnostics(analysis);
            return analysis;
        }

        static void CollectSymbols(DocumentAnalysis a)
        {
            var indicators = new SortedSet<string>(StringComparer.OrdinalIgnoreCase) { "LR" };
            for (int i = 0; i < a.Lines.Length; i++)
            {
                var line = a.Lines[i];
                Match m;
                if ((m = DclPattern.Match(line)).Success)
                    Add(a, m, RpgSymbolKind.Variable, i, $"{m.Groups["type"].Value}{m.Groups["rest"].Value.TrimEnd()}");
                else if ((m = DclfPattern.Match(line)).Success)
                    Add(a, m, RpgSymbolKind.File, i, "file" + m.Groups["rest"].Value.TrimEnd());
                else if ((m = DefnPattern.Match(line)).Success)
                    Add(a, m, RpgSymbolKind.Variable, i, $"like {m.Groups["src"].Value}");
                else if ((m = BegsrPattern.Match(line)).Success)
                    Add(a, m, RpgSymbolKind.Subroutine, i, "subroutine");
                else if ((m = TagPattern.Match(line)).Success)
                    Add(a, m, RpgSymbolKind.Label, i, "label");

                foreach (Match ind in IndClausePattern.Matches(line))
                    foreach (var n in ind.Groups["list"].Value.Split(','))
                        if (n.Trim() is { Length: > 0 } t && t != "-") indicators.Add(t);
                if ((m = SetIndPattern.Match(line)).Success)
                    foreach (var n in m.Groups["list"].Value.Split(new[] { ' ', '\t', ',' }, StringSplitOptions.RemoveEmptyEntries))
                        indicators.Add(n);
                foreach (Match r in IndRefPattern.Matches(line))
                    indicators.Add(r.Groups["name"].Value);
            }
            a.Indicators.AddRange(indicators.Select(n => n.ToUpperInvariant()).Distinct());
        }

        static void Add(DocumentAnalysis a, Match m, RpgSymbolKind kind, int line, string detail)
        {
            var g = m.Groups["name"];
            a.Symbols.Add(new RpgSymbol(g.Value, kind, line, g.Index, g.Index + g.Length, detail));
        }

        static void CollectDiagnostics(DocumentAnalysis a)
        {
            List<RpgStatement> stmts;
            try
            {
                stmts = Parser.ParseLines(a.Lines).ToList();
            }
            catch (Exception ex)
            {
                a.Diagnostics.Add(LineDiagnostic(a, 0, RpgSeverity.Error, $"Parser error: {ex.Message}"));
                return;
            }

            // check block structure first: unbalanced blocks produce confusing brace errors in the
            // generated C#, so the compile step is skipped when there are any
            var structureOk = CheckBlockStructure(a, stmts);

            var genDiags = new List<GeneratorDiagnostic>();
            string cs;
            try
            {
                cs = Generator.GenerateCSharp(stmts, "RpgGenerated", sourcePath: SourcePathMarker, diagnostics: genDiags);
            }
            catch (Exception ex)
            {
                a.Diagnostics.Add(LineDiagnostic(a, 0, RpgSeverity.Error, $"Code generation error: {ex.Message}"));
                return;
            }
            foreach (var d in genDiags)
                a.Diagnostics.Add(LineDiagnostic(a, (d.Line ?? 1) - 1, RpgSeverity.Warning, d.Message));

            if (structureOk)
                CompileAndMapDiagnostics(a, cs);
        }

        static bool CheckBlockStructure(DocumentAnalysis a, List<RpgStatement> stmts)
        {
            var ok = true;
            var open = new Stack<(string kind, RpgStatement stmt)>();
            void Error(RpgStatement s, string message)
            {
                a.Diagnostics.Add(LineDiagnostic(a, (s.Line ?? 1) - 1, RpgSeverity.Error, message));
                ok = false;
            }
            string Keyword(RpgStatement s) => FirstToken(a, (s.Line ?? 1) - 1).ToUpperInvariant();

            foreach (var s in stmts)
            {
                switch (s.Type)
                {
                    case RpgStatementType.If:
                        open.Push(("IF", s));
                        break;
                    case RpgStatementType.Do:
                        open.Push(("DO", s));
                        break;
                    case RpgStatementType.BeginSr:
                        if (open.Any(o => o.kind == "BEGSR"))
                            Error(s, "BEGSR can't be nested inside another subroutine.");
                        open.Push(("BEGSR", s));
                        break;
                    case RpgStatementType.ElseIf:
                    case RpgStatementType.Else:
                        if (open.Count == 0 || open.Peek().kind != "IF")
                            Error(s, $"{Keyword(s)} without a matching IF.");
                        break;
                    case RpgStatementType.EndIf:
                    case RpgStatementType.EndDo:
                    case RpgStatementType.EndSr:
                        {
                            var expected = s.Type == RpgStatementType.EndIf ? "IF" : s.Type == RpgStatementType.EndDo ? "DO" : "BEGSR";
                            var keyword = Keyword(s);
                            if (open.Count == 0)
                            {
                                Error(s, $"{keyword} without a matching {(keyword == "END" ? "block" : expected)}.");
                            }
                            // a bare END closes whichever IF/DO is innermost, but never a subroutine
                            else if (keyword == "END" ? open.Peek().kind == "BEGSR" : open.Peek().kind != expected)
                            {
                                var (kind, opener) = open.Peek();
                                Error(s, $"{keyword} found while the {Keyword(opener)} block on line {opener.Line} is still open.");
                                if (s.Type == RpgStatementType.EndSr)
                                {
                                    // unwind to the enclosing subroutine so one missing END doesn't cascade
                                    while (open.Count > 0 && open.Peek().kind != "BEGSR") open.Pop();
                                    if (open.Count > 0) open.Pop();
                                }
                            }
                            else
                            {
                                open.Pop();
                            }
                        }
                        break;
                }
            }
            foreach (var (_, opener) in open)
                Error(opener, $"{Keyword(opener)} block is never closed.");
            return ok;
        }

        static void CompileAndMapDiagnostics(DocumentAnalysis a, string cs)
        {
            var tree = CSharpSyntaxTree.ParseText(cs, path: "generated.g.cs");
            var comp = CSharpCompilation.Create("RpgAnalysis", new[] { tree }, References.Value,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

            var seen = new HashSet<(int, string)>();
            foreach (var d in comp.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error))
            {
                var span = d.Location.GetMappedLineSpan();
                var mapped = span.HasMappedPath && span.Path == SourcePathMarker;
                var line = mapped ? span.StartLinePosition.Line : 0;
                var message = mapped ? d.GetMessage() : $"In generated code: {d.GetMessage()}";
                if (seen.Add((line, d.Id + message)))
                    a.Diagnostics.Add(LineDiagnostic(a, line, RpgSeverity.Error, message, d.Id));
            }
        }

        // The same references RPGCompiler.Console's generated programs compile against: the
        // framework plus RPGCompiler.Core and its dependencies (all on the trusted platform list)
        static List<MetadataReference> LoadReferences()
        {
            var tpa = (AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string ?? string.Empty)
                .Split(System.IO.Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
            var refs = new List<MetadataReference>();
            foreach (var path in tpa)
            {
                try { refs.Add(MetadataReference.CreateFromFile(path)); }
                catch (Exception) { /* not a loadable metadata file */ }
            }
            return refs;
        }

        // Diagnostic spanning the (trimmed) text of a line
        static RpgDiagnostic LineDiagnostic(DocumentAnalysis a, int line, RpgSeverity severity, string message, string? code = null)
        {
            line = Math.Clamp(line, 0, Math.Max(0, a.Lines.Length - 1));
            var text = a.Lines.Length > 0 ? a.Lines[line] : string.Empty;
            var start = text.Length - text.TrimStart().Length;
            var end = text.TrimEnd().Length;
            return new RpgDiagnostic(line, start, Math.Max(start, end), severity, message, code);
        }

        static string FirstToken(DocumentAnalysis a, int line)
        {
            if (line < 0 || line >= a.Lines.Length) return string.Empty;
            var t = a.Lines[line].TrimStart();
            var end = 0;
            while (end < t.Length && !char.IsWhiteSpace(t[end])) end++;
            return t.Substring(0, end);
        }

        static bool IsIdentChar(char c) => char.IsLetterOrDigit(c) || c == '_' || c == '$' || c == '#' || c == '@';

        // The identifier at (line, character), or null
        static (string word, int start, int end)? WordAt(DocumentAnalysis a, int line, int character)
        {
            if (line < 0 || line >= a.Lines.Length) return null;
            var text = a.Lines[line];
            if (character > text.Length) return null;
            var start = character;
            while (start > 0 && IsIdentChar(text[start - 1])) start--;
            var end = character;
            while (end < text.Length && IsIdentChar(text[end])) end++;
            return end > start ? (text.Substring(start, end - start), start, end) : null;
        }

        // Start and end of the line's first whitespace-delimited token (the opcode/keyword)
        static (int start, int end) FirstTokenSpan(string text)
        {
            var start = text.Length - text.TrimStart().Length;
            var end = start;
            while (end < text.Length && !char.IsWhiteSpace(text[end])) end++;
            return (start, end);
        }

        public static List<RpgSymbol> FindDefinitions(DocumentAnalysis a, int line, int character)
        {
            var w = WordAt(a, line, character);
            if (w == null) return new List<RpgSymbol>();
            if (a.IsFixedFormat) return MatchingSymbols(a, w.Value.word);
            var (tokStart, tokEnd) = FirstTokenSpan(a.Lines[line]);
            var word = w.Value.word;
            // on the opcode itself, only the operand part of a free-form "DCL-NAME" token counts
            if (w.Value.start < tokEnd && w.Value.start == tokStart && OpcodeCatalog.Find(word) != null)
                return new List<RpgSymbol>();

            return MatchingSymbols(a, word);
        }

        static List<RpgSymbol> MatchingSymbols(DocumentAnalysis a, string word)
        {
            var matches = a.Symbols.Where(s => s.Name.Equals(word, StringComparison.OrdinalIgnoreCase)).ToList();
            var exact = matches.Where(s => s.Name == word).ToList();
            return exact.Count > 0 ? exact : matches;
        }

        public static string? GetHover(DocumentAnalysis a, int line, int character)
        {
            if (line < 0 || line >= a.Lines.Length) return null;
            if (a.IsFixedFormat) return GetHoverFixed(a, line, character);
            var text = a.Lines[line];
            var (tokStart, tokEnd) = FirstTokenSpan(text);
            if (character >= tokStart && character <= tokEnd && tokEnd > tokStart)
            {
                var info = OpcodeCatalog.Find(text.Substring(tokStart, tokEnd - tokStart));
                // a free-form "DCL-NAME" token: hover the name part as a symbol instead
                var dash = text.IndexOf('-', tokStart, tokEnd - tokStart);
                var onOperand = info != null && info.Keyword.EndsWith("-") && dash >= 0 && character > dash + 1;
                if (info != null && !onOperand)
                    return $"**{info.Keyword}** ({info.Category})\n\n`{info.Syntax}`\n\n{info.Description}";
            }

            var defs = FindDefinitions(a, line, character);
            if (defs.Count == 0) return null;
            var d = defs[0];
            var kind = d.Kind.ToString().ToLowerInvariant();
            return $"({kind}) **{d.Name}**: {d.Detail}\n\n```rpg\n{a.Lines[d.Line].Trim()}\n```\nDeclared on line {d.Line + 1}.";
        }

        public static RpgCompletionList GetCompletions(DocumentAnalysis a, int line, int character)
        {
            if (a.IsFixedFormat) return GetCompletionsFixed(a, line, character);
            var text = line >= 0 && line < a.Lines.Length ? a.Lines[line] : string.Empty;
            character = Math.Clamp(character, 0, text.Length);
            var prefix = text.Substring(0, character);

            // the replaced range: the partial token before the cursor (including a leading '*' or
            // the '-' inside keywords like DCL-/Z-ADD, which aren't identifier characters)
            var start = character;
            while (start > 0 && !char.IsWhiteSpace(prefix[start - 1]) && prefix[start - 1] != '(' && prefix[start - 1] != ',' && prefix[start - 1] != '=')
                start--;
            var items = new List<RpgCompletion>();

            if (string.IsNullOrWhiteSpace(prefix.Substring(0, start)))
            {
                // first token on the line: statement keywords/opcodes
                foreach (var op in OpcodeCatalog.All)
                {
                    var insert = op.Keyword.EndsWith("-") ? op.Keyword + " " : op.Keyword;
                    items.Add(new RpgCompletion(op.Keyword, "keyword", op.Syntax, op.Description, insert, "1" + op.Keyword));
                }
                return new RpgCompletionList(line, start, character, items);
            }

            var opcode = OpcodeCatalog.Find(prefix.TrimStart().Split(' ', '\t')[0])?.Keyword ?? string.Empty;
            RpgSymbolKind? preferred =
                SubroutineOps.Contains(opcode) || opcode.StartsWith("CAS", StringComparison.OrdinalIgnoreCase) ? RpgSymbolKind.Subroutine
                : LabelOps.Contains(opcode) ? RpgSymbolKind.Label
                : FileOps.Contains(opcode) ? RpgSymbolKind.File
                : null;

            foreach (var s in a.Symbols.GroupBy(s => s.Name).Select(g => g.First()))
            {
                var rank = preferred == null ? (s.Kind == RpgSymbolKind.Variable ? "1" : "2") : s.Kind == preferred ? "0" : "3";
                items.Add(new RpgCompletion(s.Name, s.Kind.ToString().ToLowerInvariant(), s.Detail, null, s.Name, rank + s.Name));
            }
            foreach (var ind in a.Indicators)
                items.Add(new RpgCompletion($"*IN{ind}", "indicator", "indicator", $"Indicator {ind} (reads `_indicators.Get(\"{ind}\")`).", $"*IN{ind}", "4" + ind));
            return new RpgCompletionList(line, start, character, items);
        }
    }
}
