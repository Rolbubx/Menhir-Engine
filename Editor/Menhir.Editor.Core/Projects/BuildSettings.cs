using Menhir.Editor.Inspection;

namespace Menhir.Editor.Projects;

/// <summary>
/// How File > Build makes the game (saved in ProjectSettings.json): which scenes it contains
/// and the window it opens.
/// </summary>
/// <summary>How File > Build lays the game out.</summary>
public enum BuildLayout
{
    /// <summary>One game file (GLFW, the scripts and the runtime are inside), next to its data.</summary>
    SingleExecutable,

    /// <summary>
    /// Like a Unity build: Name/Name.exe, glfw3.dll (the window and OpenGL), GameAssembly.dll (the scripts and the
    /// runtime) and the data, in one folder.
    /// </summary>
    SeparateLibraries,
}

public sealed class BuildSettings
{
    [Tooltip("SingleExecutable: one game file. SeparateLibraries: like a Unity build, the executable next to glfw3.dll (window and OpenGL) and GameAssembly.dll (the scripts).")]
    public BuildLayout Layout { get; set; } = BuildLayout.SingleExecutable;

    /// <summary>
    /// Asset paths of the scenes in the build, the first one loaded at startup. When empty, every
    /// scene of the project is included, the one open in the editor first.
    /// </summary>
    [HideInInspector]
    public List<string> Scenes { get; set; } = [];

    [Range(64, 7680)]
    public int WindowWidth { get; set; } = 1280;

    [Range(64, 4320)]
    public int WindowHeight { get; set; } = 720;

    /// <summary>
    /// The C compiler (GCC or Clang, a path or a name on the PATH) for the scripts and the game; empty for
    /// the editor's (chosen when Menhir was installed, see Build/Toolchain.cs).
    /// </summary>
    [Tooltip("GCC or Clang: a path, or a name on the PATH. Empty: the editor's compiler.")]
    public string Compiler { get; set; } = "";
}
