using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Voxel_Raytracer
{

    public class Config
    {
        public static string version = "1.0.1";

        public static Dictionary<int, List<string>> blocks;

        public static readonly Config Instance = new Config();

        public bool vsync = false;

        // gi enabled, gi samples 1-16, mx stps 64 inc, gi ranges 4 inc, vsync enabled, exposure
        // >> 28     , >> 24          , >> 20         , >> 16,           >> 12         >> 8
        public static uint shaderConfig = 0b0001_0010_0011_0110_0000_0111_00000000;

        public static int widthDefault = 1920;
        public static int heightDefault = 1080;

        public static float mouseSensitivity = 0.0015f;
        public static readonly float moveSpeed = 180f;
        public static float speedMultiplier = 1.0f;

        public readonly int worldHeight = 128;
        public readonly float resolution = 2.0f;
        public readonly double scale = 0.04;
        public readonly double squishFactor = 42.0;
        public static readonly int chunkSize = 128;

        public static readonly int worldHeightChunks = 3;
        public static readonly int worldSize = 16;

        public static float textScale = 1.0f;

        public static readonly int seed = 1234;

        static Config()
        {
            string json = File.ReadAllText("JSONConfigs/blockTags.json");
            blocks = JsonSerializer.Deserialize(json, ConfigJsonContext.Default.DictionaryInt32ListString)!;
        }
        



        private Config() { }
    }

    [JsonSerializable(typeof(Dictionary<int, List<string>>))]
    internal partial class ConfigJsonContext : JsonSerializerContext { }
}
