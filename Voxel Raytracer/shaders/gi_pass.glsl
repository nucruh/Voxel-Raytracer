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

// ---- Tunables ----
#define DISOCC_SAMPLES 16u   // samples used when history is invalid (biggest perf knob; try 8)
#define HDRI_LOD       0.0   // GI is low-frequency: with mipmaps on uHDRI try 3.0-5.0 (cheaper, less noise)

const float GI_STRENGTH = 0.5;
const float PI          = 3.14159265359;

const vec3 SUN_DIR            = normalize(vec3(1.0, -0.6, 0.8));
const vec3 SUN_L              = -SUN_DIR;
const vec3 SUN_INV            = 1.0 / SUN_L;          // shadow ray direction is constant -> fold at compile time
const vec3 SUN_COLOR_RADIANCE = vec3(1.0, 0.9, 0.75) * 5.0;

const uint EMPTY_CELL = 254u;

const vec3 colors[20] = vec3[20](
    vec3(0.45, 0.45, 0.45), vec3(0.47, 0.33, 0.18), vec3(0.29, 0.52, 0.17),
    vec3(0.20, 0.40, 0.12), vec3(0.45, 0.65, 0.22), vec3(0.25, 0.48, 0.14),
    vec3(0.55, 0.72, 0.25), vec3(0.62, 0.58, 0.22), vec3(0.38, 0.38, 0.36),
    vec3(0.90, 0.82, 0.15), vec3(0.92, 0.92, 0.88), vec3(0.80, 0.18, 0.14),
    vec3(0.42, 0.30, 0.16), vec3(0.82, 0.74, 0.50), vec3(0.18, 0.45, 0.72),
    vec3(0.10, 0.28, 0.58), vec3(0.18, 0.36, 0.10), vec3(0.22, 0.44, 0.13),
    vec3(0.48, 0.68, 0.20), vec3(1.00, 1.00, 1.00)
);

// ---------------------------------------------------------------------------
// DDA utilities (finest brick level only: 4^3 blocks, so all /4 become shifts)
// ---------------------------------------------------------------------------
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

