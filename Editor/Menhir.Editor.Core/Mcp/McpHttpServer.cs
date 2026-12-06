using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Menhir.Editor.Logging;

namespace Menhir.Editor.Mcp;

/// <summary>
/// Serves <see cref="McpProtocol"/> over HTTP (the MCP "Streamable HTTP" transport, one JSON answer per POST) on
/// 127.0.0.1 only. The tools run code on the user's machine (they compile and run C), so every request needs the
/// bearer token, and a request that comes from a web page (it has an Origin header) is refused.
/// </summary>
public sealed class McpHttpServer : IDisposable
{
    public const int DefaultPort = 47631;
    private const int MaxBodyBytes = 4_000_000;

    private readonly McpProtocol _protocol;
    private readonly string _token;
    private HttpListener? _listener;
    private CancellationTokenSource? _stop;

    public McpHttpServer(McpProtocol protocol, string token)
    {
        _protocol = protocol;
        _token = token;
    }

    public int Port { get; private set; }

    public string Url => $"http://127.0.0.1:{Port}/mcp";

    public bool IsRunning => _listener is { IsListening: true };

    /// <summary>The token in <paramref name="file"/>, made (random, 256 bits) the first time.</summary>
    public static string LoadOrCreateToken(string file)
    {
        try
        {
            if (File.Exists(file) && File.ReadAllText(file).Trim() is { Length: >= 32 } existing)
                return existing;
        }
        catch (IOException) { }
        string token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, token);
        return token;
    }

    /// <summary>Starts listening on the first free port from <paramref name="firstPort"/>.</summary>
    public void Start(int firstPort = DefaultPort)
    {
        if (IsRunning)
            return;
        for (int port = firstPort; port < firstPort + 20; port++)
        {
            var listener = new HttpListener();
            listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            try
            {
                listener.Start();
            }
            catch (HttpListenerException)
            {
                listener.Close();
                continue;
            }
            _listener = listener;
            Port = port;
            _stop = new CancellationTokenSource();
            _ = Task.Run(() => Loop(listener, _stop.Token));
            return;
        }
        throw new IOException($"No free port from {firstPort} for the MCP server.");
    }

    public void Stop()
    {
        _stop?.Cancel();
        try { _listener?.Close(); }
        catch (ObjectDisposedException) { }
        _listener = null;
    }

    public void Dispose() => Stop();

    private async Task Loop(HttpListener listener, CancellationToken cancel)
    {
        while (!cancel.IsCancellationRequested && listener.IsListening)
        {
            HttpListenerContext context;
            try
            {
                context = await listener.GetContextAsync();
            }
            catch (Exception e) when (e is HttpListenerException or ObjectDisposedException or InvalidOperationException)
            {
                return;
            }
            _ = Task.Run(() => Handle(context, cancel), cancel);
        }
    }

    private async Task Handle(HttpListenerContext context, CancellationToken cancel)
    {
        HttpListenerRequest request = context.Request;
        HttpListenerResponse response = context.Response;
        try
        {
            if (request.Url?.AbsolutePath.TrimEnd('/') != "/mcp")
            {
                await Reply(response, 404, "The MCP endpoint is /mcp.");
                return;
            }
            if (request.Headers["Origin"] != null)
            {
                await Reply(response, 403, "Requests from web pages are not accepted.");
                return;
            }
            if (!TokenMatches(request.Headers["Authorization"]))
            {
                response.AddHeader("WWW-Authenticate", "Bearer");
                await Reply(response, 401, "Missing or wrong token.");
                return;
            }
            if (request.HttpMethod != "POST")
            {
                response.AddHeader("Allow", "POST");
                await Reply(response, 405, "Use POST.");
                return;
            }
            if (request.ContentLength64 > MaxBodyBytes)
            {
                await Reply(response, 413, "Too large.");
                return;
            }

            string body;
            using (var reader = new StreamReader(request.InputStream, Encoding.UTF8))
                body = await reader.ReadToEndAsync(cancel);

            JsonNode? message;
            try
            {
                message = JsonNode.Parse(body);
            }
            catch (JsonException)
            {
                await ReplyJson(response, 400, new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = null,
                    ["error"] = new JsonObject { ["code"] = -32700, ["message"] = "Parse error" },
                });
                return;
            }

            if (message is JsonArray batch)
            {
                var answers = new JsonArray();
                foreach (JsonNode? item in batch)
                {
                    if (item != null && await _protocol.HandleAsync(item, cancel) is { } answer)
                        answers.Add(answer);
                }
                if (answers.Count == 0)
                    await Reply(response, 202, "");
                else
                    await ReplyJson(response, 200, answers);
                return;
            }

            JsonNode? result = message == null ? null : await _protocol.HandleAsync(message, cancel);
            if (result == null)
                await Reply(response, 202, "");
            else
                await ReplyJson(response, 200, result);
        }
        catch (Exception e) when (e is HttpListenerException or IOException or ObjectDisposedException or OperationCanceledException)
        {
            // The client went away.
        }
        catch (Exception e)
        {
            Log.Error($"MCP request failed: {e.Message}", e);
            try { await Reply(response, 500, "Internal error."); }
            catch (Exception) { }
        }
    }

    private bool TokenMatches(string? header)
    {
        const string prefix = "Bearer ";
        if (header == null || !header.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return false;
        byte[] given = Encoding.UTF8.GetBytes(header[prefix.Length..].Trim());
        return CryptographicOperations.FixedTimeEquals(given, Encoding.UTF8.GetBytes(_token));
    }

    private static Task ReplyJson(HttpListenerResponse response, int status, JsonNode body) =>
        Reply(response, status, body.ToJsonString(new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }), "application/json");

    private static async Task Reply(HttpListenerResponse response, int status, string text, string contentType = "text/plain")
    {
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        response.StatusCode = status;
        response.ContentType = contentType + "; charset=utf-8";
        response.ContentLength64 = bytes.Length;
        await response.OutputStream.WriteAsync(bytes);
        response.Close();
    }
}
