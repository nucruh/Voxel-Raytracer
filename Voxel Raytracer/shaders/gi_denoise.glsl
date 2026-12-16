#version 430 core
layout (location = 0) out vec4 FragColor;

uniform sampler2D uGlobalIllumination;
uniform sampler2D uAlbedo;
uniform sampler2D uDirect;
uniform sampler2D uNormal;
uniform sampler2D uTemporalGI;

uniform vec3 uCamForward;
uniform vec3 uCamRight;
uniform vec3 uCamUp;
uniform uint uShaderConfig;

uniform vec2 uResolution;
uniform int uPass; // 0-4 = denoise passes, 5 = final composite
uniform int uStepSize; // set to 1 << uPass each draw call (1,2,4,8,16)

const vec3 SUN_DIR = normalize(vec3(1.0, -0.6, 0.8));

vec2 Hash2(vec2 p)
{
    uvec2 q = uvec2(floatBitsToUint(p.x), floatBitsToUint(p.y));
    q.x ^= q.y * 1664525u;
    q.y ^= q.x * 1013904223u;
    q.x *= 1664525u;
    q.y *= 1013904223u;
    return vec2(q) / float(0xFFFFFFFFu);
}

const float ca = 0.9063, sa = 0.4226;

vec3 BilateralGI(
    sampler2D giTex,
    sampler2D normalTex,
    vec2 uv,
    vec2 resolution,
    float hitDist,
    int stepSize
)
{
    vec3 result = vec3(0.0);
    float totalWeight = 0.0;

    // FIX: Multiply by 2.0. One GI texel is two full-res screen pixels wide.
    vec2 giTexel = 1.0 / resolution;

    vec4 centerSample = texture(giTex, uv);
    vec3 centerNormal = texture(normalTex, uv).rgb;

    float centerLum   = dot(centerSample.rgb, vec3(0.2126, 0.7152, 0.0722));
    float centerDepth = centerSample.a;

    const float lumaSensitivity   = 10.0;
    const float spatialSensitivity = 0.5;
    const float depthSensitivity  = 10.0;
    const float normalSensitivity = 64.0;

    float grazing = 1.0 - abs(dot(centerNormal, vec3(0.0, 1.0, 0.0)));
    float relaxedDepthSensitivity = depthSensitivity * (1.0 - grazing * 0.8);

    float jitterStrength = 0.5 * clamp(float(stepSize) / 4.0, 0.0, 1.0);
    vec2 jitter = (Hash2(gl_FragCoord.xy + float(stepSize) * 127.1) - 0.5) * jitterStrength;

    for (int x = -2; x <= 2; x++)
    for (int y = -2; y <= 2; y++)
    {
        vec2 tap = vec2(float(x), float(y));
        tap = vec2(ca * tap.x - sa * tap.y, sa * tap.x + ca * tap.y);
        
        // Offset is in normalized UV space. Because we use giTexel, this properly 
        // steps across the half-res GI pixels.
        vec2 offset = (tap + jitter) * giTexel * float(stepSize);

        // This works perfectly! UV + offset fetches the exact same physical world location
        // from both the half-res GI and the full-res Normal map.
        vec4 sampleData   = texture(giTex, uv + offset);
        vec3 sampleNormal = texture(normalTex, uv + offset).rgb;

        float sampleLum   = dot(sampleData.rgb, vec3(0.2126, 0.7152, 0.0722));
        float sampleDepth = sampleData.a;

        float lumaWeight  = exp(-abs(sampleLum - centerLum) * lumaSensitivity);
        float spatialWeight = exp(-float(x * x + y * y) * spatialSensitivity);

        float depthDifference = abs(sampleDepth - centerDepth) / max(centerDepth, 0.001);
        float depthWeight = exp(-depthDifference * relaxedDepthSensitivity);

        float normalWeight = pow(max(0.0, dot(centerNormal, sampleNormal)), normalSensitivity);

        float weight = lumaWeight * spatialWeight * depthWeight * normalWeight;

        result += sampleData.rgb * weight;
        totalWeight += weight;
    }

    if (totalWeight < 0.0001)
        return centerSample.rgb;
        
    return result / totalWeight;
}

vec3 ACESFilm(vec3 color, float exposure)
{
    color *= exp2(exposure);
    const float a = 2.51;
    const float b = 0.03;
    const float c = 2.43;
    const float d = 0.59;
    const float e = 0.14;
    return clamp((color * (a * color + b)) / (color * (c * color + d) + e), 0.0, 1.0);
}

