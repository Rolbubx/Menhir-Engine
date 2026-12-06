using System.Reflection;
using System.Text.Json;
using Menhir.Editor.Build;

namespace Menhir.Editor.Updates;

/// <summary>A Menhir installation: its folder, the editor's version in it and the C compiler it was set up with.</summary>
public sealed record MenhirInstallation(string Folder, Version? Version, string? Compiler, string EditorFolder, string Executable, bool IsCurrent);

/// <summary>Looks for the Menhir installations of this machine (the Hub's Installs page).</summary>
public static class InstallationFinder
{
    /// <summary>The installations in the usual folders, the running editor's one, and <paramref name="extraFolders"/> (located by the user).</summary>
    public static List<MenhirInstallation> Find(IEnumerable<string> extraFolders, string? runningFolder = null)
    {
        runningFolder ??= EditorUpdate.InstallationFolder();
        var folders = new List<string>();
        if (runningFolder != null)
            folders.Add(runningFolder);
        folders.AddRange(UsualFolders());
        folders.AddRange(extraFolders);

        var found = new List<MenhirInstallation>();
        foreach (string folder in folders)
        {
            if (found.Any(i => SamePath(i.Folder, folder)))
                continue;
            if (Inspect(folder, runningFolder != null && SamePath(folder, runningFolder)) is { } installation)
                found.Add(installation);
        }
        return found.OrderByDescending(i => i.IsCurrent).ThenByDescending(i => i.Version).ToList();
    }

    /// <summary>The installation in <paramref name="folder"/> (it has Editor/ with the editor in it), or null.</summary>
    public static MenhirInstallation? Inspect(string folder, bool isCurrent = false)
    {
        try
        {
            string editor = Path.Combine(folder, "Editor");
            string? executable = new[] { "MenhirEditor.exe", "MenhirEditor" }.Select(n => Path.Combine(editor, n)).FirstOrDefault(File.Exists);
            if (executable == null)
                return null;
            return new MenhirInstallation(Path.GetFullPath(folder), ReadVersion(editor), ReadCompiler(folder), editor, executable, isCurrent);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    private static Version? ReadVersion(string editorFolder)
    {
        string dll = Path.Combine(editorFolder, "MenhirEditor.dll");
        if (!File.Exists(dll))
            return null;
        try
        {
            Version? v = AssemblyName.GetAssemblyName(dll).Version;
            return v == null ? null : new Version(v.Major, v.Minor, Math.Max(v.Build, 0));
        }
        catch (Exception e) when (e is BadImageFormatException or IOException or FileLoadException)
        {
            return null;
        }
    }

    private static string? ReadCompiler(string folder)
    {
        string file = Path.Combine(folder, Toolchain.FileName);
        if (!File.Exists(file))
            return null;
        try
        {
            using JsonDocument json = JsonDocument.Parse(File.ReadAllText(file));
            return json.RootElement.TryGetProperty("compiler", out JsonElement compiler) ? compiler.GetString() : null;
        }
        catch (Exception e) when (e is IOException or JsonException)
        {
            return null;
        }
    }

    private static IEnumerable<string> UsualFolders()
    {
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string programs = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string x86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (OperatingSystem.IsWindows())
        {
            yield return Path.Combine(local, "Programs", "Menhir");
            yield return Path.Combine(programs, "Menhir");
            if (x86.Length > 0)
                yield return Path.Combine(x86, "Menhir");
        }
        else
        {
            yield return Path.Combine(home, ".local", "share", "Menhir");
            yield return "/opt/Menhir";
            yield return "/usr/local/share/Menhir";
        }
    }

    private static readonly char[] Separators = [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar];

    private static bool SamePath(string a, string b) =>
        string.Equals(Path.GetFullPath(a).TrimEnd(Separators), Path.GetFullPath(b).TrimEnd(Separators),
            OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);
}
