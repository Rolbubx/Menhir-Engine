using Menhir.Editor.Lighting;
using Menhir.Editor.Scenes;

namespace Menhir.Editor.Tests.Lighting;

public class CloudNoiseTests
{
    [Fact]
    public void Shape_HasFourChannelsPerVoxel_AndIsDeterministic()
    {
        byte[] a = CloudNoise.Shape(16, 7);
        byte[] b = CloudNoise.Shape(16, 7);
        Assert.Equal(16 * 16 * 16 * 4, a.Length);
        Assert.Equal(a, b);
    }

    [Fact]
    public void Shape_DependsOnTheSeed()
    {
        Assert.NotEqual(CloudNoise.Shape(16, 1), CloudNoise.Shape(16, 2));
    }

    [Fact]
    public void Shape_IsNotFlat()
    {
        byte[] data = CloudNoise.Shape(16, 1);
        for (int channel = 0; channel < 4; channel++)
        {
            var values = new HashSet<byte>();
            for (int i = channel; i < data.Length; i += 4)
                values.Add(data[i]);
            Assert.True(values.Count > 20, $"channel {channel} has only {values.Count} distinct values");
        }
    }

    [Fact]
    public void Detail_IsOpaque()
    {
        byte[] data = CloudNoise.Detail(8, 1);
        Assert.Equal(8 * 8 * 8 * 4, data.Length);
        for (int i = 3; i < data.Length; i += 4)
            Assert.Equal(255, data[i]);
    }

    [Fact]
    public void Weather_IsOneChannelWithClearAndCloudyPatches()
    {
        byte[] data = CloudNoise.Weather(64, 1);
        Assert.Equal(64 * 64, data.Length);
        Assert.True(data.Max() - data.Min() > 100, "the weather should have both thin and thick regions");
    }

    [Fact]
    public void Skybox_HasCloudsByDefault()
    {
        var sky = new ProceduralSkybox();
        Assert.True(sky.Clouds);
        Assert.InRange(sky.CloudCoverage, 0f, 1f);
        Assert.True(sky.CloudThickness > 0f);
    }
}
