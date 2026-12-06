using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Menhir.Editor.Projects;

namespace Menhir.Editor.Scripting;

/// <summary>A compiler message about a script.</summary>
public sealed record ScriptDiagnostic(string File, int Line, int Column, string Message, bool IsError)
{
    public override string ToString() =>
        File.Length > 0 ? $"{File}:{Line}:{Column}: {(IsError ? "error" : "warning")}: {Message}" : Message;
}

public sealed record ScriptCompileResult(bool Success, string? LibraryPath, IReadOnlyList<ScriptDiagnostic> Diagnostics, string Output)
{
    public IEnumerable<ScriptDiagnostic> Errors => Diagnostics.Where(d => d.IsError);
}

/// <summary>
/// The project's scripts are its .c files in Assets/ (see Docs/Scripting.md). For Play mode they are
/// compiled, with the API's menhir_script.c, into a shared library the editor loads (see
/// <see cref="ScriptLibrary"/>), with the compiler of Project Settings → Build; the built game compiles
/// the same files with the player.
/// </summary>
public static partial class ScriptCompiler
{
    public static IEnumerable<string> ScriptFiles(Project project) =>
        Files(project, "*.c").Concat(Files(project, "*.cpp")).Order(StringComparer.Ordinal);

    /// <summary>The runtime's components, which are script types too (menhir_physics.c, menhir_audio.c).</summary>
    public static readonly IReadOnlySet<string> BuiltInComponents =
        new HashSet<string>(StringComparer.Ordinal) { "AudioSource", "BoxCollider", "Rigidbody", "SphereCollider" };

    /// <summary>Physics or Audio for a built-in component, null for a script.</summary>
    public static string? BuiltInCategory(string name) => name switch
    {
        "BoxCollider" or "SphereCollider" or "Rigidbody" => "Physics",
        "AudioSource" => "Audio",
        _ => null,
    };

    public static bool HasScripts(Project project) => ScriptFiles(project).Any();

    /// <summary>The newest write time of the scripts and their headers (to know when to compile again).</summary>
    public static DateTime LastChange(Project project) =>
        Files(project, "*.c").Concat(Files(project, "*.h")).Concat(Files(project, "*.cpp")).Concat(Files(project, "*.hpp"))
            .Select(File.GetLastWriteTimeUtc)
            .DefaultIfEmpty(DateTime.MinValue).Max();

    /// <summary>
    /// Engine/Scripting/src's runtime, compiled with the scripts: menhir_script.c (registry, math, log),
    /// menhir_runtime.c (objects, tweens, timers, coroutines), menhir_physics.c and menhir_audio.c (whose
    /// miniaudio is a separate object, see <see cref="Build.PlayerBuilder.MiniaudioObject"/>).
    /// </summary>
    public static IReadOnlyList<string> ApiSources(string engineDirectory) =>
        new[] { "menhir_script.c", "menhir_runtime.c", "menhir_physics.c", "menhir_audio.c" }
            .Select(f => Path.Combine(engineDirectory, "Scripting", "src", f)).ToList();

