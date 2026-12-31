using ImGuiNET;
using OpenTK.Graphics.OpenGL4;
using OpenTK.Mathematics;
using SDL3;
using System.Runtime.InteropServices;
using CommunityToolkit.HighPerformance;
using SNVector2 = System.Numerics.Vector2;

using terrainBench.Core;
using terrainBench.Graphics;
using static terrainBench.Core.EditorState.BootState;
namespace terrainBench.UI;

public class TerrainbenchWindow {
    public ImguiImplSDL3 sdlBackend;
    OpenGlFbo fbo = new();
    bool needResize = true;
    Vector2i newSize = new();
    
    
    bool showDemo = false;
    bool showAbout = false;
    bool showRingEditor = false;
    
    EditorState editor;
    public bool running = true;

    public TerrainbenchWindow(string[] args) 
    {
        editor = new(args);

        var tscbRes = editor.game.ReadFile($"Terrain/A/{editor.fieldName}.tscb");
        if (tscbRes.IsOk()) {
            using (Profiler.BeginZone("ParseTSCB")) {
                var tscbData = tscbRes.Unwrap().AsBytes();
                editor.tscb = TerrainSceneBinary.BuildManagedFromData(tscbData);
            }
        } else {
            Console.WriteLine("Failed to parse TSCB because: '{0}'", tscbRes.Err()?.Message);
        }
    }


    void UpdateLoadingStateMachine(EditorState ed, nint sdlWindow) {
        switch (ed.bootProgress) {
            case INIT:
                // Start terrain loading
                editor.bootProgress = TILES_LOADING;
                editor.asyncLoadedTiles.Max = 18100;
                Task.Run(delegate {
                    ed.cache.Load(ed.tscb, ed.game, ed.asyncLoadedTiles, ed.fieldName);
                    ed.bootProgress = SHOW_UPLOAD_MSG;
                });
                break;
            case TILES_LOADING:
                break; // Do nothing, loader will eventually advance to the next state
            case SHOW_UPLOAD_MSG:
                SDL.SetWindowTitle(sdlWindow, EditorState.gpuUploadWindowTitle);
                ed.bootProgress = LOAD_TERRAIN_TEXTURES;
                break;
            case LOAD_TERRAIN_TEXTURES:
                using (Profiler.BeginZone("R_LoadTerrainTextures")) {
                    if (!editor.terrain.LoadTerrainTextures(editor.game)) {
                        editor.bootProgress = FAILED;
                    }
                }
        
                ed.bootProgress = UPLOADING;
                break;
            case UPLOADING:
                using (Profiler.BeginZone("R_GLInit")) {
                    ed.terrain.LoadTerrainTiles(ed.cache);
                }

                ed.bootProgress = DONE;
                Task.Run(ed.RendererUploadThread);
                Task.Run(ed.DownscalingThread);

                SDL.SetWindowTitle(sdlWindow, EditorState.defaultWindowTitle);
                break;
        }
    }

