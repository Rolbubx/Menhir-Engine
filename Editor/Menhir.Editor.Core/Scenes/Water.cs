using System.Numerics;
using Menhir.Editor.Inspection;

namespace Menhir.Editor.Scenes;

/// <summary>
/// A body of water, as in the Solcite engine: FFT ocean waves, refraction with absorption, a reflection of the scene and
/// the sky, sun glints, foam on the crests and along the shore. The surface is a rectangle around the entity at its height.
/// Only the Menhir Super Definition Pipeline draws it.
/// </summary>
[ComponentCategory("Rendering")]
[SuperDefinitionOnly]
public sealed class Water : Component
{
    [Tooltip("Width (x) and length (z) of the water, in metres, centred on the entity. Its height is the entity's.")]
    public Vector2 Size { get; set; } = new(200f, 200f);

    // ---- waves ----
    [Range(0, 5)]
    [Tooltip("Height of the waves, in metres.")]
    public float WaveHeight { get; set; } = 0.07f;

    [Min(0.2f)]
    [Tooltip("Distance between crests, in metres.")]
    public float WaveLength { get; set; } = 5f;

    [Range(0, 1)]
    [Tooltip("How much the crests sharpen (and break into foam).")]
    public float Choppiness { get; set; } = 0.4f;

    [Tooltip("Direction the wind (and the waves) go, on x and z.")]
    public Vector2 WindDirection { get; set; } = new(1f, 0.4f);

    [Range(0, 90)]
    [Tooltip("How much the waves stray from the wind direction, in degrees.")]
    public float DirectionSpread { get; set; } = 50f;

    [Min(0)]
    [Tooltip("Speed of the animation.")]
    public float Speed { get; set; } = 1f;

    [Range(0, 2)]
    public float RippleStrength { get; set; } = 0.5f;

    [Range(0.05f, 2)]
    public float RippleScale { get; set; } = 0.4f;

    // ---- colour ----
    [Color]
    public Vector4 ShallowColor { get; set; } = new(0.12f, 0.58f, 0.58f, 1f);

    [Color]
    public Vector4 DeepColor { get; set; } = new(0.02f, 0.14f, 0.24f, 1f);

    [Tooltip("How fast red, green and blue fade with the thickness of the water (per metre).")]
    public Vector3 Absorption { get; set; } = new(0.42f, 0.12f, 0.07f);

    [Min(0)]
    public float DepthColorRate { get; set; } = 0.35f;

    // ---- reflection and refraction ----
    [Tooltip("Reflects the scenery and the sky (costs a second render of the scene). Off: a flat sky colour.")]
    public bool ReflectionEnabled { get; set; } = true;

    [Range(0.25f, 1)]
    [Tooltip("Resolution of the reflection, relative to the screen.")]
    public float ReflectionScale { get; set; } = 0.75f;

    [Range(0, 0.2f)]
    public float ReflectionDistortion { get; set; } = 0.03f;

    [Range(0, 0.3f)]
    public float RefractionStrength { get; set; } = 0.05f;

    [Range(0, 1)]
    [Tooltip("Reflectivity looking straight down (water: 0.02).")]
    public float FresnelF0 { get; set; } = 0.02f;

    [Min(0)]
    public float SpecularStrength { get; set; } = 1f;

    [Min(1)]
    public float Shininess { get; set; } = 300f;

    [Min(0)]
    [Tooltip("Tight, very bright glints of the sun on the small ripples.")]
    public float Sparkle { get; set; } = 1f;

    [Min(0)]
    [Tooltip("Sun shining through the thin tops of the waves.")]
    public float CrestLight { get; set; } = 1f;

    // ---- foam and edges ----
    [Min(0)]
    public float FoamAmount { get; set; } = 0.8f;

    [Min(0)]
    [Tooltip("Width of the foam where the water meets the ground or an object, in metres.")]
    public float ShoreFoamWidth { get; set; } = 0.5f;

    [Min(0)]
    [Tooltip("Depth over which the water fades into the ground at the shore, in metres.")]
    public float EdgeSoftness { get; set; } = 0.25f;

    [Min(0)]
    [Tooltip("Distance over which the water fades out at the border of its rectangle, in metres.")]
    public float EdgeFade { get; set; } = 4f;
}
