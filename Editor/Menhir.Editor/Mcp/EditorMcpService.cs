using Menhir.Editor.Logging;

namespace Menhir.Editor.Mcp;

/// <summary>Starts and stops the MCP server of the editor (Window > MCP Server) and tells the user how to connect.</summary>
public sealed class EditorMcpService : IDisposable
{
    private readonly Func<IReadOnlyList<McpTool>> _tools;
    private McpHttpServer? _server;

    public EditorMcpService(Func<IReadOnlyList<McpTool>> tools) => _tools = tools;

    public bool IsRunning => _server is { IsRunning: true };

    /// <summary>The server's address while it runs, else the default one.</summary>
    public string Url => _server?.Url ?? $"http://127.0.0.1:{McpHttpServer.DefaultPort}/mcp";

    /// <summary>The bearer token clients must send (created on first use).</summary>
    public string Token => McpHttpServer.LoadOrCreateToken(TokenFile);

    public static string TokenFile => Path.Combine(EditorPaths.ConfigDirectory, "mcp-token.txt");

    public void Start()
    {
        if (IsRunning)
            return;
        try
        {
            string token = McpHttpServer.LoadOrCreateToken(TokenFile);
            var server = new McpHttpServer(new McpProtocol(_tools(), "menhir-editor", "0.1"), token);
            server.Start();
            _server = server;
            Log.Info($"MCP server on {server.Url}. Connect Claude Code with:\n" +
                     $"claude mcp add --transport http menhir {server.Url} --header \"Authorization: Bearer {token}\"");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Net.HttpListenerException)
        {
            Log.Error($"The MCP server could not start: {e.Message}");
        }
    }

    public void Stop()
    {
        if (_server == null)
            return;
        _server.Dispose();
        _server = null;
        Log.Info("MCP server stopped.");
    }

    public void Dispose() => _server?.Dispose();
}
