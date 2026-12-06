using System.Numerics;
using Menhir.Editor.Mathematics;
using Menhir.Editor.Scenes;

namespace Menhir.Editor.Lighting;

/// <summary>
/// The physically based sky: single scattering through an Earth-sized atmosphere with Rayleigh (air),
/// Mie (haze) and ozone layers, integrated along the view ray with the sun's light attenuated on its way
/// in (and cut by the planet's shadow), plus a cheap multiple-scattering term so twilight and the shadowed
/// side of the sky do not go black. The constants are those of Hillaire's "A Scalable and Production Ready
/// Sky and Atmosphere Rendering Technique" (2020); distances are in kilometres.
/// The skybox shader (<see cref="Rendering.OpenGL.SkyShaders"/>) runs the same computation per pixel; this C#
/// copy gives the ambient light of the scene and is what the unit tests check. Keep them in sync.
/// </summary>
public static class SkyModel
{
    private const float PlanetRadius = 6360f;
    private const float AtmosphereRadius = 6420f;
    private const float CameraHeight = 0.002f;

    // Scattering and absorption per km at sea level.
    private static readonly Vector3 RayleighScattering = new(5.802e-3f, 13.558e-3f, 33.1e-3f);
    private const float RayleighHeight = 8f;
    private const float MieScattering = 3.996e-3f;
    private const float MieExtinction = 4.44e-3f;
    private const float MieHeight = 1.2f;
    private const float MieG = 0.8f;
    private static readonly Vector3 OzoneAbsorption = new(0.650e-3f, 1.881e-3f, 0.085e-3f);
    private const float OzoneCenter = 25f;
    private const float OzoneHalfWidth = 15f;

    /// <summary>Sun irradiance: tuned so the default sky is about as bright as Unity's procedural sky.</summary>
    private const float SunIrradiance = 6.5f;
    /// <summary>How much of the extinction the multiple-scattering term sees (light that scattered on its way).</summary>
    private const float MultiScatterExtinction = 0.2f;
    private const float MultiScatterStrength = 0.9f;

    /// <summary>How bright the ground is next to the sky (the sun alone would make it much brighter than Unity's).</summary>
    private const float GroundLight = 0.35f;

    /// <summary>How much of the Nishita sky's average color becomes ambient light.</summary>
    private const float NishitaAmbientScale = 0.6f;

    /// <summary>Linear color of the night ambient floor.</summary>
    private static readonly Vector3 NightAmbientColor = new(0.10f, 0.17f, 0.60f);

    private const int ViewSamples = 24;
    private const int SunSamples = 6;
    private const float SkyGroundThreshold = 0.02f;
    private const float MaxGroundDistance = 200f;

    /// <summary>
    /// Sky color seen along <paramref name="direction"/> (from the camera, normalized), without the sun disk.
    /// <paramref name="toSun"/> points towards the sun.
    /// </summary>
    public static Vector3 Evaluate(ProceduralSkybox sky, Vector3 direction, Vector3 toSun)
    {
        if (sky.Model == AtmosphereModel.Nishita)
            return NishitaSky.Evaluate(sky, direction, toSun);
        Scatter(sky, direction, toSun, out Vector3 skyColor, out Vector3 groundColor, out _);
        // Blend sky and ground over a thin band at the horizon.
        float t = Math.Clamp(-direction.Y / SkyGroundThreshold, 0f, 1f);
        return Vector3.Lerp(skyColor, groundColor, t);
    }

