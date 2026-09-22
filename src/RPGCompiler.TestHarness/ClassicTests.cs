using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using RPGCompiler.Core.Classic;

namespace RPGCompiler.TestHarness
{
    // Tests for the fixed-format RPG front end and runtime. Expected values come from the
    // examples and tables in Section 16 ("Operation Codes") of the ClearPath MCP RPG Programming
    // Reference Manual (form 8600 0544-103) where the manual gives them.
    internal static class ClassicTests
    {
        static int failures;
        static int programCounter;
        static readonly Lazy<List<MetadataReference>> References = new(() =>
            (AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string ?? "")
                .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
                .Select(p => (MetadataReference)MetadataReference.CreateFromFile(p)).ToList());

        public static void RunAll()
        {
            Arithmetic();
            SquareRoot();
            RunTimeErrors();
            MoveTables();
            MoveLeft();
            MoveArray();
            MoveZoneAndBits();
            Tests();
            IndicatorAliasesAndFiguratives();
            Structured();
            ConditioningLines();
            Subroutines();
            Cycle();
            Vectors();
            DisplayAndTime();
            Diagnostics();
            if (failures > 0)
            {
                Console.WriteLine($"ClassicTests: {failures} failure(s).");
                Environment.Exit(1);
            }
            Console.WriteLine("ClassicTests passed.");
        }

        // ---- source builders (columns as on the RPG coding forms) ----

        static void Put(char[] b, int col, string text)
        {
            for (int i = 0; i < text.Length; i++) b[col - 1 + i] = text[i];
        }

        // A Calculation Specification; `ind` is columns 9-17 as written (e.g. " 01N02")
        static string C(string f1 = "", string op = "", string f2 = "", string res = "", int? len = null, string dec = "",
            string h = "", string r1 = "", string r2 = "", string r3 = "", string ind = "", string lvl = "")
        {
            var b = new string(' ', 80).ToCharArray();
            Put(b, 6, "C");
            Put(b, 7, lvl);
            Put(b, 9, ind);
            Put(b, 18, f1);
            Put(b, 28, op);
            Put(b, 33, f2);
            Put(b, 43, res);
            if (len != null) Put(b, 49, len.Value.ToString().PadLeft(3));
            Put(b, 52, dec);
            Put(b, 53, h);
            Put(b, 54, r1.PadLeft(r1.Length == 0 ? 0 : 2));
            Put(b, 56, r2.PadLeft(r2.Length == 0 ? 0 : 2));
            Put(b, 58, r3.PadLeft(r3.Length == 0 ? 0 : 2));
            return new string(b).TrimEnd();
        }

        static string H(params (int col, char value)[] entries)
        {
            var b = new string(' ', 80).ToCharArray();
            Put(b, 6, "H");
            foreach (var (col, value) in entries) b[col - 1] = value;
            return new string(b).TrimEnd();
        }

        static string E(string name, int perVector, int length, string dec = "", string seq = "", int? perRecord = null)
        {
            var b = new string(' ', 80).ToCharArray();
            Put(b, 6, "E");
            Put(b, 27, name);
            if (perRecord != null) Put(b, 33, perRecord.Value.ToString().PadLeft(3));
            Put(b, 36, perVector.ToString().PadLeft(4));
            Put(b, 40, length.ToString().PadLeft(3));
            Put(b, 44, dec);
            Put(b, 45, seq);
            return new string(b).TrimEnd();
        }

        static string Show(string item) => C(item, "DSPLY", "CON");

        // `line` with `text` placed at 1-based column `col`
        static string At(string line, int col, string text)
        {
            var b = line.PadRight(Math.Max(line.Length, col - 1 + text.Length)).ToCharArray();
            Put(b, col, text);
            return new string(b);
        }

        // ---- running programs ----

        static RpgProgram Build(string[] lines)
        {
            var ns = "ClassicTest" + (++programCounter);
            var compilation = ClassicGenerator.Compile(lines, ns);
            if (compilation.HasErrors)
                throw new InvalidOperationException("RPG errors: " + string.Join("; ", compilation.Diagnostics.Where(d => d.Severity == ClassicSeverity.Error).Select(d => $"line {d.Line}: {d.Message}")));
            var tree = CSharpSyntaxTree.ParseText(compilation.CSharp);
            var comp = CSharpCompilation.Create(ns, new[] { tree }, References.Value, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            using var ms = new MemoryStream();
            var emit = comp.Emit(ms);
            if (!emit.Success)
                throw new InvalidOperationException("C# errors: " + string.Join("; ", emit.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)) + "\n" + compilation.CSharp);
            var asm = Assembly.Load(ms.ToArray());
            return (RpgProgram)Activator.CreateInstance(asm.GetType(ns + ".ProgramGenerated")!)!;
        }

        static string Run(string[] lines, string input = "")
        {
            var program = Build(lines);
            var output = new StringWriter();
            program.Out = output;
            program.In = new StringReader(input);
            program.Run();
            var text = output.ToString().Replace("\r\n", "\n");
            return text.EndsWith("\n") ? text.Substring(0, text.Length - 1) : text;
        }