bool IntersectBox(vec3 ro, vec3 invRd, vec3 bmax, out float tEnter, out float tExit) {
    vec3 t0 = (-ro) * invRd;
    vec3 t1 = (bmax - ro) * invRd;
    vec3 tSmall = min(t0, t1);
    vec3 tBig   = max(t0, t1);
    tEnter = max(max(tSmall.x, tSmall.y), tSmall.z);
    tExit  = min(min(tBig.x,   tBig.y),   tBig.z);
    return tExit >= max(tEnter, 0.0);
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

// Jump out of the current 4x4x4 cell
void JumpCell4(vec3 ro, vec3 rd, ivec3 stepDir, vec3 deltaDist,
               inout ivec3 mapPos, inout vec3 sideDist, inout int mask) {
    ivec3 base = (mapPos >> 2) << 2;
    vec3 distExit;
    distExit.x = (stepDir.x > 0 ? float(base.x + 4) - ro.x : ro.x - float(base.x)) * deltaDist.x;
    distExit.y = (stepDir.y > 0 ? float(base.y + 4) - ro.y : ro.y - float(base.y)) * deltaDist.y;
    distExit.z = (stepDir.z > 0 ? float(base.z + 4) - ro.z : ro.z - float(base.z)) * deltaDist.z;
    if      (distExit.x < distExit.y) mask = (distExit.x < distExit.z) ? 0 : 2;
    else                               mask = (distExit.y < distExit.z) ? 1 : 2;
    float tExit  = (mask == 0) ? distExit.x : (mask == 1) ? distExit.y : distExit.z;
    mapPos = ivec3(floor(ro + rd * (tExit + 0.0001)));
    if      (mask == 0) mapPos.x = stepDir.x > 0 ? base.x + 4 : base.x - 1;
    else if (mask == 1) mapPos.y = stepDir.y > 0 ? base.y + 4 : base.y - 1;
    else                mapPos.z = stepDir.z > 0 ? base.z + 4 : base.z - 1;
    sideDist.x = ((stepDir.x < 0) ? (ro.x - float(mapPos.x)) : (float(mapPos.x + 1) - ro.x)) * deltaDist.x;
    sideDist.y = ((stepDir.y < 0) ? (ro.y - float(mapPos.y)) : (float(mapPos.y + 1) - ro.y)) * deltaDist.y;
    sideDist.z = ((stepDir.z < 0) ? (ro.z - float(mapPos.z)) : (float(mapPos.z + 1) - ro.z)) * deltaDist.z;
}

struct VoxelHit { bool hit; ivec3 voxel; int mask; ivec3 stepDir; float dist; uint id; };

// occlusionOnly = true -> any-hit query (shadow rays): skips distance/id work.
VoxelHit TraceVoxelDDA_Short(vec3 camRo, vec3 rd, vec3 invRd, uint maxSteps, bool occlusionOnly) {
    VoxelHit result;
    result.hit = false; result.voxel = ivec3(0); result.mask = -1;
    result.stepDir = ivec3(0); result.dist = 0.0; result.id = 0u;

    ivec3 worldDim = uWorldDim;
    float tEnter, tExit;
    if (!IntersectBox(camRo, invRd, vec3(worldDim), tEnter, tExit)) return result;

    bool  startedInside = (tEnter <= 0.0);
    float tStart = startedInside ? 0.0 : tEnter + 0.0001;
    vec3  ro     = camRo + rd * tStart;

    ivec3 mapPos    = clamp(ivec3(floor(ro)), ivec3(0), worldDim - ivec3(1));
    vec3  deltaDist = abs(invRd);                       // identical to old safeDeltaDist, no second division
    ivec3 stepDir   = ivec3(rd.x > 0.0 ? 1 : -1, rd.y > 0.0 ? 1 : -1, rd.z > 0.0 ? 1 : -1);
    vec3  sideDist  = vec3(
        ((rd.x < 0.0) ? (ro.x - float(mapPos.x)) : (float(mapPos.x + 1) - ro.x)) * deltaDist.x,
        ((rd.y < 0.0) ? (ro.y - float(mapPos.y)) : (float(mapPos.y + 1) - ro.y)) * deltaDist.y,
        ((rd.z < 0.0) ? (ro.z - float(mapPos.z)) : (float(mapPos.z + 1) - ro.z)) * deltaDist.z
    );
    int mask = -1;

    bool  escaping    = startedInside;
    // Per-block cache: brick + block-index textures are only fetched when we enter a new 4^3 block
    ivec3 cachedBlock = ivec3(-1);
    bool  blockEmpty  = false;
    uint  blockIdx    = 0u;

    for (uint i = 0u; i < maxSteps; i++) {
        // single unsigned compare handles both <0 and >=dim
        if (any(greaterThanEqual(uvec3(mapPos), uvec3(worldDim)))) break;

        ivec3 blk = mapPos >> 2;
        if (blk != cachedBlock) {
            cachedBlock = blk;
            blockEmpty  = (texelFetch(uBricks[4], ivec3(blk.z, blk.y, blk.x), 0).r == EMPTY_CELL);
            if (!blockEmpty) blockIdx = texelFetch(uBlockIndices, blk, 0).r;
        }

        if (blockEmpty) {
            escaping = false;
            JumpCell4(ro, rd, stepDir, deltaDist, mapPos, sideDist, mask);
            continue;
        }

        ivec3 local     = mapPos & ivec3(3);
        int   poolOff   = int(blockIdx) * 64 + local.z + (local.y << 2) + (local.x << 4);
        uint  fineId    = texelFetch(uVoxelPool, ivec2(poolOff & 4095, poolOff >> 12), 0).r;

        if (fineId < EMPTY_CELL) {
            if (!escaping) {
                result.hit = true;
                if (occlusionOnly) return result;
                result.voxel   = mapPos;
                result.mask    = mask;
                result.stepDir = stepDir;
                result.id      = fineId;
                if (mask == -1) {
                    result.dist = 0.0;
                } else if (mask == 0) result.dist = tStart + (float(mapPos.x + (stepDir.x <= 0 ? 1 : 0)) - ro.x) * invRd.x;
                else if   (mask == 1) result.dist = tStart + (float(mapPos.y + (stepDir.y <= 0 ? 1 : 0)) - ro.y) * invRd.y;
                else                  result.dist = tStart + (float(mapPos.z + (stepDir.z <= 0 ? 1 : 0)) - ro.z) * invRd.z;
                return result;
            }
        } else {
            escaping = false;
        }
        StepVoxel(stepDir, deltaDist, mapPos, sideDist, mask);
    }
    return result;
}

// ---------------------------------------------------------------------------
// Sampling
// ---------------------------------------------------------------------------
vec3 hash22(vec2 p) {
    vec3 p3 = fract(vec3(p.xyx) * vec3(0.1031, 0.1030, 0.0973));
    p3 += dot(p3, p3.yxz + 33.33);
    return fract((p3.xxy + p3.yzz) * p3.xyz);
}

// Cosine-weighted hemisphere, branchless Duff et al. ONB: no cross/normalize needed,
// result is already unit length (so no NaN/inf checks needed either).
vec3 random_hemisphere(vec3 n, vec2 seed) {
    vec2  r   = hash22(seed).xy;
    float phi = 6.28318530718 * r.x;
    float s   = sqrt(r.y);
    vec3  l   = vec3(cos(phi) * s, sin(phi) * s, sqrt(1.0 - r.y));

    float sg = n.z >= 0.0 ? 1.0 : -1.0;
    float a  = -1.0 / (sg + n.z);
    float b  = n.x * n.y * a;
    vec3  t  = vec3(1.0 + sg * n.x * n.x * a, sg * b, -sg * n.x);
    vec3  bt = vec3(b, sg + n.y * n.y * a, -n.y);
    return t * l.x + bt * l.y + n * l.z;
}

vec3 SampleHDRI(vec3 dir) {
    vec3  d = -dir;
    vec2  uv = vec2(atan(d.z, d.x) * (1.0 / (2.0 * PI)) + 0.5,
                    asin(clamp(d.y, -1.0, 1.0)) * (1.0 / PI) + 0.5);
    return textureLod(uHDRI, uv, HDRI_LOD).rgb;   // textureLod: no implicit derivatives in divergent loops
}

// ---------------------------------------------------------------------------
void main() {
    uint cfg = uShaderConfig;
    if ((cfg >> 28) != 1u) {                       // GI disabled
        GIHistory = vec4(0.0, 0.0, 0.0, -1.0);
        return;
    }
    uint giSamples = ((cfg >> 24) & 0xFu) + 1u;
    uint giRange   = ((cfg >> 16) & 0xFu) << 2;

    vec2 fragCoord = gl_FragCoord.xy;
    vec2 gbufUV    = fragCoord / (iResolution * 0.5);

    float dist = textureLod(uGBufDepth, gbufUV, 0.0).a * 2048.0;
    if (dist <= 0.0) {
        GIHistory = vec4(0.0, 0.0, 0.0, -1.0);
        return;
    }
    vec3 normal = textureLod(uGBufNormal, gbufUV, 0.0).rgb;

    vec2 uv = gbufUV * 2.0 - 1.0;
    uv.x *= iResolution.x / iResolution.y;
    vec3 rd = normalize(uCamForward + uv.x * uCamRight + uv.y * uCamUp);

    vec3 worldPos = uCamPos + rd * dist;
    vec3 gi_point = worldPos + normal * 0.15;

    // Reprojection
    vec4 prevClip = uPrevViewProj * vec4(worldPos, 1.0);
    vec2 prevUV   = (prevClip.xy / prevClip.w) * 0.5 + 0.5;
    vec4 currClip = uCurrViewProj * vec4(worldPos, 1.0);
    vec2 currUV   = (currClip.xy / currClip.w) * 0.5 + 0.5;

    float reprojMagnitude = clamp(length(abs(prevUV - currUV)) * 4.0, 0.0, 1.0);
    bool  offScreen = any(lessThan(prevUV, vec2(0.0))) || any(greaterThan(prevUV, vec2(1.0)));

    vec4  prev_sample = textureLod(uPreviousGI, prevUV, 0.0);
    vec3  previous_gi = prev_sample.rgb;
    float prevDepth   = prev_sample.a * 2048.0;
    bool  disoccluded = abs(prevDepth - dist) > max(1.0, dist * 0.01);

    if (offScreen || disoccluded) giSamples = DISOCC_SAMPLES;

    // ---- Trace ----
    vec3  gi_sum  = vec3(0.0);
    float timeOff = mod(iTime, 1000.0);

    for (uint i = 0u; i < giSamples; i++) {
        float fi   = float(i);
        vec2  seed = fragCoord + vec2(fi * 17.31, fi * 43.17) + timeOff;
        vec3  dir  = random_hemisphere(normal, seed);

        VoxelHit hit = TraceVoxelDDA_Short(gi_point, dir, safeInvDir(dir), giRange, false);

        if (hit.hit) {
            vec3 hn = GetBlockNormal(hit.mask, hit.stepDir);
            if (dot(hn, dir) > 0.0) continue;                 // backface

            float cosSun = max(dot(hn, SUN_L), 0.0);
            if (cosSun <= 0.0) continue;                      // facing away from sun: contribution is 0, skip shadow ray

            vec3 p2 = gi_point + dir * hit.dist + hn * 0.15;
            if (TraceVoxelDDA_Short(p2, SUN_L, SUN_INV, giRange, true).hit) continue;

            gi_sum += colors[hit.id] * (cosSun * SUN_COLOR_RADIANCE);
        } else {
            vec3 sky = SampleHDRI(dir);
            if (any(isnan(sky)) || any(isinf(sky))) continue;
            float lum = dot(sky, vec3(0.2126, 0.7152, 0.0722));
            gi_sum += sky * min(1.0, 2.0 / max(lum, 0.0001));
        }
    }

    // PI and strength applied once instead of per sample
    vec3 gi_current = gi_sum * (PI * GI_STRENGTH / float(giSamples));

    // ---- Temporal blend ----
    float historyInvalid = 1.0;
    if (any(isnan(previous_gi)) || any(isinf(previous_gi))) {
        previous_gi = gi_current;
    } else {
        historyInvalid = (prev_sample.a < 0.0 || disoccluded || offScreen) ? 1.0 : 0.0;
    }

    float targetAlpha = mix(0.007, 0.2, reprojMagnitude);
    float blendRate   = -log(1.0 - targetAlpha) * 600.0;
    float blendAlpha  = 1.0 - exp(-uDeltaTime * blendRate);
    float alpha       = mix(blendAlpha, 1.0, max(reprojMagnitude, historyInvalid));

    GIHistory = vec4(mix(previous_gi, gi_current, alpha), dist / 2048.0);
}