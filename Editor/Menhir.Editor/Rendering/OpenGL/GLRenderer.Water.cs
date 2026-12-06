using System.Numerics;
using Menhir.Editor.Lighting;
using Menhir.Editor.Oceans;
using Menhir.Editor.Scenes;
using Silk.NET.OpenGL;

namespace Menhir.Editor.Rendering.OpenGL;

/// <summary>Water (Menhir Super Definition Pipeline): the Solcite engine's ocean, see <see cref="WaterShaders"/>.</summary>
public sealed unsafe partial class GLRenderer
{
    /// <summary>What one body of water keeps between frames: its waves, their textures and its reflection.</summary>
    private sealed class WaterState
    {
        public readonly OceanWaves Ocean = new();
        public uint Displacement, Slope;
        public int UploadedVersion = -1;
        public double LastUpdate = double.NegativeInfinity;
        public uint ReflectionFramebuffer, ReflectionColor, ReflectionDepth;
        public int ReflectionWidth, ReflectionHeight;
        public double LastUsed;
    }

    private const int WaterUpdatesPerSecond = 30;

    private readonly Dictionary<Water, WaterState> _waterStates = new();
    private GLShaderProgram? _waterShader;
    private uint _waterVao, _waterVbo, _waterEbo, _waterIndexCount;
    private uint _rippleMap;
    private uint _copyFramebuffer, _copyColor, _copyDepth;
    private int _copyWidth, _copyHeight;
    private Vector4 _clipPlane;
    private bool _mirrored;

    public void DrawWaters(IReadOnlyList<WaterBody> waters, IReadOnlyList<MeshDraw> opaque, ProceduralSkybox sky)
    {
        EnsurePhase(Phase.Scene);
        double now = _cloudClock.Elapsed.TotalSeconds;
        if (waters.Count == 0)
        {
            DropUnusedWaters(now);
            return;
        }
        EnsureWaterResources();

        // Water is hidden from below: there is no underwater view.
        var visible = waters.Where(w => _view.CameraPosition.Y > w.Level + 0.02f).ToList();
        foreach (WaterBody body in visible)
        {
            WaterState state = StateOf(body.Water);
            state.LastUsed = now;
            UpdateOcean(state, body.Water, now);
            if (body.Water.ReflectionEnabled)
                RenderReflection(state, body, opaque, sky);
        }
        DropUnusedWaters(now);
        if (visible.Count == 0)
            return;

        CopyScene();

        _gl.Enable(EnableCap.DepthTest);
        _gl.DepthFunc(DepthFunction.Less);
        _gl.DepthMask(true);
        _gl.Disable(EnableCap.Blend);
        _gl.Enable(EnableCap.CullFace);
        _gl.CullFace(TriangleFace.Back);
        _gl.FrontFace(FrontFaceDirection.Ccw);

        SceneEnvironment environment = _environment!;
        GLShaderProgram shader = _waterShader!;
        shader.Use();
        shader.Set("uView", _view.View);
        shader.Set("uProjection", _view.Projection);
        shader.Set("uViewPos", _view.CameraPosition);
        shader.Set("uNear", _view.Near);
        shader.Set("uFar", _view.Far);
        shader.Set("uSunDir", environment.ToSun);
        shader.Set("uSunColor", environment.SunColor);
        shader.Set("uAmbient", (environment.AmbientTop + environment.AmbientHorizon) * 0.5f);
        shader.Set("uReflection", 0);
        shader.Set("uSceneColor", 1);
        shader.Set("uSceneDepth", 2);
        shader.Set("uRippleMap", 3);
        shader.Set("uOceanDisplacement", 4);
        shader.Set("uOceanSlope", 5);
        shader.SetTexture("uSceneColor", 1, _copyColor);
        shader.SetTexture("uSceneDepth", 2, _copyDepth);
        shader.SetTexture("uRippleMap", 3, _rippleMap);

        foreach (WaterBody body in visible)
        {
            Water water = body.Water;
            WaterState state = _waterStates[water];
            bool reflect = water.ReflectionEnabled && state.ReflectionColor != 0;
            shader.Set("uReflect", reflect ? 1 : 0);
            shader.SetTexture("uReflection", 0, reflect ? state.ReflectionColor : _rippleMap);
            shader.SetTexture("uOceanDisplacement", 4, state.Displacement);
            shader.SetTexture("uOceanSlope", 5, state.Slope);

            Vector2 size = new(MathF.Max(water.Size.X, 1f), MathF.Max(water.Size.Y, 1f));
            Matrix4x4 model = Matrix4x4.CreateScale(size.X, 1f, size.Y) *
                              Matrix4x4.CreateTranslation(body.Center.X - size.X * 0.5f, body.Level, body.Center.Y - size.Y * 0.5f);
            shader.Set("uModel", model);
            shader.Set("uCellSize", size / WaterGrid.Cells);
            shader.Set("uWaterRect", new Vector4(body.Center.X, body.Center.Y, size.X * 0.5f, size.Y * 0.5f));
            shader.Set("uEdgeFade", MathF.Max(water.EdgeFade, 0f));
            shader.Set("uTime", (float)(now * water.Speed));
            shader.Set("uPatchSize", state.Ocean.PatchSize);
            shader.Set("uOceanTexel", state.Ocean.PatchSize / OceanWaves.N);
            shader.Set("uWaveHeight", MathF.Max(water.WaveHeight, 1e-4f));
            shader.Set("uShallowColor", Xyz(water.ShallowColor));
            shader.Set("uDeepColor", Xyz(water.DeepColor));
            shader.Set("uAbsorption", water.Absorption);
            shader.Set("uDepthColorRate", water.DepthColorRate);
            shader.Set("uWind", water.WindDirection);
            shader.Set("uRippleStrength", water.RippleStrength);
            shader.Set("uRippleScale", water.RippleScale);
            shader.Set("uReflectionDistortion", water.ReflectionDistortion);
            shader.Set("uRefractionStrength", water.RefractionStrength);
            shader.Set("uFresnelF0", water.FresnelF0);
            shader.Set("uSpecularStrength", water.SpecularStrength);
            shader.Set("uShininess", MathF.Max(water.Shininess, 1f));
            shader.Set("uSparkle", MathF.Max(water.Sparkle, 0f));
            shader.Set("uCrestLight", MathF.Max(water.CrestLight, 0f));
            shader.Set("uFoamAmount", water.FoamAmount);
            shader.Set("uShoreFoam", water.ShoreFoamWidth);
            shader.Set("uEdgeSoftness", water.EdgeSoftness);

            _gl.BindVertexArray(_waterVao);
            _gl.DrawElements(PrimitiveType.Triangles, _waterIndexCount, DrawElementsType.UnsignedInt, (void*)0);
        }
        _gl.BindVertexArray(0);
        _gl.ActiveTexture(TextureUnit.Texture0);
    }

