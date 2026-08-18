using System;
using System.Collections.Generic;
using System.Text;

namespace RPGCompiler.Core
{
    public static class Generator
    {
        public static string GenerateCSharp(IEnumerable<RpgStatement> statements, string @namespace = "RpgGenerated")
        {
            var stmtList = statements is System.Collections.Generic.IList<RpgStatement> ? (System.Collections.Generic.IList<RpgStatement>)statements : new List<RpgStatement>(statements);
            var declared = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var ds in stmtList)
            {
                if (ds.Type == RpgStatementType.Dcl && !string.IsNullOrEmpty(ds.VarName) && !string.IsNullOrEmpty(ds.VarType))
                {
                    declared[ds.VarName] = MapType(ds.VarType, ds.VarLength);
                }
            }

            // Consolidate standalone DbMap statements by attaching their mappings to the
            // most recent preceding DbQuery. This allows users to write DBQ-/DBMAP-
            // separately and generator to emit mapping against the query result.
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
                            break;
                        }
                    }
                }
            }

            var sb = new StringBuilder();
            int __genTempCounter = 0;
            string GetTemp(string baseName) => baseName + (++__genTempCounter);
            sb.AppendLine("using System;");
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

            foreach (var s in statements)
            {
                switch (s.Type)
                {
                    case RpgStatementType.Dcl:
                        if (!string.IsNullOrEmpty(s.VarName) && !string.IsNullOrEmpty(s.VarType))
                        {
                            var csType = MapType(s.VarType, s.VarLength);
                            sb.AppendLine($"            // declare {s.VarName} as {csType}");
                            sb.AppendLine($"            {csType} {s.VarName} = default; ");
                        }
                        else
                        {
                            sb.AppendLine($"            // declaration: {s.Raw}");
                        }
                        break;
                    case RpgStatementType.Eval:
                        if (!string.IsNullOrEmpty(s.Expression))
                        {
                            sb.AppendLine($"            // eval: {s.Expression}");
                            sb.AppendLine($"            {s.Expression};");
                        }
                        break;
                    case RpgStatementType.If:
                        sb.AppendLine($"            if ({s.Condition})");
                        sb.AppendLine("            {");
                        break;
                    case RpgStatementType.ElseIf:
                        sb.AppendLine($"            }} else if ({s.Condition})");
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
                        }
                        else if (!string.IsNullOrEmpty(s.Condition))
                        {
                            sb.AppendLine($"            while ({s.Condition})");
                            sb.AppendLine("            {");
                        }
                        else
                        {
                            sb.AppendLine("            while (true)");
                            sb.AppendLine("            {");
                        }
                        break;
                    case RpgStatementType.EndDo:
                        sb.AppendLine("            }");
                        break;
                    case RpgStatementType.Call:
                        if (!string.IsNullOrEmpty(s.SubroutineName)) sb.AppendLine($"            {s.SubroutineName}();");
                        break;
                    case RpgStatementType.Read:
                        sb.AppendLine($"            // READ: {s.Expression}");
                        // if there are RecordMappings attached, map them
                        if (s.RecordMappings != null && s.RecordMappings.Count > 0)
                        {
                            var _recName = GetTemp("_rec");
                            sb.AppendLine("            var " + _recName + " = RecordHelpers.Read(\"" + (s.Expression ?? string.Empty).Replace("\"", "\\\"") + "\");");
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
                        break;
                    case RpgStatementType.Write:
                        sb.AppendLine($"            // WRITE: {s.Expression}");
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
                                switch (op)
                                {
                                    case "READ":
                                    case "READP":
                                        // READ fileName -> simple record read helper
                                        if (parts.Length >= 2)
                                        {
                                            var file = parts[1];
                                            sb.AppendLine($"            // RPG READ {file}");
                                            sb.AppendLine($"            var _rec = RecordHelpers.Read(\"{file}\");");
                                            sb.AppendLine($"            // TODO: map _rec fields to variables");
                                        }
                                        break;
                                    case "WRITE":
                                        if (parts.Length >= 2)
                                        {
                                            var file = parts[1];
                                            sb.AppendLine($"            // RPG WRITE {file}");
                                            sb.AppendLine($"            RecordHelpers.Write(\"{file}\", null);");
                                        }
                                        break;
                                    case "CHAIN":
                                        if (parts.Length >= 3)
                                        {
                                            var file = parts[1];
                                            var key = parts[2];
                                            sb.AppendLine($"            // RPG CHAIN {file} {key}");
                                            sb.AppendLine($"            var _chain = RecordHelpers.Chain(\"{file}\", {key});");
                                            sb.AppendLine($"            // TODO: map _chain to variables");
                                        }
                                        break;
                                    case "SETLL":
                                        sb.AppendLine($"            // RPG SETLL: {s.Expression}");
                                        break;
                                    case "ADD":
                                    case "Z-ADD":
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
                                    case "SUB":
                                        if (parts.Length == 3)
                                            sb.AppendLine($"            {parts[1]} = {parts[1]} - {parts[2]};");
                                        else if (parts.Length >= 4)
                                            sb.AppendLine($"            {parts[3]} = {parts[1]} - {parts[2]};");
                                        break;
                                    case "MUL":
                                        if (parts.Length == 3)
                                            sb.AppendLine($"            {parts[1]} = {parts[1]} * {parts[2]};");
                                        else if (parts.Length >= 4)
                                            sb.AppendLine($"            {parts[3]} = {parts[1]} * {parts[2]};");
                                        break;
                                    case "DIV":
                                        if (parts.Length == 3)
                                            sb.AppendLine($"            {parts[1]} = {parts[1]} / {parts[2]};");
                                        else if (parts.Length >= 4)
                                            sb.AppendLine($"            {parts[3]} = {parts[1]} / {parts[2]};");
                                        break;
                                    default:
                                        sb.AppendLine($"            // unhandled RPG op: {s.Expression}");
                                        break;
                                }
                            }
                        }
                        break;
                    default:
                        sb.AppendLine($"            // unknown: {s.Raw}");
                        break;
                }
            }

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
