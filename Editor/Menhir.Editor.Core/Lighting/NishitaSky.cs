using System.Numerics;
using Menhir.Editor.Mathematics;
using Menhir.Editor.Scenes;

namespace Menhir.Editor.Lighting;

/// <summary>
/// The Solcite engine's sky (<see cref="AtmosphereModel.Nishita"/>): single scattering with Rayleigh (air) and Mie (haze)
/// particles, after Nishita et al. 1993. Lengths are in kilometres. The skybox shader runs the same computation per
/// pixel (<c>NishitaAtmosphere</c> in <see cref="Rendering.OpenGL.SkyShaders"/>); this C# copy gives the scene's ambient
/// light and the sun's tint, and the game player has a third one (<c>mh_sky.c</c>). Keep them in sync.
/// </summary>
public static class NishitaSky
{
    private const int ViewSteps = 16;
    private const int LightSteps = 8;
    private const float CameraHeightKm = 0.002f;
    private const float MieExtinctionFactor = 1.1f;
    private const float GroundLight = 0.07f;
    private const float DiscBrightness = 35f;
    private const float DefaultAngularRadiusDegrees = 0.53f;

    /// <summary>Rayleigh scattering per km at sea level for red, green and blue: what makes the sky blue.</summary>
    private static readonly Vector3 RayleighCoefficient = new(5.8e-3f, 13.5e-3f, 33.1e-3f);

    /// <summary>The sky's settings, as the shader gets them.</summary>
    public readonly record struct Air(Vector3 Rayleigh, float Mie, float RayleighHeight, float MieHeight, float MieG,
        float PlanetRadius, float TopRadius, float Intensity, Vector3 Ground)
    {
        public static Air From(ProceduralSkybox sky)
        {
            // The tint shifts the wavelengths the air scatters (gray: the neutral air), as in the Hillaire model.
            Vector4 gamma = ColorSpace.LinearToGamma(sky.SkyTint);
            Vector3 tint = new(gamma.X, gamma.Y, gamma.Z);
            Vector3 w = Vector3.Lerp(new Vector3(0.5f), new Vector3(0.8f), Vector3.One - tint);
            Vector3 ratio = new Vector3(0.65f) / w;
            Vector3 shift = new(Pow4(ratio.X), Pow4(ratio.Y), Pow4(ratio.Z));
            float planet = MathF.Max(sky.PlanetRadius, 100f);
            return new Air(RayleighCoefficient * shift * sky.AtmosphereThickness,
                MathF.Max(sky.MieCoefficient, 0f) * sky.AtmosphereThickness,
                MathF.Max(sky.RayleighScaleHeight, 0.01f), MathF.Max(sky.MieScaleHeight, 0.01f),
                Math.Clamp(sky.MieAnisotropy, 0f, 0.99f), planet, planet + MathF.Max(sky.AtmosphereHeight, 1f),
                MathF.Max(sky.Brightness, 0f) * sky.Exposure, new Vector3(sky.GroundColor.X, sky.GroundColor.Y, sky.GroundColor.Z));
        }

        /// <summary>Angular radius of the sun's disc in radians (from <see cref="ProceduralSkybox.SunSize"/>: 0.04 is 0.53°).</summary>
        public static float SunRadius(ProceduralSkybox sky) =>
            DefaultAngularRadiusDegrees * MathF.Max(sky.SunSize, 0.001f) / 0.04f * MathF.PI / 180f;

        /// <summary>Brightness of the sun's disc (0 when the sky shows none).</summary>
        public static float SunDiscBrightness(ProceduralSkybox sky) => sky.SunDisk == SunDisk.None ? 0f : DiscBrightness;
    }

    /// <summary>Fraction of the sunlight that reaches the ground, per colour channel (zero below the horizon).</summary>
    public static Vector3 SunTransmittance(ProceduralSkybox sky, Vector3 toSun)
    {
        Air air = Air.From(sky);
        var origin = new Vector3(0f, air.PlanetRadius + CameraHeightKm, 0f);
        if (RaySphere(origin, toSun, air.PlanetRadius, out float p0, out _) && p0 > 0f)
            return Vector3.Zero;
        if (!RaySphere(origin, toSun, air.TopRadius, out _, out float top))
            return Vector3.One;

        const int steps = 64;
        float ds = top / steps;
        float odR = 0f, odM = 0f;
        for (int i = 0; i < steps; i++)
        {
            float h = (origin + toSun * (ds * (i + 0.5f))).Length() - air.PlanetRadius;
            odR += MathF.Exp(-h / air.RayleighHeight) * ds;
            odM += MathF.Exp(-h / air.MieHeight) * ds;
        }
        return Exp(-(air.Rayleigh * odR + new Vector3(air.Mie * MieExtinctionFactor * odM)));
    }

