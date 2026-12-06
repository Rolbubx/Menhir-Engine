/* The sky's volumetric clouds: the tileable noise textures (the same as the editor's CloudNoise, from the
   same seed) and the uniforms the sky shader ray-marches them with (GLRenderer.SetClouds). */
#include <stdlib.h>
#include <math.h>

#define MH_CLOUD_SHAPE_SIZE 64
#define MH_CLOUD_DETAIL_SIZE 32
#define MH_CLOUD_WEATHER_SIZE 128
#define MH_CLOUD_SHAPE_UNIT 7
#define MH_CLOUD_DETAIL_UNIT 8
#define MH_CLOUD_WEATHER_UNIT 9

static unsigned char mh_cloud_byte(float v)
{
    v = v < 0.0f ? 0.0f : v > 1.0f ? 1.0f : v;
    return (unsigned char)(v * 255.0f + 0.5f);
}

static uint32_t mh_cloud_hash(int x, int y, int z, int seed)
{
    uint32_t h = (uint32_t)seed * 747796405u + 2891336453u;
    h ^= (uint32_t)x * 374761393u;
    h = ((h << 13) | (h >> 19)) * 1274126177u;
    h ^= (uint32_t)y * 668265263u;
    h = ((h << 13) | (h >> 19)) * 1274126177u;
    h ^= (uint32_t)z * 2246822519u;
    h = (h ^ (h >> 15)) * 2654435761u;
    return h ^ (h >> 16);
}

static float mh_cloud_rand(uint32_t hash, int channel) { return (float)((hash >> (channel * 10)) & 1023u) / 1023.0f; }
static int mh_cloud_mod(int x, int m) { return ((x % m) + m) % m; }
static float mh_cloud_lerp(float a, float b, float t) { return a + (b - a) * t; }
static float mh_cloud_fade(float t) { return t * t * t * (t * (t * 6.0f - 15.0f) + 10.0f); }

/* Periodic cellular noise: 1 at a feature point, falling to 0 one cell away. */
static float mh_cloud_worley(float u, float v, float w, int cells, int seed)
{
    float px = u * (float)cells, py = v * (float)cells, pz = w * (float)cells;
    int ix = (int)floorf(px), iy = (int)floorf(py), iz = (int)floorf(pz);
    float best = 3.4e38f;
    for (int dz = -1; dz <= 1; dz++)
        for (int dy = -1; dy <= 1; dy++)
            for (int dx = -1; dx <= 1; dx++) {
                int cx = ix + dx, cy = iy + dy, cz = iz + dz;
                uint32_t h = mh_cloud_hash(mh_cloud_mod(cx, cells), mh_cloud_mod(cy, cells), mh_cloud_mod(cz, cells), seed);
                float fx = (float)cx + mh_cloud_rand(h, 0) - px;
                float fy = (float)cy + mh_cloud_rand(h, 1) - py;
                float fz = (float)cz + mh_cloud_rand(h, 2) - pz;
                float d = fx * fx + fy * fy + fz * fz;
                if (d < best)
                    best = d;
            }
    float d = sqrtf(best);
    return 1.0f - (d < 1.0f ? d : 1.0f);
}

static float mh_cloud_gradient(int cx, int cy, int cz, float dx, float dy, float dz, int cells, int seed)
{
    uint32_t h = mh_cloud_hash(mh_cloud_mod(cx, cells), mh_cloud_mod(cy, cells), mh_cloud_mod(cz, cells), seed);
    float gx = mh_cloud_rand(h, 0) * 2.0f - 1.0f, gy = mh_cloud_rand(h, 1) * 2.0f - 1.0f, gz = mh_cloud_rand(h, 2) * 2.0f - 1.0f;
    return gx * dx + gy * dy + gz * dz;
}

/* Periodic 3D gradient noise, roughly -1..1. */
static float mh_cloud_perlin(float u, float v, float w, int cells, int seed)
{
    float px = u * (float)cells, py = v * (float)cells, pz = w * (float)cells;
    int ix = (int)floorf(px), iy = (int)floorf(py), iz = (int)floorf(pz);
    float fx = px - (float)ix, fy = py - (float)iy, fz = pz - (float)iz;
    float sx = mh_cloud_fade(fx), sy = mh_cloud_fade(fy), sz = mh_cloud_fade(fz);
#define MH_CORNER(i, j, k) mh_cloud_gradient(ix + (i), iy + (j), iz + (k), fx - (float)(i), fy - (float)(j), fz - (float)(k), cells, seed)
    float x00 = mh_cloud_lerp(MH_CORNER(0, 0, 0), MH_CORNER(1, 0, 0), sx);
    float x10 = mh_cloud_lerp(MH_CORNER(0, 1, 0), MH_CORNER(1, 1, 0), sx);
    float x01 = mh_cloud_lerp(MH_CORNER(0, 0, 1), MH_CORNER(1, 0, 1), sx);
    float x11 = mh_cloud_lerp(MH_CORNER(0, 1, 1), MH_CORNER(1, 1, 1), sx);
#undef MH_CORNER
    return mh_cloud_lerp(mh_cloud_lerp(x00, x10, sy), mh_cloud_lerp(x01, x11, sy), sz) * 1.15f;
}

