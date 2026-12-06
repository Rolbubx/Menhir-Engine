using System.Numerics;
using System.Text.Json;
using Menhir.Editor.Assets;
using Menhir.Editor.Input;
using Menhir.Editor.Lighting;
using Menhir.Editor.Mathematics;
using Menhir.Editor.PostProcessing;
using Menhir.Editor.Projects;
using Menhir.Editor.Rendering;
using Menhir.Editor.Scenes;
using Menhir.Editor.Shading;

namespace Menhir.Editor.Build;

/// <summary>A scene to put in the build, under the name the game knows it by.</summary>
public sealed record BuildScene(string Name, Scene Scene);

/// <summary>
/// Writes GameData.binchunk: the game settings, every scene of the build and the meshes and
/// textures they use. Chunk layouts are in Docs/BinChunk.md. Values that only depend on the
/// components' settings (ambient light, post-processing parameters) are computed here, with the
/// editor's code; what depends on the camera or the window (shadow cascades, aspect ratio) is
/// computed by the game each frame.
/// </summary>
public static class GameDataExporter
{
    public const int BokehKernelSize = 42;

    /// <summary>First chunk id of imported models; built-in meshes use 1 + <see cref="PrimitiveMesh"/>.</summary>
    public const uint FirstModelId = 1000;

    /// <param name="loadTexture">A texture asset's image, or null when it cannot be loaded.</param>
    /// <param name="loadModel">A model asset's mesh; throws (InvalidData, NotSupported, IO) when it cannot be imported.</param>
    /// <param name="loadShader">A shader asset's file name and source, or null when it cannot be read. A shader that does not compile fails the build.</param>
    public static byte[] Export(string title, IReadOnlyList<BuildScene> scenes, RenderingSettings rendering,
        BuildSettings build, Func<Guid, ImageData?> loadTexture, Func<Guid, MeshData> loadModel, List<string> warnings,
        InputSettings? input = null, RenderPipeline pipeline = RenderPipeline.Universal,
        Func<Guid, (string FileName, string Source)?>? loadShader = null)
    {
        if (scenes.Count == 0)
            throw new ArgumentException("A build needs at least one scene.", nameof(scenes));

        var file = new BinChunkWriter();
        file.Add(BinChunk.Game, 0, GameChunk(title, scenes, rendering, build, input ?? new InputSettings(), warnings));

        var meshes = new Meshes(file, loadModel);
        var textures = new Dictionary<object, uint>(); // FilmGrainType or texture Guid -> chunk id
        var shaders = new ShaderTable(loadShader, warnings);
        for (int i = 0; i < scenes.Count; i++)
            file.Add(BinChunk.Scene, (uint)i, SceneChunk(scenes[i], scenes, meshes, textures, file, loadTexture, warnings, pipeline, shaders));
        if (shaders.Count > 0 || shaders.ScreenCount > 0)
            file.Add(BinChunk.Shaders, 0, shaders.Chunk());
        return file.ToArray();
    }

    public static uint MeshId(PrimitiveMesh mesh) => (uint)mesh + 1;

