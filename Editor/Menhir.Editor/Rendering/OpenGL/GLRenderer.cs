using System.Diagnostics;
using System.Numerics;
using Menhir.Editor.Assets;
using Menhir.Editor.Lighting;
using Menhir.Editor.Mathematics;
using Menhir.Editor.Scenes;
using Silk.NET.OpenGL;

namespace Menhir.Editor.Rendering.OpenGL;

/// <summary>OpenGL 3.3 Core implementation of <see cref="IRenderer"/>.</summary>
public sealed unsafe partial class GLRenderer : IRenderer
{
    private const float OutlineScale = 1.06f;

    private enum Phase
    {
        None,
        Scene,
        Overlays,
    }

    private readonly GL _gl;
    private GLShaderProgram _meshShader;
    // Mesh programs by fragment source: the viewport and the game view may bundle different Menhir shaders.
    private readonly Dictionary<string, GLShaderProgram> _meshPrograms = new();
    private const int MaxMeshPrograms = 6;
    private readonly GLShaderProgram _unlitShader;
    private readonly GLShaderProgram _gridShader;
    private readonly GLShaderProgram _skyShader;
    private readonly GLPostProcessor _postProcessor;
    private readonly GLShadowMaps _shadowMaps;

    // Set by RenderShadows for the frame that follows.
    private MainLightShadows? _mainShadows;
    private AdditionalLightShadows? _additionalShadows;
    private readonly Matrix4x4[] _cascadeMatrices = new Matrix4x4[4];
    private readonly Vector4[] _cascadeSpheres = new Vector4[4];
    private readonly Vector4[] _cascadeRects = new Vector4[4];
    private readonly Matrix4x4[] _sliceMatrices = new Matrix4x4[ShadowSetup.MaxAdditionalSlices];
    private readonly Vector4[] _sliceRects = new Vector4[ShadowSetup.MaxAdditionalSlices];
    private readonly int[] _lightShadowSlice = new int[SceneEnvironment.MaxAdditionalLights];
    private readonly Vector2[] _lightShadowParams = new Vector2[SceneEnvironment.MaxAdditionalLights];
    private readonly uint _gridVao;
    private readonly uint _gridVbo;
    private readonly uint _emptyVao;

    private readonly Vector4[] _lightPositionRange = new Vector4[SceneEnvironment.MaxAdditionalLights];
    private readonly Vector4[] _lightColor = new Vector4[SceneEnvironment.MaxAdditionalLights];
    private readonly Vector4[] _lightDirectionCos = new Vector4[SceneEnvironment.MaxAdditionalLights];
    private readonly float[] _lightCosInner = new float[SceneEnvironment.MaxAdditionalLights];

    private Phase _phase;
    private GLRenderTarget? _target;
    private SceneEnvironment? _environment;
    private ViewParams _view;
    private Matrix4x4 _viewProjection;
    private int _previousFramebuffer;
    private readonly int[] _previousViewport = new int[4];

    // The sky's volumetric clouds: noise textures (rebuilt when the seed changes) and a clock for the wind and the weather.
    private const int CloudShapeUnit = 7, CloudDetailUnit = 8, CloudWeatherUnit = 9;
    private uint _cloudShape, _cloudDetail, _cloudWeather;
    private int _cloudSeed;
    private readonly Stopwatch _cloudClock = Stopwatch.StartNew();
    private double _cloudLastSeconds;
    private float _cloudTime;
    private Vector3 _cloudOffset;

