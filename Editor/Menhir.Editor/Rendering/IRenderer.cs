using System.Numerics;
using Menhir.Editor.Assets;
using Menhir.Editor.Lighting;
using Menhir.Editor.Scenes;

namespace Menhir.Editor.Rendering;

/// <summary>
/// The only way editor code talks to the GPU. Keeps raw graphics API calls inside
/// one backend (currently OpenGL 3.3, see <c>Rendering/OpenGL</c>).
/// </summary>
/// <remarks>
/// A frame goes: <see cref="BeginFrame"/>, then the scene (<see cref="DrawSkybox"/>,
/// <see cref="DrawMesh"/>, <see cref="DrawGrid"/>) into an HDR buffer, then <see cref="PostProcess"/>
/// into the displayed image, then the selection outline that post-processing does not touch,
/// then <see cref="EndFrame"/>. The grid is part of the scene so distortion effects move it with
/// the objects.
/// </remarks>
public interface IRenderer : IDisposable
{
    IRenderTarget CreateRenderTarget(int width, int height);

    IMesh CreateMesh(MeshData data);

    /// <summary>An 8-bit RGBA texture (e.g. a color lookup table).</summary>
    ITexture CreateTexture(ImageData image);

    /// <summary>
    /// Renders this frame's shadow maps from <paramref name="casters"/>; call before <see cref="BeginFrame"/>.
    /// Meshes drawn in the frame receive these shadows. Pass nulls (or skip the call) for none.
    /// </summary>
    void RenderShadows(SceneEnvironment environment, MainLightShadows? main, AdditionalLightShadows? additional,
        IReadOnlyList<MeshDraw> casters);

    /// <summary>
    /// Selects the mesh fragment shader the next frame draws with: the one built by
    /// <c>ShaderCompiler.Bundle</c> from the scene's Menhir shaders, or null for the default surface.
    /// Call it before <see cref="BeginFrame"/>. Throws <see cref="InvalidOperationException"/> when it does not compile.
    /// </summary>
    void SetMeshShader(string? fragment);

    /// <summary>
    /// Selects the global shader of the next <see cref="PostProcess"/>: the uber pass built by
    /// <c>ShaderCompiler.BundleScreen</c> and the shader's param values by slot, or nulls for none.
    /// Throws <see cref="InvalidOperationException"/> when it does not compile.
    /// </summary>
    void SetScreenShader(string? fragment, Vector4[]? shaderParams);

    /// <summary>Binds <paramref name="target"/>'s HDR buffer and clears it to <paramref name="clearColor"/> (linear).</summary>
    void BeginFrame(IRenderTarget target, in ViewParams view, SceneEnvironment environment, Vector3 clearColor);

    /// <summary>The procedural sky behind everything; draw it before the meshes.</summary>
    void DrawSkybox(ProceduralSkybox sky);

    void DrawMesh(IMesh mesh, in Matrix4x4 model, in SurfaceParams surface);

    /// <summary>
    /// Draws the bodies of water over the opaque meshes and sky drawn so far (refracting them, and reflecting
    /// <paramref name="opaque"/> and the sky in a mirror pass). Super Definition Pipeline only; call it before the transparent meshes.
    /// </summary>
    void DrawWaters(IReadOnlyList<WaterBody> waters, IReadOnlyList<MeshDraw> opaque, ProceduralSkybox sky);

    /// <summary>
    /// Applies the effects of <paramref name="stack"/> to the HDR image and writes the displayed image
    /// (tonemapped, gamma-encoded). <paramref name="colorLookup"/> is the texture of the Color Lookup effect.
    /// </summary>
    void PostProcess(PostProcessStack stack, ITexture? colorLookup);

    /// <summary>Flat-colored silhouette around a mesh already drawn with <paramref name="model"/>.</summary>
    void DrawOutline(IMesh mesh, in Matrix4x4 model, Vector4 color);

    /// <summary>Editor grid on the y = 0 plane, fading with distance. Draw it after the meshes.</summary>
    void DrawGrid();

    /// <summary>Restores the state the renderer found (window framebuffer, viewport).</summary>
    void EndFrame();
}

/// <summary>An offscreen image: HDR color, depth and the final (displayed) color.</summary>
public interface IRenderTarget : IDisposable
{
    int Width { get; }
    int Height { get; }

    /// <summary>Backend texture handle of the displayed image, usable as an ImGui texture ID.</summary>
    nint ColorTexture { get; }

    void Resize(int width, int height);
}

public interface IMesh : IDisposable
{
}

public interface ITexture : IDisposable
{
    int Width { get; }
    int Height { get; }
}

/// <summary>Material values of a mesh, like URP's Lit (linear base color).</summary>
/// <param name="Shader">The Menhir shader (1-based, as bundled by <c>SetMeshShader</c>), or 0 for the default surface.</param>
/// <param name="ShaderParams">The shader's param values by slot.</param>
/// <param name="Transparent">Alpha blended: drawn after the opaque meshes, without writing depth.</param>
public readonly record struct SurfaceParams(Vector4 BaseColor, float Metallic, float Smoothness, bool ReceiveShadows = true,
    int Shader = 0, Vector4[]? ShaderParams = null, bool Transparent = false);

/// <summary>A mesh to draw (or to cast shadows) with its world matrix.</summary>
public readonly record struct MeshDraw(IMesh Mesh, Matrix4x4 Model, SurfaceParams Surface);

/// <summary>Camera data for a frame.</summary>
public readonly record struct ViewParams(
    Matrix4x4 View,
    Matrix4x4 Projection,
    Vector3 CameraPosition,
    float FieldOfViewY,
    float Near,
    float Far);
