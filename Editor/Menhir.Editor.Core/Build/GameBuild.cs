using Menhir.Editor.Assets;
using Menhir.Editor.Assets.Importers;
using Menhir.Editor.Projects;
using Menhir.Editor.Rendering;
using Menhir.Editor.Scenes;
using Menhir.Editor.Scripting;
using Menhir.Editor.Serialization;

namespace Menhir.Editor.Build;

/// <summary>What File > Build made: the folder, the executable and what was left out.</summary>
public sealed record GameBuildResult(string Directory, string Executable, IReadOnlyList<string> Warnings);

/// <summary>
/// File > Build: writes Build/&lt;Name&gt;/ in the project with the game's main.c (standalone, see
/// <see cref="PlayerSource"/>), its GameData.binchunk (see <see cref="GameDataExporter"/>), and the
/// executable compiled from them and the project's scripts (its .c files).
/// </summary>
public static class GameBuild
{
    public const string DataFileName = "GameData.binchunk";

    /// <summary>lib/glfw: GLFW compiled once for the project (when it opens, see ProjectSetup), then reused by every build.</summary>
    public static string GlfwDirectory(Project project) => Path.Combine(project.LibDirectory, "glfw");

    /// <param name="engineDirectory">The repository's Engine/ folder.</param>
    /// <param name="openScenePath">Asset path of the scene open in the editor, or null when it has no file yet.</param>
    /// <param name="openSceneJson">That scene as the editor has it (with unsaved changes), serialized.</param>
    /// <param name="log">Receives a line for each step (from the calling thread).</param>
    public static GameBuildResult Run(Project project, string engineDirectory, string? openScenePath, string? openSceneJson,
        Action<string> log)
    {
        var warnings = new List<string>();
        List<BuildScene> scenes = LoadScenes(project, openScenePath, openSceneJson, warnings);
        if (scenes.Count == 0)
            throw new BuildException("The project has no scene to build. Save the scene first (File > Save Scene As).");

        string name = SafeName(project.Name);
        string directory = Path.Combine(project.BuildDirectory, name);
        Directory.CreateDirectory(directory);
        bool libraries = project.Settings.Build.Layout == BuildLayout.SeparateLibraries;
        RemoveOtherLayout(directory, libraries);

        log($"Exporting {scenes.Count} scene(s) to {DataFileName} (shaders are compiled with it)");
        byte[] data = GameDataExporter.Export(project.Name, scenes, project.Settings.Rendering, project.Settings.Build,
            guid => LoadTexture(project, guid), guid => LoadModel(project, guid), warnings, project.Settings.Input,
            project.Settings.Pipeline, guid => LoadShader(project, guid));
        File.WriteAllBytes(Path.Combine(directory, DataFileName), data);

        log("Writing main.c");
        // With separate libraries the game's folder is what ships: main.c stays in the cache.
        string mainC = libraries ? Path.Combine(project.CacheDirectory, "Player", "main.c") : Path.Combine(directory, "main.c");
        Directory.CreateDirectory(Path.GetDirectoryName(mainC)!);
        File.WriteAllText(mainC, PlayerSource.Amalgamate(engineDirectory));
        if (libraries)
            return BuildWithLibraries(project, engineDirectory, directory, name, mainC, warnings, log);

        // The scripts are compiled with the player, with the scripting runtime (even without scripts: its
        // built-in components, Rigidbody, colliders and AudioSource, are scripts too).
        (List<string> scripts, List<Scripting.ScriptDiagnostic> prepared) =
            ScriptCompiler.PrepareSources(project, Path.Combine(project.CacheDirectory, "Player", "Generated"));
        if (prepared.Any(d => d.IsError))
            throw new BuildException("The scripts have errors:\n" + string.Join("\n", prepared.Where(d => d.IsError)));
        scripts.AddRange(ScriptCompiler.ApiSources(engineDirectory));
        CopyAudio(project, directory, log);

        string executable = Path.Combine(directory, PlayerBuilder.ExecutableName(name));
        new PlayerBuilder(engineDirectory, project.Settings.Build.Compiler)
            .Build(mainC, executable, Path.Combine(project.CacheDirectory, "Player"), log, scripts, GlfwDirectory(project));
        return new GameBuildResult(directory, executable, warnings);
    }

