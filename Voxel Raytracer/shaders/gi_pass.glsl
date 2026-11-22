#version 430 core

layout(location = 0) out vec4 GIHistory;

// Uniforms
uniform float iTime;
uniform vec2 iResolution;
uniform vec3 uCamPos;
uniform vec3 uCamForward;
uniform vec3 uCamRight;
uniform vec3 uCamUp;
uniform float uCameraChange;
uniform ivec3 uWorldDim;
uniform usampler3D uBricks[5];
uniform sampler2D uHDRI;
uniform mat4 uPrevViewProj;
uniform mat4 uCurrViewProj;
uniform uint uShaderConfig;
uniform usampler2D uVoxelPool;
uniform usampler3D uBlockIndices;
uniform float uDeltaTime;

// G-buffer inputs
uniform sampler2D uGBufDepth;
uniform sampler2D uGBufNormal;
uniform sampler2D uPreviousGI;

// Constants
const int BRICK_SIZES[5] = int[5](64, 32, 16, 8, 4);
const int LEVEL_ORDER[5] = int[5](0, 1, 2, 3, 4);

uint MAX_STEPS       = 256u;
uint GI_SAMPLE_RANGE = 24u;
uint GI_SAMPLES      = 6u;
const float GI_STRENGTH = 0.5;

const vec3 SUN_DIR          = normalize(vec3(1.0, -0.6, 0.8));
const vec3 SUN_COLOR        = vec3(1.0, 0.9, 0.75);
vec3       SUN_COLOR_RADIANCE = SUN_COLOR * 5.0;

const uint EMPTY_CELL = 254u;
const uint MIXED_CELL = 255u;

const vec3 colors[20] = vec3[20](
    vec3(0.45, 0.45, 0.45), vec3(0.47, 0.33, 0.18), vec3(0.29, 0.52, 0.17),
    vec3(0.20, 0.40, 0.12), vec3(0.45, 0.65, 0.22), vec3(0.25, 0.48, 0.14),
    vec3(0.55, 0.72, 0.25), vec3(0.62, 0.58, 0.22), vec3(0.38, 0.38, 0.36),
    vec3(0.90, 0.82, 0.15), vec3(0.92, 0.92, 0.88), vec3(0.80, 0.18, 0.14),
    vec3(0.42, 0.30, 0.16), vec3(0.82, 0.74, 0.50), vec3(0.18, 0.45, 0.72),
    vec3(0.10, 0.28, 0.58), vec3(0.18, 0.36, 0.10), vec3(0.22, 0.44, 0.13),
    vec3(0.48, 0.68, 0.20), vec3(1.00, 1.00, 1.00)
);

// Shared DDA utilities
uint SampleVoxel(ivec3 pos) {
    ivec3 blockPos  = pos >> 2;
    uint  blockIdx  = texelFetch(uBlockIndices, blockPos, 0).r;
    ivec3 local     = pos & ivec3(3);
    int   localFlat = local.z + (local.y << 2) + (local.x << 4);
    int   poolOff   = int(blockIdx) * 64 + localFlat;
    return texelFetch(uVoxelPool, ivec2(poolOff & 4095, poolOff >> 12), 0).r;
}

vec3 safeDeltaDist(vec3 rd) {
    const float EPS = 1e-6;
    return abs(vec3(
        1.0 / (abs(rd.x) > EPS ? rd.x : EPS),
        1.0 / (abs(rd.y) > EPS ? rd.y : EPS),
        1.0 / (abs(rd.z) > EPS ? rd.z : EPS)
    ));
}

vec3 safeInvDir(vec3 rd) {
    const float EPS = 1e-6;
    return vec3(
        1.0 / (abs(rd.x) > EPS ? rd.x : (rd.x >= 0.0 ? EPS : -EPS)),
        1.0 / (abs(rd.y) > EPS ? rd.y : (rd.y >= 0.0 ? EPS : -EPS)),
        1.0 / (abs(rd.z) > EPS ? rd.z : (rd.z >= 0.0 ? EPS : -EPS))
    );
}

