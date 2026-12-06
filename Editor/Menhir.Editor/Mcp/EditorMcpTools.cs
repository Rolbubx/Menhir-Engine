using System.Text.Json.Nodes;
using Menhir.Editor.Building;
using Menhir.Editor.Mcp;
using Menhir.Editor.Playing;
using Menhir.Editor.Scripting;

namespace Menhir.Editor.Mcp;

/// <summary>
/// The tools an AI client has on the open editor (see Docs/Mcp.md): create_script, read_script, compile, play_mode,
/// screenshot, build and run_script_in_command_bar. Whatever touches the editor goes through the <see cref="UiDispatcher"/>.
/// </summary>
public sealed class EditorMcpTools
{
    private static readonly TimeSpan CompileTimeout = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan BuildTimeout = TimeSpan.FromMinutes(10);

    private readonly EditorContext _context;
    private readonly ScriptManager _scripts;
    private readonly PlayMode _play;
    private readonly BuildRunner _build;
    private readonly CommandBar _commandBar;
    private readonly UiDispatcher _ui;
    private readonly Func<Task<byte[]>> _screenshot;

    public EditorMcpTools(EditorContext context, ScriptManager scripts, PlayMode play, BuildRunner build, CommandBar commandBar,
        UiDispatcher ui, Func<Task<byte[]>> screenshot)
    {
        _context = context;
        _scripts = scripts;
        _play = play;
        _build = build;
        _commandBar = commandBar;
        _ui = ui;
        _screenshot = screenshot;
    }

    public IReadOnlyList<McpTool> All() =>
    [
        new("help",
            "Returns the documentation of the API: the script API (C simple syntax, classic API, C++ classes), input, and these " +
            "tools, plus the scene components with every property (Camera, Light, MeshRenderer...) and the post-processing effects. " +
            "Call it first when you do not know how to write a script. topic narrows it to one of: all (default), " +
            "scripting, input, mcp, components, postprocessing.",
            Schema(("topic", "string", "'all' (default), 'scripting', 'input', 'mcp', 'components' or 'postprocessing'.", false)),
            Help),
        new("create_script",
            "Creates a script file in the open project (Assets/Scripts/<name>.c or .cpp). C scripts use the simple syntax " +
            "(MH_VARS, MH_START() { } ... see Docs/Scripting.md), C++ scripts are a class deriving from MenhirEngine. " +
            "Does not compile: call compile after.",
            Schema(("name", "string", "Script name: letters, digits and _, not starting with a digit.", true),
                   ("type", "string", "'c' or 'cpp'.", true),
                   ("content", "string", "The whole source of the script.", true),
                   ("overwrite", "boolean", "Replace a script that already has this name (default false).", false)),
            CreateScript),
        new("read_script",
            "Reads lines of a script of the project, numbered. start is the first line (1 by default); end is the last line, " +
            "or 'MAX' (the default) for every line up to the end.",
            Schema(("name", "string", "Script name, with or without .c/.cpp.", true),
                   ("start", "integer", "First line, from 1.", false),
                   ("end", "string", "Last line, or 'MAX'.", false)),
            ReadScript),
        new("compile",
            "Compiles the project's scripts now (the same compilation Play mode uses) and returns whether it worked, with the " +
            "compiler's errors and warnings (file:line:column).",
            Schema(), Compile),
        new("run_script_in_command_bar",
            "Types C statements into the editor's command bar and runs them at once: the code is the body of a script's Start " +
            "callback, so the whole script API works (MH_LOG(\"x=%d\", 1); MH_SCENE.Lamp...). It runs in a scratch copy of the " +
            "open scene, so what it logs comes back but changes to the scene are not kept. A crash in the code closes the editor.",
            Schema(("content", "string", "C statements.", true)), RunCommand),
        new("play_mode",
            "Starts or stops Play mode (the game running in the editor). Starting compiles the scripts first if they changed.",
            Schema(("action", "string", "'start' or 'stop'.", true)), PlayModeAction),
        new("screenshot",
            "Returns a screenshot (PNG) of the editor window as it is now: viewport, Game view, panels and Console.",
            Schema(), Screenshot),
        new("build",
            "Builds the game (File > Build): Build/<name>/ in the project with the executable. Returns once it finished.",
            Schema(), BuildGame),
    ];

    private static Task<McpToolResult> Help(JsonObject args, CancellationToken cancel)
    {
        string? topic = args["topic"] is JsonValue t && t.TryGetValue(out string? text) ? text : null;
        return Task.FromResult(McpToolResult.Text(ApiDocs.Read(topic, AppContext.BaseDirectory)));
    }

    private async Task<McpToolResult> CreateScript(JsonObject args, CancellationToken cancel)
    {
        string name = Required(args, "name"), type = Required(args, "type"), content = Required(args, "content");
        bool overwrite = args["overwrite"] is JsonValue v && v.TryGetValue(out bool b) && b;
        string path = await _ui.Run(() =>
        {
            Projects.Project project = RequireProject();
            string created = ScriptTools.Create(project, name, type, content, overwrite);
            _context.RefreshAssets();
            return created;
        });
        int lines = content.Split('\n').Length;
        return McpToolResult.Text($"Created {path} ({lines} line(s)). Call compile to build it.");
    }