    /// <summary>The name of the game's scripts, the scripting runtime and miniaudio compiled into one library, next to the executable.</summary>
    public static string AssemblyFileName => "GameAssembly" + ScriptCompiler.LibraryExtension;

    /// <summary>
    /// <see cref="BuildLayout.SeparateLibraries"/>: Name/Name.exe, glfw3.dll (or libglfw3.so), GameAssembly.dll (or .so),
    /// GameData.binchunk and Assets/. The scripts are compiled into GameAssembly, which the executable loads when it starts.
    /// </summary>
    private static GameBuildResult BuildWithLibraries(Project project, string engineDirectory, string directory, string name,
        string mainC, List<string> warnings, Action<string> log)
    {
        string cache = Path.Combine(project.CacheDirectory, "Player");
        log("Compiling the scripts into " + AssemblyFileName);
        ScriptCompileResult assembly = ScriptCompiler.CompileLibrary(project, engineDirectory,
            Path.Combine(cache, "Assembly", AssemblyFileName), release: true);
        if (!assembly.Success)
            throw new BuildException("The scripts have errors:\n" + string.Join("\n", assembly.Diagnostics.Where(d => d.IsError))
                                     + (assembly.Diagnostics.Any(d => d.IsError) ? "" : assembly.Output));
        File.Copy(assembly.LibraryPath!, Path.Combine(directory, AssemblyFileName), overwrite: true);
        CopyAudio(project, directory, log);

        string executable = Path.Combine(directory, PlayerBuilder.ExecutableName(name));
        new PlayerBuilder(engineDirectory, project.Settings.Build.Compiler)
            .BuildWithLibraries(mainC, executable, cache, log, GlfwDirectory(project));
        return new GameBuildResult(directory, executable, warnings);
    }

    /// <summary>
    /// Leaves out of the build's folder what the other layout wrote there, so a game never mixes the two: the libraries
    /// when the game is one file, main.c when it is not.
    /// </summary>
    private static void RemoveOtherLayout(string directory, bool libraries)
    {
        string[] stale = libraries
            ? ["main.c"]
            : [AssemblyFileName, "glfw3.dll", "libglfw3.so", "libglfw3.dylib"];
        foreach (string file in stale)
        {
            string path = Path.Combine(directory, file);
            if (File.Exists(path))
                File.Delete(path);
        }
    }

    /// <summary>The audio files ScriptCompiler's runtime plays (mh_asset_path), copied into the build's Assets/.</summary>
    public static readonly string[] AudioExtensions = [".wav", ".mp3", ".flac"];

    private static void CopyAudio(Project project, string directory, Action<string> log)
    {
        string assets = project.Assets.AssetsDirectory, target = Path.Combine(directory, "Assets");
        if (Directory.Exists(target))
            Directory.Delete(target, recursive: true);
        if (!Directory.Exists(assets))
            return;
        List<string> files = Directory.EnumerateFiles(assets, "*", SearchOption.AllDirectories)
            .Where(f => AudioExtensions.Contains(Path.GetExtension(f).ToLowerInvariant())).ToList();
        if (files.Count == 0)
            return;
        log($"Copying {files.Count} sound file(s)");
        foreach (string file in files)
        {
            string copy = Path.Combine(target, Path.GetRelativePath(assets, file));
            Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
            File.Copy(file, copy, overwrite: true);
        }
    }

    /// <summary>
    /// The build settings' scenes, or every scene of the asset database (refreshed by the caller) with
    /// the open one first.
    /// </summary>
    public static List<BuildScene> LoadScenes(Project project, string? openScenePath, string? openSceneJson, List<string> warnings) =>
        LoadScenes(project, openScenePath, openSceneJson, warnings, out _);