vec3 GetBlockNormal(int mask, ivec3 stepDir) {
    if      (mask == 0) return vec3(-stepDir.x, 0, 0);
    else if (mask == 1) return vec3(0, -stepDir.y, 0);
    else                return vec3(0, 0, -stepDir.z);
}

bool IntersectBox(vec3 ro, vec3 invRd, vec3 bmin, vec3 bmax, out float tEnter, out float tExit) {
    vec3 t0 = (bmin - ro) * invRd;
    vec3 t1 = (bmax - ro) * invRd;
    vec3 tSmall = min(t0, t1);
    vec3 tBig   = max(t0, t1);
    tEnter = max(max(tSmall.x, tSmall.y), tSmall.z);
    tExit  = min(min(tBig.x,   tBig.y),   tBig.z);
    return tExit >= max(tEnter, 0.0);
}

uint SampleBrick(usampler3D tex, ivec3 mapPos, int cellSize) {
    ivec3 bc = mapPos / cellSize;
    return texelFetch(tex, ivec3(bc.z, bc.y, bc.x), 0).r;
}

void StepVoxel(ivec3 stepDir, vec3 deltaDist,
               inout ivec3 mapPos, inout vec3 sideDist, inout int mask) {
    if (sideDist.x < sideDist.y) {
        if (sideDist.x < sideDist.z) { sideDist.x += deltaDist.x; mapPos.x += stepDir.x; mask = 0; }
        else                         { sideDist.z += deltaDist.z; mapPos.z += stepDir.z; mask = 2; }
    } else {
        if (sideDist.y < sideDist.z) { sideDist.y += deltaDist.y; mapPos.y += stepDir.y; mask = 1; }
        else                         { sideDist.z += deltaDist.z; mapPos.z += stepDir.z; mask = 2; }
    }
}

void JumpCell(vec3 ro, vec3 rd, ivec3 stepDir, vec3 deltaDist, int cellSize,
              inout ivec3 mapPos, inout vec3 sideDist, inout int mask) {
    ivec3 base = (mapPos / cellSize) * cellSize;
    vec3 distExit;
    distExit.x = (stepDir.x > 0 ? float(base.x + cellSize) - ro.x : ro.x - float(base.x)) * deltaDist.x;
    distExit.y = (stepDir.y > 0 ? float(base.y + cellSize) - ro.y : ro.y - float(base.y)) * deltaDist.y;
    distExit.z = (stepDir.z > 0 ? float(base.z + cellSize) - ro.z : ro.z - float(base.z)) * deltaDist.z;
    if      (distExit.x < distExit.y) mask = (distExit.x < distExit.z) ? 0 : 2;
    else                               mask = (distExit.y < distExit.z) ? 1 : 2;
    float tExit  = (mask == 0) ? distExit.x : (mask == 1) ? distExit.y : distExit.z;
    vec3  jumpPos = ro + rd * (tExit + 0.0001);
    mapPos = ivec3(floor(jumpPos));
    if      (mask == 0) mapPos.x = stepDir.x > 0 ? base.x + cellSize : base.x - 1;
    else if (mask == 1) mapPos.y = stepDir.y > 0 ? base.y + cellSize : base.y - 1;
    else                mapPos.z = stepDir.z > 0 ? base.z + cellSize : base.z - 1;
    sideDist.x = ((stepDir.x < 0) ? (ro.x - float(mapPos.x)) : (float(mapPos.x + 1) - ro.x)) * deltaDist.x;
    sideDist.y = ((stepDir.y < 0) ? (ro.y - float(mapPos.y)) : (float(mapPos.y + 1) - ro.y)) * deltaDist.y;
    sideDist.z = ((stepDir.z < 0) ? (ro.z - float(mapPos.z)) : (float(mapPos.z + 1) - ro.z)) * deltaDist.z;
}

