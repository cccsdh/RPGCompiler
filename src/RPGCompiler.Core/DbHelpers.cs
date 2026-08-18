using System;
using System.Collections.Generic;
using System.Data;
using System.Text.RegularExpressions;
using System.Data.Common;
using Microsoft.Data.Sqlite;
using System.Threading.Tasks;

namespace RPGCompiler.Core
{
    public static class DbHelpers
    {
        // simple in-memory database for testing when provider==InMemory or connection string==InMemory
        private static readonly Dictionary<string, List<Dictionary<string, object?>>> _inMemoryDb = new(StringComparer.OrdinalIgnoreCase);
        private static Microsoft.Data.Sqlite.SqliteConnection? _sqliteMaster;
        private static string? _sqliteMasterConnStr;
        // Database helpers using Microsoft.Data.SqlClient. Connection string is read from
        // environment variable RPGCOMPILER_DB or from a provided parameter in the future.
        private static string GetConnectionString()
        {
            var env = Environment.GetEnvironmentVariable("RPGCOMPILER_DB");
            if (!string.IsNullOrEmpty(env)) return env;
            var cfg = Config.GetConnectionString();
            if (!string.IsNullOrEmpty(cfg)) return cfg;
            Console.WriteLine("[DbHelpers] WARNING: RPGCOMPILER_DB not set and no appsettings connection string found. Using in-memory fallback.");
            return string.Empty;
        }

        private static string NormalizeSql(string provider, string sql)
        {
            // convert :param placeholders to provider-specific placeholders
            // SQL Server uses @param, MySQL uses @param, Postgres uses @param (Npgsql supports @)
            // We'll replace :name with @name for all supported providers for simplicity.
            if (string.IsNullOrEmpty(sql)) return sql;
            // simple regex to replace :paramName with @paramName
            try
            {
                return Regex.Replace(sql, ":([a-zA-Z0-9_]+)", "@$1");
            }
            catch { return sql; }
        }

        private static (string sql, System.Collections.Generic.List<string> paramOrder) NormalizeSqlAndExtract(string provider, string sql, string? paramStyle)
        {
            var list = new System.Collections.Generic.List<string>();
            if (string.IsNullOrEmpty(sql)) return (sql, list);
            // find params in order
            var effectiveStyle = (paramStyle ?? Environment.GetEnvironmentVariable("RPGCOMPILER_DB_PARAM_STYLE") ?? "named");
            try
            {
                var matches = Regex.Matches(sql, ":([a-zA-Z0-9_]+)");
                foreach (Match m in matches)
                {
                    list.Add(m.Groups[1].Value);
                }

                if (effectiveStyle.Equals("positional", StringComparison.OrdinalIgnoreCase))
                {
                    var s = Regex.Replace(sql, ":([a-zA-Z0-9_]+)", "?");
                    return (s, list);
                }
                else if (effectiveStyle.Equals("dollar", StringComparison.OrdinalIgnoreCase))
                {
                    var i = 0;
                    var s = Regex.Replace(sql, ":([a-zA-Z0-9_]+)", m => "$" + (++i));
                    return (s, list);
                }
                else
                {
                    var s = Regex.Replace(sql, ":([a-zA-Z0-9_]+)", "@$1");
                    return (s, list);
                }
            }
            catch
            {
                return (sql, list);
            }
        }

        // Public helper for testing/inspection: returns normalized SQL and parameter order
        public static (string Sql, System.Collections.Generic.List<string> ParamOrder) PrepareSqlForProvider(string sql, string? provider = null)
        {
            provider ??= GetProvider();
            var style = Config.GetDbParameterStyle() ?? Config.GetEffectiveDbParamStyle();
            var (nsql, order) = NormalizeSqlAndExtract(provider, sql, style);
            return (nsql, order);
        }

        private static DbConnection CreateConnection(string provider, string cs)
        {
            provider = (provider ?? "SqlServer").ToLowerInvariant();
            if (provider == "mysql" || provider.Contains("mysql"))
            {
                return new MySqlConnector.MySqlConnection(cs);
            }
            if (provider == "npgsql" || provider == "postgres" || provider.Contains("post"))
            {
                return new Npgsql.NpgsqlConnection(cs);
            }
            if (provider.Contains("sqlite") || provider.Contains("sqliteinmemory") || cs?.StartsWith("Data Source=:memory:", StringComparison.OrdinalIgnoreCase) == true)
            {
                return new Microsoft.Data.Sqlite.SqliteConnection(cs);
            }
            // default to SQL Server
            return new Microsoft.Data.SqlClient.SqlConnection(cs);
        }

