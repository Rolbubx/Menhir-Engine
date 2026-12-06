namespace Menhir.Editor.Shading;

/// <summary>
/// The project's shader assets, parsed on first use and again when their file changes.
/// A shader that does not parse is remembered with its error, so it is reported once, not every frame.
/// </summary>
public sealed class ShaderCatalog(Func<Guid, string?> resolveAssetPath)
{
    private sealed record Entry(DateTime Modified, ShaderDefinition? Definition, string? Error);

    private readonly Dictionary<Guid, Entry> _entries = new();

    /// <summary>The shader, or null with the reason (a missing file, or the compile error).</summary>
    /// <param name="isNewError">True when the error is new since the last call, so it is worth logging.</param>
    public ShaderDefinition? Get(Guid guid, out string? error, out bool isNewError)
    {
        string? path = resolveAssetPath(guid);
        DateTime modified = path != null && File.Exists(path) ? File.GetLastWriteTimeUtc(path) : DateTime.MinValue;
        isNewError = false;
        if (_entries.TryGetValue(guid, out Entry? entry) && entry.Modified == modified)
        {
            error = entry.Error;
            return entry.Definition;
        }

        ShaderDefinition? definition = null;
        error = null;
        if (path == null || modified == DateTime.MinValue)
            error = "the shader file is missing";
        else
        {
            try
            {
                definition = ShaderCompiler.Parse(File.ReadAllText(path), path);
            }
            catch (ShaderCompileException e)
            {
                error = $"{Path.GetFileName(path)}: {e.Message}";
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                error = $"{Path.GetFileName(path)}: {e.Message}";
            }
        }
        _entries[guid] = new Entry(modified, definition, error);
        isNewError = error != null;
        return definition;
    }
}