struct VoxelHit { bool hit; ivec3 voxel; int mask; ivec3 stepDir; float dist; uint id; };

// Short tracer
VoxelHit TraceVoxelDDA_Short(vec3 camRo, vec3 rd, uint maxSteps) {
    VoxelHit result;
    result.hit = false; result.voxel = ivec3(0); result.mask = -1;
    result.stepDir = ivec3(0); result.dist = 0.0; result.id = 0u;

    ivec3 worldDim = uWorldDim;
    vec3  invRd    = safeInvDir(rd);
    float tEnter, tExit;
    if (!IntersectBox(camRo, invRd, vec3(0.0), vec3(worldDim), tEnter, tExit)) return result;

    float tStart = max(tEnter, 0.0);
    vec3  ro     = camRo + rd * tStart;
    
    // Safety nudge if we started outside the volume
    if (tEnter > 0.0) {
        ro += rd * 0.0001; 
        tStart += 0.0001;
    }

    ivec3 mapPos    = clamp(ivec3(floor(ro)), ivec3(0), worldDim - ivec3(1));
    vec3  deltaDist = safeDeltaDist(rd);
    ivec3 stepDir   = ivec3(rd.x > 0.0 ? 1 : -1, rd.y > 0.0 ? 1 : -1, rd.z > 0.0 ? 1 : -1);
    vec3  sideDist  = vec3(
        ((rd.x < 0.0) ? (ro.x - float(mapPos.x)) : (float(mapPos.x + 1) - ro.x)) * deltaDist.x,
        ((rd.y < 0.0) ? (ro.y - float(mapPos.y)) : (float(mapPos.y + 1) - ro.y)) * deltaDist.y,
        ((rd.z < 0.0) ? (ro.z - float(mapPos.z)) : (float(mapPos.z + 1) - ro.z)) * deltaDist.z
    );
    int mask = -1;

    ivec3 cachedEmptyMin = ivec3(0x7FFFFFFF);
    ivec3 cachedEmptyMax = ivec3(-1);
    const int FINE_SIZE  = BRICK_SIZES[LEVEL_ORDER[4]];

    // NEW: If we started inside the volume, arm the escaping mechanism
    bool escaping = (tEnter <= 0.0);

    for (int i = 0; i < maxSteps; i++) {
        if (any(lessThan(mapPos, ivec3(0))) || any(greaterThanEqual(mapPos, worldDim))) break;

        if (all(greaterThanEqual(mapPos, cachedEmptyMin)) &&
            all(lessThanEqual(mapPos,    cachedEmptyMax))) {
            escaping = false; // Jumped through empty space, arm collisions
            JumpCell(ro, rd, stepDir, deltaDist, FINE_SIZE, mapPos, sideDist, mask);
            continue;
        }

        uint id = SampleBrick(uBricks[LEVEL_ORDER[4]], mapPos, FINE_SIZE);
        if (id == EMPTY_CELL) {
            escaping = false; // Found empty space, arm collisions
            cachedEmptyMin = (mapPos / FINE_SIZE) * FINE_SIZE;
            cachedEmptyMax = cachedEmptyMin + ivec3(FINE_SIZE - 1);
            JumpCell(ro, rd, stepDir, deltaDist, FINE_SIZE, mapPos, sideDist, mask);
            continue;
        }

        uint fineId = SampleVoxel(mapPos);
        if (fineId < EMPTY_CELL) {
            if (!escaping) {
                // Genuine hit registered!
                result.hit     = true;
                result.voxel   = mapPos;
                result.mask    = mask;
                result.stepDir = stepDir;
                result.id      = fineId;
                
                if (mask == -1) {
                    result.dist = 0.0;
                } else {
                    // Safely calculate distance utilizing inverse direction
                    if      (mask == 0) result.dist = tStart + (float(mapPos.x + (stepDir.x <= 0 ? 1 : 0)) - ro.x) * invRd.x;
                    else if (mask == 1) result.dist = tStart + (float(mapPos.y + (stepDir.y <= 0 ? 1 : 0)) - ro.y) * invRd.y;
                    else                result.dist = tStart + (float(mapPos.z + (stepDir.z <= 0 ? 1 : 0)) - ro.z) * invRd.z;
                }
                return result;
            }
            // If escaping is true, we do nothing and let StepVoxel push us out of the geometry
        } else {
            escaping = false; // Reached an empty fine voxel!
        }
        StepVoxel(stepDir, deltaDist, mapPos, sideDist, mask);
    }
    return result;
}

