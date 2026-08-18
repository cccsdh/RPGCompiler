using System;
using System.Collections.Generic;
using System.Globalization;

namespace RPGCompiler.Core
{
    public static class Parser
    {
        // Small line-based parser for common RPG-like constructs.
        public static IEnumerable<RpgStatement> ParseLines(IEnumerable<string> lines)
        {
            RpgStatement? lastRead = null;
            RpgStatement? lastApiCall = null;
            RpgStatement? lastDbQuery = null;
            System.Collections.Generic.Dictionary<string,string>? pendingApiHeaders = null;
            foreach (var l in lines)
            {
                var line = l?.Trim();
                if (string.IsNullOrEmpty(line)) continue;
                var s = new RpgStatement { Raw = line };

                var up = line.ToUpperInvariant();
                bool IsOfficialRpgOp(string u)
                {
                    // expanded initial list of common RPG operations (exclude READ/WRITE which have dedicated parsing)
                    var ops = new[] {
                        "SETLL","CHAIN","EXFMT","CALLP","CALL","RETURN",
                        "MOVEL","MOVELC","Z-ADD","ADD","SUB","MUL","DIV","SETON","SETOFF",
                        "BEGSR","ENDSR","GOTO","ITER","LEAVE","LEAVESR","INTO","LIKE","NOTLIKE",
                        "TEST","TESTB","TESTN","TESTR","TESTV","TESTL","TESTD"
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
                }
                else if (up == "ENDDO" || up == "END DO")
                {
                    s.Type = RpgStatementType.EndDo;
                }
                else if (up.StartsWith("BEGSR"))
                {
                    s.Type = RpgStatementType.BeginSr;
                }
                else if (up.StartsWith("ENDSR"))
                {
                    s.Type = RpgStatementType.EndSr;
                }
                else if (up.StartsWith("CALL"))
                {
                    s.Type = RpgStatementType.Call;
                    var dash = line.IndexOf('-');
                    s.SubroutineName = dash >= 0 ? line.Substring(dash + 1).Trim() : line.Substring(4).Trim();
                }
                else if (IsOfficialRpgOp(up))
                {
                    // capture generic RPG op for future handling
                    s.Type = RpgStatementType.RpgOp;
                    var parts = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                    s.RpgOp = parts.Length > 0 ? parts[0] : line;
                    s.Expression = line;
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
                else if (up.StartsWith("READ"))
                {
                    s.Type = RpgStatementType.Read;
                    var dash = line.IndexOf('-');
                    s.Expression = dash >= 0 ? line.Substring(dash + 1).Trim() : line.Substring(4).Trim();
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
        }
    }
}
