using OpenTK.Graphics.OpenGL;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using Voxel_Raytracer.src;
using static Voxel_Raytracer.VoxelUtil;
using static Voxel_Raytracer.Config;

namespace Voxel_Raytracer
{
    internal class Terrain
    {

        //static readonly string[] preset_birch = File.ReadAllLines("presets/birch.ply");
        //static readonly string[] preset_fir = File.ReadAllLines("presets/alpine_fir.ply");

        // Sea level — anything below this becomes lake water
        const int SEA_LEVEL = 18;

        static readonly (int x, int y, int z, byte id)[] TestSceneVoxels = GenerateTestScene();

        static (int x, int y, int z, byte id)[] GenerateTestScene()
        {
            var voxels = new List<(int, int, int, byte)>();

            const int HOUSE_W = 7;
            const int HOUSE_H = 5;
            const byte WALL_VOXEL = 19;
            const byte RED_VOXEL = 11;

            const int BOX_W = 9;
            const int BOX_H = 9;
            const byte WHITE_VOXEL = 19;
            const byte RED_VOXEL_WALL = 11;
            const byte GREEN_VOXEL = 2;
            const byte LIGHT_VOXEL = 9;

            // These are chunk-local offsets from chunk centre — caller adds groundY and hx/hz
            int hx = 0, hz = 0, groundY = 0; // treat as origin; offset at placement time

            int x0 = hx - HOUSE_W / 2, x1 = hx + HOUSE_W / 2;
            int z0 = hz - HOUSE_W / 2, z1 = hz + HOUSE_W / 2;
            int y0 = groundY + 1, y1 = y0 + HOUSE_H + 1;

            // --- House ---
            for (int bx = x0; bx <= x1; bx++)
                for (int bz = z0; bz <= z1; bz++)
                    for (int by = y0; by <= y1; by++)
                    {
                        bool onXWall = bx == x0 || bx == x1;
                        bool onZWall = bz == z0 || bz == z1;
                        bool onFloor = by == y0;
                        bool onRoof = by == y1;
                        if (!onXWall && !onZWall && !onFloor && !onRoof) continue;

                        bool isDoor = (bx == x0) && (bz >= hz - 3 && bz <= hz) && (by >= y0 && by <= y0 + 4);
                        if (isDoor) continue;

                        voxels.Add((bx, by, bz, WALL_VOXEL));
                    }

            // Red voxel inside house
            voxels.Add((hx, y0 + HOUSE_H / 2, hz, RED_VOXEL));
            voxels.Add((hx, y0 + HOUSE_H / 2 - 1, hz, RED_VOXEL));

            // --- Box ---
            int bx0 = hx + HOUSE_W + 4, bx1 = bx0 + BOX_W;
            int bz0 = hz - BOX_W / 2, bz1 = hz + BOX_W / 2;
            int by0 = groundY + 1, by1 = by0 + BOX_H;

            for (int bx = bx0; bx <= bx1; bx++)
                for (int bz = bz0; bz <= bz1; bz++)
                    for (int by = by0; by <= by1; by++)
                    {
                        bool onLeft = bx == bx0;
                        bool onRight = bx == bx1;
                        bool onBack = bz == bz1;
                        bool onFloor = by == by0;
                        bool onRoof = by == by1;
                        if (!onLeft && !onRight && !onBack && !onFloor && !onRoof) continue;

                        byte wallColor = WHITE_VOXEL;
                        if (onLeft) wallColor = RED_VOXEL_WALL;
                        if (onRight) wallColor = GREEN_VOXEL;

                        voxels.Add((bx, by, bz, wallColor));
                    }

            // Light patch on box roof
            int lx = (bx0 + bx1) / 2;
            int lz = (bz0 + bz1) / 2;
            for (int dx = -1; dx <= 1; dx++)
                for (int dz = -1; dz <= 1; dz++)
                    voxels.Add((lx + dx, by1, lz + dz, LIGHT_VOXEL));

            // Interior pillars
            voxels.Add((bx0 + 2, by0 + 1, bz0 + 3, WHITE_VOXEL));
            voxels.Add((bx0 + 2, by0 + 2, bz0 + 3, WHITE_VOXEL));
            voxels.Add((bx0 + 2, by0 + 3, bz0 + 3, WHITE_VOXEL));
            voxels.Add((bx1 - 2, by0 + 1, bz0 + 3, WHITE_VOXEL));
            voxels.Add((bx1 - 2, by0 + 2, bz0 + 3, WHITE_VOXEL));

            return voxels.ToArray();
        }

