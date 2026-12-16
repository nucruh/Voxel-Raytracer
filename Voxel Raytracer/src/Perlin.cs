public class PlainsSettings
{
    public double HeightMin = 4.0;
    public double HeightMax = 384.0;
    public double WarpFreq;       // 1.0 / warpScale
    public double WarpStrength = 60.0;
    public double HillFreq;       // 1.0 / hillScale
    public double CoarsePower = 2.0;
    public int Octaves = 4;
    public double DetailFreq;     // 1.0 / detailScale
    public double DetailAmp = 0.35;
    public double Lacunarity = 2.1042;
    public double Persistence = 0.45;
    public double BasinThreshold = 0.22;
    public double BasinStrength = 1.5;

    // Precomputed loop invariants
    public double PrecompMaxAmp;
    public double HeightRange;
    public double InvCombineBlend;

    public PlainsSettings(double warpScale = 800.0, double hillScale = 300.0, double detailScale = 100.0)
    {
        // Convert scales to frequencies (multiplication is faster than division)
        WarpFreq = 1.0 / warpScale;
        HillFreq = 1.0 / hillScale;
        DetailFreq = 1.0 / detailScale;

        HeightRange = HeightMax - HeightMin;
        InvCombineBlend = 1.0 / (1.0 + DetailAmp);

        // Precalculate MaxAmp for the FBM loop once
        PrecompMaxAmp = 0.0;
        double tempAmp = 1.0;
        for (int i = 0; i < Octaves; i++)
        {
            PrecompMaxAmp += tempAmp;
            tempAmp *= Persistence;
        }
    }
}


public class PerlinNoise
{
    private int[] permutation;

    double amplitude = 1;
    //double frequency = 1;

    //double lacunarity = 2.1042;
    double persistance = 0.45;

    int octaves = 2;

    double precompMaxAmp = 0;


    public PerlinNoise(int seed = 0)
    {
        Random rand = new Random(seed);
        permutation = new int[512];

        double amp = amplitude;

        for (int i = 0; i < octaves; i++)
        {
            precompMaxAmp += amp;
            amp *= persistance;
        }

        int[] p = new int[256];
        for (int i = 0; i < 256; i++) p[i] = i;

        // Shuffle
        for (int i = 255; i > 0; i--)
        {
            int j = rand.Next(i + 1);
            int tmp = p[i];
            p[i] = p[j];
            p[j] = tmp;
        }

        for (int i = 0; i < 512; i++) permutation[i] = p[i & 255];
    }

    private static double Fade(double t) => t * t * t * (t * (t * 6 - 15) + 10);
    private static double Lerp(double a, double b, double t) => a + t * (b - a);

    private static double Grad(int hash, double x, double y, double z)
    {
        int h = hash & 15;
        double u = h < 8 ? x : y;
        double v = h < 4 ? y : h == 12 || h == 14 ? x : z;
        return ((h & 1) == 0 ? u : -u) + ((h & 2) == 0 ? v : -v);
    }


    public double Noise(double x, double y, double z)
    {
        int X = (int)Math.Floor(x) & 255;
        int Y = (int)Math.Floor(y) & 255;
        int Z = (int)Math.Floor(z) & 255;

        x -= Math.Floor(x);
        y -= Math.Floor(y);
        z -= Math.Floor(z);

        double u = Fade(x);
        double v = Fade(y);
        double w = Fade(z);

        int aaa = permutation[permutation[permutation[X] + Y] + Z];
        int aba = permutation[permutation[permutation[X] + Y + 1] + Z];
        int aab = permutation[permutation[permutation[X] + Y] + Z + 1];
        int abb = permutation[permutation[permutation[X] + Y + 1] + Z + 1];
        int baa = permutation[permutation[permutation[X + 1] + Y] + Z];
        int bba = permutation[permutation[permutation[X + 1] + Y + 1] + Z];
        int bab = permutation[permutation[permutation[X + 1] + Y] + Z + 1];
        int bbb = permutation[permutation[permutation[X + 1] + Y + 1] + Z + 1];

        double res = Lerp(
            Lerp(
                Lerp(Grad(aaa, x, y, z), Grad(baa, x - 1, y, z), u),
                Lerp(Grad(aba, x, y - 1, z), Grad(bba, x - 1, y - 1, z), u),
                v
            ),
            Lerp(
                Lerp(Grad(aab, x, y, z - 1), Grad(bab, x - 1, y, z - 1), u),
                Lerp(Grad(abb, x, y - 1, z - 1), Grad(bbb, x - 1, y - 1, z - 1), u),
                v
            ),
            w
        );

        return (res + 1.0) / 2.0;
    }

    // In PerlinNoise.cs — full replacement
    // Parameters are now in world units (how many world voxels per feature)
    public double FBM_Plains(double x, double z, PlainsSettings settings)
    {
        // ── Domain warp ────────────────────────────────────────────────────────
        // Multiply by frequency instead of dividing by scale
        double warpX = Noise((x * settings.WarpFreq) + 1.7, 0.0, z * settings.WarpFreq) * settings.WarpStrength;
        double warpZ = Noise(x * settings.WarpFreq, 0.0, (z * settings.WarpFreq) + 5.3) * settings.WarpStrength;

        double rx = x + warpX;
        double rz = z + warpZ;

        // ── Coarse base shape ──────────────────────────────────────────────────
        double coarse = Noise(rx * settings.HillFreq, 0.0, rz * settings.HillFreq);

        // Fast path for common power of 2 (avoids expensive Math.Pow)
        if (settings.CoarsePower == 2.0)
            coarse = coarse * coarse;
        else
            coarse = Math.Pow(coarse, settings.CoarsePower);

        // ── FBM detail octaves ─────────────────────────────────────────────────
        double detail = 0.0;
        double amp = 1.0;
        double freq = settings.DetailFreq;

        for (int i = 0; i < settings.Octaves; i++)
        {
            detail += Noise(rx * freq, 0.0, rz * freq) * amp;
            freq *= settings.Lacunarity; // Multiplication instead of division
            amp *= settings.Persistence;
        }

        // Use precalculated MaxAmp
        if (settings.PrecompMaxAmp > 0.0)
            detail /= settings.PrecompMaxAmp;

        // ── Combine ────────────────────────────────────────────────────────────
        double result = (coarse + detail * settings.DetailAmp) * settings.InvCombineBlend;

        // ── Basin carving ──────────────────────────────────────────────────────
        if (result < settings.BasinThreshold)
        {
            // If BasinStrength is locked to 1.5, Math.Pow(v, 1.5) is just v * Math.Sqrt(v)
            // result = (result / settings.BasinThreshold) * Math.Sqrt(result / settings.BasinThreshold) * settings.BasinThreshold;
            result = Math.Pow(result / settings.BasinThreshold, settings.BasinStrength) * settings.BasinThreshold;
        }

        // ── Map to voxel height ────────────────────────────────────────────────
        return result * settings.HeightRange + settings.HeightMin;
    }




}
