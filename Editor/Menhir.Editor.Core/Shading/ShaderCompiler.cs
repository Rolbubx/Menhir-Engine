using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.RegularExpressions;
using Menhir.Editor.Rendering.OpenGL;

namespace Menhir.Editor.Shading;

/// <summary>
/// The Menhir shader language (<c>.mshader</c>): GLSL for the surface of an object, wrapped in a few
/// declarations. File → Build compiles every shader the game uses into the game's single mesh fragment
/// shader (<see cref="Bundle"/>); the editor does the same with the shaders of the open scenes.
/// <code>
/// shader "Menhir/Transparent"          // optional name
/// mode transparent                     // opaque (default), cutout [threshold] or transparent
/// param float Opacity = 1 range 0 1    // float | vec2 | vec3 | vec4 | color | bool
/// param color Tint = 1 1 1 1
/// functions { float Pulse(float t) { return 0.5 + 0.5 * sin(t); } }
/// surface {
///     albedo = albedo * Tint.rgb;
///     alpha = alpha * Opacity;
/// }
/// </code>
/// In <c>surface</c>, the outputs <c>albedo</c>, <c>alpha</c>, <c>metallic</c>, <c>smoothness</c> and
/// <c>emission</c> start with the Mesh Renderer's values; <c>worldPos</c>, <c>normal</c>, <c>viewDir</c>
/// and <c>time</c> are read-only inputs. Params are read by name.
/// </summary>
public static partial class ShaderCompiler
{
    public const int MaxParams = 16;
    public const string DeclarationsMarker = "//@MSL_DECLARATIONS";
    public const string SurfaceMarker = "//@MSL_SURFACE";
    public const string ScreenDeclarationsMarker = "//@MSL_SCREEN_DECLARATIONS";
    public const string ScreenMarker = "//@MSL_SCREEN";

