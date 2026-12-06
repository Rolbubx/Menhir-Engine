using System.Numerics;
using Menhir.Editor.Lighting;
using Menhir.Editor.Scenes;

namespace Menhir.Editor.Tests.Lighting;

/// <summary>The Solcite engine's sky, <see cref="AtmosphereModel.Nishita"/> (the default).</summary>
public class NishitaSkyTests
{
    private static readonly ProceduralSkybox Sky = new();
    private static readonly Vector3 Noon = Vector3.UnitY;

    private static Vector3 Dir(float x, float y, float z) => Vector3.Normalize(new Vector3(x, y, z));

    [Fact]
    public void IsTheDefaultModel() => Assert.Equal(AtmosphereModel.Nishita, Sky.Model);

    [Fact]
    public void DaySky_IsBlueOverhead()
    {
        Vector3 zenith = SkyModel.Evaluate(Sky, Vector3.UnitY, Dir(0.3f, 1, 0));
        Assert.True(zenith.Z > zenith.X, $"zenith {zenith} should be more blue than red");
        Assert.True(zenith.Z > 0.05f);
    }

    [Fact]
    public void Sunset_IsRedderTowardsTheSunThanOverhead()
    {
        Vector3 toSun = Dir(1, 0.02f, 0);
        Vector3 horizon = SkyModel.Evaluate(Sky, Dir(1, 0.05f, 0), toSun);
        Vector3 zenith = SkyModel.Evaluate(Sky, Vector3.UnitY, toSun);
        Assert.True(horizon.X / horizon.Z > zenith.X / zenith.Z);
    }

    [Fact]
    public void Night_IsDarkerThanDay()
    {
        float day = SkyModel.Evaluate(Sky, Dir(0, 0.5f, 1), Noon).Length();
        float night = SkyModel.Evaluate(Sky, Dir(0, 0.5f, 1), Dir(0, -0.6f, 1)).Length();
        Assert.True(night < day * 0.5f);
    }

    [Fact]
    public void Exposure_ScalesTheSky()
    {
        Vector3 normal = SkyModel.Evaluate(Sky, Dir(0, 0.3f, 1), Noon);
        Vector3 doubled = SkyModel.Evaluate(new ProceduralSkybox { Exposure = Sky.Exposure * 2 }, Dir(0, 0.3f, 1), Noon);
        Assert.Equal(normal.Y * 2, doubled.Y, 3);
    }

    [Fact]
    public void Haze_WhitensTheSky()
    {
        Vector3 clear = SkyModel.Evaluate(new ProceduralSkybox { MieCoefficient = 0f }, Dir(1, 0.3f, 0), Dir(1, 0.5f, 0));
        Vector3 hazy = SkyModel.Evaluate(new ProceduralSkybox { MieCoefficient = 0.1f }, Dir(1, 0.3f, 0), Dir(1, 0.5f, 0));
        Assert.True(hazy.X / hazy.Z > clear.X / clear.Z);
    }

    [Fact]
    public void Ground_TakesTheGroundColor()
    {
        var green = new ProceduralSkybox { GroundColor = new Vector4(0, 1, 0, 1) };
        Vector3 ground = SkyModel.Evaluate(green, -Vector3.UnitY, Noon);
        Assert.True(ground.Y > ground.X && ground.Y > ground.Z);
    }

    [Fact]
    public void SunTransmittance_IsReddestAtSunsetAndZeroAtNight()
    {
        Vector3 noon = NishitaSky.SunTransmittance(Sky, Noon);
        Vector3 sunset = NishitaSky.SunTransmittance(Sky, Dir(1, 0.03f, 0));
        Assert.True(noon.Z > 0.5f);
        Assert.True(sunset.X / sunset.Z > noon.X / noon.Z);
        Assert.Equal(Vector3.Zero, NishitaSky.SunTransmittance(Sky, -Vector3.UnitY));
    }

    [Fact]
    public void Ambient_IsBrighterFromAboveScalesWithIntensity_AndNeverBlack()
    {
        var (top, _, bottom) = SkyModel.Ambient(Sky, Noon);
        Assert.True(top.Length() > bottom.Length());

        var (dimTop, _, _) = SkyModel.Ambient(new ProceduralSkybox { AmbientIntensity = 0.5f }, Noon);
        Assert.Equal(top.Y * 0.5f, dimTop.Y, 4);

        var (nightTop, _, _) = SkyModel.Ambient(Sky, -Vector3.UnitY);
        Assert.True(nightTop.Z > 0f);
    }
}