    private static byte[] GameChunk(string title, IReadOnlyList<BuildScene> scenes, RenderingSettings rendering, BuildSettings build,
        InputSettings input, List<string> warnings)
    {
        var w = new ChunkWriter();
        w.U32((uint)Math.Clamp(build.WindowWidth, 64, 7680));
        w.U32((uint)Math.Clamp(build.WindowHeight, 64, 4320));
        w.String(title);
        w.U32((uint)scenes.Count);

        w.Bool(rendering.MainLightShadows);
        w.U32((uint)rendering.MainLightShadowResolution);
        w.Bool(rendering.AdditionalLightShadows);
        w.U32((uint)rendering.AdditionalLightShadowResolution);
        w.F32(rendering.MaxDistance);
        float[] ends = rendering.CascadeEnds();
        w.U32((uint)ends.Length);
        for (int i = 0; i < 4; i++)
            w.F32(i < ends.Length ? ends[i] : 1f);
        w.F32(rendering.LastBorder);
        w.F32(rendering.DepthBias);
        w.F32(rendering.NormalBias);
        w.U32((uint)ShadowSetup.FilterTaps(LightShadows.Soft, rendering));

        w.U32((uint)input.Axes.Count);
        foreach (InputAxis axis in input.Axes)
        {
            int Code(string name)
            {
                if (InputCodes.TryParse(name, out int code))
                    return code;
                warnings.Add($"Input axis {axis.Name}: '{name}' is not a key or button name; it is left out.");
                return InputCodes.None;
            }

            w.String(axis.Name);
            w.U32((uint)axis.Type);
            w.I32(Code(axis.NegativeButton));
            w.I32(Code(axis.PositiveButton));
            w.I32(Code(axis.AltNegativeButton));
            w.I32(Code(axis.AltPositiveButton));
            w.F32(MathF.Max(axis.Gravity, 0f));
            w.F32(MathF.Max(axis.Dead, 0f));
            w.F32(MathF.Max(axis.Sensitivity, 0f));
            w.Bool(axis.Snap);
            w.Bool(axis.Invert);
            w.U32((uint)Math.Clamp(axis.Axis, 0, 5));
        }

        // For SceneManager.LoadScene(name).
        foreach (BuildScene scene in scenes)
            w.String(scene.Name);
        return w.ToArray();
    }

    /// <summary>
    /// The Menhir shaders the renderers use, numbered from 1 in order of first use. Compiling them here, when the
    /// game is built, is what turns a bad shader into a build error instead of a black object at run time.
    /// </summary>
    private sealed class ShaderTable(Func<Guid, (string FileName, string Source)?>? load, List<string> warnings)
    {
        private readonly Dictionary<Guid, (uint Id, ShaderDefinition? Shader)> _known = new();
        private readonly List<ShaderDefinition> _shaders = new();

        public int Count => _shaders.Count;
        public int ScreenCount => _screens.Count;

        private readonly Dictionary<Guid, (uint Id, ShaderDefinition? Shader)> _knownScreens = new();
        private readonly List<ShaderDefinition> _screens = new();

        /// <summary>The global shader's number (0: none), compiling its screen block on first use.</summary>
        public uint ScreenId(GlobalShader? global, string where, out ShaderDefinition? shader)
        {
            shader = null;
            if (global?.Shader is not { } guid)
                return 0;
            if (_knownScreens.TryGetValue(guid, out var known))
            {
                shader = known.Shader;
                return known.Id;
            }

            (string FileName, string Source)? file = load?.Invoke(guid);
            if (file == null)
            {
                warnings.Add($"{where}: its global shader asset is missing, none is used.");
                _knownScreens[guid] = (0, null);
                return 0;
            }
            try
            {
                shader = ShaderCompiler.Parse(file.Value.Source, file.Value.FileName);
            }
            catch (ShaderCompileException e)
            {
                throw new BuildException($"Shader {file.Value.FileName}: {e.Message}");
            }
            if (!shader.HasScreen)
            {
                warnings.Add($"{where}: {file.Value.FileName} has no screen block, no global shader is used.");
                _knownScreens[guid] = (0, null);
                shader = null;
                return 0;
            }
            _screens.Add(shader);
            _knownScreens[guid] = ((uint)_screens.Count, shader);
            return (uint)_screens.Count;
        }

        /// <summary>The shader's number (0: the built-in surface, for no shader or one that cannot be read).</summary>
        public uint Id(MeshRenderer renderer, string where, out ShaderDefinition? shader)
        {
            shader = null;
            if (renderer.Shader is not { } guid)
                return 0;
            if (_known.TryGetValue(guid, out var known))
            {
                shader = known.Shader;
                return known.Id;
            }

            (string FileName, string Source)? file = load?.Invoke(guid);
            if (file == null)
            {
                warnings.Add($"{where}: its shader asset is missing, the default surface is used.");
                _known[guid] = (0, null);
                return 0;
            }
            try
            {
                shader = ShaderCompiler.Parse(file.Value.Source, file.Value.FileName);
            }
            catch (ShaderCompileException e)
            {
                throw new BuildException($"Shader {file.Value.FileName}: {e.Message}");
            }
            _shaders.Add(shader);
            _known[guid] = ((uint)_shaders.Count, shader);
            return (uint)_shaders.Count;
        }

