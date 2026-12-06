using Menhir.Editor.Build;
using Menhir.Editor.Input;
using Menhir.Editor.Logging;
using Menhir.Editor.Projects;
using Menhir.Editor.Scenes;
using Menhir.Editor.Scripting;

namespace Menhir.Editor.Runtime;

/// <summary>
/// The command bar: a C snippet (statements, with the whole script API: MH_LOG, MH_SCENE, MH_MOVE...) runs once, at
/// once. It is the body of the Start callback of a script named CommandBar, compiled with the project's scripts and
/// run by a throwaway <see cref="PlaySession"/> on a copy of the open scene: what it logs comes back, but what it
/// changes in the scene is not kept (the editor's own scene is not reachable from native scripts).
/// </summary>
public static class CommandRunner
{
    public const string ScriptName = "CommandBar";

    /// <summary>The script's source: the snippet starts on the first line, so compiler messages keep its line numbers.</summary>
    public static string Wrap(string snippet) => "MH_START() { " + snippet + "\n}\n";

    /// <summary>Compiles the snippet with the project's scripts into lib/compiled_scripts/CommandBar.</summary>
    public static ScriptCompileResult Compile(Project project, string engineDirectory, string snippet)
    {
        string directory = Path.Combine(project.LibDirectory, "command_bar");
        Directory.CreateDirectory(directory);
        string file = Path.Combine(directory, ScriptName + ".c");
        File.WriteAllText(file, Wrap(snippet));
        string library = Path.Combine(project.CompiledScriptsDirectory, ScriptName + ScriptCompiler.LibraryExtension);
        return ScriptCompiler.CompileLibrary(project, engineDirectory, library, extraScripts: [file]);
    }

    /// <summary>Runs the compiled snippet (call on the thread that runs Play mode). Returns what the scripts logged.</summary>
    /// <param name="scenes">The play scenes (they are changed: the snippet's object is added).</param>
    public static List<(LogLevel Level, string Message)> Execute(Project project, ScriptCompileResult compiled,
        IReadOnlyList<BuildScene> scenes, int firstScene)
    {
        var output = new List<(LogLevel, string)>();
        Entity runner = scenes[firstScene].Scene.CreateEntity(ScriptName);
        runner.Components.Add(new ScriptComponent { ScriptName = ScriptName });

        using ScriptLibrary library = ScriptLibrary.Load(compiled.LibraryPath!);
        using (var session = new PlaySession(scenes, firstScene, project.Settings.Input, library,
                   (level, message) => output.Add((level, message)), project.Assets.AssetsDirectory))
        {
            // Awake and Start on the first frame, then one more for anything it asked for.
            var frame = new InputFrame();
            session.Update(frame, PlaySession.FixedDeltaTime);
            session.Update(frame, PlaySession.FixedDeltaTime);
        }
        return output;
    }
}