    /// <summary>
    /// The scenes of Play mode: the build's scenes, starting with the open one (added at the end
    /// when the build settings leave it out, or when it was never saved), like Unity's Play button.
    /// </summary>
    public static List<BuildScene> LoadPlayScenes(Project project, string? openScenePath, string openSceneName,
        string openSceneJson, List<string> warnings, out int firstScene)
    {
        List<BuildScene> scenes = LoadScenes(project, openScenePath, openSceneJson, warnings, out List<string?> paths);
        firstScene = openScenePath == null ? -1 : paths.IndexOf(openScenePath);
        if (firstScene < 0)
        {
            var sceneWarnings = new List<string>();
            scenes.Add(new BuildScene(openSceneName, SceneSerializer.Deserialize(openSceneJson, sceneWarnings)));
            firstScene = scenes.Count - 1;
        }
        return scenes;
    }

    private static List<BuildScene> LoadScenes(Project project, string? openScenePath, string? openSceneJson, List<string> warnings,
        out List<string?> loadedPaths)
    {
        loadedPaths = new List<string?>();
        List<string> paths = project.Settings.Build.Scenes.Count > 0
            ? project.Settings.Build.Scenes.ToList()
            : project.Assets.GetAllEntries()
                .Where(e => !e.IsFolder && e.Meta.Importer == AssetImporters.Scene)
                .Select(e => e.Path)
                .OrderBy(p => p != openScenePath)
                .ThenBy(p => p, StringComparer.OrdinalIgnoreCase)
                .ToList();

        var scenes = new List<BuildScene>();
        foreach (string path in paths.Distinct())
        {
            string json;
            if (path == openScenePath && openSceneJson != null)
                json = openSceneJson;
            else if (File.Exists(project.Assets.ToAbsolutePath(path)))
                json = File.ReadAllText(project.Assets.ToAbsolutePath(path));
            else
            {
                warnings.Add($"The build settings list {path}, which does not exist; it is left out.");
                continue;
            }

            var sceneWarnings = new List<string>();
            Scene scene;
            try
            {
                scene = SceneSerializer.Deserialize(json, sceneWarnings);
            }
            catch (SceneFormatException e)
            {
                warnings.Add($"{path} cannot be read ({e.Message}); it is left out.");
                continue;
            }
            warnings.AddRange(sceneWarnings.Select(w => $"{path}: {w}"));
            scenes.Add(new BuildScene(Path.GetFileNameWithoutExtension(path), scene));
            loadedPaths.Add(path);
        }
        return scenes;
    }

    private static ImageData? LoadTexture(Project project, Guid guid)
    {
        if (project.Assets.FindByGuid(guid) is not { IsFolder: false } entry)
            return null;
        try
        {
            return PngDecoder.Decode(File.ReadAllBytes(project.Assets.ToAbsolutePath(entry.Path)));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException)
        {
            return null;
        }
    }

    private static (string FileName, string Source)? LoadShader(Project project, Guid guid)
    {
        if (project.Assets.FindByGuid(guid) is not { IsFolder: false } entry)
            return null;
        try
        {
            return (entry.Path, File.ReadAllText(project.Assets.ToAbsolutePath(entry.Path)));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static MeshData LoadModel(Project project, Guid guid)
    {
        if (project.Assets.FindByGuid(guid) is not { IsFolder: false } entry)
            throw new IOException("the asset does not exist");
        return ModelImporter.Import(project.Assets.ToAbsolutePath(entry.Path));
    }

    /// <summary>The project name as a file name: letters, digits, '-' and '_' (others become '_').</summary>
    public static string SafeName(string name)
    {
        string safe = new(name.Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' ? c : '_').ToArray());
        return safe.Trim('_').Length == 0 ? "Game" : safe;
    }
}
