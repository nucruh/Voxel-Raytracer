#version 430 core

//layout(location = 0) out vec4 FragColor;
layout(location = 0) out vec4 colorHistory_out;
layout(location = 2) out vec4 albedo_out;
layout(location = 3) out vec4 direct_out;
layout(location = 4) out vec4 global_illumination_out;
layout(location = 5) out vec4 normal_out;


uniform float iTime;
uniform vec2 iResolution;
uniform vec3 uCamPos;
uniform vec3 uCamForward;
uniform vec3 uCamRight;
uniform vec3 uCamUp;
uniform ivec3 uWorldDim;      // fine, per-voxel grid (world resolution)
uniform usampler3D uBricks[5];          // coarse skip grids, cell sizes given by BRICK_SIZES
uniform sampler2D uHDRI;
uniform sampler2D uGIPassResult;

uniform uint uShaderConfig;

uniform usampler2D uVoxelPool;
uniform usampler3D uBlockIndices;

const int BRICK_SIZES[5] = int[5](64, 32, 16, 8, 4);

const int LEVEL_ORDER[5] = int[5](0, 1, 2, 3, 4); // sizes visited: 32, 16, 8, 6, 4

uint MAX_STEPS = 256;

const vec3 SUN_DIR = normalize(vec3(1.0, -0.6, 0.8));
const vec3 SUN_COLOR = vec3(1.0, 0.9, 0.75);
vec3 SUN_COLOR_RADIANCE = SUN_COLOR * 5.0;
const vec3 AMBIENT_COLOR = vec3(0.25, 0.35, 0.5);

const uint EMPTY_CELL = 254u; // uniform empty at this brick level
const uint MIXED_CELL = 255u; // not uniform - look at a finer level
uint GI_SAMPLE_RANGE = 24;
uint SHADOW_RANGE = 24;
uint GI_SAMPLES = 6;
const float GI_STRENGTH = 0.5;

const float illumination_strength = 0.5;
const float max_shadow = 0.02;


const vec3 colors[20] = vec3[20]
(
    vec3(0.45, 0.45, 0.45), // 0  Stone
    vec3(0.47, 0.33, 0.18), // 1  Dirt
    vec3(0.29, 0.52, 0.17), // 2  Grass (surface)
    vec3(0.20, 0.40, 0.12), // 3  Dark Grass
    vec3(0.45, 0.65, 0.22), // 4  Light Grass
    vec3(0.25, 0.48, 0.14), // 5  Tall Grass Stem
    vec3(0.55, 0.72, 0.25), // 6  Tall Grass Tip
    vec3(0.62, 0.58, 0.22), // 7  Dry/Golden Grass
    vec3(0.38, 0.38, 0.36), // 8  Pebble
    vec3(0.90, 0.82, 0.15), // 9  Flower Yellow
    vec3(0.92, 0.92, 0.88), // 10 Flower White
    vec3(0.80, 0.18, 0.14), // 11 Flower Red
    vec3(0.42, 0.30, 0.16), // 12 Sub-grass Dirt
    vec3(0.82, 0.74, 0.50), // 13 Sand
    vec3(0.18, 0.45, 0.72), // 14 Water (shallow)
    vec3(0.10, 0.28, 0.58), // 15 Water (deep)
    vec3(0.18, 0.36, 0.10), // 16 Tuft Dark Base
    vec3(0.22, 0.44, 0.13), // 17 Tuft Mid
    vec3(0.48, 0.68, 0.20),  // 18 Tuft Tip
    vec3(1.00, 1.00, 1.00) // snow
);
uint SampleVoxel(ivec3 pos)
{
    ivec3 blockPos = pos >> 2;                          // pos / 4
    uint blockIdx  = texelFetch(uBlockIndices, blockPos, 0).r;
    ivec3 local    = pos & ivec3(3);                    // pos % 4
    int localFlat  = local.z + (local.y << 2) + (local.x << 4); // z + 4*y + 16*x
    int poolOffset = int(blockIdx) * 64 + localFlat;
    return texelFetch(uVoxelPool, ivec2(poolOffset & 4095, poolOffset >> 12), 0).r;
}
vec3 safeDeltaDist(vec3 rd){
    const float EPS = 1e-6;
    return abs(vec3(
        1.0 / (abs(rd.x) > EPS ? rd.x : EPS),
        1.0 / (abs(rd.y) > EPS ? rd.y : EPS),
        1.0 / (abs(rd.z) > EPS ? rd.z : EPS)
    ));
}

