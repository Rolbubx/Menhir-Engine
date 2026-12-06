using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Menhir.Editor.Build;

/// <summary>A compiler run that failed, with its output.</summary>
public sealed class BuildException(string message) : Exception(message);

/// <summary>
/// Compiles the game's main.c with GCC or Clang, against GLFW (Engine/ThirdParty/glfw), which is
/// compiled once into a static library and kept in the cache folder. Linux builds use X11 (GLFW
/// loads the X11 libraries when the game starts, so only their development headers are needed to
/// build). The Windows (MinGW) and macOS settings follow GLFW's build files but are untested.
/// The game's scripts are compiled with it, with the scripting runtime (Engine/Scripting/src) and miniaudio.
/// </summary>
public sealed class PlayerBuilder
{
    /// <param name="engineDirectory">The repository's Engine/ folder.</param>
    /// <param name="compiler">A project's compiler setting; empty or null for the editor's (<see cref="Toolchain"/>).</param>
    public PlayerBuilder(string engineDirectory, string? compiler = null)
    {
        EngineDirectory = engineDirectory;
        Compiler = Toolchain.ResolveCompiler(compiler);
    }

    public string EngineDirectory { get; }
    public string Compiler { get; }

    private string GlfwDirectory => Path.Combine(EngineDirectory, "ThirdParty", "glfw");
    private string ScriptingInclude => Path.Combine(EngineDirectory, "Scripting", "include");

    // No fused multiply-adds: float results then match the editor's (and the scripts' in Play mode).
    private static readonly string[] PlayerFlags = ["-std=gnu11", "-Wall", "-ffp-contract=off"];

    /// <summary>The file name of GLFW as a shared library on this platform: glfw3.dll, libglfw3.so or libglfw3.dylib.</summary>
    public static string GlfwLibraryFileName => Platform.GlfwLibraryName;

    public static string ExecutableName(string name) =>
        RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? name + ".exe" : name;

    /// <summary>Engine/ found by walking up from <paramref name="start"/> (the editor runs from the repository), or null.</summary>
    public static string? FindEngineDirectory(string start)
    {
        for (DirectoryInfo? directory = new(start); directory != null; directory = directory.Parent)
        {
            string candidate = Path.Combine(directory.FullName, "Engine");
            if (File.Exists(Path.Combine(candidate, "Player", "src", "main.c")))
                return candidate;
        }
        return null;
    }

    /// <summary>Compiles <paramref name="mainC"/> into <paramref name="executable"/>.</summary>
    /// <param name="scripts">The game's scripts (.c files, with menhir_script.c), or null for a game without scripts.</param>
    /// <param name="log">Receives a line for each step.</param>
    /// <param name="glfwDirectory">Where GLFW is kept compiled (see <see cref="PrepareGlfw"/>); the cache directory when null.</param>
    public void Build(string mainC, string executable, string cacheDirectory, Action<string>? log = null,
        IReadOnlyList<string>? scripts = null, string? glfwDirectory = null)
    {
        List<string> glfw = GlfwLibrary(glfwDirectory ?? cacheDirectory, log, null);
        log?.Invoke(scripts == null ? $"Compiling {Path.GetFileName(mainC)}" : $"Compiling {Path.GetFileName(mainC)} and {scripts.Count} script file(s)");
        bool cpp = scripts?.Any(IsCpp) == true;
        var arguments = new List<string>(PlayerFlags) { "-O2", "-I", Path.Combine(GlfwDirectory, "include") };
        arguments.AddRange(cpp ? AsC([mainC]) : [mainC]);
        arguments.AddRange(ScriptArguments(scripts, Path.Combine(cacheDirectory, "Scripts"), audio: true, log));
        arguments.AddRange(glfw);
        arguments.AddRange(["-o", executable]);
        arguments.AddRange(Platform.LinkFlags);
        if (cpp)
            arguments.AddRange(CxxLinkFlags);
        RunTool(cpp ? CxxCompiler : Compiler, arguments);
    }