        static void Expect(string name, string[] lines, params string[] expected) => ExpectWithInput(name, lines, "", expected);

        static void ExpectWithInput(string name, string[] lines, string input, params string[] expected)
        {
            string actual;
            try
            {
                actual = Run(lines, input);
            }
            catch (Exception ex)
            {
                Fail(name, ex.ToString());
                return;
            }
            var want = string.Join("\n", expected);
            if (actual != want) Fail(name, $"expected:\n{want}\nactual:\n{actual}");
        }

        static void Fail(string name, string detail)
        {
            failures++;
            Console.WriteLine($"FAIL {name}: {detail}");
        }

        // every program ends by turning on LR, so the cycle stops after one pass
        static string[] Program(params string[] calcs) => calcs.Append(C(op: "SETON", r1: "LR")).ToArray();

        // ---- tests ----

        static void Arithmetic()
        {
            // Table 16-2: 89.67 x 2.148 = 192.61116 in different Result Field sizes
            Expect("MULT result sizes (Table 16-2)", Program(
                C("89.67", "MULT", "2.148", "R50", 5, "0"), Show("R50"),
                C("89.67", "MULT", "2.148", "R52", 5, "2"), Show("R52"),
                C("89.67", "MULT", "2.148", "R32", 3, "2"), Show("R32"),
                C("89.67", "MULT", "2.148", "R74", 7, "4"), Show("R74"),
                C("89.67", "MULT", "2.148", "R76", 7, "6"), Show("R76"),
                C("89.67", "MULT", "2.148", "R96", 9, "6"), Show("R96"),
                C("89.67", "MULT", "2.148", "R98", 9, "8"), Show("R98")),
                "192", "192.61", "2.61", "192.6111", "2.611160", "192.611160", "2.61116000");

            Expect("ADD/SUB shorthand, truncation, half adjust", Program(
                C(op: "Z-ADD", f2: "5", res: "A", len: 3, dec: "0"),
                C(op: "ADD", f2: "7", res: "A"), Show("A"),                  // Factor 1 defaults to the Result Field
                C("A", "SUB", "20", "A"), Show("A"),
                C("999", "ADD", "2", "B", 3, "0"), Show("B"),                // high-order truncation: 1001 -> 001
                C("2", "DIV", "3", "Q", 3, "2", "H"), Show("Q"),             // 0.666... half adjusted
                C("-2", "DIV", "3", "Q"), Show("Q"),                        // -0.66 without half adjust
                C("-2", "DIV", "3", "Q", h: "H"), Show("Q"),                // -0.67 half adjusted
                C(op: "Z-SUB", f2: "A", res: "B"), Show("B")),
                "12", "-8", "1", "0.67", "-0.66", "-0.67", "8");

            Expect("DIV and MVR", Program(
                C("17", "DIV", "5", "Q", 3, "0"),
                C(op: "MVR", res: "R", len: 3, dec: "0"), Show("Q"), Show("R"),
                C("-7.5", "DIV", "2", "QD", 3, "0"),
                C(op: "MVR", res: "RD", len: 3, dec: "1"), Show("QD"), Show("RD"),
                C("QD", "DIV", "QD", "QD"), Show("QD")),                   // Factor 1 is the Result Field
                "3", "2", "-3", "-1.5", "1");

            Expect("resulting indicators on arithmetic", Program(
                C("5", "SUB", "5", "X", 3, "0", r1: "01", r2: "02", r3: "03"),
                Show("*IN01"), Show("*IN02"), Show("*IN03"),
                C("5", "SUB", "9", "X", r1: "01", r2: "02", r3: "03"),
                Show("*IN01"), Show("*IN02"), Show("*IN03")),
                "0", "0", "1", "0", "1", "0");

            Expect("XFOOT and whole-array arithmetic", new[]
            {
                E("AR", 3, 3, "0", perRecord: 3),
            }.Concat(Program(
                C("AR", "ADD", "10", "AR"),                                  // every element + 10
                C(op: "XFOOT", f2: "AR", res: "SUM", len: 5, dec: "0"), Show("SUM"),
                C(op: "Z-ADD", f2: "7", res: "AR"),                          // scalar into every element
                C(op: "XFOOT", f2: "AR", res: "SUM"), Show("SUM")))
                .Append("**").Append("001002003").ToArray(),
                "36", "21");
        }

        static void SquareRoot()
        {
            // Table 16-3: square root of 2994.42 (54.7212...) in different Result Field sizes
            Expect("SQRT result sizes (Table 16-3)", Program(
                C(op: "SQRT", f2: "2994.42", res: "S60", len: 6, dec: "0"), Show("S60"),
                C(op: "SQRT", f2: "2994.42", res: "S53", len: 5, dec: "3"), Show("S53"),
                C(op: "SQRT", f2: "2994.42", res: "S64", len: 6, dec: "4"), Show("S64"),
                C(op: "SQRT", f2: "2994.42", res: "S65", len: 6, dec: "5"), Show("S65"),
                C(op: "SQRT", f2: "2994.42", res: "S21", len: 2, dec: "1"), Show("S21")),
                "55", "54.721", "54.7213", "4.72129", "4.7");
        }

