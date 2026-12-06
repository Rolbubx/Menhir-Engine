using System.Numerics;
using Menhir.Editor.Inspection;

namespace Menhir.Editor.Scenes;

/// <summary>What the inspector needs to draw a Menhir shader's params (see <see cref="Shading.ShaderCompiler"/>).</summary>
public interface IShaderUser
{
    Guid? Shader { get; }

    Dictionary<string, Vector4> ShaderParams { get; }
}

/// <summary>
/// A Menhir shader applied to the whole image: its <c>screen</c> block runs last, on the displayed picture
/// (after tonemapping), whatever the objects are. Like the other scene-wide settings, the first one in the
/// scene is used.
/// </summary>
[ComponentCategory("Rendering")]
public sealed class GlobalShader : Component, IShaderUser
{
    [ShaderAsset]
    [Tooltip("A Menhir shader (.mshader) with a screen block.")]
    public Guid? Shader { get; set; }

    /// <summary>Values of the shader's params by name, for the ones changed from the shader's defaults.</summary>
    [HideInInspector]
    public Dictionary<string, Vector4> ShaderParams { get; set; } = new();
}
