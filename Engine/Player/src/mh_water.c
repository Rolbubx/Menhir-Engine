/* Water (Menhir Super Definition Pipeline): the Solcite engine's ocean. A port of the editor's OceanWaves.cs,
   WaterNoise.cs and GLRenderer.Water.cs: FFT waves (same generator, same order of operations), a mirror pass for the
   reflection, a copy of the scene for the refraction, and the shaders of WaterShaders.cs. */
#include <math.h>
#include <stdlib.h>
#include <string.h>
#include "mh_data.h"

#define MH_OCEAN_N 128
#define MH_OCEAN_LOG2N 7
#define MH_WATER_CELLS 160
#define MH_MAX_WATERS 8
#define MH_RIPPLE_SIZE 512

typedef struct {
    const mh_water *key; /* the scene's water this belongs to */
    float *h0_re, *h0_im, *h0c_re, *h0c_im, *omega, *kx, *kz;
    float *re[5], *im[5];
    float *displacement; /* N * N * 4: height, displacement x, z, foam */
    float *slope;        /* N * N * 2 */
    float patch, wind_length, wind_x, wind_y, spread, unit_scale;
    int spectrum_built, has_result;
    double last_update;
    GLuint displacement_texture, slope_texture;
    GLuint reflection_framebuffer, reflection_color, reflection_depth;
    int reflection_width, reflection_height;
} mh_water_state;

struct mh_water_set {
    mh_water_state states[MH_MAX_WATERS];
    int count;
    GLuint program, vao, vbo, ebo;
    GLsizei index_count;
    GLuint ripple;
    GLuint copy_framebuffer, copy_color, copy_depth;
    int copy_width, copy_height;
    int bit_reverse[MH_OCEAN_N];
    float twiddle_re[MH_OCEAN_N / 2], twiddle_im[MH_OCEAN_N / 2];
};

/* ---- random numbers: the 32-bit xorshift of OceanWaves.Xorshift --------------------------------------------- */

static uint32_t mh_xorshift(uint32_t *state)
{
    uint32_t s = *state;
    s ^= s << 13;
    s ^= s >> 17;
    s ^= s << 5;
    *state = s;
    return s;
}

static double mh_rand_uniform(uint32_t *state) { return (double)(mh_xorshift(state) >> 8) / 16777216.0; }

static float mh_gaussian(uint32_t *state)
{
    double u1 = 1.0 - mh_rand_uniform(state), u2 = mh_rand_uniform(state);
    return (float)(sqrt(-2.0 * log(u1)) * cos(2.0 * 3.14159265358979323846 * u2));
}

/* ---- FFT ---------------------------------------------------------------------------------------------------- */

static void mh_fft(const struct mh_water_set *set, float *re, float *im, int start, int stride)
{
    float r[MH_OCEAN_N], m[MH_OCEAN_N];
    for (int i = 0; i < MH_OCEAN_N; i++) {
        int j = start + set->bit_reverse[i] * stride;
        r[i] = re[j];
        m[i] = im[j];
    }
    for (int size = 2, step = MH_OCEAN_N / 2; size <= MH_OCEAN_N; size *= 2, step /= 2) {
        int half = size / 2;
        for (int block = 0; block < MH_OCEAN_N; block += size)
            for (int k = 0; k < half; k++) {
                float wr = set->twiddle_re[k * step], wi = set->twiddle_im[k * step];
                int a = block + k, b = a + half;
                float tr = r[b] * wr - m[b] * wi, ti = r[b] * wi + m[b] * wr;
                r[b] = r[a] - tr;
                m[b] = m[a] - ti;
                r[a] += tr;
                m[a] += ti;
            }
    }
    for (int i = 0; i < MH_OCEAN_N; i++) {
        int j = start + i * stride;
        re[j] = r[i];
        im[j] = m[i];
    }
}

static void mh_fft2d(const struct mh_water_set *set, float *re, float *im)
{
    for (int row = 0; row < MH_OCEAN_N; row++)
        mh_fft(set, re, im, row * MH_OCEAN_N, 1);
    for (int column = 0; column < MH_OCEAN_N; column++)
        mh_fft(set, re, im, column, MH_OCEAN_N);
}