    public void GLInit(nint sdlWindow) {
        ImGui.CreateContext();
        sdlBackend = new(sdlWindow);
        GL.DebugMessageCallback(DebugProcCallback, IntPtr.Zero);
        GL.Enable(EnableCap.DebugOutput);
        GL.Enable(EnableCap.DebugOutputSynchronous);

        ImGuiIOPtr io = ImGui.GetIO();
        io.ConfigFlags |= ImGuiConfigFlags.NavEnableKeyboard;
        io.ConfigFlags |= ImGuiConfigFlags.NavEnableGamepad;
        io.ConfigFlags |= ImGuiConfigFlags.DockingEnable;
        io.ConfigFlags |= ImGuiConfigFlags.ViewportsEnable;
        io.FontGlobalScale = 1f;
        io.Fonts.AddFontFromFileTTF("ProFontIIx.ttf", 32f);

        ImGui.StyleColorsDark();

        ImGuiStylePtr style = ImGui.GetStyle();
        if ((io.ConfigFlags & ImGuiConfigFlags.ViewportsEnable) != 0)
        {
            style.WindowRounding = 0.0f;
            style.Colors[(int)ImGuiCol.WindowBg].W = 1.0f;
        }

        ImguiImplOpenGL3.Init();
        
        var s = ImGui.GetStyle();
        s.CellPadding += new SNVector2(0, 1.0f);
        s.ItemSpacing += new SNVector2(5.0f, 2.0f);
        s.ItemInnerSpacing += new SNVector2(5.0f, 0.0f);
        s.GrabRounding = s.FrameRounding = 6.0f;
        s.WindowRounding = s.FrameRounding;

        // Swap most colors to be green-ish instead of blue-ish
        var skipList = new ImGuiCol[]{
            ImGuiCol.PlotHistogram, ImGuiCol.PlotHistogramHovered,
            ImGuiCol.PlotLinesHovered, ImGuiCol.DragDropTarget
        };
        for (int i = 0; i < s.Colors.Count; i++) {
            if (skipList.Contains((ImGuiCol)i)) {
                continue;
            }
            
            (s.Colors[i].Y, s.Colors[i].Z) = (s.Colors[i].Z, s.Colors[i].Y);
        }

        GL.Enable(EnableCap.CullFace);
        GL.CullFace(TriangleFace.Back);
        
        fbo.GLInit();
        SDL.GetWindowSize(sdlWindow, out var width, out var height);
        // The auto resizing code will use this new size later on
        newSize = new(width, height);
        
        editor.terrain.GLInit(editor);
        editor.brushRenderer.GLInit(editor.brush);
    }

    void AboutMenu() {
        if (!showAbout) {
            return;
        }
        if (ImGui.Begin(GMsg.l.menus.about)) {
            ImGui.Text(AboutSelf.AboutText());

            var glVersion = GL.GetString(StringName.Version);
            var glVendor = GL.GetString(StringName.Vendor);
            var glslVersion = GL.GetString(StringName.ShadingLanguageVersion);
            var glRenderer = GL.GetString(StringName.Renderer);
            ImGui.Text($"\nGL Version: {glVendor} {glVersion}\nGLSL Version: {glslVersion}\nRenderer: {glRenderer}\n\n");
            ImGui.End();
        }
    }

    /// <summary>
    /// ImGui component for a non-editable text display with a button
    /// to pick a folder in the OS file picker
    /// </summary>
    bool PickablePath(string label, ref string txt) {
        ImGui.Text(String.Format("{0}: {1}", label, txt));
        ImGui.SameLine();
        if (ImGui.Button($"Select##{label}")) {
            var res = NativeFileDialogSharp.Dialog.FolderPicker();
            if (res.IsOk) {
                txt = res.Path;
                return true;
            }
        }

        return false;
    }

    bool EditTerrainRing(TerrainRenderer.TileRegion ring) {
        bool res = false;
        ImGui.Text($"'{ring.name}', max LOD {ring.maxLOD}");
        
        res |= ImGui.Checkbox("Enable ring", ref ring.enabled);
        res |= ImGui.SliderInt("Inner radius", ref ring.minDist, 0, 256);
        res |= ImGui.SliderInt("Outer radius", ref ring.maxDist, ring.minDist, 256);

        return res;
    }
    
