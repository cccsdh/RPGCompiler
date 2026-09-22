using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Emit;
using Microsoft.CodeAnalysis.Text;
using RPGCompiler.Core;
using RPGCompiler.Core.Classic;

namespace RPGCompiler.ConsoleApp
{
    internal class Program
    {
        const string Usage =
            "Usage: dotnet run -- <rpg-file-path> [--debug] [--emit-dir <dir>] [--break] [--no-run] [--format fixed|dsl]\n" +
            "  --debug           write the generated C# (plus a .dll/.pdb) to disk and compile it with full\n" +
            "                    debug info, so a .NET debugger can set breakpoints in and step through it\n" +
            "  --emit-dir <dir>  where --debug writes its output (default: <rpg-file-dir>/.rpgcompiler); implies --debug\n" +
            "  --break           break at the start of the generated program when a debugger is attached; implies --debug\n" +
            "  --no-run          compile only, don't run (exit code 1 if compilation fails)\n" +
            "  --format <f>      'fixed' for column-oriented RPG specifications, 'dsl' for the free-form DSL\n" +
            "                    (default: detected from the source)";

        static int Main(string[] args)
        {
            var builder = new ConfigurationBuilder()
                .SetBasePath(Directory.GetCurrentDirectory())
                .AddJsonFile("appsettings.json", optional: true);
            var config = builder.Build();

            // If appsettings contains RPGCompiler:ConnectionString, ensure env var is set for DbHelpers
            var cfgCs = config["ConnectionStrings:RPGCompiler"] ?? config["RPGCompiler:ConnectionString"];
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("RPGCOMPILER_DB")) && !string.IsNullOrEmpty(cfgCs))
            {
                Environment.SetEnvironmentVariable("RPGCOMPILER_DB", cfgCs);
            }
            // If appsettings contains Db:Provider (or legacy DbProvider), ensure env var is set for provider
            var cfgProvider = config["Db:Provider"] ?? config["DbProvider"];
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("RPGCOMPILER_DB_PROVIDER")) && !string.IsNullOrEmpty(cfgProvider))
            {
                Environment.SetEnvironmentVariable("RPGCOMPILER_DB_PROVIDER", cfgProvider);
            }

            string? input = null;
            string? emitDir = null;
            bool debug = false, breakOnEntry = false, noRun = false;
            string? format = null;
            for (int i = 0; i < args.Length; i++)
            {
                switch (args[i])
                {
                    case "--debug": debug = true; break;
                    case "--break": breakOnEntry = debug = true; break;
                    case "--no-run": noRun = true; break;
                    case "--format":
                        if (i + 1 >= args.Length || args[i + 1] is not ("fixed" or "dsl"))
                        {
                            Console.WriteLine("--format requires 'fixed' or 'dsl'");
                            Console.WriteLine(Usage);
                            return 2;
                        }
                        format = args[++i];
                        break;
                    case "--emit-dir":
                        if (i + 1 >= args.Length)
                        {
                            Console.WriteLine("--emit-dir requires a directory argument");
                            Console.WriteLine(Usage);
                            return 2;
                        }
                        emitDir = args[++i];
                        debug = true;
                        break;
                    default:
                        if (args[i].StartsWith("--"))
                        {
                            Console.WriteLine($"Unknown option: {args[i]}");
                            Console.WriteLine(Usage);
                            return 2;
                        }
                        input ??= args[i];
                        break;
                }
            }
            input ??= config["InputFile"];
            if (string.IsNullOrEmpty(input))
            {
                Console.WriteLine(Usage);
                return 2;
            }

            if (!File.Exists(input))
            {
                Console.WriteLine($"Input file not found: {input}");
                return 3;
            }

            var ns = config["OutputNamespace"] ?? "RpgGenerated";
            var lines = File.ReadAllLines(input);
            string cs;
            if (format == "fixed" || (format == null && ClassicParser.LooksLikeFixedFormat(lines)))
            {
                // column-oriented RPG (H/E/C specifications) through the classic front end
                var compilation = ClassicGenerator.Compile(lines, ns, breakOnEntry: breakOnEntry);
                var fullPath = Path.GetFullPath(input);
                foreach (var d in compilation.Diagnostics)
                {
                    // the same "path(line,col,endLine,endCol): severity code: message" shape as C#
                    // diagnostics, which VS Code's $msCompile problem matcher understands
                    var severity = d.Severity switch { ClassicSeverity.Error => "error", ClassicSeverity.Warning => "warning", _ => "info" };
                    Console.WriteLine($"{fullPath}({d.Line},{d.StartColumn},{d.Line},{d.EndColumn + 1}): {severity} RPG: {d.Message}");
                }
                if (compilation.HasErrors)
                {
                    Console.WriteLine("RPG compilation failed.");
                    return 1;
                }
                cs = compilation.CSharp;
            }
            else
            {
                var stmts = Parser.ParseLines(lines).ToList();
                cs = Generator.GenerateCSharp(stmts, ns, breakOnEntry);
            }

            // Try to compile and run the generated code at runtime using Roslyn
            try
            {
                var refs = AppDomain.CurrentDomain.GetAssemblies()
                    .Where(a => !a.IsDynamic && !string.IsNullOrEmpty(a.Location))
                    .Select(a => MetadataReference.CreateFromFile(a.Location))
                    .Cast<MetadataReference>()
                    .ToList();

                Func<Assembly>? load;
                if (debug)
                {
                    emitDir ??= Path.Combine(Path.GetDirectoryName(Path.GetFullPath(input))!, ".rpgcompiler");
                    load = CompileForDebugging(cs, input, emitDir, refs);
                }
                else
                {
                    Console.WriteLine("--- Generated C# ---");
                    Console.WriteLine(cs);
                    load = CompileInMemory(cs, refs);
                }

                if (load == null)
                    return 1;
                if (noRun)
                {
                    Console.WriteLine("Compilation succeeded.");
                    return 0;
                }

                var asm = load();
                var type = asm.GetType(ns + ".ProgramGenerated");
                var method = type?.GetMethod("RunAsync", BindingFlags.Public | BindingFlags.Static);
                if (method != null)
                {
                    Console.WriteLine("--- Running generated ProgramGenerated.RunAsync() ---");
                    var task = (System.Threading.Tasks.Task?)method.Invoke(null, null);
                    task?.GetAwaiter().GetResult();
                }
            }
            catch (TargetInvocationException ex) when (ex.InnerException != null)
            {
                // an exception thrown by the generated program itself (e.g. an RPG run-time error)
                var inner = ex.InnerException;
                Console.WriteLine(inner is RpgRuntimeException
                    ? $"RPG RUN-TIME ERROR: {inner.Message}"
                    : $"Program failed: {inner}");
                return 4;
            }
            catch (RpgRuntimeException ex)
            {
                Console.WriteLine($"RPG RUN-TIME ERROR: {ex.Message}");
                return 4;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Runtime compilation error: {ex.Message}");
            }
            return 0;
        }

        // Each Compile* method returns null if compilation failed, otherwise a function that loads
        // the compiled assembly (not called for --no-run)
        static Func<Assembly>? CompileInMemory(string cs, System.Collections.Generic.List<MetadataReference> refs)
        {
            var syntaxTree = CSharpSyntaxTree.ParseText(cs);
            var comp = CSharpCompilation.Create("RpgGeneratedAssembly",
                new[] { syntaxTree },
                refs,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

            using var ms = new MemoryStream();
            var result = comp.Emit(ms);
            if (!result.Success)
            {
                ReportDiagnostics(result);
                return null;
            }
            var image = ms.ToArray();
            return () => Assembly.Load(image);
        }

        // Writes the generated source to <emitDir>/<name>.g.cs and compiles it unoptimized with a
        // portable PDB next to the .dll, loaded from disk so a .NET debugger (e.g. VS Code's
        // coreclr) finds the symbols and can bind breakpoints set in the .g.cs file.
        static Func<Assembly>? CompileForDebugging(string cs, string input, string emitDir,
            System.Collections.Generic.List<MetadataReference> refs)
        {
            Directory.CreateDirectory(emitDir);
            var baseName = Path.GetFileNameWithoutExtension(input);
            var csPath = Path.GetFullPath(Path.Combine(emitDir, baseName + ".g.cs"));
            File.WriteAllText(csPath, cs, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
            Console.WriteLine($"--- Generated C# written to {csPath} ---");

            // read the source back from disk so the checksum recorded in the PDB matches the file
            // byte-for-byte (debuggers refuse to bind breakpoints to a mismatched source file)
            SourceText text;
            using (var fs = File.OpenRead(csPath))
                text = SourceText.From(fs, Encoding.UTF8, SourceHashAlgorithm.Sha256, throwIfBinaryDetected: false, canBeEmbedded: true);
            var syntaxTree = CSharpSyntaxTree.ParseText(text, path: csPath);

            var asmName = "RpgGenerated." + baseName;
            var comp = CSharpCompilation.Create(asmName,
                new[] { syntaxTree },
                refs,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, optimizationLevel: OptimizationLevel.Debug));

            var dllPath = Path.Combine(emitDir, baseName + ".dll");
            var pdbPath = Path.Combine(emitDir, baseName + ".pdb");
            EmitResult result;
            using (var dll = File.Create(dllPath))
            using (var pdb = File.Create(pdbPath))
            {
                result = comp.Emit(dll, pdb,
                    embeddedTexts: new[] { EmbeddedText.FromSource(csPath, text) },
                    options: new EmitOptions(debugInformationFormat: DebugInformationFormat.PortablePdb, pdbFilePath: pdbPath));
            }
            if (!result.Success)
            {
                ReportDiagnostics(result);
                return null;
            }
            return () => AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.GetFullPath(dllPath));
        }

        // Diagnostics print as "path(line,col): error CSxxxx: message" when the syntax tree has a
        // path (the --debug case), which VS Code's $msCompile problem matcher understands
        static void ReportDiagnostics(EmitResult result)
        {
            Console.WriteLine("Compilation failed:");
            foreach (var diag in result.Diagnostics)
                Console.WriteLine(diag.ToString());
        }
    }
}
