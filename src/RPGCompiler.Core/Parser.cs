using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;

namespace RPGCompiler.Core
{
    public static class Parser
    {
        // Maps classical RPG 2-letter condition codes to their C# operators, used by
        // fixed-format IFxx/DOUxx/DOWxx/ANDxx/ORxx/CASxx opcodes.
        private static readonly Dictionary<string, string> CondCodeOps = new(StringComparer.OrdinalIgnoreCase)
        {
            ["EQ"] = "==", ["NE"] = "!=", ["LT"] = "<", ["LE"] = "<=", ["GT"] = ">", ["GE"] = ">="
        };

        // Matches a mnemonic (e.g. "IF", "DOU", "CAS") immediately followed by a 2-letter
        // condition code (e.g. "IFEQ"), and returns the C# operator plus how many characters
        // of the line were consumed by the mnemonic+code.
        private static bool TryParseCond(string upperLine, string mnemonic, out string csOp, out int consumedLen)
        {
            csOp = string.Empty;
            consumedLen = 0;
            if (!upperLine.StartsWith(mnemonic, StringComparison.Ordinal)) return false;
            if (upperLine.Length < mnemonic.Length + 2) return false;
            var code = upperLine.Substring(mnemonic.Length, 2);
            if (!CondCodeOps.TryGetValue(code, out var op)) return false;
            var afterIdx = mnemonic.Length + 2;
            if (upperLine.Length > afterIdx && !char.IsWhiteSpace(upperLine[afterIdx])) return false;
            csOp = op;
            consumedLen = afterIdx;
            return true;
        }

        // Strips a trailing "IND(ind1,ind2,ind3)" resulting-indicator clause from a
        // classical opcode line, if present. A "-" or blank entry means "not specified".
        private static bool TryParseIndicatorSuffix(string input, out string stripped, out List<string?>? indicators)
        {
            indicators = null;
            stripped = input;
            var m = Regex.Match(input, @"\bIND\s*\(([^)]*)\)\s*$", RegexOptions.IgnoreCase);
            if (!m.Success) return false;
            stripped = input.Substring(0, m.Index).Trim();
            indicators = new List<string?>();
            foreach (var raw in m.Groups[1].Value.Split(','))
            {
                var t = raw.Trim();
                indicators.Add(t.Length == 0 || t == "-" ? null : t);
            }
            return true;
        }

        // Small line-based parser for common RPG-like constructs. Each statement's Line is its
        // 1-based source line; statements synthesized from a group of lines (e.g. a CASE group's
        // if/else-if chain) get the line being processed when they were produced.
        public static IEnumerable<RpgStatement> ParseLines(IEnumerable<string> lines)
        {
            var current = new int[1];
            foreach (var stmt in ParseLinesCore(lines, current))
            {
                stmt.Line ??= current[0];
                yield return stmt;
            }
        }

