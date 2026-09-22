using System;
using System.Threading.Tasks;

namespace RPGCompiler.LanguageServer
{
    internal class Program
    {
        // Speaks LSP over stdin/stdout; launched by the VS Code extension
        static async Task<int> Main()
        {
            var stdout = Console.OpenStandardOutput();
            // stdout carries the protocol, so route any stray Console output to stderr
            Console.SetOut(Console.Error);
            var server = new RpgLanguageServer(new LspTransport(Console.OpenStandardInput(), stdout));
            return await server.RunAsync();
        }
    }
}
