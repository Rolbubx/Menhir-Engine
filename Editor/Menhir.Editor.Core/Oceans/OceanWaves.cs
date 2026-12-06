using System.Numerics;

namespace Menhir.Editor.Oceans;

/// <summary>
/// FFT ocean waves (Tessendorf, "Simulating Ocean Water"), as in the Solcite engine: a square patch of sea whose surface
/// is the sum of 128 x 128 waves drawn at random from an ocean spectrum (Phillips, the energy spread around the wind),
/// each moving at the speed real water waves of its length move. <see cref="Update"/> advances the spectrum in time
/// and turns it into a height field, slopes and sideways (choppy) displacement with inverse FFTs. The patch tiles
/// seamlessly. Foam is where the choppy displacement folds the surface (the Jacobian drops below 1).
/// The player's mh_water.c does the same computation (same generator, same order of operations).
/// </summary>
public sealed class OceanWaves
{
    public const int N = 128;
    private const int Log2N = 7;
    private const float Gravity = 9.81f;
    private const uint Seed = 20240607;

    private readonly float[] _h0Re = new float[N * N], _h0Im = new float[N * N];
    private readonly float[] _h0cRe = new float[N * N], _h0cIm = new float[N * N];
    private readonly float[] _omega = new float[N * N], _kx = new float[N * N], _kz = new float[N * N];

    // Five complex fields: height, slope x, slope z, displacement x, displacement z.
    private readonly float[][] _re = Enumerable.Range(0, 5).Select(_ => new float[N * N]).ToArray();
    private readonly float[][] _im = Enumerable.Range(0, 5).Select(_ => new float[N * N]).ToArray();

    private static readonly int[] BitReverse = Enumerable.Range(0, N).Select(Reverse).ToArray();
    private static readonly float[] TwiddleRe = new float[N / 2], TwiddleIm = new float[N / 2];

    private (float Patch, float WindLength, Vector2 Wind, float Spread) _key = (-1f, 0f, Vector2.Zero, 0f);
    private float _unitScale = 1f;

    static OceanWaves()
    {
        for (int i = 0; i < N / 2; i++)
        {
            float a = MathF.Tau * i / N; // inverse transform: e^{+i...}
            TwiddleRe[i] = MathF.Cos(a);
            TwiddleIm[i] = MathF.Sin(a);
        }
    }

    /// <summary>Height, displacement x, displacement z, foam (0..1) per texel (row z, column x), RGBA.</summary>
    public float[] Displacement { get; } = new float[N * N * 4];

    /// <summary>Slope of the height field along x and z per texel, RG.</summary>
    public float[] Slope { get; } = new float[N * N * 2];

    /// <summary>Metres covered by the patch (the textures repeat every PatchSize metres).</summary>
    public float PatchSize { get; private set; } = 40f;

    /// <summary>Counts the updates that changed <see cref="Displacement"/> and <see cref="Slope"/>.</summary>
    public int Version { get; private set; }

    /// <summary>Computes the waves at <paramref name="time"/> (rebuilding the spectrum if the settings changed).</summary>
    public void Update(float time, float waveLength, float waveHeight, float choppiness, Vector2 windDirection, float spread)
    {
        // The dominant wavelength of the Phillips spectrum is about 8.9 x its wind length L = V^2 / g.
        float patch = MathF.Max(waveLength * 8f, 8f);
        Vector2 wind = windDirection.LengthSquared() > 1e-6f ? Vector2.Normalize(windDirection) : Vector2.UnitX;
        var key = (patch, MathF.Max(waveLength, 0.05f) / 8.9f, wind, Math.Clamp(spread, 0f, 90f));
        if (key != _key)
        {
            _key = key;
            PatchSize = patch;
            BuildSpectrum(patch, key.Item2, wind, key.Item4);
        }

        float scale = waveHeight * _unitScale, chop = Math.Clamp(choppiness, 0f, 1f) * 1.3f;
        Evaluate(time);
        Parallel.For(0, 5, f => InverseFft2D(_re[f], _im[f]));
        WriteResults(scale, chop);
        Version++;
    }