    void Update(double delta, nint sdlWindow) {
        UpdateLoadingStateMachine(editor, sdlWindow);
        ImGui.DockSpaceOverViewport();
        
        // Pixels can be 2 or 4 bytes, so we use an average of 3 bytes
        var bytesPerTile = ZOrder.GRID_SIZE * ZOrder.GRID_SIZE * 3;
        var bytesPerGB = (long)Math.Pow(1000, 3);
        var loadedGB = ((long)editor.asyncLoadedTiles.Value * bytesPerTile) / (float)bytesPerGB;
        var totalGB = ((long)editor.asyncLoadedTiles.Max * bytesPerTile) / (float)bytesPerGB;
        var percent = editor.asyncLoadedTiles.Percent * 100f;
        var progressText = String.Format("Loaded {0:F1}/{2:F1}GB ({1:F0}%)", loadedGB, percent, totalGB);
        
        Vector2 fbStart = new();
        Vector2 fbDisplayedSize = new();
        bool temp = false;
        bool shouldClose =  ImGui.IsKeyDown(ImGuiKey.LeftCtrl) && ImGui.IsKeyDown(ImGuiKey.Q);
        bool shouldSave  =  ImGui.IsKeyDown(ImGuiKey.LeftCtrl) && ImGui.IsKeyDown(ImGuiKey.S);
        bool shouldImportHeightmap = false;
        bool isViewportActive = false;

        var msg = GMsg.l;
        if (ImGui.Begin("Terrain Workbench", ref temp, ImGuiWindowFlags.MenuBar)) {
            if (ImGui.BeginMenuBar()) {
                if (ImGui.BeginMenu(msg.menus.file)) {
                    shouldImportHeightmap = ImGui.MenuItem(msg.menus.fileImportHeightmap);
                    shouldSave |= ImGui.MenuItem(msg.std.save, "Ctrl-S");
                    shouldClose |= ImGui.MenuItem(msg.std.quit, "Ctrl-Q");
                    ImGui.EndMenu();
                }
                if (ImGui.BeginMenu(msg.menus.camera)) {
                    editor.cam.ImGuiEdit();
                    ImGui.EndMenu();
                }
                if (ImGui.BeginMenu(msg.menus.brush)) {
                    if (editor.brush.ImGuiEdit()) {
                        editor.brushRenderer.UploadBrushStrengthTex(editor.brush);
                    }
                    editor.brushRenderer.ImGuiShowBrushTex(editor.brush);
                    ImGui.EndMenu();
                }
                
                if (ImGui.BeginMenu(msg.menus.render)) {
                    ImGui.Checkbox(msg.menus.ringSettings, ref showRingEditor);
                    ImGui.Checkbox(msg.menus.wireframeMode, ref editor.terrain.wireframe);
                    ImGui.EndMenu();
                }
                if (ImGui.BeginMenu(msg.menus.settings)) {
                    if (PickablePath("Base game folder", ref editor.game._basePath)) {
                        var s = Settings.Settings.Load();
                        s.gameDir = editor.game._basePath;
                        s.Save();
                    }
                    if (PickablePath("Update folder", ref editor.game._updatePath)) {
                        var s = Settings.Settings.Load();
                        s.updateDir = editor.game._updatePath;
                        s.Save();
                    }
                    if (PickablePath("DLC folder", ref editor.game._dlcPath)) {
                        var s = Settings.Settings.Load();
                        s.dlcDir = editor.game._dlcPath;
                        s.Save();
                    }
                    if (PickablePath("Mod folder", ref editor.game.modPath)) {
                        var s = Settings.Settings.Load();
                        s.modDir = editor.game.modPath;
                        s.Save();
                    }
                    ImGui.EndMenu();
                }
                
                if (ImGui.BeginMenu(msg.menus.help)) {
                    if (ImGui.MenuItem(msg.menus.about)) {
                        showAbout = !showAbout;
                    }
                    if (ImGui.MenuItem(msg.menus.showDemo)) {
                        // TODO: There's a MenuItem overload for this, just dont know how the bindings expose it.
                        showDemo = !showDemo;
                    }
                    ImGui.EndMenu();
                }

                ImGui.ProgressBar(percent / 100f, new SNVector2(), progressText);
                ImGui.EndMenuBar();
            }

            
            fbStart = (Vector2)ImGui.GetCursorScreenPos();
            fbDisplayedSize = (Vector2)ImGui.GetContentRegionAvail();
            ImGui.Image(fbo.colorTexture, (SNVector2)fbDisplayedSize, new SNVector2(0, 1), new SNVector2(1, 0));
            
            // IsItemHovered() will trip for our image even when in a menu or
            // other window. We use an invisible button triggered on mouse
            // inputs to silence mouse events instead.
            ImGui.SetCursorPos((SNVector2)fbStart);
            ImGui.InvisibleButton("viewport active checker", (SNVector2)fbDisplayedSize, ImGuiButtonFlags.MouseButtonMask);
            
            isViewportActive = ImGui.IsItemActive();
        }
        ImGui.End();

        if (showDemo) {
            ImGui.ShowDemoWindow();
        }
        AboutMenu();
        
        if (shouldSave) {
            editor.cache.WriteAllTiles(editor.game.modPath, true, CsOead.Endianness.Big, editor.fieldName);
        }

        if (shouldClose) {
            running = false;
        }

        if (shouldImportHeightmap) {
            var filters = "png,jpeg,webp,heif,heic,avif,jpegxl,jxl,ktx,ktx2,astc,bmp,pkm";
            var res = NativeFileDialogSharp.Dialog.FileOpen(filters);
            if (res.IsOk) {
                editor.ReloadFromHeightmap(res.Path);
            }
        }
        
        editor.cam.aspect = (float)fbo.Size.X / (float)fbo.Size.Y;

        bool shouldUseMouse = isViewportActive;
        bool shouldUseKeyboard = true;
        if (shouldUseKeyboard) {
            editor.cam.update(sdlBackend, delta);

            // When the pen is up (i.e. clicks can only come from
            // non-pressure-sensitve sources), treat it as full pressure
            var pressure = sdlBackend.penDown ? sdlBackend.GetPenAxis(SDL.PenAxis.Pressure) : 1f;
            editor.brush.UpdateFromInput(sdlBackend, pressure);
        }

        
        if (editor.bootProgress != DONE) {
            // Everything beyond this point relies on terrain data being loaded
            return;
        }

        if (showRingEditor) {
            ImGui.Begin(msg.menus.ringSettings);
            if (ImGui.BeginTabBar("Ring Editor tab bar")) {
                for (int i = 0; i < editor.terrain.rings.Count; i++) {
                    var ring = editor.terrain.rings[i];
                    if (ImGui.BeginTabItem($"Ring {i}")) {
                        EditTerrainRing(ring);
                        ImGui.EndTabItem();
                    }
                }
                ImGui.EndTabBar();
            }

            ImGui.End();
        }
        

        // Update state, apply edits, etc.
        Vector2 mouseVec;
        { // This scope is just to hide some temp variables from the outer scope
            SDL.GetMouseState(out var x, out var y);
            // TODO: Do we want GetWindowSize() or GetWindowSizeInPixels()?
            // They differ on high DPI displays, just need to figure out what
            // coordinate space the mouse coordinates are in.
            SDL.GetWindowSize(sdlWindow, out var screenX, out var screenY);
            
            mouseVec = new Vector2(x, y);
            var sizeDiff = new Vector2(screenX, screenY) - fbDisplayedSize;
            mouseVec -= sizeDiff;
        }

        var ray = Raycast.ScreenToRay(mouseVec, editor.cam.proj_matrix(), editor.cam.view_matrix(), fbDisplayedSize, new(), true);
        
        TerrainCoords.WorldPos eyeWorld = new(editor.cam.eye());
        TerrainCoords.TileGrid8Pos eyeTile = eyeWorld;
        var dir = ray.Dir;
        var r = Raycast.RaycastTerrain(editor.cache, eyeTile, dir, 32);
        if (r.IsOk()) {
            var pp = r.Unwrap();
            TerrainCoords.WorldPos wp = pp;
            
            editor.brush.center = pp;
        }

        bool leftPress  = shouldUseMouse && ImGui.IsMouseDown(ImGuiMouseButton.Left);
        bool rightPress = shouldUseMouse && ImGui.IsMouseDown(ImGuiMouseButton.Right);
        if (leftPress || rightPress) {
            var updatedTiles = editor.brush.ApplyToTiles(editor.cache, editor.terrain.lodCoverage, 1f);

            // Have the full-detail tiles updated with the renderer immediately
            foreach (var packed in updatedTiles) {
                ZOrder.UnpackIndex(packed, out var idx, out var lod);
                editor.terrain.ScheduleTileUpdate(idx, lod, editor.brush.target, editor.cache);
            }

            // Submit the edited tiles for async downscaling, which automatically
            // updates the lower-res tiles with the renderer
            lock (editor.downscaleSet) {
                foreach (var packed in updatedTiles) {
                    editor.downscaleSet.Add((packed, editor.brush.target));
                }
            }
        }
    }