    private static Vector3 Xyz(Vector4 v) => new(v.X, v.Y, v.Z);

    private WaterState StateOf(Water water)
    {
        if (_waterStates.TryGetValue(water, out WaterState? state))
            return state;
        state = new WaterState
        {
            Displacement = GLTextures.Create2D(_gl, OceanWaves.N, OceanWaves.N, InternalFormat.Rgba16f, PixelFormat.Rgba,
                PixelType.Float, TextureMinFilter.LinearMipmapLinear, wrap: TextureWrapMode.Repeat),
            Slope = GLTextures.Create2D(_gl, OceanWaves.N, OceanWaves.N, InternalFormat.RG16f, PixelFormat.RG,
                PixelType.Float, TextureMinFilter.LinearMipmapLinear, wrap: TextureWrapMode.Repeat),
        };
        _waterStates[water] = state;
        return state;
    }

    private void UpdateOcean(WaterState state, Water water, double now)
    {
        if (now - state.LastUpdate >= 1.0 / WaterUpdatesPerSecond || state.UploadedVersion < 0)
        {
            state.LastUpdate = now;
            state.Ocean.Update((float)(now * water.Speed), water.WaveLength, water.WaveHeight, water.Choppiness,
                water.WindDirection, water.DirectionSpread);
        }
        if (state.Ocean.Version == state.UploadedVersion)
            return;
        state.UploadedVersion = state.Ocean.Version;
        Upload(state.Displacement, PixelFormat.Rgba, state.Ocean.Displacement);
        Upload(state.Slope, PixelFormat.RG, state.Ocean.Slope);
    }

    private void Upload(uint texture, PixelFormat format, float[] data)
    {
        _gl.BindTexture(TextureTarget.Texture2D, texture);
        fixed (float* pixels = data)
            _gl.TexSubImage2D(TextureTarget.Texture2D, 0, 0, 0, OceanWaves.N, OceanWaves.N, format, PixelType.Float, pixels);
        _gl.GenerateMipmap(TextureTarget.Texture2D);
        _gl.BindTexture(TextureTarget.Texture2D, 0);
    }