        private static DbParameter CreateParameter(string provider, string name, object val)
        {
            provider = (provider ?? "SqlServer").ToLowerInvariant();
            if (provider == "mysql" || provider.Contains("mysql"))
            {
                return new MySqlConnector.MySqlParameter(name, val);
            }
            if (provider == "npgsql" || provider == "postgres" || provider.Contains("post"))
            {
                return new Npgsql.NpgsqlParameter(name, val);
            }
            return new Microsoft.Data.SqlClient.SqlParameter(name, val);
        }

        private static string GetProvider()
        {
            var p = Environment.GetEnvironmentVariable("RPGCOMPILER_DB_PROVIDER");
            if (!string.IsNullOrEmpty(p)) return p;
            var cfg = Config.GetDbProvider();
            if (!string.IsNullOrEmpty(cfg)) return cfg;
            // allow mode to override provider (e.g., Sqlite:InMemory)
            var mode = Config.GetDbConnectionMode();
            if (!string.IsNullOrEmpty(mode))
            {
                if (mode.IndexOf("sqlite", StringComparison.OrdinalIgnoreCase) >= 0) return "Sqlite";
                if (mode.IndexOf("inmemory", StringComparison.OrdinalIgnoreCase) >= 0) return "InMemory";
            }
            return "SqlServer"; // default
        }

        public static List<Dictionary<string, object?>> Query(string sql, Dictionary<string, object?>? parameters = null)
        {
            Console.WriteLine($"[DbHelpers] Query executed: {sql}");
            var cs = GetConnectionString();
            if (string.IsNullOrEmpty(cs))
            {
                return new List<Dictionary<string, object?>>();
            }

            var provider = GetProvider();
            if ((provider ?? "").ToLowerInvariant().Contains("memory") || (cs ?? "").ToLowerInvariant() == "inmemory")
            {
                Console.WriteLine("[DbHelpers] Using in-memory DB provider for Query.");
                return HandleInMemoryQuery(sql, parameters);
            }

            var rows = new List<Dictionary<string, object?>>();
            using (var conn = CreateConnection(provider, cs))
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = NormalizeSql(provider, sql);
                if (parameters != null)
                {
                    foreach (var kv in parameters)
                    {
                        var pname = kv.Key.StartsWith("@") ? kv.Key : "@" + kv.Key;
                        var val = kv.Value ?? DBNull.Value;
                        var p = CreateParameter(provider, pname, val);
                        cmd.Parameters.Add(p);
                    }
                }
                try
                {
                    conn.Open();
                    using var rdr = cmd.ExecuteReader();
                    while (rdr.Read())
                    {
                        var dict = new Dictionary<string, object?>();
                        for (int i = 0; i < rdr.FieldCount; i++)
                        {
                            dict[rdr.GetName(i)] = rdr.IsDBNull(i) ? null : rdr.GetValue(i);
                        }
                        rows.Add(dict);
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[DbHelpers] Query failed: {ex.Message}");
                    return new List<Dictionary<string, object?>>();
                }
            }

            return rows;
        }

        public static async System.Threading.Tasks.Task<List<Dictionary<string, object?>>> QueryAsync(string sql, Dictionary<string, object?>? parameters = null)
        {
            Console.WriteLine($"[DbHelpers] QueryAsync executed: {sql}");
            var cs = GetConnectionString();
            if (string.IsNullOrEmpty(cs))
            {
                return new List<Dictionary<string, object?>>();
            }

            var rows = new List<Dictionary<string, object?>>();
            var provider = GetProvider();
            if ((provider ?? "").ToLowerInvariant().Contains("memory") || (cs ?? "").ToLowerInvariant() == "inmemory")
            {
                Console.WriteLine("[DbHelpers] Using in-memory DB provider for QueryAsync.");
                return HandleInMemoryQuery(sql, parameters);
            }
            using (var conn = CreateConnection(provider, cs))
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = NormalizeSql(provider, sql);
                if (parameters != null)
                {
                    foreach (var kv in parameters)
                    {
                        var pname = kv.Key.StartsWith("@") ? kv.Key : "@" + kv.Key;
                        var val = kv.Value ?? DBNull.Value;
                        var p = CreateParameter(provider, pname, val);
                        cmd.Parameters.Add(p);
                    }
                }
                try
                {
                    await conn.OpenAsync().ConfigureAwait(false);
                    using var rdr = await cmd.ExecuteReaderAsync().ConfigureAwait(false);
                    while (await rdr.ReadAsync().ConfigureAwait(false))
                    {
                        var dict = new Dictionary<string, object?>();
                        for (int i = 0; i < rdr.FieldCount; i++)
                        {
                            var v = await TaskFromReaderGetValueAsync(rdr, i).ConfigureAwait(false);
                            // convert byte[] to base64 string to make it easier to transport in generated code
                            if (v is byte[] b) dict[rdr.GetName(i)] = Convert.ToBase64String(b);
                            else dict[rdr.GetName(i)] = v;
                        }
                        rows.Add(dict);
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[DbHelpers] QueryAsync failed: {ex.Message}");
                    return new List<Dictionary<string, object?>>();
                }
            }

            return rows;
        }

