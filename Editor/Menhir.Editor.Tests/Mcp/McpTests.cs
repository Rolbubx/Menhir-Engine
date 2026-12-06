using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Menhir.Editor.Imaging;
using Menhir.Editor.Mcp;
using Menhir.Editor.Projects;

namespace Menhir.Editor.Tests.Mcp;

public sealed class McpTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "menhir-tests", Guid.NewGuid().ToString("N"));

    public McpTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static McpProtocol Protocol() => new(
    [
        new McpTool("echo", "Echoes.", new JsonObject { ["type"] = "object" },
            (args, _) => Task.FromResult(McpToolResult.Text("echo " + args["text"]))),
        new McpTool("fails", "Fails.", new JsonObject { ["type"] = "object" },
            (_, _) => throw new ArgumentException("bad input")),
    ], "test", "1");

    private static async Task<JsonNode?> Send(McpProtocol protocol, string json) =>
        await protocol.HandleAsync(JsonNode.Parse(json)!, CancellationToken.None);

    [Fact]
    public async Task Initialize_AnswersWithTheClientsVersionAndTheServer()
    {
        JsonNode? answer = await Send(Protocol(), """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-03-26"}}""");
        Assert.Equal("2025-03-26", (string?)answer!["result"]!["protocolVersion"]);
        Assert.Equal("test", (string?)answer["result"]!["serverInfo"]!["name"]);
        Assert.Equal(1, (int?)answer["id"]);
    }

    [Fact]
    public async Task ToolsList_ListsTheTools()
    {
        JsonNode? answer = await Send(Protocol(), """{"jsonrpc":"2.0","id":2,"method":"tools/list"}""");
        Assert.Equal(["echo", "fails"], answer!["result"]!["tools"]!.AsArray().Select(t => (string?)t!["name"]));
    }

    [Fact]
    public async Task ToolsCall_RunsTheTool_AndAFailureIsAnErrorResultNotAProtocolError()
    {
        JsonNode? ok = await Send(Protocol(), """{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"echo","arguments":{"text":"hi"}}}""");
        Assert.Equal("echo hi", (string?)ok!["result"]!["content"]![0]!["text"]);
        Assert.False((bool)ok["result"]!["isError"]!);

        JsonNode? failed = await Send(Protocol(), """{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"fails"}}""");
        Assert.True((bool)failed!["result"]!["isError"]!);
        Assert.Equal("bad input", (string?)failed["result"]!["content"]![0]!["text"]);
        Assert.Null(failed["error"]);
    }

    [Fact]
    public async Task UnknownMethods_AndTools_AreErrors_AndNotificationsGetNoAnswer()
    {
        JsonNode? method = await Send(Protocol(), """{"jsonrpc":"2.0","id":5,"method":"nope"}""");
        Assert.Equal(-32601, (int?)method!["error"]!["code"]);
        JsonNode? tool = await Send(Protocol(), """{"jsonrpc":"2.0","id":6,"method":"tools/call","params":{"name":"nope"}}""");
        Assert.Equal(-32602, (int?)tool!["error"]!["code"]);
        Assert.Null(await Send(Protocol(), """{"jsonrpc":"2.0","method":"notifications/initialized"}"""));
    }

    [Fact]
    public async Task Http_NeedsTheToken_AndRefusesWebPages()
    {
        using var server = new McpHttpServer(Protocol(), "secret-token-secret-token-secret-token");
        server.Start(47900);
        using var http = new HttpClient();
        const string ping = """{"jsonrpc":"2.0","id":1,"method":"ping"}""";

        HttpResponseMessage Post(Action<HttpRequestMessage>? configure = null)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, server.Url) { Content = new StringContent(ping, Encoding.UTF8, "application/json") };
            configure?.Invoke(request);
            return http.Send(request);
        }

        Assert.Equal(HttpStatusCode.Unauthorized, Post().StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, Post(r => r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "wrong")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, Post(r =>
        {
            r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "secret-token-secret-token-secret-token");
            r.Headers.Add("Origin", "http://evil.example");
        }).StatusCode);

        HttpResponseMessage good = Post(r => r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "secret-token-secret-token-secret-token"));
        Assert.Equal(HttpStatusCode.OK, good.StatusCode);
        Assert.Equal(1, (int?)JsonNode.Parse(await good.Content.ReadAsStringAsync())!["id"]);
    }

    [Fact]
    public void CreateScript_WritesTheFile_AndWontReplaceOneWithoutOverwrite()
    {
        Project project = Project.Create(_root, "Tools");
        string path = ScriptTools.Create(project, "Hero", "c", "MH_UPDATE() { }\n", overwrite: false);
        Assert.Equal("Assets/Scripts/Hero.c", path);
        Assert.Equal("MH_UPDATE() { }\n", File.ReadAllText(Path.Combine(project.RootPath, path)));
        Assert.Throws<InvalidOperationException>(() => ScriptTools.Create(project, "Hero", "c", "x", overwrite: false));

        // The other language replaces it, it does not sit next to it.
        ScriptTools.Create(project, "Hero", "cpp", "class Hero : public MenhirEngine {};", overwrite: true);
        Assert.False(File.Exists(Path.Combine(project.RootPath, "Assets/Scripts/Hero.c")));
        Assert.True(File.Exists(Path.Combine(project.RootPath, "Assets/Scripts/Hero.cpp")));
    }

    [Theory]
    [InlineData("../evil", "c")]
    [InlineData("a b", "c")]
    [InlineData("1abc", "c")]
    [InlineData("Fine", "rust")]
    public void CreateScript_RefusesBadNamesAndTypes(string name, string type)
    {
        Project project = Project.Create(_root, "Bad");
        Assert.Throws<ArgumentException>(() => ScriptTools.Create(project, name, type, "x", overwrite: false));
        Assert.Empty(Directory.EnumerateFiles(project.Assets.AssetsDirectory, "*.c*", SearchOption.AllDirectories));
    }

    [Fact]
    public void ReadScript_ReadsARangeOrEverything()
    {
        Project project = Project.Create(_root, "Read");
        ScriptTools.Create(project, "Five", "c", "a\nb\nc\nd\ne\n", overwrite: false);
        Assert.Contains("2  b\n3  c\n", ScriptTools.Read(project, "Five", 2, 3));
        Assert.DoesNotContain("d", ScriptTools.Read(project, "Five", 2, 3).Split('\n', 2)[1]);
        string all = ScriptTools.Read(project, "Five.c", 1, null);
        Assert.Contains("(lines 1-5 of 5)", all);
        Assert.Contains("5  e", all);
        Assert.Contains("(lines 4-5 of 5)", ScriptTools.Read(project, "Five", 4, 99));
        Assert.Throws<FileNotFoundException>(() => ScriptTools.Read(project, "Missing", 1, null));
        Assert.Throws<ArgumentException>(() => ScriptTools.Read(project, "Five", 0, null));
    }

    [Fact]
    public void Png_HasTheRightHeader_AndItsPixelsInflateBack()
    {
        byte[] rgba = [255, 0, 0, 255, 0, 255, 0, 255, 0, 0, 255, 255, 9, 8, 7, 255];
        byte[] png = PngWriter.Encode(2, 2, rgba);
        Assert.Equal([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A], png[..8]);
        Assert.Equal("IHDR", Encoding.ASCII.GetString(png, 12, 4));
        Assert.Equal(2, png[19]); // width
        Assert.Equal(2, png[23]); // height

        int idat = Encoding.ASCII.GetString(png).IndexOf("IDAT", StringComparison.Ordinal);
        int length = (png[idat - 4] << 24) | (png[idat - 3] << 16) | (png[idat - 2] << 8) | png[idat - 1];
        using var inflated = new ZLibStream(new MemoryStream(png, idat + 4, length), CompressionMode.Decompress);
        var raw = new MemoryStream();
        inflated.CopyTo(raw);
        Assert.Equal(2 * (1 + 2 * 4), raw.Length);
        Assert.Equal(rgba[..8], raw.ToArray()[1..9]);
    }

    [Fact]
    public void Downscale_AveragesWholeBlocks()
    {
        byte[] pixels = new byte[4 * 2 * 4];
        for (int i = 0; i < pixels.Length; i++)
            pixels[i] = (byte)((i / 4) % 4 < 2 ? 100 : 200);
        (int w, int h, byte[] result) = PngWriter.Downscale(4, 2, pixels, maxWidth: 2);
        Assert.Equal((2, 1), (w, h));
        Assert.Equal([100, 100, 100, 100, 200, 200, 200, 200], result);
    }
}