        /// <summary>SHDR: the mesh fragment shader with every shader compiled in, then each shader's name and mode.</summary>
        public byte[] Chunk()
        {
            var w = new ChunkWriter();
            w.String(ShaderCompiler.Bundle(_shaders));
            w.U32((uint)_shaders.Count);
            foreach (ShaderDefinition shader in _shaders)
            {
                w.String(shader.Name);
                w.U32((uint)shader.Mode);
            }
            w.U32((uint)_screens.Count);
            foreach (ShaderDefinition screen in _screens)
                w.String(ShaderCompiler.BundleScreen(screen));
            return w.ToArray();
        }
    }

    /// <summary>The meshes written so far (each once), by built-in mesh or model GUID.</summary>
    private sealed class Meshes(BinChunkWriter file, Func<Guid, MeshData> loadModel)
    {
        private readonly Dictionary<object, (uint Id, Bounds Bounds)?> _written = new();

        /// <summary>The chunk id and bounds of the renderer's mesh, or null (with the reason) when it has none.</summary>
        public (uint Id, Bounds Bounds)? Get(MeshRenderer renderer, out string? error)
        {
            error = null;
            object key = renderer.Model is { } guid ? guid : renderer.Mesh;
            if (_written.TryGetValue(key, out var known))
            {
                if (known == null)
                    error = "its model cannot be imported";
                return known;
            }

            MeshData data;
            uint id;
            try
            {
                (data, id) = renderer.Model is { } model
                    ? (loadModel(model), FirstModelId + (uint)_written.Keys.Count(k => k is Guid))
                    : (Primitive(renderer.Mesh), MeshId(renderer.Mesh));
            }
            catch (Exception e) when (e is InvalidDataException or NotSupportedException or IOException
                                          or UnauthorizedAccessException)
            {
                error = $"its model cannot be imported ({e.Message})";
                _written[key] = null;
                return null;
            }
            file.Add(BinChunk.Mesh, id, MeshChunk(data));
            _written[key] = (id, data.Bounds);
            return (id, data.Bounds);
        }
    }