    public GLRenderer(GL gl)
    {
        _gl = gl;
        _meshShader = new GLShaderProgram(gl, Shaders.MeshVertex, Shaders.MeshFragment);
        _meshPrograms[Shaders.MeshFragment] = _meshShader;
        _unlitShader = new GLShaderProgram(gl, Shaders.MeshVertex, Shaders.UnlitFragment);
        _gridShader = new GLShaderProgram(gl, Shaders.GridVertex, Shaders.GridFragment);
        _skyShader = new GLShaderProgram(gl, SkyShaders.Vertex, SkyShaders.Fragment);
        _postProcessor = new GLPostProcessor(gl);
        _shadowMaps = new GLShadowMaps(gl);

        float[] corners = [-1, -1, 1, -1, 1, 1, -1, -1, 1, 1, -1, 1];
        _gridVao = gl.GenVertexArray();
        gl.BindVertexArray(_gridVao);
        _gridVbo = gl.GenBuffer();
        gl.BindBuffer(BufferTargetARB.ArrayBuffer, _gridVbo);
        gl.BufferData<float>(BufferTargetARB.ArrayBuffer, corners, BufferUsageARB.StaticDraw);
        gl.EnableVertexAttribArray(0);
        gl.VertexAttribPointer(0, 2, VertexAttribPointerType.Float, false, 2 * sizeof(float), (void*)0);
        gl.BindVertexArray(0);
        _emptyVao = gl.GenVertexArray();
    }

    public void SetMeshShader(string? fragment)
    {
        if (_phase != Phase.None)
            throw new InvalidOperationException("Set the mesh shader before BeginFrame.");
        fragment ??= Shaders.MeshFragment;
        if (!_meshPrograms.TryGetValue(fragment, out GLShaderProgram? program))
        {
            program = new GLShaderProgram(_gl, Shaders.MeshVertex, fragment);
            if (_meshPrograms.Count >= MaxMeshPrograms)
            {
                foreach ((string source, GLShaderProgram old) in _meshPrograms.ToArray())
                {
                    if (source == Shaders.MeshFragment || old == _meshShader)
                        continue;
                    old.Dispose();
                    _meshPrograms.Remove(source);
                }
            }
            _meshPrograms[fragment] = program;
        }
        _meshShader = program;
    }

    public void SetScreenShader(string? fragment, Vector4[]? shaderParams) =>
        _postProcessor.SetScreenShader(fragment, shaderParams);

    public IRenderTarget CreateRenderTarget(int width, int height) => new GLRenderTarget(_gl, width, height);

    public IMesh CreateMesh(MeshData data) => new GLMesh(_gl, data);

    public ITexture CreateTexture(ImageData image) => new GLTexture(_gl, image);

    public void RenderShadows(SceneEnvironment environment, MainLightShadows? main, AdditionalLightShadows? additional,
        IReadOnlyList<MeshDraw> casters)
    {
        if (_phase != Phase.None)
            throw new InvalidOperationException("Render shadows before BeginFrame.");
        _mainShadows = main;
        _additionalShadows = additional;
        if (main != null || additional != null)
            _shadowMaps.Render(environment, main, additional, casters);
    }

    public void BeginFrame(IRenderTarget target, in ViewParams view, SceneEnvironment environment, Vector3 clearColor)
    {
        if (_phase != Phase.None)
            throw new InvalidOperationException("EndFrame was not called for the previous frame.");
        _phase = Phase.Scene;
        _target = (GLRenderTarget)target;
        _environment = environment;
        _view = view;
        _viewProjection = view.View * view.Projection;

        _gl.GetInteger(GetPName.DrawFramebufferBinding, out _previousFramebuffer);
        _gl.GetInteger(GetPName.Viewport, _previousViewport);

        _gl.BindFramebuffer(FramebufferTarget.Framebuffer, _target.SceneFramebuffer);
        _gl.Viewport(0, 0, (uint)target.Width, (uint)target.Height);
        _gl.Disable(EnableCap.ScissorTest);
        _gl.Enable(EnableCap.DepthTest);
        _gl.DepthFunc(DepthFunction.Less);
        _gl.DepthMask(true);
        _gl.Disable(EnableCap.Blend);

        _gl.ClearColor(clearColor.X, clearColor.Y, clearColor.Z, 1f);
        _gl.Clear(ClearBufferMask.ColorBufferBit | ClearBufferMask.DepthBufferBit);

        SetLighting(environment);
    }

