using OpenTK.Graphics.OpenGL;
using OpenTK.Mathematics;
using OpenTK.Windowing.Common;
using OpenTK.Windowing.Common.Input;
using OpenTK.Windowing.Desktop;
using OpenTK.Windowing.GraphicsLibraryFramework;
using StbImageSharp;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Voxel_Raytracer.src;
using static Voxel_Raytracer.Config;

using static BitmapFontRenderer;

namespace Voxel_Raytracer
{

    public class Chunk
    {
        public Vector3i coords;   // chunk coordinates
        public int textureId;     // GPU texture
        public byte[]? voxelData;  // voxel array
        public byte[]? region4;
        public byte[]? region8;
        public byte[]? region16;
        public byte[]? region32;
        public byte[]? region64;
        public uint[]? blockIndices;
        public int size;          // chunk size (assume cube)
        public void FreeRegions()
        {
            //region4 = null;
            region8 = null;
            region16 = null;
            region32 = null;
            region64 = null;
        }

        public void FreeVoxelData()
        {
            voxelData = null;
        }
    }

    public static class Program
    {
        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        static extern IntPtr SendMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

        const uint WM_SETICON = 0x0080;
        const int ICON_SMALL = 0;
        const int ICON_BIG = 1;

        public static unsafe void SetTaskbarIcon(Window* windowPtr, string iconPath)
        {
            string fullPath = Path.Combine(AppContext.BaseDirectory, "images/icon.png");
            IntPtr hwnd = (IntPtr)GLFW.GetWin32Window(windowPtr);

            using var bitmap = new System.Drawing.Bitmap(fullPath);
            var icon = System.Drawing.Icon.FromHandle(bitmap.GetHicon());

            SendMessage(hwnd, WM_SETICON, (IntPtr)ICON_SMALL, icon.Handle);
            SendMessage(hwnd, WM_SETICON, (IntPtr)ICON_BIG, icon.Handle);
        }

        public static void Main()
        {
            using Renderer win = new Renderer();
            win.Run();
        }
    }

    // --- Step 1: Inherit from GameWindow ---



    public class Renderer : GameWindow
    {
        static double generationTime = 0;
        static double svoTime = 0;

        public static bool performFullSVO = false;

        private Terrain terrain = new Terrain();
        public static Chunk[] ActiveChunks = [];

        //private int aadfTextureArray;
        private int voxelPoolTexture;
        private int blockIndexTexture;

        private Dictionary<string, int> mainPassLoc = new Dictionary<string, int>
        {
            ["iResolution"] = 0,
            ["iTime"] = 0,
            ["uCamPos"] = 0,
            ["uCamForward"] = 0,
            ["uCamRight"] = 0,
            ["uCamUp"] = 0,
            ["uWorldDim"] = 0,
            ["uBricks"] = 0,
            ["uHDRI"] = 0,
            ["uGIPassResult"] = 0,
            ["uShaderConfig"] = 0,
            ["uVoxelPool"] = 0,
            ["uBlockIndices"] = 0,
        };

        private Matrix4 previousViewProjection;

        private Dictionary<string, int> giPassLoc = new Dictionary<string, int>
        {
            ["uCamPos"] = 0,
            ["uCamForward"] = 0,
            ["uCamRight"] = 0,
            ["uCamUp"] = 0,
            ["iResolution"] = 0,
            ["iTime"] = 0,
            ["uShaderConfig"] = 0,
            ["uWorldDim"] = 0,
            ["uBricks"] = 0,
            ["uHDRI"] = 0,
            ["uVoxelPool"] = 0,
            ["uBlockIndices"] = 0,
            ["uPrevViewProj"] = 0,
            ["uCurrViewProj"] = 0,
            ["uCameraChange"] = 0,
            ["uDeltaTime"] = 0,
            ["uGBufDepth"] = 0,
            ["uGBufNormal"] = 0,
            ["uPreviousGI"] = 0,
            ["uGIPassResult"] = 0,
        };

        int giProgram;
        int giFboHalf;           // half-res FBO
        int giHistoryHalf;       // half-res GI texture (output of gi_pass)
        int giHistoryHalfPrev;   // previous frame half-res GI (for temporal)

        private int[] brickTexArrays = new int[5]; // [0]=16^3, [1]=8^3, [2]=4^3
        private int[] colorHistory = new int[2];
        private int[] giHistory = new int[2];
        private int[] giFbo = new int[2];
        private Dictionary<string, int> denoiserLoc = new Dictionary<string, int>
        {
            ["uPass"] = 0,
            ["uStepSize"] = 0,
            ["uTemporalGI"] = 0,
            ["uCamForward"] = 0,
            ["uCamRight"] = 0,
            ["uCamUp"] = 0,
            ["uGI"] = 0,
            ["uAlbedo"] = 0,
            ["uDirect"] = 0,
            ["uNormal"] = 0,
            ["uResolution"] = 0,
            ["uShaderConfig"] = 0,
        };
        // denoising shit
        private int[] denoiseFbo = new int[2];
        private int[] denoiseGITex = new int[2];

        private int albedoTexture;
        private int directTexture;
        private int globalIlluminationTexture;
        private int normalTexture;


        private Vector3 previousCamPos;
        private Vector3 previousCamForward;

        // debug data on screen
        private string? gpu;
        private long texVRAM; // KiB
        private uint poolSizeCount; // #
        private long poolMemUsage; // KiB
        private Vector3 blockIndexTexSize; // x y z
        private long blockIndexTexMemUsage; // MiB
        string? glVersion;

        private int selection = 1;
        private int max_selection = 6;
        private float last_blink = 0.0f;
        private bool blink_state = true;

        // camera
        float yaw = 45.0f; // y
        float pitch = 0.0f; // x

        Vector3 camPos = new Vector3(3f, 220f, 3f);
        Vector3 cameraForward => new Vector3(
            MathF.Cos(pitch) * MathF.Sin(yaw),
            MathF.Sin(pitch),
            MathF.Cos(pitch) * MathF.Cos(yaw)
        );
        Vector3 camRight => Vector3.Normalize(Vector3.Cross(cameraForward, Vector3.UnitY));
        Vector3 camUp => Vector3.Cross(camRight, cameraForward);

        int program, denoiserProgram, vao;

        public static byte selectedBlock = 8;
        public static List<int> chunksUpdated = new List<int>();
        public static List<List<int>> updatedVoxelPositions = new List<List<int>>();
        public static bool windowFocused = true;

        // get system resolution
        [DllImport("user32.dll")]
        private static extern int GetSystemMetrics(int nIndex);

