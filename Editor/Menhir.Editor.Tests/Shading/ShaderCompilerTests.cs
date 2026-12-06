using System.Numerics;
using Menhir.Editor.Build;
using Menhir.Editor.Projects;
using Menhir.Editor.Rendering.OpenGL;
using Menhir.Editor.Scenes;
using Menhir.Editor.Shading;

namespace Menhir.Editor.Tests.Shading;

public class ShaderCompilerTests
{
    [Fact]
    public void BuiltInShaders_AllParse()
    {
        foreach ((string file, string source) in BuiltInShaders.All)
        {
            ShaderDefinition shader = ShaderCompiler.Parse(source, file);
            Assert.True(shader.HasSurface || shader.HasScreen);
        }
    }

    [Fact]
    public void Transparent_HasAnOpacityParamWithItsRange()
    {
        ShaderDefinition shader = ShaderCompiler.Parse(BuiltInShaders.Transparent, BuiltInShaders.TransparentFile);

        Assert.Equal("Menhir/Transparent", shader.Name);
        Assert.Equal(ShaderMode.Transparent, shader.Mode);
        ShaderParam opacity = Assert.Single(shader.Params, p => p.Name == "Opacity");
        Assert.Equal(ShaderParamType.Float, opacity.Type);
        Assert.Equal(0.5f, opacity.Default.X);
        Assert.True(opacity.HasRange);
        Assert.Equal((0f, 1f), (opacity.Min, opacity.Max));
    }

    [Fact]
    public void Params_GetOneSlotEachInOrder_AndTheirDefaults()
    {
        ShaderDefinition shader = ShaderCompiler.Parse("""
            param color Tint = 0.5 0.25 1
            param vec3 Offset = 1 2 3
            param bool Flip = true
            param vec2 Tiling = 4 5
            surface { }
            """, "x.mshader");

        Assert.Equal([0, 1, 2, 3], shader.Params.Select(p => p.Slot));
        Assert.Equal(new Vector4(0.5f, 0.25f, 1f, 1f), shader.Params[0].Default); // rgb only: alpha stays 1
        Assert.Equal(new Vector4(1, 2, 3, 0), shader.Params[1].Default);
        Assert.Equal(1f, shader.Params[2].Default.X);
        Assert.Equal(new Vector4(4, 5, 0, 0), shader.Params[3].Default);
    }

    [Fact]
    public void NameDefaultsToTheFileName_AndModeToOpaque()
    {
        ShaderDefinition shader = ShaderCompiler.Parse("surface { alpha = 0.5; }", "Assets/Shaders/Rock.mshader");

        Assert.Equal("Rock", shader.Name);
        Assert.Equal(ShaderMode.Opaque, shader.Mode);
        Assert.Contains("alpha = 0.5;", shader.Surface);
    }

    [Fact]
    public void Cutout_TakesAThreshold()
    {
        ShaderDefinition shader = ShaderCompiler.Parse("mode cutout 0.3\nsurface { }", "x.mshader");

        Assert.Equal(ShaderMode.Cutout, shader.Mode);
        Assert.Equal(0.3f, shader.Cutoff);
    }

    [Fact]
    public void BracesAndCommentsInsideBlocks_DoNotEndThem()
    {
        ShaderDefinition shader = ShaderCompiler.Parse("""
            surface {
                // a } in a comment
                /* and { another */
                if (alpha > 0.0) { albedo = vec3(1.0); }
            }
            """, "x.mshader");

        Assert.Contains("albedo = vec3(1.0);", shader.Surface);
    }

