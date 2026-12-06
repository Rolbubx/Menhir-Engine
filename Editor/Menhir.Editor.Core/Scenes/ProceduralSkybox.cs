using System.Numerics;
using Menhir.Editor.Inspection;
using Menhir.Editor.Mathematics;
using Menhir.Editor.Projects;

namespace Menhir.Editor.Scenes;

public enum SunDisk
{
    None,
    Simple,
    HighQuality,
}

/// <summary>The scattering model behind the sky.</summary>
public enum AtmosphereModel
{
    /// <summary>Hillaire's atmosphere (Rayleigh, Mie and ozone layers, multiple scattering, a lit ground), as in Unity's procedural sky.</summary>
    Hillaire,

    /// <summary>
    /// The Solcite engine's sky: single scattering (Nishita 1993) with Rayleigh and Mie particles, an adjustable planet and
    /// air, the camera's altitude, stars, and a sun that the air reddens.
    /// </summary>
    Nishita,
}

/// <summary>
/// Semi-physical sky (Rayleigh and Mie scattering of the sun's light), with the same settings
/// and defaults as Unity's Skybox/Procedural, the default sky of URP. Its sun follows the
/// scene's first directional light. Scenes without this component use the defaults.
/// The sky also lights the scene (ambient light), scaled by <see cref="AmbientIntensity"/>.
/// </summary>
[ComponentCategory("Rendering")]
public sealed class ProceduralSkybox : Component
{
    [SuperDefinitionOnly]
    [Tooltip("Hillaire: Unity-like sky with ozone and multiple scattering. Nishita: the Solcite engine's sky, with an adjustable atmosphere and stars.")]
    public AtmosphereModel Model { get; set; } = AtmosphereModel.Nishita;

    public SunDisk SunDisk { get; set; } = SunDisk.HighQuality;

    [Range(0, 1)]
    public float SunSize { get; set; } = 0.04f;

    [Range(1, 10)]
    public float SunSizeConvergence { get; set; } = 5f;

    [Range(0, 5)]
    public float AtmosphereThickness { get; set; } = 1f;

    [Color]
    public Vector4 SkyTint { get; set; } = ColorSpace.GammaToLinear(new Vector4(0.5f, 0.5f, 0.5f, 1f));

    [Color]
    public Vector4 GroundColor { get; set; } = ColorSpace.GammaToLinear(new Vector4(0.369f, 0.349f, 0.341f, 1f));

    [Range(0, 8)]
    public float Exposure { get; set; } = 1.3f;

    [Range(0, 8)]
    [Tooltip("Strength of the ambient light coming from the sky.")]
    public float AmbientIntensity { get; set; } = 1f;

    // ---- Nishita model only ------------------------------------------------------------------------

    [SuperDefinitionOnly]
    [Range(0, 60)]
    [Tooltip("Nishita: brightness of the scattered light (before Exposure).")]
    public float Brightness { get; set; } = 15.4f;

    [SuperDefinitionOnly]
    [Range(1000, 10000)]
    [Tooltip("Nishita: radius of the planet in km.")]
    public float PlanetRadius { get; set; } = 6360f;

    [SuperDefinitionOnly]
    [Range(10, 200)]
    [Tooltip("Nishita: height of the atmosphere in km.")]
    public float AtmosphereHeight { get; set; } = 60f;

    [SuperDefinitionOnly]
    [Range(0, 0.2f)]
    [Tooltip("Nishita: Mie scattering per km at sea level (haze and dust: higher is hazier, whiter around the sun).")]
    public float MieCoefficient { get; set; } = 21e-3f;

    [SuperDefinitionOnly]
    [Range(1, 20)]
    [Tooltip("Nishita: how fast the air thins out with height, in km.")]
    public float RayleighScaleHeight { get; set; } = 7.994f;

    [SuperDefinitionOnly]
    [Range(0.1f, 5)]
    [Tooltip("Nishita: how fast the haze thins out with height, in km.")]
    public float MieScaleHeight { get; set; } = 1.2f;

    [SuperDefinitionOnly]
    [Range(0, 0.99f)]
    [Tooltip("Nishita: how strongly the haze scatters towards the sun (0 evenly).")]
    public float MieAnisotropy { get; set; } = 0.76f;

    [SuperDefinitionOnly]
    [Tooltip("Nishita: stars in the night sky.")]
    public bool Stars { get; set; } = true;