/* h(k, t) = h0(k) e^{iwt} + conj(h0(-k)) e^{-iwt}, and the slope and displacement fields derived from it. */
static void mh_ocean_evaluate(mh_water_state *s, float time)
{
    for (int i = 0; i < MH_OCEAN_N * MH_OCEAN_N; i++) {
        float c = cosf(s->omega[i] * time), sn = sinf(s->omega[i] * time);
        float hr = s->h0_re[i] * c - s->h0_im[i] * sn + s->h0c_re[i] * c + s->h0c_im[i] * sn;
        float hi = s->h0_re[i] * sn + s->h0_im[i] * c - s->h0c_re[i] * sn + s->h0c_im[i] * c;
        float kx = s->kx[i], kz = s->kz[i];
        float k = sqrtf(kx * kx + kz * kz);
        float ux = k > 1e-6f ? kx / k : 0.0f, uz = k > 1e-6f ? kz / k : 0.0f;
        s->re[0][i] = hr;        s->im[0][i] = hi;
        s->re[1][i] = -kx * hi;  s->im[1][i] = kx * hr;
        s->re[2][i] = -kz * hi;  s->im[2][i] = kz * hr;
        s->re[3][i] = ux * hi;   s->im[3][i] = -ux * hr;
        s->re[4][i] = uz * hi;   s->im[4][i] = -uz * hr;
    }
}

static void mh_ocean_build_spectrum(const struct mh_water_set *set, mh_water_state *s, float patch, float wind_length, float wx,
                                    float wy, float spread)
{
    const int N = MH_OCEAN_N;
    float exponent = 1.0f + 11.0f * (1.0f - spread / 90.0f);
    float damping = patch / (float)N * 0.7f;
    uint32_t random = 20240607u;
    const float tau = 6.28318530717958647692f;
    for (int m = 0; m < N; m++)
        for (int n = 0; n < N; n++) {
            int i = m * N + n;
            float kx = tau * (float)(n - N / 2) / patch, kz = tau * (float)(m - N / 2) / patch;
            float k = sqrtf(kx * kx + kz * kz);
            s->kx[i] = kx;
            s->kz[i] = kz;
            s->omega[i] = sqrtf(9.81f * k);

            float p = 0.0f;
            if (k > 1e-6f) {
                float cs = (kx * wx + kz * wy) / k;
                float directional = powf(fabsf(cs), exponent) * (cs < 0.0f ? 0.25f : 1.0f);
                float kl = k * wind_length;
                p = expf(-1.0f / (kl * kl)) / (k * k * k * k) * directional * expf(-k * k * damping * damping);
            }
            float amplitude = sqrtf(p * 0.5f);
            s->h0_re[i] = mh_gaussian(&random) * amplitude;
            s->h0_im[i] = mh_gaussian(&random) * amplitude;
        }
    for (int m = 0; m < N; m++)
        for (int n = 0; n < N; n++) {
            int i = m * N + n, j = ((N - m) % N) * N + (N - n) % N;
            s->h0c_re[i] = s->h0_re[j];
            s->h0c_im[i] = -s->h0_im[j];
        }

    /* Normalise: one evaluation at t = 0 gives the RMS height of this spectrum (0.5 per metre of wave height). */
    mh_ocean_evaluate(s, 0.0f);
    mh_fft2d(set, s->re[0], s->im[0]);
    double sum = 0;
    for (int i = 0; i < N * N; i++)
        sum += (double)s->re[0][i] * (double)s->re[0][i];
    float rms = (float)sqrt(sum / (N * N));
    s->unit_scale = rms > 1e-12f ? 0.5f / rms : 0.0f;
}