    public void OnRenderFrame(double delta, nint sdlWindow) {
        Profiler.EmitFrameMark();

        ImguiImplOpenGL3.NewFrame();
        sdlBackend.NewFrame();
        ImGui.NewFrame();
        
        using (Profiler.BeginZone("Update")) {
            Update(delta, sdlWindow);
        }

        if (needResize) {
            fbo.Resize(newSize);
        }

        using (Profiler.BeginZone("Main Render")) {
            fbo.Bind();
            GL.Enable(EnableCap.DepthTest);
            GL.ClearColor(new Color4(0.2f, 0.3f, 0.3f, 1.0f));
            GL.Clear(ClearBufferMask.ColorBufferBit | ClearBufferMask.DepthBufferBit | ClearBufferMask.StencilBufferBit);

            if (editor.bootProgress == DONE) {
                var eyeWorld = new TerrainCoords.WorldPos(editor.cam.eye());
                TerrainCoords.TileGrid8Pos eyeTile = eyeWorld;

                var projT = editor.cam.proj_matrix();
                var viewT = editor.cam.view_matrix();
                editor.terrain.Render(projT, viewT, eyeWorld);

                var textures = new int[2];
                GL.GenTextures(2, textures);

                var fmt = PixelInternalFormat.CompressedRgbS3tcDxt1Ext;
                var target = TextureTarget.Texture2D;
                var texArray = editor.terrain.terrainTexArray;
                GL.TextureView(textures[0], target, texArray, fmt, 0, 1, editor.brush.textureIndices[0], 1);
                GL.TextureView(textures[1], target, texArray, fmt, 0, 1, editor.brush.textureIndices[1], 1);

                editor.brushRenderer.radius = editor.brush.effectiveRadius() * TerrainCoords.PixelToWorldScale;
                editor.brushRenderer.Draw(editor.brush, projT, viewT, textures[0], textures[1]);
                GL.DeleteTextures(2, textures);
            }
            fbo.Unbind();
        }

        using (Profiler.BeginZone("ImGui Render")) {
            ImGui.Render();
            GL.ClearColor(new Color4(0.2f, 0.3f, 0.3f, 1.0f));
            GL.Clear(ClearBufferMask.ColorBufferBit | ClearBufferMask.DepthBufferBit | ClearBufferMask.StencilBufferBit);
            ImguiImplOpenGL3.RenderDrawData(ImGui.GetDrawData());

            if (ImGui.GetIO().ConfigFlags.HasFlag(ImGuiConfigFlags.ViewportsEnable)) {
                ImGui.UpdatePlatformWindows();
                ImGui.RenderPlatformWindowsDefault();
            }
        }

        sdlBackend.InputNewFrame();
    }