    /// <summary>Frees the waves and reflection of water not drawn for a few seconds (the other view may be drawing it).</summary>
    private void DropUnusedWaters(double now)
    {
        foreach (Water water in _waterStates.Where(s => now - s.Value.LastUsed > 5.0).Select(s => s.Key).ToList())
        {
            DeleteWater(_waterStates[water]);
            _waterStates.Remove(water);
        }
    }

    private void DeleteWater(WaterState state)
    {
        _gl.DeleteTexture(state.Displacement);
        _gl.DeleteTexture(state.Slope);
        DeleteReflection(state);
    }

    private void DeleteReflection(WaterState state)
    {
        if (state.ReflectionFramebuffer == 0)
            return;
        _gl.DeleteFramebuffer(state.ReflectionFramebuffer);
        _gl.DeleteTexture(state.ReflectionColor);
        _gl.DeleteTexture(state.ReflectionDepth);
        state.ReflectionFramebuffer = state.ReflectionColor = state.ReflectionDepth = 0;
    }

    private void EnsureWaterResources()
    {
        if (_waterShader != null)
            return;
        _waterShader = new GLShaderProgram(_gl, WaterShaders.Vertex, WaterShaders.Fragment);

        (float[] vertices, uint[] indices) = WaterGrid.Build();
        _waterIndexCount = (uint)indices.Length;
        _waterVao = _gl.GenVertexArray();
        _gl.BindVertexArray(_waterVao);
        _waterVbo = _gl.GenBuffer();
        _gl.BindBuffer(BufferTargetARB.ArrayBuffer, _waterVbo);
        _gl.BufferData<float>(BufferTargetARB.ArrayBuffer, vertices, BufferUsageARB.StaticDraw);
        _waterEbo = _gl.GenBuffer();
        _gl.BindBuffer(BufferTargetARB.ElementArrayBuffer, _waterEbo);
        _gl.BufferData<uint>(BufferTargetARB.ElementArrayBuffer, indices, BufferUsageARB.StaticDraw);
        _gl.EnableVertexAttribArray(0);
        _gl.VertexAttribPointer(0, 3, VertexAttribPointerType.Float, false, 3 * sizeof(float), (void*)0);
        _gl.BindVertexArray(0);

        byte[] ripples = WaterNoise.NormalMap();
        fixed (byte* pixels = ripples)
            _rippleMap = GLTextures.Create2D(_gl, WaterNoise.Size, WaterNoise.Size, InternalFormat.Rgba8, PixelFormat.Rgba,
                PixelType.UnsignedByte, TextureMinFilter.LinearMipmapLinear, pixels, TextureWrapMode.Repeat);
        _gl.BindTexture(TextureTarget.Texture2D, _rippleMap);
        _gl.GenerateMipmap(TextureTarget.Texture2D);
        _gl.BindTexture(TextureTarget.Texture2D, 0);
    }