    private void SetLighting(SceneEnvironment environment)
    {
        int count = Math.Min(environment.AdditionalLights.Count, SceneEnvironment.MaxAdditionalLights);
        for (int i = 0; i < count; i++)
        {
            PunctualLight light = environment.AdditionalLights[i];
            _lightPositionRange[i] = new Vector4(light.Position, light.Range);
            _lightColor[i] = new Vector4(light.Color, 1f);
            _lightDirectionCos[i] = new Vector4(light.Direction, light.SpotCosOuter);
            _lightCosInner[i] = light.SpotCosInner;
        }

        _meshShader.Use();
        _meshShader.Set("uToSun", environment.ToSun);
        _meshShader.Set("uSunColor", environment.SunColor);
        _meshShader.Set("uAmbientTop", environment.AmbientTop);
        _meshShader.Set("uAmbientHorizon", environment.AmbientHorizon);
        _meshShader.Set("uAmbientBottom", environment.AmbientBottom);
        _meshShader.Set("uLightCount", count);
        if (count > 0)
        {
            _meshShader.Set("uLightPositionRange", _lightPositionRange.AsSpan(0, count));
            _meshShader.Set("uLightColor", _lightColor.AsSpan(0, count));
            _meshShader.Set("uLightDirectionCos", _lightDirectionCos.AsSpan(0, count));
            _meshShader.Set("uLightCosInner", _lightCosInner.AsSpan(0, count));
        }
        SetShadows(count);
    }

    private void SetShadows(int lightCount)
    {
        // Shadow maps live on units 5 and 6, which the post-processing passes do not use.
        if (_mainShadows is { } main)
        {
            int cascades = main.Cascades.Count;
            for (int i = 0; i < cascades; i++)
            {
                _cascadeMatrices[i] = main.Cascades[i].WorldToShadow;
                _cascadeSpheres[i] = main.CascadeSpheres[i];
                _cascadeRects[i] = main.Cascades[i].AtlasRect;
            }
            _meshShader.Set("uMainShadowOn", 1);
            _meshShader.SetTexture("uMainShadowMap", 5, _shadowMaps.Main.Texture);
            _meshShader.Set("uCascadeCount", cascades);
            _meshShader.Set("uCascadeMatrix", _cascadeMatrices.AsSpan(0, cascades));
            _meshShader.Set("uCascadeSphere", _cascadeSpheres.AsSpan(0, cascades));
            _meshShader.Set("uCascadeRect", _cascadeRects.AsSpan(0, cascades));
            _meshShader.Set("uMainShadowParams", new Vector4(main.Strength, main.Filter, main.MaxDistance, main.FadeBorder));
            _meshShader.Set("uMainShadowTexel", 1f / main.AtlasSize);
        }
        else
        {
            _meshShader.Set("uMainShadowOn", 0);
        }

        if (_additionalShadows is { } additional)
        {
            for (int i = 0; i < additional.Slices.Count; i++)
            {
                _sliceMatrices[i] = additional.Slices[i].WorldToShadow;
                _sliceRects[i] = additional.Slices[i].AtlasRect;
            }
            for (int i = 0; i < lightCount; i++)
            {
                bool has = i < additional.FirstSlice.Length;
                _lightShadowSlice[i] = has ? additional.FirstSlice[i] : -1;
                _lightShadowParams[i] = has ? new Vector2(additional.Strength[i], additional.Filter[i]) : Vector2.Zero;
            }
            _meshShader.Set("uAdditionalShadowOn", 1);
            _meshShader.SetTexture("uAdditionalShadowMap", 6, _shadowMaps.Additional.Texture);
            _meshShader.Set("uSliceMatrix", _sliceMatrices.AsSpan(0, additional.Slices.Count));
            _meshShader.Set("uSliceRect", _sliceRects.AsSpan(0, additional.Slices.Count));
            _meshShader.Set("uAdditionalShadowTexel", 1f / additional.AtlasSize);
            if (lightCount > 0)
            {
                _meshShader.Set("uLightShadowSlice", _lightShadowSlice.AsSpan(0, lightCount));
                _meshShader.Set("uLightShadowParams", _lightShadowParams.AsSpan(0, lightCount));
            }
        }
        else
        {
            _meshShader.Set("uAdditionalShadowOn", 0);
        }
    }