    [Theory]
    [InlineData("param float A = 1\n", "no surface block")]
    [InlineData("surface { ", "closing")]
    [InlineData("surface { }\nsurface { }", "only one surface")]
    [InlineData("param thing A = 1\nsurface { }", "unknown param type")]
    [InlineData("param float A = 1\nparam float A = 2\nsurface { }", "declared twice")]
    [InlineData("param float albedo = 1\nsurface { }", "reserved")]
    [InlineData("param float A = 1 range 2 1\nsurface { }", "min < max")]
    [InlineData("param vec3 A = 1 2\nsurface { }", "needs 3 value")]
    [InlineData("param float A = abc\nsurface { }", "not a number")]
    [InlineData("param vec3 A = 0 0 0 range 0 1\nsurface { }", "only a float")]
    [InlineData("mode shiny\nsurface { }", "unknown mode")]
    [InlineData("bogus\nsurface { }", "unknown 'bogus'")]
    public void InvalidSources_AreRejectedWithAReason(string source, string reason)
    {
        var error = Assert.Throws<ShaderCompileException>(() => ShaderCompiler.Parse(source, "x.mshader"));

        Assert.Contains(reason, error.Message);
    }

    [Fact]
    public void Errors_NameTheirLine()
    {
        var error = Assert.Throws<ShaderCompileException>(() =>
            ShaderCompiler.Parse("shader \"A\"\n\nparam float X = nope\nsurface { }", "x.mshader"));

        Assert.Equal(3, error.Line);
        Assert.StartsWith("line 3:", error.Message);
    }

    [Fact]
    public void MoreThanSixteenParams_AreRejected()
    {
        string source = string.Join('\n', Enumerable.Range(0, 17).Select(i => $"param float P{i} = 0")) + "\nsurface { }";

        Assert.Throws<ShaderCompileException>(() => ShaderCompiler.Parse(source, "x.mshader"));
    }

    [Fact]
    public void ResolveParams_UsesTheOverrides_ThenTheDefaults()
    {
        ShaderDefinition shader = ShaderCompiler.Parse(BuiltInShaders.Transparent, "t.mshader");

        Vector4[] defaults = shader.ResolveParams(null);
        Vector4[] changed = shader.ResolveParams(new Dictionary<string, Vector4> { ["Opacity"] = new(0.9f, 0, 0, 0), ["Missing"] = Vector4.One });

        Assert.Equal(ShaderCompiler.MaxParams, defaults.Length);
        Assert.Equal(0.5f, defaults[0].X);
        Assert.Equal(0.9f, changed[0].X);
    }

    [Fact]
    public void ScreenBlock_MakesAGlobalShader_AndSurfaceBecomesOptional()
    {
        ShaderDefinition shader = ShaderCompiler.Parse(BuiltInShaders.ScreenGrade, "g.mshader");

        Assert.True(shader.HasScreen);
        Assert.False(shader.HasSurface);
        Assert.Contains("color *= Tint.rgb;", shader.Screen);
        Assert.Throws<ShaderCompileException>(() => ShaderCompiler.Parse("param float color = 1\nscreen { }", "x.mshader"));
    }

    [Fact]
    public void BundleScreen_CompilesTheScreenBlockIntoTheUberPass()
    {
        ShaderDefinition shader = ShaderCompiler.Parse(BuiltInShaders.ScreenGrade, "g.mshader");

        string fragment = ShaderCompiler.BundleScreen(shader);

        Assert.DoesNotContain(ShaderCompiler.ScreenDeclarationsMarker, fragment);
        Assert.Contains("void Screen_1(inout vec3 color, vec2 uv, vec2 resolution, float time)", fragment);
        Assert.Contains("float Saturation = uParam[0].x;", fragment);
        Assert.Contains("Screen_1(encoded, vUV, uScreenSize, uTime, LinearEyeDepth(texture(uSceneDepth, vUV).r));", fragment);
        Assert.Contains("uniform sampler2D uSceneDepth;", fragment);
        Assert.DoesNotContain("//@MSL_SCREEN", fragment);
    }

    [Fact]
    public void Bundle_WithoutShaders_IsTheDefaultSurface()
    {
        Assert.Equal(Shaders.MeshFragment, ShaderCompiler.Bundle([]));
    }