    private void BuildSpectrum(float patch, float windLength, Vector2 wind, float spread)
    {
        // How tightly the waves follow the wind: spread 0 = cos^12, 90 = almost no preference.
        float exponent = 1f + 11f * (1f - spread / 90f);
        // Waves shorter than about two texels cannot be represented (they alias into noise): damp them away.
        float damping = patch / N * 0.7f;
        var random = new Xorshift(Seed);
        for (int m = 0; m < N; m++)
        for (int n = 0; n < N; n++)
        {
            int i = m * N + n;
            float kx = MathF.Tau * (n - N / 2) / patch, kz = MathF.Tau * (m - N / 2) / patch;
            float k = MathF.Sqrt(kx * kx + kz * kz);
            _kx[i] = kx;
            _kz[i] = kz;
            _omega[i] = MathF.Sqrt(Gravity * k);

            float p = 0f;
            if (k > 1e-6f)
            {
                float cos = (kx * wind.X + kz * wind.Y) / k;
                float directional = MathF.Pow(MathF.Abs(cos), exponent) * (cos < 0f ? 0.25f : 1f); // little against the wind
                float kl = k * windLength;
                p = MathF.Exp(-1f / (kl * kl)) / (k * k * k * k) * directional * MathF.Exp(-k * k * damping * damping);
            }
            float amplitude = MathF.Sqrt(p * 0.5f);
            _h0Re[i] = random.Gaussian() * amplitude;
            _h0Im[i] = random.Gaussian() * amplitude;
        }
        for (int m = 0; m < N; m++)
        for (int n = 0; n < N; n++)
        {
            int i = m * N + n, j = ((N - m) % N) * N + (N - n) % N; // the index of -k
            _h0cRe[i] = _h0Re[j];
            _h0cIm[i] = -_h0Im[j];
        }

        // Normalise: one evaluation at t = 0 gives the RMS height of this spectrum (0.5 per metre of wave height).
        Evaluate(0f);
        InverseFft2D(_re[0], _im[0]);
        double sum = 0;
        for (int i = 0; i < N * N; i++)
            sum += _re[0][i] * (double)_re[0][i];
        float rms = (float)Math.Sqrt(sum / (N * N));
        _unitScale = rms > 1e-12f ? 0.5f / rms : 0f;
    }

    /// <summary>h(k, t) = h0(k) e^{iwt} + conj(h0(-k)) e^{-iwt}, and the slope and displacement fields derived from it.</summary>
    private void Evaluate(float time)
    {
        Parallel.For(0, N, m =>
        {
            for (int n = 0; n < N; n++)
            {
                int i = m * N + n;
                float c = MathF.Cos(_omega[i] * time), s = MathF.Sin(_omega[i] * time);
                float hr = _h0Re[i] * c - _h0Im[i] * s + _h0cRe[i] * c + _h0cIm[i] * s;
                float hi = _h0Re[i] * s + _h0Im[i] * c - _h0cRe[i] * s + _h0cIm[i] * c;
                float kx = _kx[i], kz = _kz[i];
                float k = MathF.Sqrt(kx * kx + kz * kz);
                float ux = k > 1e-6f ? kx / k : 0f, uz = k > 1e-6f ? kz / k : 0f;

                _re[0][i] = hr;       _im[0][i] = hi;        // height
                _re[1][i] = -kx * hi; _im[1][i] = kx * hr;   // slope x: i kx h
                _re[2][i] = -kz * hi; _im[2][i] = kz * hr;   // slope z
                _re[3][i] = ux * hi;  _im[3][i] = -ux * hr;  // displacement x: -i kx/k h
                _re[4][i] = uz * hi;  _im[4][i] = -uz * hr;  // displacement z
            }
        });
    }

