using Menhir.Editor.Mcp;

namespace Menhir.Editor.Tests.Mcp;

public sealed class ApiDocsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "menhir-tests", Guid.NewGuid().ToString("N"));

    public ApiDocsTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "Docs"));
        Directory.CreateDirectory(Path.Combine(_root, "Editor", "bin"));
        File.WriteAllText(Path.Combine(_root, "Docs", "Scripting.md"), "# Scripting\nMH_LOG");
        File.WriteAllText(Path.Combine(_root, "Docs", "Mcp.md"), "# Mcp\nhelp");
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void FindFolder_WalksUpToTheDocsFolder() =>
        Assert.Equal(Path.Combine(_root, "Docs"), ApiDocs.FindFolder(Path.Combine(_root, "Editor", "bin")));

    [Fact]
    public void Read_AllJoinsTheTopicsThatExist()
    {
        string text = ApiDocs.Read(null, Path.Combine(_root, "Editor"));
        Assert.Contains("MH_LOG", text);
        Assert.Contains("# Mcp", text);
    }

    [Fact]
    public void Read_OneTopic_OnlyThatFile()
    {
        string text = ApiDocs.Read("Scripting", Path.Combine(_root, "Editor"));
        Assert.Contains("MH_LOG", text);
        Assert.DoesNotContain("# Mcp", text);
    }

    [Fact]
    public void Read_UnknownTopic_IsAnError() =>
        Assert.Throws<ArgumentException>(() => ApiDocs.Read("nope", _root));

    [Fact]
    public void Read_WithoutDocs_SaysWhereToFindThem()
    {
        string empty = Path.Combine(Path.GetTempPath(), "menhir-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(empty);
        try
        {
            Assert.Contains("github.com", Assert.Throws<ArgumentException>(() => ApiDocs.Read("all", empty)).Message);
        }
        finally
        {
            Directory.Delete(empty);
        }
    }
}