        static void RunTimeErrors()
        {
            try
            {
                Run(Program(C("1", "DIV", "0", "Q", 3, "0")));
                Fail("DIVIDE BY ZERO ends the program", "no exception");
            }
            catch (RpgRuntimeException ex) when (ex.Message.Contains("DIVIDE BY ZERO")) { }
            catch (Exception ex) { Fail("DIVIDE BY ZERO ends the program", ex.ToString()); }

            // with G in column 49 of the Control Specification, processing continues
            Expect("run-time error continues with H col 49 = G",
                new[] { H((49, 'G')) }.Concat(Program(
                    C(op: "SQRT", f2: "-4", res: "S", len: 3, dec: "0"), Show("S"),
                    C("'AFTER'", "DSPLY", "CON"))).ToArray(),
                "0", "AFTER");
        }

        static void MoveTables()
        {
            // Tables 16-4 to 16-6 (K = -2, L = -3, M = -4 in EBCDIC)
            Expect("MOVE: Result Field longer (Table 16-4)", Program(
                C(op: "MOVEL", f2: "'12345678'", res: "A9", len: 9), C(op: "MOVE", f2: "'9'", res: "A9"),
                C(op: "MOVE", f2: "'AB4SK'", res: "A9"), Show("A9"),
                C(op: "Z-ADD", f2: "123456789", res: "N9", len: 9, dec: "0"),
                C(op: "MOVE", f2: "'AB4SK'", res: "N9"), Show("N9"),
                C(op: "Z-ADD", f2: "123456789", res: "N9"),
                C(op: "Z-SUB", f2: "9876543", res: "N7", len: 7, dec: "0"),
                C(op: "MOVE", f2: "N7", res: "N9"), Show("N9"),
                C(op: "MOVEL", f2: "'ABCDEFGH'", res: "B9", len: 9), C(op: "MOVE", f2: "'I'", res: "B9"),
                C(op: "Z-ADD", f2: "9876543", res: "N7"),
                C(op: "MOVE", f2: "N7", res: "B9"), Show("B9")),
                "1234AB4SK", "-123412422", "-129876543", "AB9876543");

            Expect("MOVE: Result Field shorter (Table 16-5)", new[] { E("SRC", 1, 9, perRecord: 1) }.Concat(Program(
                C(op: "MOVE", f2: "'56784'", res: "A5", len: 5),
                C(op: "MOVE", f2: "SRC,1", res: "A5"), Show("A5"),
                C(op: "Z-ADD", f2: "56784", res: "N5", len: 5, dec: "0"),
                C(op: "MOVE", f2: "SRC,1", res: "N5"), Show("N5"),
                C(op: "Z-SUB", f2: "9876543", res: "N7", len: 7, dec: "0"),
                C(op: "Z-ADD", f2: "56789", res: "N5"),
                C(op: "MOVE", f2: "N7", res: "N5"), Show("N5"),
                C(op: "MOVE", f2: "'ABCDE'", res: "A5"),
                C(op: "MOVE", f2: "N7", res: "A5"), Show("A5")))
                .Append("**").Append("GEBKLM4SK").ToArray(),
                "LM4SK", "-34422", "-76543", "7654L");

            Expect("MOVE: same length (Table 16-6)", Program(
                C(op: "MOVE", f2: "'56789'", res: "A5", len: 5),
                C(op: "MOVE", f2: "'AB4SK'", res: "A5"), Show("A5"),
                C(op: "Z-ADD", f2: "56789", res: "N5", len: 5, dec: "0"),
                C(op: "MOVE", f2: "'AB4SK'", res: "N5"), Show("N5"),
                C(op: "Z-SUB", f2: "98765", res: "M5", len: 5, dec: "0"),
                C(op: "Z-ADD", f2: "12345", res: "N5"),
                C(op: "MOVE", f2: "M5", res: "N5"), Show("N5"),
                C(op: "Z-SUB", f2: "87654", res: "M5"),
                C(op: "MOVE", f2: "'ABSDE'", res: "A5"),
                C(op: "MOVE", f2: "M5", res: "A5"), Show("A5")),
                "AB4SK", "-12422", "-98765", "8765M");

            Expect("MOVE ignores the decimal point", Program(
                C(op: "Z-ADD", f2: "12.34", res: "D", len: 4, dec: "2"),
                C(op: "MOVE", f2: "D", res: "I", len: 4, dec: "0"), Show("I"),
                C(op: "MOVE", f2: "'  12'", res: "I"), Show("I")),    // blanks move as zeros
                "1234", "12");
        }

