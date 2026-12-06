using System.Numerics;
using Menhir.Editor.Oceans;

namespace Menhir.Editor.Tests.Oceans;

public class OceanWavesTests
{
    private static OceanWaves Make(float time = 0f)
    {
        var ocean = new OceanWaves();
        ocean.Update(time, 5f, 0.07f, 0.4f, new Vector2(1, 0.4f), 50f);
        return ocean;
    }

    [Fact]
    public void Update_IsDeterministic()
    {
        Assert.Equal(Make(1.5f).Displacement, Make(1.5f).Displacement);
    }

    [Fact]
    public void Update_GivesAnRmsHeightOfHalfTheWaveHeight_AndFiniteValues()
    {
        OceanWaves ocean = Make();
        double sum = 0;
        for (int i = 0; i < OceanWaves.N * OceanWaves.N; i++)
        {
            float h = ocean.Displacement[i * 4];
            Assert.True(float.IsFinite(h) && float.IsFinite(ocean.Slope[i * 2]));
            sum += h * h;
        }
        Assert.Equal(0.035, Math.Sqrt(sum / (OceanWaves.N * OceanWaves.N)), 0.004);
    }

    [Fact]
    public void Update_MovesTheWavesInTime_AndKeepsFoamInRange()
    {
        Assert.NotEqual(Make(0f).Displacement, Make(2f).Displacement);
        OceanWaves rough = new();
        rough.Update(1f, 5f, 1.5f, 1f, new Vector2(1, 0), 20f);
        for (int i = 0; i < OceanWaves.N * OceanWaves.N; i++)
            Assert.InRange(rough.Displacement[i * 4 + 3], 0f, 1f);
    }

    [Fact]
    public void WaterGrid_HasOneSquareOfTwoTrianglesPerCell()
    {
        (float[] vertices, uint[] indices) = WaterGrid.Build();
        Assert.Equal(161 * 161 * 3, vertices.Length);
        Assert.Equal(160 * 160 * 6, indices.Length);
    }

    [Fact]
    public void NormalMap_IsDeterministic_AndOpaqueBlue()
    {
        byte[] a = WaterNoise.NormalMap(64, 7);
        Assert.Equal(a, WaterNoise.NormalMap(64, 7));
        Assert.Equal(64 * 64 * 4, a.Length);
        Assert.Equal(255, a[2]);
    }
}