        private static async System.Threading.Tasks.Task<object?> TaskFromReaderGetValueAsync(DbDataReader rdr, int i)
        {
            // DbDataReader doesn't have an async GetValue; just call synchronously.
            await System.Threading.Tasks.Task.Yield();
            return rdr.IsDBNull(i) ? null : rdr.GetValue(i);
        }

        public static int Execute(string sql, Dictionary<string, object?>? parameters = null)
        {
            Console.WriteLine($"[DbHelpers] Execute SQL: {sql}");
            var cs = GetConnectionString();
            if (string.IsNullOrEmpty(cs))
            {
                return 0;
            }

            var provider = GetProvider();
            if ((provider ?? "").ToLowerInvariant().Contains("memory") || (cs ?? "").ToLowerInvariant() == "inmemory")
            {
                Console.WriteLine("[DbHelpers] Using in-memory DB provider for Execute.");
                return HandleInMemoryExecute(sql, parameters);
            }

            try
            {
                using var conn = CreateConnection(provider, cs);
                using var cmd = conn.CreateCommand();
                cmd.CommandText = NormalizeSql(provider, sql);
                if (parameters != null)
                {
                    foreach (var kv in parameters)
                    {
                        var pname = kv.Key.StartsWith("@") ? kv.Key : "@" + kv.Key;
                        var val = kv.Value ?? DBNull.Value;
                        var p = CreateParameter(provider, pname, val);
                        cmd.Parameters.Add(p);
                    }
                }
                conn.Open();
                return cmd.ExecuteNonQuery();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[DbHelpers] Execute failed: {ex.Message}");
                return 0;
            }
        }

        public static async System.Threading.Tasks.Task<int> ExecuteAsync(string sql, Dictionary<string, object?>? parameters = null)
        {
            Console.WriteLine($"[DbHelpers] ExecuteAsync SQL: {sql}");
            var cs = GetConnectionString();
            if (string.IsNullOrEmpty(cs))
            {
                return 0;
            }

            var provider = GetProvider();
            if ((provider ?? "").ToLowerInvariant().Contains("memory") || (cs ?? "").ToLowerInvariant() == "inmemory")
            {
                Console.WriteLine("[DbHelpers] Using in-memory DB provider for ExecuteAsync.");
                return await System.Threading.Tasks.Task.FromResult(HandleInMemoryExecute(sql, parameters)).ConfigureAwait(false);
            }

            try
            {
                using var conn = CreateConnection(provider, cs);
                using var cmd = conn.CreateCommand();
                cmd.CommandText = NormalizeSql(provider, sql);
                if (parameters != null)
                {
                    foreach (var kv in parameters)
                    {
                        var pname = kv.Key.StartsWith("@") ? kv.Key : "@" + kv.Key;
                        var val = kv.Value ?? DBNull.Value;
                        var p = CreateParameter(provider, pname, val);
                        cmd.Parameters.Add(p);
                    }
                }
                await conn.OpenAsync().ConfigureAwait(false);
                return await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[DbHelpers] ExecuteAsync failed: {ex.Message}");
                return 0;
            }
        }

        private static object? ExtractParam(Dictionary<string, object?>? parameters, string name)
        {
            if (parameters == null) return null;
            if (parameters.TryGetValue(name, out var v)) return v;
            if (parameters.TryGetValue("@" + name, out v)) return v;
            return null;
        }

        private static (string sql, System.Collections.Generic.List<string> paramOrder) PrepareSqlForSqlite(string sql)
        {
            // For sqlite we will use named @param placeholders
            var (nsql, order) = NormalizeSqlAndExtract("sqlite", sql, "named");
            return (nsql, order);
        }