static void mh_ocean_update(const struct mh_water_set *set, mh_water_state *s, const mh_water *water, float time)
{
    const int N = MH_OCEAN_N;
    float patch = fmaxf(water->wave_length * 8.0f, 8.0f);
    float wx = water->wind.x, wy = water->wind.y;
    float len2 = wx * wx + wy * wy;
    if (len2 > 1e-6f) {
        float inv = 1.0f / sqrtf(len2);
        wx *= inv;
        wy *= inv;
    } else {
        wx = 1.0f;
        wy = 0.0f;
    }
    float wind_length = fmaxf(water->wave_length, 0.05f) / 8.9f;
    float spread = water->spread < 0.0f ? 0.0f : (water->spread > 90.0f ? 90.0f : water->spread);
    if (!s->spectrum_built || patch != s->patch || wind_length != s->wind_length || wx != s->wind_x || wy != s->wind_y ||
        spread != s->spread) {
        s->spectrum_built = 1;
        s->patch = patch;
        s->wind_length = wind_length;
        s->wind_x = wx;
        s->wind_y = wy;
        s->spread = spread;
        mh_ocean_build_spectrum(set, s, patch, wind_length, wx, wy, spread);
    }

    float chop_in = water->choppiness < 0.0f ? 0.0f : (water->choppiness > 1.0f ? 1.0f : water->choppiness);
    float scale = water->wave_height * s->unit_scale, chop = chop_in * 1.3f;
    mh_ocean_evaluate(s, time);
    for (int f = 0; f < 5; f++)
        mh_fft2d(set, s->re[f], s->im[f]);

    float *d = s->displacement;
    for (int z = 0; z < N; z++)
        for (int x = 0; x < N; x++) {
            int i = z * N + x;
            float sign = ((x + z) & 1) == 0 ? scale : -scale;
            d[i * 4] = s->re[0][i] * sign;
            d[i * 4 + 1] = s->re[3][i] * sign * chop;
            d[i * 4 + 2] = s->re[4][i] * sign * chop;
            s->slope[i * 2] = s->re[1][i] * sign;
            s->slope[i * 2 + 1] = s->re[2][i] * sign;
        }
    float texel = s->patch / (float)N;
    for (int z = 0; z < N; z++)
        for (int x = 0; x < N; x++) {
            int i = z * N + x;
            int right = z * N + (x + 1) % N, left = z * N + (x + N - 1) % N;
            int up = ((z + 1) % N) * N + x, down = ((z + N - 1) % N) * N + x;
            float dxdx = (d[right * 4 + 1] - d[left * 4 + 1]) / (2.0f * texel);
            float dzdz = (d[up * 4 + 2] - d[down * 4 + 2]) / (2.0f * texel);
            float dxdz = (d[up * 4 + 1] - d[down * 4 + 1]) / (2.0f * texel);
            float jacobian = (1.0f + dxdx) * (1.0f + dzdz) - dxdz * dxdz;
            float foam = (0.75f - jacobian) * 2.5f;
            d[i * 4 + 3] = foam < 0.0f ? 0.0f : (foam > 1.0f ? 1.0f : foam);
        }
    s->has_result = 1;
}

/* ---- the ripple map (WaterNoise.cs) -------------------------------------------------------------------------- */

static float mh_noise_random(int x, int y, int cells, int seed)
{
    x = ((x % cells) + cells) % cells;
    y = ((y % cells) + cells) % cells;
    uint32_t h = (uint32_t)seed * 747796405u + 2891336453u;
    h ^= (uint32_t)x * 374761393u;
    h = ((h << 13) | (h >> 19)) * 1274126177u;
    h ^= (uint32_t)y * 668265263u;
    h = (h ^ (h >> 15)) * 2654435761u;
    return (float)((h ^ (h >> 16)) & 0xFFFFu) / 65535.0f;
}

static float mh_noise_corner(int cx, int cy, float dx, float dy, int cells, int seed)
{
    float angle = mh_noise_random(cx, cy, cells, seed) * 6.28318530717958647692f;
    return cosf(angle) * dx + sinf(angle) * dy;
}

static float mh_perlin(float u, float v, int cells, int seed)
{
    float px = u * (float)cells, py = v * (float)cells;
    int ix = (int)floorf(px), iy = (int)floorf(py);
    float fx = px - (float)ix, fy = py - (float)iy;
    float sx = fx * fx * fx * (fx * (fx * 6.0f - 15.0f) + 10.0f), sy = fy * fy * fy * (fy * (fy * 6.0f - 15.0f) + 10.0f);
    float a = mh_noise_corner(ix, iy, fx, fy, cells, seed), b = mh_noise_corner(ix + 1, iy, fx - 1.0f, fy, cells, seed);
    float c = mh_noise_corner(ix, iy + 1, fx, fy - 1.0f, cells, seed);
    float d = mh_noise_corner(ix + 1, iy + 1, fx - 1.0f, fy - 1.0f, cells, seed);
    float top = a + (b - a) * sx, bottom = c + (d - c) * sx;
    return top + (bottom - top) * sy;
}

