using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace RPGCompiler.LanguageServer
{
    // Handles the LSP lifecycle, full-text document sync, and the diagnostics/completion/
    // definition/hover features on top of DocumentAnalyzer
    public class RpgLanguageServer
    {
        // wait this long after the last edit before recompiling for diagnostics
        static readonly TimeSpan DiagnosticsDelay = TimeSpan.FromMilliseconds(300);

        readonly LspTransport transport;
        readonly ConcurrentDictionary<string, string> documents = new();
        readonly ConcurrentDictionary<string, CancellationTokenSource> pendingDiagnostics = new();
        bool shutdownRequested;

        public RpgLanguageServer(LspTransport transport)
        {
            this.transport = transport;
        }

        // Runs until the client sends "exit" (or closes the stream); returns the process exit code
        public async Task<int> RunAsync()
        {
            while (true)
            {
                var message = await transport.ReadAsync();
                if (message == null) return shutdownRequested ? 0 : 1;

                var method = message["method"]?.GetValue<string>();
                var id = message["id"]?.DeepClone();
                var @params = message["params"] as JsonObject;
                if (method == "exit") return shutdownRequested ? 0 : 1;
                if (method == null) continue; // a response to a server->client request; none are sent

                try
                {
                    var result = Handle(method, @params, out var handled);
                    if (id != null)
                    {
                        if (handled)
                            transport.Write(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result });
                        else
                            WriteError(id, -32601, $"Method not found: {method}");
                    }
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"[rpg-ls] {method} failed: {ex}");
                    if (id != null) WriteError(id, -32603, ex.Message);
                }
            }
        }

        void WriteError(JsonNode id, int code, string message) =>
            transport.Write(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id,
                ["error"] = new JsonObject { ["code"] = code, ["message"] = message }
            });

        JsonNode? Handle(string method, JsonObject? p, out bool handled)
        {
            handled = true;
            switch (method)
            {
                case "initialize":
                    return new JsonObject
                    {
                        ["capabilities"] = new JsonObject
                        {
                            ["textDocumentSync"] = new JsonObject { ["openClose"] = true, ["change"] = 1 /* full */ },
                            ["completionProvider"] = new JsonObject { ["triggerCharacters"] = new JsonArray("*") },
                            ["definitionProvider"] = true,
                            ["hoverProvider"] = true
                        },
                        ["serverInfo"] = new JsonObject { ["name"] = "rpgcompiler-language-server", ["version"] = "0.1.0" }
                    };
                case "initialized":
                    return null;
                case "shutdown":
                    shutdownRequested = true;
                    return null;
                case "textDocument/didOpen":
                    {
                        var doc = p!["textDocument"]!;
                        UpdateDocument(doc["uri"]!.GetValue<string>(), doc["text"]!.GetValue<string>());
                        return null;
                    }
                case "textDocument/didChange":
                    {
                        // full sync: the last change carries the whole document
                        var changes = p!["contentChanges"]!.AsArray();
                        if (changes.Count > 0)
                            UpdateDocument(Uri(p), changes[^1]!["text"]!.GetValue<string>());
                        return null;
                    }
                case "textDocument/didClose":
                    {
                        var uri = Uri(p);
                        documents.TryRemove(uri, out _);
                        if (pendingDiagnostics.TryRemove(uri, out var cts)) cts.Cancel();
                        PublishDiagnostics(uri, new JsonArray());
                        return null;
                    }
                case "textDocument/completion":
                    return Completion(p!);
                case "textDocument/definition":
                    return Definition(p!);
                case "textDocument/hover":
                    return Hover(p!);
                default:
                    // notifications like $/cancelRequest or $/setTrace need no handling
                    handled = method.StartsWith("$/");
                    return null;
            }
        }

        static string Uri(JsonObject? p) => p!["textDocument"]!["uri"]!.GetValue<string>();

        static (int line, int character) Position(JsonObject p) =>
            (p["position"]!["line"]!.GetValue<int>(), p["position"]!["character"]!.GetValue<int>());

        static JsonObject Range(int line, int start, int end) => new()
        {
            ["start"] = new JsonObject { ["line"] = line, ["character"] = start },
            ["end"] = new JsonObject { ["line"] = line, ["character"] = end }
        };

        DocumentAnalysis? SymbolsFor(JsonObject p) =>
            documents.TryGetValue(Uri(p), out var text) ? DocumentAnalyzer.Analyze(text, compile: false) : null;

        void UpdateDocument(string uri, string text)
        {
            documents[uri] = text;
            var cts = new CancellationTokenSource();
            if (pendingDiagnostics.TryGetValue(uri, out var previous)) previous.Cancel();
            pendingDiagnostics[uri] = cts;
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(DiagnosticsDelay, cts.Token);
                    var analysis = DocumentAnalyzer.Analyze(text);
                    if (cts.IsCancellationRequested) return;
                    var diags = new JsonArray(analysis.Diagnostics.Select(d => (JsonNode)WithoutNulls(new JsonObject
                    {
                        ["range"] = Range(d.Line, d.StartChar, d.EndChar),
                        ["severity"] = (int)d.Severity,
                        ["source"] = "rpgcompiler",
                        ["message"] = d.Message,
                        ["code"] = d.Code
                    })).ToArray());
                    PublishDiagnostics(uri, diags);
                }
                catch (OperationCanceledException) { }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"[rpg-ls] diagnostics for {uri} failed: {ex}");
                }
            });
        }

        void PublishDiagnostics(string uri, JsonArray diagnostics) =>
            transport.Write(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["method"] = "textDocument/publishDiagnostics",
                ["params"] = new JsonObject { ["uri"] = uri, ["diagnostics"] = diagnostics }
            });

        JsonNode? Completion(JsonObject p)
        {
            var a = SymbolsFor(p);
            if (a == null) return null;
            var (line, character) = Position(p);
            var list = DocumentAnalyzer.GetCompletions(a, line, character);
            return new JsonObject
            {
                ["isIncomplete"] = false,
                ["items"] = new JsonArray(list.Items.Select(i => (JsonNode)WithoutNulls(new JsonObject
                {
                    ["label"] = i.Label,
                    ["kind"] = CompletionKind(i.Kind),
                    ["detail"] = i.Detail,
                    ["documentation"] = i.Documentation == null ? null : new JsonObject { ["kind"] = "markdown", ["value"] = i.Documentation },
                    ["sortText"] = i.SortText,
                    ["filterText"] = i.Label,
                    ["textEdit"] = new JsonObject { ["range"] = Range(list.Line, list.StartChar, i.EndChar ?? list.EndChar), ["newText"] = i.InsertText }
                })).ToArray())
            };
        }

        // optional LSP properties must be omitted rather than sent as null
        static JsonObject WithoutNulls(JsonObject o)
        {
            foreach (var key in o.Where(kv => kv.Value == null).Select(kv => kv.Key).ToList())
                o.Remove(key);
            return o;
        }

        // LSP CompletionItemKind values
        static int CompletionKind(string kind) => kind switch
        {
            "keyword" => 14,
            "variable" => 6,
            "file" => 17,
            "subroutine" => 3, // Function
            "label" => 18,     // Reference
            "indicator" => 21, // Constant
            _ => 1
        };

        JsonNode? Definition(JsonObject p)
        {
            var a = SymbolsFor(p);
            if (a == null) return null;
            var (line, character) = Position(p);
            var uri = Uri(p);
            return new JsonArray(DocumentAnalyzer.FindDefinitions(a, line, character)
                .Select(s => (JsonNode)new JsonObject { ["uri"] = uri, ["range"] = Range(s.Line, s.StartChar, s.EndChar) })
                .ToArray());
        }

        JsonNode? Hover(JsonObject p)
        {
            var a = SymbolsFor(p);
            if (a == null) return null;
            var (line, character) = Position(p);
            var markdown = DocumentAnalyzer.GetHover(a, line, character);
            return markdown == null ? null : new JsonObject
            {
                ["contents"] = new JsonObject { ["kind"] = "markdown", ["value"] = markdown }
            };
        }
    }
}