    /// <summary>The scattering integrals for one view direction, as in the skybox shader.</summary>
    /// <param name="sunColor">Color of the sun disk (before its shape is applied).</param>
    public static void Scatter(ProceduralSkybox sky, Vector3 eyeRay, Vector3 toSun,
        out Vector3 skyColor, out Vector3 groundColor, out Vector3 sunColor)
    {
        Atmosphere atmosphere = Atmosphere.From(sky);
        Vector3 cameraPos = new(0, PlanetRadius + CameraHeight, 0);

        // Looking at the sky (below the horizon: its edge, whose color the ground blends into).
        Vector3 skyRay = eyeRay.Y >= 0f ? eyeRay : HorizonRay(eyeRay);
        float skyDistance = RayAtmosphere(cameraPos, skyRay);
        (Vector3 skyLight, Vector3 skyTransmittance) = March(atmosphere, cameraPos, skyRay, skyDistance, toSun);
        skyColor = sky.Exposure * SunIrradiance * skyLight;
        sunColor = SunDiskFactor(sky) * Vector3.Clamp(skyTransmittance, Vector3.Zero, Vector3.One);

        if (eyeRay.Y >= 0f)
        {
            groundColor = skyColor;
            return;
        }

        // Looking down: the ground, lit by the sun and the sky, seen through the air in between.
        float distance = Math.Min(CameraHeight / -eyeRay.Y, MaxGroundDistance);
        Vector3 hit = cameraPos + eyeRay * distance;
        (Vector3 groundLight, Vector3 groundTransmittance) = March(atmosphere, cameraPos, eyeRay, distance, toSun);

        Vector3 up = Vector3.Normalize(hit);
        Vector3 sunAtGround = SunTransmittance(atmosphere, hit + up * 0.001f, toSun);
        float sunHeight = Vector3.Dot(up, toSun);
        Vector3 direct = sunAtGround * Math.Max(sunHeight, 0f);
        // The sky's light on the ground: a share of the sun's, fading out as the sun sets.
        Vector3 ambient = Vector3.Lerp(Vector3.Zero, new Vector3(0.12f, 0.17f, 0.25f), Smoothstep(-0.05f, 0.15f, sunHeight));
        Vector3 reflected = GroundLight * Xyz(sky.GroundColor) * (direct / MathF.PI + ambient) * groundTransmittance;
        groundColor = sky.Exposure * SunIrradiance * (groundLight + reflected);
    }

    /// <summary>
    /// Ambient light as three colors (top, horizon, bottom), averaged over each part of the sky,
    /// like Unity's gradient ambient. Shaders blend them by the surface normal's height.
    /// </summary>
    public static (Vector3 Top, Vector3 Horizon, Vector3 Bottom) Ambient(ProceduralSkybox sky, Vector3 toSun)
    {
        // Gathered every frame but changing rarely: keep the last answer.
        var key = new AmbientKey(sky.Model, sky.SkyTint, sky.GroundColor, sky.Exposure, sky.AtmosphereThickness,
            sky.AmbientIntensity, toSun, NishitaSky.Air.From(sky), sky.NightAmbient);
        if (_lastAmbient is { } last && last.Key == key)
            return last.Value;
        var value = ComputeAmbient(sky, toSun);
        _lastAmbient = new AmbientCache(key, value);
        return value;
    }

    private readonly record struct AmbientKey(AtmosphereModel Model, Vector4 SkyTint, Vector4 GroundColor, float Exposure,
        float Thickness, float Intensity, Vector3 ToSun, NishitaSky.Air Air, float Night);

    private sealed record AmbientCache(AmbientKey Key, (Vector3, Vector3, Vector3) Value);

    private static volatile AmbientCache? _lastAmbient;

    private static (Vector3 Top, Vector3 Horizon, Vector3 Bottom) ComputeAmbient(ProceduralSkybox sky, Vector3 toSun)
    {
        const int azimuths = 8;
        Vector3 top = Vector3.Zero, horizon = Vector3.Zero, bottom = Vector3.Zero;
        for (int i = 0; i < azimuths; i++)
        {
            float angle = i * MathF.Tau / azimuths;
            Vector3 Dir(float y)
            {
                float r = MathF.Sqrt(1 - y * y);
                return new Vector3(MathF.Cos(angle) * r, y, MathF.Sin(angle) * r);
            }
            top += Evaluate(sky, Dir(0.85f), toSun) * 0.6f + Evaluate(sky, Dir(0.4f), toSun) * 0.4f;
            horizon += Evaluate(sky, Dir(0.05f), toSun);
            bottom += Evaluate(sky, Dir(-0.5f), toSun);
        }
        float scale = sky.AmbientIntensity / azimuths;
        if (sky.Model == AtmosphereModel.Nishita)
        {
            // A share of the sky's color lights the scene, plus a faint bluish floor (moon and starlight) so the night is never black.
            scale *= NishitaAmbientScale;
            Vector3 night = NightAmbientColor * (sky.NightAmbient * sky.AmbientIntensity);
            return (top * scale + night, horizon * scale + night, bottom * scale + night);
        }
        return (top * scale, horizon * scale, bottom * scale);
    }