static unsigned char mh_noise_byte(float v)
{
    v = v < 0.0f ? 0.0f : (v > 1.0f ? 1.0f : v);
    return (unsigned char)(v * 255.0f + 0.5f);
}

static GLuint mh_water_ripple_map(void)
{
    const int size = MH_RIPPLE_SIZE, seed = 7;
    float *height = malloc(sizeof(float) * (size_t)size * (size_t)size);
    unsigned char *data = malloc((size_t)size * (size_t)size * 4);
    if (!height || !data)
        exit(1);
    int octaves = (int)log2f((float)size / 4.0f) - 1;
    if (octaves < 1)
        octaves = 1;
    for (int y = 0; y < size; y++)
        for (int x = 0; x < size; x++) {
            float u = (float)x / (float)size, v = (float)y / (float)size;
            float wu = u + 0.04f * mh_perlin(u, v, 3, seed + 101);
            float wv = v + 0.04f * mh_perlin(u + 0.37f, v + 0.71f, 3, seed + 202);
            float sum = 0.0f, amplitude = 1.0f;
            for (int octave = 0, cells = 4; octave < octaves; octave++, cells *= 2, amplitude *= 0.58f)
                sum += amplitude * mh_perlin(wu, wv, cells, seed + octave * 17);
            height[y * size + x] = sum;
        }
    float lo = height[0], hi = height[0];
    for (int i = 1; i < size * size; i++) {
        lo = fminf(lo, height[i]);
        hi = fmaxf(hi, height[i]);
    }
    float range = fmaxf(hi - lo, 1e-6f);
    for (int i = 0; i < size * size; i++)
        height[i] = (height[i] - lo) / range;
    const float slope_scale = 7.0f;
    for (int y = 0; y < size; y++)
        for (int x = 0; x < size; x++) {
            float left = height[y * size + (x + size - 1) % size], right = height[y * size + (x + 1) % size];
            float down = height[((y + size - 1) % size) * size + x], up = height[((y + 1) % size) * size + x];
            float sx = (right - left) * slope_scale * (float)size * 0.006f;
            float sy = (up - down) * slope_scale * (float)size * 0.006f;
            int i = (y * size + x) * 4;
            data[i] = mh_noise_byte(-sx * 0.5f + 0.5f);
            data[i + 1] = mh_noise_byte(-sy * 0.5f + 0.5f);
            data[i + 2] = 255;
            data[i + 3] = mh_noise_byte(height[y * size + x]);
        }
    GLuint texture;
    glGenTextures(1, &texture);
    glBindTexture(GL_TEXTURE_2D, texture);
    glPixelStorei(GL_UNPACK_ALIGNMENT, 1);
    glTexImage2D(GL_TEXTURE_2D, 0, GL_RGBA8, size, size, 0, GL_RGBA, GL_UNSIGNED_BYTE, data);
    glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MIN_FILTER, GL_LINEAR_MIPMAP_LINEAR);
    glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MAG_FILTER, GL_LINEAR);
    glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_S, GL_REPEAT);
    glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_T, GL_REPEAT);
    glGenerateMipmap(GL_TEXTURE_2D);
    glBindTexture(GL_TEXTURE_2D, 0);
    free(height);
    free(data);
    return texture;
}

/* ---- GL resources ------------------------------------------------------------------------------------------- */

