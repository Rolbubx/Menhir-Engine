using System.Numerics;
using Menhir.Editor.Assets;
using Menhir.Editor.Assets.Importers;
using Menhir.Editor.Lighting;
using Menhir.Editor.Logging;
using Menhir.Editor.Mathematics;
using Menhir.Editor.Projects;
using Menhir.Editor.Scenes;
using Menhir.Editor.Shading;

namespace Menhir.Editor.Rendering;

/// <summary>What the viewport shows besides the scene's objects (Unity's scene view "Effects" menu).</summary>
public sealed class ViewportOptions
{
    public bool Skybox { get; set; } = true;
    public bool PostProcessing { get; set; } = true;
    public bool Grid { get; set; } = true;
    public bool Shadows { get; set; } = true;

    /// <summary>Linear color behind the scene when the skybox is hidden (null: the viewport's dark gray).</summary>
    public Vector3? Background { get; set; }
}

/// <summary>Draws a <see cref="Scene"/> through an <see cref="IRenderer"/>.</summary>
public sealed class SceneRenderer : IDisposable
{
    // Background when the skybox is hidden (linear; the old flat gray).
    private static readonly Vector3 ClearColor = new(0.026f, 0.029f, 0.034f);
    private static readonly Vector4 SelectionColor = new(1f, 0.6f, 0.1f, 1f);

    private readonly IRenderer _renderer;
    private readonly Func<Guid, string?> _resolveAssetPath;
    private readonly Dictionary<PrimitiveMesh, (IMesh Mesh, Bounds Bounds)> _primitives = new();
    private readonly Dictionary<Guid, ((IMesh Mesh, Bounds Bounds)? Model, DateTime Modified)> _models = new();
    private readonly Dictionary<Guid, (ITexture? Texture, DateTime Modified)> _textures = new();
    private readonly ShaderCatalog _shaderCatalog;

    // The Menhir shaders bundled into the mesh fragment shader (compared by reference: the catalog caches them).
    private IReadOnlyList<ShaderDefinition> _bundled = [];
    private string? _bundledFragment;
    private bool _bundleFailed;

    /// <param name="resolveAssetPath">Absolute file path of an asset GUID (for textures), or null.</param>
    public SceneRenderer(IRenderer renderer, Func<Guid, string?> resolveAssetPath)
    {
        _renderer = renderer;
        _resolveAssetPath = resolveAssetPath;
        _shaderCatalog = new ShaderCatalog(resolveAssetPath);
        MeshData cube = Primitives.CreateCube();
        _primitives[PrimitiveMesh.Cube] = (renderer.CreateMesh(cube), cube.Bounds);
    }

    /// <param name="settings">The project's pipeline settings (shadows).</param>
    /// <param name="selectedEntityId">Entity drawn with a selection outline, 0 for none.</param>
    public void Render(Scene scene, IRenderTarget target, in ViewParams view, ViewportOptions options,
        RenderingSettings settings, long selectedEntityId = 0, RenderPipeline pipeline = RenderPipeline.Universal) =>
        Render([scene], target, view, options, settings, selectedEntityId, pipeline);