        static void MoveLeft()
        {
            Expect("MOVEL", Program(
                C(op: "MOVEL", f2: "'ABCDEFGH'", res: "A5", len: 5), Show("A5"),   // leftmost characters
                C(op: "MOVEL", f2: "'XY'", res: "A5"), Show("A5"),                // rest unchanged
                C(op: "Z-SUB", f2: "12345", res: "N5", len: 5, dec: "0"),
                C(op: "MOVEL", f2: "N5", res: "A7", len: 7),
                C(op: "MOVEL", f2: "N5", res: "A7"), Show("A7"),                  // sign transferred: result not shorter
                C(op: "Z-ADD", f2: "999", res: "N3", len: 3, dec: "0"),
                C(op: "MOVEL", f2: "N5", res: "N3"), Show("N3"),                  // numeric, result shorter: sign moves
                C(op: "Z-ADD", f2: "9999999", res: "N7", len: 7, dec: "0"),
                C(op: "MOVEL", f2: "N5", res: "N7"), Show("N7")),                 // result longer: no sign transfer
                "ABCDE", "XYCDE", "1234N", "-123", "1234599");
        }

        static void MoveArray()
        {
            // Example 16-2 / Table 16-7, each MOVEA from the initial values (O = -6 in EBCDIC)
            string[] Setup() => new[]
            {
                E("ARY1", 3, 3, perRecord: 3),
                E("ARY2", 2, 3, "0", perRecord: 2),
                E("ARY3", 4, 2, perRecord: 4),
                E("ARY4", 3, 3, "0", perRecord: 3),
            };
            string[] Data() => new[] { "**", "ABCDEFGHI", "**", "12345O", "**", "12345678", "**", "001002003" };
            void Case(string name, string op, string f2, string res, string show, params string[] expected)
            {
                var calcs = new List<string> { C(op: "MOVEL", f2: "'12345678'", res: "FIELD1", len: 8), C(op: op, f2: f2, res: res) };
                calcs.AddRange(show.Split(' ').Select(Show));
                Expect("MOVEA " + name, Setup().Concat(Program(calcs.ToArray())).Concat(Data()).ToArray(), expected);
            }
            Case("field to array", "MOVEA", "FIELD1", "ARY1", "ARY1,1 ARY1,2 ARY1,3", "123", "456", "78I");
            Case("indexed array to field", "MOVEA", "ARY1,2", "FIELD1", "FIELD1", "DEFGHI78");
            Case("numeric array to alpha array", "MOVEA", "ARY2", "ARY1", "ARY1,1 ARY1,2 ARY1,3", "123", "45O", "GHI");
            Case("indexed alpha array to array", "MOVEA", "ARY3,4", "ARY1", "ARY1,1 ARY1,2 ARY1,3", "78C", "DEF", "GHI");
            Case("numeric array to indexed array", "MOVEA", "ARY2", "ARY1,3", "ARY1,1 ARY1,2 ARY1,3", "ABC", "DEF", "123");
            Case("both indexed", "MOVEA", "ARY1,3", "ARY3,4", "ARY3,1 ARY3,2 ARY3,3 ARY3,4", "12", "34", "56", "GH");
            Case("literal to numeric array", "MOVEA", "'ABC'", "ARY2", "ARY2,1 ARY2,2", "123", "-456");
            Case("numeric arrays", "MOVEA", "ARY4,1", "ARY2", "ARY2,1 ARY2,2", "1", "2");
            Case("*BLANK fills the array", "MOVEA", "*BLANK", "ARY1,2", "ARY1,1 ARY1,2 ARY1,3", "ABC", "", "");
        }

        static void MoveZoneAndBits()
        {
            Expect("move zone operations", Program(
                C(op: "MOVE", f2: "'ABC'", res: "A3", len: 3),
                C(op: "MHHZO", f2: "'J'", res: "A3"), Show("A3"),              // J = D1: A (C1) -> J
                C(op: "MOVE", f2: "'ABC'", res: "A3"),
                C(op: "Z-SUB", f2: "5", res: "N1", len: 1, dec: "0"),
                C(op: "MLLZO", f2: "N1", res: "A3"), Show("A3"),               // negative sign zone onto C -> L
                C(op: "MOVE", f2: "'ABC'", res: "A3"),
                C(op: "MLHZO", f2: "N1", res: "A3"), Show("A3"),               // onto the high-order A -> J
                C(op: "Z-ADD", f2: "123", res: "N3", len: 3, dec: "0"),
                C(op: "MHLZO", f2: "'JKL'", res: "N3"), Show("N3"),            // negative zone into the sign
                C(op: "MOVE", f2: "'123'", res: "A3"),
                C(op: "MLLZO", f2: "'A'", res: "N3"), Show("N3")),             // positive zone: the sign is positive
                "JBC", "ABL", "JBC", "-123", "123");

            Expect("BITON / BITOF / TESTB", Program(
                C(op: "MOVE", f2: "'A'", res: "X", len: 1),                   // A = C1 = 11000001
                C(op: "TESTB", f2: "'01'", res: "X", r3: "10"), Show("*IN10"), // bits 0 and 1 on
                C(op: "TESTB", f2: "'23'", res: "X", r1: "11"), Show("*IN11"), // bits 2 and 3 off
                C(op: "TESTB", f2: "'12'", res: "X", r2: "12"), Show("*IN12"), // mixed
                C(op: "BITOF", f2: "'1'", res: "X"),                           // 10000001 = 81 = a
                Show("X"),
                C(op: "BITON", f2: "'1'", res: "X"), Show("X"),
                C(op: "MOVE", f2: "'B'", res: "Y", len: 1),                   // C2 = 11000010
                C(op: "TESTB", f2: "Y", res: "X", r1: "13", r2: "14", r3: "15"),
                Show("*IN13"), Show("*IN14"), Show("*IN15")),                  // bits 0,1,6: X has 0,1 on, 6 off
                "1", "1", "1", "a", "A", "0", "1", "0");
        }