        const int SM_CXSCREEN = 0;
        const int SM_CYSCREEN = 1;

        readonly static int screenWidth = GetSystemMetrics(SM_CXSCREEN);
        readonly static int screenHeight = GetSystemMetrics(SM_CYSCREEN);

        static ImageResult image_icon = ImageResult.FromStream(
            File.OpenRead("images/icon.png"),
            ColorComponents.RedGreenBlueAlpha
            );
        static OpenTK.Windowing.Common.Input.Image imaged = new OpenTK.Windowing.Common.Input.Image(
            128,
            128,
            image_icon.Data
        );

        static OpenTK.Windowing.Common.Input.WindowIcon icon = new WindowIcon(imaged);

        static NativeWindowSettings nativeSetting = new NativeWindowSettings()
        {
            ClientSize = new Vector2i(widthDefault, heightDefault),
            Title = $"Voxel Engine {version}",
            APIVersion = new Version(4, 3),
            Vsync = OpenTK.Windowing.Common.VSyncMode.Off,
            Location = new Vector2i(screenWidth / 2 - widthDefault / 2, screenHeight / 2 - heightDefault / 2),
            NumberOfSamples = 1,
            WindowBorder = OpenTK.Windowing.Common.WindowBorder.Resizable,
            Icon = icon
        };

        static int activeWidth = widthDefault;
        static int activeHeight = heightDefault;


        public Renderer() : base(GameWindowSettings.Default, nativeSetting)
        {

        }


        private int LoadShader(string path, ShaderType type)
        {
            int shader = GL.CreateShader(type);
            GL.ShaderSource(shader, File.ReadAllText(path));
            GL.CompileShader(shader);

            GL.GetShader(shader, ShaderParameter.CompileStatus, out int ok);
            if (ok == 0)
            {
                Console.WriteLine("ERROR: ");
                Console.WriteLine(GL.GetShaderInfoLog(shader));
                Console.WriteLine();
                //throw new Exception("Shader compilation failed.");
            }

            return shader;
        }
        private int BuildShader()
        {

            // load frag shader
            int frag = LoadShader("shaders/voxel.glsl", ShaderType.FragmentShader);

            // passtrough .vert shader
            int vert = LoadShader("shaders/voxel.vert", ShaderType.VertexShader);

            // Link program
            int program = GL.CreateProgram();
            GL.AttachShader(program, vert);
            GL.AttachShader(program, frag);
            GL.LinkProgram(program);

            GL.DeleteShader(vert);
            GL.DeleteShader(frag);

            return program;
        }

        private int BuildDenoiserProgram()
        {
            // passthrough .vert shader
            int vert = LoadShader("shaders/voxel.vert", ShaderType.VertexShader);

            // denoiser shader
            int denoiser = LoadShader("shaders/gi_denoise.glsl", ShaderType.FragmentShader);

            int program = GL.CreateProgram();
            GL.AttachShader(program, vert);
            GL.AttachShader(program, denoiser);
            GL.LinkProgram(program);

            GL.DeleteShader(vert);
            GL.DeleteShader(denoiser);

            return program;
        }

        private int BuildGIProgram()
        {
            int vert = LoadShader("shaders/voxel.vert", ShaderType.VertexShader);
            int frag = LoadShader("shaders/gi_pass.glsl", ShaderType.FragmentShader);

            int program = GL.CreateProgram();
            GL.AttachShader(program, vert);
            GL.AttachShader(program, frag);
            GL.LinkProgram(program);

            GL.GetProgram(program, GetProgramParameterName.LinkStatus, out int ok);
            if (ok == 0)
            {
                Console.WriteLine("GI program link failed:");
                Console.WriteLine(GL.GetProgramInfoLog(program));
                throw new Exception("GI shader link failed.");
            }

            GL.DeleteShader(vert);
            GL.DeleteShader(frag);

            return program;
        }

        private int FullscreenTriangle()
        {
            // single triangle data
            float[] data =
            {
                -1, -1,
                3, -1,
                -1, 3
            };

            int vao = GL.GenVertexArray();
            int vbo = GL.GenBuffer();

            GL.BindVertexArray(vao);
            GL.BindBuffer(BufferTarget.ArrayBuffer, vbo);
            GL.BufferData(BufferTarget.ArrayBuffer, data.Length * sizeof(float), data, BufferUsageHint.StaticDraw);

            GL.EnableVertexAttribArray(0);
            GL.VertexAttribPointer(0, 2, VertexAttribPointerType.Float, false, 2 * sizeof(float), 0);

            GL.BindBuffer(BufferTarget.ArrayBuffer, 0);
            GL.BindVertexArray(0);

            return vao;
        }

        Matrix4 GetViewProjection()
        {
            Matrix4 view = Matrix4.LookAt(camPos, camPos + cameraForward, camUp);
            Matrix4 proj = Matrix4.CreatePerspectiveFieldOfView(
                MathHelper.DegreesToRadians(90.0f),
                (float)activeWidth / activeHeight,
                0.1f, 10000.0f
            );
            return view * proj;
        }

        bool HasExtension(string name)
        {
            GL.GetInteger(GetPName.NumExtensions, out int count);
            for (int i = 0; i < count; i++)
            {
                if (GL.GetString(StringNameIndexed.Extensions, i) == name)
                    return true;
            }
            return false;
        }

        long GetFreeTextureMemoryKB()
        {
            // Clear any pending errors first
            while (GL.GetError() != OpenTK.Graphics.OpenGL.ErrorCode.NoError) { }

            string vendor = GL.GetString(StringName.Vendor).ToLower();

            if (vendor.Contains("amd") || vendor.Contains("ati") && !vendor.Contains("nvidia"))
            {
                if (!HasExtension("GL_ATI_meminfo"))
                    return 0;

                // 0x87FC = GL_TEXTURE_FREE_MEMORY_ATI
                // Returns [total, largest free block, total aux, largest aux free block]
                int[] memory = new int[4];
                GL.GetInteger((GetPName)0x87FC, memory);

                while (GL.GetError() != OpenTK.Graphics.OpenGL.ErrorCode.NoError) { }
                return memory[0];
            }
            else if (vendor.Contains("nvidia") || vendor.Contains("nv"))
            {
                if (!HasExtension("GL_NVX_gpu_memory_info"))
                    return 0;

                // 0x9049 = GL_GPU_MEMORY_INFO_CURRENT_AVAILABLE_VIDMEM_NVX
                int[] memory = new int[1];
                GL.GetInteger((GetPName)0x9049, memory);

                while (GL.GetError() != OpenTK.Graphics.OpenGL.ErrorCode.NoError) { }
                return memory[0];
            }

            return 0;
        }