// Signed reciprocal (unlike safeDeltaDist, sign matters here) - used only
// for the bounding-box pre-intersection below.
vec3 safeInvDir(vec3 rd){
    const float EPS = 1e-6;
    return vec3(
        1.0 / (abs(rd.x) > EPS ? rd.x : (rd.x >= 0.0 ? EPS : -EPS)),
        1.0 / (abs(rd.y) > EPS ? rd.y : (rd.y >= 0.0 ? EPS : -EPS)),
        1.0 / (abs(rd.z) > EPS ? rd.z : (rd.z >= 0.0 ? EPS : -EPS))
    );
}

vec3 GetBlockNormal(int mask, ivec3 stepDir){
    if(mask == 0)      return vec3(-stepDir.x, 0, 0);
    else if(mask == 1) return vec3(0, -stepDir.y, 0);
    else                return vec3(0, 0, -stepDir.z);
}

// Ray vs. axis-aligned box (slab method). Returns false if the ray misses
// the box entirely, or the box is entirely behind the ray origin - in
// either case there's no reason to start the DDA at all.
bool IntersectBox(vec3 ro, vec3 invRd, vec3 bmin, vec3 bmax, out float tEnter, out float tExit){
    vec3 t0 = (bmin - ro) * invRd;
    vec3 t1 = (bmax - ro) * invRd;
    vec3 tSmall = min(t0, t1);
    vec3 tBig   = max(t0, t1);
    tEnter = max(max(tSmall.x, tSmall.y), tSmall.z);
    tExit  = min(min(tBig.x, tBig.y), tBig.z);
    return tExit >= max(tEnter, 0.0);
}

// Reads a brick texture at the cell that contains mapPos. Same (z, y, x)
// swap convention as the fine array, just divided down to that level's
// cell size first.
uint SampleBrick(usampler3D tex, ivec3 mapPos, int cellSize){
    ivec3 brickCoord = mapPos / cellSize;
    return texelFetch(tex, ivec3(brickCoord.z, brickCoord.y, brickCoord.x), 0).r;
}

// Advances the DDA state by exactly one fine voxel. Shared by the
// per-voxel walk inside a "mixed" cell (previously duplicated inline).
void StepVoxel(ivec3 stepDir, vec3 deltaDist, inout ivec3 mapPos, inout vec3 sideDist, inout int mask){
    if(sideDist.x < sideDist.y){
        if(sideDist.x < sideDist.z){ sideDist.x += deltaDist.x; mapPos.x += stepDir.x; mask = 0; }
        else                       { sideDist.z += deltaDist.z; mapPos.z += stepDir.z; mask = 2; }
    } else {
        if(sideDist.y < sideDist.z){ sideDist.y += deltaDist.y; mapPos.y += stepDir.y; mask = 1; }
        else                       { sideDist.z += deltaDist.z; mapPos.z += stepDir.z; mask = 2; }
    }
}