    /// <summary>
    /// The sky's color along <paramref name="dir"/> (no sun disc, stars or clouds), linear HDR, exposure included.
    /// Below the horizon it is the ground.
    /// </summary>
    public static Vector3 Evaluate(ProceduralSkybox sky, Vector3 dir, Vector3 toSun)
    {
        Air air = Air.From(sky);
        var origin = new Vector3(0f, air.PlanetRadius + CameraHeightKm, 0f);
        if (!RaySphere(origin, dir, air.TopRadius, out float t0, out float t1))
            return Vector3.Zero;
        t0 = MathF.Max(t0, 0f);
        bool hitsPlanet = RaySphere(origin, dir, air.PlanetRadius, out float p0, out _) && p0 > 0f;
        float tMax = hitsPlanet ? p0 : t1;

        float mu = Vector3.Dot(dir, toSun);
        float g = air.MieG;
        float phaseR = 3f / (16f * MathF.PI) * (1f + mu * mu);
        float phaseM = 3f / (8f * MathF.PI) * ((1f - g * g) * (1f + mu * mu)) /
                       ((2f + g * g) * MathF.Pow(1f + g * g - 2f * g * mu, 1.5f));

        float ds = (tMax - t0) / ViewSteps;
        float odR = 0f, odM = 0f;
        Vector3 sumR = Vector3.Zero, sumM = Vector3.Zero;
        for (int i = 0; i < ViewSteps; i++)
        {
            Vector3 pos = origin + dir * (t0 + ds * (i + 0.5f));
            float h = pos.Length() - air.PlanetRadius;
            float hr = MathF.Exp(-h / air.RayleighHeight) * ds;
            float hm = MathF.Exp(-h / air.MieHeight) * ds;
            odR += hr;
            odM += hm;

            if (RaySphere(pos, toSun, air.PlanetRadius, out float s0, out _) && s0 > 0f)
                continue; // in the planet's shadow
            RaySphere(pos, toSun, air.TopRadius, out _, out float l1);

            float lds = l1 / LightSteps;
            float lodR = 0f, lodM = 0f;
            for (int j = 0; j < LightSteps; j++)
            {
                float lh = (pos + toSun * (lds * (j + 0.5f))).Length() - air.PlanetRadius;
                lodR += MathF.Exp(-lh / air.RayleighHeight) * lds;
                lodM += MathF.Exp(-lh / air.MieHeight) * lds;
            }

            Vector3 attenuation = Exp(-(air.Rayleigh * (odR + lodR) + new Vector3(air.Mie * MieExtinctionFactor * (odM + lodM))));
            sumR += attenuation * hr;
            sumM += attenuation * hm;
        }

        Vector3 color = (sumR * air.Rayleigh * phaseR + sumM * air.Mie * phaseM) * air.Intensity;
        if (hitsPlanet)
        {
            // Rough ground: its color lit by the sun and the sky, dimmed by the air in between.
            Vector3 transmittance = Exp(-(air.Rayleigh * odR + new Vector3(air.Mie * MieExtinctionFactor * odM)));
            float daylight = Smoothstep(-0.1f, 0.3f, toSun.Y);
            color += air.Ground * transmittance * air.Intensity * GroundLight * daylight;
        }
        return color;
    }

    private static float Smoothstep(float a, float b, float x)
    {
        float t = Math.Clamp((x - a) / (b - a), 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    private static float Pow4(float x) => x * x * x * x;

    private static Vector3 Exp(Vector3 v) => new(MathF.Exp(v.X), MathF.Exp(v.Y), MathF.Exp(v.Z));

    private static bool RaySphere(Vector3 origin, Vector3 dir, float radius, out float t0, out float t1)
    {
        float b = Vector3.Dot(origin, dir);
        float c = Vector3.Dot(origin, origin) - radius * radius;
        float discriminant = b * b - c;
        if (discriminant < 0f)
        {
            t0 = t1 = 0f;
            return false;
        }
        float s = MathF.Sqrt(discriminant);
        t0 = -b - s;
        t1 = -b + s;
        return true;
    }
}