    [SuperDefinitionOnly]
    [Range(0, 1)]
    [Tooltip("Nishita: faint moon and starlight added to the ambient light when the sky is dark.")]
    public float NightAmbient { get; set; } = 0.04f;

    // ---- volumetric clouds -------------------------------------------------------------------------
    // A slab of 3D noise that the sky shader ray-marches (distances in metres, world space), lit by
    // the sun and the sky's ambient light and drifting with the wind. Camera above the slab: no clouds.

    [SuperDefinitionOnly]
    [Tooltip("Volumetric clouds, ray-marched in the sky: lit by the sun, self-shadowed, drifting with the wind.")]
    public bool Clouds { get; set; } = true;

    [SuperDefinitionOnly]
    [Range(0, 1)]
    [Tooltip("How much of the sky is covered: 0 clear, 1 overcast.")]
    public float CloudCoverage { get; set; } = 0.5f;

    [SuperDefinitionOnly]
    [Range(0, 4)]
    [Tooltip("Thickness of the cloud material: higher is darker and more opaque.")]
    public float CloudDensity { get; set; } = 1f;

    [SuperDefinitionOnly]
    [Range(100, 8000)]
    [Tooltip("Height of the cloud base above the ground, in metres.")]
    public float CloudAltitude { get; set; } = 1500f;

    [SuperDefinitionOnly]
    [Range(100, 8000)]
    [Tooltip("Height of the cloud layer, in metres.")]
    public float CloudThickness { get; set; } = 2500f;

    [SuperDefinitionOnly]
    [Range(1000, 30000)]
    [Tooltip("Size of one tile of the base noise, in metres: smaller gives more, smaller clouds.")]
    public float CloudSize { get; set; } = 9000f;

    [SuperDefinitionOnly]
    [Range(0, 1)]
    [Tooltip("How strongly the fine detail erodes the edges of the clouds: 0 is smooth blobs.")]
    public float CloudDetail { get; set; } = 0.55f;

    [SuperDefinitionOnly]
    [Range(0, 1)]
    [Tooltip("How much the cover and the height of the clouds change from place to place: 0 is the same everywhere.")]
    public float CloudVariation { get; set; } = 0.6f;

    [SuperDefinitionOnly]
    [Range(0, 5)]
    [Tooltip("How fast the weather and the cloud shapes change by themselves: 0 is only drifting with the wind.")]
    public float CloudEvolution { get; set; } = 1f;

    [SuperDefinitionOnly]
    [Range(0, 200)]
    [Tooltip("Wind speed in metres per second: 0 freezes the clouds.")]
    public float CloudWindSpeed { get; set; } = 12f;

    [SuperDefinitionOnly]
    [Range(0, 360)]
    [Tooltip("Wind direction in degrees on the ground plane: 0 blows towards +X, 90 towards +Z.")]
    public float CloudWindDirection { get; set; } = 14f;

    [SuperDefinitionOnly]
    [Range(0, 4)]
    [Tooltip("Strength of the sun's light on the clouds.")]
    public float CloudSunIntensity { get; set; } = 1.8f;

    [SuperDefinitionOnly]
    [Range(0, 4)]
    [Tooltip("Strength of the sky's ambient light on the clouds (their shaded sides).")]
    public float CloudAmbientIntensity { get; set; } = 1.5f;

    [SuperDefinitionOnly]
    [Range(0, 0.95f)]
    [Tooltip("Forward scattering of the droplets: higher gives a brighter silver lining towards the sun.")]
    public float CloudAnisotropy { get; set; } = 0.6f;

    [SuperDefinitionOnly]
    [Tooltip("Changes the noise and the weather pattern.")]
    public int CloudSeed { get; set; } = 1337;

    /// <summary>
    /// This sky as the pipeline renders it: the Menhir Universal Pipeline has the Hillaire sky without clouds, whatever
    /// the Nishita and cloud settings say (they are kept in the scene for when the project moves to the Super Definition one).
    /// </summary>
    public ProceduralSkybox ForPipeline(RenderPipeline pipeline)
    {
        if (pipeline == RenderPipeline.SuperDefinition)
            return this;
        var universal = (ProceduralSkybox)MemberwiseClone();
        universal.Model = AtmosphereModel.Hillaire;
        universal.Clouds = false;
        return universal;
    }
}