        PlainsSettings settings = new PlainsSettings();

        // Pure integer hash — no Perlin, no smooth blobs
        static uint WangHash(int x, int z, int seed)
        {
            uint h = (uint)(x * 1619 + z * 31337 + seed * 1013);
            h = (h ^ (h >> 16)) * 0x45d9f3bu;
            h = (h ^ (h >> 16)) * 0x45d9f3bu;
            h = h ^ (h >> 16);
            return h;
        }

        static float HashFloat(int x, int z, int seed) =>
            (WangHash(x, z, seed) & 0x7FFFFFFF) / (float)0x7FFFFFFF;


        public (byte[], List<int>, byte[], byte[], byte[], byte[], byte[], uint[], ushort[]) 
            GenerateChunk(Vector3 chunkCoords, Dictionary<(int chunkX, int chunkZ), ushort[]> texHeightMaps, bool texMapsAvailable)
        {
            long start = Profiler.Start();
            int cubed_chunk_size = chunkSize * chunkSize * chunkSize;
            var result = new byte[cubed_chunk_size];

            Array.Fill(result, (byte)254); // 254 = air
            int arraySize = cubed_chunk_size;

            var perlin = new PerlinNoise(seed: Config.seed);


            // Per-chunk RNG seeded on chunk position so it's deterministic
            int seed = (int)(chunkCoords.X * 73856093) ^ (int)(chunkCoords.Z * 19349663) ^ 0x5A3C1F7;
            Random rnd = new Random(seed);

            Vector3 offset = new Vector3(
                chunkCoords.X * chunkSize,
                chunkCoords.Y * chunkSize,
                chunkCoords.Z * chunkSize);

            // ── PASS 1: Heightmap + lake detection ──────────────────────────────
            ushort[] heightMap = new ushort[chunkSize * chunkSize];   // terrain solid top
            bool[] isLake = new bool[chunkSize * chunkSize];  // XZ columns that are underwater


            Profiler.End("init", start);

            start = Profiler.Start();
            
            if (!texMapsAvailable)
            {
                for (int x = 0; x < chunkSize; x++)
                {
                    for (int z = 0; z < chunkSize; z++)
                    {
                        double worldX = x + offset.X;
                        double worldZ = z + offset.Z;

                        ushort height = (ushort)Math.Round(
                            perlin.FBM_Plains(worldX, worldZ, settings)
                        );

                        heightMap[x + z * chunkSize] = height;
                    }
                }
            }
            else
            {
                heightMap = texHeightMaps[
                    ((int)chunkCoords.X, (int)chunkCoords.Z)
                ];
            }

            Profiler.End("generate_heightmap", start);
            start = Profiler.Start();

            // Build voxel data from heightmap
            for (int x = 0; x < chunkSize; x++)
            {
                for (int z = 0; z < chunkSize; z++)
                {
                    ushort height = heightMap[x + z * chunkSize];

                    isLake[x + z * chunkSize] = height < SEA_LEVEL;

                    int chunkRelH = Math.Clamp(
                        height - (int)offset.Y,
                        0,
                        chunkSize
                    );

                    int h = height - (int)offset.Y;

                    if (h <= 0)
                        continue;

                    if (h > chunkSize)
                        h = chunkSize;

                    for (int y = 0; y < chunkRelH; y++)
                    {
                        int idx = VoxelIDfromXYZ(x, y, z);
                        result[idx] = 0;
                    }
                }
            }


            Profiler.End("first_pass", start);
            start = Profiler.Start();

            // ── PASS 2: Surface material — grass / sand / water ─────────────────
            int[] surfaceY = new int[chunkSize * chunkSize];
            Array.Fill(surfaceY, -1);

            for (int x = 0; x < chunkSize; x++)
                for (int z = 0; z < chunkSize; z++)
                {
                    int col = x + z * chunkSize;
                    int worldH = heightMap[col];

                    // ── Water columns ────────────────────────────────────────────────
                    if (isLake[col])
                    {
                        // Fill water from terrain top up to sea level
                        int waterBottom = Math.Max(0, worldH - (int)offset.Y);
                        int waterTop = Math.Clamp(SEA_LEVEL - (int)offset.Y, 0, chunkSize);

                        for (int y = waterBottom; y < waterTop; y++)
                        {
                            int idx = VoxelIDfromXYZ(x, y, z);
                            if (idx < arraySize && result[idx] == 254)
                            {
                                double depth = (double)(waterTop - y) / Math.Max(waterTop - waterBottom, 1);
                                result[idx] = depth > 0.5 ? (byte)15 : (byte)14;
                            }
                        }
                        // Top solid below water → sand
                        int sandY = worldH - 1 - (int)offset.Y;
                        for (int d = 0; d < 3; d++)
                        {
                            int sy2 = sandY - d;
                            if (sy2 < 0 || sy2 >= chunkSize) continue;
                            int idx = VoxelIDfromXYZ(x, sy2, z);
                            if (idx < arraySize && result[idx] == 0)
                                result[idx] = 13; // sand
                        }
                        continue;
                    }

                    // ── Land columns ─────────────────────────────────────────────────
                    // Find top solid voxel in this chunk
                    int topSolidY = -1;
                    for (int y = chunkSize - 1; y >= 0; y--)
                    {
                        int idx = VoxelIDfromXYZ(x, y, z);
                        if (idx < arraySize && result[idx] == 0) { topSolidY = y; break; }
                    }
                    if (topSolidY < 0) continue;
                    surfaceY[col] = topSolidY;

                    double wx = x + offset.X;
                    double wz = z + offset.Z;

                    // Proximity to lake → sand beach (within ~3 world units of sea level)
                    bool isSandyBeach = worldH <= SEA_LEVEL + 3;

                    if (isSandyBeach)
                    {
                        // Sand cap + sub-sand
                        for (int d = 0; d < 4; d++)
                        {
                            int sy2 = topSolidY - d;
                            if (sy2 < 0) break;
                            int idx = VoxelIDfromXYZ(x, sy2, z);
                            if (idx < arraySize && result[idx] == 0)
                                result[idx] = 13;
                        }
                    }
                    else
                    {
                        // Grass surface color variant from slow noise
                        double gv = perlin.Noise(wx * 0.04, 0.0, wz * 0.04);
                        byte grassColor = gv < 0.38 ? (byte)3 : gv < 0.68 ? (byte)2 : (byte)4;

                        int idx = VoxelIDfromXYZ(x, topSolidY, z);
                        if (idx < arraySize) result[idx] = grassColor;

                        // Dirt layers below surface
                        for (int d = 1; d <= 4; d++)
                        {
                            int sy2 = topSolidY - d;
                            if (sy2 < 0) break;
                            int bi = VoxelIDfromXYZ(x, sy2, z);
                            if (bi < arraySize && result[bi] == 0)
                                result[bi] = d <= 2 ? (byte)1 : (byte)12;
                        }
                    }
                }

            Profiler.End("second_pass", start);
            start = Profiler.Start();


            
            // ── Pass 3: Vegetation ────────────────────────────────────────────────────
            for (int x = 0; x < chunkSize; x++)
                for (int z = 0; z < chunkSize; z++)
                {
                    int col = x + z * chunkSize;
                    if (isLake[col]) continue;
                    if (heightMap[col] <= SEA_LEVEL + 3) continue;

                    int sy = surfaceY[col];
                    if (sy < 0 || sy + 1 >= chunkSize) continue;

                    int surfIdx = VoxelIDfromXYZ(x, sy, z);
                    if (result[surfIdx] == 13) continue; // no grass on sand

                    int wx = (int)(x + offset.X);
                    int wz = (int)(z + offset.Z);

                    // ── Tuft clusters via Worley-like jittered grid ───────────────────
                    // Grid cells of size ~9 world voxels, each cell may contain one tuft centre
                    const int CELL = 9;
                    int cellX = (int)Math.Floor((double)wx / CELL);
                    int cellZ = (int)Math.Floor((double)wz / CELL);

                    bool inTuft = false;
                    for (int dcx = -1; dcx <= 1; dcx++)
                        for (int dcz = -1; dcz <= 1; dcz++)
                        {
                            int cx = cellX + dcx;
                            int cz = cellZ + dcz;

                            // Does this cell even have a tuft? ~30% of cells do
                            if (HashFloat(cx, cz, 0) > 0.30f) continue;

                            // Jittered centre of tuft within the cell
                            float jx = cx * CELL + HashFloat(cx, cz, 1) * CELL;
                            float jz = cz * CELL + HashFloat(cx, cz, 2) * CELL;

                            // Tuft radius: 2..5 voxels
                            float radius = 2.0f + HashFloat(cx, cz, 3) * 3.0f;

                            float dist = MathF.Sqrt((wx - jx) * (wx - jx) + (wz - jz) * (wz - jz));
                            if (dist < radius)
                            {
                                inTuft = true;
                                break;
                            }
                            if (inTuft) break;
                        }

                    // ── Per-voxel hash decision ───────────────────────────────────────
                    // Noise only sets a soft density ceiling — hash makes the binary call
                    // This breaks the smooth perlin gradient look entirely
                    float cellRand = HashFloat(wx, wz, 10);
                    float cellRand2 = HashFloat(wx, wz, 11);

                    if (inTuft)
                    {
                        // Dense inside tuft: ~65% get a blade, height 3-5
                        if (cellRand < 0.65f)
                        {
                            int stemH = 3 + (int)(cellRand2 * 2.5f); // 3, 4, or 5
                            for (int h = 0; h < stemH; h++)
                            {
                                int gy = sy + 1 + h;
                                if (gy >= chunkSize) break;
                                int gIdx = VoxelIDfromXYZ(x, gy, z);
                                if (result[gIdx] != 254) break;
                                result[gIdx] = h == 0 ? (byte)16
                                             : h == stemH - 1 ? (byte)18
                                             : (byte)17;
                            }
                        }
                    }
                    else
                    {
                        // Sparse scatter outside tufts: ~8%, height 1-2
                        // Use a slow perlin only to modulate the MAX density, not the actual placement
                        double densityCap = perlin.Noise(wx / 200.0, 0.5, wz / 200.0);
                        densityCap = densityCap * densityCap * 0.18; // squash to 0..0.18 max

                        if (cellRand < densityCap)
                        {
                            int stemH = cellRand2 < 0.4f ? 1 : 2;
                            for (int h = 0; h < stemH; h++)
                            {
                                int gy = sy + 1 + h;
                                if (gy >= chunkSize) break;
                                int gIdx = VoxelIDfromXYZ(x, gy, z);
                                if (result[gIdx] != 254) break;
                                // Occasionally golden
                                result[gIdx] = cellRand2 < 0.2f ? (byte)7
                                             : h == stemH - 1 ? (byte)6 : (byte)5;
                            }
                        }

                        // Flowers and pebbles — hash only, no perlin at all
                        float featureRand = HashFloat(wx, wz, 12);
                        int fy = sy + 1;
                        if (fy < chunkSize)
                        {
                            int fIdx = VoxelIDfromXYZ(x, fy, z);
                            if (result[fIdx] == 254)
                            {
                                if (featureRand < 0.006f) result[fIdx] = 9;   // yellow flower
                                else if (featureRand < 0.010f) result[fIdx] = 10;  // white flower
                                else if (featureRand < 0.012f) result[fIdx] = 11;  // red flower
                                else if (featureRand < 0.016f) result[fIdx] = 8;   // pebble
                            }
                        }
                    }
                }
            Profiler.End("third_pass", start);
            start = Profiler.Start();

            int hx = chunkSize / 2;
            int hz = chunkSize / 2;
            int groundY = surfaceY[hx + hz * chunkSize];


            foreach (var (ox, oy, oz, id) in TestSceneVoxels)
            {
                int x = hx + ox;
                int y = groundY + oy;
                int z = hz + oz;
                if (x < 0 || x >= chunkSize || y < 0 || y >= chunkSize || z < 0 || z >= chunkSize) continue;
                result[VoxelIDfromXYZ(x, y, z)] = id;
            }

            Profiler.End("structures_pass", start);
            start = Profiler.Start();

            byte[] size4_region = new byte[chunkSize * chunkSize * chunkSize / 64];
            byte[] size8_region = new byte[chunkSize * chunkSize * chunkSize / 512];
            byte[] size16_region = new byte[chunkSize * chunkSize * chunkSize / 4096];
            byte[] size32_region = new byte[chunkSize * chunkSize * chunkSize / 32768];
            byte[] size64_region = new byte[chunkSize * chunkSize * chunkSize / 262144];
            Profiler.End("init_region", start);
            start = Profiler.Start();


            HandleRegion(ref result, size4_region, 4, chunkSize, 1);
            HandleRegion(ref size4_region, size8_region, 8, chunkSize, 4);
            HandleRegion(ref size8_region, size16_region, 16, chunkSize, 8);
            HandleRegion(ref size16_region, size32_region, 32, chunkSize, 16);
            HandleRegion(ref size32_region, size64_region, 64, chunkSize, 32);
            Profiler.End("finish_regions", start);
            start = Profiler.Start();


            int bpa = chunkSize / 4; // blocks per axis = 32
            uint[] blockIndices = new uint[bpa * bpa * bpa];
            byte[] temp = new byte[64];
            Profiler.End("pool_init", start);
            start = Profiler.Start();

            for (int bx = 0; bx < bpa; bx++)
                for (int by = 0; by < bpa; by++)
                    for (int bz = 0; bz < bpa; bz++)
                    {

                        for (int dx = 0; dx < 4; dx++)
                            for (int dy = 0; dy < 4; dy++)
                                for (int dz = 0; dz < 4; dz++)
                                {
                                    int localIdx = dz + 4 * (dy + 4 * dx);
                                    temp[localIdx] = result[VoxelIDfromXYZ(bx * 4 + dx, by * 4 + dy, bz * 4 + dz)];
                                }

                        
                        int blockIdx = bx + bpa * (by + bpa * bz);
                        blockIndices[blockIdx] = VoxelBlockPool.Intern(temp);
                    }

            Profiler.End("pool_end", start);

            List<int> outOfBounds = new List<int>();

            return (result, outOfBounds, size4_region, size8_region, size16_region, size32_region, size64_region, blockIndices, heightMap);
        }

