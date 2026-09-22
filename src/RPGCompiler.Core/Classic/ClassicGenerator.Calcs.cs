using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace RPGCompiler.Core.Classic
{
    public sealed partial class ClassicGenerator
    {
        // An open structured operation (IFxx, DO/DOUxx/DOWxx, a CASxx group or CASE)
        sealed class Block
        {
            public string Kind = "";
            public CalcSpec Opener = null!;
            public int Id;
            public string After => $"AFTER_{Id}";
            public string Top => $"TOP_{Id}";
            public string Else => $"ELSE_{Id}";
            public bool HasElse;
            public string? Index;       // DO
            public string? Condition;   // DOUxx: tested at END
            public Operand? Selector;   // CASE
            public List<(string cond, string label)> Labels = new();
            public string? ElseLabel;
            public List<(Operand value, string op, CalcSpec line)> PendingLabel = new();
            public bool SawLabel;
        }

        static readonly Dictionary<string, string> CondOps = new()
        {
            ["EQ"] = "==", ["NE"] = "!=", ["LT"] = "<", ["LE"] = "<=", ["GT"] = ">", ["GE"] = ">="
        };

        static readonly HashSet<string> NotYetSupported = new() { "CHAIN", "CLOSE", "DELET", "EXCPT", "FORCE", "READ", "READE", "READP", "SETLL", "EEXSR", "PARAM" };
        static readonly HashSet<string> OutOfScope = new() { "RECV", "SEND", "ZIP" };

        int labelSeq;
        int blockSeq;
        string[] regionOf = Array.Empty<string>();
        string?[] subOf = Array.Empty<string?>();
        readonly Dictionary<string, string?> labelSub = new(StringComparer.Ordinal);

        string NewLabel(string prefix) => $"{prefix}_{++labelSeq}";

        static bool IsTotalLevel(string level) => level == "LR" || (level.Length == 2 && level[0] == 'L' && char.IsAsciiDigit(level[1]));

        // Detail calculations come first, then total calculations (control level in columns 7-8),
        // then subroutines
        void AssignRegions()
        {
            var calcs = src.Calcs;
            regionOf = new string[calcs.Count];
            subOf = new string?[calcs.Count];
            var region = "detail";
            string? sub = null;
            for (int i = 0; i < calcs.Count; i++)
            {
                var c = calcs[i];
                if (c.Op == "BEGSR")
                {
                    if (sub != null) Error(c.Line, OpFrom, OpTo, $"BEGSR inside subroutine {sub}: subroutines can't be nested (missing ENDSR?).");
                    region = "sub";
                    sub = c.Factor1;
                }
                else if (region == "sub" && sub == null)
                {
                    Error(c.Line, OpFrom, OpTo, "Only subroutines (BEGSR ... ENDSR) can follow the first subroutine.");
                }
                else if (region == "detail" && IsTotalLevel(c.ControlLevel))
                {
                    region = "total";
                }
                else if (region == "total" && !IsTotalLevel(c.ControlLevel) && c.ControlLevel != "SR")
                {
                    Error(c.Line, 7, 8, "Detail calculations must come before total calculations (this line has no control level).");
                }
                if (region == "sub" && IsTotalLevel(c.ControlLevel))
                    Error(c.Line, 7, 8, "Subroutine lines must have SR, AN, OR or blank in columns 7-8.");
                if (region != "sub" && c.ControlLevel == "SR")
                    Error(c.Line, 7, 8, "SR is only valid inside a subroutine.");
                regionOf[i] = region;
                subOf[i] = sub;
                if (c.Op == "TAG" || (c.Op == "ENDSR" && c.Factor1.Length > 0)) labelSub[c.Factor1] = sub;
                if (c.Op == "ENDSR") sub = null;
            }
            if (sub != null)
                Error(calcs[^1].Line, OpFrom, OpTo, $"Subroutine {sub} has no ENDSR.");
        }

        void GenerateCalcs()
        {
            AssignRegions();
            var calcs = src.Calcs;
            var stack = new Stack<Block>();
            var current = "detail";
            var totalLabel = false;

            void CloseBlocks(CalcSpec at, string where)
            {
                while (stack.Count > 0)
                {
                    var b = stack.Pop();
                    Error(b.Opener.Line, OpFrom, OpTo, $"{b.Opener.Op} has no matching END before {where}.");
                    EmitLabel(null, b.After);
                }
            }

            Emit(null, "int _c = 0;");
            Emit(null, "if (phase == CalcPhase.Total) goto TOTAL_CALCS;");

            for (int i = 0; i < calcs.Count; i++)
            {
                var c = calcs[i];
                var region = regionOf[i];
                if (region != current)
                {
                    CloseBlocks(c, region == "total" ? "the total calculations" : "the subroutines");
                    Emit(null, "return;");
                    if (!totalLabel)
                    {
                        EmitLabel(null, "TOTAL_CALCS");
                        totalLabel = true;
                        if (region == "sub") Emit(null, "return;");
                    }
                    current = region;
                }
                i += GenerateOp(i, c, region, stack);
            }
            if (calcs.Count > 0) CloseBlocks(calcs[^1], "the end of the calculations");
            Emit(null, "return;");
            if (!totalLabel)
            {
                EmitLabel(null, "TOTAL_CALCS");
                Emit(null, "return;");
            }
            if (subroutines.Count > 0)
            {
                EmitLabel(null, "SR_RETURN");
                var cases = string.Join(" ", Enumerable.Range(0, returnPoints).Select(k => $"case {k}: goto R_{k};"));
                Emit(null, $"switch (_ret.Count > 0 ? _ret.Pop() : -1) {{ {cases} default: return; }}");
            }
        }

        // Generates one calculation; returns the number of following lines it consumed (ANDxx/ORxx)
        int GenerateOp(int i, CalcSpec c, string region, Stack<Block> stack)
        {
            var op = c.Op;
            var inSub = subOf[i] != null;

            if (op.Length >= 4 && op.StartsWith("IF") && CondOps.ContainsKey(op.Substring(2)))
                return OpenConditional(i, c, region, stack, "IF", op.Substring(2));
            if (op.Length == 5 && (op.StartsWith("DOU") || op.StartsWith("DOW")) && CondOps.ContainsKey(op.Substring(3)))
                return OpenConditional(i, c, region, stack, op.Substring(0, 3), op.Substring(3));
            if ((op.StartsWith("AND") && op.Length == 5 && CondOps.ContainsKey(op.Substring(3))) ||
                (op.StartsWith("OR") && op.Length == 4 && CondOps.ContainsKey(op.Substring(2))))
            {
                Error(c.Line, OpFrom, OpTo, $"{op} must directly follow an IFxx, DOUxx or DOWxx operation (or another ANDxx/ORxx).");
                return 0;
            }
            if (op.StartsWith("CAS") && op != "CASE" && (op == "CAS" || CondOps.ContainsKey(op.Substring(3))))
            {
                if (inSub) Error(c.Line, OpFrom, OpTo, "CASxx and CAS can't be used within subroutines.");
                CaseCall(c, region, stack, op == "CAS" ? null : op.Substring(3));
                return 0;
            }

            switch (op)
            {
                case "ADD": Arith(c, region, "Add"); break;
                case "SUB": Arith(c, region, "Sub"); break;
                case "MULT": Arith(c, region, "Mult"); break;
                case "DIV": Arith(c, region, "Div"); break;
                case "Z-ADD": ZeroArith(c, region, "ZAdd"); break;
                case "Z-SUB": ZeroArith(c, region, "ZSub"); break;
                case "MVR": Mvr(i, c, region); break;
                case "SQRT": Sqrt(c, region); break;
                case "XFOOT": Xfoot(c, region); break;
                case "COMP": Comp(c, region); break;
                case "TESTN": TestNZ(c, region, "TestN", "numeric", "leadingBlanks", "blank"); break;
                case "TESTZ": TestNZ(c, region, "TestZ", "plus", "minus", "other"); break;
                case "TESTB": Bits(c, region, "TestB"); break;
                case "BITON": Bits(c, region, "BitOn"); break;
                case "BITOF": Bits(c, region, "BitOf"); break;
                case "MOVE": MoveOp(c, region, "Move"); break;
                case "MOVEL": MoveOp(c, region, "MoveL"); break;
                case "MOVEA": MoveA(c, region); break;
                case "MHHZO": MoveZone(c, region, true, true); break;
                case "MHLZO": MoveZone(c, region, true, false); break;
                case "MLHZO": MoveZone(c, region, false, true); break;
                case "MLLZO": MoveZone(c, region, false, false); break;
                case "SETON": SetIndicators(c, region, true); break;
                case "SETOF": SetIndicators(c, region, false); break;
                case "GOTO": Goto(i, c, region); break;
                case "TAG":
                    NoConditions(c);
                    EmitLabel(c, "T_" + Sanitize(c.Factor1));
                    break;
                case "BEGSR":
                    NoConditions(c);
                    if (stack.Count > 0) Error(c.Line, OpFrom, OpTo, "BEGSR can't appear inside a structured operation.");
                    EmitLabel(c, "SR_" + Sanitize(c.Factor1));
                    break;
                case "ENDSR":
                    NoConditions(c);
                    while (stack.Count > 0)
                    {
                        var b = stack.Pop();
                        Error(b.Opener.Line, OpFrom, OpTo, $"{b.Opener.Op} has no matching END before ENDSR.");
                        EmitLabel(null, b.After);
                    }
                    if (c.Factor1.Length > 0) EmitLabel(c, "T_" + Sanitize(c.Factor1));
                    Emit(c, "goto SR_RETURN;");
                    break;
                case "EXSR": Exsr(c, region); break;
                case "ELSE": ElseOp(c, stack); break;
                case "END": EndOp(c, stack); break;
                case "DO": DoOp(c, region, stack); break;
                case "CASE": CaseOp(c, region, stack); break;
                case ":":
                case "THRU":
                case "OR":
                    CaseLabel(c, stack);
                    break;
                case "DSPLY": Dsply(c, region); break;
                case "DEBUG": DebugOp(c, region); break;
                case "DUMP":
                    {
                        var skip = BeginConditioned(c, region);
                        Emit(c, "Dump();");
                        EndConditioned(c, skip);
                        break;
                    }
                case "DEFN":
                    NoConditions(c);
                    break;
                case "LOKUP": Lokup(c, region); break;
                case "SORTA": Sorta(c, region); break;
                case "TIME": TimeOp(c, region); break;
                default:
                    if (NotYetSupported.Contains(op))
                        Warn(c.Line, OpFrom, OpTo, op is "EEXSR" or "PARAM"
                            ? $"{op} needs Library Specifications, which are not supported yet; the operation is skipped."
                            : $"{op} needs File Description and Input Specifications, which are not supported yet; the operation is skipped.");
                    else if (OutOfScope.Contains(op))
                        Error(c.Line, OpFrom, OpTo, $"{op} is specific to ClearPath MCP ({(op == "ZIP" ? "WFL job control" : "COMS remote files")}) and isn't supported.");
                    else
                        Error(c.Line, OpFrom, OpTo, $"Unknown operation code '{op}'.");
                    break;
            }
            return 0;
        }

        // ---- conditioning ----

        string? BeginConditioned(CalcSpec c, string region)
        {
            var gate = Gate(c, region);
            if (gate == null) return null;
            var skip = NewLabel("SKIP");
            Emit(c, $"if (!({gate})) goto {skip};");
            return skip;
        }

        void EndConditioned(CalcSpec c, string? skip)
        {
            if (skip != null) EmitLabel(c, skip);
        }

        void NoConditions(CalcSpec c)
        {
            if (c.Conditions.Count > 0)
                Error(c.Line, 9, 17, $"{c.Op} can't be conditioned by indicators (columns 9-17 must be blank).");
        }

        void NoResulting(CalcSpec c)
        {
            if (c.HasResulting)
                Error(c.Line, 54, 59, $"{c.Op} doesn't use resulting indicators (columns 54-59 must be blank).");
        }

        void NoHalfAdjust(CalcSpec c)
        {
            if (c.HalfAdjust) Error(c.Line, 53, 53, $"Half Adjust isn't allowed for {c.Op}.");
        }

        void Blank(CalcSpec c, string field, int from, int to, string what)
        {
            if (field.Length > 0) Error(c.Line, from, to, $"{what} must be blank for {c.Op}.");
        }

        void RequireNumeric(CalcSpec c, Operand o, int from, int to)
        {
            if (o.Kind is OpndKind.CharLit || (o.IsData && o.Kind != OpndKind.Figurative && !o.IsNumeric && o.Kind != OpndKind.Invalid))
                Error(c.Line, from, to, $"{c.Op} needs a numeric operand; {o.Text} is alphanumeric.");
        }

        void RequireAlpha(CalcSpec c, Operand o, int from, int to)
        {
            if (o.Kind is OpndKind.NumLit || (o.IsData && o.Kind != OpndKind.Figurative && o.IsNumeric))
                Error(c.Line, from, to, $"{c.Op} needs an alphanumeric operand; {o.Text} is numeric.");
        }

        void SameType(CalcSpec c, Operand a, Operand b)
        {
            if (a.Kind == OpndKind.Figurative || b.Kind == OpndKind.Figurative || !a.IsData || !b.IsData) return;
            if (a.IsNumeric != b.IsNumeric)
                Error(c.Line, F1From, F2To, $"Factor 1 and Factor 2 must be the same type ({a.Text} is {(a.IsNumeric ? "numeric" : "alphanumeric")}, {b.Text} is {(b.IsNumeric ? "numeric" : "alphanumeric")}).");
        }

        void NotWholeArray(CalcSpec c, Operand o, int from, int to)
        {
            if (o.IsWholeArray) Error(c.Line, from, to, $"{c.Op} can't use a whole array here; give an element index.");
        }

        // Emits `statement` once, or per element when an operand is a whole array: element-wise
        // across arrays up to the shortest, with scalar operands applied to every element
        void Elementwise(CalcSpec c, Operand[] factors, Operand result, Func<string[], string, string> statement, Operand? like = null)
        {
            var all = factors.Append(result).ToList();
            var arrays = all.Where(o => o.IsWholeArray).ToList();
            if (arrays.Count == 0)
            {
                Emit(c, statement(factors.Select(f => Expr(f, like ?? result)).ToArray(), Expr(result)));
                return;
            }
            if (!result.IsWholeArray)
            {
                Error(c.Line, ResFrom, ResTo, "When a factor is a whole array the Result Field must also be an array.");
                return;
            }
            var counts = arrays.Select(a => a.Kind == OpndKind.IndArray ? "99" : $"{a.Sym!.Cs}.Count").Distinct().ToList();
            var n = counts.Count == 1 ? counts[0] : counts.Aggregate((x, y) => $"Math.Min({x}, {y})");
            var args = factors.Select(f => Expr(f, like ?? result, "_i")).ToArray();
            Emit(c, $"for (int _i = 1; _i <= {n}; _i++) {{ {statement(args, Expr(result, null, "_i"))} }}");
        }

        string Ri(CalcSpec c) => $"{IndLit(c.Resulting[0])}, {IndLit(c.Resulting[1])}, {IndLit(c.Resulting[2])}";

        // ---- arithmetic ----

        void Arith(CalcSpec c, string region, string method)
        {
            var r = Target(c);
            var f1 = c.Factor1.Length == 0 ? r : Data(c, c.Factor1, F1From, F1To, "Factor 1");
            var f2 = Data(c, c.Factor2, F2From, F2To, "Factor 2");
            RequireNumeric(c, f1, F1From, F1To);
            RequireNumeric(c, f2, F2From, F2To);
            RequireNumeric(c, r, ResFrom, ResTo);
            if (r.IsWholeArray && c.HasResulting) Error(c.Line, 54, 59, "Resulting indicators can't be used when the Result Field is a whole array.");
            var skip = BeginConditioned(c, region);
            var h = c.HalfAdjust ? "true" : "false";
            Elementwise(c, new[] { f1, f2 }, r, (a, res) => $"{method}({a[0]}, {a[1]}, {res}, {h});");
            if (c.HasResulting && !r.IsWholeArray) Emit(c, $"SetStatus({Expr(r)}, {Ri(c)});");
            EndConditioned(c, skip);
        }

        void ZeroArith(CalcSpec c, string region, string method)
        {
            Blank(c, c.Factor1, F1From, F1To, "Factor 1");
            var r = Target(c);
            var f2 = Data(c, c.Factor2, F2From, F2To, "Factor 2");
            RequireNumeric(c, f2, F2From, F2To);
            RequireNumeric(c, r, ResFrom, ResTo);
            var skip = BeginConditioned(c, region);
            var h = c.HalfAdjust ? "true" : "false";
            Elementwise(c, new[] { f2 }, r, (a, res) => $"{method}({a[0]}, {res}, {h});");
            if (c.HasResulting && !r.IsWholeArray) Emit(c, $"SetStatus({Expr(r)}, {Ri(c)});");
            EndConditioned(c, skip);
        }

        void Mvr(int i, CalcSpec c, string region)
        {
            Blank(c, c.Factor1, F1From, F1To, "Factor 1");
            Blank(c, c.Factor2, F2From, F2To, "Factor 2");
            NoHalfAdjust(c);
            var r = Target(c);
            RequireNumeric(c, r, ResFrom, ResTo);
            NotWholeArray(c, r, ResFrom, ResTo);
            var prev = i > 0 ? src.Calcs[i - 1] : null;
            if (prev?.Op != "DIV")
                Error(c.Line, OpFrom, OpTo, "MVR must immediately follow a DIV operation.");
            else if (Resolve(prev, prev.Result, ResFrom, ResTo).IsWholeArray)
                Error(c.Line, OpFrom, OpTo, "MVR can't follow a DIV whose Result Field is a whole array.");
            var skip = BeginConditioned(c, region);
            Emit(c, $"Mvr({Expr(r)});");
            if (c.HasResulting) Emit(c, $"SetStatus({Expr(r)}, {Ri(c)});");
            EndConditioned(c, skip);
        }

        void Sqrt(CalcSpec c, string region)
        {
            Blank(c, c.Factor1, F1From, F1To, "Factor 1");
            NoHalfAdjust(c);
            var r = Target(c);
            var f2 = Data(c, c.Factor2, F2From, F2To, "Factor 2");
            RequireNumeric(c, f2, F2From, F2To);
            RequireNumeric(c, r, ResFrom, ResTo);
            var skip = BeginConditioned(c, region);
            Elementwise(c, new[] { f2 }, r, (a, res) => $"Sqrt({a[0]}, {res});");
            if (c.HasResulting && !r.IsWholeArray) Emit(c, $"SetStatus({Expr(r)}, {Ri(c)});");
            EndConditioned(c, skip);
        }

        void Xfoot(CalcSpec c, string region)
        {
            Blank(c, c.Factor1, F1From, F1To, "Factor 1");
            var r = Target(c);
            var f2 = Data(c, c.Factor2, F2From, F2To, "Factor 2 (the array to sum)");
            if (f2.Kind != OpndKind.VectorWhole || f2.Sym!.IsTable)
                Error(c.Line, F2From, F2To, "XFOOT's Factor 2 must be an unindexed array name.");
            RequireNumeric(c, f2, F2From, F2To);
            RequireNumeric(c, r, ResFrom, ResTo);
            NotWholeArray(c, r, ResFrom, ResTo);
            var skip = BeginConditioned(c, region);
            if (f2.Sym != null) Emit(c, $"Xfoot({f2.Sym.Cs}, {Expr(r)}, {(c.HalfAdjust ? "true" : "false")});");
            if (c.HasResulting) Emit(c, $"SetStatus({Expr(r)}, {Ri(c)});");
            EndConditioned(c, skip);
        }

        // ---- comparison and tests ----

        void Comp(CalcSpec c, string region)
        {
            Blank(c, c.Result, ResFrom, ResTo, "The Result Field");
            NoHalfAdjust(c);
            var f1 = Data(c, c.Factor1, F1From, F1To, "Factor 1");
            var f2 = Data(c, c.Factor2, F2From, F2To, "Factor 2");
            NotWholeArray(c, f1, F1From, F1To);
            NotWholeArray(c, f2, F2From, F2To);
            SameType(c, f1, f2);
            if (!c.HasResulting) Error(c.Line, 54, 59, "COMP needs at least one resulting indicator (columns 54-59).");
            var skip = BeginConditioned(c, region);
            Emit(c, $"SetCompare(Compare({Expr(f1, f2)}, {Expr(f2, f1)}), {Ri(c)});");
            EndConditioned(c, skip);
        }

        void TestNZ(CalcSpec c, string region, string method, string a, string b, string d)
        {
            Blank(c, c.Factor1, F1From, F1To, "Factor 1");
            Blank(c, c.Factor2, F2From, F2To, "Factor 2");
            var r = Data(c, c.Result, ResFrom, ResTo, "a Result Field");
            NotWholeArray(c, r, ResFrom, ResTo);
            if (method == "TestN") RequireAlpha(c, r, ResFrom, ResTo);
            if (method == "TestZ" && r.IsNumeric && c.Resulting[2] != null)
                Error(c.Line, 58, 59, "TESTZ of a numeric field can't use the zero indicator (columns 58-59).");
            if (!c.HasResulting) Error(c.Line, 54, 59, $"{c.Op} needs at least one resulting indicator (columns 54-59).");
            var skip = BeginConditioned(c, region);
            Emit(c, $"{{ var _t = {method}({Expr(r)}); SetResulting({IndLit(c.Resulting[0])}, _t.{a}, {IndLit(c.Resulting[1])}, _t.{b}, {IndLit(c.Resulting[2])}, _t.{d}); }}");
            EndConditioned(c, skip);
        }

        // BITON / BITOF / TESTB: Factor 2 is bit numbers in a literal ('017') or a 1-byte field
        void Bits(CalcSpec c, string region, string method)
        {
            Blank(c, c.Factor1, F1From, F1To, "Factor 1");
            var r = method == "TestB" ? Data(c, c.Result, ResFrom, ResTo, "a Result Field") : Target(c);
            RequireAlpha(c, r, ResFrom, ResTo);
            NotWholeArray(c, r, ResFrom, ResTo);
            if (r.IsData && r.Length != 1) Error(c.Line, ResFrom, ResTo, $"{c.Op}'s Result Field must be a 1-byte alphanumeric field.");
            var f2 = Resolve(c, c.Factor2, F2From, F2To);
            string mask;
            if (f2.Kind == OpndKind.CharLit)
            {
                if (!f2.LiteralValue.All(ch => ch >= '0' && ch <= '7'))
                    Error(c.Line, F2From, F2To, "Bit numbers must be digits 0 through 7, e.g. '017'.");
                mask = $"BitMask({CsString(f2.LiteralValue)})";
            }
            else if (f2.IsData && !f2.IsNumeric && f2.Length == 1 && f2.Kind != OpndKind.Figurative)
            {
                mask = $"BitMask({Expr(f2)})";
            }
            else
            {
                Error(c.Line, F2From, F2To, $"{c.Op}'s Factor 2 must be bit numbers in apostrophes or a 1-byte alphanumeric field.");
                mask = "0";
            }
            if (method == "TestB")
            {
                if (!c.HasResulting) Error(c.Line, 54, 59, "TESTB needs at least one resulting indicator (columns 54-59).");
            }
            else NoResulting(c);
            var skip = BeginConditioned(c, region);
            Emit(c, method == "TestB"
                ? $"{{ var _t = TestB({mask}, {Expr(r)}); SetResulting({IndLit(c.Resulting[0])}, _t.allOff, {IndLit(c.Resulting[1])}, _t.mixed, {IndLit(c.Resulting[2])}, _t.allOn); }}"
                : $"{method}({mask}, {Expr(r)});");
            EndConditioned(c, skip);
        }

        // ---- moves ----

        void MoveOp(CalcSpec c, string region, string method)
        {
            Blank(c, c.Factor1, F1From, F1To, "Factor 1");
            NoHalfAdjust(c);
            var r = Target(c);
            var f2 = Data(c, c.Factor2, F2From, F2To, "Factor 2");
            if (f2.Kind == OpndKind.CharLit && c.Factor2.StartsWith("@") && r.IsNumeric)
                Error(c.Line, F2From, F2To, "Hexadecimal literals can't be moved into a numeric Result Field.");
            var skip = BeginConditioned(c, region);
            Elementwise(c, new[] { f2 }, r, (a, res) => $"{method}({a[0]}, {res});");
            if (c.HasResulting && !r.IsWholeArray) Emit(c, $"SetStatus({Expr(r)}, {Ri(c)});");
            EndConditioned(c, skip);
        }

        void MoveA(CalcSpec c, string region)
        {
            Blank(c, c.Factor1, F1From, F1To, "Factor 1");
            NoHalfAdjust(c);
            NoResulting(c);
            var r = Target(c);
            var f2 = Data(c, c.Factor2, F2From, F2To, "Factor 2");
            bool IsArray(Operand o) => o.Kind is OpndKind.VectorWhole or OpndKind.VectorElem or OpndKind.IndArray && !(o.Sym?.IsTable ?? false);
            if (!IsArray(r) && !IsArray(f2))
                Error(c.Line, F2From, ResTo, "MOVEA needs an array in Factor 2 or the Result Field.");
            if (f2.Sym is { IsTable: true } || r.Sym is { IsTable: true })
                Error(c.Line, F2From, ResTo, "MOVEA can't use tables.");
            (string obj, string start) Side(Operand o) => o.Kind switch
            {
                OpndKind.VectorWhole => (o.Sym!.Cs, "1"),
                OpndKind.IndArray => ("IN", "1"),
                OpndKind.VectorElem => (o.Sym!.Cs, o.IndexLiteral ?? $"{o.IndexSym?.Cs}.Number.ToInt32()"),
                _ => (Expr(o, r), "1")
            };
            var (so, ss) = Side(f2);
            var (ro, rs) = Side(r);
            var skip = BeginConditioned(c, region);
            Emit(c, $"MoveA({so}, {ss}, {ro}, {rs});");
            EndConditioned(c, skip);
        }

        void MoveZone(CalcSpec c, string region, bool fromHigh, bool toHigh)
        {
            Blank(c, c.Factor1, F1From, F1To, "Factor 1");
            NoHalfAdjust(c);
            NoResulting(c);
            var r = Target(c);
            var f2 = Data(c, c.Factor2, F2From, F2To, "Factor 2");
            if (f2.Kind == OpndKind.Figurative) Error(c.Line, F2From, F2To, $"Figurative constants aren't allowed in Factor 2 of {c.Op}.");
            if (fromHigh) RequireAlpha(c, f2, F2From, F2To);
            if (toHigh) RequireAlpha(c, r, ResFrom, ResTo);
            var skip = BeginConditioned(c, region);
            Elementwise(c, new[] { f2 }, r, (a, res) => $"MoveZone({a[0]}, {(fromHigh ? "true" : "false")}, {res}, {(toHigh ? "true" : "false")});");
            EndConditioned(c, skip);
        }

        // ---- indicators and branching ----

        void SetIndicators(CalcSpec c, string region, bool on)
        {
            Blank(c, c.Factor1, F1From, F1To, "Factor 1");
            Blank(c, c.Factor2, F2From, F2To, "Factor 2");
            Blank(c, c.Result, ResFrom, ResTo, "The Result Field");
            if (!c.HasResulting) Error(c.Line, 54, 59, $"{c.Op} needs the indicators to set in columns 54-59.");
            foreach (var (ind, k) in c.Resulting.Select((ind, k) => (ind, k)))
                if (ind is "1P" or "MR" || (ind != null && ind.StartsWith("O")))
                    Error(c.Line, 54 + 2 * k, 55 + 2 * k, $"{c.Op} can't set the {ind} indicator.");
            var skip = BeginConditioned(c, region);
            foreach (var ind in c.Resulting.Where(r => r != null).Distinct())
                Emit(c, $"Ind[{CsString(ind!)}] = {(on ? "true" : "false")};");
            EndConditioned(c, skip);
        }

        void Goto(int i, CalcSpec c, string region)
        {
            Blank(c, c.Factor1, F1From, F1To, "Factor 1");
            NoResulting(c);
            if (!labels.ContainsKey(c.Factor2))
            {
                Error(c.Line, F2From, F2To, c.Factor2.Length == 0 ? "GOTO needs a label in Factor 2." : $"Label {c.Factor2} is not defined (use TAG).");
                return;
            }
            var skip = BeginConditioned(c, region);
            var fromSub = subOf[i];
            labelSub.TryGetValue(c.Factor2, out var toSub);
            // leaving a subroutine for the mainline abandons the subroutine call(s)
            if (fromSub != null && toSub == null) Emit(c, "_ret.Clear();");
            else if (fromSub != null && toSub != fromSub)
                Warn(c.Line, F2From, F2To, $"Branching from subroutine {fromSub} into subroutine {toSub} has unpredictable results.");
            Emit(c, $"goto T_{Sanitize(c.Factor2)};");
            EndConditioned(c, skip);
        }

        void EmitCall(CalcSpec c, string sub)
        {
            var k = returnPoints++;
            Emit(c, $"_ret.Push({k}); goto SR_{Sanitize(sub)};");
            EmitLabel(c, $"R_{k}");
        }

        void Exsr(CalcSpec c, string region)
        {
            Blank(c, c.Factor1, F1From, F1To, "Factor 1");
            Blank(c, c.Result, ResFrom, ResTo, "The Result Field");
            NoResulting(c);
            if (!subroutines.ContainsKey(c.Factor2))
            {
                Error(c.Line, F2From, F2To, c.Factor2.Length == 0 ? "EXSR needs the subroutine name in Factor 2." : $"Subroutine {c.Factor2} is not defined (use BEGSR).");
                return;
            }
            var skip = BeginConditioned(c, region);
            EmitCall(c, c.Factor2);
            EndConditioned(c, skip);
        }

        // ---- structured operations ----

        Block NewBlock(string kind, CalcSpec c) => new() { Kind = kind, Opener = c, Id = ++blockSeq };

        string CompareExpr(CalcSpec c, string code)
        {
            var f1 = Data(c, c.Factor1, F1From, F1To, "Factor 1");
            var f2 = Data(c, c.Factor2, F2From, F2To, "Factor 2");
            NotWholeArray(c, f1, F1From, F1To);
            NotWholeArray(c, f2, F2From, F2To);
            SameType(c, f1, f2);
            return $"Compare({Expr(f1, f2)}, {Expr(f2, f1)}) {CondOps[code]} 0";
        }

        // IFxx / DOUxx / DOWxx plus the ANDxx/ORxx lines that follow, as one condition in
        // disjunctive normal form (ORxx starts a new group of ANDed comparisons)
        int OpenConditional(int i, CalcSpec c, string region, Stack<Block> stack, string kind, string code)
        {
            Blank(c, c.Result, ResFrom, ResTo, "The Result Field");
            NoResulting(c);
            var groups = new List<List<string>> { new() { CompareExpr(c, code) } };
            var consumed = 0;
            for (int j = i + 1; j < src.Calcs.Count; j++)
            {
                var n = src.Calcs[j];
                var isAnd = n.Op.Length == 5 && n.Op.StartsWith("AND") && CondOps.ContainsKey(n.Op.Substring(3));
                var isOr = n.Op.Length == 4 && n.Op.StartsWith("OR") && CondOps.ContainsKey(n.Op.Substring(2));
                if (!isAnd && !isOr) break;
                NoConditions(n);
                Blank(n, n.Result, ResFrom, ResTo, "The Result Field");
                NoResulting(n);
                var cmp = CompareExpr(n, n.Op.Substring(isAnd ? 3 : 2));
                if (isAnd) groups[^1].Add(cmp);
                else groups.Add(new List<string> { cmp });
                consumed++;
            }
            var condition = string.Join(" || ", groups.Select(g => g.Count == 1 ? g[0] : "(" + string.Join(" && ", g) + ")"));
            var b = NewBlock(kind, c);
            var gate = Gate(c, region);
            if (gate != null) Emit(c, $"if (!({gate})) goto {b.After};");
            switch (kind)
            {
                case "IF":
                    Emit(c, $"if (!({condition})) goto {b.Else};");
                    break;
                case "DOW":
                    EmitLabel(c, b.Top);
                    Emit(c, $"if (!({condition})) goto {b.After};");
                    break;
                case "DOU":
                    EmitLabel(c, b.Top);
                    b.Condition = condition;
                    break;
            }
            stack.Push(b);
            return consumed;
        }

        void DoOp(CalcSpec c, string region, Stack<Block> stack)
        {
            NoResulting(c);
            var start = c.Factor1.Length > 0 ? Data(c, c.Factor1, F1From, F1To, "Factor 1") : null;
            var limit = c.Factor2.Length > 0 ? Data(c, c.Factor2, F2From, F2To, "Factor 2") : null;
            foreach (var (o, from, to) in new[] { (start, F1From, F1To), (limit, F2From, F2To) })
                if (o != null && (o.IsWholeArray || (o.IsData && (!o.IsNumeric || o.Decimals != 0))))
                    Error(c.Line, from, to, "DO's starting and limit values must be numeric with no decimal positions.");
            string index;
            if (c.Result.Length > 0)
            {
                var r = Target(c, "an index field");
                if (r.IsData && (!r.IsNumeric || r.Decimals != 0 || r.IsWholeArray))
                    Error(c.Line, ResFrom, ResTo, "DO's index must be a numeric field with no decimal positions.");
                index = Expr(r);
            }
            else
            {
                index = $"_do{loopVars++}";
            }
            var one = new Operand { Kind = OpndKind.NumLit, LiteralValue = "1", IsNumeric = true, Length = 1 };
            var b = NewBlock("DO", c);
            b.Index = index;
            var gate = Gate(c, region);
            if (gate != null) Emit(c, $"if (!({gate})) goto {b.After};");
            Emit(c, $"ZAdd({Expr(start ?? one)}, {index}, false);");
            EmitLabel(c, b.Top);
            Emit(c, $"if (Compare({index}, {Expr(limit ?? one)}) > 0) goto {b.After};");
            stack.Push(b);
        }

        void ElseOp(CalcSpec c, Stack<Block> stack)
        {
            NoConditions(c);
            if (stack.Count == 0 || stack.Peek().Kind != "IF" || stack.Peek().HasElse)
            {
                Error(c.Line, OpFrom, OpTo, "ELSE without a matching IFxx.");
                return;
            }
            var b = stack.Peek();
            b.HasElse = true;
            Emit(c, $"goto {b.After};");
            EmitLabel(c, b.Else);
        }

        void EndOp(CalcSpec c, Stack<Block> stack)
        {
            NoResulting(c);
            if (stack.Count == 0)
            {
                Error(c.Line, OpFrom, OpTo, "END without a matching IFxx, DO, DOUxx, DOWxx, CASxx or CASE.");
                return;
            }
            var b = stack.Pop();
            // END's conditioning indicators decide whether a DO loop repeats
            var gate = GateIndicators(c);
            if (b.Kind is not ("DO" or "DOU" or "DOW") && c.Conditions.Count > 0)
                Error(c.Line, 9, 17, $"The END of {b.Opener.Op} can't be conditioned by indicators.");
            if (b.Kind != "DO" && c.Factor2.Length > 0)
                Error(c.Line, F2From, F2To, "Only the END of a DO can have an increment in Factor 2.");
            switch (b.Kind)
            {
                case "IF":
                    if (!b.HasElse) EmitLabel(c, b.Else);
                    break;
                case "DO":
                    {
                        if (gate != null) Emit(c, $"if (!({gate})) goto {b.After};");
                        var inc = c.Factor2.Length > 0 ? Data(c, c.Factor2, F2From, F2To, "an increment") : null;
                        if (inc != null && inc.IsData && (!inc.IsNumeric || inc.Decimals != 0))
                            Error(c.Line, F2From, F2To, "The DO increment must be numeric with no decimal positions.");
                        var one = new Operand { Kind = OpndKind.NumLit, LiteralValue = "1", IsNumeric = true, Length = 1 };
                        Emit(c, $"Add({b.Index}, {Expr(inc ?? one)}, {b.Index}, false);");
                        Emit(c, $"goto {b.Top};");
                        break;
                    }
                case "DOU":
                    if (gate != null) Emit(c, $"if (!({gate})) goto {b.After};");
                    Emit(c, $"if (!({b.Condition})) goto {b.Top};");
                    break;
                case "DOW":
                    Emit(c, gate != null ? $"if ({gate}) goto {b.Top};" : $"goto {b.Top};");
                    break;
                case "CASE":
                    if (b.PendingLabel.Count > 0)
                        Error(b.PendingLabel[^1].line.Line, OpFrom, OpTo, "An incomplete CASE label (THRU/OR must be followed by another value ending in ':').");
                    Emit(c, $"goto {b.After};");
                    EmitLabel(c, $"DISPATCH_{b.Id}");
                    foreach (var (cond, label) in b.Labels)
                        Emit(c, $"if ({cond}) goto {label};");
                    if (b.ElseLabel != null) Emit(c, $"goto {b.ElseLabel};");
                    else Emit(c, "RuntimeError(\"CASE: NO CASE LABEL MATCHES THE SELECTION VARIABLE\");");
                    break;
            }
            EmitLabel(c, b.After);
        }

        string? GateIndicators(CalcSpec c)
        {
            if (c.Conditions.Count == 0) return null;
            var groups = c.Conditions.Where(g => g.Count > 0)
                .Select(g => string.Join(" && ", g.Select(i => (i.Not ? "!" : "") + $"Ind[{CsString(i.Indicator)}]")))
                .ToList();
            return groups.Count == 1 ? groups[0] : string.Join(" || ", groups.Select(g => $"({g})"));
        }

        // CASxx / CAS: consecutive lines form one group closed by END; the first satisfied case
        // calls its subroutine and leaves the group
        void CaseCall(CalcSpec c, string region, Stack<Block> stack, string? code)
        {
            if (stack.Count == 0 || stack.Peek().Kind != "CASGRP")
                stack.Push(NewBlock("CASGRP", c));
            var b = stack.Peek();
            if (!subroutines.ContainsKey(c.Result))
            {
                Error(c.Line, ResFrom, ResTo, c.Result.Length == 0 ? $"{c.Op} needs the subroutine name in the Result Field." : $"Subroutine {c.Result} is not defined (use BEGSR).");
                return;
            }
            var next = NewLabel("NEXT");
            var gate = Gate(c, region);
            if (gate != null) Emit(c, $"if (!({gate})) goto {next};");
            if (code != null)
            {
                var f1 = Data(c, c.Factor1, F1From, F1To, "Factor 1");
                var f2 = Data(c, c.Factor2, F2From, F2To, "Factor 2");
                NotWholeArray(c, f1, F1From, F1To);
                NotWholeArray(c, f2, F2From, F2To);
                SameType(c, f1, f2);
                Emit(c, $"_c = Compare({Expr(f1, f2)}, {Expr(f2, f1)});");
                if (c.HasResulting) Emit(c, $"SetCompare(_c, {Ri(c)});");
                Emit(c, $"if (!(_c {CondOps[code]} 0)) goto {next};");
            }
            else
            {
                Blank(c, c.Factor1, F1From, F1To, "Factor 1");
                Blank(c, c.Factor2, F2From, F2To, "Factor 2");
                NoResulting(c);
            }
            EmitCall(c, c.Result);
            Emit(c, $"goto {b.After};");
            EmitLabel(c, next);
        }

        void CaseOp(CalcSpec c, string region, Stack<Block> stack)
        {
            Blank(c, c.Factor1, F1From, F1To, "Factor 1");
            Blank(c, c.Result, ResFrom, ResTo, "The Result Field");
            NoResulting(c);
            var selector = Data(c, c.Factor2, F2From, F2To, "the selection variable in Factor 2");
            NotWholeArray(c, selector, F2From, F2To);
            var b = NewBlock("CASE", c);
            b.Selector = selector;
            var gate = Gate(c, region);
            if (gate != null) Emit(c, $"if (!({gate})) goto {b.After};");
            Emit(c, $"goto DISPATCH_{b.Id};");
            stack.Push(b);
        }

        // CASE labels: 'value' followed by ':' (a label), THRU (a range with the next value) or
        // OR (an alternative); *ELSE : for the default
        void CaseLabel(CalcSpec c, Stack<Block> stack)
        {
            if (stack.Count == 0 || stack.Peek().Kind != "CASE")
            {
                Error(c.Line, OpFrom, OpTo, $"'{c.Op}' is a CASE label operation and must be inside a CASE group.");
                return;
            }
            var b = stack.Peek();
            if (c.Conditions.Count > 0) Error(c.Line, 9, 17, "CASE labels can't be conditioned by indicators.");
            Blank(c, c.Factor2, F2From, ResTo, "Columns 33-59");
            NoResulting(c);
            if (c.Factor1.Equals("*ELSE", StringComparison.OrdinalIgnoreCase))
            {
                if (c.Op != ":") Error(c.Line, OpFrom, OpTo, "*ELSE must be followed by ':'.");
                if (b.ElseLabel != null) Error(c.Line, F1From, F1To, "Only one *ELSE is allowed in a CASE group.");
                Emit(c, $"goto {b.After};");
                b.ElseLabel = NewLabel($"CASEELSE_{b.Id}");
                EmitLabel(c, b.ElseLabel);
                return;
            }
            var value = Resolve(c, c.Factor1, F1From, F1To);
            if (value.Kind is not (OpndKind.NumLit or OpndKind.CharLit or OpndKind.Figurative))
                Error(c.Line, F1From, F1To, "A CASE label must be a literal or figurative constant.");
            else if (b.Selector != null) SameType(c, b.Selector, value);
            b.PendingLabel.Add((value, c.Op, c));
            if (c.Op != ":") return;

            var parts = b.PendingLabel;
            var conds = new List<string>();
            var sel = b.Selector!;
            for (int k = 0; k < parts.Count; k++)
            {
                if (parts[k].op == "THRU" && k + 1 < parts.Count)
                {
                    conds.Add($"(Compare({Expr(sel)}, {Expr(parts[k].value, sel)}) >= 0 && Compare({Expr(sel)}, {Expr(parts[k + 1].value, sel)}) <= 0)");
                    k++;
                }
                else
                {
                    conds.Add($"Compare({Expr(sel)}, {Expr(parts[k].value, sel)}) == 0");
                }
            }
            b.PendingLabel = new();
            var label = NewLabel($"CASEBODY_{b.Id}");
            b.Labels.Add((string.Join(" || ", conds), label));
            Emit(c, $"goto {b.After};");
            EmitLabel(c, label);
        }

        // ---- other operations ----

        void Dsply(CalcSpec c, string region)
        {
            NoHalfAdjust(c);
            NoResulting(c);
            if (c.Factor2.Length == 0) Warn(c.Line, F2From, F2To, "DSPLY names the display file in Factor 2.");
            var f1 = c.Factor1.Length > 0 ? Data(c, c.Factor1, F1From, F1To, "Factor 1") : null;
            var r = c.Result.Length > 0 ? Target(c) : null;
            if (f1 == null && r == null) Error(c.Line, F1From, ResTo, "DSPLY needs Factor 1, a Result Field, or both.");
            if (f1?.Kind == OpndKind.Figurative) Error(c.Line, F1From, F1To, "Figurative constants aren't allowed in Factor 1 of DSPLY.");
            var skip = BeginConditioned(c, region);
            Emit(c, $"Dsply({(f1 == null ? "null" : ObjectExpr(f1))}, {(r == null ? "null" : ObjectExpr(r))});");
            EndConditioned(c, skip);
        }

        void DebugOp(CalcSpec c, string region)
        {
            NoResulting(c);
            if (c.Factor2.Length == 0) Error(c.Line, F2From, F2To, "DEBUG names its output file in Factor 2.");
            var f1 = c.Factor1.Length > 0 ? Data(c, c.Factor1, F1From, F1To, "Factor 1") : null;
            if (f1?.Kind == OpndKind.Figurative) Error(c.Line, F1From, F1To, "Figurative constants aren't allowed in Factor 1 of DEBUG.");
            if (f1 is { IsWholeArray: true }) Error(c.Line, F1From, F1To, "DEBUG's Factor 1 can't be a whole array.");
            var r = c.Result.Length > 0 ? Data(c, c.Result, ResFrom, ResTo, "a Result Field") : null;
            // DEBUG is compiled only when column 15 of the Control Specification is 1
            if (src.Options.Debug != '1') return;
            var skip = BeginConditioned(c, region);
            Emit(c, $"Debug({(f1 == null ? "null" : Expr(f1))}, {(r == null ? "null" : ObjectExpr(r))}, {CsString(c.Result)});");
            EndConditioned(c, skip);
        }

        void Lokup(CalcSpec c, string region)
        {
            NoHalfAdjust(c);
            var word = Data(c, c.Factor1, F1From, F1To, "the search word in Factor 1");
            var vec = Data(c, c.Factor2, F2From, F2To, "the vector to search in Factor 2");
            if (vec.Kind is not (OpndKind.VectorWhole or OpndKind.VectorElem) || vec.Sym == null)
            {
                Error(c.Line, F2From, F2To, "LOKUP's Factor 2 must be a vector name.");
                return;
            }
            if (word.IsData && word.Kind != OpndKind.Figurative)
            {
                SameType(c, word, vec);
                if (word.Length != vec.Sym.Length)
                    Warn(c.Line, F1From, F1To, $"The search word should be the same length as the elements of {vec.Sym.Name} ({vec.Sym.Length}).");
            }
            Operand? related = null;
            if (c.Result.Length > 0)
            {
                related = Data(c, c.Result, ResFrom, ResTo, "a related table");
                if (related.Kind != OpndKind.VectorWhole || related.Sym is not { IsTable: true })
                    Error(c.Line, ResFrom, ResTo, "The Result Field of a two-vector LOKUP must be a table name.");
            }
            var (hi, lo, eq) = (c.Resulting[0], c.Resulting[1], c.Resulting[2]);
            if (!c.HasResulting) Error(c.Line, 54, 59, "LOKUP needs resulting indicators (columns 54-59) to say what to search for.");
            if (hi != null && lo != null) Error(c.Line, 54, 57, "LOKUP can search for high or low, not both (one of two indicators must be equal).");
            if ((hi != null || lo != null) && vec.Sym.Sequence == ' ')
                Error(c.Line, 54, 57, $"High/low searches need {vec.Sym.Name} declared in ascending or descending sequence (Extension Specifications column 45).");
            string start = "1", indexField = "null";
            if (vec.Kind == OpndKind.VectorElem)
            {
                if (vec.IndexLiteral != null) start = vec.IndexLiteral;
                else if (vec.IndexSym != null) { start = $"{vec.IndexSym.Cs}.Number.ToInt32()"; indexField = vec.IndexSym.Cs; }
            }
            var skip = BeginConditioned(c, region);
            Emit(c, $"{{ var _r = Lokup({Expr(word, vec)}, {vec.Sym.Cs}, {start}, {indexField}, {(related?.Sym?.Cs ?? "null")}, {(hi != null ? "true" : "false")}, {(lo != null ? "true" : "false")}, {(eq != null ? "true" : "false")}); SetResulting({IndLit(hi)}, _r == 1, {IndLit(lo)}, _r == -1, {IndLit(eq)}, _r == 0); }}");
            EndConditioned(c, skip);
        }

        void Sorta(CalcSpec c, string region)
        {
            Blank(c, c.Factor1, F1From, F1To, "Factor 1");
            Blank(c, c.Result, ResFrom, ResTo, "The Result Field");
            NoResulting(c);
            var v = Data(c, c.Factor2, F2From, F2To, "the array to sort in Factor 2");
            if (v.Kind != OpndKind.VectorWhole || v.Sym is not { IsTable: false })
            {
                Error(c.Line, F2From, F2To, "SORTA's Factor 2 must be an unindexed array name.");
                return;
            }
            var skip = BeginConditioned(c, region);
            Emit(c, $"Sorta({v.Sym.Cs});");
            EndConditioned(c, skip);
        }

        void TimeOp(CalcSpec c, string region)
        {
            Blank(c, c.Factor1, F1From, F1To, "Factor 1");
            Blank(c, c.Factor2, F2From, F2To, "Factor 2");
            NoHalfAdjust(c);
            NoResulting(c);
            var r = Target(c);
            RequireNumeric(c, r, ResFrom, ResTo);
            NotWholeArray(c, r, ResFrom, ResTo);
            if (r.IsData && r.Length != 6 && r.Length != 12)
                Warn(c.Line, ResFrom, ResTo, "TIME's Result Field should be 6 digits (HHMMSS) or 12 digits (time and date).");
            var skip = BeginConditioned(c, region);
            Emit(c, $"Time({Expr(r)});");
            EndConditioned(c, skip);
        }
    }
}