    public void DrawSkybox(ProceduralSkybox sky)
    {
        EnsurePhase(Phase.Scene);
        SceneEnvironment environment = _environment!;

        // At the far plane, behind everything, without writing depth.
        Matrix4x4.Invert(_viewProjection, out Matrix4x4 inverse);
        _gl.Disable(EnableCap.CullFace);
        _gl.DepthMask(false);
        _gl.DepthFunc(DepthFunction.Lequal);

        _skyShader.Use();
        _skyShader.Set("uInverseViewProjection", inverse);
        _skyShader.Set("uToSun", environment.ToSun);
        _skyShader.Set("uSunColor", environment.SunColor);
        _skyShader.Set("uSunDisk", (int)sky.SunDisk);
        _skyShader.Set("uSunSize", sky.SunSize);
        _skyShader.Set("uSunSizeConvergence", sky.SunSizeConvergence);
        _skyShader.Set("uAtmosphereThickness", sky.AtmosphereThickness);
        Vector4 tint = ColorSpace.LinearToGamma(sky.SkyTint);
        _skyShader.Set("uSkyTintGamma", new Vector3(tint.X, tint.Y, tint.Z));
        _skyShader.Set("uGroundColor", new Vector3(sky.GroundColor.X, sky.GroundColor.Y, sky.GroundColor.Z));
        _skyShader.Set("uExposure", sky.Exposure);
        SetNishita(sky);
        SetClouds(sky, environment);
        _gl.BindVertexArray(_emptyVao);
        _gl.DrawArrays(PrimitiveType.Triangles, 0, 3);

        _gl.DepthFunc(DepthFunction.Less);
        _gl.DepthMask(true);
    }

    /// <summary>Uploads the atmosphere of the Nishita model to the sky shader (in use), which ignores it for the Hillaire model.</summary>
    private void SetNishita(ProceduralSkybox sky)
    {
        bool nishita = sky.Model == AtmosphereModel.Nishita;
        _skyShader.Set("uModel", nishita ? 1 : 0);
        if (!nishita)
            return;

        NishitaSky.Air air = NishitaSky.Air.From(sky);
        _skyShader.Set("uBetaR", air.Rayleigh);
        _skyShader.Set("uBetaM", air.Mie);
        _skyShader.Set("uHr", air.RayleighHeight);
        _skyShader.Set("uHm", air.MieHeight);
        _skyShader.Set("uMieG", air.MieG);
        _skyShader.Set("uPlanetRadius", air.PlanetRadius);
        _skyShader.Set("uAtmosphereRadius", air.TopRadius);
        _skyShader.Set("uCameraHeightKm", Math.Clamp(_view.CameraPosition.Y * 0.001f, 0.002f, 50f));   // world units are metres
        _skyShader.Set("uSkyIntensity", air.Intensity);
        _skyShader.Set("uSunDiscBrightness", NishitaSky.Air.SunDiscBrightness(sky));
        _skyShader.Set("uSunRadius", NishitaSky.Air.SunRadius(sky));
        _skyShader.Set("uStars", sky.Stars ? 1 : 0);
    }