    private static byte[] SceneChunk(BuildScene buildScene, IReadOnlyList<BuildScene> allScenes, Meshes meshes, Dictionary<object, uint> textures,
        BinChunkWriter file, Func<Guid, ImageData?> loadTexture, List<string> warnings, RenderPipeline pipeline,
        ShaderTable shaders)
    {
        Scene scene = buildScene.Scene;
        SceneEnvironment environment = SceneEnvironment.Gather(scene, pipeline);
        var w = new ChunkWriter();
        w.String(buildScene.Name);

        ProceduralSkybox sky = environment.Sky;
        w.U32((uint)sky.SunDisk);
        w.F32(sky.SunSize);
        w.F32(sky.SunSizeConvergence);
        w.F32(sky.AtmosphereThickness);
        w.Vec3(Xyz(ColorSpace.LinearToGamma(sky.SkyTint)));
        w.Vec3(Xyz(sky.GroundColor));
        w.F32(sky.Exposure);
        w.U32((uint)sky.Model);
        w.F32(sky.Brightness);
        w.F32(sky.PlanetRadius);
        w.F32(sky.AtmosphereHeight);
        w.F32(sky.MieCoefficient);
        w.F32(sky.RayleighScaleHeight);
        w.F32(sky.MieScaleHeight);
        w.F32(sky.MieAnisotropy);
        w.Bool(sky.Stars);
        w.Bool(sky.Clouds);
        w.F32(sky.CloudCoverage);
        w.F32(sky.CloudDensity);
        w.F32(sky.CloudAltitude);
        w.F32(sky.CloudThickness);
        w.F32(sky.CloudSize);
        w.F32(sky.CloudDetail);
        w.F32(sky.CloudVariation);
        w.F32(sky.CloudEvolution);
        w.F32(sky.CloudWindSpeed);
        float windAngle = sky.CloudWindDirection * MathF.PI / 180f;
        w.Vec2(new Vector2(MathF.Cos(windAngle), MathF.Sin(windAngle)));
        w.F32(sky.CloudSunIntensity);
        w.F32(sky.CloudAmbientIntensity);
        w.F32(sky.CloudAnisotropy);
        w.I32(sky.CloudSeed);
        w.Vec3(environment.AmbientTop);
        w.Vec3(environment.AmbientHorizon);
        w.Vec3(environment.AmbientBottom);

        IReadOnlyList<Entity> entities = scene.Entities;
        var index = new Dictionary<long, int>();
        for (int i = 0; i < entities.Count; i++)
            index[entities[i].LocalId] = i;
        w.U32((uint)entities.Count);
        foreach (Entity entity in entities)
        {
            w.I32(index.TryGetValue(entity.ParentId, out int parent) ? parent : -1);
            w.Vec3(entity.Transform.Position);
            w.Quat(entity.Transform.Rotation);
            w.Vec3(entity.Transform.Scale);
        }

        var renderers = new List<(int Entity, MeshRenderer Renderer, uint Mesh, Bounds Bounds)>();
        foreach ((int entity, MeshRenderer renderer) in Components<MeshRenderer>(entities))
        {
            if (meshes.Get(renderer, out string? error) is var (mesh, bounds))
                renderers.Add((entity, renderer, mesh, bounds));
            else
                warnings.Add($"{buildScene.Name}: the Mesh Renderer of {entities[entity].Name} is left out: {error}.");
        }
        w.U32((uint)renderers.Count);
        foreach ((int entity, MeshRenderer renderer, uint mesh, Bounds bounds) in renderers)
        {
            w.U32((uint)entity);
            w.U32(mesh);
            w.Vec3(bounds.Min);
            w.Vec3(bounds.Max);
            w.Vec4(renderer.Color);
            w.F32(renderer.Metallic);
            w.F32(renderer.Smoothness);
            w.Bool(renderer.CastShadows);
            w.Bool(renderer.ReceiveShadows);
            uint shaderId = shaders.Id(renderer, $"{buildScene.Name}: the Mesh Renderer of {entities[entity].Name}", out ShaderDefinition? shader);
            w.U32(shaderId);
            if (shader != null)
            {
                w.U32((uint)shader.Params.Count);
                Vector4[] values = shader.ResolveParams(renderer.ShaderParams);
                for (int p = 0; p < shader.Params.Count; p++)
                    w.Vec4(values[p]);
            }
        }

        var lights = Components<Light>(entities);
        w.U32((uint)lights.Count);
        foreach ((int entity, Light light) in lights)
        {
            w.U32((uint)entity);
            w.U32((uint)light.LightType);
            w.Vec3(Xyz(light.Color) * light.Intensity);
            w.F32(light.Range);
            w.F32(light.SpotAngle);
            w.U32((uint)light.Shadows);
            w.F32(light.ShadowStrength);
        }

        var cameras = Components<Camera>(entities);
        w.U32((uint)cameras.Count);
        foreach ((int entity, Camera camera) in cameras)
        {
            w.U32((uint)entity);
            w.F32(camera.FieldOfView);
            w.F32(camera.NearClipPlane);
            w.F32(camera.FarClipPlane);
            w.U32((uint)camera.ClearFlags);
            w.Vec3(Xyz(camera.Background));
        }

        uint TextureId(object key, Func<byte[]> chunk)
        {
            if (!textures.TryGetValue(key, out uint id))
            {
                id = (uint)textures.Count + 1;
                file.Add(BinChunk.Texture, id, chunk());
                textures[key] = id;
            }
            return id;
        }

        uint lut = 0;
        float lutContribution = 0f;
        if (environment.PostProcessing.ColorLookup is { Contribution: > 0f, Texture: { } guid } lookup)
        {
            ImageData? image = loadTexture(guid);
            if (image == null)
                warnings.Add($"{buildScene.Name}: the Color Lookup texture could not be loaded; the effect is left out.");
            else if (image.Width != image.Height * image.Height)
                warnings.Add($"{buildScene.Name}: the Color Lookup texture is {image.Width}×{image.Height}, not a strip of " +
                             "N tiles of N×N; the effect is left out.");
            else
            {
                lut = TextureId(guid, () => TextureChunk(image.Width, image.Height, 4, repeat: false, image.Rgba));
                lutContribution = lookup.Contribution;
            }
        }

        WritePostProcessing(w, environment.PostProcessing, lut, lutContribution,
            type => TextureId(type, () => TextureChunk(FilmGrainNoise.Size, FilmGrainNoise.Size, 1, repeat: true,
                FilmGrainNoise.Generate(type))));

        var flyCameras = Components<FlyCamera>(entities);
        w.U32((uint)flyCameras.Count);
        foreach ((int entity, FlyCamera fly) in flyCameras)
        {
            Vector3 euler = EulerAngles.FromQuaternion(entities[entity].Transform.Rotation);
            w.U32((uint)entity);
            w.F32(fly.MoveSpeed);
            w.F32(fly.LookSpeed);
            w.F32(MathF.Max(fly.FastMultiplier, 1f));
            w.F32(euler.Y);
            w.F32(euler.X);
            w.String(fly.HorizontalAxis);
            w.String(fly.VerticalAxis);
            w.String(fly.LookXAxis);
            w.String(fly.LookYAxis);
            w.String(fly.FastButton);
            w.Bool(fly.RequireRightMouseButton);
        }

        var switchers = new List<(int Entity, SceneSwitcher Switcher, int Scene)>();
        foreach ((int entity, SceneSwitcher switcher) in Components<SceneSwitcher>(entities))
        {
            int target = allScenes.ToList().FindIndex(s => s.Name == switcher.Scene.Trim());
            if (target < 0)
                warnings.Add($"{buildScene.Name}: the Scene Switcher of {entities[entity].Name} loads '{switcher.Scene}', " +
                             "which is not in the build; it is left out.");
            else
                switchers.Add((entity, switcher, target));
        }
        w.U32((uint)switchers.Count);
        foreach ((int entity, SceneSwitcher switcher, int target) in switchers)
        {
            w.U32((uint)entity);
            w.String(switcher.Button);
            w.U32((uint)target);
            w.U32((uint)switcher.Mode);
        }

        foreach (Entity entity in entities)
            w.String(entity.Name);

        // Scripts with their saved field values as JSON gave them; the player converts each to its field's type.
        var scripts = entities
            .SelectMany((e, i) => e.Components.OfType<ScriptComponent>().Select(c => (Entity: i, Component: c)))
            .Where(s => s.Component.ScriptName.Length > 0)
            .ToList();
        w.U32((uint)scripts.Count);
        foreach ((int entity, ScriptComponent script) in scripts)
        {
            w.U32((uint)entity);
            w.String(script.ScriptName);
            var values = script.Fields.Where(f => ScriptValueKind(f.Value) != null).ToList();
            foreach (var skipped in script.Fields.Where(f => ScriptValueKind(f.Value) == null))
                warnings.Add($"{buildScene.Name}: the value of {script.ScriptName}.{skipped.Key} on {entities[entity].Name} " +
                             "is not a number, boolean, string or list of numbers; it is left out.");
            w.U32((uint)values.Count);
            foreach ((string name, JsonElement value) in values)
            {
                w.String(name);
                uint kind = ScriptValueKind(value)!.Value;
                w.U32(kind);
                switch (value.ValueKind)
                {
                    case JsonValueKind.True or JsonValueKind.False:
                        w.Bool(value.GetBoolean());
                        break;
                    case JsonValueKind.String:
                        w.String(value.GetString()!);
                        break;
                    case JsonValueKind.Array:
                        w.U32((uint)value.GetArrayLength());
                        foreach (JsonElement item in value.EnumerateArray())
                            w.String(item.GetRawText());
                        break;
                    default:
                        w.String(value.GetRawText());
                        break;
                }
            }
        }

        // The global shader: its number in SHDR (0: none) and, if there is one, its param values.
        uint screenId = shaders.ScreenId(environment.GlobalShader, buildScene.Name, out ShaderDefinition? screen);
        w.U32(screenId);
        if (screen != null)
        {
            w.U32((uint)screen.Params.Count);
            Vector4[] screenValues = screen.ResolveParams(environment.GlobalShader!.ShaderParams);
            for (int k = 0; k < screen.Params.Count; k++)
                w.Vec4(screenValues[k]);
        }

        // Water (Super Definition Pipeline only: the environment has none otherwise).
        w.U32((uint)environment.Waters.Count);
        foreach (WaterBody body in environment.Waters)
        {
            Water water = body.Water;
            w.F32(body.Level);
            w.Vec2(body.Center);
            w.Vec2(water.Size);
            w.F32(water.WaveHeight);
            w.F32(water.WaveLength);
            w.F32(water.Choppiness);
            w.Vec2(water.WindDirection);
            w.F32(water.DirectionSpread);
            w.F32(water.Speed);
            w.F32(water.RippleStrength);
            w.F32(water.RippleScale);
            w.Vec3(Xyz(water.ShallowColor));
            w.Vec3(Xyz(water.DeepColor));
            w.Vec3(water.Absorption);
            w.F32(water.DepthColorRate);
            w.Bool(water.ReflectionEnabled);
            w.F32(water.ReflectionScale);
            w.F32(water.ReflectionDistortion);
            w.F32(water.RefractionStrength);
            w.F32(water.FresnelF0);
            w.F32(water.SpecularStrength);
            w.F32(water.Shininess);
            w.F32(water.Sparkle);
            w.F32(water.CrestLight);
            w.F32(water.FoamAmount);
            w.F32(water.ShoreFoamWidth);
            w.F32(water.EdgeSoftness);
            w.F32(water.EdgeFade);
        }
        return w.ToArray();
    }

