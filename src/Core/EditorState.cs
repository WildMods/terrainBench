using System.Diagnostics;
using OpenTK.Mathematics;

namespace terrainBench.Core;

public class EditorState {
    public enum BootState {
        INIT, TILES_LOADING, SHOW_UPLOAD_MSG, LOAD_TERRAIN_TEXTURES, UPLOADING, DONE,
        FAILED,
    }
    
    public static string defaultWindowTitle = $"{AboutSelf.name} {AboutSelf.version}";
    public const string gpuUploadWindowTitle = "Uploading to GPU...";

    public string controlsInfo = @"
W, A, S, D
   => Move camera forward/left/backwards/right
Space, Shift
   => Move camera up/down
Hold Middle mouse button & drag
   => Rotate camera
Scroll
   => Change zoom (orbit mode only)
M
   => Change camera mode
            ";
    
    public string creditInfo = "Written by Torphedo & Ginger Chody";
    public string fieldName = "MainField";
    
    public BootState bootProgress = BootState.INIT;

    public Game game;
    public Cache cache = new();
    public TerrainScene tscb = new();
    public Graphics.TerrainRenderer terrain = new();
    public Brush brush = new();
    public Graphics.BrushRenderer brushRenderer = new();
    public Camera cam = new();
    public bool runRendererUpload = true;
    public bool runDownscaler = true;

    public HashSet<(Int32, LodComponent)> downscaleSet = new();

    // Asynchronously updated progress data
    public ProgressReport asyncLoadedTiles = new();
    public int uiTotalTiles = 18100;
    
    public void RendererUploadThread() {
        while (runRendererUpload) {
            var eyeWorld = new TerrainCoords.WorldPos(cam.eye());
            TerrainCoords.TileGrid8Pos eyeTile = eyeWorld;
            terrain.UpdateGPUTiles(cache, (Vector2i)eyeTile.xz.Truncate());
            Thread.Sleep(1);
        }
    }
    
    public void DownscalingThread() {
        const int interval = 1;
        while (runDownscaler) {
            bool workToDo;
            
            // Minimize locking by grabbing a single item to work on
            lock (downscaleSet) {
                workToDo = downscaleSet.Count > 0;
            }
            if (!workToDo) {
                Thread.Sleep(interval);
                continue;
            }

            Debug.Assert(workToDo);
            Int32 packed = 0;
            LodComponent c = LodComponent.hght;
            
            // Grab an item off the top
            lock (downscaleSet) {
                foreach (var item in downscaleSet) {
                    downscaleSet.Remove(item);
                    packed = item.Item1;
                    c = item.Item2;
                    break;
                }
            }

            var z = Profiler.BeginZone("Downscale single");
            ZOrder.UnpackIndex(packed, out var idx, out var lod);
            try {
                cache.DownscaleTileCascade(idx, lod, c);
            } catch (Exception e) {
                Console.WriteLine("Exception while downscaling: {0}", e.Message);
            }

            var curIdx = idx;
            for (int i = lod; i >= 0; i--) {
                terrain.ScheduleTileUpdate(curIdx, (byte)i, c, cache);
                curIdx >>= 2;
            }
            z.Dispose();
            Thread.Sleep(interval);
        }
        Console.WriteLine("Exiting downscaler thread.");
    }

    public bool ReloadFromHeightmap(string path) {
        // Clear GPU state except textures which don't change
        runRendererUpload = false;
        downscaleSet.Clear();
        Thread.Sleep(5); // Wait for renderer upload thread to exit
        terrain.UnloadTerrainTiles();
        
        // Load into a fresh cache
        cache.Clear();
        // Pass LOD -1 to auto-select
        cache.LoadFromImage(path, -1, asyncLoadedTiles);

        // Trigger a fresh bootup on the GL thread
        runRendererUpload = true;
        bootProgress = BootState.UPLOADING;
        return true;
    }

    public EditorState(string[] args) {
        var settings = new Settings.Settings("", "", "", "", "", "");
        settings = Settings.Settings.Load();
        bool wantOverride = args.Length >= 3;
        
        if (wantOverride) {
            settings.gameDir = args[0];
            settings.updateDir = args[1];
            settings.dlcDir = args[2];
            settings.modDir =  args.Length > 3 ? args[3] : "";
            settings.Save();
        }

        if (settings == null) {
            Console.WriteLine("Settings object is somehow null!");
        }

        if (settings.modDir != null) {
            if (settings.modDir.Length != 0 && !settings.modDir.IsWhiteSpace()) {
                Directory.CreateDirectory(settings.modDir);
            }
        } else {
            Console.WriteLine("Mod dir is somehow null, skipping");
        }
        
        bool valid = Settings.Settings.Validate(settings);
        if (!valid) {
            bootProgress = BootState.FAILED;
            Console.WriteLine("Boot failed because one or more game paths were invalid.");
        }

        Console.WriteLine("Base: '{0}'", settings.gameDir);
        Console.WriteLine("Update: '{0}'", settings.updateDir);
        Console.WriteLine("DLC: '{0}'", settings.dlcDir);
        Console.WriteLine("Mod folder: '{0}'", settings.modDir);
        game = new Game(settings.gameDir, settings.updateDir, settings.dlcDir, settings.modDir, fieldName);

        var localRes = Localization.Load();
        if (localRes.IsOk()) {
            GMsg.l = localRes.Unwrap();
        } else {
            var err = localRes.Err();
            Console.WriteLine("Failed to load localization file because: {0}", err.Message);
        }
    }
}
