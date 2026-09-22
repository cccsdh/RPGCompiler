using System;
using System.IO;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

namespace RPGCompiler.LanguageServer
{
    // LSP base protocol framing: "Content-Length: N\r\n\r\n" headers followed by N bytes of UTF-8 JSON
    public class LspTransport
    {
        readonly Stream input;
        readonly Stream output;
        readonly object writeLock = new();

        public LspTransport(Stream input, Stream output)
        {
            this.input = input;
            this.output = output;
        }

        // Returns the next message, or null at end of input
        public async Task<JsonObject?> ReadAsync()
        {
            int? contentLength = null;
            while (true)
            {
                var header = await ReadHeaderLineAsync();
                if (header == null) return null;
                if (header.Length == 0) break;
                var colon = header.IndexOf(':');
                if (colon > 0 && header.Substring(0, colon).Trim().Equals("Content-Length", StringComparison.OrdinalIgnoreCase)
                    && int.TryParse(header.Substring(colon + 1).Trim(), out var len))
                    contentLength = len;
            }
            if (contentLength == null) throw new InvalidDataException("LSP message without a Content-Length header");

            var body = new byte[contentLength.Value];
            var read = 0;
            while (read < body.Length)
            {
                var n = await input.ReadAsync(body.AsMemory(read));
                if (n == 0) return null;
                read += n;
            }
            return JsonNode.Parse(body)?.AsObject();
        }

        async Task<string?> ReadHeaderLineAsync()
        {
            var sb = new StringBuilder();
            var buf = new byte[1];
            while (true)
            {
                var n = await input.ReadAsync(buf.AsMemory(0, 1));
                if (n == 0) return sb.Length == 0 ? null : sb.ToString();
                var c = (char)buf[0];
                if (c == '\n') return sb.ToString().TrimEnd('\r');
                sb.Append(c);
            }
        }

        public void Write(JsonObject message)
        {
            var body = Encoding.UTF8.GetBytes(message.ToJsonString());
            var header = Encoding.ASCII.GetBytes($"Content-Length: {body.Length}\r\n\r\n");
            lock (writeLock)
            {
                output.Write(header);
                output.Write(body);
                output.Flush();
            }
        }
    }
}
