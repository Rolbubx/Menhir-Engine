using System.Numerics;

namespace Menhir.Editor.Shading;

/// <summary>How a Menhir shader's surface is blended.</summary>
public enum ShaderMode
{
    /// <summary>Alpha is ignored.</summary>
    Opaque,

    /// <summary>Pixels whose alpha is below <see cref="ShaderDefinition.Cutoff"/> are dropped.</summary>
    Cutout,

    /// <summary>Alpha blended, drawn after the opaque objects, far to near, without writing depth.</summary>
    Transparent,
}

public enum ShaderParamType
{
    Float,
    Vec2,
    Vec3,
    Vec4,

    /// <summary>A vec4 edited as a color; the value is linear.</summary>
    Color,

    /// <summary>A bool, stored as 0 or 1.</summary>
    Bool,
}

/// <summary>A <c>param</c> line: a value the Mesh Renderer sets, read in the surface block by its name.</summary>
/// <param name="Slot">Index in the <c>uParam</c> array the shader reads it from.</param>
public sealed record ShaderParam(string Name, ShaderParamType Type, Vector4 Default, float Min, float Max, int Slot)
{
    public bool HasRange => Max > Min;

    /// <summary>The GLSL declaration that makes the param readable by name.</summary>
    internal string Declaration => Type switch
    {
        ShaderParamType.Float => $"float {Name} = uParam[{Slot}].x;",
        ShaderParamType.Vec2 => $"vec2 {Name} = uParam[{Slot}].xy;",
        ShaderParamType.Vec3 => $"vec3 {Name} = uParam[{Slot}].xyz;",
        ShaderParamType.Bool => $"bool {Name} = uParam[{Slot}].x > 0.5;",
        _ => $"vec4 {Name} = uParam[{Slot}];",
    };
}

/// <summary>A parsed <c>.mshader</c> file (see <see cref="ShaderCompiler"/>).</summary>
public sealed class ShaderDefinition
{
    public required string Name { get; init; }
    public ShaderMode Mode { get; init; }
    public float Cutoff { get; init; } = 0.5f;
    public required IReadOnlyList<ShaderParam> Params { get; init; }

    /// <summary>GLSL declared before the surface function (helper functions).</summary>
    public string Functions { get; init; } = "";

    /// <summary>GLSL body of the surface block (empty without one).</summary>
    public string Surface { get; init; } = "";

    /// <summary>GLSL body of the screen block, a global shader (empty without one).</summary>
    public string Screen { get; init; } = "";

    public bool HasSurface { get; init; }
    public bool HasScreen { get; init; }

    public bool Transparent => Mode == ShaderMode.Transparent;

    /// <summary>The param values of a Mesh Renderer: its own, or the defaults.</summary>
    public Vector4[] ResolveParams(IReadOnlyDictionary<string, Vector4>? overrides)
    {
        var values = new Vector4[ShaderCompiler.MaxParams];
        foreach (ShaderParam param in Params)
            values[param.Slot] = overrides != null && overrides.TryGetValue(param.Name, out Vector4 v) ? v : param.Default;
        return values;
    }
}

public sealed class ShaderCompileException(string message, int line) : Exception(line > 0 ? $"line {line}: {message}" : message)
{
    public int Line { get; } = line;
}