static GLuint mh_water_texture(GLint format)
{
    GLuint texture;
    glGenTextures(1, &texture);
    glBindTexture(GL_TEXTURE_2D, texture);
    glTexImage2D(GL_TEXTURE_2D, 0, format, MH_OCEAN_N, MH_OCEAN_N, 0, format == GL_RG16F ? GL_RG : GL_RGBA, GL_FLOAT, NULL);
    glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MIN_FILTER, GL_LINEAR_MIPMAP_LINEAR);
    glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MAG_FILTER, GL_LINEAR);
    glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_S, GL_REPEAT);
    glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_T, GL_REPEAT);
    glBindTexture(GL_TEXTURE_2D, 0);
    return texture;
}

static struct mh_water_set *mh_water_set_create(void)
{
    struct mh_water_set *set = calloc(1, sizeof *set);
    if (!set)
        exit(1);
    for (int i = 0; i < MH_OCEAN_N; i++) {
        int r = 0;
        for (int bit = 0; bit < MH_OCEAN_LOG2N; bit++)
            r |= ((i >> bit) & 1) << (MH_OCEAN_LOG2N - 1 - bit);
        set->bit_reverse[i] = r;
    }
    for (int i = 0; i < MH_OCEAN_N / 2; i++) {
        float a = 6.28318530717958647692f * (float)i / (float)MH_OCEAN_N;
        set->twiddle_re[i] = cosf(a);
        set->twiddle_im[i] = sinf(a);
    }
    set->program = mh_program(mh_shader_WaterShaders_Vertex, mh_shader_WaterShaders_Fragment, "water");

    /* The grid: (cells + 1)^2 vertices on the unit square, counter-clockwise seen from above. */
    int side = MH_WATER_CELLS + 1;
    float *vertices = calloc((size_t)side * (size_t)side * 3, sizeof(float));
    uint32_t *indices = malloc(sizeof(uint32_t) * MH_WATER_CELLS * MH_WATER_CELLS * 6);
    if (!vertices || !indices)
        exit(1);
    for (int z = 0; z < side; z++)
        for (int x = 0; x < side; x++) {
            vertices[(z * side + x) * 3] = (float)x / (float)MH_WATER_CELLS;
            vertices[(z * side + x) * 3 + 2] = (float)z / (float)MH_WATER_CELLS;
        }
    int k = 0;
    for (int z = 0; z < MH_WATER_CELLS; z++)
        for (int x = 0; x < MH_WATER_CELLS; x++) {
            uint32_t a = (uint32_t)(z * side + x), b = a + 1, c = a + (uint32_t)side, d = c + 1;
            indices[k++] = a; indices[k++] = c; indices[k++] = b;
            indices[k++] = b; indices[k++] = c; indices[k++] = d;
        }
    set->index_count = k;
    glGenVertexArrays(1, &set->vao);
    glBindVertexArray(set->vao);
    glGenBuffers(1, &set->vbo);
    glBindBuffer(GL_ARRAY_BUFFER, set->vbo);
    glBufferData(GL_ARRAY_BUFFER, (GLsizeiptr)(sizeof(float) * (size_t)side * (size_t)side * 3), vertices, GL_STATIC_DRAW);
    glGenBuffers(1, &set->ebo);
    glBindBuffer(GL_ELEMENT_ARRAY_BUFFER, set->ebo);
    glBufferData(GL_ELEMENT_ARRAY_BUFFER, (GLsizeiptr)(sizeof(uint32_t) * (size_t)k), indices, GL_STATIC_DRAW);
    glEnableVertexAttribArray(0);
    glVertexAttribPointer(0, 3, GL_FLOAT, GL_FALSE, 3 * sizeof(float), (void *)0);
    glBindVertexArray(0);
    free(vertices);
    free(indices);

    set->ripple = mh_water_ripple_map();
    return set;
}

static mh_water_state *mh_water_state_of(struct mh_water_set *set, const mh_water *water)
{
    for (int i = 0; i < set->count; i++)
        if (set->states[i].key == water)
            return &set->states[i];
    if (set->count == MH_MAX_WATERS)
        return NULL;
    mh_water_state *s = &set->states[set->count++];
    memset(s, 0, sizeof *s);
    s->key = water;
    const size_t n = (size_t)MH_OCEAN_N * (size_t)MH_OCEAN_N;
    float **singles[] = { &s->h0_re, &s->h0_im, &s->h0c_re, &s->h0c_im, &s->omega, &s->kx, &s->kz };
    for (size_t i = 0; i < sizeof singles / sizeof *singles; i++)
        *singles[i] = calloc(n, sizeof(float));
    for (int f = 0; f < 5; f++) {
        s->re[f] = calloc(n, sizeof(float));
        s->im[f] = calloc(n, sizeof(float));
    }
    s->displacement = calloc(n * 4, sizeof(float));
    s->slope = calloc(n * 2, sizeof(float));
    s->displacement_texture = mh_water_texture(GL_RGBA16F);
    s->slope_texture = mh_water_texture(GL_RG16F);
    s->last_update = -1e30;
    return s;
}

