namespace Menhir.Editor.Shading;

/// <summary>The shaders every new project starts with (Assets/Shaders), also the starting point to write your own.</summary>
public static class BuiltInShaders
{
    public const string StandardFile = "Standard.mshader";
    public const string TransparentFile = "Transparent.mshader";
    public const string GlowFile = "Glow.mshader";
    public const string ScreenGradeFile = "ScreenGrade.mshader";
    public const string DepthFogFile = "DepthFog.mshader";

    /// <summary>The Mesh Renderer's own look, with a tint and an emission on top.</summary>
    public const string Standard = """
        // Menhir shader: the Mesh Renderer's lit surface, plus a tint and an emissive color.
        shader "Menhir/Standard"
        mode opaque

        param color Tint = 1 1 1 1
        param color Emission = 0 0 0 1
        param float EmissionStrength = 1 range 0 10

        surface {
            albedo = albedo * Tint.rgb;
            emission = Emission.rgb * EmissionStrength;
        }
        """;

    /// <summary>Alpha blended: Opacity fades the object out (1 solid, 0 invisible).</summary>
    public const string Transparent = """
        // Menhir shader: an object that fades with Opacity.
        // Transparent objects are drawn after the opaque ones, far to near, and do not cast shadows.
        shader "Menhir/Transparent"
        mode transparent

        param float Opacity = 0.5 range 0 1
        param color Tint = 1 1 1 1

        surface {
            albedo = albedo * Tint.rgb;
            alpha = alpha * Tint.a * Opacity;
        }
        """;

    /// <summary>Shows what the inputs are for: a pulsing rim light from the view angle and the clock.</summary>
    public const string Glow = """
        // Menhir shader: a pulsing rim light.
        // Inputs (read only): worldPos, normal, viewDir, time. Outputs: albedo, alpha, metallic, smoothness, emission.
        shader "Menhir/Glow"
        mode opaque

        param color GlowColor = 0.2 0.6 1 1
        param float Power = 3 range 0.5 8
        param float PulseSpeed = 2 range 0 10

        functions {
            float Pulse(float t) { return 0.6 + 0.4 * sin(t); }
        }

        surface {
            float rim = pow(1.0 - clamp(dot(normalize(normal), normalize(viewDir)), 0.0, 1.0), Power);
            emission = GlowColor.rgb * rim * Pulse(time * PulseSpeed);
        }
        """;

    /// <summary>A global shader (screen block): put it in a Global Shader component to change the whole image.</summary>
    public const string ScreenGrade = """
        // Menhir global shader: saturation, contrast and a tint over the whole image.
        // Inputs: color (read and write, the displayed 0-1 color), uv, resolution, time.
        shader "Menhir/Screen Grade"

        param float Saturation = 1 range 0 2
        param float Contrast = 1 range 0.5 2
        param color Tint = 1 1 1 1

        screen {
            float gray = dot(color, vec3(0.299, 0.587, 0.114));
            color = mix(vec3(gray), color, Saturation);
            color = (color - 0.5) * Contrast + 0.5;
            color *= Tint.rgb;
        }
        """;

    /// <summary>Uses the depth buffer: fog by distance.</summary>
    public const string DepthFog = """
        // Menhir global shader: fog by distance, from the depth buffer.
        // depth is the distance from the camera in world units (the far plane for the sky).
        shader "Menhir/Depth Fog"

        param color FogColor = 0.6 0.7 0.8 1
        param float Start = 20 range 0 500
        param float End = 150 range 1 1000

        screen {
            float fog = clamp((depth - Start) / max(End - Start, 0.001), 0.0, 1.0);
            color = mix(color, pow(FogColor.rgb, vec3(1.0 / 2.2)), fog);
        }
        """;

    public static IEnumerable<(string File, string Source)> All =>
    [
        (StandardFile, Standard),
        (TransparentFile, Transparent),
        (GlowFile, Glow),
        (ScreenGradeFile, ScreenGrade),
        (DepthFogFile, DepthFog),
    ];
}
