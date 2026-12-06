using Menhir.Editor.Projects;
using Menhir.Editor.Updates;

namespace Menhir.Editor.Tests.Hub;

public sealed class HubTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "menhir-tests", Guid.NewGuid().ToString("N"));

    public HubTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Theory]
    [InlineData(10, "Just now")]
    [InlineData(60, "1 minute ago")]
    [InlineData(5 * 60, "5 minutes ago")]
    [InlineData(3 * 3600, "3 hours ago")]
    [InlineData(30 * 3600, "Yesterday")]
    [InlineData(5 * 86400, "5 days ago")]
    [InlineData(70 * 86400, "2 months ago")]
    [InlineData(800 * 86400, "2 years ago")]
    public void RelativeTime_SaysHowLongAgo(int seconds, string expected)
    {
        DateTime now = new(2026, 12, 6, 12, 0, 0);
        Assert.Equal(expected, RelativeTime.Format(now.AddSeconds(-seconds), now));
    }

    [Fact]
    public void RelativeTime_TheFutureIsJustNow() =>
        Assert.Equal("Just now", RelativeTime.Format(new DateTime(2026, 12, 7), new DateTime(2026, 12, 6)));

    [Fact]
    public void Inspect_FindsAnInstallationByItsEditorFolder_AndReadsTheCompiler()
    {
        Directory.CreateDirectory(Path.Combine(_root, "Editor"));
        File.WriteAllText(Path.Combine(_root, "Editor", OperatingSystem.IsWindows() ? "MenhirEditor.exe" : "MenhirEditor"), "");
        File.WriteAllText(Path.Combine(_root, "toolchain.json"), "{ \"compiler\": \"C:/tools/gcc.exe\" }");

        MenhirInstallation? found = InstallationFinder.Inspect(_root, isCurrent: true);
        Assert.NotNull(found);
        Assert.Equal("C:/tools/gcc.exe", found.Compiler);
        Assert.True(found.IsCurrent);
        Assert.Null(found.Version); // no MenhirEditor.dll to read it from
    }

    [Fact]
    public void Inspect_RefusesAFolderWithoutTheEditor()
    {
        Assert.Null(InstallationFinder.Inspect(_root));
        Assert.Null(InstallationFinder.Inspect(Path.Combine(_root, "missing")));
    }

    [Fact]
    public void Find_ListsLocatedFolders_OnceEach_AndPutsTheRunningOneFirst()
    {
        string a = Path.Combine(_root, "a"), b = Path.Combine(_root, "b");
        foreach (string folder in new[] { a, b })
        {
            Directory.CreateDirectory(Path.Combine(folder, "Editor"));
            File.WriteAllText(Path.Combine(folder, "Editor", OperatingSystem.IsWindows() ? "MenhirEditor.exe" : "MenhirEditor"), "");
        }
        List<MenhirInstallation> found = InstallationFinder.Find([a, a, b], runningFolder: b);
        List<MenhirInstallation> mine = found.Where(i => i.Folder.StartsWith(_root)).ToList();
        Assert.Equal(2, mine.Count);
        Assert.Equal(Path.GetFullPath(b), mine[0].Folder);
        Assert.True(mine[0].IsCurrent);
    }

    [Fact]
    public void LastModified_IsTheNewestOfTheProjectsFiles()
    {
        Project project = Project.Create(_root, "Hub");
        DateTime? modified = Project.LastModified(project.RootPath);
        Assert.NotNull(modified);
        Assert.True(DateTime.Now - modified.Value < TimeSpan.FromMinutes(5));
        Assert.Null(Project.LastModified(Path.Combine(_root, "nothing")));
    }
}