        static void Tests()
        {
            string[] Classify(string value) => new[]
            {
                C(op: "MOVEL", f2: $"'{value}'", res: "T5", len: 5),
                C(op: "TESTN", res: "T5", r1: "01", r2: "02", r3: "03"),
                Show("*IN01"), Show("*IN02"), Show("*IN03")
            };
            Expect("TESTN", Program(new[] { "12345", "  123", "     ", "12A45", "1234N", "1234E" }.SelectMany(Classify).ToArray()),
                "1", "0", "0",   // all numeric
                "0", "1", "0",   // leading blanks
                "0", "0", "1",   // all blank
                "0", "0", "0",   // not numeric
                "1", "0", "0",   // negative sign zone in the low-order character
                "1", "0", "0");  // positive sign zone

            string[] Zone(string value) => new[]
            {
                C(op: "MOVEL", f2: $"'{value}'", res: "Z3", len: 3),
                C(op: "TESTZ", res: "Z3", r1: "01", r2: "02", r3: "03"),
                Show("*IN01"), Show("*IN02"), Show("*IN03")
            };
            Expect("TESTZ", Program(new[] { "ABC", "JKL", "123", "&  ", "-  " }.SelectMany(Zone).ToArray()),
                "1", "0", "0", "0", "1", "0", "0", "0", "1", "1", "0", "0", "0", "1", "0");

            Expect("COMP alphanumeric uses EBCDIC order", Program(
                C("'A'", "COMP", "'1'", r1: "01", r2: "02", r3: "03"),        // letters sort before digits in EBCDIC
                Show("*IN01"), Show("*IN02"),
                C("'AB'", "COMP", "'AB  '", r3: "04"), Show("*IN04")),         // shorter operand padded with blanks
                "0", "1", "1");
        }

        static void IndicatorAliasesAndFiguratives()
        {
            Expect("*IN aliases", Program(
                C(op: "MOVE", f2: "'1'", res: "*IN22"),
                C("'ON'", "DSPLY", "CON", ind: " 22"),
                C(op: "SETON", r1: "33"),
                Show("*IN,33"),
                C(op: "MOVEA", f2: "*IN", res: "SAVE", len: 99),
                C(op: "SETOF", r1: "22", r2: "33"),
                Show("*IN22"),
                C(op: "MOVEA", f2: "SAVE", res: "*IN"),                       // restore
                Show("*IN22"), Show("*IN33")),
                "ON", "1", "0", "1", "1");

            Expect("figurative constants", Program(
                C(op: "Z-ADD", f2: "42", res: "N", len: 3, dec: "0"),
                C(op: "MOVE", f2: "*BLANKS", res: "N"), Show("N"),             // blanks into numeric: zeros
                C(op: "MOVE", f2: "'XYZ'", res: "A", len: 3),
                C(op: "MOVE", f2: "*ZEROS", res: "A"),                         // zeros into alphanumeric: blanks
                C("A", "COMP", "*BLANKS", r3: "01"), Show("*IN01"),
                C(op: "Z-ADD", f2: "*ZERO", res: "N"), Show("N")),
                "0", "1", "0");
        }