    /// <summary>Draws several scenes together (Play mode with additive loads), lit by their combined environment.</summary>
    /// <param name="selectedEntityId">Entity of the first scene drawn with a selection outline, 0 for none.</param>
    public void Render(IReadOnlyList<Scene> scenes, IRenderTarget target, in ViewParams view, ViewportOptions options,
        RenderingSettings settings, long selectedEntityId = 0, RenderPipeline pipeline = RenderPipeline.Universal)
    {
        SceneEnvironment environment = SceneEnvironment.Gather(scenes, pipeline);

        // Menhir shaders first: the mesh fragment shader has to be the right one before anything draws with it.
        var shaderIds = new Dictionary<Guid, int>();
        var frameShaders = new List<ShaderDefinition>();
        foreach (Scene scene in scenes)
        foreach (Entity entity in scene.Entities)
            if (entity.GetComponent<MeshRenderer>() is { Shader: { } shaderGuid } && !shaderIds.ContainsKey(shaderGuid))
            {
                ShaderDefinition? found = _shaderCatalog.Get(shaderGuid, out string? shaderError, out bool isNew);
                if (found != null)
                {
                    frameShaders.Add(found);
                    shaderIds[shaderGuid] = frameShaders.Count;
                }
                else
                {
                    shaderIds[shaderGuid] = 0;
                    if (isNew)
                        Log.Warning($"Shader: {shaderError}");
                }
            }
        BundleShaders(frameShaders);

        var draws = new List<MeshDraw>();
        var casters = new List<MeshDraw>();
        Bounds? casterBounds = null;
        foreach (Scene scene in scenes)
        foreach (Entity entity in scene.Entities)
        {
            if (entity.GetComponent<MeshRenderer>() is not { } meshRenderer || GetMesh(meshRenderer) is not var (mesh, meshBounds))
                continue;
            Matrix4x4 world = scene.GetWorldMatrix(entity);
            int shaderId = !_bundleFailed && meshRenderer.Shader is { } drawShader && shaderIds.TryGetValue(drawShader, out int drawShaderId) ? drawShaderId : 0;
            ShaderDefinition? shader = shaderId != 0 ? frameShaders[shaderId - 1] : null;
            var draw = new MeshDraw(mesh, world,
                new SurfaceParams(meshRenderer.Color, meshRenderer.Metallic, meshRenderer.Smoothness, meshRenderer.ReceiveShadows,
                    shaderId, shader?.ResolveParams(meshRenderer.ShaderParams), shader?.Transparent ?? false));
            draws.Add(draw);
            // Transparent objects do not cast shadows.
            if (!meshRenderer.CastShadows || draw.Surface.Transparent)
                continue;
            casters.Add(draw);
            Bounds bounds = Bounds.Transform(meshBounds, world);
            casterBounds = casterBounds?.Encapsulate(bounds) ?? bounds;
        }

        if (options.Shadows)
        {
            Matrix4x4.Invert(view.View, out Matrix4x4 cameraToWorld);
            var camera = new CameraInfo(cameraToWorld, view.FieldOfViewY, target.Width / (float)target.Height, view.Near);
            _renderer.RenderShadows(environment,
                ShadowSetup.MainLight(environment, camera, settings, casterBounds),
                ShadowSetup.AdditionalLights(environment, settings, casterBounds),
                casters);
        }

        _renderer.BeginFrame(target, view, environment, options.Background ?? ClearColor);
        if (options.Skybox)
            _renderer.DrawSkybox(environment.Sky);
        foreach (MeshDraw draw in draws)
            if (!draw.Surface.Transparent)
                _renderer.DrawMesh(draw.Mesh, draw.Model, draw.Surface);
        if (environment.Waters.Count > 0)
            _renderer.DrawWaters(environment.Waters, draws.Where(d => !d.Surface.Transparent).ToList(), environment.Sky);
        // Transparent meshes over everything opaque, far to near.
        foreach (MeshDraw draw in draws.Where(d => d.Surface.Transparent)
                     .OrderByDescending(d => Vector3.DistanceSquared(d.Model.Translation, view.CameraPosition)))
            _renderer.DrawMesh(draw.Mesh, draw.Model, draw.Surface);

        if (options.Grid)
            _renderer.DrawGrid();

        ApplyGlobalShader(environment.GlobalShader);

        PostProcessStack stack = options.PostProcessing ? environment.PostProcessing : PostProcessStack.Empty;
        ITexture? lookup = stack.ColorLookup?.Texture is { } guid ? GetTexture(guid) : null;
        _renderer.PostProcess(stack, lookup);

        if (selectedEntityId != 0 && scenes.Count > 0 && scenes[0].Find(selectedEntityId) is { } selected && selected.GetComponent<MeshRenderer>() is { } selectedRenderer &&
            GetMesh(selectedRenderer) is var (selectedMesh, _))
            _renderer.DrawOutline(selectedMesh, scenes[0].GetWorldMatrix(selected), SelectionColor);
        _renderer.EndFrame();
    }

    private ShaderDefinition? _screenShader;
    private string? _screenFragment;
    private bool _screenFailed;
    private ShaderDefinition? _warnedNoScreen;

