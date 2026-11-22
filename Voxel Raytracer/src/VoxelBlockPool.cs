using System.Collections.Concurrent;

internal static class VoxelBlockPool
{
    // Each entry is 64 bytes (4x4x4 block of voxel IDs)
    // Index 0 = all-air, Index 1 = all-stone, rest = unique blocks
    // max is ~23 i think, default 21
    public const uint MAX_POOL_SIZE = 1<<21;

    static readonly byte[][] pool = new byte[MAX_POOL_SIZE][];
    static readonly ConcurrentDictionary<ulong, uint> hashToIndex = new();
    static uint poolCount = 0;
    static readonly object writeLock = new();

    // Special indices
    public const uint ALL_AIR = 0;
    public const uint ALL_STONE = 1;
    public const uint INLINE = uint.MaxValue; // too rare, store separately

    static VoxelBlockPool()
    {
        // Pre-register the two dominant blocks
        byte[] air = new byte[64]; Array.Fill(air, (byte)254);
        byte[] stone = new byte[64]; Array.Fill(stone, (byte)0);
        pool[poolCount++] = air;
        pool[poolCount++] = stone;
        hashToIndex[Hash(air)] = ALL_AIR;
        hashToIndex[Hash(stone)] = ALL_STONE;
    }

    public static uint Intern(byte[] block64)
    {
        ulong h = Hash(block64);
        if (hashToIndex.TryGetValue(h, out uint existing))
            return existing;

        lock (writeLock)
        {
            if (hashToIndex.TryGetValue(h, out existing))
                return existing;

            if (poolCount >= MAX_POOL_SIZE)
                return INLINE;

            uint idx = poolCount++;
            pool[idx] = (byte[])block64.Clone();
            hashToIndex[h] = idx;
            return idx;
        }
    }

    public static byte[] Get(uint idx) => pool[idx];
    public static uint Count => poolCount;

    // FNV-1a 64-bit — fast and good distribution for small blocks
    static unsafe ulong Hash(ReadOnlySpan<byte> data)
    {
        fixed (byte* ptr = data)
        {
            ulong* p = (ulong*)ptr;
            ulong h = 0xcbf29ce484222325UL;
            h = (h ^ p[0]) * 0x100000001b3UL;
            h = (h ^ p[1]) * 0x100000001b3UL;
            h = (h ^ p[2]) * 0x100000001b3UL;
            h = (h ^ p[3]) * 0x100000001b3UL;
            h = (h ^ p[4]) * 0x100000001b3UL;
            h = (h ^ p[5]) * 0x100000001b3UL;
            h = (h ^ p[6]) * 0x100000001b3UL;
            h = (h ^ p[7]) * 0x100000001b3UL;
            return h;
        }
    }
}