static void mh_water_upload(GLuint texture, GLenum format, const float *data)
{
    glBindTexture(GL_TEXTURE_2D, texture);
    glPixelStorei(GL_UNPACK_ALIGNMENT, 1);
    glTexSubImage2D(GL_TEXTURE_2D, 0, 0, 0, MH_OCEAN_N, MH_OCEAN_N, format, GL_FLOAT, data);
    glGenerateMipmap(GL_TEXTURE_2D);
    glBindTexture(GL_TEXTURE_2D, 0);
}

/* Copies the scene so far (colour and depth): the water refracts it, and reads its depth, while drawing into the original. */
static void mh_water_copy_scene(mh_renderer *r, struct mh_water_set *set)
{
    if (!set->copy_framebuffer || set->copy_width != r->width || set->copy_height != r->height) {
        if (set->copy_framebuffer) {
            glDeleteFramebuffers(1, &set->copy_framebuffer);
            glDeleteTextures(1, &set->copy_color);
            glDeleteTextures(1, &set->copy_depth);
        }
        set->copy_width = r->width;
        set->copy_height = r->height;
        set->copy_color = mh_texture(r->width, r->height, GL_RGBA16F, GL_RGBA, GL_HALF_FLOAT, NULL, 0, 0);
        set->copy_depth = mh_texture(r->width, r->height, GL_DEPTH24_STENCIL8, GL_DEPTH_STENCIL, GL_UNSIGNED_INT_24_8, NULL, 1, 0);
        set->copy_framebuffer = mh_framebuffer(set->copy_color, set->copy_depth, 0);
    }
    glBindFramebuffer(GL_READ_FRAMEBUFFER, r->scene_framebuffer);
    glBindFramebuffer(GL_DRAW_FRAMEBUFFER, set->copy_framebuffer);
    glBlitFramebuffer(0, 0, r->width, r->height, 0, 0, r->width, r->height, GL_COLOR_BUFFER_BIT | GL_DEPTH_BUFFER_BIT, GL_NEAREST);
    glBindFramebuffer(GL_FRAMEBUFFER, r->scene_framebuffer);
    glViewport(0, 0, r->width, r->height);
}

/* The opaque meshes and the sky as seen in a mirror lying in the water plane: the view is reflected (which flips
   the winding) and everything under the surface is clipped away. */
