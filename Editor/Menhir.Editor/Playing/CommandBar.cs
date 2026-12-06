using Menhir.Editor.Build;
using Menhir.Editor.Logging;
using Menhir.Editor.Mcp;
using Menhir.Editor.Runtime;
using Menhir.Editor.Serialization;

namespace Menhir.Editor.Playing;

/// <summary>
/// The command bar (Console panel): runs a C snippet at once, see <see cref="CommandRunner"/>. The text and the result
/// are kept here for the panel to show; the MCP tool run_script_in_command_bar fills the bar and runs it too.
/// </summary>
public sealed class CommandBar
{
    private readonly EditorContext _context;
    private readonly UiDispatcher _ui;

    public CommandBar(EditorContext context, UiDispatcher ui)
    {
        _context = context;
        _ui = ui;
    }

    /// <summary>What the bar holds.</summary>
    public string Text { get; set; } = "";

    public bool IsRunning { get; private set; }

    /// <summary>Compiles and runs <paramref name="snippet"/> (from any thread); the text it logged, or why it did not run.</summary>
    public async Task<(bool Success, string Output)> RunAsync(string snippet)
    {
        if (string.IsNullOrWhiteSpace(snippet))
            return (false, "Nothing to run.");
        if (IsRunning)
            return (false, "A command is already running.");
        IsRunning = true;
        try
        {
            Text = snippet;
            Log.Info("> " + FirstLine(snippet));

            // What reads the editor happens on the UI thread, the compiler runs in the background.
            (Projects.Project project, string engine, List<BuildScene> scenes, int first)? prepared = await _ui.Run(Prepare);
            if (prepared is not { } p)
                return (false, "Open a project first (and keep the engine folder next to the editor).");

            Scripting.ScriptCompileResult compiled = await Task.Run(() => CommandRunner.Compile(p.project, p.engine, snippet));
            if (!compiled.Success)
            {
                string errors = string.Join("\n", compiled.Errors.Select(e => e.ToString()));
                Log.Error("Command failed to compile:\n" + errors);
                return (false, "Compile errors:\n" + errors);
            }

            List<(LogLevel Level, string Message)> output =
                await _ui.Run(() => CommandRunner.Execute(p.project, compiled, p.scenes, p.first));
            foreach ((LogLevel level, string message) in output)
            {
                if (level == LogLevel.Error)
                    Log.Error(message);
                else if (level == LogLevel.Warning)
                    Log.Warning(message);
                else
                    Log.Info(message);
            }
            return (true, output.Count == 0 ? "Ran (it logged nothing)." :
                string.Join("\n", output.Select(o => (o.Level == LogLevel.Info ? "" : o.Level.ToString().ToLowerInvariant() + ": ") + o.Message)));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or SceneFormatException or DllNotFoundException
                                      or BadImageFormatException or InvalidDataException)
        {
            Log.Error("Command failed: " + e.Message);
            return (false, "Failed: " + e.Message);
        }
        finally
        {
            IsRunning = false;
        }
    }

    private (Projects.Project, string, List<BuildScene>, int)? Prepare()
    {
        if (_context.Project is not { } project || PlayerBuilder.FindEngineDirectory(AppContext.BaseDirectory) is not { } engine)
            return null;
        _context.RefreshAssets();
        var warnings = new List<string>();
        List<BuildScene> scenes = GameBuild.LoadPlayScenes(project, _context.ActiveScenePath, _context.ActiveScene.Name,
            SceneSerializer.Serialize(_context.ActiveScene), warnings, out int first);
        return (project, engine, scenes, first);
    }

    private static string FirstLine(string text)
    {
        string line = text.Trim().Split('\n')[0].TrimEnd('\r');
        return line.Length > 100 ? line[..100] + "…" : line;
    }
}
