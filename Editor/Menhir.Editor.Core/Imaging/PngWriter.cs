using System.IO.Compression;

namespace Menhir.Editor.Imaging;

/// <summary>Writes an 8-bit RGBA image as a PNG (for screenshots), with no dependency.</summary>
public static class PngWriter
{
    private static readonly uint[] CrcTable = BuildCrcTable();

    /// <param name="rgba">width * height * 4 bytes, the first row at the top.</param>
    public static byte[] Encode(int width, int height, ReadOnlySpan<byte> rgba)
    {
        if (width <= 0 || height <= 0 || rgba.Length != width * height * 4)
            throw new ArgumentException("The pixels do not match the size.");

        // Each row starts with its filter type (0: none).
        var raw = new byte[height * (width * 4 + 1)];
        for (int y = 0; y < height; y++)
            rgba.Slice(y * width * 4, width * 4).CopyTo(raw.AsSpan(y * (width * 4 + 1) + 1));

        using var output = new MemoryStream();
        output.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);

        var header = new byte[13];
        WriteBigEndian(header, 0, (uint)width);
        WriteBigEndian(header, 4, (uint)height);
        header[8] = 8; // bit depth
        header[9] = 6; // RGBA
        WriteChunk(output, "IHDR", header);

        using (var compressed = new MemoryStream())
        {
            using (var zlib = new ZLibStream(compressed, CompressionLevel.Fastest, leaveOpen: true))
                zlib.Write(raw);
            WriteChunk(output, "IDAT", compressed.ToArray());
        }
        WriteChunk(output, "IEND", []);
        return output.ToArray();
    }

    /// <summary>Flips an image upside down (OpenGL's rows start at the bottom).</summary>
    public static byte[] FlipVertically(int width, int height, ReadOnlySpan<byte> pixels)
    {
        int stride = width * 4;
        var flipped = new byte[pixels.Length];
        for (int y = 0; y < height; y++)
            pixels.Slice(y * stride, stride).CopyTo(flipped.AsSpan((height - 1 - y) * stride));
        return flipped;
    }

    /// <summary>Shrinks an image by a whole factor (averaging its pixels) so it is at most <paramref name="maxWidth"/> wide.</summary>
    public static (int Width, int Height, byte[] Pixels) Downscale(int width, int height, byte[] pixels, int maxWidth)
    {
        int factor = (width + maxWidth - 1) / maxWidth;
        if (factor <= 1)
            return (width, height, pixels);
        int w = width / factor, h = height / factor;
        var result = new byte[w * h * 4];
        int samples = factor * factor;
        for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++)
        for (int c = 0; c < 4; c++)
        {
            int sum = 0;
            for (int dy = 0; dy < factor; dy++)
            for (int dx = 0; dx < factor; dx++)
                sum += pixels[((y * factor + dy) * width + x * factor + dx) * 4 + c];
            result[(y * w + x) * 4 + c] = (byte)(sum / samples);
        }
        return (w, h, result);
    }

    private static void WriteChunk(Stream output, string type, byte[] data)
    {
        var buffer = new byte[4];
        WriteBigEndian(buffer, 0, (uint)data.Length);
        output.Write(buffer);
        byte[] typeBytes = System.Text.Encoding.ASCII.GetBytes(type);
        output.Write(typeBytes);
        output.Write(data);
        uint crc = 0xFFFFFFFF;
        foreach (byte b in typeBytes)
            crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        foreach (byte b in data)
            crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        WriteBigEndian(buffer, 0, crc ^ 0xFFFFFFFF);
        output.Write(buffer);
    }

    private static void WriteBigEndian(byte[] buffer, int offset, uint value)
    {
        buffer[offset] = (byte)(value >> 24);
        buffer[offset + 1] = (byte)(value >> 16);
        buffer[offset + 2] = (byte)(value >> 8);
        buffer[offset + 3] = (byte)value;
    }

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            uint c = n;
            for (int k = 0; k < 8; k++)
                c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
            table[n] = c;
        }
        return table;
    }
}