    private static readonly string[] Reserved =
    [
        "albedo", "alpha", "metallic", "smoothness", "emission", "worldPos", "normal", "viewDir", "time",
        "uShader", "uParam", "uTime", "color", "uv", "resolution", "depth", "uSceneDepth", "uClip", "main", "void", "float", "int", "bool", "vec2", "vec3", "vec4", "mat2", "mat3", "mat4",
        "if", "else", "for", "while", "do", "return", "break", "continue", "discard", "struct", "const", "in", "out",
        "inout", "uniform", "true", "false", "switch", "case", "default", "sampler2D", "layout", "varying", "attribute",
    ];

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]*$")]
    private static partial Regex IdentifierPattern();

    /// <summary>Parses one shader file. <paramref name="fileName"/> names the shader when it has no <c>shader</c> line.</summary>
    /// <exception cref="ShaderCompileException">The source is not valid.</exception>
    public static ShaderDefinition Parse(string source, string fileName)
    {
        string name = Path.GetFileNameWithoutExtension(fileName);
        var mode = ShaderMode.Opaque;
        float cutoff = 0.5f;
        var parameters = new List<ShaderParam>();
        var functions = new StringBuilder();
        string? surface = null, screen = null;
        bool named = false, hasMode = false;

        int pos = 0, line = 1;
        while (true)
        {
            SkipTrivia(source, ref pos, ref line);
            if (pos >= source.Length)
                break;

            int startLine = line;
            string word = ReadWord(source, ref pos);
            if (word.Length == 0)
                throw new ShaderCompileException($"unexpected '{source[pos]}'", line);

            switch (word)
            {
                case "functions" or "surface" or "screen":
                    SkipTrivia(source, ref pos, ref line);
                    if (pos >= source.Length || source[pos] != '{')
                        throw new ShaderCompileException($"'{word}' needs a block: {word} {{ ... }}", line);
                    string body = ReadBlock(source, ref pos, ref line, startLine);
                    if (word == "surface")
                    {
                        if (surface != null)
                            throw new ShaderCompileException("there can be only one surface block", startLine);
                        surface = body;
                    }
                    else if (word == "screen")
                    {
                        if (screen != null)
                            throw new ShaderCompileException("there can be only one screen block", startLine);
                        screen = body;
                    }
                    else
                        functions.AppendLine(body);
                    break;

                case "shader":
                    string rest = ReadLine(source, ref pos, ref line).Trim();
                    if (named)
                        throw new ShaderCompileException("'shader' appears twice", startLine);
                    named = true;
                    name = rest.Trim('"', ' ');
                    if (name.Length == 0)
                        throw new ShaderCompileException("the shader needs a name: shader \"Folder/Name\"", startLine);
                    break;

                case "mode":
                    string[] modeTokens = Tokens(ReadLine(source, ref pos, ref line));
                    if (hasMode)
                        throw new ShaderCompileException("'mode' appears twice", startLine);
                    hasMode = true;
                    (mode, cutoff) = ParseMode(modeTokens, startLine);
                    break;

                case "param":
                    ShaderParam param = ParseParam(Tokens(ReadLine(source, ref pos, ref line)), parameters, startLine);
                    parameters.Add(param);
                    break;

                default:
                    throw new ShaderCompileException(
                        $"unknown '{word}' (expected shader, mode, param, functions or surface)", startLine);
            }
        }

        if (surface == null && screen == null)
            throw new ShaderCompileException("the shader has no surface block (nor a screen block)", 0);
        return new ShaderDefinition
        {
            Name = name,
            Mode = mode,
            Cutoff = cutoff,
            Params = parameters,
            Functions = functions.ToString(),
            Surface = surface ?? "",
            Screen = screen ?? "",
            HasSurface = surface != null,
            HasScreen = screen != null,
        };
    }

    /// <summary>
    /// Compiles shaders into the game's mesh fragment shader: each one becomes a <c>Surface_N</c> function
    /// (N = its index + 1, the value of <c>uShader</c>), and the main function calls the one a draw selects.
    /// </summary>
    public static string Bundle(IReadOnlyList<ShaderDefinition> shaders)
    {
        if (shaders.Count == 0)
            return Shaders.MeshFragment;

        var declarations = new StringBuilder();
        declarations.AppendLine("uniform int uShader;");
        declarations.AppendLine($"uniform vec4 uParam[{MaxParams}];");
        var dispatch = new StringBuilder();
        dispatch.AppendLine("switch (uShader)");
        dispatch.AppendLine("            {");

        for (int i = 0; i < shaders.Count; i++)
        {
            ShaderDefinition shader = shaders[i];
            int id = i + 1;
            declarations.AppendLine($"// {shader.Name}");
            declarations.Append(shader.Functions);
            declarations.AppendLine($"void Surface_{id}(inout vec3 albedo, inout float alpha, inout float metallic, " +
                                    "inout float smoothness, inout vec3 emission, vec3 worldPos, vec3 normal, vec3 viewDir, float time)");
            declarations.AppendLine("{");
            foreach (ShaderParam param in shader.Params)
                declarations.AppendLine("    " + param.Declaration);
            declarations.AppendLine(shader.Surface);
            declarations.AppendLine("}");

            dispatch.AppendLine($"            case {id}:");
            dispatch.AppendLine($"                Surface_{id}(albedo, alpha, metallic, smoothness, emission, vWorldPosition, n, v, uTime);");
            dispatch.AppendLine(shader.Mode switch
            {
                ShaderMode.Opaque => "                alpha = 1.0;",
                ShaderMode.Cutout => "                if (alpha < " + Float(shader.Cutoff) + ") discard;\n                alpha = 1.0;",
                _ => "                alpha = clamp(alpha, 0.0, 1.0);",
            });
            dispatch.AppendLine("                break;");
        }
        dispatch.Append("            }");

        string fragment = Shaders.MeshFragment;
        if (!fragment.Contains(DeclarationsMarker) || !fragment.Contains(SurfaceMarker))
            throw new InvalidOperationException("the mesh fragment shader lost its shader language markers");
        return fragment
            .Replace(DeclarationsMarker, declarations.ToString().TrimEnd())
            .Replace(SurfaceMarker, dispatch.ToString());
    }

    /// <summary>
    /// Compiles a global shader (its screen block) into the post-processing's uber pass: <c>Screen_1</c> runs last,
    /// on the displayed color (0-1, gamma encoded), so it sees the image as the player does.
    /// </summary>
    public static string BundleScreen(ShaderDefinition shader)
    {
        string fragment = PostProcessShaders.Uber;
        if (!fragment.Contains(ScreenDeclarationsMarker) || !fragment.Contains(ScreenMarker))
            throw new InvalidOperationException("the uber shader lost its shader language markers");

        var declarations = new StringBuilder();
        declarations.AppendLine($"uniform vec4 uParam[{MaxParams}];");
        declarations.AppendLine("uniform sampler2D uSceneDepth;   // the scene's depth buffer, unit 5");
        declarations.AppendLine("uniform vec2 uClip;              // the camera's near and far planes");
        declarations.AppendLine("// Distance along the view direction in world units (the far plane for the sky).");
        declarations.AppendLine("float LinearEyeDepth(float d)");
        declarations.AppendLine("{");
        declarations.AppendLine("    float z = d * 2.0 - 1.0;");
        declarations.AppendLine("    return 2.0 * uClip.x * uClip.y / (uClip.y + uClip.x - z * (uClip.y - uClip.x));");
        declarations.AppendLine("}");
        declarations.AppendLine($"// {shader.Name}");
        declarations.Append(shader.Functions);
        declarations.AppendLine("void Screen_1(inout vec3 color, vec2 uv, vec2 resolution, float time, float depth)");
        declarations.AppendLine("{");
        foreach (ShaderParam param in shader.Params)
            declarations.AppendLine("    " + param.Declaration);
        declarations.AppendLine(shader.Screen);
        declarations.AppendLine("}");
        return fragment
            .Replace(ScreenDeclarationsMarker, declarations.ToString().TrimEnd())
            .Replace(ScreenMarker, "Screen_1(encoded, vUV, uScreenSize, uTime, LinearEyeDepth(texture(uSceneDepth, vUV).r));\n            encoded = clamp(encoded, 0.0, 1.0);");
    }

    private static string Float(float value) =>
        value.ToString("0.0#######", CultureInfo.InvariantCulture);

    private static (ShaderMode, float) ParseMode(string[] tokens, int line)
    {
        if (tokens.Length == 0)
            throw new ShaderCompileException("'mode' needs opaque, cutout or transparent", line);
        switch (tokens[0].ToLowerInvariant())
        {
            case "opaque" when tokens.Length == 1:
                return (ShaderMode.Opaque, 0.5f);
            case "transparent" when tokens.Length == 1:
                return (ShaderMode.Transparent, 0.5f);
            case "cutout" when tokens.Length <= 2:
                float cutoff = tokens.Length == 2 ? Number(tokens[1], line) : 0.5f;
                return (ShaderMode.Cutout, Math.Clamp(cutoff, 0f, 1f));
            default:
                throw new ShaderCompileException($"unknown mode '{string.Join(' ', tokens)}' (opaque, cutout [threshold] or transparent)", line);
        }
    }

    private static ShaderParam ParseParam(string[] tokens, List<ShaderParam> existing, int line)
    {
        // param <type> <Name> [= v v v v] [range min max]
        if (tokens.Length < 2)
            throw new ShaderCompileException("a param is: param <type> <Name> [= values] [range min max]", line);
        ShaderParamType type = tokens[0].ToLowerInvariant() switch
        {
            "float" => ShaderParamType.Float,
            "vec2" => ShaderParamType.Vec2,
            "vec3" => ShaderParamType.Vec3,
            "vec4" => ShaderParamType.Vec4,
            "color" => ShaderParamType.Color,
            "bool" => ShaderParamType.Bool,
            _ => throw new ShaderCompileException($"unknown param type '{tokens[0]}' (float, vec2, vec3, vec4, color, bool)", line),
        };

        string name = tokens[1];
        if (!IdentifierPattern().IsMatch(name) || name.StartsWith("gl_", StringComparison.Ordinal) || name.Contains("__"))
            throw new ShaderCompileException($"'{name}' is not a valid param name", line);
        if (Array.IndexOf(Reserved, name) >= 0)
            throw new ShaderCompileException($"'{name}' is reserved, pick another param name", line);
        if (existing.Any(p => p.Name == name))
            throw new ShaderCompileException($"param '{name}' is declared twice", line);
        if (existing.Count == MaxParams)
            throw new ShaderCompileException($"a shader has at most {MaxParams} params", line);

        int count = type switch
        {
            ShaderParamType.Vec2 => 2,
            ShaderParamType.Vec3 => 3,
            ShaderParamType.Vec4 or ShaderParamType.Color => 4,
            _ => 1,
        };
        float[] values = type == ShaderParamType.Color ? [1f, 1f, 1f, 1f] : new float[4];
        float min = 0, max = 0;

        int t = 2;
        if (t < tokens.Length && tokens[t] == "=")
        {
            t++;
            int n = 0;
            while (t < tokens.Length && tokens[t] != "range")
            {
                string token = tokens[t++];
                float v = type == ShaderParamType.Bool && token is "true" or "false"
                    ? (token == "true" ? 1f : 0f)
                    : Number(token, line);
                if (n == 4)
                    throw new ShaderCompileException($"param '{name}' has too many values", line);
                values[n++] = v;
            }
            // A color may give just rgb (alpha stays 1); everything else needs all its components.
            if (n != count && !(type == ShaderParamType.Color && n == 3))
                throw new ShaderCompileException($"param '{name}' needs {count} value(s) after '=', got {n}", line);
        }

        if (t < tokens.Length)
        {
            if (tokens[t] != "range" || t + 3 != tokens.Length || type != ShaderParamType.Float)
                throw new ShaderCompileException("only a float can have 'range min max', and it comes last", line);
            min = Number(tokens[t + 1], line);
            max = Number(tokens[t + 2], line);
            if (max <= min)
                throw new ShaderCompileException($"range of '{name}' needs min < max", line);
        }

        if (type == ShaderParamType.Bool)
            values[0] = values[0] > 0.5f ? 1f : 0f;
        return new ShaderParam(name, type, new Vector4(values[0], values[1], values[2], values[3]), min, max, existing.Count);
    }

    private static float Number(string token, int line) =>
        float.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out float v) && float.IsFinite(v)
            ? v
            : throw new ShaderCompileException($"'{token}' is not a number", line);

    /// <summary>Header line tokens, with the <c>=</c> split off.</summary>
    private static string[] Tokens(string line)
    {
        int comment = line.IndexOf("//", StringComparison.Ordinal);
        if (comment >= 0)
            line = line[..comment];
        return line.Replace("=", " = ").Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
    }

    /// <summary>Skips whitespace and <c>//</c> or <c>/* */</c> comments between declarations.</summary>
    private static void SkipTrivia(string s, ref int pos, ref int line)
    {
        while (pos < s.Length)
        {
            char c = s[pos];
            if (c == '\n')
                line++;
            if (char.IsWhiteSpace(c))
                pos++;
            else if (c == '/' && pos + 1 < s.Length && s[pos + 1] == '/')
                while (pos < s.Length && s[pos] != '\n')
                    pos++;
            else if (c == '/' && pos + 1 < s.Length && s[pos + 1] == '*')
            {
                int end = s.IndexOf("*/", pos + 2, StringComparison.Ordinal);
                if (end < 0)
                    throw new ShaderCompileException("unterminated /* comment", line);
                for (int i = pos; i < end; i++)
                    if (s[i] == '\n')
                        line++;
                pos = end + 2;
            }
            else
                return;
        }
    }

    private static string ReadWord(string s, ref int pos)
    {
        int start = pos;
        while (pos < s.Length && (char.IsLetterOrDigit(s[pos]) || s[pos] == '_'))
            pos++;
        return s[start..pos];
    }

    private static string ReadLine(string s, ref int pos, ref int line)
    {
        int start = pos;
        while (pos < s.Length && s[pos] != '\n')
            pos++;
        string text = s[start..pos];
        if (pos < s.Length)
        {
            pos++;
            line++;
        }
        return text;
    }

    /// <summary>Reads a <c>{ ... }</c> block (the cursor is on the opening brace) and returns what is between the braces.</summary>
    private static string ReadBlock(string s, ref int pos, ref int line, int startLine)
    {
        int start = ++pos;
        int depth = 1;
        while (pos < s.Length)
        {
            char c = s[pos];
            if (c == '\n')
                line++;
            else if (c == '/' && pos + 1 < s.Length && s[pos + 1] == '/')
            {
                while (pos < s.Length && s[pos] != '\n')
                    pos++;
                continue;
            }
            else if (c == '/' && pos + 1 < s.Length && s[pos + 1] == '*')
            {
                int end = s.IndexOf("*/", pos + 2, StringComparison.Ordinal);
                if (end < 0)
                    throw new ShaderCompileException("unterminated /* comment", line);
                for (int i = pos; i < end; i++)
                    if (s[i] == '\n')
                        line++;
                pos = end + 2;
                continue;
            }
            else if (c == '{')
                depth++;
            else if (c == '}' && --depth == 0)
            {
                string body = s[start..pos];
                pos++;
                return body;
            }
            pos++;
        }
        throw new ShaderCompileException("a block is missing its closing '}'", startLine);
    }
}