    /// <summary>
    /// The files to compile for the project's scripts: those in the simple syntax as their generated copies
    /// (see <see cref="ScriptTransform"/>, written to <paramref name="generatedDirectory"/>), the others as
    /// they are. Errors in the simple syntax are in the diagnostics.
    /// </summary>
    public static (List<string> Files, List<ScriptDiagnostic> Diagnostics) PrepareSources(Project project, string generatedDirectory,
        IEnumerable<string>? extraScripts = null)
    {
        var files = new List<string>();
        var diagnostics = new List<ScriptDiagnostic>();
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string file in ScriptFiles(project).Concat(extraScripts ?? []))
        {
            string display = Path.GetRelativePath(project.RootPath, file).Replace('\\', '/');
            string source = File.ReadAllText(file);
            if (Build.PlayerBuilder.IsCpp(file))
            {
                // C++: each class deriving from MenhirEngine is a script.
                IReadOnlyList<string> classes = CppScriptTransform.ScriptClasses(source);
                if (classes.Count == 0)
                {
                    files.Add(file);
                    continue;
                }
                bool clash = false;
                foreach (string c in classes)
                {
                    if (names.TryGetValue(c, out string? taken))
                    {
                        diagnostics.Add(new ScriptDiagnostic(display, 1, 1, $"Two scripts are named {c} (the other one is in {taken}): rename one.", true));
                        clash = true;
                    }
                    names[c] = display;
                }
                ScriptTransformResult cpp = CppScriptTransform.Transform(source, Path.GetFullPath(file), display);
                diagnostics.AddRange(cpp.Diagnostics);
                if (clash || cpp.Generated is not { } code)
                    continue;
                Directory.CreateDirectory(generatedDirectory);
                string generatedCpp = Path.Combine(generatedDirectory, Path.GetFileNameWithoutExtension(file) + ".gen.cpp");
                if (!File.Exists(generatedCpp) || File.ReadAllText(generatedCpp) != code)
                    File.WriteAllText(generatedCpp, code);
                files.Add(generatedCpp);
                continue;
            }
            if (!ScriptTransform.IsSimple(source))
            {
                files.Add(file);
                continue;
            }
            string name = Path.GetFileNameWithoutExtension(file);
            if (names.TryGetValue(name, out string? other))
            {
                diagnostics.Add(new ScriptDiagnostic(display, 1, 1, $"Two scripts are named {name} (the other one is {other}): rename one of the files.", true));
                continue;
            }
            names[name] = display;
            ScriptTransformResult result = ScriptTransform.Transform(source, Path.GetFullPath(file), display);
            diagnostics.AddRange(result.Diagnostics);
            if (result.Generated is not { } generated)
                continue;
            Directory.CreateDirectory(generatedDirectory);
            string target = Path.Combine(generatedDirectory, name + ".c");
            if (!File.Exists(target) || File.ReadAllText(target) != generated)
                File.WriteAllText(target, generated);
            files.Add(target);
        }
        return (files, diagnostics);
    }

    /// <summary>Engine/Scripting/include: menhir.h and menhir_abi.h.</summary>
    public static string ApiInclude(string engineDirectory) => Path.Combine(engineDirectory, "Scripting", "include");

    public static string LibraryExtension =>
        RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? ".dll" :
        RuntimeInformation.IsOSPlatform(OSPlatform.OSX) ? ".dylib" : ".so";

    private static IEnumerable<string> Files(Project project, string pattern) =>
        Directory.Exists(project.Assets.AssetsDirectory)
            ? Directory.EnumerateFiles(project.Assets.AssetsDirectory, pattern, SearchOption.AllDirectories)
                .Where(f => !Path.GetFileName(f).StartsWith('.'))
                .Order(StringComparer.Ordinal)
            : [];

    /// <summary>
    /// Compiles the scripts into <paramref name="library"/> (a shared library), with the runtime and its
    /// built-in components (Rigidbody, colliders, AudioSource), which a project without scripts uses too.
    /// </summary>
    /// <param name="engineDirectory">The repository's Engine/ folder.</param>
    /// <param name="noAudio">Without miniaudio (sounds do nothing), for tests.</param>
    /// <param name="release">Optimized, without debug information: the game's GameAssembly, not Play mode's library.</param>
    public static ScriptCompileResult CompileLibrary(Project project, string engineDirectory, string library, bool noAudio = false,
        IEnumerable<string>? extraScripts = null, bool release = false)
    {
        string compiler = Build.Toolchain.ResolveCompiler(project.Settings.Build.Compiler);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(library))!);
        (List<string> scripts, List<ScriptDiagnostic> prepared) =
            PrepareSources(project, Path.Combine(Path.GetDirectoryName(Path.GetFullPath(library))!, "Generated"), extraScripts);
        if (prepared.Any(d => d.IsError))
            return new ScriptCompileResult(false, null, prepared, "");

        bool pic = !RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
        string? audio = null;
        if (!noAudio)
        {
            try
            {
                audio = new Build.PlayerBuilder(engineDirectory, project.Settings.Build.Compiler).MiniaudioObject(pic ? ["-O1", "-fPIC"] : ["-O1"]);
            }
            catch (Build.BuildException e)
            {
                return new ScriptCompileResult(false, null, [.. prepared, new ScriptDiagnostic("", 0, 0, e.Message, true)], "");
            }
        }
        // Every source is compiled on its own into an object kept next to the library (lib/compiled_scripts), so
        // only what changed is compiled again, also after the editor was closed. Then the objects are linked.
        string cxx = Build.Toolchain.CxxCompiler(compiler);
        string directory = Path.GetDirectoryName(Path.GetFullPath(library))!;
        string headers = HeadersKey(project, engineDirectory);
        var objects = new List<string>();
        var diagnostics = new List<ScriptDiagnostic>(prepared);
        string output = "";
        bool failed = false;

        string[] optimization = release ? ["-O2"] : ["-O1", "-g"];
        List<string> sources = [.. scripts, .. ApiSources(engineDirectory)];
        foreach (string source in sources)
        {
            bool cpp = Build.PlayerBuilder.IsCpp(source);
            List<string> flags = cpp
                ? new List<string>(Build.PlayerBuilder.CppScriptFlags(engineDirectory)) { .. optimization, "-DMH_BUILD_LIBRARY" }
                : ["-std=gnu11", "-Wall", "-ffp-contract=off", .. optimization, "-DMH_BUILD_LIBRARY", .. Build.PlayerBuilder.ScriptFlags(engineDirectory)];
            if (pic)
                flags.Add("-fPIC");
            if (audio == null)
                flags.Add("-DMENHIR_NO_AUDIO");
            (string? obj, string compileOutput, string? startError) = CompileObject(cpp ? cxx : compiler, flags, source, directory, headers);
            if (startError != null)
                return new ScriptCompileResult(false, null, [.. diagnostics, new ScriptDiagnostic("", 0, 0, startError, true)], "");
            output += compileOutput;
            if (obj == null)
                failed = true;
            else
                objects.Add(obj);
        }
        diagnostics.AddRange(ParseDiagnostics(output, project.RootPath));
        if (failed)
        {
            if (!diagnostics.Any(d => d.IsError))
                diagnostics.Add(new ScriptDiagnostic("", 0, 0, "The scripts could not be compiled:\n" + output.Trim(), true));
            return new ScriptCompileResult(false, null, diagnostics, output);
        }
        bool withCpp = scripts.Any(Build.PlayerBuilder.IsCpp);
        RemoveStaleObjects(directory, objects);

        var arguments = new List<string> { "-shared" };
        arguments.AddRange(objects);
        if (audio != null)
            arguments.Add(audio);
        arguments.AddRange(["-o", library, "-lm"]);
        if (pic)
            arguments.AddRange(["-lpthread", "-ldl"]);
        if (withCpp)
            arguments.AddRange(Build.PlayerBuilder.CxxLinkFlags);

        // Nothing new to link: the library from last time is still the one.
        string tool = withCpp ? cxx : compiler;
        string linkKey = Hash(tool + "\n" + string.Join('\n', arguments));
        string linkKeyFile = library + ".key";
        if (File.Exists(library) && File.Exists(linkKeyFile) && File.ReadAllText(linkKeyFile) == linkKey)
            return new ScriptCompileResult(true, library, diagnostics, output);

        (int exitCode, string linkOutput, string? linkError) = RunCompiler(tool, arguments);
        if (linkError != null)
            return new ScriptCompileResult(false, null, [.. diagnostics, new ScriptDiagnostic("", 0, 0, linkError, true)], "");
        output += linkOutput;

        bool success = exitCode == 0 && File.Exists(library);
        diagnostics.AddRange(ParseDiagnostics(linkOutput, project.RootPath));
        if (!success && !diagnostics.Any(d => d.IsError))
            diagnostics.Add(new ScriptDiagnostic("", 0, 0, "The scripts could not be compiled:\n" + output.Trim(), true));
        if (success)
            File.WriteAllText(linkKeyFile, linkKey);
        else
            File.Delete(linkKeyFile);
        return new ScriptCompileResult(success, success ? library : null, diagnostics, output);
    }

    /// <summary>
    /// One source compiled into <paramref name="directory"/>, as name.key.o: reused when the compiler, the flags,
    /// the source and the headers are the same as when it was built (its warnings are kept in name.key.o.log and
    /// shown again). The object, or null when it does not compile (the output says why), or why the compiler did not start.
    /// </summary>
    private static (string? Object, string Output, string? StartError) CompileObject(string tool, List<string> flags,
        string source, string directory, string headersKey)
    {
        Directory.CreateDirectory(directory);
        string key = Hash(tool + "\n" + string.Join('\n', flags) + "\n" + headersKey + "\n" + File.ReadAllText(source))[..16];
        string name = Path.GetFileNameWithoutExtension(source).Replace(".gen", "") + "-" + Hash(Path.GetFullPath(source))[..6];
        string obj = Path.Combine(directory, $"{name}.{key}.o");
        string log = obj + ".log";
        if (File.Exists(obj))
            return (obj, File.Exists(log) ? File.ReadAllText(log) : "", null);

        foreach (string old in Directory.EnumerateFiles(directory, name + ".*.o*"))
            File.Delete(old);
        string partial = Path.Combine(directory, $"{name}.{key}.tmp.o");
        (int exit, string output, string? startError) = RunCompiler(tool, [.. flags, "-c", source, "-o", partial]);
        if (startError != null)
            return (null, "", startError);
        if (exit != 0 || !File.Exists(partial))
        {
            File.Delete(partial);
            return (null, output, null);
        }
        File.Move(partial, obj, overwrite: true);
        if (output.Length > 0)
            File.WriteAllText(log, output);
        return (obj, output, null);
    }

    /// <summary>The objects of scripts that were changed or deleted: only the ones in use are kept.</summary>
    private static void RemoveStaleObjects(string directory, IReadOnlyCollection<string> used)
    {
        var keep = new HashSet<string>(used.SelectMany(o => new[] { Path.GetFullPath(o), Path.GetFullPath(o + ".log") }));
        foreach (string file in Directory.EnumerateFiles(directory))
        {
            if (!StaleObjectName().IsMatch(Path.GetFileName(file)) || keep.Contains(Path.GetFullPath(file)))
                continue;
            try { File.Delete(file); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    [GeneratedRegex(@"^.+\.[0-9a-f]{16}\.o(\.log)?$")]
    private static partial Regex StaleObjectName();

    /// <summary>The project's headers and the API's: a script's object is out of date when one of them changes.</summary>
    private static string HeadersKey(Project project, string engineDirectory)
    {
        IEnumerable<string> engine = new[] { Path.Combine(engineDirectory, "Scripting", "include"), Path.Combine(engineDirectory, "Scripting", "src") }
            .Where(Directory.Exists)
            .SelectMany(d => Directory.EnumerateFiles(d, "*.h*"));
        var text = new System.Text.StringBuilder();
        foreach (string header in Files(project, "*.h").Concat(Files(project, "*.hpp")).Concat(engine).Order(StringComparer.Ordinal))
            text.Append(header).Append('\n').Append(File.ReadAllText(header)).Append('\n');
        return Hash(text.ToString());
    }

    private static string Hash(string text) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    /// <summary>Runs the compiler: its exit code and output, or why it did not start.</summary>
    private static (int ExitCode, string Output, string? StartError) RunCompiler(string compiler, List<string> arguments)
    {
        var start = new ProcessStartInfo(compiler) { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string argument in arguments)
            start.ArgumentList.Add(argument);
        Build.PlayerBuilder.PutToolFolderOnPath(start);
        try
        {
            using Process process = Process.Start(start) ?? throw new IOException($"{compiler} did not start.");
            Task<string> errors = process.StandardError.ReadToEndAsync();
            string output = process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            return (process.ExitCode, output + errors.Result, null);
        }
        catch (System.ComponentModel.Win32Exception e)
        {
            return (-1, "", $"Could not start the compiler '{compiler}' ({e.Message}). Install GCC or Clang (with g++ or clang++ " +
                            "for C++ scripts), or set the compiler in Project Settings → Build.");
        }
    }

    // GCC and Clang: "path/file.c:12:5: error: message" (Windows paths have a drive letter).
    [GeneratedRegex(@"^(?<file>(?:[A-Za-z]:)?[^:]+):(?<line>\d+):(?<column>\d+): (?<kind>fatal error|error|warning): (?<message>.*)$")]
    private static partial Regex DiagnosticLine();

    private static List<ScriptDiagnostic> ParseDiagnostics(string output, string projectRoot)
    {
        var result = new List<ScriptDiagnostic>();
        foreach (string raw in output.Split('\n'))
        {
            Match m = DiagnosticLine().Match(raw.TrimEnd('\r'));
            if (!m.Success)
                continue;
            string file = m.Groups["file"].Value;
            // Relative to the project, like the rest of the editor ("Assets/Scripts/Player.c").
            string full = Path.GetFullPath(file);
            if (full.StartsWith(Path.GetFullPath(projectRoot), StringComparison.Ordinal))
                file = Path.GetRelativePath(projectRoot, full).Replace('\\', '/');
            var diagnostic = new ScriptDiagnostic(file, int.Parse(m.Groups["line"].Value), int.Parse(m.Groups["column"].Value),
                m.Groups["message"].Value, m.Groups["kind"].Value != "warning");
            if (!result.Contains(diagnostic))
                result.Add(diagnostic);
        }
        return result;
    }
}
