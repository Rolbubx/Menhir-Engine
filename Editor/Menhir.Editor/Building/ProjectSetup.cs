using Menhir.Editor.Build;
using Menhir.Editor.Logging;
using Menhir.Editor.Projects;

namespace Menhir.Editor.Building;

/// <summary>
/// What a project needs before the editor opens on it: GLFW compiled (once, then kept in lib/glfw, where the
/// game's build finds it). Runs on a background thread while the editor shows a loading bar; nothing runs
/// (and no bar shows) when everything is already there.
/// </summary>
public sealed class ProjectSetup
{
    private Task? _task;
    private volatile string _step = "";
    private volatile int _done;
    private volatile int _total = 1;

    public bool IsRunning => _task is { IsCompleted: false };

    public string ProjectName { get; private set; } = "";

    /// <summary>What is being done, e.g. "Compiling GLFW".</summary>
    public string Step => _step;

    public int Done => _done;

    public int Total => _total;

    public float Progress => Math.Clamp((float)_done / Math.Max(_total, 1), 0f, 1f);

    /// <summary>Starts the setup of <paramref name="project"/>, unless there is nothing to do.</summary>
    public void Start(Project project)
    {
        if (IsRunning)
            return;
        string? engine = PlayerBuilder.FindEngineDirectory(AppContext.BaseDirectory);
        if (engine == null)
            return;
        var builder = new PlayerBuilder(engine, project.Settings.Build.Compiler);
        string glfw = GameBuild.GlfwDirectory(project);
        if (builder.IsGlfwReady(glfw))
            return;

        ProjectName = project.Name;
        _step = "Compiling GLFW";
        _done = 0;
        _total = 1;
        _task = Task.Run(() =>
        {
            try
            {
                builder.PrepareGlfw(glfw, line => Log.Info(line), (done, total) =>
                {
                    _total = total;
                    _done = done;
                });
            }
            catch (BuildException e)
            {
                Log.Warning($"GLFW could not be compiled ({e.Message}). The editor opens anyway; File > Build tries again.");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Log.Warning($"GLFW could not be compiled: {e.Message}. The editor opens anyway; File > Build tries again.");
            }
        });
    }
}