// Jumps the ray from anywhere inside the cellSize-sized cell containing
// mapPos straight to its far exit face, updating the DDA state as if a
// single fine-voxel step had landed exactly there. Lets a whole empty
// brick be skipped in one jump instead of walking it a voxel at a time.
void JumpCell(vec3 ro, vec3 rd, ivec3 stepDir, vec3 deltaDist, int cellSize,
              inout ivec3 mapPos, inout vec3 sideDist, inout int mask){
    ivec3 base = (mapPos / cellSize) * cellSize;

    vec3 distExit;
    distExit.x = (stepDir.x > 0 ? float(base.x + cellSize) - ro.x : ro.x - float(base.x)) * deltaDist.x;
    distExit.y = (stepDir.y > 0 ? float(base.y + cellSize) - ro.y : ro.y - float(base.y)) * deltaDist.y;
    distExit.z = (stepDir.z > 0 ? float(base.z + cellSize) - ro.z : ro.z - float(base.z)) * deltaDist.z;

    if(distExit.x < distExit.y){
        mask = (distExit.x < distExit.z) ? 0 : 2;
    } else {
        mask = (distExit.y < distExit.z) ? 1 : 2;
    }
    float tExit = (mask == 0) ? distExit.x : (mask == 1) ? distExit.y : distExit.z;

    vec3 jumpPos = ro + rd * (tExit + 0.0001);
    mapPos = ivec3(floor(jumpPos));

    // Snap the exited axis exactly to the cell boundary to avoid float drift
    if(mask == 0)      mapPos.x = stepDir.x > 0 ? base.x + cellSize : base.x - 1;
    else if(mask == 1) mapPos.y = stepDir.y > 0 ? base.y + cellSize : base.y - 1;
    else                mapPos.z = stepDir.z > 0 ? base.z + cellSize : base.z - 1;

    sideDist.x = ((stepDir.x < 0) ? (ro.x - float(mapPos.x)) : (float(mapPos.x + 1) - ro.x)) * deltaDist.x;
    sideDist.y = ((stepDir.y < 0) ? (ro.y - float(mapPos.y)) : (float(mapPos.y + 1) - ro.y)) * deltaDist.y;
    sideDist.z = ((stepDir.z < 0) ? (ro.z - float(mapPos.z)) : (float(mapPos.z + 1) - ro.z)) * deltaDist.z;
}

struct VoxelHit {
    bool hit;
    ivec3 voxel;
    int mask;
    ivec3 stepDir;
    float dist;
    uint id;
};

// Distance (from ro, in units of rd) to the face of mapPos that was just
// entered along `mask`. Shared by both hit branches below.
float ExitDistance(vec3 ro, vec3 rd, ivec3 mapPos, int mask, ivec3 stepDir){
    if(mask == 0)      return (float(mapPos.x + (stepDir.x <= 0 ? 1 : 0)) - ro.x) / rd.x;
    else if(mask == 1) return (float(mapPos.y + (stepDir.y <= 0 ? 1 : 0)) - ro.y) / rd.y;
    else if(mask == 2) return (float(mapPos.z + (stepDir.z <= 0 ? 1 : 0)) - ro.z) / rd.z;
    return 0.0;
}