        static void Structured()
        {
            Expect("DO with start, limit, increment", Program(
                C(op: "Z-ADD", f2: "0", res: "S", len: 3, dec: "0"),
                C("0", "DO", "10", "IX", 3, "0"),                              // Example 16-9: 0, 2, 4, 6, 8, 10
                C("S", "ADD", "IX", "S"),
                C(op: "END", f2: "2"),
                Show("S"), Show("IX")),
                "30", "12");

            Expect("DOUxx and DOWxx", Program(
                C(op: "Z-ADD", f2: "5", res: "F", len: 3, dec: "0"),
                C("F", "DOUEQ", "0"),
                C("F", "SUB", "1", "F"),
                C(op: "END"),
                Show("F"),
                C("F", "DOWLT", "3"),
                C("F", "ADD", "1", "F"),
                C(op: "END"),
                Show("F"),
                C("F", "DOWGT", "100"),                                        // never entered
                C("'NEVER'", "DSPLY", "CON"),
                C(op: "END"),
                C("F", "DOULT", "100"),                                        // tested after the body: runs once
                C("'ONCE'", "DSPLY", "CON"),
                C(op: "END")),
                "0", "3", "ONCE");

            Expect("END conditioning stops a loop", Program(
                C(op: "Z-ADD", f2: "0", res: "F", len: 3, dec: "0"),
                C("F", "DOWLT", "10"),
                C("F", "ADD", "1", "F"),
                C("F", "COMP", "4", r3: "20"),
                C(op: "END", ind: "N20"),
                Show("F")),
                "4");

            Expect("IFxx / ANDxx / ORxx / ELSE", Program(
                C(op: "Z-ADD", f2: "5", res: "A", len: 3, dec: "0"),
                C(op: "Z-ADD", f2: "7", res: "B", len: 3, dec: "0"),
                C("A", "IFEQ", "5"),
                C("B", "ANDEQ", "8"),
                C("A", "OREQ", "B"),
                C("'T1'", "DSPLY", "CON"),
                C(op: "ELSE"),
                C("'F1'", "DSPLY", "CON"),
                C(op: "END"),
                C("A", "IFLT", "B"),
                C("B", "ANDGT", "6"),
                C("'T2'", "DSPLY", "CON"),
                C("A", "IFGT", "B"),                                           // nested
                C("'NESTED'", "DSPLY", "CON"),
                C(op: "END"),
                C(op: "END")),
                "F1", "T2");

            Expect("CASE with THRU, OR and *ELSE (Example 16-7)", Program(
                C(op: "MOVE", f2: "'NY'", res: "STATE", len: 2),
                C(op: "CASE", f2: "STATE"),
                C("'MD'", ":"),
                C("'MARYLAND'", "DSPLY", "CON"),
                C("'CA'", "THRU"),
                C("'FL'", ":"),
                C("'CA-FL'", "DSPLY", "CON"),
                C("'NJ'", "OR"),
                C("'NY'", ":"),
                C("'NJ OR NY'", "DSPLY", "CON"),
                C("'WY'", ":"),
                C("*ELSE", ":"),
                C("'OTHER'", "DSPLY", "CON"),
                C(op: "END"),
                C(op: "MOVE", f2: "'DE'", res: "STATE"),
                C(op: "CASE", f2: "STATE"),
                C("'CA'", "THRU"),
                C("'FL'", ":"),
                C("'CA-FL'", "DSPLY", "CON"),
                C("*ELSE", ":"),
                C("'OTHER'", "DSPLY", "CON"),
                C(op: "END"),
                C(op: "MOVE", f2: "'WY'", res: "STATE"),
                C(op: "CASE", f2: "STATE"),
                C("'WY'", ":"),
                C("*ELSE", ":"),
                C("'OTHER'", "DSPLY", "CON"),
                C(op: "END")),
                "NJ OR NY", "CA-FL");

            Expect("CASxx / CAS with resulting indicators (Example 16-6)", new[]
            {
                C(op: "Z-ADD", f2: "3", res: "FAC1", len: 3, dec: "0"),
                C(op: "Z-ADD", f2: "3", res: "FAC2", len: 3, dec: "0"),
                C("FAC1", "CASGT", "FAC2", "SUBR1", r1: "22", r2: "33", r3: "44"),
                C("FAC1", "CASLT", "FAC2", "SUBR2", r1: "22", r2: "33", r3: "44"),
                C("FAC1", "CASEQ", "FAC2", "SUBR3", r1: "22", r2: "33", r3: "44"),
                C(op: "CAS", res: "SUBR4"),
                C(op: "END"),
                Show("*IN44"),
                C(op: "Z-ADD", f2: "9", res: "FAC1"),
                C("FAC1", "CASEQ", "FAC2", "SUBR3"),
                C(op: "CAS", res: "SUBR4"),
                C(op: "END"),
                C(op: "SETON", r1: "LR"),
                C("SUBR1", "BEGSR"), C("'S1'", "DSPLY", "CON"), C(op: "ENDSR"),
                C("SUBR2", "BEGSR"), C("'S2'", "DSPLY", "CON"), C(op: "ENDSR"),
                C("SUBR3", "BEGSR"), C("'S3'", "DSPLY", "CON"), C(op: "ENDSR"),
                C("SUBR4", "BEGSR"), C("'S4'", "DSPLY", "CON"), C(op: "ENDSR"),
            }, "S3", "1", "S4");

            Expect("GOTO/TAG loop (Example 10-4 style)", Program(
                C(op: "Z-ADD", f2: "0", res: "IX", len: 3, dec: "0"),
                C("LOOP", "TAG"),
                C("1", "ADD", "IX", "IX"),
                C("10", "COMP", "IX", r1: "02"),
                C(op: "GOTO", f2: "LOOP", ind: " 02"),
                Show("IX")),
                "10");
        }

        static void ConditioningLines()
        {
            // AN/OR lines (Example 15-3): condition = (01 and 02) or (03 and N04)
            string[] Case(string on) => new[]
            {
                C(op: "SETOF", r1: "01", r2: "02", r3: "03"),
                C(op: "SETOF", r1: "04"),
            }.Concat(on.Length == 0 ? Array.Empty<string>() : on.Split(',').Select(i => C(op: "SETON", r1: i)))
             .Concat(new[]
             {
                 C(ind: " 01 02"),
                 C(lvl: "OR", ind: " 03N04", f1: "'YES'", op: "DSPLY", f2: "CON")
             }).ToArray();
            Expect("AN/OR conditioning lines",
                Program(new[] { "01,02", "01", "03", "03,04", "02,03" }.SelectMany(Case).ToArray()),
                "YES", "YES", "YES");

            Expect("AN continuation", Program(
                C(op: "SETON", r1: "01", r2: "02", r3: "03"),
                C(ind: " 01 02"),
                C(lvl: "AN", ind: " 03", f1: "'ALL'", op: "DSPLY", f2: "CON"),
                C(op: "SETOF", r1: "03"),
                C(ind: " 01 02"),
                C(lvl: "AN", ind: " 03", f1: "'NO'", op: "DSPLY", f2: "CON")),
                "ALL");
        }

