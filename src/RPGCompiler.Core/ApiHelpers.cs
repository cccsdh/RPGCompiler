using System;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using System.Collections.Generic;
using System.Net.Http.Headers;

namespace RPGCompiler.Core
{
    public static class ApiHelpers
    {
        private static readonly HttpClient _client = new HttpClient();

        public static async Task<string> CallAsync(string method, string url, string body = null, Dictionary<string,string>? headers = null)
        {
            method = method?.ToUpperInvariant() ?? "GET";
            HttpResponseMessage resp;
            if (method == "GET")
            {
                var baseUrl = Config.GetApiBaseUrl();
                var fullUrl = string.IsNullOrEmpty(baseUrl) ? url : (url.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? url : (baseUrl.TrimEnd('/') + "/" + url.TrimStart('/')));
                var request = new HttpRequestMessage(HttpMethod.Get, fullUrl);
                if (headers != null)
                {
                    foreach (var kv in headers)
                        request.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
                }
                var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(30));
                resp = await _client.SendAsync(request, cts.Token).ConfigureAwait(false);
            }
            else if (method == "POST")
            {
                var baseUrl = Config.GetApiBaseUrl();
                var fullUrl = string.IsNullOrEmpty(baseUrl) ? url : (url.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? url : (baseUrl.TrimEnd('/') + "/" + url.TrimStart('/')));
                var content = new StringContent(body ?? string.Empty, Encoding.UTF8, "application/json");
                var request = new HttpRequestMessage(HttpMethod.Post, fullUrl) { Content = content };
                if (headers != null)
                {
                    foreach (var kv in headers)
                        request.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
                }
                var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(30));
                resp = await _client.SendAsync(request, cts.Token).ConfigureAwait(false);
            }
            else
            {
                var baseUrl = Config.GetApiBaseUrl();
                var fullUrl = string.IsNullOrEmpty(baseUrl) ? url : (url.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? url : (baseUrl.TrimEnd('/') + "/" + url.TrimStart('/')));
                var req = new HttpRequestMessage(new HttpMethod(method), fullUrl);
                if (!string.IsNullOrEmpty(body)) req.Content = new StringContent(body, Encoding.UTF8, "application/json");
                if (headers != null)
                {
                    foreach (var kv in headers)
                        req.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
                }
                var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(30));
                resp = await _client.SendAsync(req, cts.Token).ConfigureAwait(false);
            }

            resp.EnsureSuccessStatusCode();
            return await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
        }
    }
}