VoxelHit TraceVoxelDDA(vec3 camRo, vec3 rd, uint maxSteps) {
    VoxelHit result;
    result.hit    = false;
    result.voxel  = ivec3(0);
    result.mask   = -1;
    result.stepDir = ivec3(0);
    result.dist   = 0.0;
    result.id     = 0u;

    ivec3 worldDim = uWorldDim;

    vec3 invRd = safeInvDir(rd);
    float tEnter, tExit;
    if (!IntersectBox(camRo, invRd, vec3(0.0), vec3(worldDim), tEnter, tExit))
        return result;

    float tStart = max(tEnter, 0.0) + 0.0001;
    vec3  ro     = camRo + rd * tStart;

    ivec3 mapPos    = clamp(ivec3(floor(ro)), ivec3(0), worldDim - ivec3(1));
    vec3  deltaDist = safeDeltaDist(rd);
    ivec3 stepDir   = ivec3(rd.x > 0.0 ? 1 : -1,
                            rd.y > 0.0 ? 1 : -1,
                            rd.z > 0.0 ? 1 : -1);
    vec3 sideDist = vec3(
        ((rd.x < 0.0) ? (ro.x - float(mapPos.x)) : (float(mapPos.x + 1) - ro.x)) * deltaDist.x,
        ((rd.y < 0.0) ? (ro.y - float(mapPos.y)) : (float(mapPos.y + 1) - ro.y)) * deltaDist.y,
        ((rd.z < 0.0) ? (ro.z - float(mapPos.z)) : (float(mapPos.z + 1) - ro.z)) * deltaDist.z
    );

    int mask = -1;

    float tMax = tExit - tStart;

    ivec3 cachedMixedMin = ivec3(0x7FFFFFFF);
    ivec3 cachedMixedMax = ivec3(-1);
    ivec3 cachedEmptyMin = ivec3(0x7FFFFFFF);
    ivec3 cachedEmptyMax = ivec3(-1);
    int   cachedEmptySize = 1;

    float curT = 0.0;

    for (int i = 0; i < maxSteps; i++) {

        if (curT > tMax) break;

        if (all(greaterThanEqual(mapPos, cachedEmptyMin)) &&
            all(lessThanEqual(mapPos,    cachedEmptyMax))) {

            JumpCell(ro, rd, stepDir, deltaDist, cachedEmptySize, mapPos, sideDist, mask);
            curT = min(sideDist.x, min(sideDist.y, sideDist.z));
            continue;
        }

        if (all(greaterThanEqual(mapPos, cachedMixedMin)) &&
            all(lessThanEqual(mapPos,    cachedMixedMax))) {
            uint fineId = SampleVoxel(mapPos);
            if (fineId < EMPTY_CELL) {
                result.hit     = true;
                result.voxel   = mapPos;
                result.mask    = mask;
                result.stepDir = stepDir;
                result.dist    = tStart + ExitDistance(ro, rd, mapPos, mask, stepDir);
                result.id      = fineId;
                return result;
            }

            vec3 sd = sideDist;

            bool xWin = sd.x < sd.y && sd.x < sd.z;
            bool yWin = !xWin && sd.y < sd.z;
            ivec3 step = xWin ? ivec3(stepDir.x, 0, 0)
                       : yWin ? ivec3(0, stepDir.y, 0)
                              : ivec3(0, 0, stepDir.z);
            vec3 inc = xWin ? vec3(deltaDist.x, 0.0, 0.0)
                     : yWin ? vec3(0.0, deltaDist.y, 0.0)
                            : vec3(0.0, 0.0, deltaDist.z);
            mask     = xWin ? 0 : yWin ? 1 : 2;
            sideDist += inc;
            mapPos   += step;
            curT      = min(sideDist.x, min(sideDist.y, sideDist.z));
            continue;
        }

        int  emptyJumpSize = 0;
        bool foundEmpty    = false;

        uint id0 = SampleBrick(uBricks[LEVEL_ORDER[0]], mapPos, BRICK_SIZES[LEVEL_ORDER[0]]);
        if (id0 == EMPTY_CELL) {
            emptyJumpSize = BRICK_SIZES[LEVEL_ORDER[0]];
            foundEmpty    = true;
            cachedEmptyMin  = (mapPos / emptyJumpSize) * emptyJumpSize;
            cachedEmptyMax  = cachedEmptyMin + ivec3(emptyJumpSize - 1);
            cachedEmptySize = emptyJumpSize;
        }

        if (!foundEmpty) {
        uint id1 = SampleBrick(uBricks[LEVEL_ORDER[1]], mapPos, BRICK_SIZES[LEVEL_ORDER[1]]);
        if (id1 == EMPTY_CELL) {
            emptyJumpSize = BRICK_SIZES[LEVEL_ORDER[1]];
            foundEmpty    = true;
            cachedEmptyMin  = (mapPos / emptyJumpSize) * emptyJumpSize;
            cachedEmptyMax  = cachedEmptyMin + ivec3(emptyJumpSize - 1);
            cachedEmptySize = emptyJumpSize;
        }}

        if (!foundEmpty) {
        uint id2 = SampleBrick(uBricks[LEVEL_ORDER[2]], mapPos, BRICK_SIZES[LEVEL_ORDER[2]]);
        if (id2 == EMPTY_CELL) {
            emptyJumpSize = BRICK_SIZES[LEVEL_ORDER[2]];
            foundEmpty    = true;
            cachedEmptyMin  = (mapPos / emptyJumpSize) * emptyJumpSize;
            cachedEmptyMax  = cachedEmptyMin + ivec3(emptyJumpSize - 1);
            cachedEmptySize = emptyJumpSize;
        }}

        if (!foundEmpty) {
        uint id3 = SampleBrick(uBricks[LEVEL_ORDER[3]], mapPos, BRICK_SIZES[LEVEL_ORDER[3]]);
        if (id3 == EMPTY_CELL) {
            emptyJumpSize = BRICK_SIZES[LEVEL_ORDER[3]];
            foundEmpty    = true;
            cachedEmptyMin  = (mapPos / emptyJumpSize) * emptyJumpSize;
            cachedEmptyMax  = cachedEmptyMin + ivec3(emptyJumpSize - 1);
            cachedEmptySize = emptyJumpSize;
        }}

        if (!foundEmpty) {
        uint id4 = SampleBrick(uBricks[LEVEL_ORDER[4]], mapPos, BRICK_SIZES[LEVEL_ORDER[4]]);
        if (id4 == EMPTY_CELL) {
            emptyJumpSize = BRICK_SIZES[LEVEL_ORDER[4]];
            foundEmpty    = true;
            cachedEmptyMin  = (mapPos / emptyJumpSize) * emptyJumpSize;
            cachedEmptyMax  = cachedEmptyMin + ivec3(emptyJumpSize - 1);
            cachedEmptySize = emptyJumpSize;
        }}

        if (foundEmpty) {
            JumpCell(ro, rd, stepDir, deltaDist, emptyJumpSize, mapPos, sideDist, mask);
            curT = min(sideDist.x, min(sideDist.y, sideDist.z));
            continue;
        }

        int finestCellSize = BRICK_SIZES[LEVEL_ORDER[4]];
        cachedMixedMin = (mapPos / finestCellSize) * finestCellSize;
        cachedMixedMax = cachedMixedMin + ivec3(finestCellSize - 1);

        uint fineId = SampleVoxel(mapPos);
        if (fineId < EMPTY_CELL) {
            result.hit     = true;
            result.voxel   = mapPos;
            result.mask    = mask;
            result.stepDir = stepDir;
            result.dist    = tStart + ExitDistance(ro, rd, mapPos, mask, stepDir);
            result.id      = fineId;
            return result;
        }

        bool xWin = sideDist.x < sideDist.y && sideDist.x < sideDist.z;
        bool yWin = !xWin && sideDist.y < sideDist.z;
        mask      = xWin ? 0 : yWin ? 1 : 2;
        sideDist += xWin ? vec3(deltaDist.x, 0.0, 0.0)
                  : yWin ? vec3(0.0, deltaDist.y, 0.0)
                         : vec3(0.0, 0.0, deltaDist.z);
        mapPos   += xWin ? ivec3(stepDir.x, 0, 0)
                  : yWin ? ivec3(0, stepDir.y, 0)
                         : ivec3(0, 0, stepDir.z);
        curT      = min(sideDist.x, min(sideDist.y, sideDist.z));
    }

    return result;
}

