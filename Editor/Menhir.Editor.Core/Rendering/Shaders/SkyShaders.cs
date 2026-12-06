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

        void main()
        {
            vec3 eyeRay = normalize(vRay);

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

            fragColor = vec4(color, 1.0);
        }
        """;
}
