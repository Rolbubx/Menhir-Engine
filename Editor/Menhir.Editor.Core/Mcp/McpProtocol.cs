using System.Text.Json.Nodes;

namespace Menhir.Editor.Mcp;

/// <summary>A piece of a tool's answer: text, or an image (base64).</summary>
public sealed record McpContent(string Type, string? Text = null, string? Data = null, string? MimeType = null)
{
    public static McpContent FromText(string text) => new("text", Text: text);

    public static McpContent Image(byte[] bytes, string mimeType) => new("image", Data: Convert.ToBase64String(bytes), MimeType: mimeType);
}

public sealed record McpToolResult(IReadOnlyList<McpContent> Content, bool IsError = false)
{
    public static McpToolResult Text(string text) => new([McpContent.FromText(text)]);

    public static McpToolResult Error(string text) => new([McpContent.FromText(text)], IsError: true);
}

/// <summary>A tool the server offers: its JSON schema (for the client) and what it does.</summary>
public sealed record McpTool(string Name, string Description, JsonObject InputSchema,
    Func<JsonObject, CancellationToken, Task<McpToolResult>> Handler);

/// <summary>
/// The Model Context Protocol over JSON-RPC 2.0 (the Streamable HTTP transport's messages): initialize,
/// ping, tools/list and tools/call. Independent of the transport so it can be tested.
/// </summary>
public sealed class McpProtocol(IReadOnlyList<McpTool> tools, string serverName, string serverVersion)
{
    private static readonly string[] SupportedVersions = ["2025-06-18", "2025-03-26", "2024-11-05"];

    /// <summary>The answer to one request, or null for a notification (nothing to answer).</summary>
    public async Task<JsonNode?> HandleAsync(JsonNode message, CancellationToken cancel)
    {
        if (message is not JsonObject request || request["method"]?.GetValue<string>() is not { } method)
            return Failure(null, -32600, "Invalid request");
        JsonNode? id = request["id"]?.DeepClone();
        if (id == null)
            return null; // a notification (e.g. notifications/initialized)

        try
        {
            JsonNode result = method switch
            {
                "initialize" => Initialize(request["params"] as JsonObject),
                "ping" => new JsonObject(),
                "tools/list" => new JsonObject { ["tools"] = new JsonArray(tools.Select(DescribeTool).ToArray()) },
                "tools/call" => await CallAsync(request["params"] as JsonObject, cancel),
                _ => throw new McpException(-32601, $"Method not found: {method}"),
            };
            return new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result };
        }
        catch (McpException e)
        {
            return Failure(id, e.Code, e.Message);
        }
    }

    private JsonNode Initialize(JsonObject? parameters)
    {
        string? asked = parameters?["protocolVersion"]?.GetValue<string>();
        return new JsonObject
        {
            ["protocolVersion"] = asked != null && SupportedVersions.Contains(asked) ? asked : SupportedVersions[0],
            ["capabilities"] = new JsonObject { ["tools"] = new JsonObject { ["listChanged"] = false } },
            ["serverInfo"] = new JsonObject { ["name"] = serverName, ["version"] = serverVersion },
            ["instructions"] = "Drives the Menhir game editor open on a project: create and read scripts, compile them, " +
                               "enter or leave Play mode, take a screenshot of the editor, build the game, or run a C snippet.",
        };
    }

    private async Task<JsonNode> CallAsync(JsonObject? parameters, CancellationToken cancel)
    {
        string? name = parameters?["name"]?.GetValue<string>();
        McpTool? tool = tools.FirstOrDefault(t => t.Name == name);
        if (tool == null)
            throw new McpException(-32602, $"Unknown tool: {name}");

        McpToolResult result;
        try
        {
            result = await tool.Handler(parameters?["arguments"] as JsonObject ?? new JsonObject(), cancel);
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException
                                      or InvalidCastException or FormatException or TimeoutException or OperationCanceledException)
        {
            // A tool's own failure is an answer the model can read (isError), not a protocol error.
            result = McpToolResult.Error(e.Message);
        }

        var content = new JsonArray();
        foreach (McpContent c in result.Content)
        {
            var item = new JsonObject { ["type"] = c.Type };
            if (c.Text != null)
                item["text"] = c.Text;
            if (c.Data != null)
            {
                item["data"] = c.Data;
                item["mimeType"] = c.MimeType;
            }
            content.Add(item);
        }
        return new JsonObject { ["content"] = content, ["isError"] = result.IsError };
    }

    private static JsonObject DescribeTool(McpTool tool) => new()
    {
        ["name"] = tool.Name,
        ["description"] = tool.Description,
        ["inputSchema"] = tool.InputSchema.DeepClone(),
    };

    private static JsonObject Failure(JsonNode? id, int code, string message) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id,
        ["error"] = new JsonObject { ["code"] = code, ["message"] = message },
    };

    private sealed class McpException(int code, string message) : Exception(message)
    {
        public int Code { get; } = code;
    }
}