VoxelHit TraceVoxelDDA_Short(vec3 camRo, vec3 rd, uint maxSteps) {
    VoxelHit result;
    result.hit     = false;
    result.voxel   = ivec3(0);
    result.mask    = -1;
    result.stepDir = ivec3(0);
    result.dist    = 0.0;
    result.id      = 0u;

    ivec3 worldDim = uWorldDim;

    vec3  invRd = safeInvDir(rd);
    float tEnter, tExit;
    if (!IntersectBox(camRo, invRd, vec3(0.0), vec3(worldDim), tEnter, tExit))
        return result;

    float tStart = max(tEnter, 0.0) + 0.0001;
    vec3  ro     = camRo + rd * tStart;

    ivec3 mapPos    = clamp(ivec3(floor(ro)), ivec3(0), worldDim - ivec3(1));
    vec3  deltaDist = safeDeltaDist(rd);
    ivec3 stepDir   = ivec3(rd.x > 0.0 ? 1 : -1,
                            rd.y > 0.0 ? 1 : -1,
                            rd.z > 0.0 ? 1 : -1);
    vec3 sideDist = vec3(
        ((rd.x < 0.0) ? (ro.x - float(mapPos.x)) : (float(mapPos.x + 1) - ro.x)) * deltaDist.x,
        ((rd.y < 0.0) ? (ro.y - float(mapPos.y)) : (float(mapPos.y + 1) - ro.y)) * deltaDist.y,
        ((rd.z < 0.0) ? (ro.z - float(mapPos.z)) : (float(mapPos.z + 1) - ro.z)) * deltaDist.z
    );

    int mask = -1;

    ivec3 cachedEmptyMin = ivec3(0x7FFFFFFF);
    ivec3 cachedEmptyMax = ivec3(-1);

    const int FINE_SIZE = BRICK_SIZES[LEVEL_ORDER[4]]; // just the smallest level

    for (int i = 0; i < maxSteps; i++) {
        if (any(lessThan(mapPos, ivec3(0))) || any(greaterThanEqual(mapPos, worldDim)))
            break;

        // skip if inside a known empty fine cell
        if (all(greaterThanEqual(mapPos, cachedEmptyMin)) &&
            all(lessThanEqual(mapPos,    cachedEmptyMax)))
        {
            JumpCell(ro, rd, stepDir, deltaDist, FINE_SIZE, mapPos, sideDist, mask);
            continue;
        }

        // check only the finest brick level
        uint id = SampleBrick(uBricks[LEVEL_ORDER[4]], mapPos, FINE_SIZE);
        if (id == EMPTY_CELL)
        {
            cachedEmptyMin = (mapPos / FINE_SIZE) * FINE_SIZE;
            cachedEmptyMax = cachedEmptyMin + ivec3(FINE_SIZE - 1);
            JumpCell(ro, rd, stepDir, deltaDist, FINE_SIZE, mapPos, sideDist, mask);
            continue;
        }

        // fine cell is occupied, check actual voxel
        uint fineId = SampleVoxel(mapPos);
        if (fineId < EMPTY_CELL)
        {
            result.hit     = true;
            result.voxel   = mapPos;
            result.mask    = mask;
            result.stepDir = stepDir;
            result.dist    = tStart + ExitDistance(ro, rd, mapPos, mask, stepDir);
            result.id      = fineId;
            return result;
        }

        StepVoxel(stepDir, deltaDist, mapPos, sideDist, mask);
    }

    return result;
}

