using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace RPGCompiler.Core.Classic
{
    // A named item declared by the program (for editor tooling)
    public sealed record ClassicSymbol(string Name, string Kind, string Description, int Line, int StartColumn, int EndColumn);

    public sealed class ClassicCompilation
    {
        public string CSharp { get; init; } = "";
        public List<ClassicDiagnostic> Diagnostics { get; init; } = new();
        public List<ClassicSymbol> Symbols { get; init; } = new();
        public ClassicSource Source { get; init; } = new();
        public bool HasErrors => Diagnostics.Any(d => d.Severity == ClassicSeverity.Error);
    }

    // Generates C# from fixed-format RPG: a class deriving from RpgProgram with one field per
    // RPG field/vector, and the calculations as a single flat method of labeled statements so
    // that GOTO, structured operations and subroutine calls can branch anywhere RPG allows
    public sealed partial class ClassicGenerator
    {
        enum SymKind { Field, Vector, Special }

        sealed class Sym
        {
            public string Name = "";
            public SymKind Kind;
            public bool Numeric;
            public int Length;
            public int Decimals;
            public int Count;          // vectors
            public bool IsTable;
            public char Sequence = ' ';
            public bool ReadOnly;
            public int Line;
            public int StartCol;
            public int EndCol;
            public string Cs = "";
        }

        enum OpndKind { None, NumLit, CharLit, Figurative, Field, VectorWhole, VectorElem, IndAlias, IndArray, Name, Invalid }

        sealed class Operand
        {
            public OpndKind Kind;
            public string Text = "";
            public Sym? Sym;
            public string? IndexLiteral;
            public Sym? IndexSym;
            public string LiteralValue = "";
            public bool IsNumeric;
            public int Length;
            public int Decimals;
            public bool IsWholeArray => Kind == OpndKind.VectorWhole && Sym is { IsTable: false } || Kind == OpndKind.IndArray;
            public bool IsData => Kind is OpndKind.NumLit or OpndKind.CharLit or OpndKind.Figurative or OpndKind.Field
                or OpndKind.VectorWhole or OpndKind.VectorElem or OpndKind.IndAlias or OpndKind.IndArray;
        }

        readonly ClassicSource src;
        readonly string ns;
        readonly string? sourcePath;
        readonly bool breakOnEntry;
        readonly List<ClassicDiagnostic> diags;
        readonly Dictionary<string, Sym> syms = new(StringComparer.Ordinal);
        readonly Dictionary<string, (int line, int col)> labels = new(StringComparer.Ordinal);
        readonly Dictionary<string, int> subroutines = new(StringComparer.Ordinal);
        readonly Dictionary<string, string> literalMembers = new(StringComparer.Ordinal);
        readonly Dictionary<string, string> indicatorAliases = new(StringComparer.Ordinal);
        readonly List<string> memberDecls = new();
        readonly StringBuilder body = new();
        int returnPoints;
        int loopVars;

        ClassicGenerator(ClassicSource src, string ns, string? sourcePath, bool breakOnEntry)
        {
            this.src = src;
            this.ns = ns;
            this.sourcePath = sourcePath;
            this.breakOnEntry = breakOnEntry;
            diags = new List<ClassicDiagnostic>(src.Diagnostics);
        }

        // sourcePath: emit "#line N sourcePath" so C# diagnostics map back to the RPG source lines.
        // breakOnEntry: break into an attached debugger when the program starts.
        public static ClassicCompilation Compile(IReadOnlyList<string> lines, string ns = "RpgGenerated", string? sourcePath = null, bool breakOnEntry = false)
        {
            var src = ClassicParser.Parse(lines);
            var gen = new ClassicGenerator(src, ns, sourcePath, breakOnEntry);
            var cs = gen.Generate();
            return new ClassicCompilation
            {
                CSharp = cs,
                Diagnostics = gen.diags.OrderBy(d => d.Line).ThenBy(d => d.StartColumn).ToList(),
                Symbols = gen.CollectSymbols(),
                Source = src
            };
        }

        void Error(int line, int from, int to, string message) => diags.Add(new(line, from, to, ClassicSeverity.Error, message));
        void Warn(int line, int from, int to, string message) => diags.Add(new(line, from, to, ClassicSeverity.Warning, message));

        const int F1From = 18, F1To = 27, OpFrom = 28, OpTo = 32, F2From = 33, F2To = 42, ResFrom = 43, ResTo = 48;

        // ---- symbols ----

        static string Sanitize(string name)
        {
            var sb = new StringBuilder();
            foreach (var c in name)
            {
                if (char.IsAsciiLetterOrDigit(c)) sb.Append(c);
                else sb.Append(c switch { '$' => "_D", '#' => "_P", '@' => "_A", _ => "_" });
            }
            return sb.ToString();
        }

        Sym? Lookup(string name) => syms.TryGetValue(name, out var s) ? s : null;

        void DefineSpecialWords()
        {
            void Special(string name, bool numeric, int length)
                => syms[name] = new Sym { Name = name, Kind = SymKind.Special, Numeric = numeric, Length = length, ReadOnly = true, Cs = name };
            Special("UDATE", true, 6);
            Special("JDATE", true, 5);
            Special("UMONTH", true, 2);
            Special("UDAY", true, 2);
            Special("UYEAR", true, 2);
            Special("UTIME", true, 6);
            Special("UDAYNM", false, 9);
        }

        void DefineVectors()
        {
            foreach (var e in src.Extensions)
            {
                DefineVector(e.Line, 27, 32, e.Name, e.PerVector, e.Length, e.Decimals, e.Sequence);
                if (e.AltName.Length > 0)
                    DefineVector(e.Line, 46, 51, e.AltName, e.PerVector, e.AltLength, e.AltDecimals, e.AltSequence);
            }
        }

        void DefineVector(int line, int from, int to, string name, int count, int length, int? decimals, char sequence)
        {
            if (syms.ContainsKey(name))
            {
                Error(line, from, to, $"{name} is already defined.");
                return;
            }
            if (name.Length > 6) Warn(line, from, to, "Vector names can be at most 6 characters.");
            syms[name] = new Sym
            {
                Name = name, Kind = SymKind.Vector, Numeric = decimals.HasValue, Length = Math.Max(1, length), Decimals = decimals ?? 0,
                Count = Math.Max(1, count), IsTable = name.StartsWith("TAB", StringComparison.Ordinal), Sequence = sequence,
                Line = line, StartCol = from, EndCol = to, Cs = "V_" + Sanitize(name)
            };
        }

        // Result fields defined with a length (columns 49-52), anywhere in the calculations
        void DefineCalcFields()
        {
            foreach (var c in src.Calcs)
            {
                if (c.Length == null || c.Op == "DEFN" || c.Result.Length == 0 || c.Op.StartsWith("CAS")) continue;
                var name = c.Result;
                var comma = name.IndexOf(',');
                if (comma >= 0)
                {
                    // a vector element with a length: must agree with the vector
                    var v = Lookup(name.Substring(0, comma));
                    if (v is { Kind: SymKind.Vector } && (v.Length != c.Length || (c.Decimals.HasValue && (!v.Numeric || v.Decimals != c.Decimals))))
                        Warn(c.Line, 49, 52, $"Length and decimal positions must match the definition of {v.Name}.");
                    continue;
                }
                DefineField(c.Line, name, c.Decimals.HasValue, c.Length.Value, c.Decimals ?? 0);
            }
        }

        void DefineField(int line, string name, bool numeric, int length, int decimals)
        {
            if (!IsValidName(name))
            {
                Error(line, ResFrom, ResTo, $"'{name}' is not a valid field name.");
                return;
            }
            if (syms.TryGetValue(name, out var existing))
            {
                if (existing.Kind == SymKind.Special)
                    Error(line, ResFrom, ResTo, $"{name} is a special word and can't be redefined.");
                else if (existing.Kind == SymKind.Vector)
                    Error(line, ResFrom, ResTo, $"{name} is a vector; give an element index or remove the length.");
                else if (existing.Numeric != numeric || existing.Length != length || existing.Decimals != decimals)
                    Warn(line, 49, 52, $"{name} was already defined on line {existing.Line} as {Describe(existing)}; the first definition is used.");
                return;
            }
            if (numeric && length > 23) Error(line, 49, 51, "Numeric fields can be at most 23 digits.");
            if (!numeric && length > 9999) Error(line, 49, 51, "Alphanumeric fields can be at most 9999 characters.");
            if (numeric && decimals > length) Error(line, 52, 52, "Decimal positions can't exceed the field length.");
            if (name.Length > 6) Warn(line, ResFrom, ResTo, "Field names can be at most 6 characters.");
            syms[name] = new Sym
            {
                Name = name, Kind = SymKind.Field, Numeric = numeric, Length = length, Decimals = decimals,
                Line = line, StartCol = ResFrom, EndCol = ResTo, Cs = "F_" + Sanitize(name)
            };
        }

        static bool IsValidName(string name) =>
            name.Length > 0 && (char.IsAsciiLetter(name[0]) || name[0] is '$' or '#' or '@') && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '$' or '#' or '@' or '_');

        static string Describe(Sym s) => s.Kind == SymKind.Vector
            ? $"{(s.IsTable ? "table" : "array")} of {s.Count} {(s.Numeric ? $"numeric({s.Length},{s.Decimals})" : $"alphanumeric({s.Length})")}"
            : s.Numeric ? $"numeric({s.Length},{s.Decimals})" : $"alphanumeric({s.Length})";

        // *LIKE DEFN: Factor 2 supplies the type, format and (adjusted by +n/-n in columns
        // 49-51) the length. Resolved repeatedly so a DEFN can refer to another DEFN's field.
        void DefineDefnFields()
        {
            var pending = src.Calcs.Where(c => c.Op == "DEFN").ToList();
            var progress = true;
            while (pending.Count > 0 && progress)
            {
                progress = false;
                foreach (var c in pending.ToList())
                {
                    var baseName = c.Factor2.Split(',')[0];
                    var b = Lookup(baseName);
                    if (b == null) continue;
                    pending.Remove(c);
                    progress = true;
                    var adj = c.LengthText.Trim().Replace(" ", "");
                    var length = b.Length;
                    if (adj.Length > 0)
                    {
                        if (int.TryParse(adj, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var delta)) length += delta;
                        else Error(c.Line, 49, 51, "DEFN's Field Length must be +n, -n or blank.");
                    }
                    if (length <= 0) { Error(c.Line, 49, 51, "The defined length must be positive."); continue; }
                    if (c.Result.Length == 0) { Error(c.Line, ResFrom, ResTo, "DEFN needs a Result Field."); continue; }
                    DefineField(c.Line, c.Result, b.Numeric, length, b.Decimals);
                }
            }
            foreach (var c in pending)
                Error(c.Line, F2From, F2To, $"{c.Factor2} is not defined.");
        }

        void CollectLabels()
        {
            foreach (var c in src.Calcs)
            {
                if (c.Op == "TAG" || (c.Op == "ENDSR" && c.Factor1.Length > 0))
                {
                    if (c.Factor1.Length == 0) { Error(c.Line, F1From, F1To, "TAG needs a label in Factor 1."); continue; }
                    if (labels.ContainsKey(c.Factor1)) Error(c.Line, F1From, F1To, $"Label {c.Factor1} is already defined on line {labels[c.Factor1].line}.");
                    else labels[c.Factor1] = (c.Line, F1From);
                }
                else if (c.Op == "BEGSR")
                {
                    if (c.Factor1.Length == 0) { Error(c.Line, F1From, F1To, "BEGSR needs the subroutine name in Factor 1."); continue; }
                    if (subroutines.ContainsKey(c.Factor1)) Error(c.Line, F1From, F1To, $"Subroutine {c.Factor1} is already defined on line {subroutines[c.Factor1]}.");
                    else subroutines[c.Factor1] = c.Line;
                }
            }
        }

        List<ClassicSymbol> CollectSymbols()
        {
            var list = syms.Values.Where(s => s.Kind != SymKind.Special)
                .Select(s => new ClassicSymbol(s.Name, s.Kind == SymKind.Vector ? (s.IsTable ? "table" : "array") : "field", Describe(s), s.Line, s.StartCol, s.EndCol))
                .ToList();
            list.AddRange(labels.Select(l => new ClassicSymbol(l.Key, "label", "label", l.Value.line, F1From, F1To)));
            list.AddRange(subroutines.Select(s => new ClassicSymbol(s.Key, "subroutine", "subroutine", s.Value, F1From, F1To)));
            return list;
        }

        // ---- operands ----

        static readonly Regex NumericLiteral = new(@"^[+-]?(\d+([.,]\d*)?|[.,]\d+)$");

        Operand Resolve(CalcSpec c, string text, int from, int to)
        {
            var o = new Operand { Text = text };
            if (text.Length == 0) { o.Kind = OpndKind.None; return o; }
            var upper = text.ToUpperInvariant();

            if (text[0] == '\'')
            {
                if (text.Length < 3 || text[^1] != '\'')
                {
                    Error(c.Line, from, to, "Unterminated or empty alphanumeric literal.");
                    o.Kind = OpndKind.Invalid;
                    return o;
                }
                o.Kind = OpndKind.CharLit;
                o.LiteralValue = text.Substring(1, text.Length - 2).Replace("''", "'");
                o.Length = o.LiteralValue.Length;
                if (o.Length > 8) Warn(c.Line, from, to, "Alphanumeric literals in calculations can be at most 8 characters.");
                return o;
            }
            if (text[0] == '@')
            {
                var hex = text.Trim('@');
                if (text.Length < 4 || text[^1] != '@' || hex.Length % 2 != 0 || !hex.All(Uri.IsHexDigit))
                {
                    Error(c.Line, from, to, "A hexadecimal literal is an even number of hex digits between @ signs.");
                    o.Kind = OpndKind.Invalid;
                    return o;
                }
                o.Kind = OpndKind.CharLit;
                o.LiteralValue = Ebcdic.FromHex(hex);
                o.Length = o.LiteralValue.Length;
                if (o.Length > 4) Warn(c.Line, from, to, "Hexadecimal literals in calculations can be at most 4 bytes.");
                return o;
            }
            if (upper is "*BLANK" or "*BLANKS" or "*ZERO" or "*ZEROS")
            {
                o.Kind = OpndKind.Figurative;
                return o;
            }
            if (upper == "*IN")
            {
                o.Kind = OpndKind.IndArray;
                o.Length = 1;
                return o;
            }
            if (upper.StartsWith("*IN,"))
            {
                o.Kind = OpndKind.VectorElem;
                o.Sym = new Sym { Name = "*IN", Kind = SymKind.Vector, Length = 1, Count = 99, Cs = "IN" };
                o.Length = 1;
                ResolveIndex(c, o, text.Substring(4), from, to);
                return o;
            }
            if (upper.StartsWith("*IN"))
            {
                var ind = Indicators.Normalize(upper.Substring(3).Trim('(', ')'));
                if (!Indicators.IsValid(ind))
                {
                    Error(c.Line, from, to, $"*IN{ind}: '{ind}' is not an indicator.");
                    o.Kind = OpndKind.Invalid;
                    return o;
                }
                o.Kind = OpndKind.IndAlias;
                o.LiteralValue = ind;
                o.Length = 1;
                return o;
            }
            if (NumericLiteral.IsMatch(text))
            {
                o.Kind = OpndKind.NumLit;
                o.IsNumeric = true;
                o.LiteralValue = text.Replace(',', '.');
                var d = RpgDecimal.Parse(o.LiteralValue);
                o.Decimals = d.Scale;
                o.Length = Math.Max(1, text.Count(char.IsAsciiDigit));
                if (text.Length > 10) Warn(c.Line, from, to, "Numeric literals can be at most 10 characters.");
                return o;
            }

            var comma = text.IndexOf(',');
            var name = comma >= 0 ? text.Substring(0, comma) : text;
            if (name is "PAGE" || Regex.IsMatch(name, "^PAGE[1-9]$"))
            {
                if (Lookup(name) == null)
                    syms[name] = new Sym { Name = name, Kind = SymKind.Field, Numeric = true, Length = 4, Line = c.Line, StartCol = from, EndCol = to, Cs = "F_" + name };
            }
            var sym = Lookup(name);
            if (sym == null)
            {
                o.Kind = OpndKind.Name;
                return o;
            }
            o.Sym = sym;
            o.IsNumeric = sym.Numeric;
            o.Length = sym.Length;
            o.Decimals = sym.Decimals;
            if (sym.Kind == SymKind.Vector)
            {
                if (comma >= 0)
                {
                    o.Kind = OpndKind.VectorElem;
                    ResolveIndex(c, o, text.Substring(comma + 1), from, to);
                }
                else
                {
                    o.Kind = OpndKind.VectorWhole;
                }
                return o;
            }
            if (comma >= 0) Error(c.Line, from, to, $"{name} is not a vector, so it can't be indexed.");
            o.Kind = OpndKind.Field;
            return o;
        }

        void ResolveIndex(CalcSpec c, Operand o, string index, int from, int to)
        {
            if (int.TryParse(index, NumberStyles.None, CultureInfo.InvariantCulture, out var n))
            {
                if (n < 1 || (o.Sym != null && n > o.Sym.Count))
                    Error(c.Line, from, to, $"Index {n} is outside {o.Sym?.Name} (1-{o.Sym?.Count}).");
                o.IndexLiteral = n.ToString(CultureInfo.InvariantCulture);
                return;
            }
            var ix = Lookup(index);
            if (ix == null) Error(c.Line, from, to, $"Index field {index} is not defined.");
            else if (!ix.Numeric || ix.Kind == SymKind.Vector || ix.Decimals != 0) Error(c.Line, from, to, $"Index {index} must be a numeric field with no decimal positions.");
            o.IndexSym = ix;
        }

        // Resolves an operand that must be a data item, reporting undefined names
        Operand Data(CalcSpec c, string text, int from, int to, string what, bool required = true)
        {
            var o = Resolve(c, text, from, to);
            if (o.Kind == OpndKind.None && required) Error(c.Line, from, to, $"{c.Op} requires {what}.");
            else if (o.Kind == OpndKind.Name) { Error(c.Line, from, to, $"{text} is not defined."); o.Kind = OpndKind.Invalid; }
            return o;
        }

        Operand Target(CalcSpec c, string what = "a Result Field")
        {
            var o = Data(c, c.Result, ResFrom, ResTo, what);
            if (o.Kind is OpndKind.NumLit or OpndKind.CharLit or OpndKind.Figurative)
                Error(c.Line, ResFrom, ResTo, "The Result Field can't be a literal.");
            else if (o.Sym is { ReadOnly: true })
                Error(c.Line, ResFrom, ResTo, $"{o.Sym.Name} can't be changed by the program.");
            return o;
        }

        // C# expression for a data operand; `like` gives a figurative constant its type and length;
        // `loopIndex` selects the element of a whole array inside a generated element loop
        string Expr(Operand o, Operand? like = null, string? loopIndex = null)
        {
            switch (o.Kind)
            {
                case OpndKind.Field:
                    return o.Sym!.Cs;
                case OpndKind.VectorElem:
                    return $"{o.Sym!.Cs}.At({(o.IndexLiteral ?? o.IndexSym?.Cs ?? "1")})";
                case OpndKind.VectorWhole:
                    return o.Sym!.IsTable ? $"{o.Sym.Cs}.Current" : $"{o.Sym.Cs}.At({loopIndex ?? "1"})";
                case OpndKind.IndArray:
                    return $"IN.At({loopIndex ?? "1"})";
                case OpndKind.IndAlias:
                    return IndicatorAliasMember(o.LiteralValue);
                case OpndKind.NumLit:
                    return LiteralMember("N", $"new NumLiteral({CsString(o.LiteralValue)})", o.LiteralValue);
                case OpndKind.CharLit:
                    return LiteralMember("C", $"new CharLiteral({CsString(o.LiteralValue)})", "C:" + o.LiteralValue);
                case OpndKind.Figurative:
                    var numeric = like?.IsNumeric ?? false;
                    var length = Math.Max(1, like?.Length ?? 1);
                    return LiteralMember("Z", $"new Figurative({(numeric ? "true" : "false")}, {length})", $"Z:{numeric}:{length}");
                default:
                    return "null!";
            }
        }

        // the object passed for operands that may be a whole vector (DSPLY, DEBUG, MOVEA)
        string ObjectExpr(Operand o, Operand? like = null) => o.Kind switch
        {
            OpndKind.VectorWhole when !o.Sym!.IsTable => o.Sym.Cs,
            OpndKind.IndArray => "IN",
            OpndKind.None or OpndKind.Invalid => "null",
            _ => Expr(o, like)
        };

        string LiteralMember(string prefix, string init, string key)
        {
            if (!literalMembers.TryGetValue(key, out var name))
            {
                name = $"_{prefix}{literalMembers.Count}";
                literalMembers[key] = name;
                memberDecls.Add($"static readonly IRpgValue {name} = {init};");
            }
            return name;
        }

        string IndicatorAliasMember(string ind)
        {
            if (!indicatorAliases.TryGetValue(ind, out var name))
            {
                name = "_IN" + ind;
                indicatorAliases[ind] = name;
            }
            return name;
        }

        static string CsString(string s)
        {
            var sb = new StringBuilder("\"");
            foreach (var ch in s)
            {
                if (ch == '"' || ch == '\\') sb.Append('\\').Append(ch);
                else if (ch < 0x20 || ch > 0x7E) sb.Append($"\\u{(int)ch:X4}");
                else sb.Append(ch);
            }
            return sb.Append('"').ToString();
        }

        static string IndLit(string? ind) => ind == null ? "null" : CsString(ind);

        // ---- emission ----

        void Emit(CalcSpec? c, string code)
        {
            if (sourcePath != null && c != null)
                body.AppendLine($"#line {c.Line} \"{sourcePath}\"");
            body.AppendLine("        " + code);
        }

        void EmitLabel(CalcSpec? c, string label) => Emit(c, label + ": ;");

        // The conditioning expression for a line: its control level (total calculations) and
        // conditioning indicators; null when unconditioned
        string? Gate(CalcSpec c, string region)
        {
            var parts = new List<string>();
            if (region == "total" && c.ControlLevel.Length > 0 && c.ControlLevel != "SR")
                parts.Add($"Ind[{CsString(c.ControlLevel)}]");
            if (c.Conditions.Count > 0)
            {
                var groups = c.Conditions.Where(g => g.Count > 0)
                    .Select(g => string.Join(" && ", g.Select(i => (i.Not ? "!" : "") + $"Ind[{CsString(i.Indicator)}]")))
                    .ToList();
                if (groups.Count == 1) parts.Add(groups[0]);
                else if (groups.Count > 1) parts.Add(string.Join(" || ", groups.Select(g => $"({g})")));
            }
            return parts.Count == 0 ? null : string.Join(" && ", parts.Select(p => parts.Count > 1 && p.Contains("||") ? $"({p})" : p));
        }

        string Generate()
        {
            DefineSpecialWords();
            DefineVectors();
            DefineCalcFields();
            DefineDefnFields();
            CollectLabels();
            GenerateCalcs();

            var sb = new StringBuilder();
            sb.AppendLine("using System;");
            sb.AppendLine("using System.Collections.Generic;");
            sb.AppendLine("using RPGCompiler.Core.Classic;");
            sb.AppendLine($"namespace {ns}");
            sb.AppendLine("{");
            sb.AppendLine("    public sealed class ProgramGenerated : RpgProgram");
            sb.AppendLine("    {");
            sb.AppendLine("        readonly Stack<int> _ret = new Stack<int>();");
            foreach (var s in syms.Values.Where(s => s.Kind != SymKind.Special))
                sb.AppendLine($"        {(s.Kind == SymKind.Vector ? "RpgVector" : s.Numeric ? "NumField" : "CharField")} {s.Cs};");
            foreach (var a in indicatorAliases.Values)
                sb.AppendLine($"        IndicatorAlias {a};");
            for (int i = 0; i < loopVars; i++)
                sb.AppendLine($"        NumField _do{i} = new NumField(\"(DO index)\", 15, 0);");
            foreach (var m in memberDecls)
                sb.AppendLine("        " + m);
            sb.AppendLine();

            var o = src.Options;
            sb.AppendLine($"        public ProgramGenerated() : base(new ControlOptions {{ Debug = '{o.Debug}', InvertedPrint = '{o.InvertedPrint}', DateFormat = '{o.DateFormat}', Collating = '{o.Collating}', RunTimeError = '{o.RunTimeError}', HaltIndicator = '{o.HaltIndicator}', Dialect = '{o.Dialect}' }})");
            sb.AppendLine("        {");
            foreach (var s in syms.Values.Where(s => s.Kind != SymKind.Special))
            {
                var name = CsString(s.Name);
                sb.AppendLine(s.Kind == SymKind.Vector
                    ? $"            {s.Cs} = new RpgVector({name}, {s.Count}, {s.Length}, {(s.Numeric ? s.Decimals.ToString(CultureInfo.InvariantCulture) : "null")}, '{s.Sequence}');"
                    : s.Numeric ? $"            {s.Cs} = new NumField({name}, {s.Length}, {s.Decimals});"
                    : $"            {s.Cs} = new CharField({name}, {s.Length});");
            }
            foreach (var (ind, member) in indicatorAliases)
                sb.AppendLine($"            {member} = new IndicatorAlias(Ind, {CsString(ind)});");
            sb.AppendLine("        }");
            sb.AppendLine();

            GenerateInitialize(sb);

            sb.AppendLine("        protected override IEnumerable<(string Name, object Data)> DumpItems()");
            sb.AppendLine("        {");
            foreach (var s in syms.Values.Where(s => s.Kind != SymKind.Special))
                sb.AppendLine($"            yield return ({CsString(s.Name)}, {s.Cs});");
            sb.AppendLine("            yield break;");
            sb.AppendLine("        }");
            sb.AppendLine();

            sb.AppendLine("        protected override void Calcs(CalcPhase phase)");
            sb.AppendLine("        {");
            sb.Append(body);
            if (sourcePath != null) sb.AppendLine("#line default");
            sb.AppendLine("        }");
            sb.AppendLine();
            sb.AppendLine("        public static System.Threading.Tasks.Task RunAsync()");
            sb.AppendLine("        {");
            sb.AppendLine("            new ProgramGenerated().Run();");
            sb.AppendLine("            return System.Threading.Tasks.Task.CompletedTask;");
            sb.AppendLine("        }");
            sb.AppendLine("    }");
            sb.AppendLine("}");
            return sb.ToString();
        }

        // Compile-time vectors take the ** / VVECTOR data groups in Extension Specification order
        void GenerateInitialize(StringBuilder sb)
        {
            var compileTime = src.Extensions.Where(e => e.IsCompileTime && syms.ContainsKey(e.Name)).ToList();
            sb.AppendLine("        protected override void Initialize()");
            sb.AppendLine("        {");
            if (breakOnEntry)
                sb.AppendLine("            if (System.Diagnostics.Debugger.IsAttached) System.Diagnostics.Debugger.Break();");
            for (int i = 0; i < compileTime.Count; i++)
            {
                var e = compileTime[i];
                var records = i < src.CompileTimeData.Count ? src.CompileTimeData[i] : new List<string>();
                if (i >= src.CompileTimeData.Count)
                    Warn(e.Line, 33, 35, $"No compile-time data (** records) for {e.Name}; it is initialized to default values.");
                var alt = e.AltName.Length > 0 && syms.TryGetValue(e.AltName, out var a) ? a.Cs : "null";
                var array = string.Join(", ", records.Select(CsString));
                sb.AppendLine($"            RpgVector.LoadCompileTime(new string[] {{ {array} }}, {e.PerRecord}, {syms[e.Name].Cs}, {alt});");
            }
            if (src.CompileTimeData.Count > compileTime.Count)
                Warn(src.Calcs.LastOrDefault()?.Line ?? 1, 1, 2, $"There are {src.CompileTimeData.Count} compile-time data groups but only {compileTime.Count} compile-time vectors; the extra data is ignored.");
            sb.AppendLine("        }");
            sb.AppendLine();
        }
    }
}