        static void Subroutines()
        {
            // Example 16-4: GOTO from a subroutine to a TAG in the detail calculations
            Expect("EXSR, nested EXSR, and GOTO out of a subroutine", new[]
            {
                C(op: "EXSR", f2: "OUTER"),
                C("'BACK'", "DSPLY", "CON"),
                C(op: "EXSR", f2: "GOEXIT"),
                C("'SKIPPED'", "DSPLY", "CON"),
                C("EXIT", "TAG"),
                C("'EXIT'", "DSPLY", "CON"),
                C(op: "SETON", r1: "LR"),
                C("OUTER", "BEGSR", lvl: "SR"),
                C("'OUTER'", "DSPLY", "CON", lvl: "SR"),
                C(op: "EXSR", f2: "INNER", lvl: "SR"),
                C("'OUTER2'", "DSPLY", "CON", lvl: "SR"),
                C(op: "ENDSR", lvl: "SR"),
                C("INNER", "BEGSR"),
                C("'INNER'", "DSPLY", "CON"),
                C(op: "GOTO", f2: "INEND"),
                C("'NOT HERE'", "DSPLY", "CON"),
                C("INEND", "ENDSR"),                                           // ENDSR with a label
                C("GOEXIT", "BEGSR"),
                C(op: "GOTO", f2: "EXIT"),
                C(op: "ENDSR"),
            }, "OUTER", "INNER", "OUTER2", "BACK", "EXIT");
        }

        static void Cycle()
        {
            // cycle 1: detail only; later cycles: total (L0) then detail; LR ends with a final total pass
            Expect("program cycle with L0 and LR total calculations", new[]
            {
                C("N", "ADD", "1", "N", 3, "0"),
                C("N", "COMP", "3", r3: "LR"),
                C("T", "ADD", "1", "T", 3, "0", lvl: "L0"),
                C("'FINAL'", "DSPLY", "CON", lvl: "LR"),
                C("N", "DSPLY", "CON", lvl: "LR"),
                C("T", "DSPLY", "CON", lvl: "LR"),
                C("'L1'", "DSPLY", "CON", lvl: "L1"),                          // only at the orderly end
            }, "FINAL", "3", "3", "L1");

            Expect("halt indicator ends the program", Program(
                C(op: "SETON", r1: "H1"),
                C("'DETAIL'", "DSPLY", "CON")),
                "DETAIL", "HALT INDICATOR H1 ON");
        }

        static void Vectors()
        {
            string[] Tables() => new[]
            {
                E("TABA", 4, 2, seq: "A", perRecord: 4),
                E("TABD", 4, 3, "0", seq: "D", perRecord: 4),
                E("ARR", 4, 3, "0", perRecord: 4),
            };
            string[] Data() => new[] { "**", "AABBDDEE", "**", "009007005003", "**", "004001003002" };
            Expect("LOKUP", Tables().Concat(Program(
                C("'BB'", "LOKUP", "TABA", r3: "01"), Show("*IN01"), Show("TABA"),
                C("'CC'", "LOKUP", "TABA", r3: "02"), Show("*IN02"),
                C("'CC'", "LOKUP", "TABA", r1: "03", r3: "04"), Show("*IN03"), Show("TABA"),  // nearest higher
                C("'CC'", "LOKUP", "TABA", r2: "05"), Show("TABA"),                           // nearest lower
                C("6", "LOKUP", "TABD", r2: "06"), Show("*IN06"), Show("TABD"),               // descending: first lower
                C("6", "LOKUP", "TABD", r1: "07"), Show("TABD"),                              // descending: nearest higher
                C(op: "Z-ADD", f2: "2", res: "I", len: 3, dec: "0"),
                C("4", "LOKUP", "ARR,I", r3: "08"), Show("*IN08"), Show("I"),                 // starts at element 2: not found, index 1
                C(op: "Z-ADD", f2: "2", res: "I"),
                C("3", "LOKUP", "ARR,I", r3: "09"), Show("I")))                               // found at 3
                .Concat(Data()).ToArray(),
                "1", "BB", "0", "1", "DD", "BB", "1", "5", "7", "0", "1", "3");

            Expect("SORTA and compile-time data", Tables().Concat(Program(
                C(op: "SORTA", f2: "ARR"),
                Show("ARR,1"), Show("ARR,4"),
                C(op: "MOVE", f2: "'ZZ'", res: "TABA,1"),
                Show("TABA,1")))
                .Concat(Data()).ToArray(),
                "1", "4", "ZZ");
        }