    /// <summary>The sun direction used when a scene has no directional light (about 50° up).</summary>
    public static Vector3 DefaultToSun { get; } = Vector3.Normalize(new Vector3(-0.32f, 0.77f, 0.55f));

    /// <summary>The sky's settings turned into per-km coefficients.</summary>
    private readonly record struct Atmosphere(Vector3 Rayleigh, float Mie, float MieAbsorbed, Vector3 Ozone)
    {
        public static Atmosphere From(ProceduralSkybox sky)
        {
            // The tint shifts the wavelengths the air scatters, as in Unity's procedural sky: gray is the real air.
            Vector3 tint = Xyz(ColorSpace.LinearToGamma(sky.SkyTint));
            Vector3 rayleigh = RayleighScattering * Tint(tint) * sky.AtmosphereThickness;
            return new Atmosphere(rayleigh, MieScattering * sky.AtmosphereThickness,
                (MieExtinction - MieScattering) * sky.AtmosphereThickness, OzoneAbsorption);
        }

        /// <summary>Per-channel factor on the Rayleigh coefficients: 1 for the neutral tint (gray).</summary>
        private static Vector3 Tint(Vector3 tintGamma)
        {
            Vector3 neutral = new(0.5f);
            // Same wavelength shift as Unity: the coefficient goes with 1/wavelength^4.
            Vector3 Wavelength(Vector3 t) => Vector3.Lerp(new Vector3(0.5f), new Vector3(0.8f), Vector3.One - t);
            Vector3 w = Wavelength(tintGamma), w0 = Wavelength(neutral);
            Vector3 ratio = w0 / w;
            return new Vector3(Pow4(ratio.X), Pow4(ratio.Y), Pow4(ratio.Z));
        }

        public Vector3 Extinction(float height)
        {
            float r = MathF.Exp(-height / RayleighHeight);
            float m = MathF.Exp(-height / MieHeight);
            float o = MathF.Max(0f, 1f - MathF.Abs(height - OzoneCenter) / OzoneHalfWidth);
            return Rayleigh * r + new Vector3((Mie + MieAbsorbed) * m) + Ozone * o;
        }
    }

    /// <summary>Light scattered towards the eye along a ray of <paramref name="length"/> km, and the ray's transmittance.</summary>
    private static (Vector3 Light, Vector3 Transmittance) March(Atmosphere atmosphere, Vector3 origin, Vector3 direction,
        float length, Vector3 toSun)
    {
        float cosine = Vector3.Dot(direction, toSun);
        float rayleighPhase = 3f / (16f * MathF.PI) * (1f + cosine * cosine);
        float miePhase = MiePhase(cosine);

        Vector3 light = Vector3.Zero;
        Vector3 transmittance = Vector3.One;
        for (int i = 0; i < ViewSamples; i++)
        {
            // Samples closer together near the eye, where the air is dense.
            float x0 = (float)i / ViewSamples, x1 = (float)(i + 1) / ViewSamples;
            float t0 = length * x0 * x0, t1 = length * x1 * x1;
            float step = t1 - t0;
            Vector3 position = origin + direction * ((t0 + t1) * 0.5f);
            float height = position.Length() - PlanetRadius;

            float r = MathF.Exp(-height / RayleighHeight);
            float m = MathF.Exp(-height / MieHeight);
            Vector3 scatterRayleigh = atmosphere.Rayleigh * r;
            float scatterMie = atmosphere.Mie * m;
            Vector3 extinction = atmosphere.Extinction(height);
            Vector3 stepTransmittance = Exp(-extinction * step);

            (Vector3 sunLight, Vector3 sunLightMulti) = SunLight(atmosphere, position, toSun);
            Vector3 single = sunLight * (scatterRayleigh * rayleighPhase + new Vector3(scatterMie * miePhase));
            Vector3 multi = sunLightMulti * (scatterRayleigh + new Vector3(scatterMie)) * (MultiScatterStrength / (4f * MathF.PI));
            Vector3 inscatter = single + multi;

            // Integrate the scattering over the step (energy-conserving form), then attenuate the rest of the ray.
            Vector3 integral = (inscatter - inscatter * stepTransmittance) / Vector3.Max(extinction, new Vector3(1e-9f));
            light += transmittance * integral;
            transmittance *= stepTransmittance;
        }
        return (light, transmittance);
    }

