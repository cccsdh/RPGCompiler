using System;
using System.Collections.Generic;
using System.Text;

namespace RPGCompiler.Core
{
    public static class Generator
    {
        // breakOnEntry: emit a Debugger.Break() (guarded by Debugger.IsAttached) as the first
        // statement of RunAsync, so a debugger attached to the host stops inside the generated code.
        // sourcePath: emit "#line N sourcePath" before each statement's code (from RpgStatement.Line),
        // so compiler diagnostics (and debug sequence points) map back to the .rpg source lines.
        // diagnostics: if given, receives a warning per statement the generator couldn't translate.
        public static string GenerateCSharp(IEnumerable<RpgStatement> statements, string @namespace = "RpgGenerated",
            bool breakOnEntry = false, string? sourcePath = null, List<GeneratorDiagnostic>? diagnostics = null)
        {
            var stmtList = statements is System.Collections.Generic.IList<RpgStatement> ? (System.Collections.Generic.IList<RpgStatement>)statements : new List<RpgStatement>(statements);
            var declared = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var subroutineNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var ds in stmtList)
            {
                if (ds.Type == RpgStatementType.Dcl && !string.IsNullOrEmpty(ds.VarName) && !string.IsNullOrEmpty(ds.VarType))
                {
                    declared[ds.VarName] = MapType(ds.VarType, ds.VarLength);
                }
                else if (ds.Type == RpgStatementType.BeginSr && !string.IsNullOrEmpty(ds.SubroutineName))
                {
                    subroutineNames.Add(ds.SubroutineName);
                }
                else if (ds.Type == RpgStatementType.Defn && !string.IsNullOrEmpty(ds.VarName) && !string.IsNullOrEmpty(ds.Factor1)
                         && declared.TryGetValue(ds.Factor1, out var defnSrcType))
                {
                    declared[ds.VarName] = defnSrcType;
                }
            }

            // Consolidate standalone DbMap statements by attaching their mappings to the
            // most recent preceding DbQuery. This allows users to write DBQ-/DBMAP-
            // separately and generator to emit mapping against the query result.
            var consumedDbMaps = new HashSet<RpgStatement>();
            for (int i = 0; i < stmtList.Count; i++)
            {
                var s = stmtList[i];
                if (s.Type == RpgStatementType.DbMap && s.DbMappings != null && s.DbMappings.Count > 0)
                {
                    // find previous DbQuery
                    for (int j = i - 1; j >= 0; j--)
                    {
                        if (stmtList[j].Type == RpgStatementType.DbQuery)
                        {
                            stmtList[j].DbMappings ??= new List<RecordMapping>();
                            stmtList[j].DbMappings.AddRange(s.DbMappings);
                            // mark this DbMap as consumed so it won't be emitted
                            s.Type = RpgStatementType.Unknown;
                            consumedDbMaps.Add(s);
                            break;
                        }
                    }
                }
            }

            var sb = new StringBuilder();
            int __genTempCounter = 0;
            string GetTemp(string baseName) => baseName + (++__genTempCounter);
            // tracks whether each open DO block is a DOUxx (post-test "do/while") loop, and its
            // (indicator-translated) condition, so EndDo knows how to close it
            var loopStack = new Stack<(bool isUntil, string? condition)>();
            // name of the temp variable holding the remainder from the most recent DIV,
            // consumed (and cleared) by an immediately following MVR, per RPG's pairing rule
            string? lastDivRemainderTemp = null;
            sb.AppendLine("using System;");
            sb.AppendLine("using System.Linq;");
            sb.AppendLine("using System.Threading.Tasks;");
            sb.AppendLine("using System.Collections.Generic;");
            sb.AppendLine("using System.Text.Json;");
            sb.AppendLine("using RPGCompiler.Core;");
            sb.AppendLine($"namespace {@namespace}");
            sb.AppendLine("{");
            sb.AppendLine("    public static class ProgramGenerated");
            sb.AppendLine("    {");
            sb.AppendLine("        public static async System.Threading.Tasks.Task RunAsync()");
            sb.AppendLine("        {");
            if (breakOnEntry)
                sb.AppendLine("            if (System.Diagnostics.Debugger.IsAttached) System.Diagnostics.Debugger.Break();");
            sb.AppendLine("            var _indicators = new System.Collections.Generic.Dictionary<string, bool>();");