    private void WriteResults(float scale, float chop)
    {
        float[] d = Displacement;
        for (int z = 0; z < N; z++)
        for (int x = 0; x < N; x++)
        {
            int i = z * N + x;
            float sign = ((x + z) & 1) == 0 ? scale : -scale; // undoes the centred frequency layout
            d[i * 4] = _re[0][i] * sign;
            d[i * 4 + 1] = _re[3][i] * sign * chop;
            d[i * 4 + 2] = _re[4][i] * sign * chop;
            Slope[i * 2] = _re[1][i] * sign;
            Slope[i * 2 + 1] = _re[2][i] * sign;
        }

        // Foam: the Jacobian of the choppy displacement. Below ~0.6 the surface is about to fold into a breaking crest.
        float texel = PatchSize / N;
        for (int z = 0; z < N; z++)
        for (int x = 0; x < N; x++)
        {
            int i = z * N + x;
            int right = z * N + (x + 1) % N, left = z * N + (x + N - 1) % N;
            int up = ((z + 1) % N) * N + x, down = ((z + N - 1) % N) * N + x;
            float dxdx = (d[right * 4 + 1] - d[left * 4 + 1]) / (2f * texel);
            float dzdz = (d[up * 4 + 2] - d[down * 4 + 2]) / (2f * texel);
            float dxdz = (d[up * 4 + 1] - d[down * 4 + 1]) / (2f * texel);
            float jacobian = (1f + dxdx) * (1f + dzdz) - dxdz * dxdz;
            d[i * 4 + 3] = Math.Clamp((0.75f - jacobian) * 2.5f, 0f, 1f);
        }
    }

    /// <summary>In-place inverse 2D FFT (rows, then columns), unnormalised.</summary>
    private static void InverseFft2D(float[] re, float[] im)
    {
        Parallel.For(0, N, row => Fft(re, im, row * N, 1));
        Parallel.For(0, N, column => Fft(re, im, column, N));
    }

    private static void Fft(float[] re, float[] im, int start, int stride)
    {
        Span<float> r = stackalloc float[N], m = stackalloc float[N];
        for (int i = 0; i < N; i++)
        {
            int j = start + BitReverse[i] * stride;
            r[i] = re[j];
            m[i] = im[j];
        }
        for (int size = 2, step = N / 2; size <= N; size *= 2, step /= 2)
        {
            int half = size / 2;
            for (int block = 0; block < N; block += size)
            for (int k = 0; k < half; k++)
            {
                float wr = TwiddleRe[k * step], wi = TwiddleIm[k * step];
                int a = block + k, b = a + half;
                float tr = r[b] * wr - m[b] * wi, ti = r[b] * wi + m[b] * wr;
                r[b] = r[a] - tr;
                m[b] = m[a] - ti;
                r[a] += tr;
                m[a] += ti;
            }
        }
        for (int i = 0; i < N; i++)
        {
            int j = start + i * stride;
            re[j] = r[i];
            im[j] = m[i];
        }
    }

    private static int Reverse(int value)
    {
        int result = 0;
        for (int bit = 0; bit < Log2N; bit++)
            result |= ((value >> bit) & 1) << (Log2N - 1 - bit);
        return result;
    }

    /// <summary>The random numbers of the spectrum: a 32-bit xorshift, so the player draws exactly the same waves.</summary>
    internal struct Xorshift(uint seed)
    {
        private uint _state = seed;

        public uint Next()
        {
            _state ^= _state << 13;
            _state ^= _state >> 17;
            _state ^= _state << 5;
            return _state;
        }

        /// <summary>Uniform in [0, 1).</summary>
        public double Uniform() => (Next() >> 8) / 16777216.0;

        public float Gaussian()
        {
            double u1 = 1.0 - Uniform(), u2 = Uniform();
            return (float)(Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2.0 * Math.PI * u2));
        }
    }
}