        private int CreateRenderTextureLinear(int width, int height)
        {
            int texture = GL.GenTexture();
            GL.BindTexture(TextureTarget.Texture2D, texture);
            GL.TexImage2D(TextureTarget.Texture2D, 0, PixelInternalFormat.Rgba16f,
                width, height, 0, PixelFormat.Rgba, PixelType.HalfFloat, IntPtr.Zero);
            GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Linear);
            GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Linear);
            GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.ClampToEdge);
            GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToEdge);
            GL.BindTexture(TextureTarget.Texture2D, 0);
            return texture;
        }

        private static void InitUniformLocations(Dictionary<string, int> dictionary, int program)
        {
            // appewantly you cant modify dict while loopin thru it
            foreach (var item in dictionary.ToList())
                dictionary[item.Key] = GL.GetUniformLocation(program, item.Key);
        }

        protected unsafe override void OnLoad()
        {
            base.OnLoad();

            long before = GetFreeTextureMemoryKB();

            InitTextRendering(activeWidth, activeHeight);

            CursorState = CursorState.Grabbed;


            //text = new BitmapFontRenderer(activeWidth, activeHeight, scale: 1);

            var watch = Stopwatch.StartNew();

            // terrain, chunk gen
            ConcurrentDictionary<(int x, int z), ushort[]> heightmaps = new ConcurrentDictionary<(int x, int z), ushort[]>();

            Chunk[] chunks = new Chunk[worldSize * worldHeightChunks * worldSize];

            Dictionary<(int chunkX, int chunkZ), ushort[]> texHeightMaps = new Dictionary<(int x, int z), ushort[]>();

            bool texMapsAvailable = Heightmap.CheckAvailability();

            if (texMapsAvailable)
            {
                texHeightMaps = Heightmap.Read(128);
            }

            int batchSize = 128;
            for (int start = 0; start < chunks.Length; start += batchSize)
            {
                int end = Math.Min(start + batchSize, chunks.Length);

                Parallel.For(start, end, idx =>
                {
                    int x = idx / (worldSize * worldHeightChunks);
                    int z = (idx / worldHeightChunks) % worldSize;
                    int y = idx % worldHeightChunks;

                    (
                    byte[] resultVD,
                    List<int> resultOOB,
                    byte[] size4_region,
                    byte[] size8_region,
                    byte[] size16_region,
                    byte[] size32_region,
                    byte[] size64_region,
                    uint[] blockIndices,
                    ushort[] heightmap
                    ) = terrain.GenerateChunk(new System.Numerics.Vector3(x, y, z), texHeightMaps, texMapsAvailable);

                    if (y == 0)
                        heightmaps[(x, z)] = heightmap;


                    chunks[idx] = new Chunk
                    {
                        coords = new Vector3i(x, y, z),
                        voxelData = null,
                        region4 = size4_region,
                        region8 = size8_region,
                        region16 = size16_region,
                        region32 = size32_region,
                        region64 = size64_region,
                        blockIndices = blockIndices,
                        size = chunkSize,
                    };
                });

                ActiveChunks = chunks;

                // GL calls must be on main thread, so sequential is fine here
                for (int i = start; i < end; i++)
                {
                    UpdateChunkTexture(i);
                    chunks[i].FreeVoxelData();
                }

                GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
                GC.WaitForPendingFinalizers();
            }

            Heightmap.Draw(128, heightmaps);

            generationTime = watch.ElapsedMilliseconds;
            watch.Restart();

            Profiler.OutputCpuUtilization(generationTime, 8);


            int texWidth = worldSize * chunkSize;
            int texHeight = worldHeightChunks * chunkSize;
            int texDepth = worldSize * chunkSize;

            void SetupTextureParameters()
            {
                GL.TexParameter(TextureTarget.Texture3D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Nearest);
                GL.TexParameter(TextureTarget.Texture3D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Nearest);
                GL.TexParameter(TextureTarget.Texture3D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.ClampToEdge);
                GL.TexParameter(TextureTarget.Texture3D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToEdge);
                GL.TexParameter(TextureTarget.Texture3D, TextureParameterName.TextureWrapR, (int)TextureWrapMode.ClampToEdge);
            }

            // Initialize SVO textures
            int[] divisors = { 64, 32, 16, 8, 4 };
            for (int i = 0; i < 5; i++)
            {
                brickTexArrays[i] = GL.GenTexture();
                GL.BindTexture(TextureTarget.Texture3D, brickTexArrays[i]);
                GL.TexImage3D(
                    TextureTarget.Texture3D, 0, PixelInternalFormat.R8ui,
                    texWidth / divisors[i], texHeight / divisors[i], texDepth / divisors[i],
                    0, PixelFormat.RedInteger, PixelType.UnsignedByte, IntPtr.Zero
                );
                SetupTextureParameters();
            }

            // some magic that makes it work i dont fucking know anymore, it works dont touch
            GL.PixelStore(PixelStoreParameter.UnpackAlignment, 1);
            for (int i = 0; i < ActiveChunks.Length; i++)
                UpdateChunkTexture(i);

            GL.PixelStore(PixelStoreParameter.UnpackAlignment, 4);

            svoTime = watch.ElapsedMilliseconds;

            // ping ponging gi texture
            GL.CreateTextures(TextureTarget.Texture2D, 2, colorHistory);
            GL.CreateTextures(TextureTarget.Texture2D, 2, giHistory);

            for (int i = 0; i < 2; i++)
            {
                GL.TextureStorage2D(colorHistory[i], 1, SizedInternalFormat.Rgba16f, widthDefault, heightDefault);
                GL.TextureStorage2D(giHistory[i], 1, SizedInternalFormat.Rgba16f, widthDefault, heightDefault);

                for (int tex = 0; tex < 2; tex++)
                {
                    int texture = tex == 0 ? colorHistory[i] : giHistory[i];

                    GL.TextureParameter(texture, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Nearest);
                    GL.TextureParameter(texture, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Nearest);
                    GL.TextureParameter(texture, TextureParameterName.TextureWrapS, (int)TextureWrapMode.ClampToEdge);
                    GL.TextureParameter(texture, TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToEdge);
                }
            }


            albedoTexture = CreateRenderTexture(widthDefault, heightDefault);
            directTexture = CreateRenderTexture(widthDefault, heightDefault);
            globalIlluminationTexture = CreateRenderTexture(widthDefault, heightDefault);
            normalTexture = CreateRenderTexture(widthDefault, heightDefault);

            // denoise ping-pong textures
            denoiseGITex[0] = CreateRenderTexture(widthDefault, heightDefault);
            denoiseGITex[1] = CreateRenderTexture(widthDefault, heightDefault);

            // denoise FBOs - each just writes to one GI texture
            GL.CreateFramebuffers(2, denoiseFbo);
            for (int i = 0; i < 2; i++)
            {
                GL.NamedFramebufferTexture(denoiseFbo[i], FramebufferAttachment.ColorAttachment0, denoiseGITex[i], 0);
                GL.NamedFramebufferDrawBuffers(denoiseFbo[i], 1, new[] { DrawBuffersEnum.ColorAttachment0 });
            }



            // global illumination framebuffers
            GL.CreateFramebuffers(2, giFbo);
            for (int i = 0; i < 2; i++)
            {
                GL.NamedFramebufferTexture(giFbo[i], FramebufferAttachment.ColorAttachment0, colorHistory[i], 0);
                GL.NamedFramebufferTexture(giFbo[i], FramebufferAttachment.ColorAttachment1, giHistory[i], 0);
                // NEW
                GL.NamedFramebufferTexture(giFbo[i], FramebufferAttachment.ColorAttachment2, albedoTexture, 0);
                GL.NamedFramebufferTexture(giFbo[i], FramebufferAttachment.ColorAttachment3, directTexture, 0);
                GL.NamedFramebufferTexture(giFbo[i], FramebufferAttachment.ColorAttachment4, globalIlluminationTexture, 0);
                GL.NamedFramebufferTexture(giFbo[i], FramebufferAttachment.ColorAttachment5, normalTexture, 0);
                GL.NamedFramebufferDrawBuffers(
                    giFbo[i],
                    6,
                    new[]
                    {
                        DrawBuffersEnum.ColorAttachment0,
                        DrawBuffersEnum.ColorAttachment1,
                        DrawBuffersEnum.ColorAttachment2,
                        DrawBuffersEnum.ColorAttachment3,
                        DrawBuffersEnum.ColorAttachment4,
                        DrawBuffersEnum.ColorAttachment5
                    }
                );
            }

            for (int i = 0; i < 2; i++)
                GL.ClearTexImage(giHistory[i], 0, PixelFormat.Rgba, PixelType.Float, IntPtr.Zero);



            //
            //      FIRST PASS
            //

            // shaders, uniforms
            program = BuildShader();
            GL.UseProgram(program);

            // cache uniform locations
            InitUniformLocations(mainPassLoc, program);
            //loc_uVoxelTexArray = GL.GetUniformLocation(program, "uVoxelTexArray");

            //pre bind global illumination to 7
            GL.Uniform1(mainPassLoc["uGIPassResult"], 14);

            int hdriTexture = GL.GenTexture();
            GL.ActiveTexture(TextureUnit.Texture8);
            GL.BindTexture(TextureTarget.Texture2D, hdriTexture);

            // load hdri at 8
            using (var stream = File.OpenRead("images/grass.hdr"))
            {
                var image = StbImageSharp.ImageResultFloat.FromStream(stream, StbImageSharp.ColorComponents.RedGreenBlue);
                GL.TexImage2D(TextureTarget.Texture2D, 0, PixelInternalFormat.Rgb16f,
                    image.Width, image.Height, 0,
                    PixelFormat.Rgb, PixelType.Float, image.Data);
            }

            GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.Repeat);
            GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToEdge);
            GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Linear);
            GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Linear);
            GL.Uniform1(mainPassLoc["uHDRI"], 8);


            GL.Uniform3(mainPassLoc["uWorldDim"], texWidth, texHeight, texDepth);
            GL.Uniform1(mainPassLoc["uShaderConfig"], shaderConfig);

            int[] textureUnits = { 2, 3, 4, 5, 6 };
            for (int i = 0; i < 5; i++)
            {
                GL.ActiveTexture(TextureUnit.Texture2 + i);
                GL.BindTexture(TextureTarget.Texture3D, brickTexArrays[i]);
            }
            GL.Uniform1(mainPassLoc["uBricks"], 5, textureUnits);

            // hash 4x4x4 blocks
            uint poolSize = VoxelBlockPool.Count;
            const int poolWidth = 4096;

            int poolHeight = (int)((poolSize * 64 + poolWidth - 1) / poolWidth);

            byte[] poolData = new byte[poolWidth * poolHeight];
            for (int i = 0; i < poolSize; i++)
            {
                ReadOnlySpan<byte> entry = VoxelBlockPool.Get((uint)i);
                entry.CopyTo(poolData.AsSpan(i * 64, 64));
            }

            voxelPoolTexture = GL.GenTexture();
            GL.ActiveTexture(TextureUnit.Texture9);
            GL.BindTexture(TextureTarget.Texture2D, voxelPoolTexture);
            GL.TexImage2D(
                TextureTarget.Texture2D,
                0,
                PixelInternalFormat.R8ui,
                poolWidth,
                poolHeight,
                0,
                PixelFormat.RedInteger,
                PixelType.UnsignedByte,
                poolData
            );
            GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Nearest);
            GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Nearest);
            GL.Uniform1(GL.GetUniformLocation(program, "uVoxelPool"), 9);

            poolSizeCount = poolSize;
            poolMemUsage = poolSize * 64 / 1024;

            int idxW = worldSize * chunkSize / 4;
            int idxH = worldHeightChunks * chunkSize / 4;
            int idxD = worldSize * chunkSize / 4;
            uint[] allIndices = new uint[idxW * idxH * idxD];
            int bpa = chunkSize / 4; // blocks per axis per chunk

            foreach (Chunk chunk in chunks)
            {
                int baseX = chunk.coords.X * bpa;
                int baseY = chunk.coords.Y * bpa;
                int baseZ = chunk.coords.Z * bpa;

                for (int bx = 0; bx < bpa; bx++)
                    for (int by = 0; by < bpa; by++)
                        for (int bz = 0; bz < bpa; bz++)
                        {
                            int src = bx + bpa * (by + bpa * bz);

                            int wx = baseX + bx;
                            int wy = baseY + by;
                            int wz = baseZ + bz;

                            int dst = wx + idxW * (wy + idxH * wz);
                            allIndices[dst] = chunk.blockIndices![src];
                        }


                // ensure regions are freed
                chunk.FreeRegions();
                //chunk.FreeVoxelData();
            }

            blockIndexTexture = GL.GenTexture();
            GL.ActiveTexture(TextureUnit.Texture10);
            GL.BindTexture(TextureTarget.Texture3D, blockIndexTexture);

            GL.TexImage3D(TextureTarget.Texture3D, 0, PixelInternalFormat.R32ui,
                idxW, idxH, idxD, 0,
                PixelFormat.RedInteger, PixelType.UnsignedInt, allIndices);
            SetupTextureParameters();
            GL.Uniform1(GL.GetUniformLocation(program, "uBlockIndices"), 10);

            blockIndexTexSize = new Vector3(idxW, idxH, idxD);
            blockIndexTexMemUsage = (long)idxW * (long)idxH * (long)idxD * (long)4 / (long)1024 / (long)1024;
            previousViewProjection = GetViewProjection();



            //
            //      SECOND PASS
            //

            denoiserProgram = BuildDenoiserProgram();
            GL.UseProgram(denoiserProgram);

            // init denoiser program
            InitUniformLocations(denoiserLoc, denoiserProgram);

            GL.Uniform1(denoiserLoc["uGI"], 0);
            GL.Uniform1(denoiserLoc["uAlbedo"], 1);
            GL.Uniform1(denoiserLoc["uDirect"], 2);
            GL.Uniform1(denoiserLoc["uNormal"], 3);
            GL.Uniform1(denoiserLoc["uTemporalGI"], 4);
            GL.Uniform1(denoiserLoc["uShaderConfig"], shaderConfig);


            giHistoryHalf = CreateRenderTextureLinear(activeWidth / 2, activeHeight / 2);
            giHistoryHalfPrev = CreateRenderTextureLinear(activeWidth / 2, activeHeight / 2);

            int[] tmp = new int[1];
            GL.CreateFramebuffers(1, tmp);
            giFboHalf = tmp[0];
            GL.NamedFramebufferTexture(giFboHalf, FramebufferAttachment.ColorAttachment0, giHistoryHalf, 0);
            GL.NamedFramebufferDrawBuffers(giFboHalf, 1, new[] { DrawBuffersEnum.ColorAttachment0 });

            // build and cache GI pass uniforms
            giProgram = BuildGIProgram();
            GL.UseProgram(giProgram);

            InitUniformLocations(giPassLoc, giProgram);

            // bind static texture units for GI pass (reuse same units as main pass)
            GL.Uniform1(giPassLoc["uBricks"], 5, new int[] { 2, 3, 4, 5, 6 });
            GL.Uniform1(giPassLoc["uHDRI"], 8);
            GL.Uniform1(giPassLoc["uVoxelPool"], 9);
            GL.Uniform1(giPassLoc["uBlockIndices"], 10);
            GL.Uniform1(giPassLoc["uGBufDepth"], 11);   // normal_out (depth in .r or use globalIlluminationTexture.a)
            GL.Uniform1(giPassLoc["uGBufNormal"], 12);  // normalTexture
            GL.Uniform1(giPassLoc["uPreviousGI"], 13);  // previous half-res GI
            GL.Uniform1(GL.GetUniformLocation(program, "uGIPassResult"), 14);
            GL.Uniform3(giPassLoc["uWorldDim"], texWidth, texHeight, texDepth);

            Console.WriteLine($"uVoxelPool loc: {giPassLoc["uVoxelPool"]}");
            Console.WriteLine($"uBlockIndices loc: {giPassLoc["uBlockIndices"]}");

            vao = FullscreenTriangle();

            GL.Finish();
            long after = GetFreeTextureMemoryKB();
            texVRAM = before - after;

            //allIndices = null;
            //poolData = null;

            GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);

            glVersion = GL.GetString(StringName.Version);
            gpu = GL.GetString(StringName.Renderer);

            Program.SetTaskbarIcon(this.WindowPtr, "images/icon.ico");
        }

        private int CreateRenderTexture(int width, int height)
        {
            int texture = GL.GenTexture();

            GL.BindTexture(TextureTarget.Texture2D, texture);

            GL.TexImage2D(
                TextureTarget.Texture2D,
                0,
                PixelInternalFormat.Rgba16f,
                width,
                height,
                0,
                PixelFormat.Rgba,
                PixelType.HalfFloat,
                IntPtr.Zero
            );

            GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Nearest);
            GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Nearest);
            GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.ClampToEdge);
            GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToEdge);
            GL.BindTexture(TextureTarget.Texture2D, 0);

            return texture;
        }

        void ResizeRenderTargets(int width, int height)
        {
            for (int i = 0; i < 2; i++)
            {
                GL.DeleteTexture(colorHistory[i]);
                GL.DeleteTexture(giHistory[i]);
                GL.DeleteFramebuffer(giFbo[i]);
            }

            // 1. Delete the old G-Buffer textures
            GL.DeleteTexture(albedoTexture);
            GL.DeleteTexture(directTexture);
            GL.DeleteTexture(globalIlluminationTexture);
            GL.DeleteTexture(normalTexture);

            GL.CreateTextures(TextureTarget.Texture2D, 2, colorHistory);
            GL.CreateTextures(TextureTarget.Texture2D, 2, giHistory);

            // 2. Recreate the G-Buffer textures with the new resolution
            albedoTexture = CreateRenderTexture(width, height);
            directTexture = CreateRenderTexture(width, height);
            globalIlluminationTexture = CreateRenderTexture(width, height);
            normalTexture = CreateRenderTexture(width, height);

            for (int i = 0; i < 2; i++)
            {
                GL.TextureStorage2D(colorHistory[i], 1, SizedInternalFormat.Rgba16f, width, height);
                GL.TextureStorage2D(giHistory[i], 1, SizedInternalFormat.Rgba16f, width, height);
                GL.TextureParameter(colorHistory[i], TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Nearest);
                GL.TextureParameter(colorHistory[i], TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Nearest);
                GL.TextureParameter(giHistory[i], TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Nearest);
                GL.TextureParameter(giHistory[i], TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Nearest);
            }

            GL.CreateFramebuffers(2, giFbo);

            for (int i = 0; i < 2; i++)
            {
                GL.NamedFramebufferTexture(giFbo[i], FramebufferAttachment.ColorAttachment0, colorHistory[i], 0);
                GL.NamedFramebufferTexture(giFbo[i], FramebufferAttachment.ColorAttachment1, giHistory[i], 0);

                // 3. Reattach the G-Buffer textures to the FBO
                GL.NamedFramebufferTexture(giFbo[i], FramebufferAttachment.ColorAttachment2, albedoTexture, 0);
                GL.NamedFramebufferTexture(giFbo[i], FramebufferAttachment.ColorAttachment3, directTexture, 0);
                GL.NamedFramebufferTexture(giFbo[i], FramebufferAttachment.ColorAttachment4, globalIlluminationTexture, 0);
                GL.NamedFramebufferTexture(giFbo[i], FramebufferAttachment.ColorAttachment5, normalTexture, 0);

                // 4. Tell OpenGL to draw to all 6 attachments again
                GL.NamedFramebufferDrawBuffers(giFbo[i], 6, new[] {
            DrawBuffersEnum.ColorAttachment0,
            DrawBuffersEnum.ColorAttachment1,
            DrawBuffersEnum.ColorAttachment2,
            DrawBuffersEnum.ColorAttachment3,
            DrawBuffersEnum.ColorAttachment4,
            DrawBuffersEnum.ColorAttachment5
        });
            }

            GL.DeleteTexture(denoiseGITex[0]);
            GL.DeleteTexture(denoiseGITex[1]);
            GL.DeleteFramebuffer(denoiseFbo[0]);
            GL.DeleteFramebuffer(denoiseFbo[1]);

            denoiseGITex[0] = CreateRenderTexture(width, height);
            denoiseGITex[1] = CreateRenderTexture(width, height);

            GL.CreateFramebuffers(2, denoiseFbo);
            for (int i = 0; i < 2; i++)
            {
                GL.NamedFramebufferTexture(denoiseFbo[i], FramebufferAttachment.ColorAttachment0, denoiseGITex[i], 0);
                GL.NamedFramebufferDrawBuffers(denoiseFbo[i], 1, new[] { DrawBuffersEnum.ColorAttachment0 });
            }

            GL.DeleteTexture(giHistoryHalf);
            GL.DeleteTexture(giHistoryHalfPrev);
            GL.DeleteFramebuffer(giFboHalf);

            giHistoryHalf = CreateRenderTextureLinear(width / 2, height / 2);
            giHistoryHalfPrev = CreateRenderTextureLinear(width / 2, height / 2);

            giFboHalf = GL.GenFramebuffer();
            GL.NamedFramebufferTexture(giFboHalf, FramebufferAttachment.ColorAttachment0, giHistoryHalf, 0);
            GL.NamedFramebufferDrawBuffers(giFboHalf, 1, new[] { DrawBuffersEnum.ColorAttachment0 });
        }

        protected override void OnResize(ResizeEventArgs e)
        {
            base.OnResize(e);

            activeWidth = e.Width;
            activeHeight = e.Height;

            GL.Viewport(0, 0, activeWidth, activeHeight);

            ResizeText(activeWidth, activeHeight);

            ResizeRenderTargets(activeWidth, activeHeight);
        }

        double interactionTickBuildup = 0;

        static uint CycleBitField(uint config, int shift, uint mask, uint min, uint max, int delta)
        {
            uint current = (config >> shift) & mask;
            uint range = max - min + 1;
            uint next = (uint)(((int)(current - min) + delta + (int)range) % (int)range) + min;
            return (config & ~(mask << shift)) | ((next & mask) << shift);
        }

        protected override void OnUpdateFrame(FrameEventArgs args)
        {
            base.OnUpdateFrame(args);

            double deltaTime = args.Time;
            interactionTickBuildup = Math.Clamp(interactionTickBuildup + deltaTime, 0, 0.25);
            var input = KeyboardState;
            var mouse = MouseState;

            if (windowFocused)
            {

                Interactions.HandleBlockSelection(input);

                yaw -= mouse.Delta.X * mouseSensitivity;
                pitch -= mouse.Delta.Y * mouseSensitivity;
                pitch = MathHelper.Clamp(pitch, -MathF.PI / 2 + 0.01f, MathF.PI / 2 - 0.01f);


                float scroll = mouse.ScrollDelta.Y;
                if (scroll != 0)
                    speedMultiplier *= MathF.Pow(1.15f, scroll);

                speedMultiplier = Math.Clamp(speedMultiplier, 0.01f, 100f);

                float delta = moveSpeed * speedMultiplier * (float)deltaTime * 0.7f;
                if (input.IsKeyDown(Keys.LeftShift)) delta *= 0.08f;
                if (input.IsKeyDown(Keys.LeftControl)) delta *= 5f;

                Vector3 moveDir = Vector3.Zero;
                if (input.IsKeyDown(Keys.W)) moveDir += cameraForward;
                if (input.IsKeyDown(Keys.S)) moveDir -= cameraForward;
                if (input.IsKeyDown(Keys.A)) moveDir -= camRight;
                if (input.IsKeyDown(Keys.D)) moveDir += camRight;
                if (input.IsKeyDown(Keys.Space)) moveDir += Vector3.UnitY;



                if (input.IsKeyPressed(Keys.Down)) selection = (selection % max_selection) + 1;
                if (input.IsKeyPressed(Keys.Up)) selection = ((selection - 2 + max_selection) % max_selection) + 1;


                int deltaOption = 0;
                if (input.IsKeyPressed(Keys.Right))
                    deltaOption = 1;

                if (input.IsKeyPressed(Keys.Left))
                    deltaOption = -1;

                if (deltaOption != 0)
                {
                    if (selection == 1) shaderConfig = CycleBitField(shaderConfig, 28, 0xfu, 0, 1, deltaOption);
                    else if (selection == 2) shaderConfig = CycleBitField(shaderConfig, 24, 0xfu, 0, 15, deltaOption);
                    else if (selection == 3) shaderConfig = CycleBitField(shaderConfig, 16, 0xfu, 0, 15, deltaOption);
                    else if (selection == 4) shaderConfig = CycleBitField(shaderConfig, 20, 0xfu, 0, 15, deltaOption);
                    else if (selection == 5) shaderConfig = CycleBitField(shaderConfig, 12, 0xfu, 0, 1, deltaOption);
                    else if (selection == 6) shaderConfig = CycleBitField(shaderConfig, 8, 0xfu, 0, 15, deltaOption);

                    // do one time updates
                    bool vsync = ((shaderConfig & 0x0000f000u) >> 12) == 1u;
                    VSync = vsync ? OpenTK.Windowing.Common.VSyncMode.On : OpenTK.Windowing.Common.VSyncMode.Off;
                }

                // check all 3 directions
                Vector3 nextPos = camPos;
                camPos += moveDir * delta;

            }



            if (input.IsKeyDown(Keys.Escape))
            {
                windowFocused = false;
                CursorState = CursorState.Normal;
            }

            if (mouse.IsButtonDown(MouseButton.Left) && !windowFocused)
            {
                windowFocused = true;
                CursorState = CursorState.Grabbed;
            }

            // screen size togglin
            if (windowFocused && input.IsKeyPressed(Keys.F11))
            {
                if (WindowState == WindowState.Fullscreen)
                {
                    WindowState = WindowState.Normal;
                    activeWidth = widthDefault;
                    activeHeight = heightDefault;

                    GL.Viewport(0, 0, activeWidth, activeHeight);
                    ClientSize = new Vector2i(activeWidth, activeHeight);
                }
                else
                {
                    WindowState = WindowState.Fullscreen;
                    activeWidth = screenWidth;
                    activeHeight = screenHeight;
                    GL.Viewport(0, 0, activeWidth, activeHeight);
                    ClientSize = new Vector2i(activeWidth, activeHeight);
                }
            }

        }
        private float iTime = 0.0f;

        void UpdateChunkTexture(int chunkId)
        {
            var chunk = ActiveChunks[chunkId];
            int offsetZ_tex = chunk.coords.X * chunkSize;
            int offsetY_tex = chunk.coords.Y * chunkSize;
            int offsetX_tex = chunk.coords.Z * chunkSize;

            int[] divisors = { 64, 32, 16, 8, 4 };
            byte[][] brickData = { chunk.region64!, chunk.region32!, chunk.region16!, chunk.region8!, chunk.region4! };

            for (int i = 0; i < 5; i++)
                if (brickData[i] != null && brickData[i].Length > 0)
                {
                    int bSize = chunkSize / divisors[i];
                    GL.BindTexture(TextureTarget.Texture3D, brickTexArrays[i]);
                    GL.TexSubImage3D(
                        TextureTarget.Texture3D, 0,
                        offsetX_tex / divisors[i], offsetY_tex / divisors[i], offsetZ_tex / divisors[i],
                        bSize, bSize, bSize,
                        PixelFormat.RedInteger, PixelType.UnsignedByte,
                        brickData[i]
                    );
                }

        }

        private const int MaxFrames = 300; // measure up to 300 frames
        private float[] frameTimes = new float[MaxFrames];
        private int frameIndex = 0;
        private int frameCountStored = 0;
        private int giIndex = 0;

        Process process = Process.GetCurrentProcess();
        long GetProcessMemory()
        {
            process.Refresh();
            return process.WorkingSet64;
        }

        static string data = "";

        protected override void OnRenderFrame(FrameEventArgs args)
        {

            if (data.Length == 0 || frameIndex % 30 == 0)
            {
                ulong voxelCount = (ulong)((ActiveChunks != null ? ActiveChunks.Length : 1) * Math.Pow((ulong)chunkSize, 3));
                data = $"World:\n {voxelCount / 10e5:f1}m voxels\n {worldSize}x{worldHeightChunks}x{worldSize} chunks\n seed  : {Config.seed}\n" +
                $"Terrain total / avg: {generationTime:f1}ms / {(generationTime) / (ActiveChunks != null ? ActiveChunks.Length : 1):f2}ms\n" +
                $"System:\n {activeWidth}x{activeHeight}\n {Environment.ProcessorCount} threads\n {gpu} OpenGL 4.3.0\n" +
                $"Regions:\n pool size : {poolSizeCount} / {VoxelBlockPool.MAX_POOL_SIZE}\n pool usage: {poolMemUsage / 1024}MiB\n" +
                $" index tex : {blockIndexTexMemUsage}MiB\n" +
                $"Memory:\n" +
                $" RAM : {GetProcessMemory() / 1024.0 / 1024:F0}MiB\n" +
                $" VRAM: {texVRAM / 1024}MiB\n";
            }

            //text.Resize(activeWidth, activeHeight);
            SetTextScale(3);

            // frame calculation
            frameTimes[frameIndex] = (float)args.Time;
            frameIndex = (frameIndex + 1) % MaxFrames;
            frameCountStored = Math.Min(frameCountStored + 1, MaxFrames);
            float[] sortedTimes = new float[frameCountStored];
            Array.Copy(frameTimes, sortedTimes, frameCountStored);
            Array.Sort(sortedTimes);
            float avgTime = sortedTimes.Average();

            int onePctIndex = (int)Math.Ceiling(0.99f * frameCountStored) - 1;
            onePctIndex = Math.Clamp(onePctIndex, 0, frameCountStored - 1);
            float low1Pct = sortedTimes[onePctIndex];

            int pointOnePctIndex = (int)Math.Ceiling(0.999f * frameCountStored) - 1;
            pointOnePctIndex = Math.Clamp(pointOnePctIndex, 0, frameCountStored - 1);
            float low01Pct = sortedTimes[pointOnePctIndex];


            int previous = giIndex;
            int current = 1 - giIndex;

            GL.BindTextureUnit(14, giHistoryHalfPrev);

            GL.BindFramebuffer(FramebufferTarget.Framebuffer, giFbo[current]);
            GL.BindTextureUnit(7, giHistory[previous]);

            GL.Clear(ClearBufferMask.ColorBufferBit);
            GL.UseProgram(program);
            GL.BindVertexArray(vao);

            iTime += (float)args.Time;
            GL.Uniform2(mainPassLoc["iResolution"], (float)activeWidth, (float)activeHeight);
            GL.Uniform1(mainPassLoc["iTime"], iTime);
            GL.Uniform3(mainPassLoc["uCamPos"], camPos);
            GL.Uniform3(mainPassLoc["uCamForward"], cameraForward);
            GL.Uniform3(mainPassLoc["uCamRight"], camRight);
            GL.Uniform3(mainPassLoc["uCamUp"], camUp);
            GL.Uniform1(mainPassLoc["uShaderConfig"], shaderConfig);

            float positionChange = (camPos - previousCamPos).Length;

            Matrix4 prevVP = previousViewProjection;
            Matrix4 currVP = GetViewProjection();


            float rotationChange =
                (1.0f - Math.Clamp(
                    Vector3.Dot(cameraForward, previousCamForward),
                    -1.0f,
                    1.0f
                )) * 1.0f;

            previousViewProjection = GetViewProjection();
            previousCamPos = camPos;
            previousCamForward = cameraForward;

            float cameraChange = Math.Clamp(
                positionChange / 0.75f + rotationChange,
                0.0f,
                1.0f
            );

            GL.DrawArrays(PrimitiveType.Triangles, 0, 3);



            // ====================
            // GI PASS (half res)
            // ====================
            GL.BindFramebuffer(FramebufferTarget.Framebuffer, giFboHalf);
            GL.Viewport(0, 0, activeWidth / 2, activeHeight / 2);
            GL.Clear(ClearBufferMask.ColorBufferBit);
            GL.UseProgram(giProgram);
            GL.BindVertexArray(vao);

            GL.Uniform2(giPassLoc["iResolution"], (float)activeWidth, (float)activeHeight);
            GL.Uniform1(giPassLoc["iTime"], iTime);
            GL.Uniform3(giPassLoc["uCamPos"], camPos);
            GL.Uniform3(giPassLoc["uCamForward"], cameraForward);
            GL.Uniform3(giPassLoc["uCamRight"], camRight);
            GL.Uniform3(giPassLoc["uCamUp"], camUp);
            GL.Uniform1(giPassLoc["uShaderConfig"], shaderConfig);
            GL.Uniform1(giPassLoc["uDeltaTime"], (float)args.Time);
            GL.UniformMatrix4(giPassLoc["uPrevViewProj"], false, ref prevVP);
            GL.UniformMatrix4(giPassLoc["uCurrViewProj"], false, ref currVP);

            // G-buffer inputs from main pass
            GL.BindTextureUnit(11, globalIlluminationTexture); // depth in .a (hit.dist / 2048.0)
            GL.BindTextureUnit(12, normalTexture);
            GL.BindTextureUnit(13, giHistoryHalfPrev);         // previous half-res GI for temporal


            GL.DrawArrays(PrimitiveType.Triangles, 0, 3);

            GL.Flush();
            GL.Finish();


            // ping-pong half-res GI textures
            (giHistoryHalf, giHistoryHalfPrev) = (giHistoryHalfPrev, giHistoryHalf);
            GL.NamedFramebufferTexture(giFboHalf, FramebufferAttachment.ColorAttachment0, giHistoryHalf, 0);

            // restore full-res viewport
            GL.Viewport(0, 0, activeWidth, activeHeight);

            // bind completed GI result for the denoiser
            GL.BindTextureUnit(14, giHistoryHalfPrev);

            // ====================
            // PASS 2: DENOISER
            // ====================
            GL.UseProgram(denoiserProgram);

            // also check the VAO is still bound

            GL.Uniform2(denoiserLoc["uResolution"], (float)activeWidth, (float)activeHeight);

            // always bind these — they don't change between passes
            GL.BindTextureUnit(1, albedoTexture);
            GL.BindTextureUnit(2, directTexture);
            GL.BindTextureUnit(3, normalTexture);
            GL.BindTextureUnit(4, giHistory[current]); // temporal GI from this frame's raytrace

            GL.Uniform3(denoiserLoc["uCamForward"], cameraForward);
            GL.Uniform3(denoiserLoc["uCamRight"], camRight);
            GL.Uniform3(denoiserLoc["uCamUp"], camUp);
            GL.Uniform1(denoiserLoc["uShaderConfig"], shaderConfig);

            int denoiseRead = 0;
            int denoiseWrite = 1;

            GL.Disable(EnableCap.DepthTest);

            for (int pass = 0; pass < 5; pass++)
            {
                bool isFinalPass = pass == 4;

                if (isFinalPass)
                    GL.BindFramebuffer(FramebufferTarget.Framebuffer, 0);
                else
                    GL.BindFramebuffer(FramebufferTarget.Framebuffer, denoiseFbo[denoiseWrite]);

                GL.Clear(ClearBufferMask.ColorBufferBit);
                GL.Disable(EnableCap.Blend);
                GL.ColorMask(true, true, true, true);

                // pass 0 reads raw GI, passes 1-4 read ping-pong, pass 5 reads last denoised output
                int sourceGI = pass == 0 ? giHistoryHalfPrev : denoiseGITex[denoiseRead];
                GL.BindTextureUnit(0, sourceGI);

                GL.Uniform1(denoiserLoc["uPass"], pass);
                GL.Uniform1(denoiserLoc["uStepSize"], pass < 32 ? (1 << pass) : 0);

                GL.DrawArrays(PrimitiveType.Triangles, 0, 3);

                if (!isFinalPass)
                {
                    denoiseRead = 1 - denoiseRead;
                    denoiseWrite = 1 - denoiseWrite;
                }
            }

            giIndex = current;

            float marginScaleX = (float)(GlyphPixelW + TextScale) / activeWidth;
            float marginScaleY = (float)(GlyphPixelH + TextScale * 2) / activeHeight;
            float textSize = textScale;

            string fpsString = $"FPS:\n" +
                $" {avgTime * 1000.0:0.00}ms\n" +
                $" avg : {1f / avgTime:F0}\n" +
                $" 1%  : {1f / low1Pct:F0}\n" +
                $" 0.1%: {1f / low01Pct:F0}\n";

            RenderText(fpsString, marginScaleX, marginScaleY, white);
            RenderText(data, marginScaleX, marginScaleY * 7, white);

            string pos = $"{Math.Round(camPos.X, 2)}, {Math.Round(camPos.Y, 2)}, {Math.Round(camPos.Z, 2)}";

            RenderText($"pos: {pos}", marginScaleX, marginScaleY * 24, white);
            RenderText("°", 0.5f, 0.5f, white);

            bool gi_enabled = ((shaderConfig & 0xf0000000u) >> 28) == 1u;
            int gi_samples = (int)((shaderConfig & 0x0f000000u) >> 24) + 1;
            int gi_range = (int)((shaderConfig & 0x000f0000u) >> 16) << 2;  // *4
            int max_steps = (int)(((shaderConfig & 0x00f00000u) >> 20) << 6) + 64;  // *64
            bool vsync = ((shaderConfig & 0x0000f000u) >> 12) == 1u;
            float exposure = (float)(((shaderConfig & 0x00000f00u) >> 8)) / 5.0f - 1.4f;

            last_blink += (float)args.Time;
            if (last_blink > 0.5f)
            {
                last_blink = 0;
                blink_state = !blink_state;
            }

            int real_sel = blink_state ? 0 : selection;

            RenderText($"Options:\n" +
                $"{(real_sel == 1 ? '>' : ' ')}GI         : {gi_enabled}\n" +
                $"{(real_sel == 2 ? '>' : ' ')}GI samples : {gi_samples}\n" +
                $"{(real_sel == 3 ? '>' : ' ')}GI range   : {gi_range}\n" +
                $"{(real_sel == 4 ? '>' : ' ')}MAX steps  : {max_steps}\n" +
                $"{(real_sel == 5 ? '>' : ' ')}VSYNC      : {vsync}\n" +
                $"{(real_sel == 6 ? '>' : ' ')}Exposure   : {exposure:F1}\n \n" +
                $" move speed : {speedMultiplier:F2}"
                ,
                marginScaleX, marginScaleY * 26, white);

            SwapBuffers();
        }

        protected override void OnUnload()
        {
            base.OnUnload();
            DisposeText();
        }
    }
}