vec3 hash22(vec2 p) {
    vec3 p3 = fract(vec3(p.xyx) * vec3(0.1031, 0.1030, 0.0973));
    p3 += dot(p3, p3.yxz + 33.33);
    return fract((p3.xxy + p3.yzz) * p3.xyz);
}

vec3 random_hemisphere(vec3 normal, vec2 seed) {
    vec3  rnd = hash22(seed);
    float r1  = clamp(rnd.x, 0.0, 0.999);
    float r2  = clamp(rnd.y, 0.0, 0.999);
    float phi = 2.0 * 3.14159265359 * r1;
    vec3  local_dir = vec3(cos(phi) * sqrt(r2), sin(phi) * sqrt(r2), sqrt(1.0 - r2));
    vec3  up        = abs(normal.x) < 0.9 ? vec3(1, 0, 0) : vec3(0, 1, 0);
    vec3  tangent   = normalize(cross(up, normal));
    vec3  bitangent = cross(normal, tangent);
    return normalize(tangent * local_dir.x + bitangent * local_dir.y + normal * local_dir.z);
}

vec2 HDRIDir(vec3 dir) {
    float phi   = atan(dir.z, dir.x);
    float theta = asin(clamp(dir.y, -1.0, 1.0));
    return vec2(phi / (2.0 * 3.14159265) + 0.5, theta / 3.14159265 + 0.5);
}
vec3 SampleHDRI(vec3 dir) { return texture(uHDRI, HDRIDir(-dir)).rgb; }

// Main