    [Fact]
    public void Bundle_GivesEachShaderASurfaceFunctionAndACase()
    {
        ShaderDefinition standard = ShaderCompiler.Parse(BuiltInShaders.Standard, "s.mshader");
        ShaderDefinition transparent = ShaderCompiler.Parse(BuiltInShaders.Transparent, "t.mshader");

        string fragment = ShaderCompiler.Bundle([standard, transparent]);

        Assert.DoesNotContain(ShaderCompiler.DeclarationsMarker, fragment);
        Assert.DoesNotContain(ShaderCompiler.SurfaceMarker, fragment);
        Assert.Contains("void Surface_1(", fragment);
        Assert.Contains("void Surface_2(", fragment);
        Assert.Contains("case 2:", fragment);
        Assert.Contains("uniform vec4 uParam[16];", fragment);
        Assert.Contains("float Opacity = uParam[0].x;", fragment);   // Transparent's first param
        Assert.Contains("vec4 Tint = uParam[1];", fragment);
        // Opaque shaders ignore alpha; transparent ones keep it.
        Assert.Contains("alpha = 1.0;", fragment);
        Assert.Contains("alpha = clamp(alpha, 0.0, 1.0);", fragment);
    }

    [Fact]
    public void Bundle_CutoutDiscardsBelowItsThreshold()
    {
        ShaderDefinition shader = ShaderCompiler.Parse("mode cutout 0.25\nsurface { }", "c.mshader");

        Assert.Contains("if (alpha < 0.25) discard;", ShaderCompiler.Bundle([shader]));
    }

    [Fact]
    public void Bundle_PutsFunctionsBeforeTheSurface()
    {
        ShaderDefinition shader = ShaderCompiler.Parse(BuiltInShaders.Glow, "g.mshader");

        string fragment = ShaderCompiler.Bundle([shader]);

        Assert.True(fragment.IndexOf("float Pulse(", StringComparison.Ordinal) < fragment.IndexOf("void Surface_1(", StringComparison.Ordinal));
    }

    [Fact]
    public void TheMeshFragmentShader_KeepsItsMarkersAsComments()
    {
        // Without Menhir shaders the markers must stay valid GLSL (comments), they are what Bundle fills in.
        Assert.Contains("//" + ShaderCompiler.DeclarationsMarker[2..], Shaders.MeshFragment);
        Assert.Equal(1, Count(Shaders.MeshFragment, ShaderCompiler.DeclarationsMarker));
        Assert.Equal(1, Count(Shaders.MeshFragment, ShaderCompiler.SurfaceMarker));
    }

    private static int Count(string text, string part)
    {
        int count = 0;
        for (int at = text.IndexOf(part, StringComparison.Ordinal); at >= 0; at = text.IndexOf(part, at + part.Length, StringComparison.Ordinal))
            count++;
        return count;
    }

    // ---- File → Build -------------------------------------------------------------------------------

    private static (Scene Scene, MeshRenderer Renderer) SceneWithShader(Guid shader)
    {
        var scene = new Scene();
        var renderer = new MeshRenderer { Shader = shader };
        scene.CreateEntity("Cube").Components.Add(renderer);
        return (scene, renderer);
    }

    private static byte[] Export(Scene scene, Func<Guid, (string FileName, string Source)?> loadShader, List<string>? warnings = null) =>
        GameDataExporter.Export("Test", [new BuildScene("Main", scene)], new RenderingSettings(), new BuildSettings(),
            _ => null, _ => throw new IOException("no models"), warnings ?? [], loadShader: loadShader);