    /// <summary>MH_VALUE_* of mh_data.h: number, bool, string, list of numbers; null for other JSON.</summary>
    private static uint? ScriptValueKind(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Number => 0,
        JsonValueKind.True or JsonValueKind.False => 1,
        JsonValueKind.String => 2,
        JsonValueKind.Array when value.EnumerateArray().All(i => i.ValueKind == JsonValueKind.Number) => 3,
        _ => null,
    };

    /// <summary>The settings of each pass of GLPostProcessor, in the order it runs them.</summary>
    private static void WritePostProcessing(ChunkWriter w, PostProcessStack stack, uint lut, float lutContribution,
        Func<FilmGrainType, uint> grainTexture)
    {
        DepthOfField? dof = stack.DepthOfField is { Mode: not DepthOfFieldMode.Off } d ? d : null;
        w.U32((uint)(dof?.Mode ?? DepthOfFieldMode.Off));
        w.F32(dof?.GaussianStart ?? 0f);
        w.F32(dof != null ? MathF.Max(dof.GaussianEnd, dof.GaussianStart + 0.01f) : 0f);
        w.F32(dof?.GaussianMaxRadius ?? 0f);
        w.Bool(dof?.HighQualitySampling ?? false);
        w.F32(dof?.FocusDistance ?? 0f);
        w.F32(dof != null ? PostProcessMath.LensCoefficient(dof.FocalLength, dof.Aperture, dof.FocusDistance) : 0f);
        Vector2[] kernel = dof != null
            ? PostProcessMath.BokehKernel(dof.BladeCount, dof.BladeCurvature, dof.BladeRotation)
            : new Vector2[BokehKernelSize];
        if (kernel.Length != BokehKernelSize)
            throw new InvalidOperationException($"The bokeh kernel has {kernel.Length} samples, not {BokehKernelSize}.");
        foreach (Vector2 sample in kernel)
            w.Vec2(sample);

        MotionBlur? motion = stack.MotionBlur is { Intensity: > 0f } m ? m : null;
        w.Bool(motion != null);
        w.F32(motion?.Intensity ?? 0f);
        w.F32(motion?.Clamp ?? 0f);
        w.U32((uint)(motion != null ? PostProcessMath.MotionBlurSamples(motion.Quality) : 0));

        PaniniProjection? panini = stack.PaniniProjection is { Distance: > 0f } p ? p : null;
        w.Bool(panini != null);
        w.F32(panini?.Distance ?? 0f);
        w.F32(panini?.CropToFit ?? 0f);

        Bloom? bloom = stack.Bloom is { Intensity: > 0f } b ? b : null;
        float threshold = MathF.Pow(MathF.Max(bloom?.Threshold ?? 0f, 0f), 2.2f);
        w.Bool(bloom != null);
        w.U32(bloom?.Downscale == BloomDownscale.Quarter ? 4u : 2u);
        w.U32((uint)Math.Clamp(bloom?.MaxIterations ?? 1, 1, 16));
        w.F32(threshold);
        w.F32(threshold * 0.5f);
        w.F32(bloom?.Clamp ?? 0f);
        w.F32(0.05f + (0.95f - 0.05f) * Math.Clamp(bloom?.Scatter ?? 0f, 0f, 1f));
        w.Bool(bloom?.HighQualityFiltering ?? false);
        w.F32(bloom?.Intensity ?? 0f);
        w.Vec3(bloom != null ? PostProcessMath.BloomTint(bloom.Tint) : Vector3.One);

        Vignette? vignette = stack.Vignette is { Intensity: > 0f } v ? v : null;
        w.Bool(vignette != null);
        w.Vec3(vignette != null ? Xyz(vignette.Color) : Vector3.Zero);
        w.Vec2(vignette?.Center ?? Vector2.Zero);
        w.F32((vignette?.Intensity ?? 0f) * 3f);
        w.F32((vignette?.Smoothness ?? 0f) * 5f);
        w.Bool(vignette?.Rounded ?? false);

        w.U32(lut);
        w.F32(lutContribution);

        FilmGrain? grain = stack.FilmGrain is { Intensity: > 0f } g ? g : null;
        w.U32(grain != null ? grainTexture(grain.GrainType) : 0u);
        w.F32((grain?.Intensity ?? 0f) * 4f);
        w.F32(grain?.Response ?? 0f);

        List<ShaderUniform> uniforms = PostProcessUniforms.Uber(stack);
        w.U32((uint)uniforms.Count);
        foreach (ShaderUniform uniform in uniforms)
        {
            w.String(uniform.Name);
            w.U32((uint)uniform.Kind);
            w.Vec4(uniform.Value);
        }

        w.Bool(stack.ColorCurves != null);
        if (stack.ColorCurves != null)
            foreach (float value in PostProcessUniforms.BakeCurves(stack.ColorCurves))
                w.F32(value);
    }