    /// <summary>Selects the scene's global shader (its screen block) for the post-processing, compiling it when it changed.</summary>
    private void ApplyGlobalShader(GlobalShader? global)
    {
        ShaderDefinition? shader = null;
        if (global?.Shader is { } guid)
        {
            shader = _shaderCatalog.Get(guid, out string? error, out bool isNew);
            if (shader != null && !shader.HasScreen)
            {
                if (!ReferenceEquals(_warnedNoScreen, shader))
                    Log.Warning($"Global Shader: {shader.Name} has no screen block.");
                _warnedNoScreen = shader;
                shader = null;
            }
            else if (shader == null && isNew)
                Log.Warning($"Global Shader: {error}");
        }

        if (!ReferenceEquals(shader, _screenShader))
        {
            _screenShader = shader;
            _screenFailed = false;
            _screenFragment = shader == null ? null : ShaderCompiler.BundleScreen(shader);
        }

        if (shader == null || _screenFailed)
        {
            _renderer.SetScreenShader(null, null);
            return;
        }
        try
        {
            _renderer.SetScreenShader(_screenFragment, shader.ResolveParams(global!.ShaderParams));
        }
        catch (InvalidOperationException e)
        {
            _screenFailed = true;
            Log.Warning($"The global shader does not compile: {e.Message}");
            _renderer.SetScreenShader(null, null);
        }
    }

    /// <summary>Compiles the frame's Menhir shaders into the mesh shader, only when they changed since the last frame.</summary>
    private void BundleShaders(List<ShaderDefinition> shaders)
    {
        if (!(_bundled.Count == shaders.Count && _bundled.Zip(shaders).All(pair => ReferenceEquals(pair.First, pair.Second))))
        {
            _bundled = shaders;
            _bundleFailed = false;
            _bundledFragment = shaders.Count == 0 ? null : ShaderCompiler.Bundle(shaders);
        }

        if (_bundleFailed)
        {
            _renderer.SetMeshShader(null);
            return;
        }
        try
        {
            _renderer.SetMeshShader(_bundledFragment);
        }
        catch (InvalidOperationException e)
        {
            _bundleFailed = true;
            Log.Warning($"The Menhir shaders do not compile, the default surface is used: {e.Message}");
            _renderer.SetMeshShader(null);
        }
    }

    /// <summary>The renderer's model, or its built-in mesh; null when the model cannot be loaded.</summary>
    private (IMesh Mesh, Bounds Bounds)? GetMesh(MeshRenderer renderer) =>
        renderer.Model is { } guid ? GetModel(guid) : _primitives.GetValueOrDefault(renderer.Mesh);

    /// <summary>A model asset, imported on first use and again when its file changes.</summary>
    private (IMesh Mesh, Bounds Bounds)? GetModel(Guid guid)
    {
        string? path = _resolveAssetPath(guid);
        DateTime modified = path != null && File.Exists(path) ? File.GetLastWriteTimeUtc(path) : DateTime.MinValue;
        if (_models.TryGetValue(guid, out var cached) && cached.Modified == modified)
            return cached.Model;

        cached.Model?.Mesh.Dispose();
        (IMesh, Bounds)? model = null;
        if (path != null && modified != DateTime.MinValue)
        {
            try
            {
                MeshData data = ModelImporter.Import(path);
                model = (_renderer.CreateMesh(data), data.Bounds);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException
                                          or NotSupportedException)
            {
                Log.Warning($"Could not import the model {Path.GetFileName(path)}: {e.Message}");
            }
        }
        _models[guid] = (model, modified);
        return model;
    }

    /// <summary>A texture asset, loaded on first use and again when its file changes.</summary>
    private ITexture? GetTexture(Guid guid)
    {
        string? path = _resolveAssetPath(guid);
        DateTime modified = path != null && File.Exists(path) ? File.GetLastWriteTimeUtc(path) : DateTime.MinValue;
        if (_textures.TryGetValue(guid, out var cached) && cached.Modified == modified)
            return cached.Texture;

        cached.Texture?.Dispose();
        ITexture? texture = null;
        if (path != null && modified != DateTime.MinValue)
        {
            try
            {
                texture = _renderer.CreateTexture(PngDecoder.Decode(File.ReadAllBytes(path)));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException
                                          or NotSupportedException)
            {
                Log.Warning($"Could not load the texture {Path.GetFileName(path)}: {e.Message}");
            }
        }
        _textures[guid] = (texture, modified);
        return texture;
    }

    public void Dispose()
    {
        foreach (var (mesh, _) in _primitives.Values)
            mesh.Dispose();
        _primitives.Clear();
        foreach (var (model, _) in _models.Values)
            model?.Mesh.Dispose();
        _models.Clear();
        foreach (var (texture, _) in _textures.Values)
            texture?.Dispose();
        _textures.Clear();
    }
}