    [Fact]
    public void Export_CompilesTheUsedShadersIntoAShdrChunk_AndWritesTheirParams()
    {
        Guid guid = Guid.NewGuid();
        (Scene scene, MeshRenderer renderer) = SceneWithShader(guid);
        renderer.ShaderParams["Opacity"] = new Vector4(0.8f, 0, 0, 0);

        byte[] file = Export(scene, g => g == guid ? ("Assets/T.mshader", BuiltInShaders.Transparent) : null);

        List<Chunk> chunks = BinChunkReader.Read(file);
        Chunk shaders = Assert.Single(chunks, c => c.Type == BinChunk.Shaders);
        using var reader = new BinaryReader(new MemoryStream(shaders.Data));
        string fragment = ReadString(reader);
        Assert.Contains("void Surface_1(", fragment);
        Assert.Equal(1u, reader.ReadUInt32());
        Assert.Equal("Menhir/Transparent", ReadString(reader));
        Assert.Equal((uint)ShaderMode.Transparent, reader.ReadUInt32());
    }

    [Fact]
    public void Export_WithoutMenhirShaders_WritesNoShdrChunk()
    {
        var scene = new Scene();
        scene.CreateEntity("Cube").Components.Add(new MeshRenderer());

        byte[] file = Export(scene, _ => null);

        Assert.DoesNotContain(BinChunkReader.Read(file), c => c.Type == BinChunk.Shaders);
    }

    [Fact]
    public void Export_AShaderThatDoesNotCompile_FailsTheBuildWithItsFileAndLine()
    {
        Guid guid = Guid.NewGuid();
        (Scene scene, _) = SceneWithShader(guid);

        var error = Assert.Throws<BuildException>(() =>
            Export(scene, _ => ("Assets/Broken.mshader", "param float A = 1\nparam float A = 2\nsurface { }")));

        Assert.Contains("Assets/Broken.mshader", error.Message);
        Assert.Contains("line 2", error.Message);
    }

    [Fact]
    public void Export_AGlobalShader_IsWrittenInShdrAndReferencedByTheScene()
    {
        Guid guid = Guid.NewGuid();
        var scene = new Scene();
        scene.CreateEntity("Look").Components.Add(new GlobalShader { Shader = guid });

        byte[] file = Export(scene, g => g == guid ? ("Assets/G.mshader", BuiltInShaders.ScreenGrade) : null);

        List<Chunk> chunks = BinChunkReader.Read(file);
        Chunk shaders = Assert.Single(chunks, c => c.Type == BinChunk.Shaders);
        using var reader = new BinaryReader(new MemoryStream(shaders.Data));
        ReadString(reader);                       // the mesh fragment shader
        Assert.Equal(0u, reader.ReadUInt32());    // no mesh shaders
        Assert.Equal(1u, reader.ReadUInt32());    // one global shader
        Assert.Contains("void Screen_1(", ReadString(reader));
    }

    [Fact]
    public void Export_AGlobalShaderWithoutScreenBlock_IsLeftOutWithAWarning()
    {
        Guid guid = Guid.NewGuid();
        var scene = new Scene();
        scene.CreateEntity("Look").Components.Add(new GlobalShader { Shader = guid });
        var warnings = new List<string>();

        byte[] file = Export(scene, _ => ("Assets/S.mshader", BuiltInShaders.Standard), warnings);

        Assert.Contains(warnings, w => w.Contains("no screen block"));
        Assert.DoesNotContain(BinChunkReader.Read(file), c => c.Type == BinChunk.Shaders);
    }

    [Fact]
    public void Export_AMissingShaderAsset_FallsBackToTheDefaultSurfaceWithAWarning()
    {
        (Scene scene, _) = SceneWithShader(Guid.NewGuid());
        var warnings = new List<string>();

        byte[] file = Export(scene, _ => null, warnings);

        Assert.Contains(warnings, w => w.Contains("shader asset is missing"));
        Assert.DoesNotContain(BinChunkReader.Read(file), c => c.Type == BinChunk.Shaders);
    }

    private static string ReadString(BinaryReader reader) => System.Text.Encoding.UTF8.GetString(reader.ReadBytes((int)reader.ReadUInt32()));
}