static void mh_water_reflection(mh_renderer *r, mh_water_state *s, const mh_water *water, const mh_scene *scene,
                                const mh_environment *env, const mh_view *view, const mh_draw *draws, int draw_count)
{
    float scale = water->reflection_scale < 0.25f ? 0.25f : (water->reflection_scale > 1.0f ? 1.0f : water->reflection_scale);
    int width = maxi(1, (int)((float)r->width * scale)), height = maxi(1, (int)((float)r->height * scale));
    if (!s->reflection_framebuffer || s->reflection_width != width || s->reflection_height != height) {
        if (s->reflection_framebuffer) {
            glDeleteFramebuffers(1, &s->reflection_framebuffer);
            glDeleteTextures(1, &s->reflection_color);
            glDeleteTextures(1, &s->reflection_depth);
        }
        s->reflection_width = width;
        s->reflection_height = height;
        s->reflection_color = mh_texture(width, height, GL_RGBA16F, GL_RGBA, GL_HALF_FLOAT, NULL, 0, 0);
        s->reflection_depth = mh_texture(width, height, GL_DEPTH24_STENCIL8, GL_DEPTH_STENCIL, GL_UNSIGNED_INT_24_8, NULL, 1, 0);
        s->reflection_framebuffer = mh_framebuffer(s->reflection_color, s->reflection_depth, 0);
    }

    float level = water->level;
    mat4 mirror = m4_mul(m4_mul(m4_translation(v3(0, -level, 0)), m4_scale(v3(1, -1, 1))), m4_translation(v3(0, level, 0)));
    mat4 mirrored_view = m4_mul(mirror, view->view);
    mat4 mirrored_vp = m4_mul(mirrored_view, view->projection);
    vec3 eye = v3(view->position.x, 2.0f * level - view->position.y, view->position.z);

    glBindFramebuffer(GL_FRAMEBUFFER, s->reflection_framebuffer);
    glViewport(0, 0, width, height);
    glDepthMask(GL_TRUE);
    glEnable(GL_DEPTH_TEST);
    glDepthFunc(GL_LESS);
    glDisable(GL_BLEND);
    glClearColor(0.0f, 0.0f, 0.0f, 1.0f);
    glClear(GL_COLOR_BUFFER_BIT | GL_DEPTH_BUFFER_BIT);

    mh_use(r->mesh_program);
    mh_set_m4("uViewProjection", mirrored_vp);
    mh_set_v3("uCameraPosition", eye);
    mh_set_v4("uClipPlane", v4(0.0f, 1.0f, 0.0f, -(level - 0.03f)));
    glEnable(GL_CLIP_DISTANCE0);
    glEnable(GL_CULL_FACE);
    glCullFace(GL_BACK);
    glFrontFace(GL_CW);
    for (int i = 0; i < draw_count; i++)
        if (!draws[i].renderer->transparent)
            mh_draw_item(&draws[i]);
    glDisable(GL_CLIP_DISTANCE0);
    glFrontFace(GL_CCW);
    mh_set_v4("uClipPlane", v4(0.0f, 0.0f, 0.0f, 0.0f));
    mh_draw_skybox(r, scene, env, mirrored_vp, eye);
}

/* Draws the scene's bodies of water over the opaque meshes and sky drawn so far. `scene` is the active one (sky, ambient
   light); the water of every loaded scene is drawn. Leaves the mesh program in use with the main view's uniforms. */
