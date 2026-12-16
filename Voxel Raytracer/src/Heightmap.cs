using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace Voxel_Raytracer.src
{
    public static class Heightmap
    {
        static string heightmapPath = $"heightmapb-{Config.seed}-{Config.worldSize}x{Config.worldSize}.hmp";

        public static void Draw(int side, IDictionary<(int chunkX, int chunkZ), ushort[]> chunks)
        {
            int minX = chunks.Keys.Min(c => c.chunkX);
            int maxX = chunks.Keys.Max(c => c.chunkX);
            int minZ = chunks.Keys.Min(c => c.chunkZ);
            int maxZ = chunks.Keys.Max(c => c.chunkZ);

            int width = (maxX - minX + 1) * side;
            int height = (maxZ - minZ + 1) * side;

            ushort[] flat = new ushort[width * height];

            for (int z = 0; z < height; z++)
            {
                int chunkZ = z / side + minZ;
                int localZ = z % side;

                for (int x = 0; x < width; x++)
                {
                    int chunkX = x / side + minX;
                    int localX = x % side;
                    flat[z * width + x] = chunks[(chunkX, chunkZ)][localX + localZ * side];
                }
            }

            using FileStream fs = new(heightmapPath, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16);
            using BinaryWriter writer = new(fs);

            writer.Write(width);
            writer.Write(height);
            fs.Write(MemoryMarshal.AsBytes(flat.AsSpan()));
        }

        public static Dictionary<(int chunkX, int chunkZ), ushort[]> Read(int side, int originChunkX = 0, int originChunkZ = 0)
        {
            using FileStream fs = new(heightmapPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);
            using BinaryReader reader = new(fs);

            int width = reader.ReadInt32();
            int height = reader.ReadInt32();

            int chunksX = width / side;
            int chunksZ = height / side;

            ushort[] flat = new ushort[width * height];
            fs.ReadExactly(MemoryMarshal.AsBytes(flat.AsSpan()));

            var chunks = new Dictionary<(int, int), ushort[]>(chunksX * chunksZ);
            for (int cx = 0; cx < chunksX; cx++)
                for (int cz = 0; cz < chunksZ; cz++)
                    chunks[(cx + originChunkX, cz + originChunkZ)] = new ushort[side * side];

            for (int z = 0; z < height; z++)
            {
                int cz = z / side;
                int localZ = z % side;

                for (int x = 0; x < width; x++)
                {
                    int cx = x / side;
                    int localX = x % side;
                    chunks[(cx + originChunkX, cz + originChunkZ)][localX + localZ * side] = flat[z * width + x];
                }
            }

            return chunks;
        }

        public static bool CheckAvailability()
        {
            return File.Exists(heightmapPath);
        }
    }
}