        // ── Region builder (unchanged) ───────────────────────────────────────────
        static public void HandleRegion(ref readonly byte[] result, byte[] region, int regionSize, int chunkSize, int divider)
        {
            int regionsPerAxis = chunkSize / regionSize;
            int childrenPerAxis = regionSize / divider;
            int childRegionsPerAxis = chunkSize / divider;

            for (int regionX = 0; regionX < regionsPerAxis; regionX++)
                for (int regionY = 0; regionY < regionsPerAxis; regionY++)
                    for (int regionZ = 0; regionZ < regionsPerAxis; regionZ++)
                    {
                        int regionIndex = regionZ + regionsPerAxis * (regionY + regionsPerAxis * regionX);

                        int firstChildX = regionX * childrenPerAxis;
                        int firstChildY = regionY * childrenPerAxis;
                        int firstChildZ = regionZ * childrenPerAxis;
                        int firstIndex = firstChildZ + childRegionsPerAxis * (firstChildY + childRegionsPerAxis * firstChildX);
                        byte firstBlock = result[firstIndex];
                        bool isUniform = true;

                        for (int dx = 0; dx < childrenPerAxis; dx++)
                        {
                            int baseX = (firstChildX + dx) * childRegionsPerAxis;
                            for (int dy = 0; dy < childrenPerAxis; dy++)
                            {
                                int baseXY = (baseX + firstChildY + dy) * childRegionsPerAxis;
                                for (int dz = 0; dz < childrenPerAxis; dz++)
                                {
                                    if (result[baseXY + firstChildZ + dz] != firstBlock)
                                    {
                                        isUniform = false;
                                        goto checkDone;
                                    }
                                }
                            }
                        }

                    checkDone:
                        region[regionIndex] = isUniform ? firstBlock : (byte)255;
                    }
        }
    }
}