    /// <summary>
    /// Uploads the cloud settings of the sky shader (in use) and binds the noise textures. The wind and the weather
    /// advance with the real time between calls, so several views in one frame do not make the clouds run faster.
    /// </summary>
    private void SetClouds(ProceduralSkybox sky, SceneEnvironment environment)
    {
        // Samplers of different types must never share a unit, even when the clouds are off (and the sky draws).
        _skyShader.Set("uCloudShape", CloudShapeUnit);
        _skyShader.Set("uCloudDetail", CloudDetailUnit);
        _skyShader.Set("uCloudWeather", CloudWeatherUnit);
        _skyShader.Set("uClouds", sky.Clouds ? 1 : 0);
        if (!sky.Clouds)
            return;

        double now = _cloudClock.Elapsed.TotalSeconds;
        float delta = (float)Math.Min(now - _cloudLastSeconds, 0.1);   // a long pause is not a jump
        _cloudLastSeconds = now;
        float angle = sky.CloudWindDirection * MathF.PI / 180f;
        _cloudOffset += new Vector3(MathF.Cos(angle), 0f, MathF.Sin(angle)) * (sky.CloudWindSpeed * delta);
        _cloudTime += delta;

        EnsureCloudTextures(sky.CloudSeed);
        BindCloudTexture(CloudShapeUnit, TextureTarget.Texture3D, _cloudShape);
        BindCloudTexture(CloudDetailUnit, TextureTarget.Texture3D, _cloudDetail);
        BindCloudTexture(CloudWeatherUnit, TextureTarget.Texture2D, _cloudWeather);
        _gl.ActiveTexture(TextureUnit.Texture0);

        float thickness = MathF.Max(sky.CloudThickness, 1f);
        _skyShader.Set("uCameraPos", _view.CameraPosition);
        _skyShader.Set("uCloudMin", sky.CloudAltitude);
        _skyShader.Set("uCloudMax", sky.CloudAltitude + thickness);
        _skyShader.Set("uCloudCoverage", Math.Clamp(sky.CloudCoverage, 0f, 1f));
        _skyShader.Set("uCloudDensity", MathF.Max(sky.CloudDensity, 0f));
        _skyShader.Set("uCloudShapeScale", 1f / MathF.Max(sky.CloudSize, 1f));
        _skyShader.Set("uCloudDetailTiling", 6f);
        _skyShader.Set("uCloudDetailStrength", Math.Clamp(sky.CloudDetail, 0f, 0.95f));
        _skyShader.Set("uCloudOffset", _cloudOffset);
        _skyShader.Set("uCloudSteps", 32);
        _skyShader.Set("uCloudLightSteps", 5);
        _skyShader.Set("uCloudSunIntensity", MathF.Max(sky.CloudSunIntensity, 0f));
        _skyShader.Set("uCloudAmbient", environment.AmbientTop * MathF.Max(sky.CloudAmbientIntensity, 0f));
        _skyShader.Set("uCloudAnisotropy", Math.Clamp(sky.CloudAnisotropy, 0f, 0.95f));
        _skyShader.Set("uCloudMaxDistance", 50000f);
        _skyShader.Set("uCloudHaze", 2e-5f);
        _skyShader.Set("uCloudTime", _cloudTime);
        _skyShader.Set("uCloudEvolution", MathF.Max(sky.CloudEvolution, 0f));
        _skyShader.Set("uCloudWeatherScale", 1f / 40000f);
        _skyShader.Set("uCloudVariation", Math.Clamp(sky.CloudVariation, 0f, 1f));
    }

    private void BindCloudTexture(int unit, TextureTarget target, uint texture)
    {
        _gl.ActiveTexture(TextureUnit.Texture0 + unit);
        _gl.BindTexture(target, texture);
    }

    /// <summary>Builds the tileable noise textures of the clouds (once, and again when the seed changes).</summary>
    private void EnsureCloudTextures(int seed)
    {
        if (_cloudShape != 0 && _cloudSeed == seed)
            return;
        DeleteCloudTextures();
        _cloudSeed = seed;
        _cloudShape = CreateCloudVolume(CloudNoise.ShapeSize, CloudNoise.Shape(CloudNoise.ShapeSize, seed));
        _cloudDetail = CreateCloudVolume(CloudNoise.DetailSize, CloudNoise.Detail(CloudNoise.DetailSize, seed + 100));
        byte[] weather = CloudNoise.Weather(CloudNoise.WeatherSize, seed + 200);
        fixed (byte* pixels = weather)
            _cloudWeather = GLTextures.Create2D(_gl, CloudNoise.WeatherSize, CloudNoise.WeatherSize, InternalFormat.R8,
                PixelFormat.Red, PixelType.UnsignedByte, pixels: pixels, wrap: TextureWrapMode.Repeat);
    }

