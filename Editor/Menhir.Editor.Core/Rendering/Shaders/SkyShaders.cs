namespace Menhir.Editor.Rendering.OpenGL;

/// <summary>
/// The procedural skybox: the same scattering as <see cref="Lighting.SkyModel"/> (which documents
/// it), evaluated per pixel, plus the sun disk. Drawn as a full-screen triangle at the far plane.
/// </summary>
public static class SkyShaders
{
    public const string Vertex = """
        #version 330 core
        uniform mat4 uInverseViewProjection;
        out vec3 vRay;

        void main()
        {
            // Full-screen triangle from the vertex index: (-1,-1), (3,-1), (-1,3).
            vec2 ndc = vec2(gl_VertexID == 1 ? 3.0 : -1.0, gl_VertexID == 2 ? 3.0 : -1.0);
            vec4 nearPoint = uInverseViewProjection * vec4(ndc, -1.0, 1.0);
            vec4 farPoint = uInverseViewProjection * vec4(ndc, 1.0, 1.0);
            vRay = farPoint.xyz / farPoint.w - nearPoint.xyz / nearPoint.w;
            gl_Position = vec4(ndc, 1.0, 1.0);
        }
        """;

    public const string Fragment = """
        #version 330 core
        in vec3 vRay;

        uniform vec3 uToSun;
        uniform vec3 uSunColor;     // light color times intensity; zero: no sun disk
        uniform int uSunDisk;       // 0 none, 1 simple, 2 high quality
        uniform float uSunSize;
        uniform float uSunSizeConvergence;
        uniform float uAtmosphereThickness;
        uniform vec3 uSkyTintGamma;
        uniform vec3 uGroundColor;
        uniform float uExposure;

        // Volumetric clouds (world units: metres). See ProceduralSkybox.Clouds.
        uniform int uClouds;
        uniform sampler3D uCloudShape;
        uniform sampler3D uCloudDetail;
        uniform sampler2D uCloudWeather;    // periodic noise (red): where clouds gather and how tall they grow
        uniform vec3 uCameraPos;
        uniform float uCloudMin;            // base height
        uniform float uCloudMax;            // top height
        uniform float uCloudCoverage;
        uniform float uCloudDensity;
        uniform float uCloudShapeScale;     // 1 / metres per noise tile
        uniform float uCloudDetailTiling;
        uniform float uCloudDetailStrength;
        uniform vec3 uCloudOffset;          // wind drift
        uniform int uCloudSteps;
        uniform int uCloudLightSteps;
        uniform vec3 uCloudSunColor;        // the sun's light on the clouds, before the air reddens it
        uniform vec3 uCloudAmbient;         // the sky's light on the shaded sides
        uniform float uCloudSunIntensity;
        uniform float uCloudAnisotropy;
        uniform float uCloudMaxDistance;
        uniform float uCloudHaze;
        uniform float uCloudTime;           // seconds
        uniform float uCloudEvolution;
        uniform float uCloudWeatherScale;   // 1 / metres of the weather pattern
        uniform float uCloudVariation;
        // The Nishita model (AtmosphereModel.Nishita): kilometres. See NishitaSky.
        uniform int uModel;                 // 0 Hillaire (the code above), 1 Nishita
        uniform vec3 uBetaR;                // Rayleigh scattering per km
        uniform float uBetaM;               // Mie scattering per km
        uniform float uHr;                  // scale heights in km
        uniform float uHm;
        uniform float uMieG;
        uniform float uPlanetRadius;
        uniform float uAtmosphereRadius;
        uniform float uCameraHeightKm;
        uniform float uSkyIntensity;        // brightness times exposure
        uniform float uSunDiscBrightness;   // 0: no disc
        uniform float uSunRadius;           // angular radius in radians
        uniform int uStars;
        uniform vec3 uSunTint;              // the sunlight that reaches the ground, per channel (it lights the clouds)

        out vec4 fragColor;

        // The atmosphere of Lighting.SkyModel (which documents it); distances in km.
        const float kPlanetRadius = 6360.0;
        const float kAtmosphereRadius = 6420.0;
        const float kCameraHeight = 0.002;
        const vec3 kRayleighScattering = vec3(5.802e-3, 13.558e-3, 33.1e-3);
        const float kRayleighHeight = 8.0;
        const float kMieScattering = 3.996e-3;
        const float kMieExtinction = 4.44e-3;
        const float kMieHeight = 1.2;
        const float kMieG = 0.8;
        const vec3 kOzoneAbsorption = vec3(0.650e-3, 1.881e-3, 0.085e-3);
        const float kOzoneCenter = 25.0;
        const float kOzoneHalfWidth = 15.0;
        const float kSunIrradiance = 6.5;
        const float kMultiScatterExtinction = 0.2;
        const float kMultiScatterStrength = 0.9;
        const float kGroundLight = 0.35;
        const int kViewSamples = 24;
        const int kSunSamples = 6;
        const float kSkyGroundThreshold = 0.02;
        const float kMaxGroundDistance = 200.0;
        const float kDiskMieG = -0.990;
        const float kDiskMieG2 = 0.9801;
        const float PI = 3.14159265;

        vec3 gRayleigh;
        float gMie;
        float gMieAbsorbed;

        vec3 Extinction(float height)
        {
            float r = exp(-height / kRayleighHeight);
            float m = exp(-height / kMieHeight);
            float o = max(0.0, 1.0 - abs(height - kOzoneCenter) / kOzoneHalfWidth);
            return gRayleigh * r + (gMie + gMieAbsorbed) * m + kOzoneAbsorption * o;
        }

        float RayAtmosphere(vec3 origin, vec3 dir)
        {
            float b = dot(origin, dir);
            float c = dot(origin, origin) - kAtmosphereRadius * kAtmosphereRadius;
            return -b + sqrt(max(b * b - c, 0.0));
        }

        bool HitsPlanet(vec3 origin, vec3 dir)
        {
            float b = dot(origin, dir);
            float c = dot(origin, origin) - kPlanetRadius * kPlanetRadius;
            return b < 0.0 && b * b - c > 0.0;
        }

        vec3 SunOpticalDepth(vec3 position)
        {
            float len = RayAtmosphere(position, uToSun);
            float stepLength = len / float(kSunSamples);
            vec3 depth = vec3(0.0);
            for (int i = 0; i < kSunSamples; i++)
                depth += Extinction(length(position + uToSun * ((float(i) + 0.5) * stepLength)) - kPlanetRadius) * stepLength;
            return depth;
        }

        vec3 SunTransmittance(vec3 position)
        {
            return HitsPlanet(position, uToSun) ? vec3(0.0) : exp(-SunOpticalDepth(position));
        }

        float RayleighPhase(float c) { return 3.0 / (16.0 * PI) * (1.0 + c * c); }

        float CornetteShanks(float c)
        {
            float g2 = kMieG * kMieG;
            float k = 3.0 / (8.0 * PI) * (1.0 - g2) / (2.0 + g2);
            return k * (1.0 + c * c) / pow(1.0 + g2 - 2.0 * kMieG * c, 1.5);
        }

        // Light scattered towards the eye along a ray of len km, and the ray's transmittance.
        void March(vec3 origin, vec3 dir, float len, out vec3 light, out vec3 transmittance)
        {
            float c = dot(dir, uToSun);
            float rayleighPhase = RayleighPhase(c);
            float miePhase = CornetteShanks(c);
            light = vec3(0.0);
            transmittance = vec3(1.0);
            for (int i = 0; i < kViewSamples; i++)
            {
                float x0 = float(i) / float(kViewSamples);
                float x1 = float(i + 1) / float(kViewSamples);
                float t0 = len * x0 * x0;
                float t1 = len * x1 * x1;
                float stepLength = t1 - t0;
                vec3 position = origin + dir * ((t0 + t1) * 0.5);
                float height = length(position) - kPlanetRadius;

                vec3 scatterRayleigh = gRayleigh * exp(-height / kRayleighHeight);
                float scatterMie = gMie * exp(-height / kMieHeight);
                vec3 extinction = Extinction(height);
                vec3 stepTransmittance = exp(-extinction * stepLength);

                vec3 sunLight = vec3(0.0);
                vec3 sunLightMulti = vec3(0.0);
                if (!HitsPlanet(position, uToSun))
                {
                    vec3 depth = SunOpticalDepth(position);
                    sunLight = exp(-depth);
                    sunLightMulti = exp(-depth * kMultiScatterExtinction);
                }
                vec3 inscatter = sunLight * (scatterRayleigh * rayleighPhase + scatterMie * miePhase)
                    + sunLightMulti * (scatterRayleigh + scatterMie) * (kMultiScatterStrength / (4.0 * PI));

                vec3 integral = (inscatter - inscatter * stepTransmittance) / max(extinction, vec3(1e-9));
                light += transmittance * integral;
                transmittance *= stepTransmittance;
            }
        }

        float MiePhase(float eyeCos, float eyeCos2)
        {
            float temp = 1.0 + kDiskMieG2 - 2.0 * kDiskMieG * eyeCos;
            temp = pow(temp, pow(uSunSize, 0.65) * 10.0);
            temp = max(temp, 1.0e-4);
            return 1.5 * ((1.0 - kDiskMieG2) / (2.0 + kDiskMieG2)) * (1.0 + eyeCos2) / temp;
        }

        float SunAttenuation(vec3 ray)
        {
            if (uSunDisk == 1)
            {
                float dist = length(uToSun - ray);
                float spot = 1.0 - smoothstep(0.0, uSunSize, dist);
                return spot * spot;
            }
            float focusedEyeCos = pow(clamp(dot(uToSun, ray), 0.0, 1.0), uSunSizeConvergence);
            return MiePhase(-focusedEyeCos, focusedEyeCos * focusedEyeCos);
        }

        // ---- volumetric clouds ---------------------------------------------------------------------------
        // A slab of 3D-noise density, ray-marched with Beer-Lambert absorption, a dual-lobe Henyey-Greenstein
        // phase function (silver lining), self-shadowing towards the sun and the sky's light on the shaded
        // sides. The same technique as the clouds of the Solcite engine.

        const float kCloudSigma = 0.006;   // extinction per metre at density 1

        vec3 gCloudSun;       // the sun's light at the clouds, reddened by the air it crossed
        vec3 gCloudAmbient;

        float RemapRange(float v, float a, float b, float c, float d)
        {
            return c + (v - a) / (b - a) * (d - c);
        }

        float HenyeyGreenstein(float cosTheta, float g)
        {
            float g2 = g * g;
            return (1.0 - g2) / (4.0 * PI * pow(1.0 + g2 - 2.0 * g * cosTheta, 1.5));
        }

        float InterleavedGradientNoise(vec2 p)
        {
            return fract(52.9829189 * fract(dot(p, vec2(0.06711056, 0.00583715))));
        }

        // 0..1: how much cloud the weather wants here. Two drifting copies of the noise: it never repeats and slowly changes.
        float CloudWeather(vec2 xz)
        {
            vec2 uv = xz * uCloudWeatherScale;
            float t = uCloudTime * uCloudEvolution * 0.0004;
            float a = texture(uCloudWeather, uv + vec2(t, t * 0.6)).r;
            float b = texture(uCloudWeather, uv * 1.73 + vec2(-t * 0.8, t * 1.1) + 0.37).r;
            return clamp(a * 0.65 + b * 0.35, 0.0, 1.0);
        }

        // The cloud shapes billow and change: the 3D noise is read at a slowly moving height.
        vec3 CloudEvolve() { return vec3(0.0, uCloudTime * uCloudEvolution * 0.0015, 0.0); }

        // 0..1 cloud density at a world position (metres); lod picks the noise mip level.
        float CloudDensity(vec3 p, float lod, bool detail)
        {
            float h = (p.y - uCloudMin) / (uCloudMax - uCloudMin);
            if (h <= 0.0 || h >= 1.0) return 0.0;

            // Random weather: how much cloud here, and how tall it grows (towers where it is thick, flat where thin).
            float weather = CloudWeather(p.xz + uCloudOffset.xz);
            float top = mix(1.0, 0.35 + 0.65 * weather, uCloudVariation);
            float profile = smoothstep(0.0, 0.12, h) * (1.0 - smoothstep(top * 0.55, top, h));

            vec3 q = (p + uCloudOffset) * uCloudShapeScale;
            vec4 n = textureLod(uCloudShape, q + CloudEvolve(), lod);
            float worleyFbm = n.g * 0.625 + n.b * 0.25 + n.a * 0.125;
            // The Perlin-Worley channel only spans ~0.35..1, so stretch it to 0..1 and carve it with the Worley fBm.
            float baseShape = clamp((n.r - 0.35) / 0.65, 0.0, 1.0);
            float shape = baseShape * (0.4 + 0.6 * clamp(worleyFbm / 0.8, 0.0, 1.0));

            float coverage = clamp(uCloudCoverage + (weather - 0.5) * 1.4 * uCloudVariation, 0.0, 1.0);
            if (coverage <= 0.001) return 0.0;

            float density = RemapRange(shape * profile, 1.0 - coverage, 1.0, 0.0, 1.0);
            if (density <= 0.0) return 0.0;

            if (detail)
            {
                vec3 dn = textureLod(uCloudDetail, (q + CloudEvolve() * 3.0) * uCloudDetailTiling, max(lod - 2.0, 0.0)).rgb;
                float detailFbm = dn.r * 0.625 + dn.g * 0.25 + dn.b * 0.125;
                // Wispy at the top, billowy at the bottom
                float erosion = mix(detailFbm, 1.0 - detailFbm, clamp(h * 4.0, 0.0, 1.0)) * uCloudDetailStrength;
                density = RemapRange(density, erosion, 1.0, 0.0, 1.0);
            }
            return clamp(density, 0.0, 1.0) * uCloudDensity;
        }

        // Optical depth from p towards the sun.
        float CloudLightDepth(vec3 p)
        {
            float od = 0.0;
            float len = 100.0;
            for (int i = 0; i < uCloudLightSteps; ++i)
            {
                p += uToSun * len;
                od += CloudDensity(p, 2.5, false) * len;
                len *= 1.8;
            }
            return od * kCloudSigma;
        }

        // The sky color seen through the clouds along dir (skyColor: the clear sky in that direction, sun disk included).
        vec3 ApplyClouds(vec3 skyColor, vec3 dir)
        {
            if (uClouds == 0 || dir.y < 0.004 || uCameraPos.y >= uCloudMax) return skyColor;

            float t0 = max((uCloudMin - uCameraPos.y) / dir.y, 0.0);
            float t1 = min((uCloudMax - uCameraPos.y) / dir.y, uCloudMaxDistance);
            if (t1 <= t0) return skyColor;

            float ds = (t1 - t0) / float(uCloudSteps);
            float t = t0 + ds * InterleavedGradientNoise(gl_FragCoord.xy);
            float lod = clamp(log2(max(ds * uCloudShapeScale * 64.0, 1.0)), 0.0, 5.0);

            float cosTheta = dot(dir, uToSun);
            float phase = 0.55 * HenyeyGreenstein(cosTheta, uCloudAnisotropy)
                        + 0.45 * HenyeyGreenstein(cosTheta, -0.3);
            phase *= 4.0 * PI * 0.5;   // isotropic scattering would give 1.0 (scaled to keep clouds from glowing)

            vec3 scattered = vec3(0.0);
            float transmittance = 1.0;

            for (int i = 0; i < uCloudSteps; ++i)
            {
                vec3 p = uCameraPos + dir * t;
                float d = CloudDensity(p, lod, true);
                if (d > 0.002)
                {
                    float lightOd = CloudLightDepth(p);
                    // Beer's law plus a cheap multiple-scattering term so deep cloud is not pitch black
                    float energy = max(exp(-lightOd), exp(-lightOd * 0.25) * 0.7);
                    float heightFrac = (p.y - uCloudMin) / (uCloudMax - uCloudMin);

                    vec3 light = gCloudSun * energy * phase + gCloudAmbient * mix(0.55, 1.0, heightFrac);
                    float stepTransmittance = exp(-d * kCloudSigma * ds);
                    scattered += transmittance * light * (1.0 - stepTransmittance);
                    transmittance *= stepTransmittance;
                    if (transmittance < 0.01) break;
                }
                t += ds;
            }

            // Distant clouds fade into the sky, and clouds thin out towards the horizon.
            float haze = 1.0 - exp(-(t0 + t1) * 0.5 * uCloudHaze);
            float horizon = smoothstep(0.004, 0.08, dir.y);
            float coverage = (1.0 - transmittance) * horizon;

            vec3 clouds = mix(scattered, skyColor * (1.0 - transmittance), haze) * horizon;
            return skyColor * (1.0 - coverage) + clouds;
        }


        // ---- the Nishita model: single scattering, Rayleigh and Mie (the Solcite engine's sky) -----------------

        bool RaySphere(vec3 origin, vec3 dir, float radius, out float t0, out float t1)
        {
            float b = dot(origin, dir);
            float c = dot(origin, origin) - radius * radius;
            float disc = b * b - c;
            if (disc < 0.0) { t0 = 0.0; t1 = 0.0; return false; }
            float s = sqrt(disc);
            t0 = -b - s;
            t1 = -b + s;
            return true;
        }

        float Hash31(vec3 p)
        {
            p = fract(p * 0.1031);
            p += dot(p, p.zyx + 31.32);
            return fract((p.x + p.y) * p.z);
        }

        vec3 StarField(vec3 dir)
        {
            vec3 scaled = dir * 500.0;
            vec3 cell = floor(scaled);
            float h = Hash31(cell);
            float d = length(fract(scaled) - 0.5);
            float star = smoothstep(0.9985, 1.0, h) * smoothstep(0.5, 0.15, d);
            float temperature = Hash31(cell + 17.0);
            vec3 tint = mix(vec3(1.0, 0.8, 0.65), vec3(0.7, 0.8, 1.0), temperature);
            return tint * star * (0.4 + 0.6 * Hash31(cell + 5.0));
        }

        const int kNishitaViewSteps = 16;
        const int kNishitaLightSteps = 8;

        vec3 NishitaAtmosphere(vec3 dir)
        {
            vec3 origin = vec3(0.0, uPlanetRadius + uCameraHeightKm, 0.0);

            float t0, t1;
            if (!RaySphere(origin, dir, uAtmosphereRadius, t0, t1)) return vec3(0.0);
            t0 = max(t0, 0.0);

            float p0, p1;
            bool hitsPlanet = RaySphere(origin, dir, uPlanetRadius, p0, p1) && p0 > 0.0;
            float tMax = hitsPlanet ? p0 : t1;

            float mu = dot(dir, uToSun);
            float g = uMieG;
            float phaseR = 3.0 / (16.0 * PI) * (1.0 + mu * mu);
            float phaseM = 3.0 / (8.0 * PI) * ((1.0 - g * g) * (1.0 + mu * mu))
                         / ((2.0 + g * g) * pow(1.0 + g * g - 2.0 * g * mu, 1.5));

            float ds = (tMax - t0) / float(kNishitaViewSteps);
            float odR = 0.0, odM = 0.0;
            vec3 sumR = vec3(0.0), sumM = vec3(0.0);

            for (int i = 0; i < kNishitaViewSteps; ++i)
            {
                vec3 pos = origin + dir * (t0 + ds * (float(i) + 0.5));
                float h = length(pos) - uPlanetRadius;
                float hr = exp(-h / uHr) * ds;
                float hm = exp(-h / uHm) * ds;
                odR += hr;
                odM += hm;

                float s0, s1;
                if (RaySphere(pos, uToSun, uPlanetRadius, s0, s1) && s0 > 0.0) continue; // planet shadow
                float l0, l1;
                RaySphere(pos, uToSun, uAtmosphereRadius, l0, l1);

                float lds = l1 / float(kNishitaLightSteps);
                float lodR = 0.0, lodM = 0.0;
                for (int j = 0; j < kNishitaLightSteps; ++j)
                {
                    float lh = length(pos + uToSun * (lds * (float(j) + 0.5))) - uPlanetRadius;
                    lodR += exp(-lh / uHr) * lds;
                    lodM += exp(-lh / uHm) * lds;
                }

                vec3 tau = uBetaR * (odR + lodR) + vec3(uBetaM * 1.1) * (odM + lodM);
                vec3 attenuation = exp(-tau);
                sumR += attenuation * hr;
                sumM += attenuation * hm;
            }

            vec3 color = (sumR * uBetaR * phaseR + sumM * uBetaM * phaseM) * uSkyIntensity;
            vec3 transmittance = exp(-(uBetaR * odR + vec3(uBetaM * 1.1) * odM));

            if (hitsPlanet)
            {
                // Rough ground: its color lit by the sun and the sky, dimmed by the air in between.
                float daylight = smoothstep(-0.1, 0.3, uToSun.y);
                color += uGroundColor * transmittance * uSkyIntensity * 0.07 * daylight;
            }
            else
            {
                float night = 1.0 - smoothstep(-0.15, 0.02, uToSun.y);
                if (uStars != 0 && night > 0.0)
                    color += StarField(dir) * night * 6.0 * transmittance;

                // Sun disc, reddened and dimmed by the atmosphere along the view ray.
                float disc = smoothstep(cos(uSunRadius * 1.15), cos(uSunRadius * 0.85), mu);
                color += disc * uSunDiscBrightness * transmittance;

                // The clouds are lit by the sunlight that reaches the ground (reddened at sunset) and by the sky's ambient light.
                gCloudSun = uSunColor * uCloudSunIntensity * uSunTint;
                gCloudAmbient = uCloudAmbient;
                color = ApplyClouds(color, dir);
            }
            return color;
        }


        void main()
        {
            vec3 eyeRay = normalize(vRay);

            if (uModel == 1)
            {
                fragColor = vec4(NishitaAtmosphere(eyeRay), 1.0);
                return;
            }

            // The tint shifts the wavelengths the air scatters (gray: the real air).
            vec3 w = mix(vec3(0.5), vec3(0.8), vec3(1.0) - uSkyTintGamma);
            vec3 ratio = vec3(0.65) / w;
            gRayleigh = kRayleighScattering * ratio * ratio * ratio * ratio * uAtmosphereThickness;
            gMie = kMieScattering * uAtmosphereThickness;
            gMieAbsorbed = (kMieExtinction - kMieScattering) * uAtmosphereThickness;

            vec3 cameraPos = vec3(0.0, kPlanetRadius + kCameraHeight, 0.0);

            // The sky (below the horizon: its edge, whose color the ground blends into).
            vec3 skyRay = eyeRay;
            if (eyeRay.y < 0.0)
            {
                vec3 flatRay = vec3(eyeRay.x, 0.0, eyeRay.z);
                skyRay = dot(flatRay, flatRay) < 1e-8 ? vec3(1.0, 0.0, 0.0) : normalize(flatRay);
            }
            vec3 skyLight, skyTransmittance;
            March(cameraPos, skyRay, RayAtmosphere(cameraPos, skyRay), skyLight, skyTransmittance);
            vec3 color = uExposure * kSunIrradiance * skyLight;

            float y = -eyeRay.y / kSkyGroundThreshold;
            if (eyeRay.y < 0.0)
            {
                // The ground, lit by the sun and the sky, seen through the air in between.
                float dist = min(kCameraHeight / -eyeRay.y, kMaxGroundDistance);
                vec3 hit = cameraPos + eyeRay * dist;
                vec3 groundLight, groundTransmittance;
                March(cameraPos, eyeRay, dist, groundLight, groundTransmittance);
                vec3 up = normalize(hit);
                vec3 sunAtGround = SunTransmittance(hit + up * 0.001);
                float sunHeight = dot(up, uToSun);
                vec3 direct = sunAtGround * max(sunHeight, 0.0);
                vec3 ambient = vec3(0.12, 0.17, 0.25) * smoothstep(-0.05, 0.15, sunHeight);
                vec3 reflected = kGroundLight * uGroundColor * (direct / PI + ambient) * groundTransmittance;
                vec3 groundColor = uExposure * kSunIrradiance * (groundLight + reflected);
                color = mix(color, groundColor, clamp(y, 0.0, 1.0));
            }

            if (y < 0.0 && uSunDisk != 0)
            {
                float factor = uSunDisk == 1 ? 27.0 : 15.0;
                float lightIntensity = clamp(length(uSunColor), 0.25, 1.0);
                vec3 sunColor = factor * clamp(skyTransmittance, 0.0, 1.0) * uSunColor / lightIntensity;
                color += sunColor * SunAttenuation(eyeRay);
            }

            if (uClouds != 0 && eyeRay.y > 0.0)
            {
                // The sun's light at the clouds, reddened by the air it crossed to get there (none after sunset).
                float cloudHeightKm = kCameraHeight + 0.0005 * (uCloudMin + uCloudMax);
                vec3 cloudPos = vec3(0.0, kPlanetRadius + cloudHeightKm, 0.0);
                gCloudSun = uSunColor * uCloudSunIntensity * SunTransmittance(cloudPos);
                gCloudAmbient = uCloudAmbient;
                color = ApplyClouds(color, eyeRay);
            }

            fragColor = vec4(color, 1.0);
        }
        """;
}
