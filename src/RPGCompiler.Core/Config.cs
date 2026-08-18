using System;
using System.IO;
using System.Text.Json;

namespace RPGCompiler.Core
{
    public static class Config
    {
        private static JsonDocument? _doc;
        private static void Load()
        {
            if (_doc != null) return;
            try
            {
                var path = Path.Combine(Directory.GetCurrentDirectory(), "appsettings.json");
                if (!File.Exists(path))
                {
                    // try project folder
                    path = Path.Combine(AppContext.BaseDirectory, "appsettings.json");
                    if (!File.Exists(path)) return;
                }
                var txt = File.ReadAllText(path);
                _doc = JsonDocument.Parse(txt);
            }
            catch
            {
                _doc = null;
            }
        }

        public static string? GetConnectionString()
        {
            // prefer environment variable
            var env = Environment.GetEnvironmentVariable("RPGCOMPILER_DB");
            if (!string.IsNullOrEmpty(env)) return env;

            Load();
            if (_doc == null) return null;
            try
            {
                if (_doc.RootElement.TryGetProperty("ConnectionStrings", out var cs) && cs.ValueKind == JsonValueKind.Object)
                {
                    if (cs.TryGetProperty("RPGCompiler", out var v) && v.ValueKind == JsonValueKind.String)
                        return v.GetString();
                    if (cs.TryGetProperty("DefaultConnection", out var v2) && v2.ValueKind == JsonValueKind.String)
                        return v2.GetString();
                }

                if (_doc.RootElement.TryGetProperty("RPGCompiler", out var rpg) && rpg.ValueKind == JsonValueKind.Object)
                {
                    if (rpg.TryGetProperty("ConnectionString", out var v3) && v3.ValueKind == JsonValueKind.String)
                        return v3.GetString();
                }
            }
            catch { }

            return null;
        }

        public static string? GetDbConnectionMode()
        {
            // Optional: allow specifying mode like "InMemory" or "Sqlite:InMemory"
            var env = Environment.GetEnvironmentVariable("RPGCOMPILER_DB_MODE");
            if (!string.IsNullOrEmpty(env)) return env;

            Load();
            if (_doc == null) return null;
            try
            {
                if (_doc.RootElement.TryGetProperty("Db", out var db) && db.ValueKind == JsonValueKind.Object)
                {
                    if (db.TryGetProperty("Mode", out var v) && v.ValueKind == JsonValueKind.String)
                        return v.GetString();
                }
            }
            catch { }
            return null;
        }

        // Convenience: return a provider-agnostic named style for common providers if not explicitly set
        public static string GetEffectiveDbParamStyle()
        {
            var explicitStyle = GetDbParameterStyle();
            if (!string.IsNullOrEmpty(explicitStyle)) return explicitStyle;
            var provider = GetDbProvider()?.ToLowerInvariant() ?? "sqlserver";
            if (provider.Contains("mysql")) return "positional"; // common older MySQL drivers use ?
            if (provider.Contains("post")) return "dollar"; // postgres prefers $1 style
            return "named"; // sqlserver/default
        }

        public static string? GetDbParameterStyle()
        {
            // optional: allow specifying parameter style per provider: "named" (default), "positional", "dollar"
            var env = Environment.GetEnvironmentVariable("RPGCOMPILER_DB_PARAM_STYLE");
            if (!string.IsNullOrEmpty(env)) return env;

            Load();
            if (_doc == null) return null;
            try
            {
                if (_doc.RootElement.TryGetProperty("Db", out var db) && db.ValueKind == JsonValueKind.Object)
                {
                    if (db.TryGetProperty("ParamStyle", out var v) && v.ValueKind == JsonValueKind.String)
                        return v.GetString();
                }

                if (_doc.RootElement.TryGetProperty("DbParamStyle", out var dps) && dps.ValueKind == JsonValueKind.String)
                    return dps.GetString();
            }
            catch { }
            return null;
        }

        public static string? GetApiBaseUrl()
        {
            var env = Environment.GetEnvironmentVariable("RPGCOMPILER_API_BASE");
            if (!string.IsNullOrEmpty(env)) return env;

            Load();
            if (_doc == null) return null;
            try
            {
                if (_doc.RootElement.TryGetProperty("Api", out var api) && api.ValueKind == JsonValueKind.Object)
                {
                    if (api.TryGetProperty("BaseUrl", out var v) && v.ValueKind == JsonValueKind.String)
                        return v.GetString();
                }

                if (_doc.RootElement.TryGetProperty("ApiBaseUrl", out var v2) && v2.ValueKind == JsonValueKind.String)
                    return v2.GetString();
            }
            catch { }
            return null;
        }

        public static string? GetDbProvider()
        {
            var env = Environment.GetEnvironmentVariable("RPGCOMPILER_DB_PROVIDER");
            if (!string.IsNullOrEmpty(env)) return env;

            Load();
            if (_doc == null) return null;
            try
            {
                if (_doc.RootElement.TryGetProperty("Db", out var db) && db.ValueKind == JsonValueKind.Object)
                {
                    if (db.TryGetProperty("Provider", out var v) && v.ValueKind == JsonValueKind.String)
                        return v.GetString();
                }

                if (_doc.RootElement.TryGetProperty("DbProvider", out var dp) && dp.ValueKind == JsonValueKind.String)
                    return dp.GetString();
            }
            catch { }

            return null;
        }
    }
}