static void mh_water_draw(mh_renderer *r, const mh_world *w, const mh_environment *env, const mh_view *view,
                          const mh_draw *draws, int draw_count)
{
    int total = 0;
    for (int si = 0; si < w->count; si++)
        total += w->scenes[si].scene.water_count;
    if (total == 0)
        return;
    if (!r->water)
        r->water = mh_water_set_create();
    struct mh_water_set *set = r->water;
    const mh_scene *scene = &w->scenes[0].scene;
    double now = glfwGetTime();
    mat4 view_projection = m4_mul(view->view, view->projection);

    /* Water is hidden from below: there is no underwater view. */
    for (int si = 0; si < w->count; si++)
        for (int i = 0; i < w->scenes[si].scene.water_count; i++) {
            const mh_water *water = &w->scenes[si].scene.waters[i];
            mh_water_state *s = mh_water_state_of(set, water);
            if (!s || view->position.y <= water->level + 0.02f)
                continue;
            if (now - s->last_update >= 1.0 / 30.0 || !s->has_result) {
                s->last_update = now;
                mh_ocean_update(set, s, water, (float)(now * water->speed));
                mh_water_upload(s->displacement_texture, GL_RGBA, s->displacement);
                mh_water_upload(s->slope_texture, GL_RG, s->slope);
            }
            if (water->reflection)
                mh_water_reflection(r, s, water, scene, env, view, draws, draw_count);
        }

    glBindFramebuffer(GL_FRAMEBUFFER, r->scene_framebuffer);
    glViewport(0, 0, r->width, r->height);
    mh_water_copy_scene(r, set);

    glEnable(GL_DEPTH_TEST);
    glDepthFunc(GL_LESS);
    glDepthMask(GL_TRUE);
    glDisable(GL_BLEND);
    glEnable(GL_CULL_FACE);
    glCullFace(GL_BACK);
    glFrontFace(GL_CCW);

    mh_use(set->program);
    mh_set_m4("uView", view->view);
    mh_set_m4("uProjection", view->projection);
    mh_set_v3("uViewPos", view->position);
    mh_set_f("uNear", view->near);
    mh_set_f("uFar", view->far);
    mh_set_v3("uSunDir", env->to_sun);
    mh_set_v3("uSunColor", env->sun_color);
    mh_set_v3("uAmbient", v3((scene->ambient_top.x + scene->ambient_horizon.x) * 0.5f,
                             (scene->ambient_top.y + scene->ambient_horizon.y) * 0.5f,
                             (scene->ambient_top.z + scene->ambient_horizon.z) * 0.5f));
    mh_set_texture("uSceneColor", 1, set->copy_color);
    mh_set_texture("uSceneDepth", 2, set->copy_depth);
    mh_set_texture("uRippleMap", 3, set->ripple);

    for (int si = 0; si < w->count; si++)
        for (int i = 0; i < w->scenes[si].scene.water_count; i++) {
            const mh_water *water = &w->scenes[si].scene.waters[i];
            mh_water_state *s = mh_water_state_of(set, water);
            if (!s || !s->has_result || view->position.y <= water->level + 0.02f)
                continue;
            int reflect = water->reflection && s->reflection_framebuffer;
            mh_set_i("uReflect", reflect);
            mh_set_texture("uReflection", 0, reflect ? s->reflection_color : set->ripple);
            mh_set_texture("uOceanDisplacement", 4, s->displacement_texture);
            mh_set_texture("uOceanSlope", 5, s->slope_texture);

            float sx = fmaxf(water->size.x, 1.0f), sz = fmaxf(water->size.y, 1.0f);
            mat4 model = m4_mul(m4_scale(v3(sx, 1.0f, sz)),
                                m4_translation(v3(water->center.x - sx * 0.5f, water->level, water->center.y - sz * 0.5f)));
            mh_set_m4("uModel", model);
            mh_set_v2("uCellSize", v2(sx / MH_WATER_CELLS, sz / MH_WATER_CELLS));
            mh_set_v4("uWaterRect", v4(water->center.x, water->center.y, sx * 0.5f, sz * 0.5f));
            mh_set_f("uEdgeFade", fmaxf(water->edge_fade, 0.0f));
            mh_set_f("uTime", (float)(now * water->speed));
            mh_set_f("uPatchSize", s->patch);
            mh_set_f("uOceanTexel", s->patch / (float)MH_OCEAN_N);
            mh_set_f("uWaveHeight", fmaxf(water->wave_height, 1e-4f));
            mh_set_v3("uShallowColor", water->shallow_color);
            mh_set_v3("uDeepColor", water->deep_color);
            mh_set_v3("uAbsorption", water->absorption);
            mh_set_f("uDepthColorRate", water->depth_color_rate);
            mh_set_v2("uWind", water->wind);
            mh_set_f("uRippleStrength", water->ripple_strength);
            mh_set_f("uRippleScale", water->ripple_scale);
            mh_set_f("uReflectionDistortion", water->reflection_distortion);
            mh_set_f("uRefractionStrength", water->refraction_strength);
            mh_set_f("uFresnelF0", water->fresnel_f0);
            mh_set_f("uSpecularStrength", water->specular_strength);
            mh_set_f("uShininess", fmaxf(water->shininess, 1.0f));
            mh_set_f("uSparkle", fmaxf(water->sparkle, 0.0f));
            mh_set_f("uCrestLight", fmaxf(water->crest_light, 0.0f));
            mh_set_f("uFoamAmount", water->foam_amount);
            mh_set_f("uShoreFoam", water->shore_foam_width);
            mh_set_f("uEdgeSoftness", water->edge_softness);
            glBindVertexArray(set->vao);
            glDrawElements(GL_TRIANGLES, set->index_count, GL_UNSIGNED_INT, (void *)0);
        }
    glBindVertexArray(0);

    /* Back to the meshes: their program, the main view, and the shadow maps on units 5 and 6. */
    mh_use(r->mesh_program);
    mh_set_m4("uViewProjection", view_projection);
    mh_set_v3("uCameraPosition", view->position);
}