    /// <summary>
    /// The game as separate files, like a Unity build: <paramref name="executable"/> is the player without scripts,
    /// linked against GLFW as a shared library (glfw3.dll, which is copied next to it) and loading
    /// GameAssembly (<see cref="Scripting.ScriptCompiler.CompileLibrary"/>, copied by the caller) when it starts.
    /// </summary>
    /// <param name="glfwDirectory">Where GLFW is kept compiled (see <see cref="PrepareGlfw"/>); the cache directory when null.</param>
    public void BuildWithLibraries(string mainC, string executable, string cacheDirectory, Action<string>? log = null,
        string? glfwDirectory = null)
    {
        string glfw = GlfwSharedLibrary(glfwDirectory ?? cacheDirectory, log);
        string directory = Path.GetDirectoryName(Path.GetFullPath(executable))!;
        File.Copy(glfw, Path.Combine(directory, Path.GetFileName(glfw)), overwrite: true);

        log?.Invoke($"Compiling {Path.GetFileName(mainC)}");
        var arguments = new List<string>(PlayerFlags)
        {
            "-O2", "-DMENHIR_SCRIPTS", "-DMENHIR_SCRIPTS_DLL", "-I", ScriptingInclude, "-I", Path.Combine(GlfwDirectory, "include"),
        };
        arguments.AddRange(Platform.ProgramDefines);
        arguments.AddRange([mainC, glfw, "-o", executable]);
        arguments.AddRange(Platform.ProgramLinkFlags);
        RunTool(Compiler, arguments);
    }

    /// <summary>Compiles the player without OpenGL or a window (only <c>--dump</c> and <c>--simulate</c> work), for tests.</summary>
    public void BuildHeadless(string mainC, string executable, IReadOnlyList<string>? scripts = null)
    {
        bool cpp = scripts?.Any(IsCpp) == true;
        RunTool(cpp ? CxxCompiler : Compiler,
            [.. PlayerFlags, "-O1", "-DMENHIR_HEADLESS", .. cpp ? AsC([mainC]) : [mainC],
             .. ScriptArguments(scripts, executable + "-scripts", audio: false, null), "-o", executable, "-lm"]);
    }

    /// <summary>
    /// With scripts: MENHIR_SCRIPTS and the API's headers for main.c, and the scripts compiled on their own
    /// into <paramref name="objectDirectory"/>, with menhir.h included first (see <see cref="ScriptFlags"/>).
    /// </summary>
    private List<string> ScriptArguments(IReadOnlyList<string>? scripts, string objectDirectory, bool audio, Action<string>? log)
    {
        if (scripts == null)
            return [];
        Directory.CreateDirectory(objectDirectory);
        var arguments = new List<string> { "-DMENHIR_SCRIPTS", "-I", ScriptingInclude };
        for (int i = 0; i < scripts.Count; i++)
        {
            string obj = Path.Combine(objectDirectory, $"{i}-{Path.GetFileNameWithoutExtension(scripts[i])}.o");
            string[] noAudio = audio ? [] : ["-DMENHIR_NO_AUDIO"];
            if (IsCpp(scripts[i]))
                RunTool(CxxCompiler, [.. CppScriptFlags(EngineDirectory), "-O2", .. noAudio, "-c", scripts[i], "-o", obj]);
            else
                Run([.. PlayerFlags, .. ScriptFlags(EngineDirectory), "-O2", .. noAudio, "-c", scripts[i], "-o", obj]);
            arguments.Add(obj);
        }
        if (audio)
            arguments.Add(MiniaudioObject(["-O2"], log));
        return arguments;
    }

    private static readonly object CacheLock = new();