/* Periodic gradient-noise fBm remapped to 0..1. */
static float mh_cloud_perlin_fbm(float u, float v, float w, int base_cells, int octaves, int seed)
{
    float sum = 0.0f, amplitude = 0.5f, total = 0.0f;
    int cells = base_cells;
    for (int i = 0; i < octaves; i++) {
        sum += mh_cloud_perlin(u, v, w, cells, seed + i * 31) * amplitude;
        total += amplitude;
        amplitude *= 0.5f;
        cells *= 2;
    }
    float n = sum / total * 0.5f + 0.5f;
    return n < 0.0f ? 0.0f : n > 1.0f ? 1.0f : n;
}

static GLuint mh_cloud_volume(int size, const unsigned char *rgba)
{
    GLuint texture;
    glGenTextures(1, &texture);
    glBindTexture(GL_TEXTURE_3D, texture);
    glPixelStorei(GL_UNPACK_ALIGNMENT, 1);
    glTexImage3D(GL_TEXTURE_3D, 0, GL_RGBA8, size, size, size, 0, GL_RGBA, GL_UNSIGNED_BYTE, rgba);
    glTexParameteri(GL_TEXTURE_3D, GL_TEXTURE_WRAP_S, GL_REPEAT);
    glTexParameteri(GL_TEXTURE_3D, GL_TEXTURE_WRAP_T, GL_REPEAT);
    glTexParameteri(GL_TEXTURE_3D, GL_TEXTURE_WRAP_R, GL_REPEAT);
    glTexParameteri(GL_TEXTURE_3D, GL_TEXTURE_MAG_FILTER, GL_LINEAR);
    glTexParameteri(GL_TEXTURE_3D, GL_TEXTURE_MIN_FILTER, GL_LINEAR_MIPMAP_LINEAR);
    glGenerateMipmap(GL_TEXTURE_3D);
    glBindTexture(GL_TEXTURE_3D, 0);
    return texture;
}

/* Builds the three noise textures from the seed (RGBA8 shape and detail volumes, R8 weather map). */
static void mh_cloud_build_textures(GLuint *shape, GLuint *detail, GLuint *weather, int seed)
{
    int size = MH_CLOUD_SHAPE_SIZE;
    unsigned char *data = mh_alloc((size_t)size * size * size * 4);
    for (int z = 0; z < size; z++)
        for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++) {
                float u = ((float)x + 0.5f) / (float)size, v = ((float)y + 0.5f) / (float)size,
                      w = ((float)z + 0.5f) / (float)size;
                float worley4 = mh_cloud_worley(u, v, w, 4, seed);
                float perlin = mh_cloud_perlin_fbm(u, v, w, 4, 3, seed + 1);
                float perlin_worley = worley4 + perlin * (1.0f - worley4);
                unsigned char *p = data + (((size_t)z * size + y) * size + x) * 4;
                p[0] = mh_cloud_byte(perlin_worley);
                p[1] = mh_cloud_byte(worley4);
                p[2] = mh_cloud_byte(mh_cloud_worley(u, v, w, 8, seed + 2));
                p[3] = mh_cloud_byte(mh_cloud_worley(u, v, w, 16, seed + 3));
            }
    *shape = mh_cloud_volume(size, data);
    free(data);

    size = MH_CLOUD_DETAIL_SIZE;
    data = mh_alloc((size_t)size * size * size * 4);
    for (int z = 0; z < size; z++)
        for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++) {
                float u = ((float)x + 0.5f) / (float)size, v = ((float)y + 0.5f) / (float)size,
                      w = ((float)z + 0.5f) / (float)size;
                unsigned char *p = data + (((size_t)z * size + y) * size + x) * 4;
                p[0] = mh_cloud_byte(mh_cloud_worley(u, v, w, 2, seed + 100));
                p[1] = mh_cloud_byte(mh_cloud_worley(u, v, w, 4, seed + 101));
                p[2] = mh_cloud_byte(mh_cloud_worley(u, v, w, 8, seed + 102));
                p[3] = 255;
            }
    *detail = mh_cloud_volume(size, data);
    free(data);

    size = MH_CLOUD_WEATHER_SIZE;
    data = mh_alloc((size_t)size * size);
    for (int y = 0; y < size; y++)
        for (int x = 0; x < size; x++) {
            float u = ((float)x + 0.5f) / (float)size, v = ((float)y + 0.5f) / (float)size;
            float n = mh_cloud_perlin_fbm(u, v, 0.37f, 4, 4, seed + 200);
            data[y * size + x] = mh_cloud_byte((n - 0.5f) * 1.8f + 0.5f);
        }
    *weather = mh_texture(size, size, GL_R8, GL_RED, GL_UNSIGNED_BYTE, data, 0, 1);
    free(data);
}