            var anyLineMapped = false;
            foreach (var s in statements)
            {
                var stmtStart = sb.Length;
                switch (s.Type)
                {
                    case RpgStatementType.Dcl:
                        if (!string.IsNullOrEmpty(s.VarName) && !string.IsNullOrEmpty(s.VarType))
                        {
                            var csType = MapType(s.VarType, s.VarLength);
                            if (s.ArrayDim.HasValue)
                            {
                                sb.AppendLine($"            // declare {s.VarName} as {csType}[{s.ArrayDim.Value}]");
                                sb.AppendLine($"            {csType}[] {s.VarName} = new {csType}[{s.ArrayDim.Value}];");
                            }
                            else
                            {
                                sb.AppendLine($"            // declare {s.VarName} as {csType}");
                                sb.AppendLine($"            {csType} {s.VarName} = default; ");
                            }
                        }
                        else
                        {
                            sb.AppendLine($"            // declaration: {s.Raw}");
                        }
                        break;
                    case RpgStatementType.DclFile:
                        if (!string.IsNullOrEmpty(s.VarName))
                        {
                            var keyArg = string.IsNullOrEmpty(s.Factor1) ? "null" : $"\"{s.Factor1}\"";
                            sb.AppendLine($"            FileHelpers.DeclareFile(\"{s.VarName}\", {keyArg});");
                        }
                        break;
                    case RpgStatementType.Eval:
                        if (!string.IsNullOrEmpty(s.Expression))
                        {
                            var expr = TranslateIndicatorRefs(s.Expression);
                            sb.AppendLine($"            // eval: {expr}");
                            sb.AppendLine($"            {expr};");
                        }
                        break;
                    case RpgStatementType.If:
                        sb.AppendLine($"            if ({TranslateIndicatorRefs(s.Condition ?? "true")})");
                        sb.AppendLine("            {");
                        break;
                    case RpgStatementType.ElseIf:
                        sb.AppendLine($"            }} else if ({TranslateIndicatorRefs(s.Condition ?? "true")})");
                        sb.AppendLine("            {");
                        break;
                    case RpgStatementType.Else:
                        sb.AppendLine("            } else");
                        sb.AppendLine("            {");
                        break;
                    case RpgStatementType.EndIf:
                        sb.AppendLine("            }");
                        break;
                    case RpgStatementType.Do:
                        if (s.LoopCount.HasValue)
                        {
                            var i = "i"; // simple
                            sb.AppendLine($"            for (int {i}=0; {i}<{s.LoopCount.Value}; {i}++)");
                            sb.AppendLine("            {");
                            loopStack.Push((false, null));
                        }
                        else if (s.RpgOp == "DOU")
                        {
                            // DOUxx is a post-test (do/until) loop: condition is checked at EndDo via loopStack
                            var cond = TranslateIndicatorRefs(s.Condition ?? "true");
                            sb.AppendLine("            do");
                            sb.AppendLine("            {");
                            loopStack.Push((true, cond));
                        }
                        else if (!string.IsNullOrEmpty(s.Condition))
                        {
                            sb.AppendLine($"            while ({TranslateIndicatorRefs(s.Condition)})");
                            sb.AppendLine("            {");
                            loopStack.Push((false, null));
                        }
                        else
                        {
                            sb.AppendLine("            while (true)");
                            sb.AppendLine("            {");
                            loopStack.Push((false, null));
                        }
                        break;
                    case RpgStatementType.EndDo:
                        {
                            var (isUntil, cond) = loopStack.Count > 0 ? loopStack.Pop() : (false, null);
                            if (isUntil)
                                sb.AppendLine($"            }} while (!({cond}));");
                            else
                                sb.AppendLine("            }");
                        }
                        break;
                    case RpgStatementType.BeginSr:
                        if (!string.IsNullOrEmpty(s.SubroutineName))
                        {
                            sb.AppendLine($"            async Task {s.SubroutineName}()");
                            sb.AppendLine("            {");
                        }
                        else
                        {
                            sb.AppendLine("            // BEGSR: missing subroutine name");
                            diagnostics?.Add(new GeneratorDiagnostic { Line = s.Line, Message = "BEGSR is missing a subroutine name." });
                        }
                        break;
                    case RpgStatementType.EndSr:
                        sb.AppendLine("            }");
                        break;
                    case RpgStatementType.Call:
                        if (!string.IsNullOrEmpty(s.SubroutineName))
                        {
                            // BEGSR-defined subroutines are generated as async Task local functions and must be awaited;
                            // other CALL/EXSR/EEXSR targets are assumed to be ordinary synchronous external methods.
                            var args = s.ParamNames != null ? string.Join(", ", s.ParamNames) : string.Empty;
                            var isLocalSub = subroutineNames.Contains(s.SubroutineName);
                            var callExpr = (isLocalSub ? "await " : string.Empty) + $"{s.SubroutineName}({args})";
                            if (!string.IsNullOrEmpty(s.VarName))
                                sb.AppendLine($"            {s.VarName} = {callExpr};");
                            else
                                sb.AppendLine($"            {callExpr};");
                        }
                        break;
                    case RpgStatementType.Tag:
                        sb.AppendLine($"            {SanitizeLabel(s.LabelName)}: ;");
                        break;
                    case RpgStatementType.Goto:
                        sb.AppendLine($"            goto {SanitizeLabel(s.LabelName)};");
                        break;
                    case RpgStatementType.Comp:
                        {
                            var f1 = s.Factor1;
                            var f2 = s.Factor2;
                            var inds = s.ResultingIndicators;
                            if (!string.IsNullOrEmpty(f1) && !string.IsNullOrEmpty(f2) && inds != null)
                            {
                                if (inds.Count > 0 && !string.IsNullOrEmpty(inds[0]))
                                    sb.AppendLine($"            _indicators.Set(\"{inds[0]}\", {f1} > {f2});");
                                if (inds.Count > 1 && !string.IsNullOrEmpty(inds[1]))
                                    sb.AppendLine($"            _indicators.Set(\"{inds[1]}\", {f1} < {f2});");
                                if (inds.Count > 2 && !string.IsNullOrEmpty(inds[2]))
                                    sb.AppendLine($"            _indicators.Set(\"{inds[2]}\", {f1} == {f2});");
                            }
                        }
                        break;
                    case RpgStatementType.Read:
                        {
                            var isReadPrev = s.RpgOp == "READP";
                            var helper = isReadPrev ? "ReadPrevious" : "Read";
                            sb.AppendLine($"            // {(isReadPrev ? "READP" : "READ")}: {s.Expression}");
                            var _resultTuple = GetTemp("_readResult");
                            sb.AppendLine("            var " + _resultTuple + " = FileHelpers." + helper + "(\"" + (s.Expression ?? string.Empty).Replace("\"", "\\\"") + "\");");
                            var _recName = GetTemp("_rec");
                            sb.AppendLine($"            var {_recName} = {_resultTuple}.record ?? new System.Collections.Generic.Dictionary<string, object?>();");
                            if (s.ResultingIndicators != null && s.ResultingIndicators.Count > 0 && !string.IsNullOrEmpty(s.ResultingIndicators[0]))
                            {
                                sb.AppendLine($"            _indicators.Set(\"{s.ResultingIndicators[0]}\", {_resultTuple}.eof);");
                            }
                            // if there are RecordMappings attached, map them
                            if (s.RecordMappings != null && s.RecordMappings.Count > 0)
                            {
                                int _tmpCounter = 0;
                                foreach (var rm in s.RecordMappings)
                                {
                                    var tgt = rm.TargetVar;
                                    declared.TryGetValue(tgt, out var tgtType);
                                    var srcExpr = _recName + $"[\"{rm.Field}\"]";
                                    var lines = EmitConversionLines(tgt, srcExpr, tgtType, ref _tmpCounter);
                                    foreach (var l in lines) sb.AppendLine("            " + l);
                                }
                            }
                        }
                        break;
                    case RpgStatementType.Write:
                        {
                            var writeToks = (s.Expression ?? string.Empty).Split(new[] { ' ', '\t' }, 2, StringSplitOptions.RemoveEmptyEntries);
                            if (writeToks.Length >= 1)
                            {
                                var file = writeToks[0];
                                var recTemp = GetTemp("_writeRec");
                                EmitRecordFromFieldExprPairs(sb, recTemp, writeToks.Length >= 2 ? writeToks[1] : string.Empty);
                                sb.AppendLine($"            FileHelpers.Append(\"{file}\", {recTemp});");
                            }
                        }
                        break;
                    case RpgStatementType.Defn:
                        if (!string.IsNullOrEmpty(s.VarName))
                        {
                            declared.TryGetValue(s.VarName, out var defnType);
                            var csType = defnType ?? "object";
                            sb.AppendLine($"            // DEFN: {s.VarName} derived from {s.Factor1}");
                            sb.AppendLine($"            {csType} {s.VarName} = default; ");
                        }
                        break;
                    case RpgStatementType.ExecSql:
                        sb.AppendLine($"            // EXEC SQL: {s.Expression}");
                        if (!string.IsNullOrEmpty(s.Sql))
                        {
                            sb.AppendLine($"            // (note) SQL: {s.Sql}");
                        }
                        break;
                    case RpgStatementType.DbQuery:
                        sb.AppendLine($"            // DB QUERY: {s.Expression}");
                        if (!string.IsNullOrEmpty(s.Sql))
                        {
                            var _sqlTemp = GetTemp("_sql");
                            sb.AppendLine($"            var {_sqlTemp} = @\"{EscapeForVerbatim(s.Sql)}\"; // original SQL with :params");
                            // let DbHelpers handle normalization based on provider/config
                            if (s.ParamNames != null && s.ParamNames.Count > 0)
                            {
                                var _paramsName = GetTemp("_params");
                                sb.AppendLine("            var " + _paramsName + " = new System.Collections.Generic.Dictionary<string, object?>();");
                                foreach (var p in s.ParamNames ?? new System.Collections.Generic.List<string>())
                                {
                                    sb.AppendLine($"            { _paramsName }[\"{p}\"] = {p};");
                                }
                                sb.AppendLine($"            var _rows = await DbHelpers.QueryAsync({_sqlTemp}, { _paramsName });");
                            }
                            else
                            {
                                sb.AppendLine($"            var _rows = await DbHelpers.QueryAsync({_sqlTemp});");
                            }
                            sb.AppendLine($"            // TODO: map _rows to variables");
                            if (s.DbMappings != null && s.DbMappings.Count > 0)
                            {
                                sb.AppendLine("            if (_rows.Count > 0) {");
                                var _r0name = GetTemp("_r0");
                                sb.AppendLine("                var " + _r0name + " = _rows[0];");
                                int _tmpCounter = 0;
                                foreach (var m in s.DbMappings)
                                {
                                    var tgt = m.TargetVar;
                                    declared.TryGetValue(tgt, out var tgtType);
                                    var srcExpr = _r0name + $"[\"{m.Field}\"]";
                                    foreach (var _l in EmitConversionLines(tgt, srcExpr, tgtType, ref _tmpCounter))
                                    {
                                        sb.AppendLine("                " + _l);
                                    }
                                }
                                sb.AppendLine("            }");
                            }
                        }
                        break;
                    case RpgStatementType.DbExecute:
                        sb.AppendLine($"            // DB EXECUTE: {s.Expression}");
                        if (!string.IsNullOrEmpty(s.Sql))
                        {
                            var _sqlTempExec = GetTemp("_sql");
                            sb.AppendLine($"            var {_sqlTempExec} = @\"{EscapeForVerbatim(s.Sql)}\"; // original SQL with :params");
                            if (s.ParamNames != null && s.ParamNames.Count > 0)
                            {
                                var _paramsName = GetTemp("_params");
                                sb.AppendLine("            var " + _paramsName + " = new System.Collections.Generic.Dictionary<string, object?>();");
                                foreach (var p in s.ParamNames ?? new System.Collections.Generic.List<string>())
                                {
                                    sb.AppendLine($"            { _paramsName }[\"{p}\"] = {p};");
                                }
                                sb.AppendLine($"            await DbHelpers.ExecuteAsync({_sqlTempExec}, { _paramsName });");
                            }
                            else
                            {
                                sb.AppendLine($"            await DbHelpers.ExecuteAsync({_sqlTempExec});");
                            }
                        }
                        break;
                    case RpgStatementType.ApiCall:
                        sb.AppendLine($"            // API CALL: {s.Expression}");
                        if (!string.IsNullOrEmpty(s.ApiMethod) && !string.IsNullOrEmpty(s.ApiUrl))
                        {
                            // prepare headers if any
                            if (s.ApiHeaders != null && s.ApiHeaders.Count > 0)
                            {
                                var _hdrsName = GetTemp("_hdrs");
                                sb.AppendLine("            var " + _hdrsName + " = new System.Collections.Generic.Dictionary<string,string>();");
                                foreach (var kv in s.ApiHeaders ?? new System.Collections.Generic.Dictionary<string,string>())
                                {
                                    sb.AppendLine($"            { _hdrsName }[\"{kv.Key}\"] = \"{kv.Value}\";");
                                }
                                sb.AppendLine($"            var _resp = await ApiHelpers.CallAsync(\"{s.ApiMethod}\", \"{s.ApiUrl}\", \"{(s.ApiBody ?? string.Empty).Replace("\"", "\\\"")}\", { _hdrsName });");
                            }
                            else
                            {
                                sb.AppendLine($"            var _resp = await ApiHelpers.CallAsync(\"{s.ApiMethod}\", \"{s.ApiUrl}\", \"{(s.ApiBody ?? string.Empty).Replace("\"", "\\\"")}\");");
                            }
                            sb.AppendLine($"            // TODO: process _resp (e.g., parse JSON and map to variables)");
                            if (s.ApiMappings != null && s.ApiMappings.Count > 0)
                            {
                                sb.AppendLine("            var _json = System.Text.Json.JsonDocument.Parse(_resp);");
                                int _tmpCounter = 0;
                                foreach (var m in s.ApiMappings ?? new System.Collections.Generic.List<ApiMapping>())
                                {
                                    sb.AppendLine("            try");
                                    sb.AppendLine("            {");
                                    sb.AppendLine("                var _el = _json.RootElement;");
                                    sb.AppendLine($"                var _parts = \"{m.Path}\".Split('.');");
                                    sb.AppendLine("                foreach (var _p in _parts)");
                                    sb.AppendLine("                {");
                                    sb.AppendLine("                    if (_p.Contains('['))");
                                    sb.AppendLine("                    {");
                                    sb.AppendLine("                        var idxStart = _p.IndexOf('[');");
                                    sb.AppendLine("                        var prop = _p.Substring(0, idxStart);");
                                    sb.AppendLine("                        var idxEnd = _p.IndexOf(']', idxStart);");
                                    sb.AppendLine("                        var idxStr = _p.Substring(idxStart+1, idxEnd - idxStart - 1);");
                                    sb.AppendLine("                        if (!string.IsNullOrEmpty(prop)) _el = _el.GetProperty(prop);");
                                    sb.AppendLine("                        if (int.TryParse(idxStr, out var __idx)) _el = _el[__idx];");
                                    sb.AppendLine("                    }");
                                    sb.AppendLine("                    else");
                                    sb.AppendLine("                    {");
                                    sb.AppendLine("                        _el = _el.GetProperty(_p);");
                                    sb.AppendLine("                    }");
                                    sb.AppendLine("                }");
                                    sb.AppendLine("                var _val = _el.ToString();");
                                    // use declared types when available
                                    foreach (var _l in EmitConversionLines(m.TargetVar, "_val", null, ref _tmpCounter))
                                    {
                                        sb.AppendLine("                " + _l);
                                    }
                                    sb.AppendLine("            }");
                                    sb.AppendLine("            catch { }");
                                }
                            }
                        }
                        break;
                    case RpgStatementType.RpgOp:
                        {
                            var opLine = (s.RpgOp ?? string.Empty).ToUpperInvariant();
                            var parts = (s.Expression ?? string.Empty).Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                            if (parts.Length > 0)
                            {
                                var op = parts[0].ToUpperInvariant();
                                var lengthBeforeOp = sb.Length;
                                switch (op)
                                {
                                    case "CHAIN":
                                        if (parts.Length >= 3)
                                        {
                                            var file = parts[1];
                                            var key = parts[2];
                                            var chainTemp = GetTemp("_chain");
                                            sb.AppendLine($"            var {chainTemp} = FileHelpers.Chain(\"{file}\", {key});");
                                            if (s.ResultingIndicators != null && s.ResultingIndicators.Count > 0 && !string.IsNullOrEmpty(s.ResultingIndicators[0]))
                                                sb.AppendLine($"            _indicators.Set(\"{s.ResultingIndicators[0]}\", {chainTemp}.found);");
                                        }
                                        break;
                                    case "SETLL":
                                        if (parts.Length >= 3)
                                        {
                                            var file = parts[1];
                                            var key = parts[2];
                                            sb.AppendLine($"            FileHelpers.SetLowerLimit(\"{file}\", {key});");
                                        }
                                        break;
                                    case "READE":
                                        if (parts.Length >= 3)
                                        {
                                            var file = parts[1];
                                            var key = parts[2];
                                            var readeTemp = GetTemp("_reade");
                                            sb.AppendLine($"            var {readeTemp} = FileHelpers.ReadEqualKey(\"{file}\", {key});");
                                            if (s.ResultingIndicators != null && s.ResultingIndicators.Count > 0 && !string.IsNullOrEmpty(s.ResultingIndicators[0]))
                                                sb.AppendLine($"            _indicators.Set(\"{s.ResultingIndicators[0]}\", !{readeTemp}.matched);");
                                        }
                                        break;
                                    case "DELET":
                                        if (parts.Length >= 2)
                                        {
                                            var file = parts[1];
                                            var deletTemp = GetTemp("_delet");
                                            sb.AppendLine($"            var {deletTemp} = FileHelpers.Delete(\"{file}\");");
                                            if (s.ResultingIndicators != null && s.ResultingIndicators.Count > 0 && !string.IsNullOrEmpty(s.ResultingIndicators[0]))
                                                sb.AppendLine($"            _indicators.Set(\"{s.ResultingIndicators[0]}\", !{deletTemp});");
                                        }
                                        break;
                                    case "CLOSE":
                                        if (parts.Length >= 2)
                                            sb.AppendLine($"            FileHelpers.Close(\"{parts[1]}\");");
                                        break;
                                    case "DSPLY":
                                        {
                                            var dsplyToks = TokenizeRespectingQuotes(s.Expression ?? string.Empty);
                                            if (dsplyToks.Count >= 2)
                                            {
                                                var msg = TranslateIndicatorRefs(dsplyToks[1]);
                                                if (dsplyToks.Count >= 3)
                                                {
                                                    var res = dsplyToks[2];
                                                    declared.TryGetValue(res, out var resType);
                                                    sb.AppendLine($"            Console.WriteLine({msg});");
                                                    var lineTemp = GetTemp("_dsplyLine");
                                                    sb.AppendLine($"            var {lineTemp} = Console.ReadLine();");
                                                    int _dsplyTmp = 0;
                                                    foreach (var cl in EmitConversionLines(res, lineTemp, resType, ref _dsplyTmp))
                                                        sb.AppendLine("            " + cl);
                                                }
                                                else
                                                {
                                                    sb.AppendLine($"            Console.WriteLine({msg});");
                                                }
                                            }
                                        }
                                        break;
                                    case "ADD":
                                        {
                                            // Support: ADD target source  OR  ADD a b result
                                            if (parts.Length == 3)
                                            {
                                                var target = parts[1];
                                                var src = parts[2];
                                                sb.AppendLine($"            {target} = {target} + {src};");
                                            }
                                            else if (parts.Length >= 4)
                                            {
                                                var a = parts[1];
                                                var b = parts[2];
                                                var res = parts[3];
                                                sb.AppendLine($"            {res} = {a} + {b};");
                                            }
                                        }
                                        break;
                                    case "Z-ADD":
                                        // Factor 1 is always blank for Z-ADD: Result is zeroed then Factor 2 added,
                                        // which is equivalent to a plain assignment. Form: Z-ADD source result
                                        if (parts.Length >= 3)
                                        {
                                            var src = parts[1];
                                            var res = parts[2];
                                            sb.AppendLine($"            {res} = {src};");
                                        }
                                        break;
                                    case "Z-SUB":
                                        // Factor 1 is always blank for Z-SUB: Result is zeroed then Factor 2 subtracted,
                                        // which is equivalent to negation. Form: Z-SUB source result
                                        if (parts.Length >= 3)
                                        {
                                            var src = parts[1];
                                            var res = parts[2];
                                            sb.AppendLine($"            {res} = -{src};");
                                        }
                                        break;
                                    case "SUB":
                                        if (parts.Length == 3)
                                            sb.AppendLine($"            {parts[1]} = {parts[1]} - {parts[2]};");
                                        else if (parts.Length >= 4)
                                            sb.AppendLine($"            {parts[3]} = {parts[1]} - {parts[2]};");
                                        break;
                                    case "MUL":
                                    case "MULT":
                                        if (parts.Length == 3)
                                            sb.AppendLine($"            {parts[1]} = {parts[1]} * {parts[2]};");
                                        else if (parts.Length >= 4)
                                            sb.AppendLine($"            {parts[3]} = {parts[1]} * {parts[2]};");
                                        break;
                                    case "DIV":
                                        {
                                            // capture Factor 1's pre-division value so an immediately following MVR
                                            // can compute the true remainder even when Result aliases Factor 1
                                            string? a = null, b = null, res = null;
                                            if (parts.Length == 3) { a = parts[1]; b = parts[2]; res = parts[1]; }
                                            else if (parts.Length >= 4) { a = parts[1]; b = parts[2]; res = parts[3]; }
                                            if (a != null && b != null && res != null)
                                            {
                                                var origTemp = GetTemp("_divOrig");
                                                sb.AppendLine($"            var {origTemp} = {a};");
                                                sb.AppendLine($"            {res} = {a} / {b};");
                                                var remTemp = GetTemp("_divRem");
                                                sb.AppendLine($"            var {remTemp} = {origTemp} % {b};");
                                                lastDivRemainderTemp = remTemp;
                                            }
                                        }
                                        break;
                                    case "MVR":
                                        if (parts.Length >= 2 && lastDivRemainderTemp != null)
                                        {
                                            sb.AppendLine($"            {parts[1]} = {lastDivRemainderTemp};");
                                            lastDivRemainderTemp = null;
                                        }
                                        break;
                                    case "SQRT":
                                        if (parts.Length >= 3)
                                        {
                                            var src = parts[1];
                                            var res = parts[2];
                                            declared.TryGetValue(res, out var sqrtResType);
                                            var castExpr = sqrtResType == "int" ? "(int)" : sqrtResType == "decimal" ? "(decimal)" : string.Empty;
                                            sb.AppendLine($"            {res} = {castExpr}Math.Sqrt((double){src});");
                                        }
                                        break;
                                    case "XFOOT":
                                        if (parts.Length >= 3)
                                        {
                                            var arr = parts[1];
                                            var res = parts[2];
                                            sb.AppendLine($"            {res} = System.Linq.Enumerable.Sum({arr});");
                                        }
                                        break;
                                    case "MOVEA":
                                        if (parts.Length >= 3)
                                        {
                                            var src = parts[1];
                                            var res = parts[2];
                                            var startArg = parts.Length >= 4 ? parts[3] : "0";
                                            sb.AppendLine($"            ArrayHelpers.MoveArray({src}, {res}, {startArg});");
                                        }
                                        break;
                                    case "MOVE":
                                    case "MOVEL":
                                        if (parts.Length >= 3)
                                        {
                                            var src = parts[1];
                                            var res = parts[2];
                                            declared.TryGetValue(res, out var moveResType);
                                            if (string.IsNullOrEmpty(moveResType) || moveResType == "string" || moveResType == "object")
                                                sb.AppendLine($"            {res} = ({src})?.ToString();");
                                            else if (moveResType == "int")
                                                sb.AppendLine($"            {res} = Convert.ToInt32({src});");
                                            else if (moveResType == "decimal")
                                                sb.AppendLine($"            {res} = Convert.ToDecimal({src});");
                                            else if (moveResType == "DateTime")
                                                sb.AppendLine($"            {res} = Convert.ToDateTime({src});");
                                            else
                                                sb.AppendLine($"            {res} = {src};");
                                        }
                                        break;
                                    case "TESTN":
                                        if (parts.Length >= 2 && s.ResultingIndicators != null)
                                        {
                                            var field = parts[1];
                                            var inds = s.ResultingIndicators;
                                            if (inds.Count > 0 && !string.IsNullOrEmpty(inds[0]))
                                                sb.AppendLine($"            _indicators.Set(\"{inds[0]}\", TextTests.IsAllNumeric(({field})?.ToString()));");
                                            if (inds.Count > 1 && !string.IsNullOrEmpty(inds[1]))
                                                sb.AppendLine($"            _indicators.Set(\"{inds[1]}\", TextTests.IsNumericWithLeadingBlanks(({field})?.ToString()));");
                                            if (inds.Count > 2 && !string.IsNullOrEmpty(inds[2]))
                                                sb.AppendLine($"            _indicators.Set(\"{inds[2]}\", TextTests.IsAllBlank(({field})?.ToString()));");
                                        }
                                        break;
                                    case "TESTZ":
                                        // Simplified: tests the numeric sign of the field rather than the raw
                                        // storage zone/sign nibble (no byte-level field model exists).
                                        if (parts.Length >= 2 && s.ResultingIndicators != null)
                                        {
                                            var field = parts[1];
                                            var inds = s.ResultingIndicators;
                                            if (inds.Count > 0 && !string.IsNullOrEmpty(inds[0]))
                                                sb.AppendLine($"            _indicators.Set(\"{inds[0]}\", ({field}) > 0);");
                                            if (inds.Count > 1 && !string.IsNullOrEmpty(inds[1]))
                                                sb.AppendLine($"            _indicators.Set(\"{inds[1]}\", ({field}) < 0);");
                                            if (inds.Count > 2 && !string.IsNullOrEmpty(inds[2]))
                                                sb.AppendLine($"            _indicators.Set(\"{inds[2]}\", ({field}) == 0);");
                                        }
                                        break;
                                    case "SETON":
                                    case "SETOF":
                                    case "SETOFF":
                                        {
                                            var state = op == "SETON";
                                            for (int pi = 1; pi < parts.Length; pi++)
                                            {
                                                sb.AppendLine($"            _indicators.Set(\"{parts[pi]}\", {(state ? "true" : "false")});");
                                            }
                                        }
                                        break;
                                    case "EXCPT":
                                        if (parts.Length >= 2)
                                        {
                                            var file = parts[1];
                                            var excptRecTemp = GetTemp("_excptRec");
                                            EmitRecordFromFieldExprPairs(sb, excptRecTemp, parts.Length >= 3 ? parts[2] : string.Empty);
                                            sb.AppendLine($"            FileHelpers.Append(\"{file}\", {excptRecTemp});");
                                        }
                                        break;
                                    case "TIME":
                                        if (parts.Length >= 2)
                                        {
                                            var res = parts[1];
                                            declared.TryGetValue(res, out var timeResType);
                                            if (timeResType == "DateTime")
                                                sb.AppendLine($"            {res} = DateTime.Now;");
                                            else if (timeResType == "int")
                                                sb.AppendLine($"            {res} = int.Parse(DateTime.Now.ToString(\"HHmmss\"));");
                                            else if (timeResType == "decimal")
                                                sb.AppendLine($"            {res} = decimal.Parse(DateTime.Now.ToString(\"HHmmss\"));");
                                            else
                                                sb.AppendLine($"            {res} = DateTime.Now.ToString(\"HHmmss\");");
                                        }
                                        break;
                                    case "DUMP":
                                        // Simplified: a real symbolic (all-variables) dump isn't reflectable from
                                        // generated top-level code, especially across subroutine (local function) scopes.
                                        sb.AppendLine("            Console.WriteLine(\"DUMP: program state dump requested at this point\");");
                                        break;
                                    case "DEBUG":
                                        {
                                            var dbgToks = TokenizeRespectingQuotes(s.Expression ?? string.Empty);
                                            if (dbgToks.Count >= 2)
                                            {
                                                var label = dbgToks[1];
                                                if (dbgToks.Count >= 3)
                                                {
                                                    var item = TranslateIndicatorRefs(dbgToks[2]);
                                                    sb.AppendLine($"            Console.WriteLine(\"DEBUG \" + {label} + \": \" + ({item}));");
                                                }
                                                else
                                                {
                                                    sb.AppendLine($"            Console.WriteLine(\"DEBUG \" + {label});");
                                                }
                                            }
                                        }
                                        break;
                                    case "LOKUP":
                                        if (parts.Length >= 3)
                                        {
                                            var searchVal = parts[1];
                                            var arr = parts[2];
                                            var lokupTemp = GetTemp("_lokup");
                                            sb.AppendLine($"            var {lokupTemp} = ArrayHelpers.Lookup({arr}, {searchVal});");
                                            if (s.ResultingIndicators != null && s.ResultingIndicators.Count > 0 && !string.IsNullOrEmpty(s.ResultingIndicators[0]))
                                                sb.AppendLine($"            _indicators.Set(\"{s.ResultingIndicators[0]}\", {lokupTemp} >= 0);");
                                            if (parts.Length >= 4)
                                                sb.AppendLine($"            {parts[3]} = {lokupTemp};");
                                        }
                                        break;
                                    case "SORTA":
                                        if (parts.Length >= 2)
                                        {
                                            var arr = parts[1];
                                            var desc = parts.Length >= 3 && parts[2].Equals("DESC", StringComparison.OrdinalIgnoreCase);
                                            sb.AppendLine($"            System.Array.Sort({arr});");
                                            if (desc) sb.AppendLine($"            System.Array.Reverse({arr});");
                                        }
                                        break;
                                    default:
                                        sb.AppendLine($"            // unhandled RPG op: {s.Expression}");
                                        diagnostics?.Add(new GeneratorDiagnostic { Line = s.Line, Message = $"{s.RpgOp} is recognized but not implemented; it will be skipped." });
                                        break;
                                }
                                // a handled opcode emits nothing when its operands don't match any accepted form
                                if (sb.Length == lengthBeforeOp)
                                    diagnostics?.Add(new GeneratorDiagnostic { Line = s.Line, Message = op == "MVR"
                                        ? "MVR generated no code: it needs a result operand and must directly follow a DIV."
                                        : $"{op} generated no code: check its operands against the expected syntax." });
                            }
                        }
                        break;
                    default:
                        sb.AppendLine($"            // unknown: {s.Raw}");
                        if (!consumedDbMaps.Contains(s))
                            diagnostics?.Add(new GeneratorDiagnostic { Line = s.Line, Message = "Unrecognized statement; it will be skipped." });
                        break;
                }
                if (sourcePath != null && s.Line.HasValue && sb.Length > stmtStart)
                {
                    MapToSourceLine(sb, stmtStart, s.Line.Value, sourcePath);
                    anyLineMapped = true;
                }
            }
            if (anyLineMapped)
                sb.AppendLine("#line default");

            sb.AppendLine("        }");
            sb.AppendLine();
            sb.AppendLine("        public static void Run()");
            sb.AppendLine("        {");
            sb.AppendLine("            RunAsync().GetAwaiter().GetResult();");
            sb.AppendLine("        }");
            sb.AppendLine("    }");
            sb.AppendLine("}");
            return sb.ToString();
        }

        // Prefixes every line appended since `start` with "#line N" so all of a statement's
        // generated lines (a statement often emits several, e.g. a comment plus code) map to its
        // source line; a single "#line N" would map the following lines to N+1, N+2, ...
        private static void MapToSourceLine(StringBuilder sb, int start, int line, string sourcePath)
        {
            var chunk = sb.ToString(start, sb.Length - start);
            sb.Length = start;
            var directive = $"#line {line} \"{sourcePath}\"";
            foreach (var l in chunk.Split(Environment.NewLine))
            {
                if (l.Length == 0) continue;
                sb.AppendLine(directive);
                sb.AppendLine(l);
            }
        }

        private static readonly System.Text.RegularExpressions.Regex IndicatorRefPattern =
            new(@"\*IN\(([A-Za-z0-9]{1,4})\)|\*IN([A-Za-z0-9]{1,4})", System.Text.RegularExpressions.RegexOptions.Compiled);

        // Rewrites *IN01 / *IN(01) / *INLR style indicator references embedded in raw
        // user expressions (EVAL/IF/DO conditions) into lookups against _indicators.
        private static string TranslateIndicatorRefs(string expr)
        {
            if (string.IsNullOrEmpty(expr)) return expr;
            return IndicatorRefPattern.Replace(expr, m =>
            {
                var name = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value;
                return $"_indicators.Get(\"{name.ToUpperInvariant()}\")";
            });
        }

        // Splits on whitespace like the rest of the RpgOp parsing, but keeps double-quoted
        // spans intact - needed for DSPLY's free-text message argument.
        private static List<string> TokenizeRespectingQuotes(string input)
        {
            var tokens = new List<string>();
            var cur = new StringBuilder();
            var inQuotes = false;
            foreach (var c in input)
            {
                if (c == '"')
                {
                    inQuotes = !inQuotes;
                    cur.Append(c);
                    continue;
                }
                if (char.IsWhiteSpace(c) && !inQuotes)
                {
                    if (cur.Length > 0) { tokens.Add(cur.ToString()); cur.Clear(); }
                    continue;
                }
                cur.Append(c);
            }
            if (cur.Length > 0) tokens.Add(cur.ToString());
            return tokens;
        }

        // Builds a Dictionary<string, object?> record from a "field1=expr1,field2=expr2" clause -
        // shared by WRITE and EXCPT, the two opcodes that write a computed record to a file.
        private static void EmitRecordFromFieldExprPairs(StringBuilder sb, string recVarName, string fieldExprPairs)
        {
            sb.AppendLine($"            var {recVarName} = new System.Collections.Generic.Dictionary<string, object?>();");
            if (string.IsNullOrWhiteSpace(fieldExprPairs)) return;
            foreach (var pair in fieldExprPairs.Split(','))
            {
                var eq = pair.IndexOf('=');
                if (eq > 0)
                {
                    var fname = pair.Substring(0, eq).Trim();
                    var fexpr = pair.Substring(eq + 1).Trim();
                    sb.AppendLine($"            {recVarName}[\"{fname}\"] = {fexpr};");
                }
            }
        }

        private static string SanitizeLabel(string? name)
        {
            var n = string.IsNullOrEmpty(name) ? "lbl" : name;
            var sb2 = new StringBuilder("lbl_");
            foreach (var c in n)
            {
                sb2.Append(char.IsLetterOrDigit(c) ? c : '_');
            }
            return sb2.ToString();
        }

        private static string MapType(string rpgType, int? length)
        {
            var t = rpgType.ToUpperInvariant();
            if (t.StartsWith("INT") || t.StartsWith("INTEGER")) return "int";
            if (t.StartsWith("CHAR") || t.StartsWith("VARCHAR") || t.StartsWith("A")) return "string";
            if (t.StartsWith("DEC") || t.StartsWith("PACKED")) return "decimal";
            if (t.StartsWith("DATE")) return "DateTime";
            return "object";
        }

        private static IEnumerable<string> EmitConversionLines(string targetVar, string srcExpr, string? targetType, ref int tmpCounter)
        {
            // returns lines of code (no try/catch) that convert srcExpr to targetVar according to targetType
            var lines = new List<string>();
            if (string.IsNullOrEmpty(targetType) || targetType == "string" || targetType == "object")
            {
                lines.Add($"{targetVar} = ({srcExpr})?.ToString();");
                return lines;
            }

            var temp = "_v" + (++tmpCounter);
            lines.Add($"var {temp} = {srcExpr};");
            lines.Add($"if ({temp} == null) {{ {targetVar} = default; }}");
            if (targetType == "int")
            {
                lines.Add($"else if (int.TryParse({temp}.ToString(), out var _p)) {{ {targetVar} = _p; }} else {{ {targetVar} = Convert.ToInt32({temp}); }}");
            }
            else if (targetType == "decimal")
            {
                lines.Add($"else if (decimal.TryParse({temp}.ToString(), out var _p)) {{ {targetVar} = _p; }} else {{ {targetVar} = Convert.ToDecimal({temp}); }}");
            }
            else if (targetType == "DateTime")
            {
                lines.Add($"else if (DateTime.TryParse({temp}.ToString(), out var _p)) {{ {targetVar} = _p; }} else {{ {targetVar} = DateTime.Parse({temp}.ToString()); }}");
            }
            else
            {
                lines.Add($"else {{ {targetVar} = {temp}?.ToString(); }}");
            }

            return lines;
        }

        // helper used when embedding SQL into generated verbatim strings
        private static string EscapeForVerbatim(string s)
        {
            return s.Replace("\"\"", "\"\"").Replace("\"", "\"\"");
        }
    }
}
