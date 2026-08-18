using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using Microsoft.Extensions.Configuration;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using RPGCompiler.Core;

namespace RPGCompiler.ConsoleApp
{
    internal class Program
    {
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

            var input = args.Length > 0 ? args[0] : config["InputFile"];
            if (string.IsNullOrEmpty(input))
            {
                Console.WriteLine("Usage: dotnet run -- <rpg-file-path>");
                return 2;
            }

            if (!File.Exists(input))
            {
                Console.WriteLine($"Input file not found: {input}");
                return 3;
            }

            var lines = File.ReadAllLines(input);
            var stmts = Parser.ParseLines(lines).ToList();
            var cs = Generator.GenerateCSharp(stmts, config["OutputNamespace"] ?? "RpgGenerated");
            Console.WriteLine("--- Generated C# ---");
            Console.WriteLine(cs);

            // Try to compile and run the generated code at runtime using Roslyn
            try
            {
                var syntaxTree = CSharpSyntaxTree.ParseText(cs);
                var refs = AppDomain.CurrentDomain.GetAssemblies()
                    .Where(a => !a.IsDynamic && !string.IsNullOrEmpty(a.Location))
                    .Select(a => MetadataReference.CreateFromFile(a.Location))
                    .Cast<MetadataReference>()
                    .ToList();

                var comp = CSharpCompilation.Create("RpgGeneratedAssembly",
                    new[] { syntaxTree },
                    refs,
                    new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

                using var ms = new MemoryStream();
                var result = comp.Emit(ms);
                if (!result.Success)
                {
                    Console.WriteLine("Compilation failed:");
                    foreach (var diag in result.Diagnostics)
                        Console.WriteLine(diag.ToString());
                }
                else
                {
                    ms.Seek(0, SeekOrigin.Begin);
                    var asm = Assembly.Load(ms.ToArray());
                    var type = asm.GetType((config["OutputNamespace"] ?? "RpgGenerated") + ".ProgramGenerated");
                    var method = type?.GetMethod("RunAsync", BindingFlags.Public | BindingFlags.Static);
                    if (method != null)
                    {
                        Console.WriteLine("--- Running generated ProgramGenerated.RunAsync() ---");
                        var task = (System.Threading.Tasks.Task?)method.Invoke(null, null);
                        task?.GetAwaiter().GetResult();
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Runtime compilation error: {ex.Message}");
            }
            return 0;
        }
    }
}
