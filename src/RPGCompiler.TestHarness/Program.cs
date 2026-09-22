using System;
using System.Linq;
using RPGCompiler.Core;

namespace RPGCompiler.TestHarness
{
    internal class Program
    {
        static int Main(string[] args)
        {
            Console.WriteLine("Running Test Harness for RPGCompiler.Core");

            TestDclParsing();
            TestCallParsing();
            TestReadMap();
            TestApiMap();
            TestDbMap();
            TestSourceLineMapping();
            ClassicTests.RunAll();
            TestConfig();
            TestSqlNormalization();

            Console.WriteLine("All tests completed.");
            return 0;
        }

        static void Assert(bool cond, string msg)
        {
            if (!cond)
            {
                Console.WriteLine("ASSERT FAILED: " + msg);
                Environment.Exit(1);
            }
        }

        static void TestSqlNormalization()
        {
            // SqlServer/named (default)
            var r1 = DbHelpers.PrepareSqlForProvider("select id, name from people where id = :id", "SqlServer");
            Assert(r1.Sql.Contains("@id"), "SqlServer should use @id");
            Assert(r1.ParamOrder.Count == 1 && r1.ParamOrder[0] == "id", "Param order should contain id");

            // Postgres with dollar style
            Environment.SetEnvironmentVariable("RPGCOMPILER_DB_PARAM_STYLE", "dollar");
            var r2 = DbHelpers.PrepareSqlForProvider("select id from customers where id = :id", "Postgres");
            Assert(r2.Sql.Contains("$1"), "Postgres dollar style should produce $1");
            Environment.SetEnvironmentVariable("RPGCOMPILER_DB_PARAM_STYLE", null);

            // Positional style -> question marks
            Environment.SetEnvironmentVariable("RPGCOMPILER_DB_PARAM_STYLE", "positional");
            var r3 = DbHelpers.PrepareSqlForProvider("select id, name from t where a = :a and b = :b", "MySql");
            Console.WriteLine("Positional SQL: " + r3.Sql);
            Console.WriteLine("Positional ParamOrder: " + string.Join(",", r3.ParamOrder));
            Assert(r3.Sql.Count(c => c == '?') == 2, "Positional should use ? placeholders for each parameter");
            Assert(r3.ParamOrder.Count == 2 && r3.ParamOrder[0] == "a" && r3.ParamOrder[1] == "b", "Param order should be [a,b]");
            Environment.SetEnvironmentVariable("RPGCOMPILER_DB_PARAM_STYLE", null);
            Console.WriteLine("TestSqlNormalization passed.");
            // Also validate Sqlite normalization defaults
            var r4 = DbHelpers.PrepareSqlForProvider("select id from t where id = :id", "Sqlite");
            Console.WriteLine("Sqlite normalized: " + r4.Sql);
            // exercise sqlite in-memory execution path
            var prevMode = Environment.GetEnvironmentVariable("RPGCOMPILER_DB_MODE");
            var prevCs = Environment.GetEnvironmentVariable("RPGCOMPILER_DB");
            try
            {
                Environment.SetEnvironmentVariable("RPGCOMPILER_DB_MODE", "Sqlite:InMemory");
                Environment.SetEnvironmentVariable("RPGCOMPILER_DB", "Data Source=RpgCompilerInMemory;Mode=Memory;Cache=Shared");
                // create a table and insert
                DbHelpers.Execute("CREATE TABLE people (id INTEGER PRIMARY KEY, name TEXT)");
                DbHelpers.Execute("INSERT INTO people (id, name) VALUES (:id, :name)", new System.Collections.Generic.Dictionary<string, object?> { ["id"] = 42, ["name"] = "SqliteUser" });
                var rows = DbHelpers.Query("SELECT id, name FROM people WHERE id = :id", new System.Collections.Generic.Dictionary<string, object?> { ["id"] = 42 });
                Assert(rows.Count == 1, "Sqlite in-memory insert/select should return 1 row");
                Console.WriteLine($"Sqlite in-memory returned: id={rows[0]["id"]}, name={rows[0]["name"]}");
            }
            finally
            {
                Environment.SetEnvironmentVariable("RPGCOMPILER_DB_MODE", prevMode);
                Environment.SetEnvironmentVariable("RPGCOMPILER_DB", prevCs);
            }
        }

        static void TestDclParsing()
        {
            var s1 = Parser.ParseLines(new[] { "DCL- name CHAR(10)" }).First();
            Assert(s1.Type == RpgStatementType.Dcl, "Type should be Dcl");
            Assert(s1.VarName == "name", "VarName");
            Assert(s1.VarType == "CHAR(10)", "VarType");
            Assert(s1.VarLength == 10, "VarLength");

            var s2 = Parser.ParseLines(new[] { "DCL- name CHAR 20" }).First();
            Assert(s2.Type == RpgStatementType.Dcl, "Type2 should be Dcl");
            Assert(s2.VarName == "name", "VarName2");
            Assert(s2.VarType == "CHAR", "VarType2");
            Assert(s2.VarLength == 20, "VarLength2");

            Console.WriteLine("TestDclParsing passed.");
        }

