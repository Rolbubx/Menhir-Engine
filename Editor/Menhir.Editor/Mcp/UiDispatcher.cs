using System.Collections.Concurrent;

namespace Menhir.Editor.Mcp;

/// <summary>
/// Runs work on the editor's UI thread, the only one that may touch the scene, Play mode and OpenGL: other threads
/// (the MCP server's) call <see cref="Run{T}"/> and wait for its task, and the main loop calls <see cref="Drain"/>
/// once per frame.
/// </summary>
public sealed class UiDispatcher
{
    private readonly ConcurrentQueue<Action> _work = new();

    public Task<T> Run<T>(Func<T> work)
    {
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        _work.Enqueue(() =>
        {
            try
            {
                done.SetResult(work());
            }
            catch (Exception e)
            {
                done.SetException(e);
            }
        });
        return done.Task;
    }

    public Task Run(Action work) => Run<object?>(() =>
    {
        work();
        return null;
    });

    /// <summary>Runs what was queued (call on the UI thread, once per frame).</summary>
    public void Drain()
    {
        while (_work.TryDequeue(out Action? work))
            work();
    }
}