void main() {
    uint gi_enabled  = (uShaderConfig & 0xf0000000u) >> 28;
    GI_SAMPLES       = ((uShaderConfig & 0x0f000000u) >> 24) + 1u;
    GI_SAMPLE_RANGE  = ((uShaderConfig & 0x000f0000u) >> 16) << 2;
    GI_SAMPLES       = gi_enabled == 1u ? GI_SAMPLES : 0u;

    if (GI_SAMPLES == 0u) {
        GIHistory = vec4(0.0, 0.0, 0.0, -1.0);
        return;
    }

    vec2 halfFragCoord = gl_FragCoord.xy;
    vec2 gbufUV        = halfFragCoord / (iResolution * 0.5);

    float dist   = texture(uGBufDepth,  gbufUV).a * 2048.0;
    vec3  normal = texture(uGBufNormal, gbufUV).rgb;

    if (dist <= 0.0) {
        GIHistory = vec4(0.0, 0.0, 0.0, -1.0);
        return;
    }

    vec2 uv = gbufUV * 2.0 - 1.0;
    uv.x *= iResolution.x / iResolution.y;
    vec3 rd = normalize(uCamForward + uv.x * uCamRight + uv.y * uCamUp);

    vec3 gi_point = uCamPos + rd * dist + normal * 0.15;

    vec3 gi_current = vec3(0.0);

    vec3 worldPos = uCamPos + rd * dist;
    vec4 prevClip = uPrevViewProj * vec4(worldPos, 1.0);
    vec2 prevUV   = (prevClip.xy / prevClip.w) * 0.5 + 0.5;

    // Reproject same point through current frame to get a stable reference
    vec4 currClip = uCurrViewProj * vec4(worldPos, 1.0);
    vec2 currUV   = (currClip.xy / currClip.w) * 0.5 + 0.5;

    vec2 reprojOffset   = abs(prevUV - currUV);
    float reprojMagnitude = clamp(length(reprojOffset) * 4.0, 0.0, 1.0);

    bool offScreen = any(lessThan(prevUV, vec2(0.0))) || any(greaterThan(prevUV, vec2(1.0)));

    vec4 prev_sample = texture(uPreviousGI, prevUV);
    vec3 previous_gi = prev_sample.rgb;
    float prevDepth  = prev_sample.a * 2048.0;

    bool disoccluded = abs(prevDepth - dist) > max(1.0, dist * 0.01);

    if ((offScreen || disoccluded) && GI_SAMPLES != 0)
    {
        GI_SAMPLES = 16;
    }

    for (int i = 0; i < GI_SAMPLES; i++) {
        vec2 seed       = halfFragCoord + vec2(float(i) * 17.31, float(i) * 43.17) + mod(iTime, 1000.0);
        vec3 random_dir = random_hemisphere(normal, seed);

        if (any(isnan(random_dir)) || any(isinf(random_dir))) continue;

        VoxelHit gi_hit = TraceVoxelDDA_Short(gi_point, random_dir, GI_SAMPLE_RANGE);

        if (gi_hit.hit) {
            // FIXED: If ray spawned natively inside geometry, skip entirely
            //if (gi_hit.mask == -1) continue; 

            vec3 gi_normal = GetBlockNormal(gi_hit.mask, gi_hit.stepDir);
            
            // Culling backfaces
            if (dot(gi_normal, random_dir) > 0.0) continue;

            float gi_cos    = max(dot(gi_normal, -SUN_DIR), 0.0);
            
            // FIXED: Same rigid offset applied to secondary shadow traces. 
            vec3  gi_point2 = gi_point + random_dir * gi_hit.dist + gi_normal * 0.15;
            bool  gi_shadowed = TraceVoxelDDA_Short(gi_point2, -SUN_DIR, GI_SAMPLE_RANGE).hit;

            vec3 bounced_light = colors[gi_hit.id]
                * gi_cos
                * (gi_shadowed ? 0.0 : 1.0)
                * SUN_COLOR_RADIANCE;

            if (any(isnan(bounced_light)) || any(isinf(bounced_light))) continue;
            gi_current += bounced_light * 3.14159265;
        } else {
            vec3 sky = SampleHDRI(random_dir);
            if (any(isnan(sky)) || any(isinf(sky))) continue;
            float lum = dot(sky, vec3(0.2126, 0.7152, 0.0722));
            sky *= min(1.0, 2.0 / max(lum, 0.0001));
            gi_current += sky * 3.14159265;
        }
    }

    gi_current /= float(GI_SAMPLES);
    gi_current *= GI_STRENGTH;


    float historyInvalid = 1.0;

    if (any(isnan(previous_gi)) || any(isinf(previous_gi))) {
        previous_gi = gi_current;
    } else {
        bool wasSky = prev_sample.a < 0.0;
        
        historyInvalid   = (wasSky || disoccluded || offScreen) ? 1.0 : 0.0;
    }
    float stillAlpha = 0.01;
    float movingAlpha = 0.2;

    float movementFactor = reprojMagnitude; // already 0..1
    float targetAlpha = mix(stillAlpha, movingAlpha, movementFactor);
    float blendRate = -log(1.0 - targetAlpha) * 600.0;
    float blendAlpha = 1.0 - exp(-uDeltaTime * blendRate);

    float alpha = mix(blendAlpha, 1.0, max(reprojMagnitude, historyInvalid));
    vec3  gi    = mix(previous_gi, gi_current, alpha);

    GIHistory = vec4(gi, dist / 2048.0);

}