    /// <summary>A repeating, mipmapped <c>size³</c> RGBA8 3D texture.</summary>
    private uint CreateCloudVolume(int size, byte[] rgba)
    {
        uint texture = _gl.GenTexture();
        _gl.BindTexture(TextureTarget.Texture3D, texture);
        _gl.PixelStore(PixelStoreParameter.UnpackAlignment, 1);
        fixed (byte* pixels = rgba)
            _gl.TexImage3D(TextureTarget.Texture3D, 0, InternalFormat.Rgba8, (uint)size, (uint)size, (uint)size, 0,
                PixelFormat.Rgba, PixelType.UnsignedByte, pixels);
        _gl.TexParameter(TextureTarget.Texture3D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.Repeat);
        _gl.TexParameter(TextureTarget.Texture3D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.Repeat);
        _gl.TexParameter(TextureTarget.Texture3D, TextureParameterName.TextureWrapR, (int)TextureWrapMode.Repeat);
        _gl.TexParameter(TextureTarget.Texture3D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Linear);
        _gl.TexParameter(TextureTarget.Texture3D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.LinearMipmapLinear);
        _gl.GenerateMipmap(TextureTarget.Texture3D);
        _gl.BindTexture(TextureTarget.Texture3D, 0);
        return texture;
    }

    private void DeleteCloudTextures()
    {
        if (_cloudShape != 0)
            _gl.DeleteTexture(_cloudShape);
        if (_cloudDetail != 0)
            _gl.DeleteTexture(_cloudDetail);
        if (_cloudWeather != 0)
            _gl.DeleteTexture(_cloudWeather);
        _cloudShape = _cloudDetail = _cloudWeather = 0;
    }