    private async Task<McpToolResult> ReadScript(JsonObject args, CancellationToken cancel)
    {
        string name = Required(args, "name");
        int start = args["start"] is JsonValue s && s.TryGetValue(out int first) ? first : 1;
        int? end = null;
        if (args["end"] is JsonValue e)
        {
            if (e.TryGetValue(out int last))
                end = last;
            else if (e.TryGetValue(out string? text) && !string.Equals(text.Trim(), "MAX", StringComparison.OrdinalIgnoreCase))
                end = int.TryParse(text, out int parsed) ? parsed : throw new ArgumentException("'end' must be a line number or 'MAX'.");
        }
        return McpToolResult.Text(await _ui.Run(() => ScriptTools.Read(RequireProject(), name, start, end)));
    }

    private async Task<McpToolResult> Compile(JsonObject args, CancellationToken cancel)
    {
        await _ui.Run(RequireProject);
        // One that is running now may predate the caller's edits: wait for it, then compile.
        await WaitUntil(() => !_scripts.IsCompiling, CompileTimeout, cancel);
        int before = await _ui.Run(() =>
        {
            _scripts.CompileNow();
            return _scripts.CompletedCompiles;
        });
        await WaitUntil(() => _scripts.CompletedCompiles > before && !_scripts.IsCompiling, CompileTimeout, cancel);

        (bool errors, IReadOnlyList<ScriptDiagnostic> diagnostics) = await _ui.Run(() => (_scripts.HasErrors, _scripts.LastDiagnostics));
        string messages = string.Join("\n", diagnostics.Select(d => d.ToString()));
        if (errors)
            return McpToolResult.Error("Compilation failed.\n" + messages);
        return McpToolResult.Text("Compiled." + (messages.Length > 0 ? "\n" + messages : ""));
    }

    private async Task<McpToolResult> RunCommand(JsonObject args, CancellationToken cancel)
    {
        (bool success, string output) = await _commandBar.RunAsync(Required(args, "content"));
        return success ? McpToolResult.Text(output) : McpToolResult.Error(output);
    }

    private async Task<McpToolResult> PlayModeAction(JsonObject args, CancellationToken cancel)
    {
        string action = Required(args, "action").Trim().ToLowerInvariant();
        if (action is not ("start" or "stop"))
            throw new ArgumentException("action must be 'start' or 'stop'.");
        (bool ok, string message) = await _ui.Run(() =>
        {
            RequireProject();
            if (action == "start")
                _play.Play();
            else
                _play.Stop();
            if (_play.IsPlaying)
                return (true, "Play mode is running.");
            if (_play.IsWaitingForScripts)
                return (true, "Waiting for the scripts to compile; Play mode starts right after.");
            return action == "stop"
                ? (true, "Play mode is stopped.")
                : (false, "Play mode did not start: see the Console (a compile error, probably). Call compile.");
        });
        return ok ? McpToolResult.Text(message) : McpToolResult.Error(message);
    }

    private async Task<McpToolResult> Screenshot(JsonObject args, CancellationToken cancel)
    {
        Task<byte[]> shot = _screenshot();
        if (await Task.WhenAny(shot, Task.Delay(TimeSpan.FromSeconds(15), cancel)) != shot)
            throw new TimeoutException("The editor did not draw a frame in time (is its window minimized?).");
        return new McpToolResult([McpContent.Image(await shot, "image/png")]);
    }

    private async Task<McpToolResult> BuildGame(JsonObject args, CancellationToken cancel)
    {
        await _ui.Run(() =>
        {
            RequireProject();
            if (_build.IsBuilding)
                throw new InvalidOperationException("A build is already running.");
            _build.Start(run: false);
        });
        await WaitUntil(() => !_build.IsBuilding, BuildTimeout, cancel);
        (bool Success, string Message)? outcome = await _ui.Run(() => _build.LastOutcome);
        if (outcome is not { } o)
            return McpToolResult.Error("The build did not start: see the Console.");
        return o.Success ? McpToolResult.Text(o.Message) : McpToolResult.Error(o.Message);
    }

    private Projects.Project RequireProject() =>
        _context.Project ?? throw new InvalidOperationException("No project is open in the editor.");

    private async Task WaitUntil(Func<bool> condition, TimeSpan timeout, CancellationToken cancel)
    {
        DateTime end = DateTime.UtcNow + timeout;
        while (true)
        {
            if (await _ui.Run(condition))
                return;
            if (DateTime.UtcNow > end)
                throw new TimeoutException("Timed out waiting for the editor.");
            await Task.Delay(100, cancel);
        }
    }

    private static string Required(JsonObject args, string name) =>
        args[name] is JsonValue value && value.TryGetValue(out string? text) && text != null
            ? text
            : throw new ArgumentException($"'{name}' is required (a string).");

    private static JsonObject Schema(params (string Name, string Type, string Description, bool Required)[] properties)
    {
        var props = new JsonObject();
        var required = new JsonArray();
        foreach ((string name, string type, string description, bool isRequired) in properties)
        {
            props[name] = new JsonObject { ["type"] = type, ["description"] = description };
            if (isRequired)
                required.Add(name);
        }
        var schema = new JsonObject { ["type"] = "object", ["properties"] = props };
        if (required.Count > 0)
            schema["required"] = required;
        return schema;
    }
}