    /// <summary>The sun's light reaching a point (zero in the planet's shadow), and a softer version for multiple scattering.</summary>
    private static (Vector3 Direct, Vector3 Multi) SunLight(Atmosphere atmosphere, Vector3 position, Vector3 toSun)
    {
        if (HitsPlanet(position, toSun))
            return (Vector3.Zero, Vector3.Zero);
        Vector3 depth = SunOpticalDepth(atmosphere, position, toSun);
        return (Exp(-depth), Exp(-depth * MultiScatterExtinction));
    }

    private static Vector3 SunTransmittance(Atmosphere atmosphere, Vector3 position, Vector3 toSun) =>
        HitsPlanet(position, toSun) ? Vector3.Zero : Exp(-SunOpticalDepth(atmosphere, position, toSun));

    private static Vector3 SunOpticalDepth(Atmosphere atmosphere, Vector3 position, Vector3 toSun)
    {
        float length = RayAtmosphere(position, toSun);
        Vector3 depth = Vector3.Zero;
        float step = length / SunSamples;
        for (int i = 0; i < SunSamples; i++)
        {
            Vector3 point = position + toSun * ((i + 0.5f) * step);
            depth += atmosphere.Extinction(point.Length() - PlanetRadius) * step;
        }
        return depth;
    }

    /// <summary>Distance from a point inside the atmosphere to its top, along a direction.</summary>
    private static float RayAtmosphere(Vector3 origin, Vector3 direction)
    {
        float b = Vector3.Dot(origin, direction);
        float c = Vector3.Dot(origin, origin) - AtmosphereRadius * AtmosphereRadius;
        return -b + MathF.Sqrt(Math.Max(b * b - c, 0f));
    }

    /// <summary>Whether the planet is in the way of a ray starting above its surface.</summary>
    private static bool HitsPlanet(Vector3 origin, Vector3 direction)
    {
        float b = Vector3.Dot(origin, direction);
        float c = Vector3.Dot(origin, origin) - PlanetRadius * PlanetRadius;
        return b < 0f && b * b - c > 0f;
    }

    /// <summary>Cornette-Shanks phase function for Mie scattering.</summary>
    private static float MiePhase(float cosine)
    {
        float g2 = MieG * MieG;
        float k = 3f / (8f * MathF.PI) * (1f - g2) / (2f + g2);
        return k * (1f + cosine * cosine) / MathF.Pow(1f + g2 - 2f * MieG * cosine, 1.5f);
    }

    /// <summary>The direction at the horizon below a downward ray (straight down: any horizontal direction).</summary>
    private static Vector3 HorizonRay(Vector3 down)
    {
        Vector3 flat = new(down.X, 0f, down.Z);
        return flat.LengthSquared() < 1e-8f ? Vector3.UnitX : Vector3.Normalize(flat);
    }

    private static float SunDiskFactor(ProceduralSkybox sky) => sky.SunDisk == SunDisk.Simple ? 27f : 15f;

    private static float Smoothstep(float a, float b, float x)
    {
        float t = Math.Clamp((x - a) / (b - a), 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    private static float Pow4(float x) => x * x * x * x;

    private static Vector3 Exp(Vector3 v) => new(MathF.Exp(v.X), MathF.Exp(v.Y), MathF.Exp(v.Z));

    private static Vector3 Xyz(Vector4 v) => new(v.X, v.Y, v.Z);
}
