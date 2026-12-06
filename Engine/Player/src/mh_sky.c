/* The Nishita sky (Lighting/NishitaSky.cs): the air's coefficients as the sky shader gets them, and the sunlight
   that reaches the ground, which lights the clouds. */
#include <math.h>

typedef struct {
    vec3 rayleigh;
    float mie, rayleigh_height, mie_height, mie_g, planet_radius, top_radius, intensity, sun_radius, sun_disc;
} mh_air;

static float mh_pow4(float x) { return x * x * x * x; }

static mh_air mh_air_from(const mh_scene *scene)
{
    mh_air air;
    /* The tint shifts the wavelengths the air scatters (gray: the neutral air). */
    vec3 tint = scene->sky_tint_gamma;
    float wx = 0.5f + 0.3f * (1.0f - tint.x), wy = 0.5f + 0.3f * (1.0f - tint.y), wz = 0.5f + 0.3f * (1.0f - tint.z);
    float t = scene->atmosphere_thickness;
    air.rayleigh = v3(5.8e-3f * mh_pow4(0.65f / wx) * t, 13.5e-3f * mh_pow4(0.65f / wy) * t,
                      33.1e-3f * mh_pow4(0.65f / wz) * t);
    air.mie = fmaxf(scene->mie_coefficient, 0.0f) * t;
    air.rayleigh_height = fmaxf(scene->rayleigh_height, 0.01f);
    air.mie_height = fmaxf(scene->mie_height, 0.01f);
    air.mie_g = fminf(fmaxf(scene->mie_anisotropy, 0.0f), 0.99f);
    air.planet_radius = fmaxf(scene->planet_radius, 100.0f);
    air.top_radius = air.planet_radius + fmaxf(scene->atmosphere_height, 1.0f);
    air.intensity = fmaxf(scene->brightness, 0.0f) * scene->exposure;
    air.sun_radius = 0.53f * fmaxf(scene->sun_size, 0.001f) / 0.04f * 3.14159265f / 180.0f;
    air.sun_disc = scene->sun_disk == 0 ? 0.0f : 35.0f;
    return air;
}

static int mh_ray_sphere(vec3 origin, vec3 dir, float radius, float *t0, float *t1)
{
    float b = origin.x * dir.x + origin.y * dir.y + origin.z * dir.z;
    float c = origin.x * origin.x + origin.y * origin.y + origin.z * origin.z - radius * radius;
    float disc = b * b - c;
    if (disc < 0.0f) {
        *t0 = *t1 = 0.0f;
        return 0;
    }
    float s = sqrtf(disc);
    *t0 = -b - s;
    *t1 = -b + s;
    return 1;
}

/* The fraction of the sunlight that reaches the ground, per channel (zero below the horizon). */
static vec3 mh_sun_transmittance(const mh_air *air, vec3 to_sun)
{
    vec3 origin = v3(0.0f, air->planet_radius + 0.002f, 0.0f);
    float p0, p1, top;
    if (mh_ray_sphere(origin, to_sun, air->planet_radius, &p0, &p1) && p0 > 0.0f)
        return v3(0, 0, 0);
    if (!mh_ray_sphere(origin, to_sun, air->top_radius, &p0, &top))
        return v3(1, 1, 1);
    const int steps = 64;
    float ds = top / (float)steps, od_r = 0.0f, od_m = 0.0f;
    for (int i = 0; i < steps; i++) {
        vec3 p = v3_add(origin, v3_scale(to_sun, ds * ((float)i + 0.5f)));
        float h = v3_length(p) - air->planet_radius;
        od_r += expf(-h / air->rayleigh_height) * ds;
        od_m += expf(-h / air->mie_height) * ds;
    }
    float m = air->mie * 1.1f * od_m;
    return v3(expf(-(air->rayleigh.x * od_r + m)), expf(-(air->rayleigh.y * od_r + m)), expf(-(air->rayleigh.z * od_r + m)));
}