    public void OnResize(Vector2i size) {
        // We do this indirectly in case this is called from another thread
        // (which doesn't have a GL context)
        newSize = size;
        needResize = true;
    }

    public void OnClosed() {
        fbo.Dispose();
        editor.terrain.GLUninit();
        editor.brushRenderer.GLUninit();
        ImguiImplOpenGL3.Shutdown();
        sdlBackend.Dispose();
    }

    // OpenGL debug logger callback
    public readonly static DebugProc DebugProcCallback = Window_DebugProc;
    private static void Window_DebugProc(DebugSource source, DebugType type, int id, DebugSeverity severity, int length, IntPtr messagePtr, IntPtr userParam)
    {
        string message = Marshal.PtrToStringAnsi(messagePtr, length);

        bool showMessage = true;

        switch (source)
        {
            case DebugSource.DebugSourceApplication:
                showMessage = false;
                break;
            case DebugSource.DontCare:
            case DebugSource.DebugSourceApi:
            case DebugSource.DebugSourceWindowSystem:
            case DebugSource.DebugSourceShaderCompiler:
            case DebugSource.DebugSourceThirdParty:
            case DebugSource.DebugSourceOther:
            default:
                showMessage = true;
                break;
        }

        if (showMessage)
        {
            switch (severity)
            {
                case DebugSeverity.DontCare:
                    Console.WriteLine($"[DontCare] [{source}] {message}");
                    break;
                case DebugSeverity.DebugSeverityNotification:
                    // Console.WriteLine($"Notification: [{source}] {message}");
                    break;
                case DebugSeverity.DebugSeverityHigh:
                    Console.Error.WriteLine($"Error: [{source}] {message}");
                    break;
                case DebugSeverity.DebugSeverityMedium:
                    Console.WriteLine($"Warning: [{source}] {message}");
                    break;
                case DebugSeverity.DebugSeverityLow:
                    Console.WriteLine($"Info: [{source}] {message}");
                    break;
                default:
                    Console.WriteLine($"[default] [{source}] {message}");
                    break;
            }
        }
    }
}
