using Menhir.Editor.Assets;
using Menhir.Editor.Projects;
using Menhir.Editor.Scripting;

namespace Menhir.Editor.Mcp;

/// <summary>What the MCP tools create_script and read_script do to the project's files.</summary>
public static class ScriptTools
{
    public const string Folder = "Scripts";
    private const int MaxContentLength = 1_000_000;

    /// <summary>
    /// Writes Assets/Scripts/&lt;name&gt;.c or .cpp. Returns its asset path. A script with that name is not
    /// replaced unless <paramref name="overwrite"/> is set.
    /// </summary>
    public static string Create(Project project, string name, string type, string content, bool overwrite)
    {
        if (!ScriptTemplate.IsIdentifier(name))
            throw new ArgumentException($"'{name}' is not a valid script name: use letters, digits and _, not starting with a digit.");
        string extension = type.Trim().ToLowerInvariant() switch
        {
            "c" => ".c",
            "cpp" or "c++" => ".cpp",
            _ => throw new ArgumentException($"The type must be 'c' or 'cpp', not '{type}'."),
        };
        if (content.Length > MaxContentLength)
            throw new ArgumentException("The content is too long (1 MB at most).");

        if (Find(project, name) is { } existing && !overwrite)
            throw new InvalidOperationException($"A script named {name} already exists ({Relative(project, existing)}). " +
                                                "Pass overwrite: true to replace it, or choose another name.");
        string directory = Path.Combine(project.Assets.AssetsDirectory, Folder);
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, name + extension);
        // Replacing a script with the other language's file must not leave both behind.
        if (overwrite && Find(project, name) is { } old && !string.Equals(old, path, StringComparison.OrdinalIgnoreCase))
            File.Delete(old);
        File.WriteAllText(path, content);
        return Relative(project, path);
    }

    /// <summary>
    /// Lines <paramref name="start"/> to <paramref name="end"/> (1-based, included) of a script, numbered;
    /// <paramref name="end"/> null reads to the end ("MAX").
    /// </summary>
    public static string Read(Project project, string name, int start, int? end)
    {
        string? file = Find(project, name);
        if (file == null)
        {
            string known = string.Join(", ", ScriptCompiler.ScriptFiles(project).Select(f => Path.GetFileNameWithoutExtension(f)).Distinct().Take(30));
            throw new FileNotFoundException($"No script named '{name}'." + (known.Length > 0 ? $" Scripts: {known}." : " The project has no scripts."));
        }
        string[] lines = File.ReadAllText(file).Split('\n').Select(l => l.TrimEnd('\r')).ToArray();
        if (lines.Length > 0 && lines[^1].Length == 0)
            lines = lines[..^1];
        if (start < 1)
            throw new ArgumentException("The first line is 1.");
        int last = end is { } e ? Math.Min(e, lines.Length) : lines.Length;
        if (end is < 1 || (end is { } x && x < start))
            throw new ArgumentException("The last line must be at least the first.");
        if (start > lines.Length)
            return $"{Relative(project, file)} has {lines.Length} line(s); nothing from line {start}.";

        int width = last.ToString().Length;
        var text = new System.Text.StringBuilder();
        text.Append(Relative(project, file)).Append(" (lines ").Append(start).Append('-').Append(last).Append(" of ").Append(lines.Length).Append(")\n");
        for (int i = start; i <= last; i++)
            text.Append(i.ToString().PadLeft(width)).Append("  ").Append(lines[i - 1]).Append('\n');
        return text.ToString();
    }

    /// <summary>The script file called <paramref name="name"/> (with or without its extension), or null.</summary>
    public static string? Find(Project project, string name) =>
        ScriptCompiler.ScriptFiles(project).FirstOrDefault(f =>
            string.Equals(Path.GetFileNameWithoutExtension(f), Path.GetFileNameWithoutExtension(name), StringComparison.OrdinalIgnoreCase) &&
            (Path.GetExtension(name).Length == 0 || string.Equals(Path.GetFileName(f), name, StringComparison.OrdinalIgnoreCase)));

    private static string Relative(Project project, string file) => Path.GetRelativePath(project.RootPath, file).Replace('\\', '/');
}