vec3 hash22(vec2 p)
{
    vec3 p3 = fract(vec3(p.xyx) * vec3(0.1031, 0.1030, 0.0973));
    p3 += dot(p3, p3.yxz + 33.33);

    return fract((p3.xxy + p3.yzz) * p3.xyz);
}

vec3 RGBToHSV(vec3 c)
{
    float maxC = max(c.r, max(c.g, c.b));
    float minC = min(c.r, min(c.g, c.b));
    float delta = maxC - minC;

    float h = 0.0;
    float s = 0.0;
    float v = maxC;

    if (delta > 0.00001)
    {
        s = delta / maxC;

        if (maxC == c.r)
            h = (c.g - c.b) / delta;
        else if (maxC == c.g)
            h = 2.0 + (c.b - c.r) / delta;
        else
            h = 4.0 + (c.r - c.g) / delta;

        h /= 6.0;

        if (h < 0.0)
            h += 1.0;
    }

    return vec3(h, s, v);
}

vec3 HSVToRGB(vec3 hsv)
{
    float h = hsv.x * 6.0;
    float s = hsv.y;
    float v = hsv.z;

    float c = v * s;
    float x = c * (1.0 - abs(mod(h, 2.0) - 1.0));
    float m = v - c;

    vec3 rgb;

    if (h < 1.0)
        rgb = vec3(c, x, 0.0);
    else if (h < 2.0)
        rgb = vec3(x, c, 0.0);
    else if (h < 3.0)
        rgb = vec3(0.0, c, x);
    else if (h < 4.0)
        rgb = vec3(0.0, x, c);
    else if (h < 5.0)
        rgb = vec3(x, 0.0, c);
    else
        rgb = vec3(c, 0.0, x);

    return rgb + m;
}

vec2 HDRIDir(vec3 dir) {
    float phi   = atan(dir.z, dir.x);          // -PI..PI
    float theta = asin(clamp(dir.y, -1.0, 1.0)); // -PI/2..PI/2
    return vec2(phi / (2.0 * 3.14159265) + 0.5, theta / 3.14159265 + 0.5);
}

vec3 SampleHDRI(vec3 dir) {
    return texture(uHDRI, HDRIDir(-dir)).rgb;
}

vec3 fetchColorWithVar(uint id, float var, ivec3 pos)
{
    vec3 base = colors[id];
    vec3 hsv = RGBToHSV(base);

    vec3 hash = hash22(vec2(pos.x + pos.y * 0.3971, pos.z));

    // Hue: 0-1, wraps around
    hsv.x += (hash.x - 0.5) * var;

    // Saturation: 0-1
    hsv.y += (hash.y - 0.5) * var;

    // Value/brightness: 0-1
    hsv.z += (hash.z - 0.5) * var;

    hsv.x = fract(hsv.x);
    hsv.y = clamp(hsv.y, 0.0, 1.0);
    hsv.z = clamp(hsv.z, 0.0, 1.0);

    return HSVToRGB(hsv);
}