    private static MeshData Primitive(PrimitiveMesh mesh) => mesh switch
    {
        PrimitiveMesh.Cube => Primitives.CreateCube(),
        _ => throw new NotSupportedException($"No mesh data for {mesh}."),
    };

    private static byte[] MeshChunk(MeshData data)
    {
        var w = new ChunkWriter();
        w.U32((uint)data.Positions.Length);
        w.U32((uint)data.Indices.Length);
        for (int i = 0; i < data.Positions.Length; i++)
        {
            w.Vec3(data.Positions[i]);
            w.Vec3(data.Normals[i]);
        }
        foreach (uint i in data.Indices)
            w.U32(i);
        return w.ToArray();
    }

    /// <param name="channels">1 (R8) or 4 (RGBA8).</param>
    private static byte[] TextureChunk(int width, int height, int channels, bool repeat, byte[] pixels)
    {
        var w = new ChunkWriter();
        w.U32((uint)width);
        w.U32((uint)height);
        w.U32((uint)channels);
        w.Bool(repeat);
        w.Bytes(pixels);
        return w.ToArray();
    }

    /// <summary>The first component of a kind on each entity, like the editor's renderer uses them.</summary>
    private static List<(int Entity, T Component)> Components<T>(IReadOnlyList<Entity> entities) where T : Component
    {
        var result = new List<(int, T)>();
        for (int i = 0; i < entities.Count; i++)
            if (entities[i].GetComponent<T>() is { } component)
                result.Add((i, component));
        return result;
    }

    private static Vector3 Xyz(Vector4 v) => new(v.X, v.Y, v.Z);
}