vec3 FireflyClamp(sampler2D tex, vec2 uv, vec2 resolution)
{
    ivec2 coord = ivec2(gl_FragCoord.xy) / 2;
    ivec2 size  = ivec2(resolution) / 2 - 1;

    vec3 center = texelFetch(tex, coord, 0).rgb;
    if (any(isnan(center)) || any(isinf(center))) center = vec3(0.0);
    center = max(center, vec3(0.0));

    vec3 n0 = texelFetch(tex, clamp(coord + ivec2( 1,  0), ivec2(0), size), 0).rgb;
    vec3 n1 = texelFetch(tex, clamp(coord + ivec2(-1,  0), ivec2(0), size), 0).rgb;
    vec3 n2 = texelFetch(tex, clamp(coord + ivec2( 0,  1), ivec2(0), size), 0).rgb;
    vec3 n3 = texelFetch(tex, clamp(coord + ivec2( 0, -1), ivec2(0), size), 0).rgb;

    n0 = any(isnan(n0)) || any(isinf(n0)) ? vec3(0.0) : max(n0, vec3(0.0));
    n1 = any(isnan(n1)) || any(isinf(n1)) ? vec3(0.0) : max(n1, vec3(0.0));
    n2 = any(isnan(n2)) || any(isinf(n2)) ? vec3(0.0) : max(n2, vec3(0.0));
    n3 = any(isnan(n3)) || any(isinf(n3)) ? vec3(0.0) : max(n3, vec3(0.0));

    vec3 avg = (n0 + n1 + n2 + n3) * 0.25;

    float centerLum = dot(center, vec3(0.2126, 0.7152, 0.0722));
    float avgLum    = dot(avg,    vec3(0.2126, 0.7152, 0.0722));

    if (avgLum > 0.0001 && centerLum > avgLum * 4.0)
        center *= (avgLum * 4.0) / centerLum;

    return center;
}

vec3 SkyColor(vec3 rd) {
    float t = clamp(rd.y, 0.0, 1.0); 

    vec3 zenith  = vec3(0.31, 0.544, 0.792); 
    vec3 horizon = vec3(0.533, 0.741, 0.945); 

    vec3 sky = mix(horizon, zenith, pow(t, 0.6));

    float below = clamp(-rd.y, 0.0, 1.0);
    sky = mix(sky, vec3(0.55, 0.60, 0.62), pow(below, 0.4));

    float sun = max(dot(rd, -SUN_DIR), 0.0);
    sky += vec3(1.0, 0.6, 0.2) * pow(sun, 4.0) * 0.4;  
    sky += vec3(1.0, 0.9, 0.6) * pow(sun, 256.0) * 12.0; 
    sky += vec3(1.0, 1.0, 0.9) * pow(sun, 2048.0) * 8.0; 

    float haze = pow(1.0 - abs(rd.y), 6.0);
    sky += vec3(0.5, 0.45, 0.4) * haze * 0.3;

    return sky;
}

vec4 DilateGI(sampler2D giTex, vec2 uv, vec2 resolution)
{
    vec2 texel = 1.0 / resolution;

    vec4 center = texture(giTex, uv);
    if (center.a > 0.0) return center;

    for (int radius = 1; radius <= 4; radius++)
    {
        float r = float(radius);
        vec4  best     = vec4(0.0, 0.0, 0.0, -1.0);
        float bestDist = 9999.0;

        for (int x = -radius; x <= radius; x++)
        for (int y = -radius; y <= radius; y++)
        {
            if (abs(x) != radius && abs(y) != radius) continue;

            vec2 offset   = vec2(float(x), float(y)) * texel;
            vec4 s        = texture(giTex, uv + offset);

            if (s.a <= 0.0) continue;

            float dist = float(x * x + y * y);
            if (dist < bestDist)
            {
                bestDist = dist;
                best     = s;
            }
        }

        if (best.a > 0.0) return best;
    }

    return vec4(0.0, 0.0, 0.0, -1.0);
}

void main()
{
    vec2 uv = gl_FragCoord.xy / uResolution;  // one UV for everything

    float exposure = float((uShaderConfig & 0x00000f00u) >> 8) / 5.0 - 1.4;

    if (uPass == 0)
    {
        vec4 gi_data = texture(uGlobalIllumination, uv);
        vec3 source  = FireflyClamp(uGlobalIllumination, uv, uResolution);
        FragColor = vec4(source, gi_data.a);
        return;
    }

    if (uPass < 4)
    {
        vec4 gi_data  = texture(uGlobalIllumination, uv);
        vec3 denoised = BilateralGI(uGlobalIllumination, uNormal, uv, uResolution, gi_data.a, uStepSize);
        FragColor = vec4(denoised, gi_data.a);
        return;
    }

    vec4 albedoData = texture(uAlbedo, uv);
    vec3 albedo     = albedoData.rgb;
    vec3 direct    = texture(uDirect, uv).rgb;
    vec4 gi_data   = texture(uGlobalIllumination, uv);
    //vec3 normal    = texture(uNormal, uv).rgb;
    float rawDepth = gi_data.a;

    bool isGeometry = albedoData.a > 0.0;

    if (gi_data.a < 0.0 && isGeometry)
    {
        gi_data = DilateGI(uGlobalIllumination, uv, uResolution);
    }

    if (gi_data.a < 0.0 || !isGeometry)
    {
        FragColor = vec4(direct, 1.0);
        return;
    }
    
    vec3 color = direct + albedo * gi_data.rgb;

    float fogDensity  = 1.02;
    float fogFactor = exp(-fogDensity * rawDepth);
    fogFactor = clamp(fogFactor, 0.0, 1.0);
    vec3 fogColor = vec3(0.2235, 0.4510, 0.7961);
    color = mix(fogColor, color, fogFactor);

    color = ACESFilm(color, exposure);
    FragColor = vec4(color, gi_data.a);
    //FragColor = vec4(direct, 1.0);
}