        private static IEnumerable<RpgStatement> ParseLinesCore(IEnumerable<string> lines, int[] currentLine)
        {
            RpgStatement? lastRead = null;
            RpgStatement? lastApiCall = null;
            RpgStatement? lastDbQuery = null;
            System.Collections.Generic.Dictionary<string,string>? pendingApiHeaders = null;
            // pending fixed-format conditional (IFxx/DOUxx/DOWxx) awaiting possible ANDxx/ORxx extension
            RpgStatement? pendingCond = null;
            // tracks whether each open If/Do block was opened as "if" or "do", so a bare END can
            // be resolved to the correct EndIf/EndDo
            var blockKindStack = new Stack<string>();
            // true while inside an open CASxx/CAS dispatch group (see CASxx/CAS handling below)
            var inCaseGroup = false;
            // pending CASE selector-based dispatch, accumulated until a closing END
            string? pendingCaseSelector = null;
            List<(string cond, string sub, int line)>? pendingCaseEntries = null;
            string? pendingCaseElseSub = null;
            int pendingCaseElseLine = 0;
            // pending EEXSR call, accumulating positional PARAM values until a non-PARAM line
            RpgStatement? pendingEexsr = null;
            List<string>? pendingEexsrParams = null;

            var lineNo = 0;
            foreach (var l in lines)
            {
                currentLine[0] = ++lineNo;
                var line = l?.Trim();
                if (string.IsNullOrEmpty(line)) continue;
                var s = new RpgStatement { Raw = line, Line = lineNo };

                var up = line.ToUpperInvariant();

                // Accumulate CASE selector-dispatch entries until the closing END
                if (pendingCaseSelector != null)
                {
                    if (up == "END")
                    {
                        var first = true;
                        foreach (var (cond, sub, entryLine) in pendingCaseEntries ?? new List<(string, string, int)>())
                        {
                            yield return new RpgStatement { Raw = line, Line = entryLine, Type = first ? RpgStatementType.If : RpgStatementType.ElseIf, Condition = cond };
                            yield return new RpgStatement { Raw = line, Line = entryLine, Type = RpgStatementType.Call, SubroutineName = sub };
                            first = false;
                        }
                        if (pendingCaseElseSub != null)
                        {
                            yield return new RpgStatement { Raw = line, Line = pendingCaseElseLine, Type = RpgStatementType.Else };
                            yield return new RpgStatement { Raw = line, Line = pendingCaseElseLine, Type = RpgStatementType.Call, SubroutineName = pendingCaseElseSub };
                        }
                        yield return new RpgStatement { Raw = line, Type = RpgStatementType.EndIf };
                        pendingCaseSelector = null;
                        pendingCaseEntries = null;
                        pendingCaseElseSub = null;
                        lastRead = null;
                        continue;
                    }

                    var idx = line.IndexOf(':');
                    if (idx > 0)
                    {
                        var left = line.Substring(0, idx).Trim();
                        var subName = line.Substring(idx + 1).Trim();
                        if (left.Equals("*ELSE", StringComparison.OrdinalIgnoreCase))
                        {
                            pendingCaseElseSub = subName;
                            pendingCaseElseLine = lineNo;
                        }
                        else if (Regex.IsMatch(left, @"\bTHRU\b", RegexOptions.IgnoreCase))
                        {
                            var rangeParts = Regex.Split(left, @"\s+THRU\s+", RegexOptions.IgnoreCase);
                            if (rangeParts.Length == 2)
                            {
                                pendingCaseEntries ??= new List<(string, string, int)>();
                                pendingCaseEntries.Add(($"({pendingCaseSelector} >= {rangeParts[0].Trim()} && {pendingCaseSelector} <= {rangeParts[1].Trim()})", subName, lineNo));
                            }
                        }
                        else if (Regex.IsMatch(left, @"\bOR\b", RegexOptions.IgnoreCase))
                        {
                            var altValues = Regex.Split(left, @"\s+OR\s+", RegexOptions.IgnoreCase);
                            var clauses = new List<string>();
                            foreach (var v in altValues) clauses.Add($"{pendingCaseSelector} == {v.Trim()}");
                            pendingCaseEntries ??= new List<(string, string, int)>();
                            pendingCaseEntries.Add(("(" + string.Join(" || ", clauses) + ")", subName, lineNo));
                        }
                        else
                        {
                            pendingCaseEntries ??= new List<(string, string, int)>();
                            pendingCaseEntries.Add(($"{pendingCaseSelector} == {left}", subName, lineNo));
                        }
                    }
                    continue;
                }

                // Extend a pending fixed-format IFxx/DOUxx/DOWxx conditional with ANDxx/ORxx, or
                // flush it once a non-continuation line arrives.
                if (pendingCond != null)
                {
                    if (TryParseCond(up, "AND", out var andOp, out var andLen))
                    {
                        var rest = line.Substring(andLen).Trim();
                        var toks = rest.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                        if (toks.Length >= 2)
                            pendingCond.Condition = $"(({pendingCond.Condition}) && ({toks[0]} {andOp} {toks[1]}))";
                        continue;
                    }
                    if (TryParseCond(up, "OR", out var orOp, out var orLen))
                    {
                        var rest = line.Substring(orLen).Trim();
                        var toks = rest.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                        if (toks.Length >= 2)
                            pendingCond.Condition = $"(({pendingCond.Condition}) || ({toks[0]} {orOp} {toks[1]}))";
                        continue;
                    }
                    blockKindStack.Push(pendingCond.Type == RpgStatementType.If ? "if" : "do");
                    yield return pendingCond;
                    pendingCond = null;
                    lastRead = null;
                }

                // Accumulate PARAM values for a pending EEXSR, or flush it once a non-PARAM line arrives
                if (pendingEexsr != null)
                {
                    if (up.StartsWith("PARAM"))
                    {
                        var dash = line.IndexOf('-');
                        var val = dash >= 0 ? line.Substring(dash + 1).Trim() : line.Substring(5).Trim();
                        pendingEexsrParams!.Add(val);
                        continue;
                    }
                    pendingEexsr.ParamNames = pendingEexsrParams;
                    yield return pendingEexsr;
                    pendingEexsr = null;
                    pendingEexsrParams = null;
                    lastRead = null;
                }

                bool IsOfficialRpgOp(string u)
                {
                    // expanded initial list of common RPG operations (exclude READ/WRITE which have dedicated parsing)
                    var ops = new[] {
                        "SETLL","CHAIN","EXFMT","CALLP","CALL","RETURN",
                        "MOVEL","MOVELC","MOVE","MOVEA","Z-ADD","Z-SUB","ADD","SUB","MUL","MULT","DIV","MVR","SQRT","XFOOT","SETON","SETOFF","SETOF",
                        "BEGSR","ENDSR","GOTO","ITER","LEAVE","LEAVESR","INTO","LIKE","NOTLIKE",
                        "TEST","TESTB","TESTN","TESTZ","TESTR","TESTV","TESTL","TESTD",
                        "DELET","CLOSE","READE","DSPLY","EXCPT","TIME","DEBUG","DUMP","LOKUP","SORTA"
                    };
                    foreach (var o in ops)
                    {
                        if (u.StartsWith(o)) return true;
                    }
                    return false;
                }
                if (up.StartsWith("DCL-"))
                {
                    s.Type = RpgStatementType.Dcl;
                    var body = line.Substring(4).Trim(); // after DCL-
                    // expect: NAME TYPE or NAME TYPE(args)
                    var parts = body.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length >= 2)
                    {
                        s.VarName = parts[0].Trim();
                        s.VarType = parts[1].Trim();
                        // try to grab length from things like CHAR(10) or DEC(7,2)
                        var idx = parts[1].IndexOf('(');
                        if (idx >= 0)
                        {
                            var inside = parts[1].Substring(idx + 1).TrimEnd(')');
                            if (int.TryParse(inside.Split(',')[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var len))
                            {
                                s.VarLength = len;
                            }
                        }
                        else if (parts.Length >= 3)
                        {
                            // allow: DCL- NAME TYPE 10  (length as separate token)
                            if (int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var len2))
                                s.VarLength = len2;
                        }

                        // optional trailing DIM(n) declares this as an n-element array
                        foreach (var tok in parts)
                        {
                            if (tok.StartsWith("DIM(", StringComparison.OrdinalIgnoreCase))
                            {
                                var inside = tok.Substring(4).TrimEnd(')');
                                if (int.TryParse(inside, NumberStyles.Integer, CultureInfo.InvariantCulture, out var dim))
                                    s.ArrayDim = dim;
                            }
                        }
                    }
                }
                else if (up.StartsWith("EVAL-"))
                {
                    s.Type = RpgStatementType.Eval;
                    s.Expression = line.Substring(5).Trim();
                }
                else if (up.StartsWith("IF-"))
                {
                    s.Type = RpgStatementType.If;
                    s.Condition = line.Substring(3).Trim();
                    blockKindStack.Push("if");
                }
                else if (up.StartsWith("ELSEIF-"))
                {
                    s.Type = RpgStatementType.ElseIf;
                    s.Condition = line.Substring(7).Trim();
                }
                else if (up == "ELSE")
                {
                    s.Type = RpgStatementType.Else;
                }
                else if (up == "ENDIF")
                {
                    s.Type = RpgStatementType.EndIf;
                    if (blockKindStack.Count > 0) blockKindStack.Pop();
                    inCaseGroup = false;
                }
                else if (up.StartsWith("DO-"))
                {
                    s.Type = RpgStatementType.Do;
                    var body = line.Substring(3).Trim();
                    // support DO- 5  -> repeat 5 times
                    // or DO- WHILE x==1
                    if (body.StartsWith("WHILE", StringComparison.OrdinalIgnoreCase))
                    {
                        s.Condition = body.Substring(5).Trim();
                    }
                    else if (int.TryParse(body.Split(' ')[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var cnt))
                    {
                        s.LoopCount = cnt;
                    }
                    else if (!string.IsNullOrEmpty(body))
                    {
                        s.Condition = body;
                    }
                    blockKindStack.Push("do");
                }
                else if (up == "ENDDO" || up == "END DO")
                {
                    s.Type = RpgStatementType.EndDo;
                    if (blockKindStack.Count > 0) blockKindStack.Pop();
                }
                else if (up.StartsWith("BEGSR"))
                {
                    s.Type = RpgStatementType.BeginSr;
                    var dash = line.IndexOf('-');
                    s.SubroutineName = dash >= 0 ? line.Substring(dash + 1).Trim() : line.Substring(5).Trim();
                }
                else if (up.StartsWith("ENDSR"))
                {
                    s.Type = RpgStatementType.EndSr;
                }
                else if (up.StartsWith("TAG"))
                {
                    s.Type = RpgStatementType.Tag;
                    var dash = line.IndexOf('-');
                    s.LabelName = dash >= 0 ? line.Substring(dash + 1).Trim() : line.Substring(3).Trim();
                }
                else if (up.StartsWith("GOTO"))
                {
                    s.Type = RpgStatementType.Goto;
                    var dash = line.IndexOf('-');
                    s.LabelName = dash >= 0 ? line.Substring(dash + 1).Trim() : line.Substring(4).Trim();
                }
                else if (TryParseCond(up, "IF", out var ifOp, out var ifLen))
                {
                    var rest = line.Substring(ifLen).Trim();
                    var toks = rest.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                    s.Type = RpgStatementType.If;
                    s.Condition = toks.Length >= 2 ? $"{toks[0]} {ifOp} {toks[1]}" : rest;
                    pendingCond = s;
                    continue;
                }
                else if (TryParseCond(up, "DOU", out var douOp, out var douLen))
                {
                    var rest = line.Substring(douLen).Trim();
                    var toks = rest.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                    s.Type = RpgStatementType.Do;
                    s.Condition = toks.Length >= 2 ? $"{toks[0]} {douOp} {toks[1]}" : rest;
                    s.RpgOp = "DOU";
                    pendingCond = s;
                    continue;
                }
                else if (TryParseCond(up, "DOW", out var dowOp, out var dowLen))
                {
                    var rest = line.Substring(dowLen).Trim();
                    var toks = rest.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                    s.Type = RpgStatementType.Do;
                    s.Condition = toks.Length >= 2 ? $"{toks[0]} {dowOp} {toks[1]}" : rest;
                    s.RpgOp = "DOW";
                    pendingCond = s;
                    continue;
                }
                else if (up == "END")
                {
                    var kind = blockKindStack.Count > 0 ? blockKindStack.Pop() : "if";
                    s.Type = kind == "do" ? RpgStatementType.EndDo : RpgStatementType.EndIf;
                    inCaseGroup = false;
                }
                else if (TryParseCond(up, "CAS", out var casOp, out var casLen))
                {
                    var rest = line.Substring(casLen).Trim();
                    var toks = rest.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                    if (toks.Length >= 3)
                    {
                        var cond = $"{toks[0]} {casOp} {toks[1]}";
                        var sub = toks[2];
                        if (!inCaseGroup)
                        {
                            yield return new RpgStatement { Raw = line, Type = RpgStatementType.If, Condition = cond };
                            blockKindStack.Push("if");
                            inCaseGroup = true;
                        }
                        else
                        {
                            yield return new RpgStatement { Raw = line, Type = RpgStatementType.ElseIf, Condition = cond };
                        }
                        yield return new RpgStatement { Raw = line, Type = RpgStatementType.Call, SubroutineName = sub };
                    }
                    lastRead = null;
                    continue;
                }
                else if (up.StartsWith("CASE") && (up.Length == 4 || up[4] == ' '))
                {
                    pendingCaseSelector = up.Length > 4 ? line.Substring(4).Trim() : string.Empty;
                    pendingCaseEntries = new List<(string, string, int)>();
                    pendingCaseElseSub = null;
                    continue;
                }
                else if (up.StartsWith("CAS "))
                {
                    var sub = line.Substring(3).Trim();
                    if (inCaseGroup)
                    {
                        yield return new RpgStatement { Raw = line, Type = RpgStatementType.Else };
                        yield return new RpgStatement { Raw = line, Type = RpgStatementType.Call, SubroutineName = sub };
                    }
                    else
                    {
                        // standalone CAS behaves like EXSR: an unconditional subroutine call
                        yield return new RpgStatement { Raw = line, Type = RpgStatementType.Call, SubroutineName = sub };
                    }
                    lastRead = null;
                    continue;
                }
                else if (up.StartsWith("COMP "))
                {
                    var rest = line.Substring(5).Trim();
                    List<string?>? inds = null;
                    if (TryParseIndicatorSuffix(rest, out var stripped, out inds))
                    {
                        rest = stripped;
                    }
                    var toks = rest.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                    if (toks.Length >= 2)
                    {
                        s.Type = RpgStatementType.Comp;
                        s.Factor1 = toks[0];
                        s.Factor2 = toks[1];
                        s.ResultingIndicators = inds;
                    }
                }
                else if (up.StartsWith("CALL"))
                {
                    s.Type = RpgStatementType.Call;
                    var dash = line.IndexOf('-');
                    s.SubroutineName = dash >= 0 ? line.Substring(dash + 1).Trim() : line.Substring(4).Trim();
                }
                else if (up.StartsWith("EXSR"))
                {
                    // EXSR is the classical mnemonic for exactly what CALL already does for a
                    // BEGSR-defined subroutine: reuse the same statement type/codegen.
                    s.Type = RpgStatementType.Call;
                    var dash = line.IndexOf('-');
                    s.SubroutineName = dash >= 0 ? line.Substring(dash + 1).Trim() : line.Substring(4).Trim();
                }
                else if (up.StartsWith("EEXSR"))
                {
                    // EEXSR name [result] ; followed by zero or more PARAM lines supplying
                    // positional arguments, accumulated above until a non-PARAM line arrives.
                    var dash = line.IndexOf('-');
                    var rest = dash >= 0 ? line.Substring(dash + 1).Trim() : line.Substring(5).Trim();
                    var toks = rest.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                    var eexsrStmt = new RpgStatement { Raw = line, Line = lineNo, Type = RpgStatementType.Call };
                    if (toks.Length >= 1) eexsrStmt.SubroutineName = toks[0];
                    if (toks.Length >= 2) eexsrStmt.VarName = toks[1];
                    pendingEexsr = eexsrStmt;
                    pendingEexsrParams = new List<string>();
                    continue;
                }
                else if (up.StartsWith("DEFN"))
                {
                    s.Type = RpgStatementType.Defn;
                    var dash = line.IndexOf('-');
                    var rest = dash >= 0 ? line.Substring(dash + 1).Trim() : line.Substring(4).Trim();
                    var toks = rest.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                    if (toks.Length >= 2)
                    {
                        s.Factor1 = toks[0]; // source field
                        s.VarName = toks[1]; // new field name
                    }
                }
                else if (IsOfficialRpgOp(up))
                {
                    // capture generic RPG op for future handling
                    s.Type = RpgStatementType.RpgOp;
                    var opLine = line;
                    if (TryParseIndicatorSuffix(opLine, out var strippedOpLine, out var opInds))
                    {
                        opLine = strippedOpLine;
                        s.ResultingIndicators = opInds;
                    }
                    var parts = opLine.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                    s.RpgOp = parts.Length > 0 ? parts[0] : opLine;
                    s.Expression = opLine;
                }
                // handle READMAP/APIMAP/APIHDR before generic READ/WRITE so they don't get consumed
                else if (up.StartsWith("READMAP-"))
                {
                    // READMAP- field -> var  (applies to previous READ)
                    var dash = line.IndexOf('-');
                    var rest = dash >= 0 ? line.Substring(dash + 1).Trim() : line.Substring(8).Trim();
                    var idx = rest.IndexOf("->", System.StringComparison.Ordinal);
                    if (idx > 0)
                    {
                        var field = rest.Substring(0, idx).Trim();
                        var target = rest.Substring(idx + 2).Trim();
                        // attach to previous READ if present
                        if (lastRead != null)
                        {
                            lastRead.RecordMappings ??= new System.Collections.Generic.List<RecordMapping>();
                            lastRead.RecordMappings.Add(new RecordMapping { Field = field, TargetVar = target, FileName = lastRead.Expression });
                            // do not yield a standalone ReadMap
                            continue;
                        }
                        s.Type = RpgStatementType.ReadMap;
                        s.RecordMappings = new System.Collections.Generic.List<RecordMapping> { new RecordMapping { Field = field, TargetVar = target } };
                        s.Expression = line;
                    }
                }
                else if (up.StartsWith("APIMAP-"))
                {
                    // APIMAP- json.path -> varName
                    var dash = line.IndexOf('-');
                    var rest = dash >= 0 ? line.Substring(dash + 1).Trim() : line.Substring(6).Trim();
                    var idx = rest.IndexOf("->", StringComparison.Ordinal);
                    if (idx > 0)
                    {
                        var path = rest.Substring(0, idx).Trim();
                        var target = rest.Substring(idx + 2).Trim();
                        var map = new ApiMapping { Path = path, TargetVar = target };
                        // attach to previous APICALL if present
                        if (lastApiCall != null)
                        {
                            lastApiCall.ApiMappings ??= new System.Collections.Generic.List<ApiMapping>();
                            lastApiCall.ApiMappings.Add(map);
                            continue; // do not yield standalone APIMAP
                        }
                        s.Type = RpgStatementType.ApiMap;
                        s.ApiMappings = new System.Collections.Generic.List<ApiMapping> { map };
                        s.Expression = line;
                    }
                }
                else if (up.StartsWith("APIHDR-") || up.StartsWith("APIBEARER-"))
                {
                    // APIHDR- key:value (applies to next APICALL) or APIBEARER- token
                    if (up.StartsWith("APIBEARER-"))
                    {
                        var token = line.IndexOf('-') >= 0 ? line.Substring(line.IndexOf('-') + 1).Trim() : line.Substring(10).Trim();
                        pendingApiHeaders ??= new System.Collections.Generic.Dictionary<string, string>();
                        pendingApiHeaders["Authorization"] = "Bearer " + token;
                        continue;
                    }

                    var kv = line.IndexOf('-') >= 0 ? line.Substring(line.IndexOf('-') + 1).Trim() : line.Substring(6).Trim();
                    var idx = kv.IndexOf(':');
                    if (idx > 0)
                    {
                        var key = kv.Substring(0, idx).Trim();
                        var val = kv.Substring(idx + 1).Trim();
                        pendingApiHeaders ??= new System.Collections.Generic.Dictionary<string, string>();
                        pendingApiHeaders[key] = val;
                        continue; // do not yield standalone APIHDR
                    }
                }
                else if (up.StartsWith("DCLF-"))
                {
                    s.Type = RpgStatementType.DclFile;
                    var body = line.Substring(5).Trim();
                    var parts = body.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length >= 1)
                    {
                        s.VarName = parts[0];
                        foreach (var tok in parts)
                        {
                            if (tok.StartsWith("KEY(", StringComparison.OrdinalIgnoreCase))
                            {
                                s.Factor1 = tok.Substring(4).TrimEnd(')');
                            }
                        }
                    }
                }
                else if (up.StartsWith("READ"))
                {
                    bool isReadPrev = up.StartsWith("READP");
                    s.Type = RpgStatementType.Read;
                    s.RpgOp = isReadPrev ? "READP" : "READ";
                    var dash = line.IndexOf('-');
                    var rest = dash >= 0 ? line.Substring(dash + 1).Trim() : line.Substring(isReadPrev ? 5 : 4).Trim();
                    if (TryParseIndicatorSuffix(rest, out var strippedRead, out var readInds))
                    {
                        rest = strippedRead;
                        s.ResultingIndicators = readInds;
                    }
                    s.Expression = rest;
                }
                else if (up.StartsWith("WRITE"))
                {
                    s.Type = RpgStatementType.Write;
                    var dash = line.IndexOf('-');
                    s.Expression = dash >= 0 ? line.Substring(dash + 1).Trim() : line.Substring(5).Trim();
                }
                else if (up.StartsWith("EXEC SQL") || up.StartsWith("EXECSQL-") || up.StartsWith("EXEC-"))
                {
                    s.Type = RpgStatementType.ExecSql;
                    // crude: keep the rest as expression but strip the leading token
                    if (up.StartsWith("EXEC SQL"))
                    {
                        s.Expression = line.Substring(8).Trim();
                        s.Sql = s.Expression;
                    }
                    else
                    {
                        var dash = line.IndexOf('-');
                        s.Expression = dash >= 0 ? line.Substring(dash + 1).Trim() : line.Substring(4).Trim();
                        s.Sql = s.Expression;
                    }
                }
                else if (up.StartsWith("DBQ-") || up.StartsWith("DBQUERY-"))
                {
                    s.Type = RpgStatementType.DbQuery;
                    // DBQ- <sql>
                    var dash = line.IndexOf('-');
                    s.Sql = dash >= 0 ? line.Substring(dash + 1).Trim() : line.Substring(3).Trim();
                    s.Expression = s.Sql;
                    // clear lastRead context
                    lastRead = null;
                    // collect simple parameter names in form :name
                    var parms = new List<string>();
                    for (int i = 0; i < s.Sql.Length; i++)
                    {
                        if (s.Sql[i] == ':')
                        {
                            var j = i + 1;
                            while (j < s.Sql.Length && (char.IsLetterOrDigit(s.Sql[j]) || s.Sql[j]=='_')) j++;
                            if (j > i + 1)
                            {
                                parms.Add(s.Sql.Substring(i + 1, j - (i + 1)));
                                i = j - 1;
                            }
                        }
                    }
                    if (parms.Count > 0) s.ParamNames = parms;
                    // remember this DB query for following DBMAP attachments
                    lastDbQuery = s;
                    // clear unrelated contexts
                    lastApiCall = null;
                    lastRead = null;
                }
                else if (up.StartsWith("DBX-") || up.StartsWith("DBEXEC-"))
                {
                    s.Type = RpgStatementType.DbExecute;
                    var dash = line.IndexOf('-');
                    s.Sql = dash >= 0 ? line.Substring(dash + 1).Trim() : line.Substring(3).Trim();
                    s.Expression = s.Sql;
                    var parms = new List<string>();
                    for (int i = 0; i < s.Sql.Length; i++)
                    {
                        if (s.Sql[i] == ':')
                        {
                            var j = i + 1;
                            while (j < s.Sql.Length && (char.IsLetterOrDigit(s.Sql[j]) || s.Sql[j]=='_')) j++;
                            if (j > i + 1)
                            {
                                parms.Add(s.Sql.Substring(i + 1, j - (i + 1)));
                                i = j - 1;
                            }
                        }
                    }
                    if (parms.Count > 0) s.ParamNames = parms;
                    lastApiCall = null;
                    lastRead = null;
                    lastDbQuery = null;
                }
                else if (up.StartsWith("DBMAP-"))
                {
                    // DBMAP- col -> var  (applies to previous DBQ)
                    var dash = line.IndexOf('-');
                    var rest = dash >= 0 ? line.Substring(dash + 1).Trim() : line.Substring(6).Trim();
                    var idx = rest.IndexOf("->", System.StringComparison.Ordinal);
                    if (idx > 0)
                    {
                        var col = rest.Substring(0, idx).Trim();
                        var target = rest.Substring(idx + 2).Trim();
                        if (lastDbQuery != null && lastDbQuery.Type == RpgStatementType.DbQuery)
                        {
                            lastDbQuery.DbMappings ??= new System.Collections.Generic.List<RecordMapping>();
                            lastDbQuery.DbMappings.Add(new RecordMapping { Field = col, TargetVar = target });
                            continue;
                        }
                        s.Type = RpgStatementType.DbMap;
                        s.DbMappings = new System.Collections.Generic.List<RecordMapping> { new RecordMapping { Field = col, TargetVar = target } };
                        s.Expression = line;
                    }
                }
                else if (up.StartsWith("APICALL-") || up.StartsWith("API-"))
                {
                    s.Type = RpgStatementType.ApiCall;
                    // APICALL- POST https://... {json}
                    var body = line.Substring(line.IndexOf('-') + 1).Trim();
                    var parts = body.Split(new[] { ' ' }, 3, StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length >= 1) s.ApiMethod = parts[0];
                    if (parts.Length >= 2) s.ApiUrl = parts[1];
                    if (parts.Length >= 3) s.ApiBody = parts[2];
                    // attach any pending headers
                    if (pendingApiHeaders != null)
                    {
                        s.ApiHeaders = pendingApiHeaders;
                        pendingApiHeaders = null;
                    }
                    s.Expression = body;
                    // remember for following APIMAP lines
                    lastApiCall = s;
                    // clear lastRead so READMAP don't attach incorrectly
                    lastRead = null;
                }
                else if (up.StartsWith("APIMAP-") )
                {
                    // APIMAP- json.path -> varName
                    s.Type = RpgStatementType.ApiMap;
                    var dash = line.IndexOf('-');
                    var rest = dash >= 0 ? line.Substring(dash + 1).Trim() : line.Substring(6).Trim();
                    // expect format: path -> var
                    var idx = rest.IndexOf("->", StringComparison.Ordinal);
                    if (idx > 0)
                    {
                        var path = rest.Substring(0, idx).Trim();
                        var target = rest.Substring(idx + 2).Trim();
                        var map = new ApiMapping { Path = path, TargetVar = target };
                        s.ApiMappings = new System.Collections.Generic.List<ApiMapping> { map };
                        s.Expression = line;
                    }
                }
                else if (up.StartsWith("READMAP-") )
                {
                    // READMAP- field -> var  (applies to previous READ)
                    var dash = line.IndexOf('-');
                    var rest = dash >= 0 ? line.Substring(dash + 1).Trim() : line.Substring(8).Trim();
                    var idx = rest.IndexOf("->", System.StringComparison.Ordinal);
                    if (idx > 0)
                    {
                        var field = rest.Substring(0, idx).Trim();
                        var target = rest.Substring(idx + 2).Trim();
                        // attach to previous READ if present
                        if (lastRead != null)
                        {
                            lastRead.RecordMappings ??= new System.Collections.Generic.List<RecordMapping>();
                            lastRead.RecordMappings.Add(new RecordMapping { Field = field, TargetVar = target, FileName = lastRead.Expression });
                            // do not yield a standalone ReadMap
                            continue;
                        }
                        s.Type = RpgStatementType.ReadMap;
                        s.RecordMappings = new System.Collections.Generic.List<RecordMapping> { new RecordMapping { Field = field, TargetVar = target } };
                        s.Expression = line;
                    }
                }
                else if (up.StartsWith("APIHDR-") )
                {
                    // APIHDR- key:value (applies to next APICALL)
                    var dash = line.IndexOf('-');
                    var kv = dash >= 0 ? line.Substring(dash + 1).Trim() : line.Substring(6).Trim();
                    var idx = kv.IndexOf(':');
                    if (idx > 0)
                    {
                        var key = kv.Substring(0, idx).Trim();
                        var val = kv.Substring(idx + 1).Trim();
                        s.Type = RpgStatementType.ApiCall; // reuse ApiCall to carry header info
                        s.ApiHeaders = new System.Collections.Generic.Dictionary<string, string> { { key, val } };
                        s.Expression = line;
                    }
                }
                else
                {
                    s.Type = RpgStatementType.Unknown;
                }

                // maintain lastRead context: allow subsequent READMAP lines to attach
                if (s.Type == RpgStatementType.Read)
                {
                    lastRead = s;
                }
                else if (s.Type != RpgStatementType.ReadMap)
                {
                    lastRead = null;
                }

                yield return s;
            }

            // flush a still-open fixed-format conditional at end of input
            if (pendingCond != null)
            {
                blockKindStack.Push(pendingCond.Type == RpgStatementType.If ? "if" : "do");
                yield return pendingCond;
            }

            // flush a still-open EEXSR at end of input
            if (pendingEexsr != null)
            {
                pendingEexsr.ParamNames = pendingEexsrParams;
                yield return pendingEexsr;
            }
        }
    }
}