        static void DisplayAndTime()
        {
            RpgProgram.Clock = () => new DateTime(2026, 9, 22, 13, 45, 30);
            try
            {
                ExpectWithInput("DSPLY input", Program(
                    C(op: "MOVEL", f2: "'?'", res: "NAME", len: 6),
                    C("'NAME?'", "DSPLY", "CON", "NAME"),
                    Show("NAME"),
                    C(op: "Z-ADD", f2: "0", res: "AMT", len: 5, dec: "2"),
                    C(op: "DSPLY", f2: "CON", res: "AMT"),
                    Show("AMT")),
                    "SMITHSONIAN\n-12.5\n",
                    "NAME?", "?", "SMITHS", "0.00", "-12.50");

                Expect("TIME and date special words", Program(
                    C(op: "TIME", res: "T6", len: 6, dec: "0"), Show("T6"),
                    C(op: "TIME", res: "T12", len: 12, dec: "0"), Show("T12"),
                    Show("UDATE"), Show("UMONTH"), Show("UYEAR"), Show("JDATE"), Show("UDAYNM")),
                    "134530", "134530092226", "92226", "9", "26", "26265", "TUESDAY");

                Expect("UDATE in day-month-year order (H col 21 = D)",
                    new[] { H((21, 'D')) }.Concat(Program(Show("UDATE"))).ToArray(), "220926");

                Expect("DEBUG with H col 15 = 1",
                    new[] { H((15, '1')) }.Concat(Program(
                        C(op: "SETON", r1: "05"),
                        C(op: "Z-ADD", f2: "7", res: "X", len: 3, dec: "0"),
                        C("'ONE'", "DEBUG", "PRINT", "X"))).ToArray(),
                    "DEBUG ONE INDICATORS ON 05 L0", "X 007");

                Expect("DEBUG is compiled only when H col 15 = 1", Program(C("'ONE'", "DEBUG", "PRINT")));

                Expect("DEFN", Program(
                    C(op: "Z-ADD", f2: "1.5", res: "NUM1", len: 6, dec: "3"),
                    At(C("*LIKE", "DEFN", "NUM1", "FD2"), 49, "+10"),
                    C("999999999", "MULT", "1000", "FD2"), Show("FD2")),       // FD2 is 16 digits, 3 decimals
                    "999999999000.000");
            }
            finally
            {
                RpgProgram.Clock = () => DateTime.Now;
            }
        }

        static void Diagnostics()
        {
            void Diag(string name, string expectedFragment, int expectedLine, params string[] lines)
            {
                var comp = ClassicGenerator.Compile(lines);
                if (!comp.Diagnostics.Any(d => d.Severity == ClassicSeverity.Error && d.Line == expectedLine && d.Message.Contains(expectedFragment)))
                    Fail("diagnostic: " + name, $"expected an error on line {expectedLine} containing '{expectedFragment}', got: " +
                        string.Join("; ", comp.Diagnostics.Select(d => $"{d.Line}: {d.Message}")));
            }
            Diag("undefined field", "not defined", 1, C("X", "ADD", "1", "Y", 3, "0"));
            Diag("COMP type mismatch", "same type", 2, C(op: "MOVE", f2: "'A'", res: "A", len: 1), C("A", "COMP", "1", r1: "01"));
            Diag("missing END", "no matching END", 1, C("1", "IFEQ", "1"), C(op: "SETON", r1: "LR"));
            Diag("ELSE without IF", "ELSE without", 1, C(op: "ELSE"));
            Diag("MVR placement", "immediately follow", 2, C(op: "Z-ADD", f2: "1", res: "A", len: 3, dec: "0"), C(op: "MVR", res: "A"));
            Diag("unknown op", "Unknown operation", 1, C(op: "FROB"));
            Diag("undefined label", "not defined", 1, C(op: "GOTO", f2: "NOWHERE"));
            Diag("CASxx in subroutine", "within subroutines", 3, C(op: "EXSR", f2: "S1"), C("S1", "BEGSR"), C("1", "CASEQ", "1", "S1"), C(op: "END"), C(op: "ENDSR"));
            Diag("figurative in move zone", "Figurative", 2, C(op: "MOVE", f2: "'A'", res: "A", len: 1), C(op: "MHHZO", f2: "*BLANK", res: "A"));
            Diag("detail after total", "Detail calculations must come before", 2, C(op: "SETON", r1: "LR", lvl: "LR"), C(op: "SETON", r1: "01"));
            Diag("arithmetic on alphanumeric", "numeric operand", 2, C(op: "MOVE", f2: "'A'", res: "A", len: 1), C("A", "ADD", "1", "N", 3, "0"));
            Diag("result can't be a special word", "can't be changed", 1, C(op: "Z-ADD", f2: "1", res: "UDATE"));
            Diag("SORTA of a table", "unindexed array", 2, E("TABX", 2, 1, perRecord: 2), C(op: "SORTA", f2: "TABX"));
            Diag("invalid conditioning indicator", "not a valid conditioning indicator", 1, C(op: "SETON", r1: "01", ind: " ZZ"));
            Diag("LOKUP high on unordered", "ascending or descending", 2, E("ARX", 2, 1, perRecord: 2), C("'A'", "LOKUP", "ARX", r1: "01"));
        }
    }
}