        static void TestCallParsing()
        {
            var a = Parser.ParseLines(new[] { "CALL- sub1" }).First();
            var b = Parser.ParseLines(new[] { "CALL sub2" }).First();
            Assert(a.SubroutineName == "sub1", "Call sub1");
            Assert(b.SubroutineName == "sub2", "Call sub2");
            Console.WriteLine("TestCallParsing passed.");
        }

        static void TestReadMap()
        {
            var lines = new[] {
                "DCL- id INT",
                "DCL- name CHAR(20)",
                "READ- myfile",
                "READMAP- id -> id",
                "READMAP- name -> name"
            };

            var stmts = Parser.ParseLines(lines).ToList();
            var cs = Generator.GenerateCSharp(stmts, "TestNs");
            Console.WriteLine("--- Generated for ReadMap Test ---");
            Console.WriteLine(cs);
            Console.WriteLine("TestReadMap passed (code generated).");
        }

        static void TestApiMap()
        {
            var lines = new[] {
                "DCL- userid INT",
                "APICALL- GET https://jsonplaceholder.typicode.com/users/1",
                "APIMAP- id -> userid",
                "APIBEARER- dummy-token",
                "APICALL- GET https://jsonplaceholder.typicode.com/users/2",
                "APIMAP- id -> userid"
            };
            var stmts = Parser.ParseLines(lines).ToList();
            var cs = Generator.GenerateCSharp(stmts, "TestNs");
            Console.WriteLine("--- Generated for ApiMap Test ---");
            Console.WriteLine(cs);
            Console.WriteLine("TestApiMap passed (code generated).");
        }

        static void TestSourceLineMapping()
        {
            var lines = new[] { "DCL-X INT", "", "EVAL- X = 1", "CASE X", "1: SUBA", "*ELSE: SUBB", "END", "FROBNICATE" };
            var stmts = Parser.ParseLines(lines).ToList();
            Assert(stmts[0].Line == 1 && stmts[1].Line == 3, "statements carry their 1-based source line (blank lines counted)");
            var caseIf = stmts.First(s => s.Type == RpgStatementType.If);
            var caseElse = stmts.First(s => s.Type == RpgStatementType.Else);
            Assert(caseIf.Line == 5 && caseElse.Line == 6, "CASE entries keep their own lines, not the closing END's");

            var diags = new System.Collections.Generic.List<GeneratorDiagnostic>();
            var cs = Generator.GenerateCSharp(stmts, "LineNs", sourcePath: "t.rpg", diagnostics: diags);
            var csLines = cs.Split(Environment.NewLine);
            var evalIdx = Array.FindIndex(csLines, l => l.Trim() == "X = 1;");
            Assert(evalIdx > 0 && csLines[evalIdx - 1] == "#line 3 \"t.rpg\"", "each generated line is preceded by its #line directive");
            Assert(cs.Contains("#line default"), "#line mapping is reset after the statements");
            Assert(diags.Count == 1 && diags[0].Line == 8, "unrecognized statement reported on its line");
            Assert(!Generator.GenerateCSharp(Parser.ParseLines(lines).ToList(), "LineNs").Contains("#line"), "no #line without sourcePath");
            Console.WriteLine("TestSourceLineMapping passed.");
        }

        static void TestDbMap()
        {
            var path = System.IO.Path.Combine("src", "RPGCompiler.TestHarness", "sample_db.rpg");
            var lines = System.IO.File.ReadAllLines(path);
            var stmts = Parser.ParseLines(lines).ToList();
            var cs = Generator.GenerateCSharp(stmts, "DbMapNs");
            Console.WriteLine("--- Generated for DbMap Test ---");
            Console.WriteLine(cs);
            Console.WriteLine("TestDbMap passed (code generated).");
        }

        static void TestConfig()
        {
            Console.WriteLine("Config.GetConnectionString() => " + (Config.GetConnectionString() ?? "(null)"));
            Console.WriteLine("Config.GetApiBaseUrl() => " + (Config.GetApiBaseUrl() ?? "(null)"));
            Console.WriteLine("Config.GetDbProvider() => " + (Config.GetDbProvider() ?? "(null)"));

            // demonstrate in-memory DB provider (no external DB required)
            var prevCs = Environment.GetEnvironmentVariable("RPGCOMPILER_DB");
            var prevProv = Environment.GetEnvironmentVariable("RPGCOMPILER_DB_PROVIDER");
            try
            {
                Environment.SetEnvironmentVariable("RPGCOMPILER_DB", "InMemory");
                Environment.SetEnvironmentVariable("RPGCOMPILER_DB_PROVIDER", "InMemory");
                var rows = DbHelpers.Query("SELECT id, name FROM persons WHERE id = :id", new System.Collections.Generic.Dictionary<string, object?> { ["id"] = 1 });
                Console.WriteLine($"In-memory Query returned {rows.Count} row(s)");
                if (rows.Count > 0)
                {
                    foreach (var kv in rows[0]) Console.WriteLine($"  {kv.Key} = {kv.Value}");
                }
            }
            finally
            {
                Environment.SetEnvironmentVariable("RPGCOMPILER_DB", prevCs);
                Environment.SetEnvironmentVariable("RPGCOMPILER_DB_PROVIDER", prevProv);
            }
        }
    }
}