        private static void EnsureSqliteMasterOpen(string cs)
        {
            if (_sqliteMaster != null && _sqliteMasterConnStr == cs && _sqliteMaster.State == System.Data.ConnectionState.Open) return;
            _sqliteMaster?.Dispose();
            _sqliteMaster = new Microsoft.Data.Sqlite.SqliteConnection(cs);
            _sqliteMaster.Open();
            _sqliteMasterConnStr = cs;
        }

        private static List<Dictionary<string, object?>> HandleInMemoryQuery(string sql, Dictionary<string, object?>? parameters)
        {
            var rows = new List<Dictionary<string, object?>>();
            // if configured for sqlite in-memory, execute SQL against an in-memory SQLite DB
            var mode = Config.GetDbConnectionMode();
            if (!string.IsNullOrEmpty(mode) && mode.IndexOf("sqlite", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                // ensure a shared in-memory sqlite master connection exists
                var cs = GetConnectionString();
                if (string.IsNullOrEmpty(cs) || cs.Equals("InMemory", StringComparison.OrdinalIgnoreCase))
                {
                    cs = "Data Source=RpgCompilerInMemory;Mode=Memory;Cache=Shared";
                }
                EnsureSqliteMasterOpen(cs);
                // normalize SQL to named parameters for sqlite
                var prep = PrepareSqlForSqlite(sql);
                using var conn = new Microsoft.Data.Sqlite.SqliteConnection(cs);
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = prep.sql;
                if (prep.paramOrder != null && prep.paramOrder.Count > 0 && parameters != null)
                {
                    foreach (var pn in prep.paramOrder)
                    {
                        var val = ExtractParam(parameters, pn) ?? DBNull.Value;
                        cmd.Parameters.AddWithValue("@" + pn, val);
                    }
                }
                using var rdr = cmd.ExecuteReader();
                while (rdr.Read())
                {
                    var dict = new Dictionary<string, object?>();
                    for (int i = 0; i < rdr.FieldCount; i++) dict[rdr.GetName(i)] = rdr.IsDBNull(i) ? null : rdr.GetValue(i);
                    rows.Add(dict);
                }
                return rows;
            }
            // very small SQL parsing: support simple SELECT * FROM table WHERE ... and return rows from in-memory table if exists
            var m = Regex.Match(sql, "select\\s+(.*?)\\s+from\\s+([a-zA-Z0-9_]+)", RegexOptions.IgnoreCase);
            if (m.Success)
            {
                var cols = m.Groups[1].Value.Trim();
                var table = m.Groups[2].Value.Trim();
                if (_inMemoryDb.TryGetValue(table, out var tableRows))
                {
                    // simple WHERE id = :id handling
                    var whereMatch = Regex.Match(sql, "where\\s+(.*?)\\s*=\\s*[:@]?([a-zA-Z0-9_]+)", RegexOptions.IgnoreCase);
                    if (whereMatch.Success)
                    {
                        var col = whereMatch.Groups[1].Value.Trim();
                        var pname = whereMatch.Groups[2].Value.Trim();
                        var pval = ExtractParam(parameters, pname);
                        foreach (var r in tableRows)
                        {
                            if (r.TryGetValue(col, out var v) && object.Equals(v, pval)) rows.Add(new Dictionary<string, object?>(r));
                        }
                    }
                    else
                    {
                        foreach (var r in tableRows) rows.Add(new Dictionary<string, object?>(r));
                    }
                }
                else
                {
                    // no table - return a fake single row; honor provided parameters when possible
                    var row = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                    if (cols == "*")
                    {
                        // supply Id/Name from parameters if set
                        row["id"] = ExtractParam(parameters, "id") ?? 1;
                        row["name"] = ExtractParam(parameters, "name")?.ToString() ?? "InMemoryUser";
                    }
                    else
                    {
                        foreach (var c in cols.Split(','))
                        {
                            var colName = c.Trim();
                            row[colName] = ExtractParam(parameters, colName) ?? GetDefaultForColumn(colName);
                        }
                    }
                    rows.Add(row);
                }
            }
            return rows;
        }

        private static object? GetDefaultForColumn(string col)
        {
            if (col.Equals("id", StringComparison.OrdinalIgnoreCase)) return 1;
            if (col.Equals("name", StringComparison.OrdinalIgnoreCase)) return "InMemoryUser";
            return null;
        }

        private static int HandleInMemoryExecute(string sql, Dictionary<string, object?>? parameters)
        {
            // support simple INSERT INTO table (col) VALUES (:p) and UPDATE/DELETE with WHERE id = :id
            var insert = Regex.Match(sql, "insert\\s+into\\s+([a-zA-Z0-9_]+)\\s*\\(([^)]+)\\)\\s*values\\s*\\(([^)]+)\\)", RegexOptions.IgnoreCase);
            if (insert.Success)
            {
                var table = insert.Groups[1].Value.Trim();
                var cols = insert.Groups[2].Value.Split(',');
                var vals = insert.Groups[3].Value.Split(',');
                var row = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < cols.Length && i < vals.Length; i++)
                {
                    var col = cols[i].Trim();
                    var vname = vals[i].Trim().TrimStart(':', '@');
                    row[col] = ExtractParam(parameters, vname);
                }
                if (!_inMemoryDb.TryGetValue(table, out var list)) { list = new List<Dictionary<string, object?>>(); _inMemoryDb[table] = list; }
                list.Add(row);
                return 1;
            }
            // If configured for sqlite in-memory mode, execute against sqlite
            var mode = Config.GetDbConnectionMode();
            if (!string.IsNullOrEmpty(mode) && mode.IndexOf("sqlite", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                var cs = GetConnectionString();
                if (string.IsNullOrEmpty(cs) || cs.Equals("InMemory", StringComparison.OrdinalIgnoreCase))
                    cs = "Data Source=RpgCompilerInMemory;Mode=Memory;Cache=Shared";
                EnsureSqliteMasterOpen(cs);
                var prep = PrepareSqlForSqlite(sql);
                using var conn = new Microsoft.Data.Sqlite.SqliteConnection(cs);
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = prep.sql;
                if (prep.paramOrder != null && prep.paramOrder.Count > 0 && parameters != null)
                {
                    foreach (var pn in prep.paramOrder)
                    {
                        var val = ExtractParam(parameters, pn) ?? DBNull.Value;
                        cmd.Parameters.AddWithValue("@" + pn, val);
                    }
                }
                return cmd.ExecuteNonQuery();
            }
            var update = Regex.Match(sql, "update\\s+([a-zA-Z0-9_]+)\\s+set\\s+(.*?)\\s+where\\s+(.*?)$", RegexOptions.IgnoreCase);
            if (update.Success)
            {
                var table = update.Groups[1].Value.Trim();
                var setPart = update.Groups[2].Value;
                var wherePart = update.Groups[3].Value;
                if (_inMemoryDb.TryGetValue(table, out var list))
                {
                    // naive: support single equality in WHERE
                    var wm = Regex.Match(wherePart, "([a-zA-Z0-9_]+)\\s*=\\s*[:@]?([a-zA-Z0-9_]+)", RegexOptions.IgnoreCase);
                    object? target = null; string key = null;
                    if (wm.Success) { key = wm.Groups[1].Value; target = ExtractParam(parameters, wm.Groups[2].Value); }
                    int changed = 0;
                    foreach (var r in list)
                    {
                        if (key == null || (r.TryGetValue(key, out var v) && object.Equals(v, target)))
                        {
                            // apply set
                            var parts = setPart.Split(',');
                            foreach (var p in parts)
                            {
                                var kv = p.Split('='); if (kv.Length==2) { var col = kv[0].Trim(); var valName = kv[1].Trim().TrimStart(':','@'); r[col] = ExtractParam(parameters, valName); }
                            }
                            changed++;
                        }
                    }
                    return changed;
                }
                return 0;
            }
            var delete = Regex.Match(sql, "delete\\s+from\\s+([a-zA-Z0-9_]+)\\s+where\\s+(.*?)$", RegexOptions.IgnoreCase);
            if (delete.Success)
            {
                var table = delete.Groups[1].Value.Trim();
                var wherePart = delete.Groups[2].Value;
                if (_inMemoryDb.TryGetValue(table, out var list))
                {
                    var wm = Regex.Match(wherePart, "([a-zA-Z0-9_]+)\\s*=\\s*[:@]?([a-zA-Z0-9_]+)", RegexOptions.IgnoreCase);
                    if (wm.Success)
                    {
                        var key = wm.Groups[1].Value; var target = ExtractParam(parameters, wm.Groups[2].Value);
                        var toRemove = new List<Dictionary<string, object?>>();
                        foreach (var r in list) if (r.TryGetValue(key, out var v) && object.Equals(v, target)) toRemove.Add(r);
                        foreach (var r in toRemove) list.Remove(r);
                        return toRemove.Count;
                    }
                }
                return 0;
            }
            // unknown DML: return 0
            return 0;
        }
    }
}