vec3 SkyColor(vec3 rd) {
    float t = clamp(rd.y, 0.0, 1.0); // 0 = horizon, 1 = zenith

    // Zenith to horizon gradient
    vec3 zenith  = vec3(0.10, 0.35, 0.75); // deep blue
    vec3 horizon = vec3(0.65, 0.80, 0.95); // pale blue-white

    vec3 sky = mix(horizon, zenith, pow(t, 0.6));

    // Below horizon: ground fog color
    float below = clamp(-rd.y, 0.0, 1.0);
    sky = mix(sky, vec3(0.55, 0.60, 0.62), pow(below, 0.4));

    // Sun glow  wide soft halo
    float sun = max(dot(rd, -SUN_DIR), 0.0);
    sky += vec3(1.0, 0.6, 0.2) * pow(sun, 4.0) * 0.4;  // wide orange halo
    sky += vec3(1.0, 0.9, 0.6) * pow(sun, 256.0) * 12.0; // tighter bright core
    sky += vec3(1.0, 1.0, 0.9) * pow(sun, 2048.0) * 8.0; // sun disc

    // Horizon haze  brightens near horizon regardless of sun direction
    float haze = pow(1.0 - abs(rd.y), 6.0);
    sky += vec3(0.5, 0.45, 0.4) * haze * 0.3;

    return sky;
}




void main(){
    uint gi_enabled = (uShaderConfig & 0xf0000000u) >> 28;

    GI_SAMPLES =      ((uShaderConfig & 0x0f000000u) >> 24) + 1;
    MAX_STEPS =       (((uShaderConfig & 0x00f00000u) >> 20) << 6) + 64; // * 64
    GI_SAMPLE_RANGE = ((uShaderConfig & 0x000f0000u) >> 16) << 2; // * 4


    SHADOW_RANGE = GI_SAMPLE_RANGE;

    GI_SAMPLES = gi_enabled == 1 ? GI_SAMPLES : 0;

    vec2 fragCoord = gl_FragCoord.xy;
    vec2 screen_uv = fragCoord / iResolution;

    vec2 uv = screen_uv * 2.0 - 1.0;
    uv.x *= iResolution.x / iResolution.y;

    vec3 rd = normalize(
        uCamForward +
        uv.x * uCamRight +
        uv.y * uCamUp
    );

    VoxelHit hit = TraceVoxelDDA(uCamPos, rd, MAX_STEPS);

    if(!hit.hit){
        vec3 sky = SkyColor(rd);

        colorHistory_out = vec4(sky, 1.0);

        albedo_out = vec4(sky, -1.0);
        direct_out = vec4(sky, 1.0);
        global_illumination_out = vec4(0.0, 0.0, 0.0, -1.0);
        normal_out = vec4(0.5, 0.5, 1.0, 1.0);
        return;
    }



    vec3 normal = GetBlockNormal(hit.mask, hit.stepDir);

    // Direct lighting
    float sun_illumination = floor(max(dot(normal, -SUN_DIR), 0.0) * 4.0) / 4.0;
    float sun_shadow = TraceVoxelDDA_Short(uCamPos + rd * hit.dist + normal * 0.001, -SUN_DIR, SHADOW_RANGE).hit ? max_shadow : 1.0;

    vec3 albedo = fetchColorWithVar(hit.id, 0.01, hit.voxel);
    vec3 direct = albedo * mix(
        vec3(1.0),
        vec3(sun_illumination * SUN_COLOR + SampleHDRI(normal) * 0.5),
        illumination_strength
    ) * sun_shadow;

    colorHistory_out = vec4(0.0, 0.0, 0.0, -1.0);
    albedo_out = vec4(albedo, 1.0);
    direct_out = vec4(direct, 1.0);
    global_illumination_out = vec4(texture(uGIPassResult, screen_uv).rgb, hit.dist / 2048.0);
    normal_out = vec4(normal, 0.0);
}