    /// <summary>
    /// miniaudio (Engine/ThirdParty/miniaudio) compiled with <paramref name="flags"/>: it takes a while, so it
    /// is kept in the user's cache folder (Menhir/Cache), one object per compiler, flags and miniaudio version.
    /// </summary>
    public string MiniaudioObject(string[] flags, Action<string>? log = null)
    {
        string source = Path.Combine(EngineDirectory, "Scripting", "src", "menhir_miniaudio.c");
        string header = Path.Combine(EngineDirectory, "ThirdParty", "miniaudio", "miniaudio.h");
        using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
        hash.AppendData(System.Text.Encoding.UTF8.GetBytes(Compiler + "\n" + string.Join(' ', flags) + "\n" + File.ReadAllText(source)));
        hash.AppendData(File.ReadAllBytes(header));
        string key = Convert.ToHexString(hash.GetHashAndReset())[..16].ToLowerInvariant();
        string directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData,
            Environment.SpecialFolderOption.Create), "Menhir", "Cache");
        string obj = Path.Combine(directory, $"miniaudio-{key}.o");
        lock (CacheLock)
        {
            if (File.Exists(obj))
                return obj;
            log?.Invoke("Compiling miniaudio (once, then kept in the cache)");
            Directory.CreateDirectory(directory);
            string partial = Path.Combine(directory, $"miniaudio-{key}-{Guid.NewGuid():N}.tmp.o");
            Run(["-std=gnu11", .. flags, "-c", source, "-o", partial]);
            File.Move(partial, obj, overwrite: true);
            return obj;
        }
    }

    /// <summary>
    /// How scripts are compiled, for the game and for Play mode: menhir.h is included before each file,
    /// so a script does not need its own #include &lt;menhir.h&gt;.
    /// </summary>
    public static string[] ScriptFlags(string engineDirectory)
    {
        string include = Path.Combine(engineDirectory, "Scripting", "include");
        return ["-I", include, "-include", Path.Combine(include, "menhir.h")];
    }

    /// <summary>How C++ scripts are compiled (with the C++ compiler, <see cref="Toolchain.CxxCompiler"/>): C++20, menhir.hpp first.</summary>
    public static string[] CppScriptFlags(string engineDirectory)
    {
        string include = Path.Combine(engineDirectory, "Scripting", "include");
        return ["-std=gnu++20", "-Wall", "-Wno-invalid-offsetof", "-ffp-contract=off", "-I", include,
                "-include", Path.Combine(include, "menhir.hpp")];
    }

    /// <summary>A C++ script, by its extension.</summary>
    public static bool IsCpp(string file) => Path.GetExtension(file).ToLowerInvariant() is ".cpp" or ".cc" or ".cxx";

    /// <summary>
    /// C files for the C++ compiler: each one after its own -x c (GCC forgets a single -x c after the first
    /// file when -include is there), then -x none for the objects.
    /// </summary>
    public static IEnumerable<string> AsC(IEnumerable<string> cFiles) => [.. cFiles.SelectMany(f => new[] { "-x", "c", f }), "-x", "none"];

    /// <summary>On Windows the C++ library goes inside the program (no DLL to ship with the game).</summary>
    public static string[] CxxLinkFlags => RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? ["-static-libstdc++", "-static-libgcc"] : [];

    public string CxxCompiler => Toolchain.CxxCompiler(Compiler);

    /// <summary>Whether GLFW is already compiled in <paramref name="cacheDirectory"/> (see <see cref="PrepareGlfw"/>).</summary>
    public bool IsGlfwReady(string cacheDirectory)
    {
        string directory = Path.Combine(cacheDirectory, $"glfw-3.4-{Platform.Name}");
        return File.Exists(Path.Combine(directory, "libglfw3.a")) ||
               Platform.GlfwSources.All(f => File.Exists(Path.Combine(directory, Path.GetFileNameWithoutExtension(f) + ".o")));
    }

    /// <summary>
    /// Compiles GLFW into <paramref name="cacheDirectory"/> (once: it takes a while, then it is kept), so the
    /// game's build does not have to. <paramref name="progress"/> gets (files compiled, files to compile).
    /// </summary>
    public void PrepareGlfw(string cacheDirectory, Action<string>? log = null, Action<int, int>? progress = null) =>
        GlfwLibrary(cacheDirectory, log, progress);

    /// <summary>GLFW as a static library, or as its object files when the compiler has no archiver (ar) at hand.</summary>
    private List<string> GlfwLibrary(string cacheDirectory, Action<string>? log, Action<int, int>? progress)
    {
        string directory = Path.Combine(cacheDirectory, $"glfw-3.4-{Platform.Name}");
        string library = Path.Combine(directory, "libglfw3.a");
        string[] objects = Platform.GlfwSources.Select(f => Path.Combine(directory, Path.GetFileNameWithoutExtension(f) + ".o")).ToArray();
        if (File.Exists(library))
            return [library];
        if (!objects.All(File.Exists))
        {
            log?.Invoke("Compiling GLFW (once, then kept in the cache)");
            Directory.CreateDirectory(directory);
            for (int i = 0; i < objects.Length; i++)
            {
                progress?.Invoke(i, objects.Length);
                if (File.Exists(objects[i]))
                    continue;
                // Into a temporary file first: closing the editor in the middle must not leave half an object.
                string partialObject = objects[i] + ".tmp";
                var arguments = new List<string> { "-c", "-O2", Path.Combine(GlfwDirectory, "src", Platform.GlfwSources[i]), "-o", partialObject };
                arguments.AddRange(Platform.GlfwDefines);
                Run(arguments);
                File.Move(partialObject, objects[i], overwrite: true);
            }
            progress?.Invoke(objects.Length, objects.Length);
        }
        if (Toolchain.FindArchiver(Compiler) is not { } archiver)
            return [.. objects];
        string partial = library + ".tmp";
        File.Delete(partial);
        RunTool(archiver, ["rcs", partial, .. objects]);
        File.Move(partial, library, overwrite: true);
        return [library];
    }

    /// <summary>
    /// GLFW as a shared library (glfw3.dll, libglfw3.so, libglfw3.dylib), compiled once into
    /// <paramref name="cacheDirectory"/> next to the static one, then kept.
    /// </summary>
    public string GlfwSharedLibrary(string cacheDirectory, Action<string>? log = null)
    {
        string directory = Path.Combine(cacheDirectory, $"glfw-3.4-{Platform.Name}-shared");
        string library = Path.Combine(directory, Platform.GlfwLibraryName);
        if (File.Exists(library))
            return library;

        log?.Invoke("Compiling GLFW as a shared library (once, then kept in the cache)");
        Directory.CreateDirectory(directory);
        string[] sources = Platform.GlfwSources;
        string[] objects = sources.Select(f => Path.Combine(directory, Path.GetFileNameWithoutExtension(f) + ".o")).ToArray();
        for (int i = 0; i < objects.Length; i++)
        {
            if (File.Exists(objects[i]))
                continue;
            // Into a temporary file first: closing the editor in the middle must not leave half an object.
            string partialObject = objects[i] + ".tmp";
            var arguments = new List<string> { "-c", "-O2", Path.Combine(GlfwDirectory, "src", sources[i]), "-o", partialObject, "-D_GLFW_BUILD_DLL" };
            arguments.AddRange(Platform.GlfwDefines);
            arguments.AddRange(Platform.SharedCompileFlags);
            Run(arguments);
            File.Move(partialObject, objects[i], overwrite: true);
        }

        string partial = library + ".tmp";
        File.Delete(partial);
        RunTool(Compiler, [.. Platform.SharedLinkFlags, .. objects, "-o", partial, .. Platform.SharedLibraries]);
        File.Move(partial, library, overwrite: true);
        return library;
    }

    private void Run(IEnumerable<string> arguments) => RunTool(Compiler, arguments);

    /// <summary>
    /// A compiler given by full path (e.g. C:\msys64\ucrt64\bin\gcc.exe) launches helpers (cc1.exe, ld.exe) that need
    /// the DLLs next to it; without its folder on PATH they die with a Windows dialog and no output.
    /// </summary>
    public static void PutToolFolderOnPath(ProcessStartInfo start)
    {
        if (Path.GetDirectoryName(start.FileName) is not { Length: > 0 } folder)
            return;
        string path = start.Environment.TryGetValue("PATH", out string? current) ? current ?? "" : "";
        start.Environment["PATH"] = folder + Path.PathSeparator + path;
    }

    private static void RunTool(string tool, IEnumerable<string> arguments)
    {
        var start = new ProcessStartInfo(tool) { RedirectStandardError = true, RedirectStandardOutput = true };
        foreach (string argument in arguments)
            start.ArgumentList.Add(argument);
        PutToolFolderOnPath(start);
        Process process;
        try
        {
            process = Process.Start(start) ?? throw new BuildException($"Could not start {tool}.");
        }
        catch (System.ComponentModel.Win32Exception e)
        {
            throw new BuildException($"Could not start {tool} ({e.Message}). Install GCC or Clang, or set the compiler in " +
                                     "Project Settings > Build.");
        }
        using (process)
        {
            Task<string> error = process.StandardError.ReadToEndAsync();
            string output = process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            output += error.Result;
            if (process.ExitCode != 0)
                throw new BuildException($"{tool} failed:\n{output.Trim()}");
        }
    }

    /// <summary>GLFW's files and flags per platform (from its src/CMakeLists.txt).</summary>
    private static class Platform
    {
        private static readonly string[] Common =
            ["context.c", "init.c", "input.c", "monitor.c", "platform.c", "vulkan.c", "window.c", "egl_context.c",
             "osmesa_context.c", "null_init.c", "null_monitor.c", "null_window.c", "null_joystick.c"];

        public static string Name =>
            RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "windows" :
            RuntimeInformation.IsOSPlatform(OSPlatform.OSX) ? "macos" : "linux-x11";

        public static string[] GlfwSources => Name switch
        {
            "windows" => [.. Common, "win32_module.c", "win32_time.c", "win32_thread.c", "win32_init.c", "win32_joystick.c",
                          "win32_monitor.c", "win32_window.c", "wgl_context.c"],
            "macos" => [.. Common, "cocoa_time.c", "posix_module.c", "posix_thread.c", "cocoa_init.m", "cocoa_joystick.m",
                        "cocoa_monitor.m", "cocoa_window.m", "nsgl_context.m"],
            _ => [.. Common, "posix_module.c", "posix_time.c", "posix_thread.c", "posix_poll.c", "x11_init.c",
                  "x11_monitor.c", "x11_window.c", "xkb_unicode.c", "glx_context.c", "linux_joystick.c"],
        };

        public static string[] GlfwDefines => Name switch
        {
            "windows" => ["-D_GLFW_WIN32", "-DUNICODE", "-D_UNICODE"],
            "macos" => ["-D_GLFW_COCOA"],
            _ => ["-D_GLFW_X11", "-D_DEFAULT_SOURCE"],
        };

        /// <summary>glfw3.dll, libglfw3.so or libglfw3.dylib.</summary>
        public static string GlfwLibraryName => Name switch
        {
            "windows" => "glfw3.dll",
            "macos" => "libglfw3.dylib",
            _ => "libglfw3.so",
        };

        public static string[] SharedCompileFlags => Name == "windows" ? [] : ["-fPIC"];

        /// <summary>The library's name is recorded in the program that uses it (soname, install name), so it is found next to it.</summary>
        public static string[] SharedLinkFlags => Name switch
        {
            "windows" => ["-shared", "-static-libgcc"],
            "macos" => ["-dynamiclib", "-install_name", "@rpath/libglfw3.dylib"],
            _ => ["-shared", "-Wl,-soname,libglfw3.so"],
        };

        public static string[] SharedLibraries => Name switch
        {
            "windows" => ["-lgdi32"],
            "macos" => ["-framework", "Cocoa", "-framework", "IOKit", "-framework", "CoreFoundation", "-framework", "QuartzCore"],
            _ => ["-lm", "-ldl", "-lpthread"],
        };

        /// <summary>For a program that uses the shared GLFW.</summary>
        public static string[] ProgramDefines => Name == "windows" ? ["-DGLFW_DLL"] : [];

        /// <summary>For a program that uses the shared GLFW and loads GameAssembly: the libraries are looked for next to it.</summary>
        public static string[] ProgramLinkFlags => Name switch
        {
            "windows" => ["-mwindows", "-static-libgcc"],
            "macos" => ["-Wl,-rpath,@executable_path"],
            _ => ["-lm", "-ldl", "-lpthread", "-Wl,-rpath,$ORIGIN"],
        };

        public static string[] LinkFlags => Name switch
        {
            "windows" => ["-lgdi32", "-mwindows"],
            "macos" => ["-framework", "Cocoa", "-framework", "IOKit", "-framework", "CoreFoundation", "-framework", "QuartzCore"],
            _ => ["-lm", "-ldl", "-lpthread"],
        };
    }
}