    public void DrawMesh(IMesh mesh, in Matrix4x4 model, in SurfaceParams surface)
    {
        EnsurePhase(Phase.Scene);

        // Inverse-transpose keeps normals perpendicular under non-uniform scale.
        Matrix4x4 normalMatrix = Matrix4x4.Invert(model, out Matrix4x4 inverse)
            ? Matrix4x4.Transpose(inverse)
            : model;

        _gl.Enable(EnableCap.CullFace);
        _gl.CullFace(TriangleFace.Back);
        _gl.FrontFace(_mirrored ? FrontFaceDirection.CW : FrontFaceDirection.Ccw);

        _meshShader.Use();
        _meshShader.Set("uModel", model);
        _meshShader.Set("uNormalMatrix", normalMatrix);
        _meshShader.Set("uViewProjection", _viewProjection);
        _meshShader.Set("uCameraPosition", _view.CameraPosition);
        _meshShader.Set("uClipPlane", _clipPlane);
        _meshShader.Set("uBaseColor", surface.BaseColor);
        _meshShader.Set("uMetallic", surface.Metallic);
        _meshShader.Set("uSmoothness", surface.Smoothness);
        _meshShader.Set("uReceiveShadows", surface.ReceiveShadows ? 1 : 0);
        _meshShader.Set("uTime", (float)_cloudClock.Elapsed.TotalSeconds);
        _meshShader.Set("uShader", surface.Shader);
        if (surface.Shader != 0 && surface.ShaderParams is { } shaderParams)
            _meshShader.Set("uParam", shaderParams.AsSpan());

        if (surface.Transparent)
        {
            _gl.Enable(EnableCap.Blend);
            _gl.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);
            _gl.DepthMask(false);
        }
        ((GLMesh)mesh).Draw();
        if (surface.Transparent)
        {
            _gl.DepthMask(true);
            _gl.Disable(EnableCap.Blend);
        }
    }

    public void PostProcess(PostProcessStack stack, ITexture? colorLookup)
    {
        EnsurePhase(Phase.Scene);
        _postProcessor.Run(_target!, _view, stack, colorLookup as GLTexture);

        // Overlays draw on the displayed image, depth-tested against the scene.
        _gl.BindFramebuffer(FramebufferTarget.Framebuffer, _target!.OutputFramebuffer);
        _gl.Viewport(0, 0, (uint)_target.Width, (uint)_target.Height);
        _gl.Enable(EnableCap.DepthTest);
        _gl.DepthFunc(DepthFunction.Less);
        _phase = Phase.Overlays;
    }

    public void DrawOutline(IMesh mesh, in Matrix4x4 model, Vector4 color)
    {
        EnsurePhase(Phase.Overlays);

        // Inverted hull: a slightly larger copy showing only its back faces,
        // which peek out around the original mesh.
        Matrix4x4 hull = Matrix4x4.CreateScale(OutlineScale) * model;

        _gl.Enable(EnableCap.CullFace);
        _gl.CullFace(TriangleFace.Front);
        _gl.FrontFace(FrontFaceDirection.Ccw);
        _gl.DepthMask(false);

        _unlitShader.Use();
        _unlitShader.Set("uModel", hull);
        _unlitShader.Set("uNormalMatrix", Matrix4x4.Identity);
        _unlitShader.Set("uViewProjection", _viewProjection);
        _unlitShader.Set("uBaseColor", color);
        ((GLMesh)mesh).Draw();

        _gl.CullFace(TriangleFace.Back);
        _gl.DepthMask(true);
    }

    public void DrawGrid()
    {
        EnsurePhase(Phase.Scene);

        _gl.Disable(EnableCap.CullFace);
        _gl.Enable(EnableCap.Blend);
        _gl.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);
        _gl.DepthMask(false);

        // See further when the camera is high above the ground.
        float fadeDistance = 60f + MathF.Abs(_view.CameraPosition.Y) * 10f;

        _gridShader.Use();
        _gridShader.Set("uViewProjection", _viewProjection);
        _gridShader.Set("uCameraPosition", _view.CameraPosition);
        _gridShader.Set("uExtent", fadeDistance);
        _gridShader.Set("uFadeDistance", fadeDistance);
        _gl.BindVertexArray(_gridVao);
        _gl.DrawArrays(PrimitiveType.Triangles, 0, 6);

        _gl.DepthMask(true);
        _gl.Disable(EnableCap.Blend);
    }

    public void EndFrame()
    {
        EnsurePhase(Phase.Overlays);
        _gl.BindVertexArray(0);
        _gl.UseProgram(0);
        _gl.ActiveTexture(TextureUnit.Texture0);
        _gl.Disable(EnableCap.DepthTest);
        _gl.Disable(EnableCap.CullFace);
        _gl.BindFramebuffer(FramebufferTarget.Framebuffer, (uint)_previousFramebuffer);
        _gl.Viewport(_previousViewport[0], _previousViewport[1], (uint)_previousViewport[2], (uint)_previousViewport[3]);
        _target = null;
        _environment = null;
        _mainShadows = null;
        _additionalShadows = null;
        _phase = Phase.None;
    }

    private void EnsurePhase(Phase phase)
    {
        if (_phase != phase)
            throw new InvalidOperationException(phase == Phase.Scene
                ? "Draw the scene between BeginFrame and PostProcess."
                : "Draw overlays between PostProcess and EndFrame.");
    }

    public void Dispose()
    {
        foreach (GLShaderProgram program in _meshPrograms.Values)
            program.Dispose();
        _meshPrograms.Clear();
        _unlitShader.Dispose();
        _gridShader.Dispose();
        _skyShader.Dispose();
        DeleteCloudTextures();
        DisposeWater();
        _postProcessor.Dispose();
        _shadowMaps.Dispose();
        _gl.DeleteVertexArray(_gridVao);
        _gl.DeleteBuffer(_gridVbo);
        _gl.DeleteVertexArray(_emptyVao);
    }
}