    /// <summary>Copies the scene so far (colour and depth): the water refracts it, and reads its depth, while drawing into the original.</summary>
    private void CopyScene()
    {
        GLRenderTarget target = _target!;
        if (_copyFramebuffer == 0 || _copyWidth != target.Width || _copyHeight != target.Height)
        {
            if (_copyFramebuffer != 0)
            {
                _gl.DeleteFramebuffer(_copyFramebuffer);
                _gl.DeleteTexture(_copyColor);
                _gl.DeleteTexture(_copyDepth);
            }
            _copyWidth = target.Width;
            _copyHeight = target.Height;
            _copyColor = GLTextures.Create2D(_gl, _copyWidth, _copyHeight, InternalFormat.Rgba16f, PixelFormat.Rgba, PixelType.HalfFloat);
            _copyDepth = GLTextures.Create2D(_gl, _copyWidth, _copyHeight, InternalFormat.Depth24Stencil8, PixelFormat.DepthStencil,
                PixelType.UnsignedInt248, TextureMinFilter.Nearest);
            _copyFramebuffer = _gl.GenFramebuffer();
            _gl.BindFramebuffer(FramebufferTarget.Framebuffer, _copyFramebuffer);
            _gl.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0, TextureTarget.Texture2D, _copyColor, 0);
            _gl.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.DepthStencilAttachment, TextureTarget.Texture2D, _copyDepth, 0);
        }

        _gl.BindFramebuffer(FramebufferTarget.ReadFramebuffer, target.SceneFramebuffer);
        _gl.BindFramebuffer(FramebufferTarget.DrawFramebuffer, _copyFramebuffer);
        _gl.BlitFramebuffer(0, 0, _copyWidth, _copyHeight, 0, 0, _copyWidth, _copyHeight,
            ClearBufferMask.ColorBufferBit | ClearBufferMask.DepthBufferBit, BlitFramebufferFilter.Nearest);
        _gl.BindFramebuffer(FramebufferTarget.Framebuffer, target.SceneFramebuffer);
        _gl.Viewport(0, 0, (uint)target.Width, (uint)target.Height);
    }

    /// <summary>Renders the opaque meshes and the sky as seen in a mirror lying in the water plane: the view is reflected
    /// (which flips the winding) and everything under the surface is clipped away.</summary>
    private void RenderReflection(WaterState state, WaterBody body, IReadOnlyList<MeshDraw> opaque, ProceduralSkybox sky)
    {
        GLRenderTarget target = _target!;
        float scale = Math.Clamp(body.Water.ReflectionScale, 0.25f, 1f);
        int width = Math.Max(1, (int)(target.Width * scale)), height = Math.Max(1, (int)(target.Height * scale));
        if (state.ReflectionFramebuffer == 0 || state.ReflectionWidth != width || state.ReflectionHeight != height)
        {
            DeleteReflection(state);
            state.ReflectionWidth = width;
            state.ReflectionHeight = height;
            state.ReflectionColor = GLTextures.Create2D(_gl, width, height, InternalFormat.Rgba16f, PixelFormat.Rgba, PixelType.HalfFloat);
            state.ReflectionDepth = GLTextures.Create2D(_gl, width, height, InternalFormat.Depth24Stencil8, PixelFormat.DepthStencil,
                PixelType.UnsignedInt248, TextureMinFilter.Nearest);
            state.ReflectionFramebuffer = _gl.GenFramebuffer();
            _gl.BindFramebuffer(FramebufferTarget.Framebuffer, state.ReflectionFramebuffer);
            _gl.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0, TextureTarget.Texture2D, state.ReflectionColor, 0);
            _gl.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.DepthStencilAttachment, TextureTarget.Texture2D, state.ReflectionDepth, 0);
        }

        float level = body.Level;
        Matrix4x4 mirror = Matrix4x4.CreateTranslation(0f, -level, 0f) * Matrix4x4.CreateScale(1f, -1f, 1f) *
                           Matrix4x4.CreateTranslation(0f, level, 0f);
        (ViewParams savedView, Matrix4x4 savedViewProjection) = (_view, _viewProjection);
        _view = _view with
        {
            View = mirror * _view.View,
            CameraPosition = new Vector3(_view.CameraPosition.X, 2f * level - _view.CameraPosition.Y, _view.CameraPosition.Z),
        };
        _viewProjection = _view.View * _view.Projection;
        _mirrored = true;
        _clipPlane = new Vector4(0f, 1f, 0f, -(level - 0.03f));

        _gl.BindFramebuffer(FramebufferTarget.Framebuffer, state.ReflectionFramebuffer);
        _gl.Viewport(0, 0, (uint)width, (uint)height);
        _gl.DepthMask(true);
        _gl.Enable(EnableCap.DepthTest);
        _gl.DepthFunc(DepthFunction.Less);
        _gl.Disable(EnableCap.Blend);
        _gl.ClearColor(0f, 0f, 0f, 1f);
        _gl.Clear(ClearBufferMask.ColorBufferBit | ClearBufferMask.DepthBufferBit);

        _gl.Enable(EnableCap.ClipDistance0);
        foreach (MeshDraw draw in opaque)
            if (!draw.Surface.Transparent)
                DrawMesh(draw.Mesh, draw.Model, draw.Surface);
        _gl.Disable(EnableCap.ClipDistance0);
        DrawSkybox(sky);

        _mirrored = false;
        _clipPlane = Vector4.Zero;
        (_view, _viewProjection) = (savedView, savedViewProjection);
        _gl.FrontFace(FrontFaceDirection.Ccw);
        _gl.BindFramebuffer(FramebufferTarget.Framebuffer, target.SceneFramebuffer);
        _gl.Viewport(0, 0, (uint)target.Width, (uint)target.Height);
    }

    private void DisposeWater()
    {
        foreach (WaterState state in _waterStates.Values)
            DeleteWater(state);
        _waterStates.Clear();
        if (_waterShader == null)
            return;
        _waterShader.Dispose();
        _gl.DeleteVertexArray(_waterVao);
        _gl.DeleteBuffer(_waterVbo);
        _gl.DeleteBuffer(_waterEbo);
        _gl.DeleteTexture(_rippleMap);
        if (_copyFramebuffer != 0)
        {
            _gl.DeleteFramebuffer(_copyFramebuffer);
            _gl.DeleteTexture(_copyColor);
            _gl.DeleteTexture(_copyDepth);
        }
    }
}
