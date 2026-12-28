using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using System.Collections.Generic;
using CancellationToken = System.Threading.CancellationToken;
using System.Threading.Tasks;

internal static class PixelWork
{
    // Keep tiny edits local. Larger jobs use the available logical processors,
    // subject to a per-job scratch budget for memory-intensive filters.
    internal static ParallelOptions Options(int width, int height, CancellationToken token,
        int pixelsPerWorker = 16384, long scratchBytes = 0)
    {
        long workers = Math.Min(Environment.ProcessorCount, (long)width * height / pixelsPerWorker);
        if (scratchBytes > 0) workers = Math.Min(workers, (256L << 20) / scratchBytes);
        return new ParallelOptions { CancellationToken = token, MaxDegreeOfParallelism = (int)Math.Max(1, workers) };
    }

    internal static void Blocks(int width, int height, Action<int, int> process,
        CancellationToken token = default(CancellationToken), int pixelsPerWorker = 65536)
    {
        token.ThrowIfCancellationRequested();
        if (height <= 1 || (long)width * height < 2L * pixelsPerWorker)
        {
            process(0, height);
            return;
        }
        var options = Options(width, height, token, pixelsPerWorker);
        int blocks = Math.Min(height, options.MaxDegreeOfParallelism);
        if (blocks <= 1) { process(0, height); return; }
        Parallel.For(0, blocks, options, i =>
            process((int)((long)i * height / blocks), (int)((long)(i + 1) * height / blocks)));
    }
}

internal static class EditorTaskbar
{
    private static readonly Guid AppModel = new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3");
    internal const string AppId = "HighExistentialHeretic.Sindri";

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct PropertyKey
    {
        internal Guid Format;
        internal uint Id;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyValue
    {
        internal ushort Type, Reserved1, Reserved2, Reserved3;
        internal IntPtr Text;
        internal IntPtr Padding;
    }

    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IWindowPropertyStore
    {
        void GetCount(out uint count);
        void GetAt(uint index, out PropertyKey key);
        void GetValue(ref PropertyKey key, out PropertyValue value);
        void SetValue(ref PropertyKey key, ref PropertyValue value);
        void Commit();
    }

    [DllImport("shell32.dll")]
    private static extern int SHGetPropertyStoreForWindow(IntPtr window, ref Guid iid,
        [MarshalAs(UnmanagedType.Interface)] out IWindowPropertyStore store);

    internal static void Apply(IntPtr window, string root)
    {
        string launcher = Path.Combine(root, "Sindri.exe");
        // A portable editor without a permanent launcher keeps the normal window icon.
        if (!File.Exists(launcher) || !File.Exists(Path.Combine(root, "Sindri.vbs"))) return;
        string icon = Path.Combine(root, ".sindri-checkout", "Sindri.ico");
        if (!File.Exists(icon)) icon = Path.Combine(root, "Sindri.ico");

        IWindowPropertyStore store;
        Guid iid = typeof(IWindowPropertyStore).GUID;
        if (SHGetPropertyStoreForWindow(window, ref iid, out store) < 0 || store == null) return;
        try
        {
            Set(store, 2, "\"" + launcher + "\"");
            if (File.Exists(icon)) Set(store, 3, icon + ",0");
            Set(store, 4, "Sindri");
            // Setting the ID last tells the shell the relaunch properties are ready.
            Set(store, 5, AppId);
        }
        catch (COMException) { }
        finally { Marshal.ReleaseComObject(store); }
    }

    private static void Set(IWindowPropertyStore store, uint id, string text)
    {
        var key = new PropertyKey { Format = AppModel, Id = id };
        var value = new PropertyValue { Type = 31, Text = Marshal.StringToCoTaskMemUni(text) };
        try { store.SetValue(ref key, ref value); }
        finally { Marshal.FreeCoTaskMem(value.Text); }
    }
}

internal sealed partial class SindriWindow : EditorScaledForm, IMessageFilter
{
    private readonly CanvasView preview = new CanvasView();
#if PORTABLE
    private readonly string installationFolder = AppDomain.CurrentDomain.BaseDirectory;
#else
    private readonly string installationFolder = Environment.CurrentDirectory;
#endif
    private readonly ToolStripStatusLabel status = new ToolStripStatusLabel("Open an image to start editing.");
    private readonly ToolStripMenuItem save, saveAs, copy, exportOptions, quickExport, fit, actualSize, resizeCanvas;
    private Bitmap Image { get { return (Bitmap)preview.Image; } }
    private string imageName, sourcePath;
    private bool dirty;

    [STAThread]
    private static void Main()
    {
        EnablePhysicalPixels();
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        InterfaceTheme theme;
        Color fontColor = InterfaceTextPreference.Load(InterfaceTextPreference.DefaultPath, out theme);
        EditorTheme.UseTheme(theme, fontColor, null);
        DisplayScalePreference.Percent = DisplayScalePreference.Load(DisplayScalePreference.DefaultPath);
        string openPath = Environment.GetEnvironmentVariable("SINDRI_OPEN_IMAGE");
        Environment.SetEnvironmentVariable("SINDRI_OPEN_IMAGE", null);
        string updateWorkspace = Environment.GetEnvironmentVariable(UpdateWorkspaceVariable);
        Environment.SetEnvironmentVariable(UpdateWorkspaceVariable, null);
        ProcessStartInfo restart;
        using (var window = new SindriWindow())
        {
            window.startupImagePath = openPath;
            window.startupUpdateWorkspace = updateWorkspace;
            Application.Run(window);
            restart = window.updateRestart;
        }
        if (restart == null) return;
        try
        {
            using (Process child = Process.Start(restart))
                if (child == null) throw new InvalidOperationException("The update launcher did not start.");
        }
        catch (Exception error)
        {
            SindriNotice.ShowMessage(null, "Sindri Update",
                "Could not start the updater. Reopen Sindri to recover your workspace. " + error.Message);
        }
    }

    [DllImport("user32.dll")]
    private static extern bool SetProcessDpiAwarenessContext(IntPtr context);

    [DllImport("user32.dll")]
    private static extern bool SetProcessDPIAware();

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        EditorTheme.UseDarkCaption(Handle);
        EditorTaskbar.Apply(Handle, installationFolder);
        Application.AddMessageFilter(this);
    }

    protected override void OnHandleDestroyed(EventArgs e)
    {
        Application.RemoveMessageFilter(this);
        base.OnHandleDestroyed(e);
    }

    bool IMessageFilter.PreFilterMessage(ref Message message)
    {
        // Guard input immediately, even when a short stroke never shows the busy UI.
        if (brushBusyDelay.Enabled && ((message.Msg >= 0x201 && message.Msg <= 0x20E) ||
            message.Msg == 0x100 || message.Msg == 0x104))
        {
            for (Control source = Control.FromChildHandle(message.HWnd); source != null; source = source.Parent)
                if (source == toolOptions || source == layerTree || source == documentTabs || source == layerAppearance ||
                    source == toolRail || source == layerActions || source == adjustmentActions || source == propertiesActions)
                    return true;
        }
        const int systemKeyDown = 0x0104, systemKeyUp = 0x0105, mouseWheel = 0x020A;
        if (message.Msg == mouseWheel) return RedirectCanvasSizeWheel(message, ModifierKeys);
        if (message.Msg != systemKeyDown && message.Msg != systemKeyUp) return false;

        Keys key = (Keys)message.WParam.ToInt32();
        if (key != Keys.Menu && key != Keys.LMenu && key != Keys.RMenu) return false;

        // Skip menu activation without changing the modifier state read by canvas tools.
        Control target = Control.FromChildHandle(message.HWnd);
        if (target == null || target.FindForm() != this) return false;
        RefreshCanvasStatus(message.Msg == systemKeyDown ? ModifierKeys | Keys.Alt : ModifierKeys & ~Keys.Alt);
        return true;
    }

    private bool RedirectCanvasSizeWheel(Message message, Keys modifiers)
    {
        if ((modifiers & Keys.Alt) == 0 || !preview.Visible || !preview.IsHandleCreated) return false;
        Control target = Control.FromChildHandle(message.HWnd);
        if (target == null || target == preview || target.FindForm() != this) return false;

        // Some Windows wheel routing settings send the message to the focused control instead.
        long point = message.LParam.ToInt64();
        var screen = new Point(unchecked((short)point), unchecked((short)(point >> 16)));
        if (!preview.ClientRectangle.Contains(preview.PointToClient(screen))) return false;
        return preview.TryResizeToolWithWheel(unchecked((short)(message.WParam.ToInt64() >> 16)));
    }

    private static void EnablePhysicalPixels()
    {
        try
        {
            // DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2 keeps 100% in physical pixels.
            if (SetProcessDpiAwarenessContext(new IntPtr(-4))) return;
        }
        catch (EntryPointNotFoundException) { }
        SetProcessDPIAware();
    }

    internal bool ResizingWindow { get; private set; }
    private bool movingOrSizing;

    protected override void OnResize(EventArgs e)
    {
        // Docked child controls resize inside base.OnResize, before SizeChanged fires.
        if (movingOrSizing) ResizingWindow = true;
        base.OnResize(e);
    }

    private SindriWindow()
    {
        Text = "Sindri";
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(1240, 780);
        MinimumSize = new Size(830, 555);
        ResizeBegin += delegate { movingOrSizing = true; };
        ResizeEnd += delegate {
            movingOrSizing = false;
            if (!ResizingWindow) return;
            ResizingWindow = false;
            // Rebuild the final window-aligned texture and canvas caches once.
            Invalidate(true);
        };
        EditorTheme.ApplySurface(this, EditorTheme.Edge);
        ForeColor = EditorTheme.Ink;
        KeyPreview = true;
        brushBusyDelay.Tick += delegate
        {
            brushBusyDelay.Stop();
            if (bulkRunning && !endingWorkspace) ShowBrushBusy(ActiveTool.ToString());
        };
        nudgeTimer.Tick += delegate { RunFileAction(() => { }); };
        paintLineTimer.Tick += delegate
        {
            paintLineTimer.Stop();
            if (paintLineWaiting && paintLineStart.HasValue && drawingDrag) RunFileAction(PaintLine);
        };
        airbrushTimer.Tick += delegate
        {
            if (drawingDrag && ActiveTool == CanvasTool.Brush && brushSettings.Airbrush && paintSamples.Count != 0)
            {
                PaintSample last = paintSamples[paintSamples.Count - 1];
                AddPaintSample(new PaintSample(last.Position, last.Pressure, true), false);
            }
        };

        var menu = new CenteredUpdateMenuStrip { Renderer = EditorTheme.Renderer, Padding = new Padding(6, 2, 6, 2) };
        var file = new ToolStripMenuItem("&File");
        AddCommand(file, "&Open", Keys.Control | Keys.O, () => OpenImage(false));
        AddCommand(file, "&Import", Keys.Control | Keys.I, () => OpenImage(true));
        file.DropDownItems.Add(new ToolStripSeparator());
        save = AddCommand(file, "&Save", Keys.Control | Keys.S, () => SaveImage(false));
        saveAs = AddCommand(file, "Save &As", Keys.Control | Keys.Shift | Keys.S, () => SaveImage(true));
        exportOptions = AddCommand(file, "&Export", Keys.Control | Keys.Shift | Keys.E, ExportImage);
        quickExport = AddCommand(file, "&Quick Export", Keys.None, QuickExport);
        var edit = new ToolStripMenuItem("&Edit");
        cut = AddCommand(edit, "Cu&t Selected Pixels", Keys.Control | Keys.X, CutSelectedPixels);
        copy = AddCommand(edit, "&Copy image", Keys.Control | Keys.C, CopyImage);
        deleteSelection = AddCommand(edit, "&Delete Selected Pixels", Keys.Delete, DeleteSelectedPixels);
        AddCommand(edit, "&Paste image", Keys.Control | Keys.V, PasteImage);
        edit.DropDownItems.Add(new ToolStripSeparator());
        var settings = new ToolStripMenuItem("&Settings");
        AddCommand(settings, "&UI", Keys.None, EditInterfaceSettings);
        var themes = new ToolStripMenuItem("&Themes");
        foreach (var preset in InterfaceTheme.Presets)
        {
            var option = AddCommand(themes, preset.Name, Keys.None, delegate {
                if (preset == EditorTheme.Current) return;
                InterfaceTextPreference.Save(InterfaceTextPreference.DefaultPath, preset.DefaultInk, preset);
                EditorTheme.UseTheme(preset, preset.DefaultInk, this);
            });
            themes.DropDownOpening += delegate { option.Checked = preset == EditorTheme.Current; };
        }
        settings.DropDownItems.Add(themes);
        AddCommand(settings, "&Display", Keys.None, EditDisplaySettings);
        AddCommand(settings, "&Keyboard Shortcuts", Keys.None, ShowKeyboardShortcuts);
        edit.DropDownItems.Add(settings);
        var view = new ToolStripMenuItem("&View");
        fit = AddCommand(view, "&Fit to window", Keys.Control | Keys.D0, () => preview.SetFit(true));
        actualSize = AddCommand(view, "&Actual pixels (100%)", Keys.Control | Keys.D1, () => preview.SetFit(false));
        var canvas = new ToolStripMenuItem("&Canvas");
        resizeCanvas = AddCommand(canvas, "&Resize canvas", Keys.None, ResizeCanvas);
        AddCommand(canvas, "Adapt canvas to layer", Keys.None, AdaptCanvasToLayer);
        menu.Items.AddRange(new ToolStripItem[] { file, edit, view, canvas, CreateSelectionMenu(), CreateTextMenu(), CreateTransformMenu(), CreateAdjustmentsMenu(), CreateFiltersMenu(), CreateLayerMenu(), CreateColorMenu() });
        menu.ItemAdded += delegate(object sender, ToolStripItemEventArgs e)
        {
            if (e.Item is ToolStripMenuItem) e.Item.Padding = new Padding(6, 1, 6, 1);
        };
        foreach (ToolStripMenuItem item in menu.Items) item.Padding = new Padding(6, 1, 6, 1);
        var update = new ToolStripMenuItem("Update") { Padding = new Padding(17, 4, 17, 4),
            ToolTipText = "Check GitHub, update, and reopen Sindri" };
        update.Click += delegate { RequestUpdate(); };
        menu.AddUpdateButton(update);
        MainMenuStrip = menu;
        InitializeWorkflow(file, edit);

        InitializeSelectionTools();

        var footer = new StatusStrip { Renderer = EditorTheme.Renderer, SizingGrip = false };
        footer.Items.Add(status);
        ConfigureWorkStatus(footer);

        preview.Dock = DockStyle.Fill;
        preview.BackColor = EditorTheme.Canvas;
        preview.ViewChanged += delegate { if (!endingWorkspace) UpdateCanvasStatus(); };
        preview.HasEditingGesture = () => draggingCrop || selecting || drawingDrag || textDrag;
        preview.DrawingShapeGesture = () => drawingDrag && !resizingBrush && IsShapeTool(ActiveTool);
        preview.ResizeToolWithWheel = ResizeActiveToolWithWheel;
        KeyDown += delegate(object sender, KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Space && preview.Focused) { preview.SetSpacePressed(true); e.Handled = true; }
            if (e.KeyCode == Keys.ShiftKey)
            {
                UpdateSelectionCursor(ModifierKeys | Keys.Shift);
                RefreshConstraint(ModifierKeys | Keys.Shift);
            }
            SelectionKeys(e);
        };
        KeyUp += delegate(object sender, KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Space) preview.SetSpacePressed(false);
            if (e.KeyCode == Keys.ShiftKey)
            {
                UpdateSelectionCursor(ModifierKeys & ~Keys.Shift);
                RefreshConstraint(ModifierKeys & ~Keys.Shift);
            }
        };
        Deactivate += delegate
        {
            if (endingWorkspace) return;
            preview.SetSpacePressed(false);
            preview.CancelPan();
            preview.SetSelectionModeCursor(SelectionMode.New);
            CancelSelectionGesture();
        };
        preview.LostFocus += delegate
        {
            preview.SetSpacePressed(false);
            // Whatever takes the focus must see the finished move.
            if (!nudge.IsEmpty && !endingWorkspace) RunFileAction(() => { });
        };
        Shown += delegate { preview.Focus(); };
        AllowDrop = true;
        DragEnter += PreviewDragEnter;
        DragDrop += PreviewDragDrop;
        preview.AllowDrop = true;
        preview.DragEnter += PreviewDragEnter;
        preview.DragDrop += PreviewDragDrop;
        FormClosing += delegate(object sender, FormClosingEventArgs e) { CloseWorkspace(e); };
        var workspace = new Panel { Dock = DockStyle.Fill };
        EditorTheme.ApplySurface(workspace, EditorTheme.Canvas);
        workspace.Controls.Add(preview);
        AddStartActions(workspace);
        workspace.Controls.Add(documentTabs);
        Controls.Add(CreateEditorBody(workspace));
        Controls.Add(footer);
        Controls.Add(menu);
        UpdateStatus();
    }

    private ToolStripMenuItem AddCommand(ToolStripMenuItem parent, string label, Keys shortcut, Action action)
    {
        var item = new ToolStripMenuItem(label) { ShortcutKeys = shortcut };
        item.Click += delegate { RunFileAction(action); };
        parent.DropDownItems.Add(item);
        return item;
    }

    private Panel CreateEditorBody(Panel workspace)
    {
        var viewport = new BufferedPanel { Dock = DockStyle.Fill, AutoScroll = true };
        var body = new Panel();
        Control inspector = CreateLayersPanel(), options = CreateToolOptions(), rail = CreateToolRail();
        body.Controls.Add(workspace);
        body.Controls.Add(inspector);
        body.Controls.Add(options);
        body.Controls.Add(rail);
        viewport.Controls.Add(body);
        ResizeSurface live = null;

        // A small screen can scroll the docked workspace without compressing or overlapping the scaled panels.
        Action layout = delegate
        {
            if (live != null) return;
            int required = inspector.Width + options.Width + rail.Width + EditorUiLayout.Pixels(viewport, 220);
            bool scroll = required > viewport.ClientSize.Width;
            Size size = new Size(Math.Max(required, viewport.ClientSize.Width),
                Math.Max(1, viewport.ClientSize.Height - (scroll ? SystemInformation.HorizontalScrollBarHeight : 0)));
            if (body.Size != size) body.Size = size;
        };
        // A frozen body must not trigger scrollbars when the window shrinks.
        bool suspendScroll = false;
        Point scrollPosition = Point.Empty;
        ResizeBegin += delegate {
            suspendScroll = preview.Visible;
            if (!suspendScroll) return;
            scrollPosition = viewport.AutoScrollPosition;
            viewport.AutoScroll = false;
        };
        viewport.SizeChanged += delegate {
            if (ResizingWindow && live == null && suspendScroll && body.Width > 0 && body.Height > 0)
            {
                live = new ResizeSurface(body, workspace, preview);
                viewport.Controls.Add(live);
                live.BringToFront();
            }
            if (live != null) live.Bounds = viewport.ClientRectangle;
            else layout();
        };
        ResizeEnd += delegate {
            if (!suspendScroll) return;
            suspendScroll = false;
            if (live != null)
            {
                var old = live;
                live = null;
                layout();
                old.Dispose();
            }
            viewport.AutoScroll = true;
            if (scrollPosition != Point.Empty)
                viewport.AutoScrollPosition = new Point(-scrollPosition.X, -scrollPosition.Y);
        };
        inspector.SizeChanged += delegate { layout(); };
        options.SizeChanged += delegate { layout(); };
        rail.SizeChanged += delegate { layout(); };
        layout();
        return viewport;
    }

    private void RunFileAction(Action action)
    {
        if (bulkRunning) return;
        try
        {
            if (!nudge.IsEmpty)
            {
                FinishNudge();
                // A large layer moves in the background. The action must wait for the result.
                if (bulkRunning) { afterNudge = action; return; }
            }
            action();
        }
        catch (Exception error) { ShowError(error.Message); }
    }

    private void ShowKeyboardShortcuts()
    {
        using (var dialog = new KeyboardShortcutsDialog(BuildKeyboardShortcutList()))
            dialog.ShowDialog(this);
    }

    private static string ShortcutText(Keys keys)
    {
        string key = (keys & Keys.KeyCode).ToString();
        if (key.Length == 2 && key[0] == 'D' && char.IsDigit(key[1])) key = key.Substring(1);
        return ((keys & Keys.Control) != 0 ? "Ctrl+" : "") +
            ((keys & Keys.Shift) != 0 ? "Shift+" : "") + ((keys & Keys.Alt) != 0 ? "Alt+" : "") + key;
    }

    private static string ShortcutCaption(string caption)
    {
        return caption.Replace("&", "").TrimEnd('.', '…');
    }

    private static void AddMenuShortcuts(ToolStripItemCollection items, string prefix, List<string> rows)
    {
        foreach (ToolStripMenuItem item in System.Linq.Enumerable.OfType<ToolStripMenuItem>(items))
        {
            string path = prefix + ShortcutCaption(item.Text);
            if (item.ShortcutKeys != Keys.None)
                rows.Add(ShortcutText(item.ShortcutKeys) + "   —   " + path);
            if (item.HasDropDownItems) AddMenuShortcuts(item.DropDownItems, path + " → ", rows);
        }
    }

    private const Keys SwapColorsShortcut = Keys.X;
    private const Keys NextTabShortcut = Keys.Control | Keys.Tab;
    private const Keys PreviousTabShortcut = Keys.Control | Keys.Shift | Keys.Tab;
    private const Keys AlternateRedoShortcut = Keys.Control | Keys.Shift | Keys.Z;

    private List<string> BuildKeyboardShortcutList()
    {
        var rows = new List<string> { "Menu commands" };
        AddMenuShortcuts(MainMenuStrip.Items, "", rows);
        rows.Add("");
        rows.Add("Tools");
        foreach (ToolShortcut shortcut in toolShortcuts)
        {
            string[] names = Array.ConvertAll(shortcut.Tools, tool => (string)selectionTools.Items[(int)tool]);
            rows.Add(ShortcutText(shortcut.Key) + "   —   " +
                (names.Length == 1 ? names[0] : "Last used in " + string.Join(" / ", names)));
            if (names.Length > 1)
                rows.Add(ShortcutText(Keys.Shift | shortcut.Key) + "   —   Cycle " + string.Join(" / ", names));
        }
        rows.Add("");
        rows.Add("Context shortcuts");
        rows.AddRange(new[] {
            ShortcutText(AlternateRedoShortcut) + "   —   Redo",
            ShortcutText(NextTabShortcut) + "   —   Next document tab",
            ShortcutText(PreviousTabShortcut) + "   —   Previous document tab",
            ShortcutText(SwapColorsShortcut) + "   —   Swap foreground and background colors",
            "Enter / Esc   —   Apply / reset the Crop frame",
            "Ctrl + Enter   —   Apply text from the sidebar (Enter adds a line)",
            "Text tool + drag   —   Mark a box for wrapped text",
            "Alt + click   —   Sample a color with Brush, Pencil or Paint Bucket",
            "Alt + right-drag left or right   —   Resize Brush, Line, Rectangle, Ellipse or Polygon",
            "Alt + left-drag   —   Sample colors with Brush, Pencil or Paint Bucket",
            "Delete   —   Delete the selected layer when Layers has focus",
            "Delete   —   Delete selected slices in Slice Select mode",
            "Enter   —   Finish a polygon, polygonal lasso, or magnetic lasso",
            "Enter   —   Edit selected text with the Text tool",
            "Enter   —   Restore the selected History entry",
            "Esc   —   Cancel the current gesture or clear the selection",
            "Shift   —   Add to a pixel selection",
            "Alt   —   Subtract from a pixel selection",
            "Shift+Alt   —   Intersect with a pixel selection",
            "Shift+drag   —   Box-select slices in Slice Select mode",
            "Shift+drag   —   Erase a straight line with the Eraser",
            "Shift+click   —   Erase a straight line from where the Eraser last stopped",
            "Shift+drag   —   Draw a straight line with Brush or Pencil",
            "Shift+click   —   Draw a straight line from where Brush or Pencil last stopped",
            "Shift while dragging   —   Square or circle with Rectangle, Ellipse and their selection tools",
            "Shift while dragging   —   Level, upright or diagonal with Line, Polygon and Gradient",
            "Shift while dragging   —   Keep the proportions of the Crop frame",
            "Arrow keys   —   Move the layer or selected pixels by 1 px with the Move tool",
            "Shift+arrow keys   —   Move the layer or selected pixels by 10 px with the Move tool",
            "Click [mask]   —   Paint the layer mask (click the layer name to return to the image)",
            "Alt+click   —   Resample with Clone Stamp or Healing Brush",
            "Alt+mouse wheel   —   Change brush or tool size",
            "Enter   —   Apply a tool setting and return to the canvas",
            "Transform Layer   —   Drag inside to move, corners to resize, sides to stretch, or the round handle to rotate",
            "Mouse wheel   —   Zoom at the pointer while transforming a layer",
            "Mouse wheel   —   Zoom at the pointer while drawing a Line, Rectangle, Ellipse or Polygon",
            "Enter / Esc   —   Apply / cancel the layer transform",
            "Drag left/right   —   Decrease or increase a numeric value",
            "Space+drag   —   Pan the canvas",
            "Space / Enter   —   Edit the focused color swatch",
            "Arrow keys   —   Adjust the focused hue or color field"
        });
        return rows;
    }

    private void EditDisplaySettings()
    {
        using (var dialog = new DisplaySettingsDialog(percent =>
        {
            RunFileAction(() =>
            {
                DisplayScalePreference.Save(DisplayScalePreference.DefaultPath, percent);
                DisplayScalePreference.Percent = percent;
                RefreshDisplayScale();
            });
        }))
            dialog.ShowDialog(this);
    }

    protected override void ApplyUiLayout(Action layout)
    {
        if (preview == null) { layout(); return; }
        preview.KeepZoomDuring(layout);
        if (paletteRecent != null) FillDockSwatches();
    }

    private void EditInterfaceSettings()
    {
        using (var dialog = new InterfaceSettingsDialog(EditorTheme.Ink))
        {
            if (dialog.ShowDialog(this) != DialogResult.OK) return;
            InterfaceTextPreference.Save(InterfaceTextPreference.DefaultPath, dialog.FontColor, dialog.Theme);
            EditorTheme.UseTheme(dialog.Theme, dialog.FontColor, this);
        }
    }

    private void OpenImage(bool import)
    {
        using (var dialog = new OpenFileDialog { Title = import ? "Import image" : "Open image", Filter = ImageFiles.OpenFilter })
        {
            if (dialog.ShowDialog(this) == DialogResult.OK) LoadImage(dialog.FileName, import);
        }
    }

    private void LoadImage(string path, bool import)
    {
        if (TextProject.IsProject(path))
        {
            if (LayerProject.IsLayered(path)) OpenLayerProject(path, import);
            else LoadTextProject(path, import);
            return;
        }
        if (PsdFile.Opens(path)) { OpenPhotoshop(path, import); return; }
        PlaceRaster(ImageFiles.Open(path), Path.GetFileNameWithoutExtension(path),
            import ? null : path, !import);
    }

    private void OpenPhotoshop(string path, bool import)
    {
        string notice = AddPhotoshop(path, import);
        if (notice != null) SindriNotice.ShowMessage(this, "Photoshop document", notice);
    }

    private string AddPhotoshop(string path, bool import)
    {
        using (PsdFile file = PsdFile.Open(path))
        {
            // Saving over a file that Sindri had to simplify would lose the original, so it opens as a new picture.
            bool simplified = file.Simplified.Count != 0;
            var content = new List<EditorLayer>(file.Layers);
            AddDocument(Path.GetFileNameWithoutExtension(path), import || simplified ? null : path, file.Size, content,
                content[content.Count - 1], import || simplified);
            file.Layers.Clear();
            return !simplified ? null : Path.GetFileName(path) + " opened as a new picture, because Sindri shows these parts in a simpler form:\r\n\r\n• " +
                string.Join("\r\n• ", file.Simplified) + "\r\n\r\nThe original file is unchanged.";
        }
    }

    private void PreviewDragEnter(object sender, DragEventArgs e)
    {
        e.Effect = DragDropEffects.None;
        if (bulkRunning || endingWorkspace || e.Data == null || (e.AllowedEffect & DragDropEffects.Copy) == 0) return;
        try
        {
            if (e.Data.GetDataPresent(DataFormats.FileDrop) || e.Data.GetDataPresent(DataFormats.Bitmap) ||
                e.Data.GetDataPresent("PNG") || e.Data.GetDataPresent("image/png") ||
                e.Data.GetDataPresent("image/jpeg") || e.Data.GetDataPresent("FileContents"))
                e.Effect = DragDropEffects.Copy;
        }
        catch (ExternalException) { }
    }

    private void PreviewDragDrop(object sender, DragEventArgs e)
    {
        PreviewDragEnter(sender, e);
        if (e.Effect != DragDropEffects.Copy) return;
        e.Effect = DragDropEffects.None;
        RunFileAction(() =>
        {
            var paths = e.Data.GetData(DataFormats.FileDrop) as string[];
            if (paths != null && paths.Length > 0)
            {
                foreach (string path in paths)
                {
                    if (!ImageFiles.CanWrite(path) && !TextProject.IsProject(path) && !PsdFile.Opens(path) &&
                        !string.Equals(Path.GetExtension(path), ".ico", StringComparison.OrdinalIgnoreCase)) continue;
                    LoadImage(path, true);
                    e.Effect = DragDropEffects.Copy;
                }
                if (e.Effect == DragDropEffects.Copy) return;
            }
            Bitmap bitmap = ImageFiles.FromClipboard(e.Data);
            if (bitmap == null) bitmap = ImageFiles.ReadVirtualPicture(e.Data);
            if (bitmap == null) throw new InvalidDataException("Drop an image file or drag the picture itself instead of a link.");
            PlaceRaster(bitmap, "Dropped image", null, false);
            e.Effect = DragDropEffects.Copy;
        });
    }

    private void CopyImage()
    {
        using (Bitmap content = selection == null ? null : RenderActiveContent())
        using (Bitmap selected = selection != null ? SelectionPixels.Copy(content ?? Image, selection) :
            NeedsProject() && (layerComposite == null || composingLayers) ? LayerCompositor.Render(canvasSize, layers) : null)
        using (var png = new MemoryStream())
        {
            Bitmap pixels = selected ?? layerComposite ?? Image;
            pixels.Save(png, ImageFormat.Png);
            png.Position = 0;
            var data = new DataObject();
            data.SetData("PNG", false, png);
            data.SetImage(pixels);
            Clipboard.SetDataObject(data, true, 5, 50);
        }
        status.Text = selection == null ? "Copied image to clipboard" : "Copied selected pixels to clipboard";
    }

    // Text and groups have no pixels of their own, so they are drawn first. Null means that Image already holds them.
    private Bitmap RenderActiveContent()
    {
        if (activeLayer == null || editingMask || activeLayer.Raster != null) return null;
        SyncTextLayers();
        return LayerCompositor.Render(canvasSize, new[] { Borrow(activeLayer, LayerBlend.Normal, 100, true) });
    }

    // Shares the layer's pixels. The result must not be disposed.
    private static EditorLayer Borrow(EditorLayer layer, LayerBlend blend, int opacity, bool visible)
    {
        return new EditorLayer(layer.Name) { Raster = layer.Raster, Mask = layer.Mask, Text = layer.Text,
            Children = layer.Children, OverflowRaster = layer.OverflowRaster, OverflowLocation = layer.OverflowLocation,
            OverflowMask = layer.OverflowMask, OverflowMaskLocation = layer.OverflowMaskLocation, Blend = blend, Opacity = opacity, Visible = visible };
    }

    private void PasteImage()
    {
        PasteClipboardImage(Clipboard.GetDataObject(), false);
    }

    private void OpenClipboardImage()
    {
        PasteClipboardImage(Clipboard.GetDataObject(), true);
    }

    private void PasteClipboardImage(IDataObject data, bool openInNewTab)
    {
        Bitmap bitmap = ImageFiles.FromClipboard(data);
        if (bitmap == null) { ShowError("The clipboard does not contain an image."); return; }
        PlaceRaster(bitmap, "Clipboard image", null, openInNewTab);
    }

    private void PlaceRaster(Bitmap bitmap, string name, string path, bool openInNewTab)
    {
        try
        {
            if (openInNewTab || currentDocument == null || canvasSize.IsEmpty)
            {
                OpenRasterDocument(bitmap, name, path, path == null);
                bitmap = null;
                return;
            }

            bool overflow = bitmap.Width > canvasSize.Width || bitmap.Height > canvasSize.Height;
            if (overflow) RasterTransform.Validate(bitmap.Size);
            Point anchor = new Point(1, 1);
            Bitmap raster = bitmap.Size == canvasSize ? bitmap : CanvasPixels.Resize(bitmap, canvasSize, anchor);
            var layer = new EditorLayer(name) { Raster = raster };
            if (overflow)
            {
                layer.OverflowLocation = CanvasPixels.ResizeOffset(bitmap.Size, canvasSize, anchor);
                layer.OverflowRaster = bitmap;
                bitmap = null;
            }
            if (raster == bitmap) bitmap = null;
            InsertLayer(layer, "Import image");
        }
        finally { if (bitmap != null) bitmap.Dispose(); }
    }

    private void OpenRasterDocument(Bitmap picture, string name, string path, bool modified)
    {
        var paper = new Bitmap(picture.Width, picture.Height, PixelFormat.Format32bppArgb);
        using (Graphics graphics = Graphics.FromImage(paper))
            graphics.Clear(Color.White);

        var backgroundLayer = new EditorLayer("Background") { Raster = paper,
            // White behind a see-through picture would end up in the saved file, so there it starts hidden.
            Visible = !HasTransparency(picture) };
        var pictureLayer = new EditorLayer("Layer 1") { Raster = picture };
        AddDocument(name, path, picture.Size, new List<EditorLayer> { backgroundLayer, pictureLayer }, pictureLayer, modified);
    }

    private static bool HasTransparency(Bitmap bitmap)
    {
        return AnyPixel(bitmap, pixel => (uint)pixel >> 24 != 255);
    }

    private static bool AnyPixel(Bitmap bitmap, Predicate<int> test)
    {
        for (int y = 0; y < bitmap.Height; y++)
            if (Array.Exists(SelectionPixels.Read(bitmap, new Rectangle(0, y, bitmap.Width, 1)), test)) return true;
        return false;
    }

    // The white layer that Sindri puts under an opened picture, as long as nothing was painted on it.
    private static bool IsBlankPaper(EditorLayer layer)
    {
        return layer.Name == "Background" && layer.Raster != null && layer.Mask == null && !layer.Locked &&
            layer.Opacity == 100 && layer.Blend == LayerBlend.Normal &&
            !AnyPixel(layer.Raster, pixel => (uint)pixel >> 24 != 0 && (pixel & 0xFFFFFF) != 0xFFFFFF);
    }

    // An opened picture on its blank paper has nothing that an ordinary image file cannot hold.
    private bool IsPlainPicture()
    {
        if (layers.Count != 2) return false;
        EditorLayer picture = layers[1];
        return picture.Raster != null && picture.Mask == null && picture.Visible && !picture.Locked &&
            picture.Opacity == 100 && picture.Blend == LayerBlend.Normal && IsBlankPaper(layers[0]);
    }

    private void SetImage(Bitmap bitmap, string name, string path, bool modified, bool resetView = true)
    {
        var layer = new EditorLayer("Background") { Raster = bitmap };
        var content = new System.Collections.Generic.List<EditorLayer> { layer };
        CanvasViewport.ViewState view = preview.CaptureView();
        AddDocument(name, path, bitmap.Size, content, layer, modified);
        if (!resetView) preview.RestoreView(view);
    }

    private void ResizeCanvas()
    {
        using (var dialog = new CanvasSizeDialog(canvasSize))
        {
            if (dialog.ShowDialog(this) != DialogResult.OK || dialog.CanvasSize == canvasSize) return;
            ResizeLayersCanvas(dialog.CanvasSize, dialog.AnchorIndex);
        }
    }

    private bool SaveImage(bool saveAs)
    {
        string path = sourcePath;
        SyncTextLayers();
        bool project = TextProject.IsProject(path) || PsdFile.IsPsd(path);
        bool layered = NeedsProject(), needsLayers = layered && !IsPlainPicture();
        if (saveAs || !project && (!ImageFiles.CanWrite(path) || needsLayers || ImageFiles.HasSeveralFrames(path)))
        {
            int format = PsdFile.IsPsd(path) ? PsdFile.FilterIndex :
                project || needsLayers ? TextProject.FilterIndex : ImageFiles.FilterIndex(path);
            path = ChooseOutput("Save as", ImageFiles.SaveFilter + "|" + TextProject.Filter + "|" + PsdFile.Filter, format);
            if (path == null) return false;
            if (saveAs || !PathsMatch(path, sourcePath)) RequireSeparateOutput(path);
        }
        if (TextProject.IsProject(path)) LayerProject.Save(path, canvasSize, layers, activeLayer);
        else if (PsdFile.IsPsd(path)) PsdFile.Save(path, canvasSize, layers);
        else if (!layered) ImageFiles.Save(Image, path, 95, true);
        else using (Bitmap flattened = LayerCompositor.Render(canvasSize, layers))
        {
            Bitmap picture = activeLayer == null ? null : activeLayer.Raster;
            if (picture != null && picture.HorizontalResolution > 0 && picture.VerticalResolution > 0)
                flattened.SetResolution(picture.HorizontalResolution, picture.VerticalResolution);
            ImageFiles.Save(flattened, path, 95, true);
        }
        sourcePath = path;
        imageName = Path.GetFileNameWithoutExtension(path);
        dirty = false;
        MarkDocumentSaved();
        UpdateStatus();
        status.Text = "Saved " + Path.GetFileName(path) + (PsdFile.IsPsd(path) && textItems.Count != 0
            ? ". Text is a picture in this file. Save a Sindri project too to keep it editable" : "");
        return true;
    }

    private static bool PathsMatch(string first, string second)
    {
        return !string.IsNullOrEmpty(first) && !string.IsNullOrEmpty(second) &&
            string.Equals(Path.GetFullPath(first), Path.GetFullPath(second), StringComparison.OrdinalIgnoreCase);
    }

    private void RequireSeparateOutput(string path)
    {
        if (PathsMatch(path, sourcePath) || documents.Exists(document => PathsMatch(path, document.Path)))
            throw new IOException("Choose a different file name to keep the original open file unchanged.");
    }

    private void ExportImage()
    {
        if (exportingImage) { status.Text = "An image export is already running."; return; }
        int width, height, quality, index;
        bool lossless;
        using (var options = new ExportOptions(Image.Width, Image.Height))
        {
            if (options.ShowDialog(this) != DialogResult.OK) return;
            width = options.PixelWidth; height = options.PixelHeight;
            quality = options.Quality; index = options.FormatIndex; lossless = options.Lossless;
        }
        string path = ChooseOutput("Export image", ImageFiles.SingleFilter(index), 1);
        if (path == null) return;
        RequireSeparateOutput(path);
        ImageFiles.RequireFormat(path, index);
        WriteExport(path, new Size(width, height), quality, lossless);
    }

    private void QuickExport()
    {
        if (exportingImage) { status.Text = "An image export is already running."; return; }
        using (var dialog = new SaveFileDialog {
            Title = "Quick Export as PNG", Filter = ImageFiles.SingleFilter(1),
            FileName = imageName + ".png", DefaultExt = "png", AddExtension = true
        })
        {
            if (dialog.ShowDialog(this) == DialogResult.OK) ExportPng(dialog.FileName);
        }
    }

    private void ExportPng(string path)
    {
        RequireSeparateOutput(path);
        ImageFiles.RequireFormat(path, 1);
        WriteExport(path, canvasSize, 100, true);
    }

    private async void WriteExport(string path, Size size, int quality, bool lossless)
    {
        if (exportingImage) { status.Text = "An image export is already running."; return; }
        var document = currentDocument;
        exportingImage = true;
        status.Text = "Exporting " + Path.GetFileName(path) + "";
        try
        {
            SyncTextLayers();
            bool layered = NeedsProject();
            var history = document.History.Current.Content;
            using (var snapshot = new DocumentHistory.LayerState(layers, canvasSize, history.Revision, history))
            {
                await System.Threading.Tasks.Task.Run(() =>
                {
                    if (layered)
                    {
                        using (Bitmap output = LayerCompositor.Render(snapshot.Size, snapshot.Layers, outputSize: size))
                            ImageFiles.Save(output, path, quality, lossless);
                    }
                    else
                    {
                        Bitmap plane = snapshot.Layers[0].Raster;
                        Bitmap output;
                        lock (plane)
                            output = plane.Size == size ? LayerCompositor.Clone(plane) : ImageFiles.Resize(plane, size.Width, size.Height);
                        using (output) ImageFiles.Save(output, path, quality, lossless);
                    }
                });
            }
            if (!endingWorkspace && currentDocument == document) status.Text = "Exported " + Path.GetFileName(path);
        }
        catch (Exception error) { if (!endingWorkspace) ShowError(error.Message); }
        finally
        {
            exportingImage = false;
            if (closeAfterExport && !endingWorkspace && IsHandleCreated)
            {
                closeAfterExport = false;
                BeginInvoke(new Action(Close));
            }
        }
    }

    private string ChooseOutput(string title, string filter, int index)
    {
        using (var dialog = new SaveFileDialog { Title = title, Filter = filter, FilterIndex = index, FileName = imageName, AddExtension = true })
            return dialog.ShowDialog(this) == DialogResult.OK ? dialog.FileName : null;
    }

    private void UpdateStatus()
    {
        bool loaded = Image != null;
        SyncMaskColors();
        save.Enabled = saveAs.Enabled = exportOptions.Enabled = quickExport.Enabled = copy.Enabled = loaded;
        UpdateEditorTitle();
        fit.Enabled = actualSize.Enabled = resizeCanvas.Enabled = selectionTools.Enabled = imageTransforms.Enabled = adjustmentsMenu.Enabled = filtersMenu.Enabled = layerMenu.Enabled = loaded;
        UpdateSelectionCommands();
        UpdateTextSelection();
        UpdateCanvasStatus();
        RefreshHistory();
        RefreshEditorChrome();
    }

    private void UpdateEditorTitle()
    {
        Text = Image != null ? imageName + (dirty ? " *" : "") + " - Sindri" : "Sindri";
    }

    private void UpdateSelectionCursor(Keys modifiers)
    {
        SelectionMode mode = SelectionMode.New;
        if (Image != null && !bulkRunning && IsSelectionTool(ActiveTool))
            mode = selecting || lassoPoints.Count != 0 || magneticLasso != null ? gestureSelectionMode : GetSelectionMode(modifiers);
        preview.SetSelectionModeCursor(mode, ActiveTool == CanvasTool.Move,
            ActiveTool == CanvasTool.Eyedropper || TemporaryEyedropper(modifiers));
    }

    private void UpdateCanvasStatus()
    {
        RefreshCanvasStatus(ModifierKeys);
    }

    private void RefreshCanvasStatus(Keys modifiers)
    {
        UpdateSelectionCursor(modifiers);
        if (Image == null)
        {
            preview.SetToolFootprint(default(ToolFootprint));
            status.Text = "Open an image to start editing.";
            return;
        }
        Point cursor = preview.PointToClient(Control.MousePosition), pixel = Point.Empty;
        bool onCanvas = preview.ClientRectangle.Contains(cursor) && preview.TryGetPixel(cursor, out pixel);
        bool sampling = TemporaryEyedropper(modifiers);
        preview.SetToolFootprint(resizingBrush ? (ActiveTool == CanvasTool.Brush
            ? ToolFootprint.PaintTip(brushDragOrigin, Point.Empty, brushSettings, false, 1)
            : ToolFootprint.Round(brushDragOrigin, brushSize)) :
            !sampling && onCanvas && (!bulkRunning || pendingPaintDraft != null) && !preview.SpacePressed && !preview.IsPanning
            ? GetToolFootprint(preview.ImagePoint(cursor), pixel) : default(ToolFootprint));
        string coordinates = onCanvas
            ? string.Format("    |    x {0}, y {1}", pixel.X, pixel.Y) : "";
        string hint = sampling && ActiveTool == CanvasTool.Brush ? "Left-click to sample a color or right-drag horizontally to resize" :
            sampling ? "Eyedropper: click or drag to sample a color" :
            DrawingToolSelected ? DrawingHint() : ActiveTool == CanvasTool.Wand ? "Wand tolerance " + wandTolerance :
            ActiveTool == CanvasTool.MagneticLasso ? magneticLasso != null && magneticLasso.Building ?
                "Tracing the edge from the last anchor…" : "Click to place anchors, then Enter to close along the edge" :
            ActiveTool == CanvasTool.PolygonLasso ? "Click vertices, then Enter to finish" :
            ActiveTool == CanvasTool.Move ? (selection == null ? "Click to select a visible layer, drag to move it or use the arrow keys" : "Drag inside the selection or use the arrow keys to move pixels") : "Middle-drag or Space-drag to pan";
        status.Text = string.Format("{0}    {1} x {2} px    |    {3:0.##}%{4}    |    {5}",
            imageName, Image.Width, Image.Height, preview.Zoom * 100, coordinates, editingMask ? "Editing the mask: black hides, white brings back. The image stays unchanged" :
            activeLayer != null && activeLayer.Mask != null && DrawingToolSelected ? "Editing the image itself. Click [mask] beside the layer to paint its mask" : hint);
    }

    private ToolFootprint GetToolFootprint(PointF position, Point pixel)
    {
        if (ActiveTool == CanvasTool.Move) return default(ToolFootprint);

        if (IsPaintTool)
        {
            PaintSettings settings = ActivePaintSettings;
            bool pencil = ActiveTool == CanvasTool.Pencil;
            float pressure = settings.PenPressure && drawingDrag && preview.PenPressure > 0 ? preview.PenPressure : 1;
            return ToolFootprint.PaintTip(position, pixel, settings, pencil, pressure);
        }

        if (ActiveTool == CanvasTool.Eraser && eraserMode != EraserMode.Brush)
        {
            float offset = brushSize % 2 == 0 ? 1f : .5f;
            var tip = ToolFootprint.Round(new PointF(pixel.X + offset, pixel.Y + offset), brushSize);
            tip.Rectangular = eraserMode == EraserMode.Block || brushSize == 1;
            return tip;
        }
        bool outlineShape = ActiveTool == CanvasTool.Line || ActiveTool == CanvasTool.Polygon ||
            !fillShapes && (ActiveTool == CanvasTool.RectangleShape || ActiveTool == CanvasTool.EllipseShape);
        if ((StrokeToolSelected || outlineShape) && brushSize > 1)
            return ToolFootprint.Round(position, brushSize);
        // Click tools and drag anchors target a pixel. Their existing interaction previews show the resulting area.
        return ToolFootprint.Pixel(pixel);
    }

    private void ShowError(string message)
    {
        SindriNotice.ShowMessage(this, "Sindri", message);
    }

    protected override void Dispose(bool disposing)
    {
        bool release = disposing && !documentsDisposed;
        if (release)
        {
            DisposeDocuments();
            paletteHints.Dispose();
            drawingPolygonVertices.Dispose();
            airbrushTimer.Dispose();
            nudgeTimer.Dispose();
            paintLineTimer.Dispose();
            brushBusyDelay.Dispose();
            if (toolRail != null)
                foreach (ToolStripItem button in toolRail.Items)
                {
                    Image image = button.Image;
                    button.Image = null;
                    if (image != null) image.Dispose();
                }
        }
        try { base.Dispose(disposing); }
        finally
        {
            if (release)
            {
                selectionTools.Dispose();
            }
        }
    }
}


internal sealed partial class SindriWindow
{
    private enum CanvasTool
    {
        Rectangle, Ellipse, Lasso, PolygonLasso, Wand, Move,
        Brush, Pencil, Eraser, Eyedropper, Bucket, Gradient, Line, RectangleShape, EllipseShape, Polygon, Text,
        CloneStamp, HealingBrush, Smudge, Dodge, Burn, SpotHealingBrush, MagneticLasso, Slice, Crop
    }

    private readonly ToolStripComboBox selectionTools = new ToolStripComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly System.Collections.Generic.List<PointF> lassoPoints = new System.Collections.Generic.List<PointF>();
    private ToolStripMenuItem cut, deleteSelection, deselect, expand, contract, feather;
    private PixelSelection selection;
    private int wandTolerance = 32, featherRadius = 3, expandRadius = 3, contractRadius = 3;
    private bool wandContiguous = true;
    private static readonly int[] ColorSampleSizes = { 1, 3, 5, 11, 31, 51, 101 };
    private int wandSampleSizeIndex, eyedropperSampleSizeIndex;
    private bool eyedropperAllLayers = true;
    private bool selecting;
    private PointF selectionStart;
    private CanvasTool ActiveTool { get { return (CanvasTool)selectionTools.SelectedIndex; } }

    private sealed class ToolShortcut
    {
        internal readonly Keys Key;
        internal readonly CanvasTool[] Tools;
        internal int Last;

        internal ToolShortcut(Keys key, params CanvasTool[] tools)
        {
            Key = key;
            Tools = tools;
        }

        internal string Tooltip(string name)
        {
            return Tools.Length == 1 ? name + " (" + Key + ")" :
                name + " (" + Key + ")\nShift+" + Key + " cycles this group";
        }
    }

    private readonly ToolShortcut[] toolShortcuts = {
        new ToolShortcut(Keys.C, CanvasTool.Crop),
        new ToolShortcut(Keys.V, CanvasTool.Move),
        new ToolShortcut(Keys.M, CanvasTool.Rectangle, CanvasTool.Ellipse),
        new ToolShortcut(Keys.L, CanvasTool.Lasso, CanvasTool.PolygonLasso, CanvasTool.MagneticLasso),
        new ToolShortcut(Keys.W, CanvasTool.Wand),
        new ToolShortcut(Keys.B, CanvasTool.Brush, CanvasTool.Pencil),
        new ToolShortcut(Keys.E, CanvasTool.Eraser),
        new ToolShortcut(Keys.I, CanvasTool.Eyedropper),
        new ToolShortcut(Keys.G, CanvasTool.Gradient, CanvasTool.Bucket),
        new ToolShortcut(Keys.U, CanvasTool.RectangleShape, CanvasTool.EllipseShape, CanvasTool.Polygon, CanvasTool.Line),
        new ToolShortcut(Keys.T, CanvasTool.Text),
        new ToolShortcut(Keys.S, CanvasTool.CloneStamp),
        new ToolShortcut(Keys.J, CanvasTool.HealingBrush, CanvasTool.SpotHealingBrush),
        new ToolShortcut(Keys.R, CanvasTool.Smudge),
        new ToolShortcut(Keys.O, CanvasTool.Dodge, CanvasTool.Burn)
    };

    private ToolShortcut ShortcutFor(CanvasTool tool)
    {
        foreach (ToolShortcut shortcut in toolShortcuts)
            if (Array.IndexOf(shortcut.Tools, tool) >= 0) return shortcut;
        return null;
    }

    private bool ProcessToolShortcut(Message message, Keys keys)
    {
        if (bulkRunning || endingWorkspace || selecting || drawingDrag || textDrag || preview.IsPanning)
            return false;
        Keys modifiers = keys & Keys.Modifiers;
        if (modifiers != Keys.None && modifiers != Keys.Shift) return false;

        // Leave keystrokes with the active editor while entering a value or using a dropdown.
        for (Control control = ActiveControl; control != null;)
        {
            if (control is TextBoxBase || control is ComboBox || control is UpDownBase) return false;
            var container = control as ContainerControl;
            control = container == null ? null : container.ActiveControl;
        }

        if (keys == SwapColorsShortcut)
        {
            if ((message.LParam.ToInt64() & (1L << 30)) == 0) SwapDrawingColors();
            return true;
        }
        if (Image == null) return false;

        foreach (ToolShortcut shortcut in toolShortcuts)
        {
            if ((keys & Keys.KeyCode) != shortcut.Key) continue;
            // Windows sets bit 30 for a repeated keydown. Cycle once per press.
            if ((message.LParam.ToInt64() & (1L << 30)) != 0) return true;
            int current = Array.IndexOf(shortcut.Tools, ActiveTool);
            int next = modifiers == Keys.Shift && current >= 0 ? (current + 1) % shortcut.Tools.Length : shortcut.Last;
            selectionTools.SelectedIndex = (int)shortcut.Tools[next];
            preview.Focus();
            return true;
        }
        return false;
    }

    private ToolStripMenuItem CreateSelectionMenu()
    {
        var menu = new ToolStripMenuItem("&Select");
        AddCommand(menu, "Select &All", Keys.Control | Keys.A, SelectAllPixels);
        deselect = AddCommand(menu, "&Deselect", Keys.Control | Keys.D, () => ChangeSelection(null, "Deselect"));
        AddCommand(menu, "&Invert Selection", Keys.Control | Keys.Shift | Keys.I, InvertSelection);
        menu.DropDownItems.Add(new ToolStripSeparator());
        expand = AddCommand(menu, "&Expand", Keys.None, () => ModifySelection(SelectionChange.Expand));
        contract = AddCommand(menu, "&Contract", Keys.None, () => ModifySelection(SelectionChange.Contract));
        feather = AddCommand(menu, "&Feather", Keys.None, () => ModifySelection(SelectionChange.Feather));
        menu.DropDownItems.Add(new ToolStripSeparator());
        AddCommand(menu, "Magic Wand &Tolerance", Keys.None, ChangeWandTolerance);
        return menu;
    }

    // The eraser, the retouching tools and the shape and fill tools each remember their own size, hardness and opacity.
    // brushSize, brushHardness and drawingOpacity hold the values of the group in use.
    private readonly int[][] toolSettings = { new[] { 12, 75, 100 }, new[] { 12, 75, 100 }, new[] { 12, 75, 100 } };
    private int toolSettingsGroup = -1;

    private int ToolSettingsGroup()
    {
        return ActiveTool == CanvasTool.Eraser ? 0 : RetouchStrokeSelected ? 1 :
            ActiveTool >= CanvasTool.Bucket && ActiveTool <= CanvasTool.Polygon ? 2 : -1;
    }

    private void KeepToolSettings()
    {
        if (toolSettingsGroup >= 0) toolSettings[toolSettingsGroup] = new[] { brushSize, brushHardness, drawingOpacity };
    }

    private void SwitchToolSettings()
    {
        int group = ToolSettingsGroup();
        if (group < 0 || group == toolSettingsGroup) return;
        KeepToolSettings();
        toolSettingsGroup = group;
        brushSize = toolSettings[group][0]; brushHardness = toolSettings[group][1]; drawingOpacity = toolSettings[group][2];
    }

    private void InitializeSelectionTools()
    {
        selectionTools.Items.AddRange(new[] { "Rectangle select", "Ellipse select", "Freehand lasso",
            "Polygonal lasso", "Magic wand", "Move", "Brush", "Pencil", "Eraser",
            "Eyedropper", "Paint bucket", "Gradient", "Line", "Rectangle", "Ellipse", "Polygon", "Text",
            "Clone stamp", "Healing brush", "Smudge", "Dodge", "Burn", "Spot Healing Brush", "Magnetic Lasso", "Slice", "Crop" });
        selectionTools.SelectedIndex = 0;
        selectionTools.ToolTipText = "Choose a selection, drawing, or retouching tool.";
        selectionTools.Width = 135;
        selectionTools.SelectedIndexChanged += delegate
        {
            SwitchToolSettings();
            ToolShortcut shortcut = ShortcutFor(ActiveTool);
            if (shortcut != null) shortcut.Last = Array.IndexOf(shortcut.Tools, ActiveTool);
            CancelSelectionGesture();
            RefreshSlices();

            UpdateTextSelection();
            UpdateRetouchSource();
            UpdateCanvasStatus();
            RefreshEditorChrome();
        };
        preview.MouseDown += SelectionMouseDown;
        preview.MouseMove += SelectionMouseMove;
        preview.MouseUp += SelectionMouseUp;
        preview.MouseDoubleClick += delegate(object sender, MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left && !preview.SpacePressed)
                RunFileAction(ActiveTool == CanvasTool.Text ? (Action)EditExistingText : DrawingToolSelected ? (Action)FinishDrawingPolygon : FinishPolygon);
        };
        preview.MouseCaptureChanged += delegate { if (!endingWorkspace && (draggingCrop || selecting || drawingDrag || textDrag) && !preview.Capture) CancelSelectionGesture(); };
        preview.MouseLeave += delegate { if (placingVerticalGuide.HasValue) preview.SetSliceGuidePreview(placingVerticalGuide, null); };
    }

    private EditingDocument cropDocument;
    private Size cropCanvas;
    private Rectangle cropStart;
    private Point cropAnchor, cropDirection;
    private bool draggingCrop;

    private string CropHint()
    {
        Rectangle r = preview.CropBounds.Value;
        return string.Format("{0} × {1} px\n\nDrag edges to resize the canvas. Drag inside to move it. Pixels outside stay on their layers. Shift keeps the proportions.\n\nEnter applies. Esc resets.", r.Width, r.Height);
    }

    private static readonly string[] CropRatioNames = { "Free", "Original", "1 : 1", "5 : 4", "4 : 3", "3 : 2", "16 : 9", "Custom" };
    private static readonly Size[] CropRatios = { Size.Empty, Size.Empty, new Size(1, 1), new Size(5, 4), new Size(4, 3), new Size(3, 2), new Size(16, 9), Size.Empty };
    private int cropRatio;
    private bool cropTurned;
    private Size customCropRatio = new Size(2, 1);

    // Width divided by height, or nothing for a free crop.
    private double? CropRatio()
    {
        if (cropRatio == 0) return null;
        Size ratio = cropRatio == 1 ? canvasSize : cropRatio == CropRatios.Length - 1 ? customCropRatio : CropRatios[cropRatio];
        return cropTurned ? (double)ratio.Height / ratio.Width : (double)ratio.Width / ratio.Height;
    }

    // The whole canvas, or the largest centered frame with the chosen ratio.
    private Rectangle StartingCrop()
    {
        double? ratio = CropRatio();
        if (!ratio.HasValue) return new Rectangle(Point.Empty, canvasSize);
        int width = canvasSize.Width, height = (int)Math.Round(width / ratio.Value);
        if (height > canvasSize.Height)
        {
            height = canvasSize.Height;
            width = Math.Min(canvasSize.Width, (int)Math.Round(height * ratio.Value));
        }
        width = Math.Max(1, width); height = Math.Max(1, height);
        return new Rectangle((canvasSize.Width - width) / 2, (canvasSize.Height - height) / 2, width, height);
    }

    // The side or corner opposite the dragged handle stays where it is.
    private static Rectangle KeepCropRatio(Rectangle start, Rectangle dragged, Point direction, double ratio)
    {
        double width = dragged.Width, height = dragged.Height;
        if (direction.X == 0) width = height * ratio;
        else if (direction.Y == 0) height = width / ratio;
        else if (width / ratio > height) height = width / ratio;
        else width = height * ratio;
        int w = Math.Max(1, (int)Math.Round(Math.Min(100000, width))), h = Math.Max(1, (int)Math.Round(Math.Min(100000, height)));
        int x = direction.X < 0 ? start.Right - w : direction.X > 0 ? start.Left : start.Left + (start.Width - w) / 2;
        int y = direction.Y < 0 ? start.Bottom - h : direction.Y > 0 ? start.Top : start.Top + (start.Height - h) / 2;
        return new Rectangle(x, y, w, h);
    }

    private void ChangeCropRatio(Action change)
    {
        change();
        if (!preview.CropBounds.HasValue) return;
        ResetCrop();
        RefreshToolOptions(Image != null);
    }

    private void ResetCrop()
    {
        EndCropDrag();
        preview.CropBounds = StartingCrop();
        toolOptionHint.Text = CropHint();
        preview.Invalidate();
    }

    private void ApplyCrop()
    {
        if (!preview.CropBounds.HasValue || bulkRunning) return;
        EndCropDrag();
        Rectangle r = preview.CropBounds.Value;
        if (r == new Rectangle(Point.Empty, canvasSize)) return;
        RasterTransform.Validate(r.Size);
        cropDocument = null;
        ReframeLayersCanvas(r.Size, new Point(-r.Left, -r.Top), "Crop canvas");
    }

    private void BeginCrop(Point client)
    {
        cropStart = preview.CropBounds.Value;
        cropDirection = preview.CropHandle(client);
        PointF p = preview.ImagePoint(client);
        if (cropDirection.IsEmpty && !((RectangleF)cropStart).Contains(p)) return;
        cropAnchor = client;
        draggingCrop = true;
        preview.Capture = true;
    }

    private void MoveCrop(Point client)
    {
        DragCrop(client, ModifierKeys);
    }

    private void DragCrop(Point client, Keys modifiers)
    {
        if (!draggingCrop)
        {
            preview.SetSliceResizeCursor(preview.CropHandle(client));
            return;
        }
        int dx = (int)Math.Round((client.X - cropAnchor.X) / preview.Zoom);
        int dy = (int)Math.Round((client.Y - cropAnchor.Y) / preview.Zoom);
        Rectangle r = cropStart;
        if (cropDirection.IsEmpty) r.Offset(dx, dy);
        else
        {
            r = Rectangle.FromLTRB(
                cropDirection.X < 0 ? Math.Min(r.Left + dx, r.Right - 1) : r.Left,
                cropDirection.Y < 0 ? Math.Min(r.Top + dy, r.Bottom - 1) : r.Top,
                cropDirection.X > 0 ? Math.Max(r.Right + dx, r.Left + 1) : r.Right,
                cropDirection.Y > 0 ? Math.Max(r.Bottom + dy, r.Top + 1) : r.Bottom);
            double? ratio = CropRatio();
            if (!ratio.HasValue && (modifiers & Keys.Shift) != 0) ratio = (double)cropStart.Width / cropStart.Height;
            if (ratio.HasValue) r = KeepCropRatio(cropStart, r, cropDirection, ratio.Value);
        }
        if (preview.CropBounds == r) return;
        preview.CropBounds = r;
        toolOptionHint.Text = CropHint();
        preview.Invalidate();
    }

    private void EndCropDrag()
    {
        if (!draggingCrop) return;
        draggingCrop = false;
        preview.Capture = false;
    }

    private void SelectionKeys(KeyEventArgs e)
    {
        if (bulkRunning) return;
        if (Image == null || !preview.Focused) return;
        if (e.KeyCode == Keys.Escape && preview.IsPanning) { preview.CancelPan(); e.Handled = true; return; }
        if (e.KeyCode == Keys.Escape && !nudge.IsEmpty)
        {
            nudge = Point.Empty;
            nudgeTimer.Stop();
            CancelSelectionGesture();
            UpdateCanvasStatus();
            e.Handled = true;
            return;
        }
        if (ActiveTool == CanvasTool.Crop && (e.KeyCode == Keys.Enter || e.KeyCode == Keys.Escape))
        {
            if (e.KeyCode == Keys.Enter) RunFileAction(ApplyCrop);
            else ResetCrop();
            e.SuppressKeyPress = true;
            return;
        }
        if (ActiveTool == CanvasTool.Text && e.KeyCode == Keys.Enter)
        {
            RunFileAction(EditExistingText);
            e.Handled = true;
            return;
        }
        if (ActiveTool == CanvasTool.Text && e.KeyCode == Keys.Escape && (textDrag || selectedText != null))
        {
            if (textDrag) CancelTextGesture();
            else { selectedText = null; UpdateTextSelection(); }
            e.Handled = true;
            return;
        }
        if (e.KeyCode == Keys.Escape)
        {
            if (placingVerticalGuide.HasValue || selecting || lassoPoints.Count != 0 || magneticLasso != null ||
                drawingDrag || drawingPoints.Count != 0) CancelSelectionGesture();
            else ChangeSelection(null, "Deselect");
            e.Handled = true;
        }
        else if (e.KeyCode == Keys.Enter && (ActiveTool == CanvasTool.PolygonLasso || ActiveTool == CanvasTool.MagneticLasso || ActiveTool == CanvasTool.Polygon))
        {
            RunFileAction(ActiveTool == CanvasTool.Text ? (Action)EditExistingText : DrawingToolSelected ? (Action)FinishDrawingPolygon : FinishPolygon);
            e.Handled = true;
        }
    }

    private SelectionMode selectionMode, gestureSelectionMode;

    private SelectionMode GetSelectionMode(Keys modifiers)
    {
        switch (modifiers & (Keys.Shift | Keys.Alt))
        {
            case Keys.Shift: return SelectionMode.Add;
            case Keys.Alt: return SelectionMode.Subtract;
            case Keys.Shift | Keys.Alt: return SelectionMode.Intersect;
            default: return selectionMode;
        }
    }

    private void CommitSelectionGesture(PixelSelection next, string title)
    {
        if (gestureSelectionMode != SelectionMode.New)
        {
            if (selection == null && gestureSelectionMode != SelectionMode.Add) return;
            if (selection != null) next = selection.Combine(next, gestureSelectionMode);
            if (next == selection) return;
        }
        ChangeSelection(next, title);
    }

    private void SelectionMouseDown(object sender, MouseEventArgs e)
    {
        BeginCanvasGesture(e, ModifierKeys);
    }

    private void BeginCanvasGesture(MouseEventArgs e, Keys modifiers)
    {
        if (e.Button == MouseButtons.Right)
        {
            suppressBrushMenu = false;
            if ((ActiveTool == CanvasTool.Brush || IsShapeTool(ActiveTool)) && (modifiers & Keys.Alt) != 0 &&
                Image != null && !bulkRunning && !drawingDrag && !preview.SpacePressed && !preview.IsPanning)
            {
                brushDragOrigin = preview.ImagePoint(e.Location);
                brushDragSize = (int)ActiveSizeField.Value;
                brushDragX = e.X;
                suppressBrushMenu = resizingBrush = drawingDrag = true;
                preview.Capture = true;
                UpdateCanvasStatus();
                return;
            }
            Point pixelAtClick;
            sliceContextPoint = ActiveTool == CanvasTool.Slice && selectSlices &&
                preview.TryGetPixel(e.Location, out pixelAtClick) ? (Point?)pixelAtClick : null;
            return;
        }
        if (!nudge.IsEmpty) RunFileAction(() => { });
        if (bulkRunning || resizingBrush) return;
        if (Image == null || e.Button != MouseButtons.Left || preview.SpacePressed || preview.IsPanning) return;
        if (ActiveTool == CanvasTool.Crop) { BeginCrop(e.Location); return; }
        if (ActiveTool == CanvasTool.Text) { RunFileAction(() => TextDown(preview.ImagePoint(e.Location))); return; }
        if (placingVerticalGuide.HasValue)
        {
            bool vertical = placingVerticalGuide.Value;
            int? position = SliceGuidePosition(e.Location, vertical);
            if (position.HasValue)
            {
                StopSliceGuidePlacement();
                AddSliceGuide(vertical, position.Value);
            }
            return;
        }
        bool sliceHandleHit = ActiveTool == CanvasTool.Slice && selectSlices &&
            (ModifierKeys & Keys.Shift) == 0 &&
            preview.TryGetSliceHandle(e.Location, out resizingSlice, out sliceResizeHandle);
        if (!sliceHandleHit) resizingSlice = -1;
        Point pixel;
        if (!preview.TryGetPixel(e.Location, out pixel) && !sliceHandleHit &&
            (!IsSelectionTool(ActiveTool) || ActiveTool == CanvasTool.Wand)) return;
        RunFileAction(() =>
        {
            PointF image = preview.ImagePoint(e.Location);
            if (DrawingToolSelected) { DrawingDown(image, pixel); return; }
            if (IsSelectionTool(ActiveTool) && lassoPoints.Count == 0 && magneticLasso == null)
                gestureSelectionMode = GetSelectionMode(ModifierKeys);
            if (ActiveTool == CanvasTool.MagneticLasso)
            {
                AddMagneticAnchor(MagneticCanvasPixel(image));
                return;
            }
            if (ActiveTool == CanvasTool.Wand)
            {
                using (Bitmap content = RenderActiveContent())
                    CommitSelectionGesture(PixelSelection.Wand(content ?? Image, pixel, wandTolerance, contiguous: wandContiguous,
                        sampleSize: ColorSampleSizes[wandSampleSizeIndex]), "Magic wand selection");
                return;
            }
            if (ActiveTool == CanvasTool.PolygonLasso)
            {
                AddLassoPoint(image);
                preview.SetPolygonPointer(image);
                return;
            }
            if (ActiveTool == CanvasTool.Move)
            {
                if (selection != null)
                {
                    if (!selection.Contains(pixel) || !RasterEditable()) return;
                }
                else
                {
                    EditorLayer hit = VisibleLayerAt(layers, pixel);
                    if (hit == null) return;
                    if (hit != activeLayer) SelectLayer(hit);
                    if (!LayerEditable() || System.Linq.Enumerable.Any(LayerCompositor.Enumerate(new[] { activeLayer }), layer => layer.IsLocked))
                        return;
                }
            }
            selectionStart = image;
            selectionShiftReleased = (ModifierKeys & Keys.Shift) == 0;
            if (ActiveTool == CanvasTool.Slice)
            {
                var document = currentDocument;
                movingSlice = false;
                if (selectSlices && !sliceHandleHit)
                {
                    int hit = (ModifierKeys & Keys.Shift) != 0 ? -1 :
                        document.Slices.FindLastIndex(slice => slice.Contains(pixel));
                    if (hit >= 0)
                    {
                        if (!document.IsSliceSelected(hit)) document.AdditionalSelectedSlices.Clear();
                        else if (document.SelectedSlice != hit) document.AdditionalSelectedSlices.Add(document.SelectedSlice);
                        document.AdditionalSelectedSlices.Remove(hit);
                        document.SelectedSlice = hit;
                        RefreshSlices();
                        RefreshToolOptions(true);
                        movingSlice = true;
                    }
                }
            }
            selecting = true;
            if (ActiveTool == CanvasTool.Lasso) AddLassoPoint(image);
            preview.Capture = true;
        });
    }

    private void SelectionMouseMove(object sender, MouseEventArgs e)
    {
        if (Image == null || preview.IsPanning || bulkRunning) return;
        if (placingVerticalGuide.HasValue)
        {
            preview.SetSliceGuidePreview(placingVerticalGuide, SliceGuidePosition(e.Location, placingVerticalGuide.Value));
            return;
        }
        if (ActiveTool == CanvasTool.Crop) { MoveCrop(e.Location); return; }
        if (ActiveTool == CanvasTool.Text) { TextMove(e.Location); return; }
        if (DrawingToolSelected) { DrawingMove(e.Location); return; }
        if (ActiveTool == CanvasTool.MagneticLasso)
        {
            UpdateMagneticPointer(MagneticCanvasPixel(preview.ImagePoint(e.Location)));
            return;
        }
        if (!selecting && lassoPoints.Count == 0)
        {
            if (ActiveTool == CanvasTool.Slice && selectSlices)
            {
                int owner;
                Point handle;
                preview.SetSliceResizeCursor((ModifierKeys & Keys.Shift) == 0 &&
                    preview.TryGetSliceHandle(e.Location, out owner, out handle) ? handle : Point.Empty);
            }
            return;
        }

        PointF image = preview.ImagePoint(e.Location);
        switch (ActiveTool)
        {
            case CanvasTool.PolygonLasso: preview.SetPolygonPointer(image); break;
            case CanvasTool.Move:
                if (selection != null) preview.SetSelectionOffset(MoveOffset(image));
                else
                {
                    var offset = new PointF(
                        Math.Min(Image.Width, Math.Max(-Image.Width, image.X - selectionStart.X)),
                        Math.Min(Image.Height, Math.Max(-Image.Height, image.Y - selectionStart.Y)));
                    if (layerDragPreview == null && !offset.IsEmpty)
                        layerDragPreview = new LayerDragPreview(canvasSize, layers, activeLayer);
                    if (layerDragPreview != null)
                        preview.SetLayerDragPreview(layerDragPreview, offset);
                }
                break;
            case CanvasTool.Lasso: AddLassoPoint(image); break;
            case CanvasTool.Slice:
                if (resizingSlice >= 0)
                    preview.SetSliceDraft(ResizeSliceBounds(image), resizingSlice);
                else if (selectSlices && !movingSlice)
                    preview.SetSliceDraft(SelectionBounds(selectionStart, image), marquee: true);
                else if (movingSlice && currentDocument.AdditionalSelectedSlices.Count > 0)
                    preview.SetSliceDraft(Rectangle.Empty, groupOffset: SliceMoveOffset(image));
                else preview.SetSliceDraft(SliceBounds(image), movingSlice ? currentDocument.SelectedSlice : -1);
                break;
            default: preview.SetSelectionShape(ShapeSelectionBounds(selectionStart, ConstrainSelection(image, ModifierKeys)), ActiveTool == CanvasTool.Ellipse); break;
        }
    }

    private void SelectionMouseUp(object sender, MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Right && suppressBrushMenu)
        {
            // Windows can request the context menu during right-button release.
            preview.BeginInvoke(new Action(() => { if (!resizingBrush) suppressBrushMenu = false; }));
            if (resizingBrush) DrawingUp(e.Location);
            return;
        }
        if (resizingBrush) return;
        if (e.Button != MouseButtons.Left) return;
        if (draggingCrop) { MoveCrop(e.Location); EndCropDrag(); return; }
        if (ActiveTool == CanvasTool.Text) { RunFileAction(() => TextUp(e.Location)); return; }
        if (DrawingToolSelected) { RunFileAction(() => DrawingUp(e.Location)); return; }
        if (!selecting) return;
        selecting = false;
        preview.Capture = false;
        RunFileAction(() =>
        {
            try
            {
                PointF image = preview.ImagePoint(e.Location);
                if (ActiveTool == CanvasTool.Slice) { FinishSlice(image); return; }
                if (ActiveTool == CanvasTool.Move)
                {
                    Point offset = MoveOffset(image);
                    if (offset != Point.Empty) CommitMove(offset);
                }
                else if (ActiveTool == CanvasTool.Lasso)
                {
                    AddLassoPoint(image);
                    if (lassoPoints.Count < 3) return;
                    using (var path = new GraphicsPath())
                    {
                        path.AddPolygon(lassoPoints.ToArray());
                        CommitSelectionGesture(PixelSelection.Shape(Image.Width, Image.Height, path), EditName(ActiveTool.ToString()) + " selection");
                    }
                }
                else
                {
                    using (GraphicsPath path = CreateShape(selectionStart, ConstrainSelection(image, ModifierKeys)))
                        CommitSelectionGesture(PixelSelection.Shape(Image.Width, Image.Height, path), EditName(ActiveTool.ToString()) + " selection");
                }
            }
            finally { CancelSelectionGesture(); }
        });
    }

    private LayerDragPreview layerDragPreview;
    private bool movingSlice;
    private int resizingSlice = -1;
    private Point sliceResizeHandle;
    private bool selectSlices;
    private Point? sliceContextPoint;
    private bool highlightSlices = true;
    private bool snapSlices;
    private enum SliceStyle { Normal, FixedRatio, FixedSize }
    private SliceStyle sliceStyle;
    private Size sliceRatio = new Size(1, 1);
    private Size sliceSize = new Size(64, 64);

    private Rectangle SliceBounds(PointF pointer)
    {
        if (!movingSlice)
        {
            Rectangle free = SelectionBounds(selectionStart, pointer);
            bool left = pointer.X < selectionStart.X, up = pointer.Y < selectionStart.Y;
            if (sliceStyle == SliceStyle.Normal)
                return ResizeSliceEdges(free, new Point(left ? -1 : 1, up ? -1 : 1), Point.Empty);
            int x = (int)Math.Floor(selectionStart.X), y = (int)Math.Floor(selectionStart.Y);
            if (sliceStyle == SliceStyle.FixedSize)
            {
                if (sliceSize.Width > canvasSize.Width || sliceSize.Height > canvasSize.Height) return Rectangle.Empty;
                if (pointer.X < selectionStart.X) x -= sliceSize.Width - 1;
                if (pointer.Y < selectionStart.Y) y -= sliceSize.Height - 1;
                var placed = new Rectangle(Math.Max(0, Math.Min(x, canvasSize.Width - sliceSize.Width)),
                    Math.Max(0, Math.Min(y, canvasSize.Height - sliceSize.Height)), sliceSize.Width, sliceSize.Height);
                placed.Offset(SnapSlicePosition(placed));
                return placed;
            }
            if (free.Width == 1 && free.Height == 1) return free;
            bool horizontal = free.Width >= free.Height;
            double scale = horizontal
                ? (double)free.Width / sliceRatio.Width : (double)free.Height / sliceRatio.Height;
            double limit = Math.Min((double)(left ? x + 1 : canvasSize.Width - x) / sliceRatio.Width,
                (double)(up ? y + 1 : canvasSize.Height - y) / sliceRatio.Height);
            scale = Math.Min(scale, limit);
            if (snapSlices)
            {
                int units = horizontal ? sliceRatio.Width : sliceRatio.Height;
                int size = Math.Max(1, (int)Math.Round(units * scale, MidpointRounding.AwayFromZero));
                int maximum = Math.Max(size, (int)Math.Floor(units * limit));
                bool reverse = horizontal ? left : up;
                int anchor = horizontal ? x : y;
                int edge = reverse ? anchor - size + 1 : anchor + size;
                int delta = SnapSliceAxis(edge, edge, reverse ? size - maximum : 1 - size,
                    reverse ? size - 1 : maximum - size, horizontal);
                if (delta != 0) scale = (double)(size + (reverse ? -delta : delta)) / units;
            }
            int width = Math.Max(1, (int)Math.Round(sliceRatio.Width * scale, MidpointRounding.AwayFromZero));
            int height = Math.Max(1, (int)Math.Round(sliceRatio.Height * scale, MidpointRounding.AwayFromZero));
            return new Rectangle(left ? x - width + 1 : x, up ? y - height + 1 : y, width, height);
        }
        Rectangle bounds = currentDocument.Slices[currentDocument.SelectedSlice];
        bounds.Offset(SliceMoveOffset(pointer));
        return bounds;
    }

    private Point SliceMoveOffset(PointF pointer)
    {
        var document = currentDocument;
        Rectangle bounds = document.Slices[document.SelectedSlice];
        foreach (int i in document.AdditionalSelectedSlices) bounds = Rectangle.Union(bounds, document.Slices[i]);
        Point offset = MoveOffset(pointer);
        if (offset.IsEmpty) return offset;
        var clamped = new Point(Math.Max(-bounds.Left, Math.Min(canvasSize.Width - bounds.Right, offset.X)),
            Math.Max(-bounds.Top, Math.Min(canvasSize.Height - bounds.Bottom, offset.Y)));
        bounds.Offset(clamped);
        return Point.Add(clamped, new Size(SnapSlicePosition(bounds)));
    }

    private Rectangle ResizeSliceBounds(PointF pointer)
    {
        Rectangle bounds = currentDocument.Slices[resizingSlice];
        Point offset = MoveOffset(pointer);
        return offset.IsEmpty ? bounds : ResizeSliceEdges(bounds, sliceResizeHandle, offset);
    }

    private Rectangle ResizeSliceEdges(Rectangle bounds, Point handle, Point offset)
    {
        int left = bounds.Left, right = bounds.Right, top = bounds.Top, bottom = bounds.Bottom;
        if (handle.X < 0)
        {
            left = Math.Max(0, Math.Min(right - 1, left + offset.X));
            left += SnapSliceAxis(left, left, -left, right - left - 1, true);
        }
        if (handle.X > 0)
        {
            right = Math.Min(canvasSize.Width, Math.Max(left + 1, right + offset.X));
            right += SnapSliceAxis(right, right, left + 1 - right, canvasSize.Width - right, true);
        }
        if (handle.Y < 0)
        {
            top = Math.Max(0, Math.Min(bottom - 1, top + offset.Y));
            top += SnapSliceAxis(top, top, -top, bottom - top - 1, false);
        }
        if (handle.Y > 0)
        {
            bottom = Math.Min(canvasSize.Height, Math.Max(top + 1, bottom + offset.Y));
            bottom += SnapSliceAxis(bottom, bottom, top + 1 - bottom, canvasSize.Height - bottom, false);
        }
        return Rectangle.FromLTRB(left, top, right, bottom);
    }

    private Point SnapSlicePosition(Rectangle bounds)
    {
        return new Point(SnapSliceAxis(bounds.Left, bounds.Right, -bounds.Left, canvasSize.Width - bounds.Right, true),
            SnapSliceAxis(bounds.Top, bounds.Bottom, -bounds.Top, canvasSize.Height - bounds.Bottom, false));
    }

    private int SnapSliceAxis(int first, int second, int minimum, int maximum, bool horizontal)
    {
        if (!snapSlices) return 0;
        var document = currentDocument;
        int best = 0, distance = 4;
        for (int i = 0; i < document.Slices.Count; i++)
        {
            if (i == resizingSlice || (movingSlice && document.IsSliceSelected(i))) continue;
            Rectangle target = document.Slices[i];
            int leading = horizontal ? target.Left : target.Top;
            int trailing = horizontal ? target.Right : target.Bottom;
            TestSliceSnap(leading - first, minimum, maximum, ref best, ref distance);
            TestSliceSnap(trailing - first, minimum, maximum, ref best, ref distance);
            TestSliceSnap(leading - second, minimum, maximum, ref best, ref distance);
            TestSliceSnap(trailing - second, minimum, maximum, ref best, ref distance);
        }
        return best;
    }

    private static void TestSliceSnap(int delta, int minimum, int maximum, ref int best, ref int distance)
    {
        int gap = Math.Abs(delta);
        if (delta < minimum || delta > maximum || gap >= distance) return;
        best = delta;
        distance = gap;
    }

    private void FinishSlice(PointF pointer)
    {
        var document = currentDocument;
        if (resizingSlice >= 0)
        {
            Rectangle resized = ResizeSliceBounds(pointer);
            if (resized != document.Slices[resizingSlice])
            {
                document.Slices[resizingSlice] = resized;
                RecordSliceEdit("Resize slice");
            }
            RefreshSlices();
            return;
        }
        if (selectSlices && !movingSlice)
        {
            Rectangle area = SelectionBounds(selectionStart, pointer);
            document.SelectedSlice = -1;
            document.AdditionalSelectedSlices.Clear();
            if (area.Width > 1 || area.Height > 1)
                foreach (SliceLayout.Tile tile in SliceLayout.Resolve(canvasSize, document.Slices))
                    if (tile.Owner >= 0 && tile.Bounds.IntersectsWith(area))
                    {
                        if (document.SelectedSlice < 0) document.SelectedSlice = tile.Owner;
                        else if (document.SelectedSlice != tile.Owner) document.AdditionalSelectedSlices.Add(tile.Owner);
                    }
            RefreshSlices();
            RefreshToolOptions(true);
            return;
        }
        Rectangle bounds = SliceBounds(pointer);
        if (movingSlice)
        {
            if (document.Slices[document.SelectedSlice] != bounds)
            {
                Point offset = SliceMoveOffset(pointer);
                document.Slices[document.SelectedSlice] = bounds;
                foreach (int i in document.AdditionalSelectedSlices)
                {
                    Rectangle other = document.Slices[i];
                    other.Offset(offset);
                    document.Slices[i] = other;
                }
                RecordSliceEdit(document.AdditionalSelectedSlices.Count == 0 ? "Move slice" : "Move slices");
            }
        }
        else
        {
            bool click = SelectionBounds(selectionStart, pointer).Size == new Size(1, 1);
            if (click && sliceStyle != SliceStyle.FixedSize) return;
            if (bounds.Width > 0 && bounds.Height > 0)
            {
                document.SelectedSlice = document.Slices.Count;
                document.AdditionalSelectedSlices.Clear();
                document.Slices.Add(bounds);
                RecordSliceEdit("Create slice");
            }
            else if (sliceStyle == SliceStyle.FixedSize) status.Text = "The fixed slice size exceeds the canvas.";
        }
        RefreshSlices();
        RefreshToolOptions(true);
    }

    private void DeleteSlice()
    {
        var document = currentDocument;
        bool multiple = document.AdditionalSelectedSlices.Count > 0;
        for (int i = document.Slices.Count - 1; i >= 0; i--)
            if (document.IsSliceSelected(i)) document.Slices.RemoveAt(i);
        document.AdditionalSelectedSlices.Clear();
        currentDocument.SelectedSlice = -1;
        RecordSliceEdit(multiple ? "Delete slices" : "Delete slice");
        RefreshSlices();
        RefreshToolOptions(true);
    }

    private void RefreshSlices()
    {
        bool show = currentDocument != null && ActiveTool == CanvasTool.Slice;
        preview.SetSlices(show ? currentDocument.Slices.ToArray() : new Rectangle[0],
            show ? currentDocument.SelectedSlice : -1, show, highlightSlices,
            show ? currentDocument.AdditionalSelectedSlices : null, selectSlices);
        preview.SetSliceGuides(show ? System.Linq.Enumerable.ToArray(currentDocument.VerticalGuides) : new int[0],
            show ? System.Linq.Enumerable.ToArray(currentDocument.HorizontalGuides) : new int[0]);
    }

    private bool? placingVerticalGuide;

    private void BeginSliceGuidePlacement(bool vertical)
    {
        if (currentDocument == null || (vertical ? canvasSize.Width : canvasSize.Height) < 2) return;
        CancelSelectionGesture();
        placingVerticalGuide = vertical;
        preview.SetSliceGuidePreview(placingVerticalGuide, null);
        preview.Focus();
        RefreshToolOptions(true);
    }

    private void StopSliceGuidePlacement()
    {
        if (!placingVerticalGuide.HasValue) return;
        placingVerticalGuide = null;
        preview.SetSliceGuidePreview(null, null);
        RefreshToolOptions(Image != null);
    }

    private int? SliceGuidePosition(Point location, bool vertical)
    {
        Point pixel;
        if (!preview.TryGetPixel(location, out pixel)) return null;
        PointF point = preview.ImagePoint(location);
        int extent = vertical ? canvasSize.Width : canvasSize.Height;
        return Math.Max(1, Math.Min(extent - 1, (int)Math.Round(vertical ? point.X : point.Y)));
    }

    private void AddSliceGuide(bool vertical, int position)
    {
        int limit = vertical ? canvasSize.Width : canvasSize.Height;
        if (currentDocument == null || position < 1 || position >= limit) return;
        var guides = vertical ? currentDocument.VerticalGuides : currentDocument.HorizontalGuides;
        if (!guides.Add(position)) return;
        RecordGuideEdit(vertical ? "Add vertical guide" : "Add horizontal guide");
        RefreshSlices();
        RefreshToolOptions(true);
    }

    private void ClearSliceGuides()
    {
        if (currentDocument.VerticalGuides.Count == 0 && currentDocument.HorizontalGuides.Count == 0) return;
        currentDocument.VerticalGuides.Clear();
        currentDocument.HorizontalGuides.Clear();
        RecordGuideEdit("Clear guides");
        RefreshSlices();
        RefreshToolOptions(true);
    }

    private static int[] SliceEdges(System.Collections.Generic.SortedSet<int> guides, int extent)
    {
        var edges = new System.Collections.Generic.List<int> { 0 };
        foreach (int guide in guides)
            if (guide > 0 && guide < extent) edges.Add(guide);
        edges.Add(extent);
        return edges.ToArray();
    }

    private void CreateSlicesFromGuides()
    {
        var document = currentDocument;
        int[] columns = SliceEdges(document.VerticalGuides, canvasSize.Width);
        int[] rows = SliceEdges(document.HorizontalGuides, canvasSize.Height);
        if (columns.Length == 2 && rows.Length == 2) return;
        var existing = new System.Collections.Generic.HashSet<Rectangle>(document.Slices);
        int previousCount = document.Slices.Count;
        for (int y = 1; y < rows.Length; y++)
            for (int x = 1; x < columns.Length; x++)
            {
                Rectangle cell = Rectangle.FromLTRB(columns[x - 1], rows[y - 1], columns[x], rows[y]);
                if (existing.Add(cell)) document.Slices.Add(cell);
            }
        if (document.Slices.Count != previousCount) RecordSliceEdit("Create slices from guides");
        RefreshSlices();
        RefreshToolOptions(true);
    }

    private async void ExportSlices()
    {
        if (exportingImage) { status.Text = "An image export is already running."; return; }
        var document = currentDocument;
        string folder;
        using (var dialog = new FolderBrowserDialog { Description = "Choose a folder for the slice PNG files." })
        {
            if (dialog.ShowDialog(this) != DialogResult.OK) return;
            folder = dialog.SelectedPath;
        }
        Rectangle[] regions = SliceLayout.Resolve(canvasSize, document.Slices)
            .ConvertAll(tile => tile.Bounds).ToArray();
        string[] paths = new string[regions.Length];
        for (int i = 0; i < paths.Length; i++)
        {
            paths[i] = Path.Combine(folder, string.Format("Slice {0:D2}.png", i + 1));
            RequireSeparateOutput(paths[i]);
            if (File.Exists(paths[i])) throw new IOException("A slice PNG already exists in this folder. Choose a different folder.");
        }
        exportingImage = true;
        status.Text = "Exporting slices";
        try
        {
            SyncTextLayers();
            var history = document.History.Current.Content;
            using (var snapshot = new DocumentHistory.LayerState(layers, canvasSize, history.Revision, history))
                await System.Threading.Tasks.Task.Run(() =>
                {
                    for (int i = 0; i < regions.Length; i++)
                    {
                        Rectangle region = Rectangle.Intersect(regions[i], new Rectangle(Point.Empty, snapshot.Size));
                        if (region.Width <= 0 || region.Height <= 0) continue;
                        WriteSlicePng(snapshot, region, paths[i]);
                    }
                });
            if (!endingWorkspace && currentDocument == document) status.Text = "Exported slices";
        }
        catch (Exception ex)
        {
            if (!endingWorkspace) RunFileAction(() => { throw new IOException("Slice export failed.", ex); });
        }
        finally { exportingImage = false; }
    }

    internal static void WriteSlicePng(DocumentHistory.LayerState snapshot, Rectangle region, string path)
    {
        using (Bitmap slice = LayerCompositor.Render(snapshot.Size, snapshot.Layers, region: region))
        using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write))
            slice.Save(output, ImageFormat.Png);
    }

    private Point MoveOffset(PointF current)
    {
        return new Point(Offset(current.X - selectionStart.X, Image.Width), Offset(current.Y - selectionStart.Y, Image.Height));
    }

    private static int Offset(float distance, int limit)
    {
        return (int)Math.Round(Math.Min(limit, Math.Max(-limit, distance)), MidpointRounding.AwayFromZero);
    }

    private Rectangle SelectionBounds(PointF a, PointF b)
    {
        Rectangle bounds = Rectangle.Intersect(new Rectangle(Point.Empty, Image.Size), ShapeSelectionBounds(a, b));
        return bounds.Width > 0 && bounds.Height > 0 ? bounds : Rectangle.Empty;
    }

    private static Rectangle ShapeSelectionBounds(PointF a, PointF b)
    {
        return Rectangle.FromLTRB((int)Math.Floor(Math.Min(a.X, b.X)), (int)Math.Floor(Math.Min(a.Y, b.Y)),
            (int)Math.Floor(Math.Max(a.X, b.X)) + 1, (int)Math.Floor(Math.Max(a.Y, b.Y)) + 1);
    }

    private Point MagneticCanvasPixel(PointF point)
    {
        return new Point((int)Math.Max(0, Math.Min(Image.Width - 1, Math.Floor(point.X))),
            (int)Math.Max(0, Math.Min(Image.Height - 1, Math.Floor(point.Y))));
    }

    private GraphicsPath CreateShape(PointF a, PointF b)
    {
        var path = new GraphicsPath();
        CanvasView.AddSelectionShape(path, ShapeSelectionBounds(a, b), ActiveTool == CanvasTool.Ellipse);
        return path;
    }

    private void AddLassoPoint(PointF point)
    {
        if (lassoPoints.Count != 0)
        {
            PointF previous = lassoPoints[lassoPoints.Count - 1];
            if (Math.Abs(previous.X - point.X) < .02 && Math.Abs(previous.Y - point.Y) < .02) return;
        }
        lassoPoints.Add(point);
        preview.AppendSelectionVertex(point);
    }

    private sealed class MagneticLassoGesture
    {
        internal OpenCvLiveWire Wire;
        internal Point First, Anchor;
        internal Point? Pointer, TracedTarget, QueuedAnchor;
        internal int AnchorCount;
        internal bool Building, FinishWhenReady;
    }

    private MagneticLassoGesture magneticLasso;

    private void AddMagneticAnchor(Point pixel)
    {
        if (magneticLasso == null)
        {
            Bitmap visible = layerComposite != null && layerComposite.Size == Image.Size ? layerComposite : Image;
            Bitmap snapshot = OpenCvLiveWire.Snapshot(visible);
            var gesture = new MagneticLassoGesture { AnchorCount = 1 };
            magneticLasso = gesture;
            BuildMagneticMap(gesture, pixel, snapshot, visible.Size);
            return;
        }

        MagneticLassoGesture current = magneticLasso;
        if (current.Building) { current.QueuedAnchor = pixel; return; }
        Point anchor = current.Wire.MapPoint(pixel);
        if (current.Anchor == anchor) return;
        PointF first = current.Wire.CanvasPoint(current.First);
        double dx = (pixel.X + .5 - first.X) * preview.Zoom;
        double dy = (pixel.Y + .5 - first.Y) * preview.Zoom;
        if (current.AnchorCount >= 3 && Math.Sqrt(dx * dx + dy * dy) <= EditorUiLayout.Pixels(preview, 7))
        {
            FinishMagneticLasso();
            return;
        }

        try
        {
            PointF[] segment = current.Wire.Trace(anchor);
            preview.SetMagneticTail(null);
            lassoPoints.AddRange(new ArraySegment<PointF>(segment, 1, segment.Length - 1));
            preview.AppendMagneticSegment(segment);
            current.AnchorCount++;
            BuildMagneticMap(current, anchor, null, Size.Empty);
        }
        catch
        {
            CancelSelectionGesture();
            throw;
        }
    }

    private async void BuildMagneticMap(MagneticLassoGesture gesture, Point anchor, Bitmap snapshot, Size originalSize)
    {
        gesture.Building = true;
        UpdateCanvasStatus();
        gesture.TracedTarget = null;
        OpenCvLiveWire wire = gesture.Wire;
        try
        {
            await Task.Run(() =>
            {
                if (snapshot != null)
                {
                    using (snapshot) wire = new OpenCvLiveWire(snapshot, originalSize, installationFolder);
                    anchor = wire.MapPoint(anchor);
                }
                wire.BuildMap(anchor);
            });
            if (magneticLasso != gesture)
            {
                wire.Dispose();
                return;
            }

            gesture.Wire = wire;
            gesture.Anchor = anchor;
            gesture.Building = false;
            UpdateCanvasStatus();
            if (snapshot != null)
            {
                gesture.First = anchor;
                AddLassoPoint(wire.CanvasPoint(anchor));
            }
            if (gesture.FinishWhenReady) FinishMagneticLasso();
            else
            {
                if (gesture.QueuedAnchor.HasValue)
                {
                    Point queued = gesture.QueuedAnchor.Value;
                    gesture.QueuedAnchor = null;
                    AddMagneticAnchor(queued);
                }
                if (gesture.Pointer.HasValue) UpdateMagneticPointer(gesture.Pointer.Value);
            }
        }
        catch (Exception error)
        {
            if (wire != null) wire.Dispose();
            if (magneticLasso != gesture) return;
            gesture.Wire = null;
            gesture.Building = false;
            UpdateCanvasStatus();
            CancelSelectionGesture();
            ShowError(error.Message);
        }
    }

    private void UpdateMagneticPointer(Point pixel)
    {
        MagneticLassoGesture gesture = magneticLasso;
        if (gesture == null) return;
        gesture.Pointer = pixel;
        if (gesture.Building) return;
        Point target = gesture.Wire.MapPoint(pixel);
        if (gesture.TracedTarget == target) return;
        gesture.TracedTarget = target;
        try { preview.SetMagneticTail(target == gesture.Anchor ? null : gesture.Wire.Trace(target)); }
        catch (Exception error)
        {
            CancelSelectionGesture();
            ShowError(error.Message);
        }
    }

    private void FinishMagneticLasso()
    {
        MagneticLassoGesture gesture = magneticLasso;
        if (gesture == null || gesture.AnchorCount < 3) return;
        if (gesture.Building) { gesture.FinishWhenReady = true; return; }
        try
        {
            if (gesture.First != gesture.Anchor)
            {
                PointF[] closing = gesture.Wire.Trace(gesture.First);
                lassoPoints.AddRange(new ArraySegment<PointF>(closing, 1, Math.Max(0, closing.Length - 2)));
            }
            using (var path = new GraphicsPath())
            {
                path.AddPolygon(lassoPoints.ToArray());
                CommitSelectionGesture(PixelSelection.Shape(Image.Width, Image.Height, path), "Magnetic Lasso selection");
            }
        }
        finally { CancelSelectionGesture(); }
    }

    private void FinishPolygon()
    {
        if (ActiveTool == CanvasTool.MagneticLasso) { FinishMagneticLasso(); return; }
        if (ActiveTool != CanvasTool.PolygonLasso || lassoPoints.Count < 3) return;
        using (var path = new GraphicsPath())
        {
            path.AddPolygon(lassoPoints.ToArray());
            CommitSelectionGesture(PixelSelection.Shape(Image.Width, Image.Height, path), EditName(ActiveTool.ToString()) + " selection");
        }
        CancelSelectionGesture();
    }


    // Arrow keys move in the preview first. The move is stored after a short pause or before the next action,
    // so ten key presses are one History step and large pictures stay responsive.
    private readonly Timer nudgeTimer = new Timer { Interval = 600 };
    private Point nudge;
    private Action afterNudge;

    private bool NudgeKey(Keys keys)
    {
        Keys key = keys & Keys.KeyCode, modifiers = keys & Keys.Modifiers;
        int step = modifiers == Keys.Shift ? 10 : 1;
        Point delta = key == Keys.Left ? new Point(-step, 0) : key == Keys.Right ? new Point(step, 0) :
            key == Keys.Up ? new Point(0, -step) : key == Keys.Down ? new Point(0, step) : Point.Empty;
        if (delta.IsEmpty || modifiers != Keys.None && modifiers != Keys.Shift || ActiveTool != CanvasTool.Move ||
            Image == null || !preview.Focused) return false;
        // Keep the arrows from moving the focus away while the canvas is busy.
        if (bulkRunning || endingWorkspace || selecting || preview.IsPanning) return true;
        try { Nudge(delta); }
        catch (Exception error) { ShowError(error.Message); }
        return true;
    }

    private void Nudge(Point delta)
    {
        if (activeLayer == null) return;
        if (nudge.IsEmpty)
        {
            if (!activeLayer.IsVisible) { status.Text = "The selected layer is hidden. Show it before moving it."; return; }
            if (selection != null ? !RasterEditable() : !LayerEditable() ||
                System.Linq.Enumerable.Any(LayerCompositor.Enumerate(new[] { activeLayer }), layer => layer.IsLocked)) return;
        }
        var next = new Point(Offset(nudge.X + delta.X, Image.Width), Offset(nudge.Y + delta.Y, Image.Height));
        nudgeTimer.Stop();
        nudge = next;
        if (selection != null) preview.SetSelectionOffset(next);
        else
        {
            if (layerDragPreview == null) layerDragPreview = new LayerDragPreview(canvasSize, layers, activeLayer);
            preview.SetLayerDragPreview(layerDragPreview, next);
        }
        status.Text = string.Format("Moved {0}, {1} px", next.X, next.Y);
        // Back at the start there is nothing to store.
        if (next.IsEmpty) CancelSelectionGesture();
        else nudgeTimer.Start();
    }

    private void FinishNudge()
    {
        Point offset = nudge;
        nudge = Point.Empty;
        nudgeTimer.Stop();
        if (offset.IsEmpty) return;
        try { CommitMove(offset); }
        finally { CancelSelectionGesture(); }
    }

    private void CommitMove(Point offset)
    {
        if (selection == null) { MoveActiveLayer(offset); return; }
        if (!RasterEditable()) return;
        PixelSelection moved = MoveFloatingPixels(offset);
        dirty = true;
        SetSelection(moved);
        RecordEdit("Move selected pixels");
        if (floating != null) floating.Revision = BitmapRevision.Read(Image);
        RenderLayers();
        UpdateStatus();
    }

    private void CancelSelectionGesture()
    {
        if (!nudge.IsEmpty)
        {
            if (!endingWorkspace && !bulkRunning) { FinishNudge(); return; }
            nudge = Point.Empty;
            nudgeTimer.Stop();
        }
        StopSliceGuidePlacement();
        EndCropDrag();
        bool hadCapture = selecting;
        selecting = false;
        if (hadCapture && preview.Capture) preview.Capture = false;
        lassoPoints.Clear();
        MagneticLassoGesture magnetic = magneticLasso;
        magneticLasso = null;
        if (magnetic != null && !magnetic.Building && magnetic.Wire != null) magnetic.Wire.Dispose();
        if (layerDragPreview != null)
        {
            preview.SetLayerDragPreview(null);
            layerDragPreview.Dispose();
            layerDragPreview = null;
        }
        CancelDrawingGesture();
        CancelTextGesture();
        preview.ClearSelectionFeedback();
        preview.SetSliceDraft(Rectangle.Empty);
        resizingSlice = -1;
        preview.SetSliceResizeCursor(Point.Empty);
        UpdateSelectionCursor(ModifierKeys);
    }

    // Pixels that are being moved stay whole until the selection changes, so dragging them past the edge
    // or across other pixels and back loses nothing.
    private sealed class FloatingPixels
    {
        internal PixelSelection Placed;
        internal byte[] Coverage;
        internal Rectangle Source, UnderArea;
        internal int[] Lifted, Under;
        internal Point Offset;
        internal Bitmap Image, Overflow;
        internal Point OverflowLocation;
        internal long Revision;
        internal bool Spilled;
    }

    private FloatingPixels floating;

    private void DropFloatingPixels()
    {
        if (floating != null && floating.Overflow != null) floating.Overflow.Dispose();
        floating = null;
    }

    private PixelSelection MoveFloatingPixels(Point delta)
    {
        Bitmap image = Image;
        var canvas = new Rectangle(Point.Empty, image.Size);
        if (floating == null || floating.Placed != selection || floating.Image != image ||
            floating.Revision != BitmapRevision.Read(image))
        {
            DropFloatingPixels();
            Rectangle source = selection.Bounds;
            int[] lifted = SelectionPixels.Read(image, source), rest = (int[])lifted.Clone();
            var coverage = new byte[lifted.Length];
            for (int i = 0; i < lifted.Length; i++)
            {
                coverage[i] = selection.Coverage[(source.Y + i / source.Width) * selection.Width + source.X + i % source.Width];
                if (coverage[i] != 0) rest[i] = SelectionPixels.WithCoverage(rest[i], 255 - coverage[i]);
                lifted[i] = coverage[i] == 0 ? 0 : SelectionPixels.WithCoverage(lifted[i], coverage[i]);
            }
            floating = new FloatingPixels { Image = image, Source = source, Coverage = coverage, Lifted = lifted };
            if (!editingMask && activeLayer.OverflowRaster != null)
            {
                floating.Overflow = LayerCompositor.Clone(activeLayer.OverflowRaster);
                floating.OverflowLocation = activeLayer.OverflowLocation;
            }
            SelectionPixels.Write(image, source, rest);
        }
        else if (!floating.UnderArea.IsEmpty) SelectionPixels.Write(image, floating.UnderArea, floating.Under);

        FloatingPixels moving = floating;
        moving.Offset.Offset(delta);
        Rectangle target = moving.Source;
        target.Offset(moving.Offset);
        moving.UnderArea = Rectangle.Intersect(target, canvas);
        var placed = new byte[canvas.Width * canvas.Height];
        if (!moving.UnderArea.IsEmpty)
        {
            Rectangle area = moving.UnderArea;
            moving.Under = SelectionPixels.Read(image, area);
            var result = (int[])moving.Under.Clone();
            for (int i = 0; i < result.Length; i++)
            {
                int x = area.X + i % area.Width, y = area.Y + i / area.Width;
                int from = (y - target.Y) * target.Width + x - target.X;
                result[i] = SelectionPixels.Composite(result[i], moving.Lifted[from]);
                placed[y * canvas.Width + x] = moving.Coverage[from];
            }
            SelectionPixels.Write(image, area, result);
        }
        if (!editingMask) StoreSpilledPixels(moving, target, canvas);
        moving.Placed = new PixelSelection(canvas.Width, canvas.Height, placed);
        moving.Revision = BitmapRevision.Read(image);
        return moving.Placed;
    }

    // What lies past the edge of the canvas stays on the layer, like the rest of a moved layer.
    private void StoreSpilledPixels(FloatingPixels moving, Rectangle target, Rectangle canvas)
    {
        bool spills = false;
        for (int i = 0; i < moving.Lifted.Length && !spills; i++)
            spills = moving.Lifted[i] != 0 && !canvas.Contains(target.X + i % target.Width, target.Y + i / target.Width);
        if (!spills && !moving.Spilled) return;
        Bitmap outside = null;
        Point location = moving.OverflowLocation;
        if (spills)
        {
            Rectangle extent = target;
            if (moving.Overflow != null) extent = Rectangle.Union(extent, new Rectangle(location, moving.Overflow.Size));
            outside = moving.Overflow == null ? new Bitmap(extent.Width, extent.Height, PixelFormat.Format32bppArgb) :
                CanvasPixels.Translate(moving.Overflow, extent.Size, new Point(location.X - extent.X, location.Y - extent.Y));
            location = extent.Location;
            var area = new Rectangle(target.X - extent.X, target.Y - extent.Y, target.Width, target.Height);
            int[] pixels = SelectionPixels.Read(outside, area);
            for (int i = 0; i < pixels.Length; i++) pixels[i] = SelectionPixels.Composite(pixels[i], moving.Lifted[i]);
            SelectionPixels.Write(outside, area, pixels);
        }
        else if (moving.Overflow != null) outside = LayerCompositor.Clone(moving.Overflow);
        if (activeLayer.OverflowRaster != null) activeLayer.OverflowRaster.Dispose();
        activeLayer.OverflowRaster = outside;
        activeLayer.OverflowLocation = outside == null ? Point.Empty : location;
        moving.Spilled = spills;
    }

    private void SetSelection(PixelSelection value)
    {
        if (floating != null && floating.Placed != value) DropFloatingPixels();
        if (value != null && value.Bounds.IsEmpty) value = null;
        GraphicsPath outline = value == null ? null : value.CreateOutline();
        preview.ReplaceSelectionOutline(outline);
        selection = value;
        UpdateSelectionCommands();
        RefreshEditorChrome();
    }

    private void UpdateSelectionCommands()
    {
        bool selected = selection != null;
        cut.Enabled = deleteSelection.Enabled = deselect.Enabled = expand.Enabled = contract.Enabled = feather.Enabled = selected;
        copy.Text = selected ? "&Copy Selected Pixels" : "&Copy image";
    }

    private void SelectAllPixels()
    {
        if (Image == null) return;
        CancelSelectionGesture();
        ChangeSelection(PixelSelection.All(Image.Width, Image.Height), "Select all");
    }

    private void InvertSelection()
    {
        if (Image == null) return;
        if (selection == null) { SelectAllPixels(); return; }
        CancelSelectionGesture();
        ChangeSelection(selection.Invert(), "Invert selection");
    }

    private void ModifySelection(SelectionChange change)
    {
        if (selection == null) return;
        using (var options = new LayerOptionsForm(change + " Selection"))
        {
            var radius = options.Number("Radius (pixels)", change == SelectionChange.Feather ? featherRadius : 3, 1, 200);
            if (options.ShowDialog(this) != DialogResult.OK) return;
            if (change == SelectionChange.Feather) featherRadius = (int)radius.Value;
            ApplySelectionRadius(change, (int)radius.Value);
        }
    }

    private void ApplySelectionRadius(SelectionChange change, int radius)
    {
        if (selection == null) return;
        CancelSelectionGesture();
        ChangeSelection(selection.Modify(change, radius), change + " selection");
    }

    private void ChangeWandTolerance()
    {
        using (var options = new LayerOptionsForm("Magic Wand Tolerance"))
        {
            var tolerance = options.Number("Tolerance (0-255)", wandTolerance, 0, 255);
            if (options.ShowDialog(this) == DialogResult.OK)
            {
                wandTolerance = (int)tolerance.Value;
                RefreshEditorChrome();
                UpdateCanvasStatus();
            }
        }
    }

    private void DeleteSelectedPixels()
    {
        if (selection == null || !RasterEditable()) return;
        CancelSelectionGesture();
        SelectionPixels.Delete(Image, selection);
        FinishEdit(true, "Delete selected pixels");
    }

    private void LayerViaSelection(bool cutPixels)
    {
        if (selection == null || activeLayer == null || activeLayer.Raster == null || editingMask ||
            (cutPixels && activeLayer.IsLocked)) return;

        CancelSelectionGesture();
        Bitmap source = activeLayer.Raster;
        var layer = new EditorLayer(NextRasterLayerName())
            { Raster = new Bitmap(canvasSize.Width, canvasSize.Height, PixelFormat.Format32bppArgb) };
        try
        {
            using (Bitmap selected = SelectionPixels.Copy(source, selection))
                CanvasPixels.CopyRegion(selected, new Rectangle(Point.Empty, selected.Size), layer.Raster, selection.Bounds);
            if (cutPixels) SelectionPixels.Delete(source, selection);
        }
        catch { layer.Dispose(); throw; }
        InsertLayer(layer, cutPixels ? "Layer via cut" : "Layer via copy");
    }

    private void CutSelectedPixels()
    {
        if (selection == null || !RasterEditable()) return;
        CopyImage();
        CancelSelectionGesture();
        SelectionPixels.Delete(Image, selection);
        FinishEdit(true, "Cut selected pixels");
        status.Text = "Cut selected pixels to clipboard";
    }
}

internal sealed partial class SindriWindow
{
    private readonly System.Collections.Generic.List<PointF> drawingPoints = new System.Collections.Generic.List<PointF>();

    private bool paletteTargetsForeground = true;
    private Color foreground = Color.Black, background = Color.White;
    private readonly SindriPalette palette = SindriPalette.OpenDefault();
    private int brushSize = 12, brushHardness = 75, drawingOpacity = 100, fillTolerance = 32;
    private EraserMode eraserMode;
    private readonly PaintSettings pencilSettings = new PaintSettings { Size = 1, Hardness = 100 };
    private readonly PaintSettings brushSettings = new PaintSettings { Size = 12, Hardness = 75 };
    private PaintSettings ActivePaintSettings { get { return ActiveTool == CanvasTool.Pencil ? pencilSettings : brushSettings; } }
    private bool IsPaintTool { get { return ActiveTool == CanvasTool.Brush || ActiveTool == CanvasTool.Pencil; } }
    private readonly System.Collections.Generic.List<PaintSample> paintSamples = new System.Collections.Generic.List<PaintSample>();
    private readonly Timer airbrushTimer = new Timer { Interval = 40 };
    private readonly Timer brushBusyDelay = new Timer { Interval = 150 };
    private LivePaintStroke livePaint;
    private PaintStroke brushDraft;
    private GraphicsPath pendingPaintDraft;
    private bool fillShapes, drawingDrag;
    private PointF drawingStart;
    private readonly GraphicsPath drawingPolygonVertices = new GraphicsPath();
    private PointF? drawingPreviewPoint;
    private Point? retouchSource;
    private int retouchStrength = 100;

    private bool SamplingToolSelected { get { return ActiveTool == CanvasTool.CloneStamp || ActiveTool == CanvasTool.HealingBrush; } }
    private bool RetouchStrokeSelected { get { return ActiveTool == CanvasTool.SpotHealingBrush || ActiveTool >= CanvasTool.CloneStamp && ActiveTool <= CanvasTool.Burn; } }

    private void UpdateRetouchSource()
    {
        Point? marker = SamplingToolSelected ? retouchSource : null;
        preview.RetouchSource = marker;
    }

    private void ClearRetouchSource()
    {
        retouchSource = null;
        UpdateRetouchSource();
    }

    private RetouchMode CurrentRetouchMode()
    {
        switch (ActiveTool)
        {
            case CanvasTool.CloneStamp: return RetouchMode.Clone;
            case CanvasTool.HealingBrush: return RetouchMode.Heal;
            case CanvasTool.Smudge: return RetouchMode.Smudge;
            case CanvasTool.Dodge: return RetouchMode.Dodge;
            default: return RetouchMode.Burn;
        }
    }

    private static readonly string[] GradientShapeNames = { "Linear", "Radial", "Angle", "Reflected", "Diamond" };
    private static readonly string[] GradientColorNames = { "Two colors", "Fade out", "Rainbow", "Sunset", "Ocean", "Gold", "Custom" };
    private static readonly GradientStop[][] GradientPresets = {
        GradientStop.Even(0xE53935, 0xFDD835, 0x43A047, 0x00ACC1, 0x1E50E5, 0x8E24AA, 0xE53935),
        GradientStop.Even(0x2B1B4D, 0x8E2F6B, 0xF2643D, 0xFFD27A),
        GradientStop.Even(0x04203F, 0x0B6E99, 0x47C4C1, 0xE8FBF5),
        GradientStop.Even(0x5C3A0A, 0xC9922E, 0xFFF3B8, 0xB97C1F, 0x6B430C)
    };
    private GradientShape gradientShape;
    private int gradientColors;
    private bool gradientReversed;
    private GradientStop[] customGradient = GradientStop.Even(0x000000, 0x808080, 0xFFFFFF);
    private GradientBar gradientBar;

    private GradientStop[] CurrentGradient()
    {
        GradientStop[] stops = gradientColors == 0 ? new[] { new GradientStop(0, foreground), new GradientStop(1, background) } :
            gradientColors == 1 ? new[] { new GradientStop(0, foreground), new GradientStop(1, Color.FromArgb(0, foreground)) } :
            gradientColors == GradientColorNames.Length - 1 ? customGradient : GradientPresets[gradientColors - 2];
        return gradientReversed ? GradientStop.Reverse(stops) : stops;
    }

    private void AddGradientOptions()
    {
        Func<CanvasTool, bool> gradient = tool => tool == CanvasTool.Gradient;
        AddToolChoice("Shape", GradientShapeNames, null, () => (int)gradientShape, value => { gradientShape = (GradientShape)value; UpdateCanvasStatus(); }, gradient);
        AddToolChoice("Colors", GradientColorNames, null, () => gradientColors, value => { gradientColors = value; gradientBar.Invalidate(); }, gradient);
        gradientBar = new GradientBar { Size = new Size(ToolSettingRowWidth, 38), Margin = new Padding(0, 0, 0, 6), BackColor = Color.Transparent,
            Read = CurrentGradient,
            PickColor = color =>
            {
                using (var dialog = new SindriColorPicker("Gradient Color", color, palette))
                    return dialog.ShowDialog(this) == DialogResult.OK ? (Color?)dialog.SelectedColor : null;
            },
            // Changing any gradient makes it the custom one, in the direction it is shown.
            Changed = stops =>
            {
                customGradient = stops;
                gradientReversed = false;
                if (gradientColors != GradientColorNames.Length - 1 || Image != null)
                {
                    gradientColors = GradientColorNames.Length - 1;
                    RefreshToolOptions(Image != null);
                }
            } };
        toolOptionList.Controls.Add(gradientBar);
        refreshToolOptions.Add(tool => { gradientBar.Visible = gradient(tool); gradientBar.Invalidate(); });
        AddToggleOption("Reverse", () => gradientReversed, value => { gradientReversed = value; gradientBar.Invalidate(); }, gradient);
    }

    private bool DrawingToolSelected { get { return ActiveTool >= CanvasTool.Brush && ActiveTool < CanvasTool.MagneticLasso; } }
    private bool StrokeToolSelected { get { return ActiveTool == CanvasTool.Brush || ActiveTool == CanvasTool.Pencil || ActiveTool == CanvasTool.Eraser || RetouchStrokeSelected; } }

    private void ChooseDrawingColor(bool front)
    {
        paletteTargetsForeground = front;
        using (var dialog = new SindriColorPicker(front ? "Foreground Color" : "Background Color", front ? foreground : background, palette))
        {
            if (dialog.ShowDialog(this) == DialogResult.OK) SetDrawingColor(dialog.SelectedColor, front);
            else RefreshDrawingColors();
        }
    }

    private ToolStripMenuItem CreateColorMenu()
    {
        var menu = new ToolStripMenuItem("C&olors");
        AddCommand(menu, "Show &Palette", Keys.None, () => ((TabControl)palettePage.Parent).SelectedTab = palettePage);
        return menu;
    }

    private void SwapDrawingColors()
    {
        Color previous = foreground;
        foreground = background;
        background = previous;
        RefreshDrawingColors();
    }

    private void ResetDrawingColors()
    {
        foreground = Color.Black;
        background = Color.White;
        RefreshDrawingColors();
    }
    private void SetDrawingColor(Color color, bool front)
    {
        if (front) foreground = color;
        else background = color;
        palette.Record(color);
        RefreshDrawingColors();
    }

    private string DrawingHint()
    {
        switch (ActiveTool)
        {
            case CanvasTool.Text: return preview.TextDraft != null
                ? "Type now, click to reposition, Ctrl+Enter to apply"
                : "Drag to mark a text box or click to place text. Double-click text to edit";
            case CanvasTool.Eyedropper: return "Click or drag to sample a color";
            case CanvasTool.Bucket: return "Paint bucket tolerance " + fillTolerance;
            case CanvasTool.Gradient: return (gradientShape == GradientShape.Linear ? "Drag from the first color to the last" :
                "Drag outward from the center") + ". Hold Shift for level, upright or diagonal";
            case CanvasTool.Polygon: return "Click vertices, then Enter to draw";
            case CanvasTool.Brush:
            case CanvasTool.Pencil: return ActivePaintSettings.Size + " px, " + ActivePaintSettings.Opacity + "% opacity. Hold Shift for a straight line";
            case CanvasTool.CloneStamp:
            case CanvasTool.HealingBrush:
                return retouchSource.HasValue ? "Paint to retouch. Alt-click to sample again." : "Click to sample, then paint.";
            case CanvasTool.Eraser: return brushSize + " px, " + drawingOpacity + "% opacity. Hold Shift for a straight line";
            case CanvasTool.SpotHealingBrush: return "Paint over a blemish to heal it from nearby pixels";
            case CanvasTool.Smudge:
            case CanvasTool.Dodge:
            case CanvasTool.Burn: return brushSize + " px, " + retouchStrength + "% strength";
            case CanvasTool.Line: return brushSize + " px, " + drawingOpacity + "% opacity. Hold Shift for level, upright or diagonal";
            case CanvasTool.RectangleShape: return brushSize + " px, " + drawingOpacity + "% opacity. Hold Shift for a square";
            case CanvasTool.EllipseShape: return brushSize + " px, " + drawingOpacity + "% opacity. Hold Shift for a circle";
            default: return brushSize + " px, " + drawingOpacity + "% opacity";
        }
    }

    private bool samplingColor;
    private bool suppressBrushMenu, resizingBrush;
    private PointF brushDragOrigin;
    private int brushDragSize, brushDragX;

    private bool TryResizeBrush(Point client)
    {
        if (!resizingBrush) return false;
        // Measure in screen pixels so the same motion works at every zoom.
        int dx = client.X - brushDragX;
        var field = ActiveSizeField;
        field.Value = Math.Max(field.Minimum, Math.Min(field.Maximum, brushDragSize + dx));
        return true;
    }

    private bool TemporaryEyedropper(Keys modifiers)
    {
        return (IsPaintTool || ActiveTool == CanvasTool.Bucket) &&
            (drawingDrag ? samplingColor : (modifiers & Keys.Alt) != 0);
    }

    private void DrawingDown(PointF imagePoint, Point pixel)
    {
        BeginDrawing(imagePoint, pixel, ModifierKeys);
    }

    // Shift keeps the Eraser on a straight line. A line stays a line until release, so letting go of Shift first is harmless.
    private PointF? eraseLineStart;
    private bool eraseLineDragged;

    private PointF UpdateEraseLine(PointF pointer)
    {
        PointF from, to;
        PlaceLine(eraseLineStart.Value, pointer, brushSize, ref eraseLineDragged,
            currentDocument.EraseEndCanvas == Image.Size ? currentDocument.EraseEnd : null, out from, out to);
        preview.ExtendEraseLine(from, to);
        return to;
    }

    // Decides where a line made with Shift runs. A drag draws it from the press, a click continues the previous stroke.
    private void PlaceLine(PointF press, PointF pointer, int size, ref bool dragged, PointF? previousEnd, out PointF from, out PointF to)
    {
        from = to = press;
        // The pointer often slips during a click. Until it leaves the tip's own footprint, this is still a click.
        double slip = Math.Min(EditorUiLayout.Pixels(preview, 120), Math.Max(EditorUiLayout.Pixels(preview, 24), size * preview.Zoom)) / preview.Zoom;
        double dx = pointer.X - press.X, dy = pointer.Y - press.Y;
        dragged |= dx * dx + dy * dy > slip * slip;
        if (!dragged && previousEnd.HasValue) from = previousEnd.Value;
        else to = LineEnd(press, pointer, size);
    }

    private PointF? paintLineStart;
    private bool paintLineDragged;
    private int paintLineBase;
    private PointF paintLineFrom, paintLineTo;
    private Point paintPress;
    // Painting a long line with a large tip takes a while. Then a plain line follows the pointer,
    // and the real stroke replaces it when the pointer pauses or the button is released.
    private readonly Timer paintLineTimer = new Timer { Interval = 90 };
    private long paintLineCost;
    private bool paintLineWaiting;

    private void BeginPaintLine(PointF start, bool dragged)
    {
        paintLineStart = start;
        paintLineDragged = dragged;
        // What was drawn freely before Shift was pressed stays.
        paintLineBase = dragged ? paintSamples.Count : 0;
        paintLineFrom = paintLineTo = new PointF(float.NaN, float.NaN);
        paintLineCost = 0;
        airbrushTimer.Stop();
        if (livePaint != null) { livePaint.Cancel(); livePaint = null; }
    }

    // The line changes with every movement, so the stroke is painted again from its fixed part.
    private void UpdatePaintLine(PointF pointer, bool finish = false)
    {
        PointF from, to;
        float pressure = finish || preview.PenPressure <= 0 ? paintSamples[paintSamples.Count - 1].Pressure : preview.PenPressure;
        PlaceLine(paintLineStart.Value, pointer, ActivePaintSettings.Size, ref paintLineDragged,
            currentDocument.PaintEndCanvas == Image.Size ? currentDocument.PaintEnd : null, out from, out to);
        if (from == paintLineFrom && to == paintLineTo)
        {
            if (finish && paintLineWaiting) PaintLine();
            return;
        }
        paintLineFrom = from; paintLineTo = to;
        float startPressure = paintSamples[Math.Max(0, paintLineBase - 1)].Pressure;
        paintSamples.RemoveRange(paintLineBase, paintSamples.Count - paintLineBase);
        if (paintLineBase == 0) paintSamples.Add(new PaintSample(from, startPressure));
        paintSamples.Add(new PaintSample(to, pressure));
        if (finish || paintLineCost < 45) { PaintLine(); return; }

        paintLineWaiting = true;
        paintLineTimer.Stop();
        paintLineTimer.Start();
        brushDraft = null;
        PaintSettings settings = ActivePaintSettings;
        preview.SetDrawingDraft(PaintLinePath(), Color.FromArgb((foreground.A * settings.Opacity + 50) / 100, foreground), settings.Size,
            ActiveTool == CanvasTool.Pencil, selection);
    }

    private GraphicsPath PaintLinePath()
    {
        var path = new GraphicsPath();
        for (int i = 1; i < paintLineBase; i++) path.AddLine(paintSamples[i - 1].Position, paintSamples[i].Position);
        path.AddLine(paintLineFrom, paintLineFrom == paintLineTo ? new PointF(paintLineTo.X + .001f, paintLineTo.Y) : paintLineTo);
        return path;
    }

    private void PaintLine()
    {
        paintLineTimer.Stop();
        paintLineWaiting = false;
        var time = System.Diagnostics.Stopwatch.StartNew();
        PaintStroke stroke = PaintStroke.Create(Image, selection, paintSamples, ActivePaintSettings,
            ActiveTool == CanvasTool.Pencil, foreground, background, paintPress);
        brushDraft = stroke;
        if (stroke != null)
        {
            if (editingMask) stroke.ShowThroughMask(layers, activeLayer);
            // Smoothing trails behind the pointer, so the free part first catches up with the start of the line.
            for (int i = 0; i < paintSamples.Count; i++)
                stroke.TraceSample(paintSamples[i], i == paintLineBase - 1 || i == paintSamples.Count - 1);
        }
        SetDrawingPreview(PaintLinePath(), true);
        paintLineCost = time.ElapsedMilliseconds;
    }

    private PointF LineEnd(PointF start, PointF end, int size)
    {
        // Within two degrees of level or upright, the line becomes exactly that.
        const float nearly = .035f;
        if (Math.Abs(end.Y - start.Y) < Math.Abs(end.X - start.X) * nearly) end.Y = start.Y;
        else if (Math.Abs(end.X - start.X) < Math.Abs(end.Y - start.Y) * nearly) end.X = start.X;
        // Outside the canvas, stop along the line so that its direction stays the same.
        float part = Math.Min(PartInside(start.X, end.X, Image.Width + size, size), PartInside(start.Y, end.Y, Image.Height + size, size));
        return new PointF(start.X + (end.X - start.X) * part, start.Y + (end.Y - start.Y) * part);
    }

    private static float PartInside(float start, float end, int limit, int size)
    {
        if (end > limit) return (limit - start) / (end - start);
        return end < -size ? (-size - start) / (end - start) : 1;
    }

    private void BeginDrawing(PointF imagePoint, Point pixel, Keys modifiers)
    {
        // Keep the gesture fixed even if Alt is released before the mouse button.
        if (ActiveTool == CanvasTool.Eyedropper || TemporaryEyedropper(modifiers))
        {
            UpdateEyedropperSample(pixel, imagePoint);
            samplingColor = drawingDrag = true;
            preview.Capture = true;
            return;
        }
        if (activeLayer != null && !activeLayer.IsVisible)
        {
            ShowError("The layer \"" + activeLayer.Name + "\" is hidden, so you would not see your changes. Show the layer first.");
            return;
        }
        if (!RasterEditable()) return;
        if (SamplingToolSelected && (!retouchSource.HasValue || (modifiers & Keys.Alt) != 0))
        {
            retouchSource = pixel;
            UpdateRetouchSource();
            UpdateCanvasStatus();
            return;
        }
        switch (ActiveTool)
        {
            case CanvasTool.Bucket:
                FinishDrawing(DrawingPixels.Bucket(Image, selection, pixel, foreground, fillTolerance, drawingOpacity));
                return;
            case CanvasTool.Polygon:
                int count = drawingPoints.Count;
                if (count != 0) imagePoint = ConstrainDrawing(drawingPoints[count - 1], imagePoint, modifiers);
                if (AddDrawingPoint(imagePoint) && count != 0)
                    drawingPolygonVertices.AddLine(drawingPoints[count - 1], imagePoint);
                DrawPolygonPreview(imagePoint);
                return;
        }
        drawingStart = imagePoint;
        drawingDrag = true;
        preview.Capture = true;
        if (StrokeToolSelected)
        {
            drawingPoints.Add(imagePoint);
            if (ActiveTool == CanvasTool.Eraser)
            {
                preview.EraseStroke = new EraseStroke(Image, selection, brushSize, brushHardness,
                    drawingOpacity, NeedsProject() ? layers : null, activeLayer, editingMask, eraserMode);
                preview.ExtendErase(imagePoint, imagePoint);
                if ((modifiers & Keys.Shift) != 0)
                {
                    eraseLineStart = imagePoint;
                    UpdateEraseLine(imagePoint);
                }
                return;
            }
            if (IsPaintTool)
            {
                paintPress = pixel;
                CapturePaintSample(imagePoint);
                if ((modifiers & Keys.Shift) != 0)
                {
                    BeginPaintLine(imagePoint, false);
                    UpdatePaintLine(imagePoint);
                    return;
                }
                bool backgroundStroke = ShouldProcessStroke(ActivePaintSettings.Size, 1);
                if (backgroundStroke || editingMask || ActiveTool == CanvasTool.Brush)
                {
                    PaintStroke stroke = PaintStroke.Create(Image, selection, paintSamples, ActivePaintSettings,
                        ActiveTool == CanvasTool.Pencil, foreground, background);
                    if (editingMask || ActiveTool == CanvasTool.Brush) brushDraft = stroke;
                    if (editingMask && stroke != null) stroke.ShowThroughMask(layers, activeLayer);
                    if (stroke != null && backgroundStroke)
                    {
                        livePaint = new LivePaintStroke(stroke);
                        livePaint.Enqueue(paintSamples[0], false);
                    }
                    else if (stroke != null) stroke.TraceSample(paintSamples[0], false);
                }
                if (ActiveTool == CanvasTool.Brush && brushSettings.Airbrush) airbrushTimer.Start();
            }
            var draft = new GraphicsPath();
            PointF tip = ActiveTool == CanvasTool.Pencil ? PixelCenter(imagePoint) : imagePoint;
            draft.AddLine(tip, new PointF(tip.X + .001f, tip.Y));
            SetDrawingPreview(draft, true);
        }
    }

    private PointF DrawingPoint(Point client)
    {
        PointF p = preview.ImagePoint(client);
        // Keep captured drags bounded when the pointer leaves a highly zoomed-out canvas.
        int border = Math.Max(1, IsPaintTool ? ActivePaintSettings.Size : brushSize);
        return new PointF(Math.Min(Image.Width + border, Math.Max(-border, p.X)),
            Math.Min(Image.Height + border, Math.Max(-border, p.Y)));
    }

    private PointF ConstrainDrawing(PointF start, PointF end, Keys modifiers)
    {
        if ((modifiers & Keys.Shift) == 0) return end;
        if (ActiveTool == CanvasTool.RectangleShape || ActiveTool == CanvasTool.EllipseShape) return SquareEnd(start, end);
        if (ActiveTool == CanvasTool.Line || ActiveTool == CanvasTool.Polygon)
            return AngleEnd(PixelCenter(start), PixelCenter(end));
        return ActiveTool == CanvasTool.Gradient ? AngleEnd(start, end) : end;
    }

    // The longer side decides. Counting whole pixels makes both sides exactly equal.
    private static PointF SquareEnd(PointF start, PointF end)
    {
        double x = Math.Floor(start.X), y = Math.Floor(start.Y), dx = Math.Floor(end.X) - x, dy = Math.Floor(end.Y) - y;
        double side = Math.Max(Math.Abs(dx), Math.Abs(dy));
        return new PointF((float)(x + (dx < 0 ? -side : side)) + .5f, (float)(y + (dy < 0 ? -side : side)) + .5f);
    }

    // Level, upright or exactly diagonal, whichever is nearest.
    private static PointF AngleEnd(PointF start, PointF end)
    {
        double dx = end.X - start.X, dy = end.Y - start.Y, wide = Math.Abs(dx), high = Math.Abs(dy);
        const double limit = .41421356; // tan(22.5 degrees)
        if (high <= wide * limit) return new PointF(end.X, start.Y);
        if (wide <= high * limit) return new PointF(start.X, end.Y);
        double side = Math.Round((wide + high) / 2);
        return new PointF((float)(start.X + Math.Sign(dx) * side), (float)(start.Y + Math.Sign(dy) * side));
    }

    // Pressing or releasing Shift changes the shape at once, without waiting for the mouse.
    private void RefreshConstraint(Keys modifiers)
    {
        if (!preview.IsHandleCreated || Image == null || bulkRunning || preview.IsPanning) return;
        Point cursor = preview.PointToClient(Control.MousePosition);
        if (drawingDrag && !StrokeToolSelected && !samplingColor && !resizingBrush || ActiveTool == CanvasTool.Polygon && drawingPoints.Count != 0)
            ContinueDrawing(cursor, modifiers);
        else if (selecting && (ActiveTool == CanvasTool.Rectangle || ActiveTool == CanvasTool.Ellipse))
            preview.SetSelectionShape(ShapeSelectionBounds(selectionStart, ConstrainSelection(preview.ImagePoint(cursor), modifiers)), ActiveTool == CanvasTool.Ellipse);
    }

    // Shift held at the press adds to the selection. Pressed after that, it makes a square or circle.
    private bool selectionShiftReleased;

    private PointF ConstrainSelection(PointF pointer, Keys modifiers)
    {
        if ((modifiers & Keys.Shift) == 0) { selectionShiftReleased = true; return pointer; }
        return selectionShiftReleased ? SquareEnd(selectionStart, pointer) : pointer;
    }

    private void DrawingMove(Point client)
    {
        ContinueDrawing(client, ModifierKeys);
    }

    private void ContinueDrawing(Point client, Keys modifiers)
    {
        if (!drawingDrag && drawingPoints.Count == 0) return;
        if (TryResizeBrush(client)) return;
        if (samplingColor)
        {
            RefreshEyedropperSample(client);
            return;
        }
        PointF point = DrawingPoint(client);
        if (ActiveTool == CanvasTool.Polygon && drawingPoints.Count != 0)
            DrawPolygonPreview(ConstrainDrawing(drawingPoints[drawingPoints.Count - 1], point, modifiers));
        if (!drawingDrag) return;
        if (StrokeToolSelected)
        {
            PointF previous = drawingPoints[drawingPoints.Count - 1];
            if (preview.EraseStroke != null && !eraseLineStart.HasValue && (modifiers & Keys.Shift) != 0)
            {
                // Shift was pressed during the stroke, so the line starts here.
                eraseLineStart = previous;
                eraseLineDragged = true;
            }
            if (eraseLineStart.HasValue)
            {
                UpdateEraseLine(preview.ImagePoint(client));
                return;
            }
            if (IsPaintTool && !paintLineStart.HasValue && (modifiers & Keys.Shift) != 0) BeginPaintLine(previous, true);
            if (paintLineStart.HasValue)
            {
                UpdatePaintLine(preview.ImagePoint(client));
                return;
            }
            if (IsPaintTool) CapturePaintSample(point);
            if (AddDrawingPoint(point))
            {
                if (preview.EraseStroke != null)
                    preview.ExtendErase(previous, point);
                else if (ActiveTool == CanvasTool.Pencil)
                    preview.AppendDrawingSegment(PixelCenter(previous), PixelCenter(point));
                else preview.AppendDrawingSegment(previous, point);
            }
        }
        else
        {
            point = ConstrainDrawing(drawingStart, point, modifiers);
            PointF key = ActiveTool == CanvasTool.Gradient ? point : PixelCenter(point);
            if (drawingPreviewPoint == key) return;
            drawingPreviewPoint = key;
            SetDrawingPreview(DrawingShape(drawingStart, point), ActiveTool != CanvasTool.Gradient);
        }
    }

    private void DrawingUp(Point client)
    {
        EndDrawing(client, ModifierKeys);
    }

    private void EndDrawing(Point client, Keys modifiers)
    {
        if (!drawingDrag) return;
        if (TryResizeBrush(client))
        {
            // End only the resize. A polygon may already have vertices.
            resizingBrush = drawingDrag = false;
            preview.Capture = false;
            if (ActiveTool == CanvasTool.Polygon && drawingPoints.Count != 0)
                DrawPolygonPreview(DrawingPoint(client));
            UpdateCanvasStatus();
            return;
        }
        drawingDrag = false;
        preview.Capture = false;
        try
        {
            if (samplingColor)
            {
                RefreshEyedropperSample(client);
                Color sample = eyedropperPreviewColor;
                SetDrawingColor(sample, ActiveTool != CanvasTool.Eyedropper || paletteTargetsForeground);
                UpdateCanvasStatus();
                status.Text = string.Format("Picked #{0:X2}{1:X2}{2:X2}, alpha {3}", sample.R, sample.G, sample.B, sample.A);
                return;
            }
            PointF end = DrawingPoint(client);
            bool changed;
            if (StrokeToolSelected)
            {
                if (preview.EraseStroke != null)
                {
                    PointF previous = drawingPoints[drawingPoints.Count - 1];
                    if (eraseLineStart.HasValue) end = UpdateEraseLine(preview.ImagePoint(client));
                    else if (AddDrawingPoint(end)) preview.ExtendErase(previous, end);
                    currentDocument.EraseEnd = end;
                    currentDocument.EraseEndCanvas = Image.Size;
                    FinishEdit(preview.EraseStroke.Commit(layerComposite), "Eraser", true);
                    return;
                }
                if (paintLineStart.HasValue)
                {
                    UpdatePaintLine(preview.ImagePoint(client), true);
                    RememberPaintEnd(paintLineTo);
                    if (brushDraft != null) ApplyPaintStroke();
                    return;
                }
                AddDrawingPoint(end);
                PointF[] points = drawingPoints.ToArray();
                if (ActiveTool == CanvasTool.HealingBrush)
                {
                    ApplyHealingStroke(points);
                    return;
                }
                if (ActiveTool == CanvasTool.SpotHealingBrush)
                {
                    ApplySpotHealingStroke(points);
                    return;
                }
                if (IsPaintTool)
                {
                    CapturePaintSample(end, true);
                    RememberPaintEnd(end);
                    ApplyPaintStroke();
                    return;
                }
                RasterEdit edit = RetouchPixels.Capture(Image, selection, points, CurrentRetouchMode(), retouchSource,
                    brushSize, brushHardness, retouchStrength);
                ApplyRasterEdit(edit, points.Length);
                return;
            }
            else if (ActiveTool == CanvasTool.Gradient)
                changed = DrawingPixels.Gradient(Image, selection, drawingStart, ConstrainDrawing(drawingStart, end, modifiers),
                    CurrentGradient(), gradientShape, drawingOpacity);
            else
            {
                end = ConstrainDrawing(drawingStart, end, modifiers);
                using (GraphicsPath path = DrawingShape(drawingStart, end))
                    ApplyRasterEdit(DrawingPixels.CaptureShape(Image, selection, path, foreground, brushSize,
                        drawingOpacity, fillShapes && ActiveTool != CanvasTool.Line), path.PointCount);
                return;
            }
            FinishDrawing(changed);
        }
        finally { CancelDrawingGesture(); }
    }

    private void FinishDrawingPolygon()
    {
        if (ActiveTool != CanvasTool.Polygon || drawingPoints.Count < 3 || !RasterEditable()) return;
        try
        {
            using (var path = new GraphicsPath())
            {
                path.AddPolygon(drawingPoints.ToArray());
                ApplyRasterEdit(DrawingPixels.CaptureShape(Image, selection, path, foreground, brushSize,
                    drawingOpacity, fillShapes, strokeWhenFilled: true), path.PointCount);
            }
        }
        finally { CancelDrawingGesture(); }
    }

    private void ApplyHealingStroke(PointF[] points)
    {
        Bitmap target = Image;
        HealingStroke stroke = HealingStroke.Capture(target, selection, points, retouchSource, brushSize, brushHardness, retouchStrength);
        if (stroke != null) ProcessRasterEdit(target, stroke.Area, stroke.Pixels, stroke.Blend, "Healing Brush");
    }

    private void ApplySpotHealingStroke(PointF[] points)
    {
        Bitmap target = Image;
        SpotHealingStroke stroke = SpotHealingStroke.Capture(target, selection, points, brushSize, brushHardness, retouchStrength);
        if (stroke != null) ProcessRasterEdit(target, stroke.Area, stroke.Pixels, stroke.Blend, "Spot Healing Brush");
    }

    private void RememberPaintEnd(PointF end)
    {
        currentDocument.PaintEnd = end;
        currentDocument.PaintEndCanvas = Image.Size;
    }

    private void ApplyPaintStroke()
    {
        Bitmap target = Image;
        string tool = EditName(ActiveTool.ToString());
        GraphicsPath draft = preview.RetainDrawingDraft();
        if (livePaint != null)
        {
            LivePaintStroke rendering = livePaint;
            livePaint = null;
            Task ready = rendering.Finish(paintSamples[paintSamples.Count - 1]);
            if (ready.Status == TaskStatus.RanToCompletion)
                FinishPaintEdit(rendering.Stroke.Commit(), tool, draft);
            else
                ProcessBrushWork(target, token =>
                {
                    try { ready.Wait(token); return true; }
                    finally { if (token.IsCancellationRequested) rendering.Cancel(); }
                }, rendering.Stroke.Commit, tool, draft);
            return;
        }

        if (brushDraft != null)
        {
            brushDraft.TraceSample(paintSamples[paintSamples.Count - 1], true);
            FinishPaintEdit(brushDraft.Commit(), tool, draft);
            return;
        }
        PaintSample[] samples = paintSamples.ToArray();
        PaintSettings settings = ActivePaintSettings;
        PaintStroke stroke = PaintStroke.Create(target, selection, samples, settings,
            ActiveTool == CanvasTool.Pencil, foreground, background);
        if (stroke == null)
        {
            preview.RemoveRetainedPaintDraft(draft);
            return;
        }
        if (ShouldProcessStroke(settings.Size, samples.Length))
        {
            ProcessBrushWork(target, token => { stroke.Trace(samples, token); return true; }, stroke.Commit, tool, draft);
            return;
        }
        stroke.Trace(samples, CancellationToken.None);
        FinishPaintEdit(stroke.Commit(), tool, draft);
    }

    private void FinishPaintEdit(bool changed, string tool, GraphicsPath draft)
    {
        if (!changed) preview.RemoveRetainedPaintDraft(draft);
        FinishEdit(changed, tool, true);
    }

    private bool ShouldProcessStroke(int size, int points)
    {
        return Visible && IsHandleCreated && (size >= 96 || (long)size * points >= 16000);
    }

    private void ApplyRasterEdit(RasterEdit edit, int points)
    {
        if (edit == null) return;
        Bitmap target = Image;
        string tool = EditName(ActiveTool.ToString());
        if (ShouldProcessStroke(brushSize, points) ||
            Visible && IsHandleCreated && (long)edit.Area.Width * edit.Area.Height >= 150000)
            ProcessRasterEdit(target, edit.Area, edit.Pixels, edit.Prepare, tool);
        else if (edit.Prepare(CancellationToken.None))
        {
            SelectionPixels.Write(target, edit.Area, edit.Pixels);
            FinishEdit(true, tool);
        }
    }

    private void ProcessRasterEdit(Bitmap target, Rectangle area, int[] pixels,
        Func<CancellationToken, bool> blend, string tool)
    {
        ProcessBrushWork(target, blend, () => { SelectionPixels.Write(target, area, pixels); return true; }, tool);
    }

    private void ShowBrushBusy(string tool)
    {
        layerTree.Enabled = documentTabs.Enabled = selectionTools.Enabled = false;
        RefreshEditorChrome();
        workStatus.Text = tool + "…";
        cancelWork.Visible = true;
    }

    private void ProcessBrushWork(Bitmap target, Func<CancellationToken, bool> prepare, Func<bool> commit, string tool,
        GraphicsPath draft = null)
    {
        var cancellation = new System.Threading.CancellationTokenSource();
        bulkCancellation = cancellation;
        bulkRunning = true;
        pendingPaintDraft = draft;
        if (draft != null) brushBusyDelay.Start();
        else ShowBrushBusy(tool);
        Task.Run(() => prepare(cancellation.Token), cancellation.Token).ContinueWith(work =>
        {
            try
            {
                BeginInvoke(new Action(() => CompleteBrushWork(work, target, commit, tool, cancellation)));
            }
            catch (InvalidOperationException)
            {
                // A window destroyed during shutdown can no longer accept a result.
                if (work.IsFaulted) work.Exception.Handle(error => true);
                cancellation.Dispose();
            }
        }, TaskScheduler.Default);
    }

    private void CompleteBrushWork(Task<bool> work, Bitmap target, Func<bool> commit, string tool,
        System.Threading.CancellationTokenSource cancellation)
    {
        GraphicsPath draft = pendingPaintDraft;
        bool quiet = brushBusyDelay.Enabled;
        brushBusyDelay.Stop();
        bool committed = false;
        try
        {
            bool changed = work.GetAwaiter().GetResult();
            if (!changed || cancellation.IsCancellationRequested || endingWorkspace || IsDisposed || Image != target) return;
            committed = commit();
            pendingPaintDraft = null;
            FinishEdit(committed, tool, draft != null);
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            if (!endingWorkspace && !IsDisposed) ShowError(error.Message);
        }
        finally
        {
            if (!committed) preview.RemoveRetainedPaintDraft(draft);
            pendingPaintDraft = null;
            bulkRunning = false;
            bulkCancellation = null;
            cancellation.Dispose();
            if (!endingWorkspace && !IsDisposed)
            {
                if (!quiet)
                {
                    workStatus.Text = "";
                    cancelWork.Visible = false;
                    layerTree.Enabled = documentTabs.Enabled = true;
                    UpdateStatus();
                }
                else UpdateCanvasStatus();
                if (closeAfterWork)
                {
                    closeAfterWork = false;
                    BeginInvoke(new Action(Close));
                }
            }
        }
    }

    private void FinishDrawing(bool changed) { FinishEdit(changed, EditName(ActiveTool.ToString())); }

    private void FinishEdit(bool changed, string name, bool paintStroke = false)
    {
        if (!changed) return;
        dirty = true;
        if (activeLayer != null) BitmapRevision.MarkChanged(editingMask ? activeLayer.Mask : activeLayer.Raster);
        RecordEdit(name);
        RenderLayers();
        // RecordEdit already updated history. A pixel stroke leaves both sidebars unchanged.
        if (paintStroke)
        {
            UpdateEditorTitle();
            if (!bulkRunning) UpdateCanvasStatus();
        }
        else UpdateStatus();
    }

    private static string EditName(string name)
    {
        if (string.IsNullOrEmpty(name)) return "Edit";
        return System.Text.RegularExpressions.Regex.Replace(name, "([a-z])([A-Z])", "$1 $2");
    }

    private bool AddDrawingPoint(PointF point)
    {
        if (drawingPoints.Count != 0)
        {
            PointF previous = drawingPoints[drawingPoints.Count - 1];
            if (Math.Abs(previous.X - point.X) < .02 && Math.Abs(previous.Y - point.Y) < .02) return false;
        }
        drawingPoints.Add(point);
        return true;
    }

    private void DrawPolygonPreview(PointF pointer)
    {
        var path = (GraphicsPath)drawingPolygonVertices.Clone();
        path.AddLine(drawingPoints[drawingPoints.Count - 1], pointer);
        SetDrawingPreview(path, true);
    }

    private GraphicsPath DrawingShape(PointF a, PointF b)
    {
        var path = new GraphicsPath();
        if (ActiveTool == CanvasTool.Line || ActiveTool == CanvasTool.Gradient)
        {
            if (ActiveTool == CanvasTool.Line)
            {
                a = PixelCenter(a); b = PixelCenter(b);
                if (a == b) b.X += .01f;
            }
            path.AddLine(a, b);
        }
        else
        {
            a = PixelCenter(a); b = PixelCenter(b);
            var bounds = new RectangleF(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Max(1, Math.Abs(a.X - b.X)), Math.Max(1, Math.Abs(a.Y - b.Y)));
            bool rectangle = ActiveTool == CanvasTool.RectangleShape;
            if (!fillShapes && a == b)
            {
                // A click is one round pen tip, just like a zero-length Line.
                path.AddLine(a, new PointF(a.X + .01f, a.Y));
            }
            else if (!fillShapes && brushSize >= Math.Min(bounds.Width, bounds.Height))
            {
                // GDI+ can invert the inner contour of a thick closed stroke.
                // Round caps on separate figures meet without cutting a hole.
                var corners = new[] { bounds.Location, new PointF(bounds.Right, bounds.Top),
                    new PointF(bounds.Right, bounds.Bottom), new PointF(bounds.Left, bounds.Bottom) };
                for (int i = 0; i < 4; i++)
                {
                    path.StartFigure();
                    if (rectangle) path.AddLine(corners[i], corners[(i + 1) % 4]);
                    else path.AddArc(bounds, i * 90, 90);
                }
            }
            else if (rectangle) path.AddRectangle(bounds);
            else path.AddEllipse(bounds);
        }
        return path;
    }

    private static PointF PixelCenter(PointF point)
    {
        return new PointF((float)Math.Floor(point.X) + .5f, (float)Math.Floor(point.Y) + .5f);
    }

    private void SetDrawingPreview(GraphicsPath path, bool paint)
    {
        int opacity = IsPaintTool ? ActivePaintSettings.Opacity : drawingOpacity;
        bool shadow = RetouchStrokeSelected;
        Color color = shadow ? Color.FromArgb(128, Color.Black) :
            paint
                ? Color.FromArgb((foreground.A * opacity + 50) / 100, foreground) : Color.Empty;
        if (ActiveTool == CanvasTool.Brush && brushDraft == null) color = Color.Transparent;
        preview.SetDrawingDraft(path, color, IsPaintTool ? ActivePaintSettings.Size : brushSize, ActiveTool == CanvasTool.Pencil, selection, brushDraft);
    }

    private void CapturePaintSample(PointF point, bool finish = false)
    {
        float pressure = finish && paintSamples.Count != 0 ? paintSamples[paintSamples.Count - 1].Pressure : preview.PenPressure;
        if (paintSamples.Count > 0)
        {
            PaintSample last = paintSamples[paintSamples.Count - 1];
            if (!finish && last.Position == point && last.Pressure == pressure) return;
        }
        AddPaintSample(new PaintSample(point, pressure), finish);
    }

    private void AddPaintSample(PaintSample sample, bool finish)
    {
        paintSamples.Add(sample);
        if (!finish && livePaint != null) livePaint.Enqueue(sample, false);
        else if (!finish && brushDraft != null) brushDraft.TraceSample(sample, false);
    }

    private Point? eyedropperPreviewPixel;
    private Color eyedropperPreviewColor;

    private void UpdateEyedropperSample(Point pixel, PointF pointer)
    {
        if (eyedropperPreviewPixel != pixel)
        {
            eyedropperPreviewColor = SampleEyedropper(pixel);
            eyedropperPreviewPixel = pixel;
        }
        preview.SetEyedropperPreview(pointer, eyedropperPreviewColor);
    }

    private void RefreshEyedropperSample(Point client)
    {
        Point pixel;
        if (preview.TryGetPixel(client, out pixel))
            UpdateEyedropperSample(pixel, preview.ImagePoint(client));
        else preview.SetEyedropperPreview(null, Color.Empty);
    }

    private void CancelDrawingGesture()
    {
        preview.ClearEraseStroke();
        eraseLineStart = null;
        eraseLineDragged = false;
        paintLineStart = null;
        paintLineTimer.Stop();
        paintLineWaiting = false;
        resizingBrush = false;
        samplingColor = false;
        bool hadCapture = drawingDrag;
        drawingDrag = false;
        if (hadCapture && preview.Capture) preview.Capture = false;
        airbrushTimer.Stop();
        brushDraft = null;
        if (livePaint != null)
        {
            livePaint.Cancel();
            livePaint = null;
        }
        paintSamples.Clear();
        drawingPoints.Clear();
        drawingPolygonVertices.Reset();
        drawingPreviewPoint = null;
        preview.SetDrawingDraft(null, Color.Empty, 0);
        eyedropperPreviewPixel = null;
        preview.SetEyedropperPreview(null, Color.Empty);
    }
}

internal sealed class PaintSettings
{
    internal int Preset, Size = 12, Hardness = 75, Opacity = 100, Flow = 100, Smoothing, Angle;
    internal int TipShape, Roundness = 100, Spacing = 16, ShapeDynamics, Scattering, Texture, DualBrush, ColorDynamics, Transfer, Noise;
    internal int Symmetry;
    internal LayerBlend Mode;
    internal bool AutoErase, Airbrush, PenPressure, WetEdges, BuildUp, ProtectTexture;

    internal PaintSettings Copy() { return (PaintSettings)MemberwiseClone(); }

    internal void ApplyPreset(int preset, bool pencil)
    {
        Preset = preset;
        if (preset == 0) return;
        Size = preset == 1 ? (pencil ? 1 : 12) : preset == 2 ? (pencil ? 5 : 24) : (pencil ? 11 : 36);
        if (pencil) return;
        Hardness = preset == 1 ? 100 : preset == 2 ? 15 : 70;
        TipShape = preset == 3 ? 1 : 0;
        Roundness = preset == 3 ? 38 : 100;
        Angle = preset == 3 ? 35 : 0;
        Spacing = 16;
    }
}

internal struct PaintSample
{
    internal readonly PointF Position;
    internal readonly float Pressure;
    internal readonly bool Dwell;

    internal PaintSample(PointF position, float pressure, bool dwell = false)
    { Position = position; Pressure = pressure; Dwell = dwell; }
}

internal sealed class LivePaintStroke
{
    internal readonly PaintStroke Stroke;
    private readonly Queue<KeyValuePair<PaintSample, bool>> pending = new Queue<KeyValuePair<PaintSample, bool>>();
    private Task drain;
    private bool canceled;

    internal LivePaintStroke(PaintStroke stroke) { Stroke = stroke; }

    internal Task Enqueue(PaintSample sample, bool last)
    {
        lock (pending)
        {
            pending.Enqueue(new KeyValuePair<PaintSample, bool>(sample, last));
            if (drain == null) drain = Task.Run((Action)Drain);
            return drain;
        }
    }

    internal Task Finish(PaintSample sample)
    {
        lock (pending)
        {
            // If the worker has caught up and mouse-up adds no motion, commit immediately.
            if (drain == null && Stroke.CanSkipFinal(sample)) return Task.FromResult(true);
            return Enqueue(sample, true);
        }
    }

    internal void Cancel()
    {
        lock (pending)
        {
            canceled = true;
            pending.Clear();
        }
    }

    private void Drain()
    {
        while (true)
        {
            KeyValuePair<PaintSample, bool> next;
            lock (pending)
            {
                if (canceled || pending.Count == 0)
                {
                    drain = null;
                    return;
                }
                next = pending.Dequeue();
            }
            Stroke.TraceSample(next.Key, next.Value);
        }
    }
}

internal sealed class PaintStroke
{
    private const int TileSize = 64;
    private readonly Bitmap image;
    private readonly PixelSelection selection;
    private readonly PaintSettings settings;
    private readonly bool pencil;
    private readonly Color foreground, background;
    private readonly Rectangle clip;
    private readonly Size imageSize;
    private readonly bool erase;
    private readonly int ink;
    private readonly double spacing;
    private double remaining;
    private PaintSample previous;
    private bool started;
    private CancellationToken cancellation;
    private Tile lastTile;
    private Rectangle damage;
    private Rectangle pendingDamage;
    private readonly System.Collections.Generic.Dictionary<Point, Tile> tiles = new System.Collections.Generic.Dictionary<Point, Tile>();
    private readonly Random random = new Random(6211);
    private int dabNumber;
    private int[] pencilSpanLeft, pencilSpanRight;
    private byte[] dabCoverage;
    private Point? previousPencilStamp;

    private sealed class Tile
    {
        internal readonly Rectangle Bounds;
        internal readonly byte[] Coverage;
        internal readonly int[] Ink;
        internal int[] Masked;
        internal volatile bool Stale;
        internal Tile(Rectangle bounds)
        {
            Bounds = bounds;
            Coverage = new byte[bounds.Width * bounds.Height];
            Ink = new int[Coverage.Length];
        }
    }

    private PaintStroke(Bitmap image, PixelSelection selection, PaintSettings settings, bool pencil,
        Color foreground, Color background, bool autoErase)
    {
        this.image = image; this.selection = selection; this.settings = settings.Copy(); this.pencil = pencil;
        this.foreground = foreground; this.background = background;
        imageSize = image.Size;
        clip = selection == null ? new Rectangle(Point.Empty, imageSize) : selection.Bounds;
        ink = (autoErase ? background : foreground).ToArgb();
        erase = autoErase && background.A == 0;
        spacing = Math.Max(.25, settings.Size * settings.Spacing / 100.0);
        remaining = spacing;
    }

    internal static PaintStroke Create(Bitmap image, PixelSelection selection, IList<PaintSample> samples,
        PaintSettings settings, bool pencil, Color foreground, Color background, Point? press = null)
    {
        if (samples.Count == 0 || settings.Opacity == 0 || (!pencil && settings.Flow == 0)) return null;
        // A continued line starts on earlier paint, so Auto Erase looks at the pixel that was clicked.
        Point start = press ?? FloorPixel(samples[0].Position);
        bool autoErase = pencil && settings.AutoErase && new Rectangle(Point.Empty, image.Size).Contains(start) &&
            image.GetPixel(start.X, start.Y).ToArgb() == foreground.ToArgb();
        return new PaintStroke(image, selection, settings, pencil, foreground, background, autoErase);
    }

    internal void Trace(IList<PaintSample> samples, CancellationToken token)
    {
        cancellation = token;
        for (int i = 0; i < samples.Count; i++)
            TraceSample(samples[i], i == samples.Count - 1);
    }

    internal bool CanSkipFinal(PaintSample sample)
    {
        return started && (pencil && !settings.PenPressure ? FloorPixel(previous.Position) == FloorPixel(sample.Position) : !pencil && previous.Position == sample.Position);
    }

    internal void TraceSample(PaintSample sample, bool last)
    {
        TracePoint(sample, last);
        if (damage.IsEmpty) return;
        lock (tiles)
            pendingDamage = pendingDamage.IsEmpty ? damage : Rectangle.Union(pendingDamage, damage);
        damage = Rectangle.Empty;
    }

    internal Rectangle TakeDamage()
    {
        lock (tiles)
        {
            Rectangle result = pendingDamage;
            pendingDamage = Rectangle.Empty;
            return result;
        }
    }

    private void TracePoint(PaintSample sample, bool last)
    {
        if (!started)
        {
            previous = sample;
            started = true;
            Stamp(previous.Position, previous.Pressure, ink);
            return;
        }
        if (sample.Dwell)
        {
            if (!pencil && settings.Airbrush) Stamp(previous.Position, sample.Pressure, ink);
            return;
        }
        double response = last ? 1 : 1 - settings.Smoothing * .0085;
        var point = new PointF((float)(previous.Position.X + (sample.Position.X - previous.Position.X) * response),
            (float)(previous.Position.Y + (sample.Position.Y - previous.Position.Y) * response));
        if (pencil) PencilSegment(previous, point, sample.Pressure, ink);
        else
        {
            double dx = point.X - previous.Position.X, dy = point.Y - previous.Position.Y;
            double length = Math.Sqrt(dx * dx + dy * dy);
            if (length > 0)
            {
                for (; remaining <= length; remaining += spacing)
                {
                    double t = remaining / length;
                    Stamp(new PointF((float)(previous.Position.X + t * dx), (float)(previous.Position.Y + t * dy)),
                        (float)(previous.Pressure + t * (sample.Pressure - previous.Pressure)), ink);
                }
                remaining -= length;
            }
        }
        previous = new PaintSample(point, sample.Pressure);
    }

    private static Point FloorPixel(PointF p) { return new Point((int)Math.Floor(p.X), (int)Math.Floor(p.Y)); }

    private void PencilSegment(PaintSample start, PointF end, float pressure, int ink)
    {
        Point a = FloorPixel(start.Position), b = FloorPixel(end);
        int x = a.X, y = a.Y, dx = Math.Abs(b.X - a.X), dy = Math.Abs(b.Y - a.Y);
        int sx = Math.Sign(b.X - a.X), sy = Math.Sign(b.Y - a.Y), error = dx - dy;
        int steps = Math.Max(dx, dy), step = 0;
        while (true)
        {
            double t = steps == 0 ? 1 : (double)step / steps;
            Stamp(new PointF(x + .5f, y + .5f), (float)(start.Pressure + (pressure - start.Pressure) * t), ink);
            if (x == b.X && y == b.Y) break;
            int doubled = 2 * error;
            if (doubled > -dy) { error -= dy; x += sx; }
            if (doubled < dx) { error += dx; y += sy; }
            step++;
        }
    }

    private double Jitter() { return random.NextDouble() * 2 - 1; }

    private void Stamp(PointF point, float pressure, int ink)
    {
        cancellation.ThrowIfCancellationRequested();
        dabNumber++;
        double size = Math.Max(1, settings.Size * (settings.PenPressure ? pressure : 1));
        if (settings.PenPressure && pressure <= 0) return;
        if (pencil)
        {
            int diameter = (int)Math.Round(size);
            Point pixel = FloorPixel(point);
            int coverage = settings.PenPressure ? (int)Math.Round(255 * pressure) : 255;
            if (diameter == 1) { Plot(pixel.X, pixel.Y, coverage, ink); return; }
            if (!settings.PenPressure)
            {
                StampHardPencil(pixel, diameter, ink);
                return;
            }
            double radius = diameter * .5;
            int left = pixel.X - (diameter - 1) / 2, top = pixel.Y - (diameter - 1) / 2;
            for (int row = 0; row < diameter; row++)
                for (int col = 0; col < diameter; col++)
                {
                    double dx = col + .5 - radius, dy = row + .5 - radius;
                    if (dx * dx + dy * dy <= radius * radius) Plot(left + col, top + row, coverage, ink);
                }
            return;
        }

        double dynamics = settings.ShapeDynamics / 100.0;
        size = Math.Max(1, size * (1 - dynamics * .6 * random.NextDouble()));
        double angle = (settings.Angle + Jitter() * dynamics * 90) * Math.PI / 180;
        double scatter = size * settings.Scattering / 100.0;
        double x0 = point.X + Jitter() * scatter, y0 = point.Y + Jitter() * scatter;
        double sine = Math.Sin(angle), cosine = Math.Cos(angle);
        double radiusX = size / 2, radiusY = radiusX * settings.Roundness / 100.0;
        double strength = settings.Flow / 100.0 * (1 - settings.Transfer / 100.0 * random.NextDouble() * .85);
        if (settings.PenPressure) strength *= pressure;
        if (settings.ColorDynamics != 0) ink = PickerColor.Interpolate(foreground, background, settings.ColorDynamics / 100.0 * random.NextDouble());
        double outerEdge = 1 + .5 / radiusX;
        double falloff = Math.Max(1 / radiusX, outerEdge - settings.Hardness / 100.0);
        // Feather the lowest settings more gently, blending back to the soft preset at 15.
        double feather = .35 * Math.Max(0, 1 - settings.Hardness / 15.0);
        int reach = (int)Math.Ceiling(radiusX * (settings.TipShape == 1 ? 1.415 : 1) + 1);
        int x = (int)Math.Floor(x0), y = (int)Math.Floor(y0);
        // Evaluate large tips in independent rows, then apply symmetry, tile
        // changes and overlapping marks in their original deterministic order.
        int side = reach * 2 + 1;
        bool buffered = side >= 192 && Environment.ProcessorCount > 1;
        if (buffered)
        {
            if (dabCoverage == null || dabCoverage.Length < side * side) dabCoverage = new byte[side * side];
            else Array.Clear(dabCoverage, 0, side * side);
        }
        Action<int, int> shade = (start, end) =>
        {
            for (int row = y - reach + start; row < y - reach + end; row++)
                for (int col = x - reach; col <= x + reach; col++)
                {
                    double dx = col + .5 - x0, dy = row + .5 - y0;
                    double u = (dx * cosine + dy * sine) / radiusX, v = (dy * cosine - dx * sine) / radiusY;
                    double distance = settings.TipShape == 1 ? Math.Max(Math.Abs(u), Math.Abs(v)) : Math.Sqrt(u * u + v * v);
                    if (size <= 1 && col == x && row == y) distance = 0;
                    double edge = Math.Min(1, (outerEdge - distance) / falloff);
                    if (edge <= 0) continue;
                    edge *= 1 - feather * (1 - edge);
                    if (settings.WetEdges) edge *= .42 + .58 * Math.Min(1, distance);
                    if (settings.DualBrush != 0)
                    {
                        double secondaryX = Math.Abs(u) - .38;
                        double second = Math.Max(0, Math.Min(1, (0.50 - Math.Sqrt(secondaryX * secondaryX + v * v)) * 8));
                        edge *= 1 - settings.DualBrush / 100.0 * (1 - second);
                    }
                    if (settings.Texture != 0)
                    {
                        int tx = settings.ProtectTexture ? col : col - x, ty = settings.ProtectTexture ? row : row - y;
                        double grain = (Hash(tx / 2, ty / 2, settings.ProtectTexture ? 71 : settings.Preset + 19) + Hash(tx, ty, 71)) * .5;
                        edge *= 1 - settings.Texture / 100.0 * grain;
                    }
                    if (settings.Noise != 0) edge *= 1 - settings.Noise / 100.0 * Hash(col, row, dabNumber);
                    int amount = (int)Math.Round(255 * edge * strength);
                    if (buffered) dabCoverage[(row - y + reach) * side + col - x + reach] = (byte)amount;
                    else Plot(col, row, amount, ink);
                }
        };
        if (!buffered) { shade(0, side); return; }
        PixelWork.Blocks(side, side, shade, cancellation, 16384);
        int index = 0;
        for (int row = y - reach; row <= y + reach; row++)
            for (int col = x - reach; col <= x + reach; col++)
                Plot(col, row, dabCoverage[index++], ink);
    }

    private void StampHardPencil(Point pixel, int diameter, int ink)
    {
        if (pencilSpanLeft == null)
        {
            pencilSpanLeft = new int[diameter];
            pencilSpanRight = new int[diameter];
            double radius = diameter * .5, radiusSquared = radius * radius;
            for (int row = 0; row < diameter; row++)
            {
                double dy = row + .5 - radius;
                int left = 0;
                for (; left < diameter / 2; left++)
                {
                    double dx = left + .5 - radius;
                    if (dx * dx + dy * dy <= radiusSquared) break;
                }
                pencilSpanLeft[row] = left;
                pencilSpanRight[row] = diameter - left;
            }
        }

        Point? prior = previousPencilStamp;
        if (prior == pixel) return;
        previousPencilStamp = pixel;
        int offset = (diameter - 1) / 2;
        int x = pixel.X - offset, y = pixel.Y - offset;
        for (int row = 0; row < diameter; row++)
        {
            int left = x + pencilSpanLeft[row], right = x + pencilSpanRight[row];
            int oldRow = prior.HasValue ? pixel.Y + row - prior.Value.Y : -1;
            // Each stamp is opaque within its footprint. The shared span already has the same ink.
            if (oldRow >= 0 && oldRow < diameter)
            {
                int oldX = prior.Value.X - offset;
                int oldLeft = oldX + pencilSpanLeft[oldRow], oldRight = oldX + pencilSpanRight[oldRow];
                PlotPencilSpan(left, Math.Min(right, oldLeft), y + row, ink);
                PlotPencilSpan(Math.Max(left, oldRight), right, y + row, ink);
            }
            else PlotPencilSpan(left, right, y + row, ink);
        }
    }

    private void PlotPencilSpan(int left, int right, int y, int ink)
    {
        for (int x = left; x < right; x++) Plot(x, y, 255, ink);
    }

    private static double Hash(int x, int y, int seed)
    {
        unchecked
        {
            uint value = (uint)(x * 73856093 ^ y * 19349663 ^ seed * 83492791);
            value = (value ^ (value >> 16)) * 0x7feb352dU;
            return (value & 65535) / 65535.0;
        }
    }

    private void Plot(int x, int y, int amount, int ink)
    {
        if (amount <= 0) return;
        int mirrorX = imageSize.Width - 1 - x, mirrorY = imageSize.Height - 1 - y;
        Accumulate(x, y, amount, ink);
        if ((settings.Symmetry & 1) != 0 && x != mirrorX) Accumulate(mirrorX, y, amount, ink);
        if ((settings.Symmetry & 2) != 0 && y != mirrorY)
        {
            Accumulate(x, mirrorY, amount, ink);
            if ((settings.Symmetry & 1) != 0 && x != mirrorX) Accumulate(mirrorX, mirrorY, amount, ink);
        }
    }

    private void Accumulate(int x, int y, int amount, int ink)
    {
        if (!clip.Contains(x, y)) return;
        Tile tile = lastTile;
        if (tile == null || !tile.Bounds.Contains(x, y))
        {
            var key = new Point(x / TileSize, y / TileSize);
            if (!tiles.TryGetValue(key, out tile))
            {
                var bounds = new Rectangle(key.X * TileSize, key.Y * TileSize, TileSize, TileSize);
                bounds.Intersect(clip);
                tile = new Tile(bounds);
                lock (tiles) tiles.Add(key, tile);
            }
            lastTile = tile;
        }

        int index = (y - tile.Bounds.Y) * tile.Bounds.Width + x - tile.Bounds.X;
        int old = tile.Coverage[index];
        int total = pencil ? Math.Max(old, amount) : settings.BuildUp
            ? Math.Min(255, old + amount) : old + (amount * (255 - old) + 127) / 255;
        if (total == old) return;
        if (old == 0 || settings.ColorDynamics == 0 || pencil) tile.Ink[index] = ink;
        else tile.Ink[index] = PickerColor.Interpolate(Color.FromArgb(tile.Ink[index]), Color.FromArgb(ink), (double)(total - old) / total);
        tile.Coverage[index] = (byte)total;
        tile.Stale = true;
        if ((!pencil || maskedLayers != null) && !damage.Contains(x, y))
            damage = damage.IsEmpty ? tile.Bounds : Rectangle.Union(damage, tile.Bounds);
    }

    // On a layer mask, the preview shows the resulting picture instead of the black or white paint.
    private List<EditorLayer> maskedLayers;
    private EditorLayer maskedLayer;
    internal bool OnMask { get { return maskedLayers != null; } }

    internal void ShowThroughMask(List<EditorLayer> layers, EditorLayer layer)
    {
        maskedLayers = layers;
        maskedLayer = layer;
    }

    private void RefreshMasked(Tile tile)
    {
        if (!tile.Stale) return;
        // The worker can add paint during this. It then marks the tile again.
        tile.Stale = false;
        var area = new Rectangle(Point.Empty, tile.Bounds.Size);
        int[] pixels = SelectionPixels.Read(image, tile.Bounds);
        BlendTile(tile, pixels);
        using (var patch = new Bitmap(area.Width, area.Height, PixelFormat.Format32bppArgb))
        {
            SelectionPixels.Write(patch, area, pixels);
            using (Bitmap merged = LayerCompositor.Render(imageSize, maskedLayers, maskedLayer, patch, true, region: tile.Bounds))
                tile.Masked = SelectionPixels.Read(merged, area);
        }
    }

    internal void DrawMasked(Graphics graphics, RectangleF bounds, Brush checkerboard)
    {
        float sx = bounds.Width / imageSize.Width, sy = bounds.Height / imageSize.Height;
        RectangleF visible = graphics.VisibleClipBounds;
        Tile[] snapshot;
        lock (tiles)
        {
            snapshot = new Tile[tiles.Count];
            tiles.Values.CopyTo(snapshot, 0);
        }
        using (var buffer = new Bitmap(TileSize, TileSize, PixelFormat.Format32bppArgb))
            foreach (Tile tile in snapshot)
            {
                Rectangle a = tile.Bounds;
                var target = Rectangle.FromLTRB((int)Math.Round(bounds.X + a.Left * sx), (int)Math.Round(bounds.Y + a.Top * sy),
                    (int)Math.Round(bounds.X + a.Right * sx), (int)Math.Round(bounds.Y + a.Bottom * sy));
                if (target.Width <= 0 || target.Height <= 0 || !visible.IntersectsWith(target)) continue;
                if (!committed) RefreshMasked(tile);
                if (tile.Masked == null) continue;
                var source = new Rectangle(Point.Empty, a.Size);
                SelectionPixels.Write(buffer, source, tile.Masked);
                graphics.FillRectangle(checkerboard, target);
                graphics.DrawImage(buffer, target, source, GraphicsUnit.Pixel);
            }
    }

    private int Alpha(Tile tile, int i)
    {
        int alpha = (tile.Coverage[i] * settings.Opacity + 50) / 100;
        Rectangle area = tile.Bounds;
        if (selection != null)
            alpha = (alpha * selection.Coverage[(area.Y + i / area.Width) * selection.Width + area.X + i % area.Width] + 127) / 255;
        return alpha;
    }

    internal void DrawPreview(Graphics graphics)
    {
        graphics.InterpolationMode = InterpolationMode.NearestNeighbor;
        graphics.PixelOffsetMode = PixelOffsetMode.Half;
        // A partial repaint can start inside the last pixel of a tile. Rounding
        // the origin up skips that tile and exposes a strip of checkerboard.
        RectangleF visible = graphics.VisibleClipBounds;
        visible.Inflate(1f, 1f);
        Tile[] snapshot;
        // The worker only adds tiles. A sample completed during painting schedules another repaint.
        lock (tiles)
        {
            snapshot = new Tile[tiles.Count];
            tiles.Values.CopyTo(snapshot, 0);
        }
        int[] pixels = new int[TileSize * TileSize];
        using (var buffer = new Bitmap(TileSize, TileSize, PixelFormat.Format32bppArgb))
        {
            foreach (Tile tile in snapshot)
            {
                if (!visible.IntersectsWith(tile.Bounds)) continue;
                for (int i = 0; i < tile.Coverage.Length; i++)
                    pixels[i] = SelectionPixels.WithCoverage(tile.Ink[i], Alpha(tile, i));
                Rectangle source = new Rectangle(Point.Empty, tile.Bounds.Size);
                SelectionPixels.Write(buffer, source, pixels);
                graphics.DrawImage(buffer, tile.Bounds, source, GraphicsUnit.Pixel);
            }
        }
    }

    private bool committed;

    internal bool Commit()
    {
        bool changed = false;
        // The finished preview stays up until the layers are drawn again.
        if (OnMask) foreach (Tile tile in tiles.Values) RefreshMasked(tile);
        committed = true;
        foreach (Tile tile in tiles.Values)
        {
            Rectangle area = tile.Bounds;
            int[] pixels = SelectionPixels.Read(image, area);
            if (!BlendTile(tile, pixels)) continue;
            SelectionPixels.Write(image, area, pixels);
            changed = true;
        }
        return changed;
    }

    private bool BlendTile(Tile tile, int[] pixels)
    {
        bool changed = false;
        for (int i = 0; i < pixels.Length; i++)
        {
            int alpha = Alpha(tile, i);
            if (alpha == 0) continue;
            int original = pixels[i];
            int ink = SelectionPixels.WithCoverage(tile.Ink[i], alpha);
            int result = erase ? SelectionPixels.WithCoverage(original, 255 - alpha) : Composite(original, ink, settings.Mode);
            if (result != original) { pixels[i] = result; changed = true; }
        }
        return changed;
    }

    private static int Composite(int bottom, int top, LayerBlend mode)
    {
        if (mode == LayerBlend.Normal || (uint)bottom >> 24 == 0 || (uint)top >> 24 == 0)
            return SelectionPixels.Composite(bottom, top);
        double a = ((uint)top >> 24) / 255.0, b = ((uint)bottom >> 24) / 255.0;
        double resultAlpha = a + b * (1 - a);
        int rgb = 0;
        for (int shift = 0; shift <= 16; shift += 8)
        {
            double source = ((top >> shift) & 255) / 255.0, target = ((bottom >> shift) & 255) / 255.0;
            double blend = LayerCompositor.Blend(target, source, mode);
            double result = (source * a * (1 - b) + target * b * (1 - a) + blend * a * b) / resultAlpha;
            rgb |= PickerColor.Byte(result * 255) << shift;
        }
        return PickerColor.Byte(resultAlpha * 255) << 24 | rgb;
    }
}

internal sealed class RasterEdit
{
    internal readonly Rectangle Area;
    internal readonly int[] Pixels;
    internal readonly Func<CancellationToken, bool> Prepare;

    internal RasterEdit(Rectangle area, int[] pixels, Func<CancellationToken, bool> prepare)
    {
        Area = area;
        Pixels = pixels;
        Prepare = prepare;
    }
}

internal enum EraserMode { Brush, Pencil, Block }

// Keep only touched tiles until release. Repeated passes in one stroke use
// maximum coverage, so a soft eraser never builds up extra opacity on overlap.
internal sealed class EraseStroke : IDisposable
{
    private const int Side = 128;
    private readonly Bitmap image;
    private readonly Size canvas;
    private readonly PixelSelection selection;
    private readonly int size, hardness, opacity;
    private readonly EraserMode mode;
    private readonly List<EditorLayer> layers;
    private readonly EditorLayer active;
    private readonly bool mask;
    private readonly Dictionary<Point, Tile> tiles = new Dictionary<Point, Tile>();
    private readonly HashSet<Tile> pending = new HashSet<Tile>();

    // A straight line follows the pointer until release. This is the coverage below it, which returns when the line moves.
    private readonly Dictionary<Tile, byte[]> belowLine = new Dictionary<Tile, byte[]>();
    private PointF lineFrom, lineTo;
    private Rectangle lineArea;
    private bool lineMoved, stampingLine;

    private sealed class Tile
    {
        internal Rectangle Area;
        internal Rectangle Dirty;
        internal byte[] Coverage;
        internal int[] Pixels;
        internal Bitmap Preview;
    }

    internal EraseStroke(Bitmap image, PixelSelection selection, int size, int hardness, int opacity,
        List<EditorLayer> layers, EditorLayer active, bool mask, EraserMode mode = EraserMode.Brush)
    {
        this.mode = mode;
        this.image = image; canvas = image.Size; this.selection = selection;
        this.size = size; this.hardness = hardness; this.opacity = opacity;
        this.layers = layers; this.active = active; this.mask = mask;
    }

    // The line is stamped once before the next display, however often the pointer moved.
    internal Rectangle ExtendLine(PointF from, PointF to)
    {
        Rectangle old = lineArea;
        lineFrom = from; lineTo = to; lineMoved = true;
        lineArea = DrawingPixels.StrokeBounds(image, selection, new[] { from, to }, (size + 1) / 2 + 1);
        if (lineArea.Width <= 0 || lineArea.Height <= 0) lineArea = Rectangle.Empty;
        return old.IsEmpty ? lineArea : lineArea.IsEmpty ? old : Rectangle.Union(old, lineArea);
    }

    private void StampLine()
    {
        if (!lineMoved) return;
        lineMoved = false;
        foreach (KeyValuePair<Tile, byte[]> below in belowLine)
        {
            Tile tile = below.Key;
            tile.Coverage = below.Value;
            tile.Pixels = null;
            if (tile.Preview != null) tile.Preview.Dispose();
            tile.Preview = null;
            pending.Add(tile);
        }
        belowLine.Clear();
        stampingLine = true;
        try { Extend(lineFrom, lineTo); }
        finally { stampingLine = false; }
    }

    internal Rectangle Extend(PointF from, PointF to)
    {
        Rectangle damage = DrawingPixels.StrokeBounds(image, selection, new[] { from, to }, (size + 1) / 2 + 1);
        if (damage.Width <= 0 || damage.Height <= 0) return Rectangle.Empty;
        DrawingPixels.VisitStamps(from, to, size, CancellationToken.None, (cx, cy) =>
        {
            double radius = (size + 1) * .5;
            int left = Math.Max(damage.Left, (int)Math.Floor(cx - radius));
            int top = Math.Max(damage.Top, (int)Math.Floor(cy - radius));
            int right = Math.Min(damage.Right, (int)Math.Ceiling(cx + radius));
            int bottom = Math.Min(damage.Bottom, (int)Math.Ceiling(cy + radius));
            for (int y = top / Side * Side; y < bottom; y += Side)
            for (int x = left / Side * Side; x < right; x += Side)
            {
                Point key = new Point(x, y);
                Tile tile;
                if (!tiles.TryGetValue(key, out tile))
                {
                    var area = new Rectangle(x, y, Math.Min(Side, canvas.Width - x), Math.Min(Side, canvas.Height - y));
                    tile = new Tile { Area = area, Coverage = new byte[area.Width * area.Height] };
                    tiles.Add(key, tile);
                }
                if (stampingLine && !belowLine.ContainsKey(tile)) belowLine.Add(tile, (byte[])tile.Coverage.Clone());
                Rectangle changed = DrawingPixels.Stamp(tile.Coverage, tile.Area, cx, cy, size, hardness, mode);
                if (changed.IsEmpty) continue;
                tile.Dirty = tile.Dirty.IsEmpty ? changed : Rectangle.Union(tile.Dirty, changed);
                pending.Add(tile);
            }
        });
        return damage;
    }

    // Mouse events often outnumber frames. Accumulate coverage at input rate,
    // then update each affected tile once before display or mouse-up.
    private void Flush()
    {
        StampLine();
        if (pending.Count == 0) return;
        // Blend independent tiles in parallel, keeping GDI+ and layer access on
        // the owning thread. The live layer stays untouched until mouse-up.
        var batch = new Tile[pending.Count];
        pending.CopyTo(batch);
        pending.Clear();
        var results = new int[batch.Length][];
        for (int i = 0; i < batch.Length; i++)
        {
            if (batch[i].Preview == null) batch[i].Dirty = batch[i].Area;
            results[i] = SelectionPixels.Read(image, batch[i].Dirty);
        }
        PixelWork.Blocks(Side * Side, batch.Length, (first, last) =>
        {
            for (int i = first; i < last; i++)
                if (!DrawingPixels.ErasePixels(results[i], selection, batch[i].Dirty, batch[i].Coverage, opacity, batch[i].Area))
                    results[i] = null;
        });
        for (int i = 0; i < batch.Length; i++)
        {
            Tile tile = batch[i];
            Rectangle dirty = tile.Dirty;
            tile.Dirty = Rectangle.Empty;
            if (results[i] == null) continue;
            var local = new Rectangle(dirty.X - tile.Area.X, dirty.Y - tile.Area.Y, dirty.Width, dirty.Height);
            if (tile.Preview == null)
                tile.Preview = new Bitmap(tile.Area.Width, tile.Area.Height, PixelFormat.Format32bppArgb);
            if (dirty == tile.Area) tile.Pixels = results[i];
            else
                for (int row = 0; row < local.Height; row++)
                    Array.Copy(results[i], row * local.Width, tile.Pixels,
                        (row + local.Y) * tile.Area.Width + local.X, local.Width);
            if (layers == null) SelectionPixels.Write(tile.Preview, local, results[i]);
            else
            {
                using (var patch = new Bitmap(dirty.Width, dirty.Height, PixelFormat.Format32bppArgb))
                {
                    var source = new Rectangle(Point.Empty, dirty.Size);
                    SelectionPixels.Write(patch, source, results[i]);
                    using (Bitmap merged = LayerCompositor.Render(canvas, layers, active, patch, mask, region: dirty))
                        CanvasPixels.CopyRegion(merged, source, tile.Preview, local);
                }
            }
        }
    }

    internal void Paint(Graphics g, RectangleF bounds, TextureBrush checkerboard)
    {
        Flush();
        float sx = bounds.Width / canvas.Width, sy = bounds.Height / canvas.Height;
        RectangleF clip = g.VisibleClipBounds;
        foreach (Tile tile in tiles.Values)
        {
            if (tile.Preview == null) continue;
            Rectangle a = tile.Area;
            var dest = Rectangle.FromLTRB((int)Math.Round(bounds.X + a.Left * sx), (int)Math.Round(bounds.Y + a.Top * sy),
                (int)Math.Round(bounds.X + a.Right * sx), (int)Math.Round(bounds.Y + a.Bottom * sy));
            if (dest.Width <= 0 || dest.Height <= 0 || !clip.IntersectsWith(dest)) continue;
            g.FillRectangle(checkerboard, dest);
            g.DrawImage(tile.Preview, dest, new Rectangle(Point.Empty, a.Size), GraphicsUnit.Pixel);
        }
    }

    internal bool Commit(Bitmap composite)
    {
        Flush();
        bool changed = false;
        foreach (Tile tile in tiles.Values)
        {
            if (tile.Pixels == null) continue;
            SelectionPixels.Write(image, tile.Area, tile.Pixels);
            if (layers != null && composite != null && composite.Size == canvas)
                CanvasPixels.CopyRegion(tile.Preview, new Rectangle(Point.Empty, tile.Area.Size), composite, tile.Area);
            changed = true;
        }
        return changed;
    }

    public void Dispose()
    {
        foreach (Tile tile in tiles.Values) if (tile.Preview != null) tile.Preview.Dispose();
    }
}

internal static class DrawingPixels
{
    internal static bool ErasePixels(int[] pixels, PixelSelection selection, Rectangle area, byte[] coverage, int opacity, Rectangle tile)
    {
        return Blend(pixels, selection, area, (x, y) => coverage[(y - tile.Top) * tile.Width + x - tile.Left],
            null, opacity, true, CancellationToken.None);
    }

    internal static Rectangle StrokeBounds(Bitmap image, PixelSelection selection, PointF[] points, int padding)
    {
        float minX = points[0].X, maxX = minX, minY = points[0].Y, maxY = minY;
        foreach (PointF point in points)
        {
            minX = Math.Min(minX, point.X); maxX = Math.Max(maxX, point.X);
            minY = Math.Min(minY, point.Y); maxY = Math.Max(maxY, point.Y);
        }
        return Clip(image, selection, Rectangle.FromLTRB((int)Math.Floor(minX) - padding,
            (int)Math.Floor(minY) - padding, (int)Math.Ceiling(maxX) + padding, (int)Math.Ceiling(maxY) + padding));
    }

    internal static byte[] BrushCoverage(Rectangle area, PointF[] points, int size, int hardness, CancellationToken cancellation)
    {
        var coverage = new byte[checked(area.Width * area.Height)];
        PointF prior = points[0];
        foreach (PointF point in points)
        {
            cancellation.ThrowIfCancellationRequested();
            VisitStamps(prior, point, size, cancellation, (x, y) => Stamp(coverage, area, x, y, size, hardness));
            prior = point;
        }
        return coverage;
    }

    internal static void VisitStamps(PointF a, PointF b, int size, CancellationToken cancellation, Action<double, double> stamp)
    {
        // Keep the spacing below the fully covered center even for a soft brush.
        double length = Math.Sqrt((b.X - a.X) * (b.X - a.X) + (b.Y - a.Y) * (b.Y - a.Y));
        int samples = Math.Max(1, (int)Math.Ceiling(length / Math.Max(.25, size / 6.0)));
        for (int i = 0; i <= samples; i++)
        {
            cancellation.ThrowIfCancellationRequested();
            double t = (double)i / samples;
            stamp(a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t);
        }
    }

    internal static Rectangle Stamp(byte[] mask, Rectangle area, double x, double y, int size, int hardness,
        EraserMode mode = EraserMode.Brush)
    {
        if (size == 1)
        {
            Point pixel = new Point((int)Math.Floor(x), (int)Math.Floor(y));
            if (!area.Contains(pixel)) return Rectangle.Empty;
            int i = (pixel.Y - area.Top) * area.Width + pixel.X - area.Left;
            if (mask[i] == 255) return Rectangle.Empty;
            mask[i] = 255;
            return new Rectangle(pixel, new Size(1, 1));
        }
        double radius = size / 2.0, inner = Math.Min(radius * hardness / 100.0, radius - .5), outer = radius + .5;
        int left = Math.Max(area.Left, (int)Math.Floor(x - outer)), right = Math.Min(area.Right, (int)Math.Ceiling(x + outer));
        int top = Math.Max(area.Top, (int)Math.Floor(y - outer)), bottom = Math.Min(area.Bottom, (int)Math.Ceiling(y + outer));
        if (mode != EraserMode.Brush)
        {
            int x0 = (int)Math.Floor(x) - (size - 1) / 2, y0 = (int)Math.Floor(y) - (size - 1) / 2;
            left = Math.Max(area.Left, x0); right = Math.Min(area.Right, x0 + size);
            top = Math.Max(area.Top, y0); bottom = Math.Min(area.Bottom, y0 + size);
            x = x0 + radius; y = y0 + radius;
        }
        if (left >= right || top >= bottom) return Rectangle.Empty;
        int minX = right, maxX = left, minY = bottom, maxY = top;
        for (int row = top; row < bottom; row++)
        {
            double dy = row + .5 - y;
            for (int column = left; column < right; column++)
            {
                int index = (row - area.Top) * area.Width + column - area.Left;
                if (mask[index] == 255) continue;
                double dx = column + .5 - x;
                if (mode == EraserMode.Pencil && dx * dx + dy * dy > radius * radius) continue;
                byte alpha = mode == EraserMode.Brush ? BrushAlpha(dx, dy, inner, outer) : (byte)255;
                if (mask[index] >= alpha) continue;
                mask[index] = alpha;
                minX = Math.Min(minX, column); maxX = Math.Max(maxX, column + 1);
                minY = Math.Min(minY, row); maxY = row + 1;
            }
        }
        return minY >= maxY ? Rectangle.Empty : Rectangle.FromLTRB(minX, minY, maxX, maxY);
    }

    internal static byte BrushAlpha(double x, double y, int column, int row, int size, int hardness)
    {
        if (size == 1) return (byte)(column == (int)Math.Floor(x) && row == (int)Math.Floor(y) ? 255 : 0);
        double radius = size / 2.0;
        return BrushAlpha(column + .5 - x, row + .5 - y, Math.Min(radius * hardness / 100.0, radius - .5), radius + .5);
    }

    private static byte BrushAlpha(double dx, double dy, double inner, double outer)
    {
        double distance = Math.Sqrt(dx * dx + dy * dy);
        return distance >= outer ? (byte)0 : (byte)Math.Round(255 * Math.Min(1, (outer - distance) / (outer - inner)));
    }

    internal static bool Bucket(Bitmap image, PixelSelection selection, Point seed, Color color, int tolerance, int opacity)
    {
        PixelSelection region = PixelSelection.Wand(image, seed, tolerance, selection);
        Rectangle area = region.Bounds;
        return Apply(image, selection, area, (x, y) => region.Coverage[y * region.Width + x], (x, y) => color.ToArgb(), opacity, false);
    }

    internal static bool Gradient(Bitmap image, PixelSelection selection, PointF start, PointF end, Color first, Color last, int opacity)
    {
        return Gradient(image, selection, start, end, new[] { new GradientStop(0, first), new GradientStop(1, last) }, GradientShape.Linear, opacity);
    }

    internal static bool Gradient(Bitmap image, PixelSelection selection, PointF start, PointF end, GradientStop[] stops,
        GradientShape shape, int opacity)
    {
        double dx = end.X - start.X, dy = end.Y - start.Y, length = dx * dx + dy * dy;
        if (length < .000001) return false;
        double angle = Math.Atan2(dy, dx);
        Rectangle area = selection == null ? new Rectangle(Point.Empty, image.Size) : selection.Bounds;
        return Apply(image, selection, area, (x, y) => 255, (x, y) =>
        {
            double px = x + .5 - start.X, py = y + .5 - start.Y;
            // Along the drag and across it, both measured in lengths of the drag.
            double along = (px * dx + py * dy) / length, across = (py * dx - px * dy) / length, t;
            switch (shape)
            {
                case GradientShape.Radial: t = Math.Sqrt(along * along + across * across); break;
                case GradientShape.Angle: t = (Math.Atan2(py, px) - angle) / (2 * Math.PI); t -= Math.Floor(t); break;
                case GradientShape.Reflected: t = Math.Abs(along); break;
                case GradientShape.Diamond: t = Math.Abs(along) + Math.Abs(across); break;
                default: t = along; break;
            }
            return GradientStop.At(stops, t);
        }, opacity, false);
    }

    internal static RasterEdit CaptureShape(Bitmap image, PixelSelection selection, GraphicsPath path,
        Color color, int size, int opacity, bool fill, bool strokeWhenFilled = false)
    {
        bool stroke = !fill || strokeWhenFilled;
        RectangleF bounds;
        using (var pen = ShapePen(size)) bounds = stroke ? path.GetBounds(null, pen) : path.GetBounds();
        Rectangle area = Clip(image, selection, Rectangle.FromLTRB((int)Math.Floor(bounds.Left) - 1,
            (int)Math.Floor(bounds.Top) - 1, (int)Math.Ceiling(bounds.Right) + 1, (int)Math.Ceiling(bounds.Bottom) + 1));
        if (area.Width <= 0 || area.Height <= 0 || opacity == 0) return null;

        PathData data = path.PathData;
        FillMode fillMode = path.FillMode;
        int[] pixels = SelectionPixels.Read(image, area);
        int ink = color.ToArgb();
        return new RasterEdit(area, pixels, token =>
        {
            using (var outline = new GraphicsPath(data.Points, data.Types, fillMode))
            using (var pen = ShapePen(size))
            using (var mask = new Bitmap(area.Width, area.Height, PixelFormat.Format32bppArgb))
            {
                using (Graphics graphics = Graphics.FromImage(mask))
                {
                    graphics.TranslateTransform(-area.X, -area.Y);
                    graphics.SmoothingMode = SmoothingMode.AntiAlias;
                    // Combine coverage before blending so the edge gets opacity only once.
                    if (fill) graphics.FillPath(Brushes.White, outline);
                    if (stroke) graphics.DrawPath(pen, outline);
                }
                int[] coverage = SelectionPixels.Read(mask, new Rectangle(Point.Empty, area.Size));
                return Blend(pixels, selection, area, (x, y) => (int)((uint)coverage[(y - area.Top) * area.Width + x - area.Left] >> 24),
                    (x, y) => ink, opacity, false, token);
            }
        });
    }

    private static Pen ShapePen(int size)
    {
        return new Pen(Color.White, size) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
    }

    private static Rectangle Clip(Bitmap image, PixelSelection selection, Rectangle bounds)
    {
        bounds.Intersect(new Rectangle(Point.Empty, image.Size));
        if (selection != null) bounds.Intersect(selection.Bounds);
        return bounds;
    }

    private static bool Apply(Bitmap image, PixelSelection selection, Rectangle area, Func<int, int, int> coverage,
        Func<int, int, int> color, int opacity, bool erase)
    {
        if (area.Width <= 0 || area.Height <= 0 || opacity == 0) return false;
        int[] pixels = SelectionPixels.Read(image, area);
        bool changed = Blend(pixels, selection, area, coverage, color, opacity, erase, CancellationToken.None);
        if (changed) SelectionPixels.Write(image, area, pixels);
        return changed;
    }

    private static bool Blend(int[] pixels, PixelSelection selection, Rectangle area, Func<int, int, int> coverage,
        Func<int, int, int> color, int opacity, bool erase, CancellationToken token)
    {
        int changed = 0;
        PixelWork.Blocks(area.Width, area.Height, (start, end) =>
        {
            bool dirtyBlock = false;
            for (int y = area.Top + start; y < area.Top + end; y++)
            {
                token.ThrowIfCancellationRequested();
                for (int x = area.Left; x < area.Right; x++)
                {
                    int alpha = (coverage(x, y) * opacity + 50) / 100;
                    if (selection != null) alpha = (alpha * selection.Coverage[y * selection.Width + x] + 127) / 255;
                    if (alpha == 0) continue;
                    int index = (y - area.Top) * area.Width + x - area.Left;
                    int old = pixels[index];
                    int pixel = erase ? SelectionPixels.WithCoverage(old, 255 - alpha) :
                        SelectionPixels.Composite(old, SelectionPixels.WithCoverage(color(x, y), alpha));
                    if (pixel != old) { pixels[index] = pixel; dirtyBlock = true; }
                }
            }
            if (dirtyBlock) System.Threading.Interlocked.Exchange(ref changed, 1);
        }, token);
        return changed != 0;
    }
}

internal sealed partial class SindriWindow
{
    private readonly System.Collections.Generic.List<TextObject> textItems = new System.Collections.Generic.List<TextObject>();
    private ToolStripMenuItem editText, deleteText;
    private TextObject selectedText;
    private bool textDrag, textResize, textChanged;
    private PointF textStart;
    private float textX, textY, textSize, textWidth, textHeight;
    private Rectangle textArea;
    private SizeF textLayout;
    private ImageMap textWarp;
    private PointF textPointer;
    private bool textPreviewed;

    private ToolStripMenuItem CreateTextMenu()
    {
        var menu = new ToolStripMenuItem("Te&xt");
        AddCommand(menu, "Text &tool", Keys.None, () => selectionTools.SelectedItem = "Text");
        editText = AddCommand(menu, "&Edit Selected Text", Keys.None, EditExistingText);
        deleteText = AddCommand(menu, "&Delete Selected Text", Keys.None, DeleteExistingText);
        return menu;
    }

    private void UpdateTextSelection()
    {
        SyncTextOptions();
        editText.Enabled = deleteText.Enabled = selectedText != null;
        TextObject item = ActiveTool == CanvasTool.Text && activeLayer != null && activeLayer.IsVisible && !activeLayer.IsLocked ? selectedText : null;
        if (item != null || preview.TextSelection != null)
        {
            preview.TextSelection = item;
            preview.Invalidate();
        }
    }

    private EditorLayer FindTextLayer(TextObject text, bool synchronize = true)
    {
        if (synchronize) SyncTextLayers();
        foreach (EditorLayer layer in LayerCompositor.Enumerate(layers))
            if (layer.Text == text) return layer;
        return null;
    }

    private void TextDown(PointF point)
    {
        TextObject hit = null;
        bool resize = false;
        if (selectedText != null && activeLayer != null && !activeLayer.IsLocked && activeLayer.IsVisible)
        {
            SizeF layout = selectedText.LayoutSize;
            PointF handle = selectedText.ToImage(new PointF(layout.Width, layout.Height));
            int reach = EditorUiLayout.Pixels(preview, 8);
            resize = Math.Abs(point.X - handle.X) * preview.Zoom <= reach && Math.Abs(point.Y - handle.Y) * preview.Zoom <= reach;
            if (resize) hit = selectedText;
        }
        if (hit == null)
        {
            SyncTextLayers();
            var items = new System.Collections.Generic.List<EditorLayer>(LayerCompositor.Enumerate(layers));
            for (int i = items.Count - 1; i >= 0; i--)
            {
                EditorLayer candidate = items[i];
                if (candidate.Text == null || !candidate.IsVisible || !candidate.Text.Hit(point)) continue;
                hit = candidate.Text; break;
            }
        }
        if (hit == null && (point.X < 0 || point.Y < 0 || point.X >= Image.Width || point.Y >= Image.Height)) return;
        if (hit != null)
        {
            EditorLayer layer = FindTextLayer(hit, false);
            SelectLayer(layer);
            if (layer.IsLocked) { status.Text = "The text layer is locked."; return; }
        }
        else { selectedText = null; UpdateTextSelection(); }
        textStart = point;
        textArea = Rectangle.Empty;
        textPointer = point;
        textPreviewed = false;
        textDrag = true;
        textResize = resize;
        textChanged = false;
        if (hit != null)
        {
            textX = hit.X; textY = hit.Y; textSize = hit.Size; textWidth = hit.Width; textLayout = hit.LayoutSize;
            textHeight = hit.BoxHeight;
            textWarp = hit.Warp;
        }
        preview.Capture = true;
    }

    private void TextMove(Point client)
    {
        if (!textDrag) return;
        if (selectedText == null)
        {
            PointF end = preview.ImagePoint(client);
            Rectangle area = SelectionBounds(textStart, end);
            if (area.Width < 8 || area.Height < 2 ||
                Math.Max(Math.Abs(end.X - textStart.X), Math.Abs(end.Y - textStart.Y)) * preview.Zoom < EditorUiLayout.Pixels(preview, 4))
                area = Rectangle.Empty;
            if (area == textArea) return;
            textArea = area;
            if (area.IsEmpty) preview.ClearSelectionFeedback();
            else preview.SetSelectionShape(area, false);
            return;
        }
        PointF p = DrawingPoint(client);
        if (textPointer == p) return;
        textPointer = p;
        textPreviewed = true;
        bool canPatch = selectedText.Warp == null && layerComposite != null && !baseCompositeDirty &&
            layerComposite.Size == canvasSize && preview.LayerComposite == layerComposite && preview.ColorPreview == null;
        Rectangle previous = canPatch ? selectedText.DragPaintBounds() : Rectangle.Empty;
        if (textResize)
        {
            PointF original = selectedText.ToLocal(textStart), current = selectedText.ToLocal(p);
            double scale = 1 + ((current.X - original.X) * textLayout.Width + (current.Y - original.Y) * textLayout.Height) /
                (textLayout.Width * textLayout.Width + textLayout.Height * textLayout.Height);
            float min = Math.Max(1 / textSize, 8 / textWidth), max = Math.Min(4096 / textSize, 32768 / textWidth);
            if (textHeight > 0) max = Math.Min(max, 32768 / textHeight);
            float factor = (float)Math.Min(max, Math.Max(min, scale));
            selectedText.BoxHeight = textHeight * factor;
            selectedText.SetSize(textSize * factor, textWidth * factor);
            textChanged = selectedText.Size != textSize || selectedText.Width != textWidth;
        }
        else
        {
            float dx = p.X - textStart.X, dy = p.Y - textStart.Y;
            textChanged = dx != 0 || dy != 0;
            if (textWarp != null) selectedText.Warp = textChanged ? textWarp.Then(ImageMap.Shift(dx, dy)) : textWarp;
            else { selectedText.X = textX + dx; selectedText.Y = textY + dy; }
        }
        if (canPatch && UpdateTextComposite(previous, selectedText.DragPaintBounds())) return;
        RenderLayers();
    }

    private bool UpdateTextComposite(Rectangle previous, Rectangle current)
    {
        Rectangle canvas = new Rectangle(Point.Empty, canvasSize);
        Rectangle oldRegion = Rectangle.Intersect(previous, canvas);
        Rectangle newRegion = Rectangle.Intersect(current, canvas);
        if (oldRegion.IntersectsWith(newRegion))
        {
            oldRegion = Rectangle.Union(oldRegion, newRegion);
            newRegion = Rectangle.Empty;
        }
        // A jump across the canvas should repaint the two text locations, not the area between them.
        if ((long)oldRegion.Width * oldRegion.Height + (long)newRegion.Width * newRegion.Height > 500000) return false;
        PatchTextRegion(oldRegion);
        PatchTextRegion(newRegion);
        preview.InvalidateTextHandles(previous);
        preview.InvalidateTextHandles(current);
        return true;
    }

    private void PatchTextRegion(Rectangle region)
    {
        if (region.Width <= 0 || region.Height <= 0) return;
        using (Bitmap patch = LayerCompositor.Render(canvasSize, layers, region: region))
            CanvasPixels.CopyRegion(patch, new Rectangle(Point.Empty, patch.Size), layerComposite, region);
        preview.UpdateCompositeRegion(region);
    }

    private void TextUp(Point client)
    {
        if (!textDrag) return;
        TextMove(client);
        bool create = selectedText == null;
        textDrag = false;
        preview.Capture = false;
        if (textChanged) FinishEdit(true, "Move or resize text");
        else if (textPreviewed) RenderLayers();
        textPreviewed = false;
        if (!create)
        {
            if (textResize && textChanged)
            {
                SetTextNumber(fontPixels, selectedText.Size);
                SetTextNumber(boxPixels, selectedText.Width);
                SetTextNumber(heightPixels, selectedText.BoxHeight);
            }
            return;
        }
        if (!textArea.IsEmpty)
        {
            preview.ClearSelectionFeedback();
            textPosition = textArea.Location;
            SetTextNumber(boxPixels, textArea.Width);
            SetTextNumber(heightPixels, textArea.Height);
        }
        else textPosition = textStart;
        UpdateTextDraft(true);
        FocusTextInput();
        UpdateCanvasStatus();
    }

    private void CancelTextGesture()
    {
        if (!textDrag) return;
        textDrag = false;
        if (!textArea.IsEmpty) preview.ClearSelectionFeedback();
        if (selectedText != null && textChanged)
        {
            selectedText.X = textX; selectedText.Y = textY; selectedText.Warp = textWarp;
            selectedText.SetSize(textSize, textWidth);
            selectedText.BoxHeight = textHeight;
        }
        textChanged = false;
        if (preview.Capture) preview.Capture = false;
        if (textPreviewed && !endingWorkspace) RenderLayers();
        textPreviewed = false;
    }

    private void EditExistingText()
    {
        if (selectedText == null) return;
        EditorLayer layer = FindTextLayer(selectedText);
        if (layer == null || layer.IsLocked) { status.Text = "The text layer is locked."; return; }
        CancelTextGesture();
        selectionTools.SelectedItem = "Text";
        SyncTextOptions();
        FocusTextInput();
    }

    private void DeleteExistingText()
    {
        if (selectedText == null) return;
        EditorLayer layer = FindTextLayer(selectedText);
        if (layer == null || layer.IsLocked) { status.Text = "The text layer is locked."; return; }
        SelectLayer(layer);
        DeleteLayer();
    }

    private void SyncTextOptions()
    {
        if (textInput == null || ActiveTool != CanvasTool.Text || Image == null)
        {
            preview.SetTextDraft(null);
            textDocument = null;
            textTarget = null;
            return;
        }
        if (textDocument != currentDocument || textTarget != selectedText) LoadTextOptions();
        else UpdateTextApply();
    }

    private void LoadTextProject(string path, bool import)
    {
        using (TextProject project = TextProject.Load(path))
        {
            var raster = new EditorLayer("Background") { Raster = project.Raster };
            var content = new System.Collections.Generic.List<EditorLayer> { raster };
            foreach (TextObject text in project.Items) content.Add(new EditorLayer(TextName(text)) { Text = text });
            AddDocument(Path.GetFileNameWithoutExtension(path), import ? null : path, project.Raster.Size, content, raster, import);
            project.Raster = null;
            project.Items.Clear();
        }
    }
}

internal sealed partial class SindriWindow
{
    private TextBox textInput;
    private ListBox textFonts, textAlignment;
    private StoneNumericUpDown fontPixels, boxPixels, heightPixels, rotationDegrees, outlinePixels, shadowPixels;
    private CheckBox textBold, textItalic, textUnderline, textMeme;
    private Button applyTextButton, textColorButton;
    private ColorPatch textSwatch;
    private EditingDocument textDocument;
    private TextObject textTarget;
    private PointF textPosition;

    private void AddTextControl(Control control)
    {
        toolOptionList.Controls.Add(control);
        refreshToolOptions.Add(tool => control.Visible = tool == CanvasTool.Text);
    }

    private StoneNumericUpDown TextNumber(string caption, int minimum, int maximum)
    {
        var field = new StoneNumericUpDown { Minimum = minimum, Maximum = maximum,
            DecimalPlaces = 1, Width = 72, AccessibleName = caption };
        AddTextControl(CreateToolSettingRow(caption, field));
        return field;
    }

    private CheckBox TextStyleOption(string caption)
    {
        var box = new StoneCheckBox { Text = caption, Margin = new Padding(0, 0, 0, 5) };
        box.Size = new Size(ToolSettingRowWidth, box.PreferredSize.Height);
        AddTextControl(box);
        return box;
    }

    private Button TextAction(string caption, Action action)
    {
        var button = EditorAction(caption, action);
        button.AutoSize = false;
        button.Size = new Size(ToolSettingRowWidth, 26);
        button.Margin = new Padding(0, 0, 0, 4);
        AddTextControl(button);
        return button;
    }

    private void CreateTextOptions()
    {
        textInput = new TextBox { AutoSize = false, Multiline = true, AcceptsReturn = true, MaxLength = 20000,
            ScrollBars = ScrollBars.Vertical, Width = ToolSettingRowWidth, Height = 82,
            Margin = new Padding(0, 0, 0, 5), AccessibleName = "Text content",
            BackColor = EditorTheme.Input, ForeColor = EditorTheme.Ink, BorderStyle = BorderStyle.FixedSingle };
        AddTextControl(textInput);
        textInput.KeyDown += delegate(object sender, KeyEventArgs e)
        {
            if (e.KeyData != (Keys.Control | Keys.Enter)) return;
            e.SuppressKeyPress = true;
            RunFileAction(ApplySidebarText);
        };
        applyTextButton = TextAction("Apply text", ApplySidebarText);
        TextAction("Cancel", () => { LoadTextOptions(); preview.Focus(); });
        textInput.TextChanged += delegate { UpdateTextApply(); };
        textFonts = CreateToolChoiceList("Font");
        ((StoneListBox)textFonts).FixedRows = 5;
        FitToolChoiceList(textFonts);
        AddTextControl(ToolChoiceGroup("Font", textFonts));
        fontPixels = TextNumber("Size (px)", 1, 4096);
        boxPixels = TextNumber("Box width (px)", 8, 32768);
        heightPixels = TextNumber("Box height (px)", 0, 32768);
        textAlignment = CreateToolChoiceList("Alignment");
        textAlignment.Items.AddRange(new[] { "Left", "Center", "Right" });
        FitToolChoiceList(textAlignment);
        AddTextControl(ToolChoiceGroup("Alignment", textAlignment));
        textBold = TextStyleOption("Bold");
        textItalic = TextStyleOption("Italic");
        textUnderline = TextStyleOption("Underline");
        textSwatch = new ColorPatch { Width = ToolSettingNumberWidth, Height = 22, AccessibleName = "Text color" };
        AddTextControl(CreateToolSettingRow("Color", textSwatch));
        textColorButton = TextAction("Use foreground", () => { textSwatch.Value = foreground; UpdateTextDraft(); });
        rotationDegrees = TextNumber("Rotation (°)", -360, 360);
        outlinePixels = TextNumber("Outline (px)", 0, 100);
        shadowPixels = TextNumber("Shadow (px)", 0, 100);
        textMeme = TextStyleOption("Meme style");
        textInput.TextChanged += delegate { UpdateTextDraft(); };
        textFonts.SelectedIndexChanged += delegate { UpdateTextDraft(); };
        textAlignment.SelectedIndexChanged += delegate { UpdateTextDraft(); };
        foreach (var field in new[] { fontPixels, boxPixels, heightPixels, rotationDegrees, outlinePixels, shadowPixels })
            field.ValueChanged += delegate { UpdateTextDraft(); };
        foreach (var check in new[] { textBold, textItalic, textUnderline, textMeme })
            check.CheckedChanged += delegate { UpdateTextDraft(); };
    }

    private void UpdateTextApply()
    {
        applyTextButton.Enabled = !string.IsNullOrWhiteSpace(textInput.Text) &&
            (textTarget == null || (activeLayer != null && !activeLayer.IsLocked));
    }

    private void LoadTextOptions()
    {
        preview.SetTextDraft(null);
        if (textFonts.Items.Count == 0)
        {
            textFonts.BeginUpdate();
            try
            {
                foreach (string name in TextObject.BundledFonts.Keys) textFonts.Items.Add(name);
                foreach (FontFamily family in FontFamily.Families)
                    using (family)
                        if (!TextObject.BundledFonts.ContainsKey(family.Name)) textFonts.Items.Add(family.Name);
            }
            finally { textFonts.EndUpdate(); }
        }
        textDocument = currentDocument;
        textTarget = selectedText;
        var item = textTarget ?? new TextObject { Color = foreground, Width = Math.Max(120, Math.Min(Image.Width, 320)) };
        textPosition = new PointF(item.X, item.Y);
        textInput.Text = item.Value;
        if (!textFonts.Items.Contains(item.Family)) textFonts.Items.Add(item.Family);
        textFonts.SelectedItem = item.Family;
        textAlignment.SelectedIndex = (int)item.Alignment;
        textBold.Checked = (item.Style & FontStyle.Bold) != 0;
        textItalic.Checked = (item.Style & FontStyle.Italic) != 0;
        textUnderline.Checked = (item.Style & FontStyle.Underline) != 0;
        textMeme.Checked = item.MemeStyle;
        textSwatch.Value = item.Color;
        SetTextNumber(fontPixels, item.Size);
        SetTextNumber(boxPixels, item.Width);
        SetTextNumber(heightPixels, item.BoxHeight);
        SetTextNumber(rotationDegrees, item.Angle);
        SetTextNumber(outlinePixels, item.Outline);
        SetTextNumber(shadowPixels, item.Shadow);
        UpdateTextApply();
    }

    private static void SetTextNumber(StoneNumericUpDown field, float value)
    {
        field.Value = Math.Min(field.Maximum, Math.Max(field.Minimum, (decimal)value));
    }

    private void FocusTextInput()
    {
        toolOptionList.ScrollControlIntoView(textInput);
        textInput.Focus();
        if (textTarget != null) textInput.SelectAll();
        else textInput.Select(textInput.TextLength, 0);
    }

    private void UpdateTextDraft(bool placing = false)
    {
        if ((!placing && preview.TextDraft == null) || textTarget != null || textDocument != currentDocument ||
            textFonts.SelectedIndex < 0 || textAlignment.SelectedIndex < 0) return;
        preview.SetTextDraft(ReadSidebarText());
    }

    private TextObject ReadSidebarText()
    {
        var edited = textTarget == null ? new TextObject { X = textPosition.X, Y = textPosition.Y } : textTarget.Copy();
        edited.Value = textInput.Text;
        edited.MemeStyle = textMeme.Checked;
        edited.Family = (string)textFonts.SelectedItem;
        edited.Size = (float)fontPixels.Value;
        edited.Width = (float)boxPixels.Value;
        edited.BoxHeight = (float)heightPixels.Value;
        edited.Alignment = (StringAlignment)textAlignment.SelectedIndex;
        edited.Style = (textBold.Checked ? FontStyle.Bold : FontStyle.Regular) |
            (textItalic.Checked ? FontStyle.Italic : FontStyle.Regular) |
            (textUnderline.Checked ? FontStyle.Underline : FontStyle.Regular);
        edited.Color = textSwatch.Value;
        edited.Angle = (float)rotationDegrees.Value;
        edited.Outline = (float)outlinePixels.Value;
        edited.Shadow = (float)shadowPixels.Value;
        return edited;
    }

    private void ApplySidebarText()
    {
        if (currentDocument != textDocument || selectedText != textTarget || !applyTextButton.Enabled ||
            textFonts.SelectedIndex < 0 || textAlignment.SelectedIndex < 0) return;
        var layer = textTarget == null ? null : FindTextLayer(textTarget);
        if (textTarget != null && (layer == null || layer.IsLocked)) return;
        var edited = ReadSidebarText();
        palette.Record(edited.Color);
        if (layer == null) InsertLayer(new EditorLayer(TextName(edited)) { Text = edited }, "Add text");
        else
        {
            if (layer.Name == TextName(textTarget)) layer.Name = TextName(edited);
            textItems.Remove(textTarget);
            textTarget.Dispose();
            layer.Text = selectedText = edited;
            LayerChangedNamed("Edit text");
        }
        preview.Focus();
    }
}
internal sealed partial class TextObject : IDisposable
{
    // Keep the private collection alive while the editor uses its font families.
    internal static readonly Dictionary<string, System.Drawing.Text.PrivateFontCollection> BundledFonts =
        new Dictionary<string, System.Drawing.Text.PrivateFontCollection>(StringComparer.OrdinalIgnoreCase);
    internal string Value = "", Family = BundledFonts.ContainsKey("Lato") ? "Lato" : "Segoe UI";

    static TextObject()
    {
        LoadFont("Lato", "Lato", "Lato");
        LoadFont("PT Sans", "ptsans", "PT_Sans-Web");
        LoadFont("PT Serif", "ptserif", "PT_Serif-Web");
        LoadFont("Cousine", "cousine", "Cousine");
    }

    private static void LoadFont(string name, string subfolder, string prefix)
    {
        string root = Environment.CurrentDirectory;
        foreach (string folder in new[] { AppDomain.CurrentDomain.BaseDirectory,
            Path.Combine(root, ".sindri-checkout"), root })
        {
            string directory = Path.Combine(folder, "fonts", subfolder);
            if (!File.Exists(Path.Combine(directory, prefix + "-Regular.ttf"))) continue;
            var fonts = new System.Drawing.Text.PrivateFontCollection();
            try
            {
                foreach (string face in new[] { "Regular", "Bold", "Italic", "BoldItalic" })
                    fonts.AddFontFile(Path.Combine(directory, prefix + "-" + face + ".ttf"));
                using (new FontFamily(name, fonts)) BundledFonts.Add(name, fonts);
                return;
            }
            catch (FileNotFoundException) { }
            catch (ArgumentException) { }
            fonts.Dispose();
        }
    }
    internal float X, Y, Width = 260, BoxHeight, Size = 32, Angle, Outline, Shadow;
    internal bool MemeStyle;
    private Color InkColor { get { return MemeStyle ? Color.White : Color; } }
    private float InkOutline { get { return MemeStyle ? Math.Max(1f, Size * .065f) : Outline; } }
    internal FontStyle Style;
    internal StringAlignment Alignment;
    internal Color Color = Color.Black;
    private GraphicsPath glyphs;
    private float layoutHeight;

    internal TextObject Copy()
    {
        var item = (TextObject)MemberwiseClone();
        item.glyphs = null;
        return item;
    }

    internal SizeF LayoutSize
    {
        get { EnsureLayout(); return new SizeF(Width, BoxHeight > 0 ? BoxHeight : layoutHeight); }
    }

    internal void SetSize(float size, float width)
    {
        if (Size == size && Width == width) return;
        Size = size; Width = width; Dispose();
    }

    internal PointF ToLocal(PointF point)
    {
        double angle = Angle * Math.PI / 180, c = Math.Cos(angle), s = Math.Sin(angle);
        if (Warp != null) point = Warp.Inverse().Point(point);
        float x = point.X - X, y = point.Y - Y;
        return new PointF((float)(x * c + y * s), (float)(-x * s + y * c));
    }

    internal PointF ToImage(PointF point)
    {
        double angle = Angle * Math.PI / 180, c = Math.Cos(angle), s = Math.Sin(angle);
        var result = new PointF(X + (float)(point.X * c - point.Y * s), Y + (float)(point.X * s + point.Y * c));
        return Warp == null ? result : Warp.Point(result);
    }

    internal Rectangle DragPaintBounds()
    {
        SizeF layout = LayoutSize;
        RectangleF bounds = RectangleF.Union(new RectangleF(PointF.Empty, layout), glyphs.GetBounds());
        float margin = Math.Max(InkOutline, Shadow) + 2;
        bounds.Inflate(margin, margin);
        PointF[] corners = ImageMap.Corners(bounds);
        float left = float.PositiveInfinity, top = float.PositiveInfinity, right = float.NegativeInfinity, bottom = float.NegativeInfinity;
        foreach (PointF corner in corners)
        {
            PointF point = ToImage(corner);
            left = Math.Min(left, point.X); top = Math.Min(top, point.Y);
            right = Math.Max(right, point.X); bottom = Math.Max(bottom, point.Y);
        }
        return Rectangle.FromLTRB((int)Math.Floor(left), (int)Math.Floor(top), (int)Math.Ceiling(right), (int)Math.Ceiling(bottom));
    }

    internal bool Hit(PointF point)
    {
        return new RectangleF(PointF.Empty, LayoutSize).Contains(ToLocal(point));
    }

    internal void Paint(Graphics graphics)
    {
        EnsureLayout();
        if (glyphs.PointCount == 0) return;
        GraphicsState state = graphics.Save();
        try
        {
            ApplyTextClip(graphics);
            if (Warp != null) { PaintProjected(graphics); return; }
            graphics.TranslateTransform(X, Y);
            graphics.RotateTransform(Angle);
            if (Shadow > 0)
            {
                GraphicsState shadowState = graphics.Save();
                graphics.TranslateTransform(Shadow, Shadow);
                using (var shade = new SolidBrush(System.Drawing.Color.FromArgb(140 * InkColor.A / 255, 0, 0, 0)))
                    graphics.FillPath(shade, glyphs);
                graphics.Restore(shadowState);
            }
            if (InkOutline > 0)
                using (var pen = new Pen(System.Drawing.Color.FromArgb(InkColor.A, 0, 0, 0), InkOutline * 2) { LineJoin = LineJoin.Round })
                    graphics.DrawPath(pen, glyphs);
            using (var ink = new SolidBrush(InkColor)) graphics.FillPath(ink, glyphs);
        }
        finally { graphics.Restore(state); }
    }

    private void EnsureLayout()
    {
        if (glyphs != null) return;
        glyphs = new GraphicsPath();
        try
        {
            string caption = MemeStyle ? Value.ToUpperInvariant() : Value;
            FontStyle faceStyle = MemeStyle ? FontStyle.Bold : Style;
            using (FontFamily family = ResolveFamily(Family))
            using (var surface = new Bitmap(1, 1))
            using (Graphics graphics = Graphics.FromImage(surface))
            using (var format = new StringFormat(StringFormat.GenericTypographic))
            {
                FontStyle face = faceStyle & (FontStyle.Bold | FontStyle.Italic);
                bool syntheticBold = false, syntheticItalic = false;
                if (!family.IsStyleAvailable(face))
                {
                    if ((face & FontStyle.Italic) != 0 && family.IsStyleAvailable(FontStyle.Italic))
                    {
                        face = FontStyle.Italic; syntheticBold = (faceStyle & FontStyle.Bold) != 0;
                    }
                    else if ((face & FontStyle.Bold) != 0 && family.IsStyleAvailable(FontStyle.Bold))
                    {
                        face = FontStyle.Bold; syntheticItalic = (faceStyle & FontStyle.Italic) != 0;
                    }
                    else
                    {
                        face = AvailableFace(family);
                        syntheticBold = (faceStyle & FontStyle.Bold) != 0 && (face & FontStyle.Bold) == 0;
                        syntheticItalic = (faceStyle & FontStyle.Italic) != 0 && (face & FontStyle.Italic) == 0;
                    }
                }
                graphics.PageUnit = GraphicsUnit.Pixel;
                format.FormatFlags |= StringFormatFlags.NoClip | StringFormatFlags.MeasureTrailingSpaces;
                FontStyle renderStyle = face | (faceStyle & FontStyle.Underline);
                using (var font = new Font(family, Size, renderStyle, GraphicsUnit.Pixel))
                {
                    format.Alignment = MemeStyle ? StringAlignment.Center : Alignment;
                    SizeF measured = graphics.MeasureString(caption, font, new SizeF(Width, 100000), format);
                    layoutHeight = Math.Max(Size, measured.Height) + 2;
                    glyphs.AddString(caption, family, (int)renderStyle, Size, new RectangleF(0, 0, Width, layoutHeight), format);
                }
                if (syntheticItalic && glyphs.PointCount != 0)
                {
                    using (var shear = new Matrix(1, 0, -.2f, 1, Size * .2f, 0)) glyphs.Transform(shear);
                }
                if (syntheticBold && glyphs.PointCount != 0)
                {
                    using (var copy = (GraphicsPath)glyphs.Clone())
                    using (var shift = new Matrix(1, 0, 0, 1, Math.Max(.5f, Size * .045f), 0))
                    {
                        copy.Transform(shift);
                        glyphs.FillMode = FillMode.Winding;
                        glyphs.AddPath(copy, false);
                    }
                }
            }
        }
        catch { Dispose(); throw; }
    }

    internal static FontFamily ResolveFamily(string name)
    {
        System.Drawing.Text.PrivateFontCollection collection;
        if (name != null && BundledFonts.TryGetValue(name, out collection)) return new FontFamily(name, collection);
        try { return new FontFamily(name); }
        catch (ArgumentException) { return FontFamily.GenericSansSerif; }
    }

    private static FontStyle AvailableFace(FontFamily family)
    {
        foreach (FontStyle candidate in new[] { FontStyle.Regular, FontStyle.Bold, FontStyle.Italic, FontStyle.Bold | FontStyle.Italic })
            if (family.IsStyleAvailable(candidate)) return candidate;
        return FontStyle.Regular;
    }

    public void Dispose()
    {
        if (glyphs != null) { glyphs.Dispose(); glyphs = null; }
    }
}

internal sealed class TextProject : IDisposable
{
    internal const string Filter = "Sindri editable project|*.sindri";
    internal const int FilterIndex = 7;
    private const string Signature = "SindriTextProject2";
    private const string LegacySignature = "SindriTextProject1";
    internal Bitmap Raster;
    internal readonly System.Collections.Generic.List<TextObject> Items = new System.Collections.Generic.List<TextObject>();

    internal static bool IsProject(string path)
    {
        return string.Equals(Path.GetExtension(path), ".sindri", StringComparison.OrdinalIgnoreCase);
    }

    internal static Bitmap Composite(Bitmap raster, System.Collections.Generic.IList<TextObject> items, int width = 0, int height = 0)
    {
        Bitmap output = ImageFiles.Resize(raster, width == 0 ? raster.Width : width, height == 0 ? raster.Height : height);
        try
        {
            using (Graphics g = Graphics.FromImage(output))
            {
                g.ScaleTransform((float)output.Width / raster.Width, (float)output.Height / raster.Height);
                Render(g, items);
            }
            return output;
        }
        catch { output.Dispose(); throw; }
    }

    internal static void Render(Graphics g, System.Collections.Generic.IList<TextObject> items)
    {
        if (items == null || items.Count == 0) return;
        GraphicsState state = g.Save();
        try
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            foreach (TextObject item in items) item.Paint(g);
        }
        finally { g.Restore(state); }
    }

    internal static void Save(string path, Bitmap raster, System.Collections.Generic.IList<TextObject> items)
    {
        ImageFiles.WriteAtomically(path, temporary =>
        {
            using (var writer = new BinaryWriter(File.Create(temporary)))
            using (var png = new MemoryStream())
            {
                raster.Save(png, ImageFormat.Png);
                writer.Write(Signature);
                writer.Write(checked((int)png.Length));
                writer.Write(png.GetBuffer(), 0, (int)png.Length);
                writer.Write(items.Count);
                foreach (TextObject item in items)
                {
                    writer.Write(item.Value); writer.Write(item.Family);
                    writer.Write(item.X); writer.Write(item.Y); writer.Write(item.Width); writer.Write(item.Size);
                    writer.Write(item.Angle); writer.Write(item.Outline); writer.Write(item.Shadow);
                    writer.Write((int)item.Style); writer.Write((int)item.Alignment); writer.Write(item.Color.ToArgb());
                    item.SaveTransform(writer);
                }
            }
        });
    }

    internal static TextProject Load(string path)
    {
        var project = new TextProject();
        try
        {
            using (var reader = new BinaryReader(File.OpenRead(path)))
            {
                string signature = reader.ReadString();
                if (signature != Signature && signature != LegacySignature) throw new InvalidDataException("This is not a supported Sindri project.");
                int length = reader.ReadInt32();
                if (length <= 0 || length > reader.BaseStream.Length - reader.BaseStream.Position - sizeof(int))
                    throw new InvalidDataException("Invalid image data in the Sindri project.");
                using (var png = new MemoryStream(reader.ReadBytes(length), false))
                    project.Raster = ImageFiles.Decode(png);
                int count = reader.ReadInt32();
                if (count < 0 || count > 10000) throw new InvalidDataException("Invalid text object count.");
                for (int i = 0; i < count; i++)
                {
                    var item = new TextObject
                    {
                        Value = reader.ReadString(), Family = reader.ReadString(),
                        X = ReadNumber(reader, -1000000, 1000000), Y = ReadNumber(reader, -1000000, 1000000),
                        Width = ReadNumber(reader, 8, 32768), Size = ReadNumber(reader, 1, 4096),
                        Angle = ReadNumber(reader, -360, 360), Outline = ReadNumber(reader, 0, 100), Shadow = ReadNumber(reader, 0, 100),
                        Style = (FontStyle)(reader.ReadInt32() & 7), Alignment = (StringAlignment)reader.ReadInt32(),
                        Color = Color.FromArgb(reader.ReadInt32())
                    };
                    if (item.Value.Length > 20000 || string.IsNullOrWhiteSpace(item.Value) || item.Family.Length > 255 ||
                        item.Alignment < StringAlignment.Near || item.Alignment > StringAlignment.Far)
                        throw new InvalidDataException("Invalid text formatting in the Sindri project.");
                    if (signature == Signature) item.LoadTransform(reader);
                    project.Items.Add(item);
                }
            }
            return project;
        }
        catch { project.Dispose(); throw; }
    }

    private static float ReadNumber(BinaryReader reader, float min, float max)
    {
        float value = reader.ReadSingle();
        if (float.IsNaN(value) || value < min || value > max) throw new InvalidDataException("Invalid text geometry in the Sindri project.");
        return value;
    }

    public void Dispose()
    {
        if (Raster != null) Raster.Dispose();
        foreach (TextObject item in Items) item.Dispose();
        Items.Clear();
    }
}

internal sealed class PixelSelection
{
    internal readonly int Width, Height;
    internal readonly byte[] Coverage;
    internal readonly Rectangle Bounds;

    internal PixelSelection(int width, int height, byte[] coverage)
    {
        Width = width; Height = height; Coverage = coverage;
        Rectangle bounds = Rectangle.Empty;
        object merge = new object();
        PixelWork.Blocks(width, height, (start, end) =>
        {
            int left = width, top = height, right = -1, bottom = -1;
            for (int y = start; y < end; y++)
            {
                int row = y * width;
                int first = 0, last = width - 1;
                while (first < width && coverage[row + first] == 0) first++;
                if (first == width) continue;
                while (last > first && coverage[row + last] == 0) last--;
                left = Math.Min(left, first); top = Math.Min(top, y);
                right = Math.Max(right, last); bottom = y;
            }
            if (right < left) return;
            Rectangle local = Rectangle.FromLTRB(left, top, right + 1, bottom + 1);
            lock (merge) bounds = bounds.IsEmpty ? local : Rectangle.Union(bounds, local);
        });
        Bounds = bounds;
    }

    internal bool Contains(Point p)
    {
        return Bounds.Contains(p) && Coverage[p.Y * Width + p.X] != 0;
    }

    internal static PixelSelection All(int width, int height)
    {
        var mask = new byte[checked(width * height)];
        for (int i = 0; i < mask.Length; i++) mask[i] = 255;
        return new PixelSelection(width, height, mask);
    }

    internal PixelSelection Combine(PixelSelection other, SelectionMode mode)
    {
        Rectangle area = mode == SelectionMode.Add ? other.Bounds : Rectangle.Intersect(Bounds, other.Bounds);
        if (area.Width <= 0 || area.Height <= 0)
            return mode == SelectionMode.Intersect ? null : this;

        var mask = mode == SelectionMode.Intersect ? new byte[Coverage.Length] : (byte[])Coverage.Clone();
        bool changed = mode == SelectionMode.Intersect;
        for (int y = area.Top; y < area.Bottom; y++)
            for (int i = y * Width + area.Left, end = y * Width + area.Right; i < end; i++)
            {
                byte next = other.Coverage[i];
                byte combined = mode == SelectionMode.Add ? Math.Max(Coverage[i], next) :
                    mode == SelectionMode.Subtract ? (byte)Math.Max(0, Coverage[i] - next) : Math.Min(Coverage[i], next);
                mask[i] = combined;
                changed |= Coverage[i] != combined;
            }
        return changed ? new PixelSelection(Width, Height, mask) : this;
    }

    internal PixelSelection Invert()
    {
        var mask = new byte[Coverage.Length];
        PixelWork.Blocks(Width, Height, (start, end) =>
        {
            for (int i = start * Width; i < end * Width; i++) mask[i] = (byte)(255 - Coverage[i]);
        });
        return new PixelSelection(Width, Height, mask);
    }

    internal static PixelSelection Shape(int width, int height, GraphicsPath path)
    {
        using (var mask = new Bitmap(width, height, PixelFormat.Format32bppArgb))
        {
            using (Graphics graphics = Graphics.FromImage(mask))
            {
                graphics.SmoothingMode = SmoothingMode.None;
                graphics.PixelOffsetMode = PixelOffsetMode.Half;
                graphics.FillPath(Brushes.White, path);
            }
            int[] pixels = SelectionPixels.Read(mask, new Rectangle(0, 0, width, height));
            var coverage = new byte[pixels.Length];
            for (int i = 0; i < pixels.Length; i++) coverage[i] = (byte)((uint)pixels[i] >> 24);
            return new PixelSelection(width, height, coverage);
        }
    }

    internal static PixelSelection Wand(Bitmap image, Point seed, int tolerance, PixelSelection limit = null,
        bool contiguous = true, int sampleSize = 1)
    {
        int width = image.Width, height = image.Height;
        var coverage = new byte[checked(width * height)];
        if (seed.X < 0 || seed.X >= width || seed.Y < 0 || seed.Y >= height || (limit != null && !limit.Contains(seed)))
            return new PixelSelection(width, height, coverage);
        int[] pixels = SelectionPixels.Read(image, new Rectangle(0, 0, width, height));
        int start = seed.Y * width + seed.X, reference = pixels[start];
        if (sampleSize > 1) reference = AverageSample(pixels, width, SampleArea(width, height, seed, sampleSize / 2));
        if (!contiguous)
        {
            for (int i = 0; i < pixels.Length; i++)
                if ((limit == null || limit.Coverage[i] != 0) && Matches(reference, pixels[i], tolerance))
                    coverage[i] = 255;
            return new PixelSelection(width, height, coverage);
        }

        var pending = new System.Collections.Generic.Queue<int>();
        pending.Enqueue(start);
        if (Matches(reference, pixels[start], tolerance)) coverage[start] = 255;
        while (pending.Count != 0)
        {
            int position = pending.Dequeue(), x = position % width;
            if (x != 0) Visit(position - 1, reference, tolerance, pixels, coverage, pending, limit);
            if (x != width - 1) Visit(position + 1, reference, tolerance, pixels, coverage, pending, limit);
            if (position >= width) Visit(position - width, reference, tolerance, pixels, coverage, pending, limit);
            if (position < pixels.Length - width) Visit(position + width, reference, tolerance, pixels, coverage, pending, limit);
        }
        return new PixelSelection(width, height, coverage);
    }

    internal static Color SampleColor(Bitmap bitmap, Point seed, int size)
    {
        if (size == 1)
        {
            lock (bitmap) return bitmap.GetPixel(seed.X, seed.Y);
        }
        Rectangle area = SampleArea(bitmap.Width, bitmap.Height, seed, size / 2);
        int[] pixels = SelectionPixels.Read(bitmap, area);
        return Color.FromArgb(AverageSample(pixels, area.Width, new Rectangle(Point.Empty, area.Size)));
    }

    internal static Rectangle SampleArea(int width, int height, Point seed, int radius)
    {
        return Rectangle.Intersect(new Rectangle(0, 0, width, height),
            new Rectangle(seed.X - radius, seed.Y - radius, radius * 2 + 1, radius * 2 + 1));
    }

    private static int AverageSample(int[] pixels, int width, Rectangle area)
    {
        long red = 0, green = 0, blue = 0, alpha = 0;
        for (int y = area.Top; y < area.Bottom; y++)
            for (int x = area.Left; x < area.Right; x++)
            {
                int pixel = pixels[y * width + x], weight = (int)((uint)pixel >> 24);
                alpha += weight;
                red += ((pixel >> 16) & 255) * weight;
                green += ((pixel >> 8) & 255) * weight;
                blue += (pixel & 255) * weight;
            }
        if (alpha == 0) return 0;
        int count = area.Width * area.Height;
        return (int)((alpha + count / 2) / count) << 24 |
            (int)((red + alpha / 2) / alpha) << 16 |
            (int)((green + alpha / 2) / alpha) << 8 |
            (int)((blue + alpha / 2) / alpha);
    }

    private static void Visit(int index, int reference, int tolerance, int[] pixels, byte[] coverage,
        System.Collections.Generic.Queue<int> pending, PixelSelection limit)
    {
        if (coverage[index] != 0 || (limit != null && limit.Coverage[index] == 0)) return;
        if (!Matches(reference, pixels[index], tolerance)) return;
        coverage[index] = 255;
        pending.Enqueue(index);
    }

    internal static bool Matches(int reference, int color, int tolerance)
    {
        if (((uint)(reference | color) >> 24) == 0) return true;
        for (int channel = 0; channel <= 24; channel += 8)
            if (Math.Abs(((color >> channel) & 255) - ((reference >> channel) & 255)) > tolerance) return false;
        return true;
    }

    internal PixelSelection Modify(SelectionChange operation, int radius)
    {
        var intermediate = new byte[Coverage.Length];
        var output = new byte[Coverage.Length];
        Scan(Coverage, intermediate, Width, Height, 1, Width, operation, radius);
        Scan(intermediate, output, Height, Width, Width, 1, operation, radius);
        return new PixelSelection(Width, Height, output);
    }

    private static void Scan(byte[] input, byte[] output, int length, int lines, int step, int spacing,
        SelectionChange operation, int radius)
    {
        bool average = operation == SelectionChange.Feather, maximum = operation == SelectionChange.Expand;
        PixelWork.Blocks(length, lines, (start, end) =>
        {
        var deque = average ? null : new int[length + 2 * radius];
        for (int line = start; line < end; line++)
        {
            int origin = line * spacing, first = 0, last = 0, sum = 0;
            for (int i = -radius; i < length + radius; i++)
            {
                int value = Sample(input, origin, step, length, i);
                int leaving = i - 2 * radius - 1;
                if (average) sum += value - Sample(input, origin, step, length, leaving);
                else
                {
                    if (last > first && deque[first] <= leaving) first++;
                    while (last > first)
                    {
                        int prior = Sample(input, origin, step, length, deque[last - 1]);
                        if (maximum ? prior > value : prior < value) break;
                        last--;
                    }
                    deque[last++] = i;
                }
                if (i < radius) continue;
                output[origin + (i - radius) * step] = (byte)(average ? (sum + radius) / (radius * 2 + 1) :
                    Sample(input, origin, step, length, deque[first]));
            }
        }
        });
    }

    private static int Sample(byte[] input, int origin, int step, int length, int position)
    {
        return position < 0 || position >= length ? 0 : input[origin + position * step];
    }

    internal Region CreatePaintClip()
    {
        using (var path = new GraphicsPath(FillMode.Winding))
        {
            for (int y = Bounds.Top; y < Bounds.Bottom; y++)
            {
                int row = y * Width, x = Bounds.Left;
                while (x < Bounds.Right)
                {
                    if (Coverage[row + x] == 0) { x++; continue; }
                    int start = x++;
                    while (x < Bounds.Right && Coverage[row + x] != 0) x++;
                    path.AddRectangle(new Rectangle(start, y, x - start, 1));
                }
            }
            return new Region(path);
        }
    }

    internal GraphicsPath CreateOutline()
    {
        if (Bounds.IsEmpty) return null;
        byte threshold = 1;
        foreach (byte value in Coverage)
        {
            if (value >= 128) { threshold = 128; break; }
        }
        var path = new GraphicsPath();
        AppendEdges(path, threshold, true, true);
        AppendEdges(path, threshold, true, false);
        AppendEdges(path, threshold, false, true);
        AppendEdges(path, threshold, false, false);
        return path;
    }

    private void AppendEdges(GraphicsPath path, byte threshold, bool horizontal, bool leading)
    {
        int startLine = horizontal ? Bounds.Top : Bounds.Left, lineEnd = horizontal ? Bounds.Bottom : Bounds.Right;
        int startPosition = horizontal ? Bounds.Left : Bounds.Top, endPosition = horizontal ? Bounds.Right : Bounds.Bottom;
        int imageLines = horizontal ? Height : Width, step = horizontal ? 1 : Width, stride = horizontal ? Width : 1;
        int neighbor = leading ? -1 : 1;
        for (int line = startLine; line < lineEnd; line++)
        {
            int run = -1;
            int adjacent = line + neighbor;
            int edge = leading ? line : line + 1;
            for (int position = startPosition; position <= endPosition; position++)
            {
                bool onEdge = position != endPosition &&
                    Coverage[line * stride + position * step] >= threshold &&
                    (adjacent < 0 || adjacent >= imageLines || Coverage[adjacent * stride + position * step] < threshold);
                if (onEdge) { if (run < 0) run = position; continue; }
                if (run < 0) continue;
                path.StartFigure();
                if (horizontal) path.AddLine(run, edge, position, edge);
                else path.AddLine(edge, run, edge, position);
                run = -1;
            }
        }
    }
}

internal enum SelectionMode { New, Add, Subtract, Intersect }

internal enum SelectionChange { Expand, Contract, Feather }

internal static class SelectionPixels
{
    internal static Bitmap Copy(Bitmap image, PixelSelection selection)
    {
        Rectangle area = selection.Bounds;
        int[] pixels = Read(image, area);
        ApplyCoverage(pixels, area, selection, false);
        var copy = new Bitmap(area.Width, area.Height, PixelFormat.Format32bppArgb);
        try
        {
            if (image.HorizontalResolution > 0 && image.VerticalResolution > 0)
                copy.SetResolution(image.HorizontalResolution, image.VerticalResolution);
            Write(copy, new Rectangle(Point.Empty, area.Size), pixels);
            return copy;
        }
        catch { copy.Dispose(); throw; }
    }

    internal static void Delete(Bitmap image, PixelSelection selection)
    {
        Rectangle area = selection.Bounds;
        int[] pixels = Read(image, area);
        ApplyCoverage(pixels, area, selection, true);
        Write(image, area, pixels);
    }

    private static void ApplyCoverage(int[] pixels, Rectangle area, PixelSelection selection, bool remove)
    {
        PixelWork.Blocks(area.Width, area.Height, (start, end) =>
        {
            for (int y = start; y < end; y++)
                for (int x = 0; x < area.Width; x++)
                {
                    int weight = selection.Coverage[(y + area.Y) * selection.Width + x + area.X];
                    int index = y * area.Width + x;
                    pixels[index] = WithCoverage(pixels[index], remove ? 255 - weight : weight);
                }
        });
    }

    internal static int WithCoverage(int pixel, int weight)
    {
        int alpha = ((int)((uint)pixel >> 24) * weight + 127) / 255;
        return alpha == 0 ? 0 : (pixel & 0xFFFFFF) | (alpha << 24);
    }

    internal static int Composite(int background, int foreground)
    {
        int frontAlpha = (int)((uint)foreground >> 24);
        if (frontAlpha == 0) return background;
        int backAlpha = (((int)((uint)background >> 24) * (255 - frontAlpha)) + 127) / 255;
        if (backAlpha == 0) return foreground;
        int alpha = backAlpha + frontAlpha, rgb = 0;
        for (int shift = 0; shift <= 16; shift += 8)
        {
            int channel = (((foreground >> shift) & 255) * frontAlpha +
                ((background >> shift) & 255) * backAlpha + alpha / 2) / alpha;
            rgb |= channel << shift;
        }
        return (alpha << 24) | rgb;
    }

    internal static int[] Read(Bitmap image, Rectangle area)
    {
        var pixels = new int[checked(area.Width * area.Height)];
        Transfer(image, area, pixels, false);
        return pixels;
    }

    internal static void Write(Bitmap image, Rectangle area, int[] pixels)
    {
        Transfer(image, area, pixels, true);
        BitmapRevision.MarkChanged(image);
    }

    private static void Transfer(Bitmap image, Rectangle area, int[] pixels, bool write)
    {
        lock (image)
        {
            BitmapData data = image.LockBits(area, write ? ImageLockMode.WriteOnly : ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                PixelWork.Blocks(area.Width, area.Height, (start, end) =>
                {
                    for (int y = start; y < end; y++)
                    {
                        IntPtr line = IntPtr.Add(data.Scan0, y * data.Stride);
                        if (write) Marshal.Copy(pixels, y * area.Width, line, area.Width);
                        else Marshal.Copy(line, pixels, y * area.Width, area.Width);
                    }
                }, pixelsPerWorker: 262144);
            }
            finally { image.UnlockBits(data); }
        }
    }
}

internal enum TransformTarget { Image, Raster, Selection, Text, Group }
internal enum TransformAction { Crop, Resize, Rotate, Right, Left, FlipHorizontal, FlipVertical, Stretch, Skew, Perspective }

internal sealed partial class SindriWindow
{
    private ToolStripMenuItem imageTransforms;

    private ToolStripMenuItem CreateTransformMenu()
    {
        imageTransforms = new ToolStripMenuItem("&Image");
        AddTransform("Crop", TransformAction.Crop);
        AddTransform("Resize Image", TransformAction.Resize);
        AddTransform("Rotate Freely", TransformAction.Rotate);
        AddTransform("Rotate Right (90 deg)", TransformAction.Right);
        AddTransform("Rotate Left (90 deg)", TransformAction.Left);
        AddTransform("Flip Horizontally", TransformAction.FlipHorizontal);
        AddTransform("Flip Vertically", TransformAction.FlipVertical);
        AddTransform("Stretch", TransformAction.Stretch);
        AddTransform("Skew", TransformAction.Skew);
        AddTransform("Perspective", TransformAction.Perspective);
        return imageTransforms;
    }

    private void AddTransform(string label, TransformAction action)
    {
        AddCommand(imageTransforms, label, Keys.None, () => TransformImage(action));
    }

    private void TransformImage(TransformAction action)
    {
        if (Image == null) return;
        var areas = new System.Collections.Generic.Dictionary<TransformTarget, Rectangle>();
        areas.Add(TransformTarget.Image, new Rectangle(Point.Empty, canvasSize));
        if (activeLayer != null && !activeLayer.IsLocked)
        {
            if (activeLayer.Raster != null || editingMask) areas.Add(TransformTarget.Raster, areas[TransformTarget.Image]);
            if (activeLayer.IsGroup && !editingMask) areas.Add(TransformTarget.Group, areas[TransformTarget.Image]);
            if (selection != null && (activeLayer.Raster != null || editingMask)) areas.Add(TransformTarget.Selection, selection.Bounds);
        }
        if (selectedText != null)
            areas.Add(TransformTarget.Text, selectedText.ImageBounds());
        using (var dialog = new TransformDialog(action, areas, selection == null ? Rectangle.Empty : selection.Bounds))
        {
            if (dialog.ShowDialog(this) != DialogResult.OK) return;
            ApplyTransform(action, dialog.Target, areas[dialog.Target], dialog.Values);
        }
    }

    private void ApplyTransform(TransformAction action, TransformTarget target, Rectangle area, decimal[] values)
    {
        CancelSelectionGesture();
        Rectangle canvas = new Rectangle(Point.Empty, Image.Size);
        Rectangle crop = area;
        ImageMap map;
        if (action == TransformAction.Crop)
        {
            crop = new Rectangle(area.X + (int)values[0], area.Y + (int)values[1], (int)values[2], (int)values[3]);
            if (!area.Contains(crop)) throw new ArgumentException("The crop must fit within the chosen target.");
            if (crop == area) return;
            if (crop.Width <= 0 || crop.Height <= 0) throw new ArgumentException("The crop must include part of the target.");
            map = ImageMap.Identity;
        }
        else
        {
            map = BuildMap(action, area, values);
            if (map.IsIdentity) return;
        }

        if (target == TransformTarget.Text)
        {
            EditorLayer textLayer = selectedText == null ? null : FindTextLayer(selectedText);
            if (textLayer == null || textLayer.IsLocked) return;
            if (textLayer.Mask != null)
            {
                Rectangle sampled = action == TransformAction.Crop ? Rectangle.Intersect(canvas, crop) : canvas;
                Bitmap old = textLayer.Mask;
                textLayer.Mask = sampled.Width <= 0 || sampled.Height <= 0
                    ? new Bitmap(canvas.Width, canvas.Height, PixelFormat.Format32bppArgb)
                    : RasterTransform.Render(old, sampled, canvas, map);
                if (activeLayer == textLayer && editingMask) SetCanvasBacking();
                old.Dispose();
            }
            if (action == TransformAction.Crop) selectedText.CropTo(crop);
            else selectedText.ApplyMap(map);
            FinishEdit(true, EditName(action.ToString()) + " text");
            return;
        }
        if (target == TransformTarget.Selection && (selection == null || !RasterEditable())) return;
        if (target == TransformTarget.Selection && action == TransformAction.Crop)
        {
            PixelSelection outside = RasterTransform.OutsideCrop(selection, crop);
            if (outside.Bounds.IsEmpty) return;
            SelectionPixels.Delete(Image, outside);
            byte[] keep = (byte[])selection.Coverage.Clone();
            for (int i = 0; i < keep.Length; i++) if (outside.Coverage[i] != 0) keep[i] = 0;
            SetSelection(new PixelSelection(Image.Width, Image.Height, keep));
            FinishEdit(true, "Crop selected pixels");
            return;
        }

        bool whole = target == TransformTarget.Image;
        Rectangle destination = whole ? map.Bounds(crop) : canvas;
        RasterTransform.Validate(destination.Size);
        ImageMap normalized = whole ? map.Then(ImageMap.Shift(-destination.X, -destination.Y)) : map;
        PixelSelection transformed = whole || target == TransformTarget.Selection
            ? (action == TransformAction.Crop ? null : RasterTransform.Mask(selection, new Rectangle(Point.Empty, destination.Size), normalized))
            : selection;
        if (target == TransformTarget.Selection)
        {
            Bitmap old = Image;
            Bitmap changed = RasterTransform.Selected(old, selection, map, canvas);
            if (editingMask) activeLayer.Mask = changed;
            else activeLayer.Raster = changed;
            SetCanvasBacking();
            old.Dispose();
            SetSelection(transformed);
            ClearRetouchSource();
            LayerChangedNamed(EditName(action.ToString()) + " selected pixels");
        }
        else TransformLayerGraph(action, target, crop, destination, map, normalized, transformed);
    }

    internal static ImageMap BuildMap(TransformAction action, Rectangle area, decimal[] values)
    {
        double cx = area.Left + area.Width / 2.0, cy = area.Top + area.Height / 2.0;
        switch (action)
        {
            case TransformAction.Resize:
            case TransformAction.Stretch:
                double sx = action == TransformAction.Resize ? (double)values[0] / area.Width : (double)values[0] / 100;
                double sy = action == TransformAction.Resize ? (double)values[1] / area.Height : (double)values[1] / 100;
                return ImageMap.Affine(sx, 0, 0, sy, area.X * (1 - sx), area.Y * (1 - sy));
            case TransformAction.FlipHorizontal:
                return ImageMap.Affine(-1, 0, 0, 1, cx * 2, 0);
            case TransformAction.FlipVertical:
                return ImageMap.Affine(1, 0, 0, -1, 0, cy * 2);
            case TransformAction.Skew:
                double x = Math.Tan((double)values[0] * Math.PI / 180), y = Math.Tan((double)values[1] * Math.PI / 180);
                var skew = ImageMap.Affine(1, x, y, 1, -x * cy, -y * cx);
                skew.Inverse();
                return skew;
            case TransformAction.Perspective:
                PointF[] corners = ImageMap.Corners(area);
                for (int i = 0; i < corners.Length; i++)
                { corners[i].X += (float)values[2 * i]; corners[i].Y += (float)values[2 * i + 1]; }
                return ImageMap.Perspective(area, corners);
            default:
                double degrees = action == TransformAction.Right ? 90 : action == TransformAction.Left ? -90 : (double)values[0];
                double radians = degrees * Math.PI / 180, c = Math.Cos(radians), s = Math.Sin(radians);
                double tx = cx - c * cx + s * cy, ty = cy - s * cx - c * cy;
                if (degrees % 90 == 0) { tx = Math.Round(tx); ty = Math.Round(ty); }
                return ImageMap.Affine(c, -s, s, c, tx, ty);
        }
    }
}

internal sealed class TransformDialog : StoneDialog
{
    private readonly StoneChoiceBox targets = new StoneChoiceBox(4);
    private readonly TableLayoutPanel options = new TableLayoutPanel { AutoSize = true, ColumnCount = 2, Dock = DockStyle.Top, Padding = new Padding(12, 4, 12, 4) };
    private readonly CheckBox lockRatio = new StoneCheckBox { Text = "Lock aspect ratio", AutoSize = true };
    private readonly TransformAction action;
    private readonly System.Collections.Generic.Dictionary<TransformTarget, Rectangle> areas;
    private readonly System.Collections.Generic.List<TransformTarget> choices = new System.Collections.Generic.List<TransformTarget>();
    private readonly System.Collections.Generic.List<StoneNumericUpDown> fields = new System.Collections.Generic.List<StoneNumericUpDown>();
    private readonly Rectangle currentSelection;
    private bool linking;
    private double ratio;

    internal TransformTarget Target { get { return choices[targets.SelectedIndex]; } }
    internal decimal[] Values { get { return fields.ConvertAll(control => control.Value).ToArray(); } }

    internal TransformDialog(TransformAction operation, System.Collections.Generic.Dictionary<TransformTarget, Rectangle> targetAreas, Rectangle selection)
    {
        action = operation; areas = targetAreas; currentSelection = selection;
        Text = Caption(action);
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = ShowInTaskbar = false;
        AutoSize = true; AutoSizeMode = AutoSizeMode.GrowAndShrink;
        var header = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(12, 12, 12, 4) };
        header.Controls.Add(new Label { Text = "Apply to", AutoSize = true, Anchor = AnchorStyles.Left });
        targets.Width = 210;
        MinimumSize = new Size(350, 0);
        foreach (TransformTarget value in new[] { TransformTarget.Image, TransformTarget.Raster, TransformTarget.Selection, TransformTarget.Text, TransformTarget.Group })
        {
            if (!areas.ContainsKey(value)) continue;
            choices.Add(value);
            targets.Items.Add(value == TransformTarget.Image ? "Entire image" :
                value == TransformTarget.Raster ? "Active layer pixels" : value == TransformTarget.Selection ? "Selected pixels" :
                value == TransformTarget.Text ? "Selected text layer" : "Selected group");
        }
        header.Controls.Add(targets);
        options.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 155));
        options.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 155));
        var buttons = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Top, FlowDirection = FlowDirection.RightToLeft, Padding = new Padding(12) };
        var ok = new Button { Text = "Apply", DialogResult = DialogResult.OK };
        var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel };
        buttons.Controls.Add(cancel); buttons.Controls.Add(ok);
        AcceptButton = ok; CancelButton = cancel;
        Controls.Add(buttons); Controls.Add(options); Controls.Add(header);
        targets.SelectedIndexChanged += delegate { SetOptions(); };
        targets.SelectedIndex = 0;
    }

    private static string Caption(TransformAction value)
    {
        switch (value)
        {
            case TransformAction.Right: return "Rotate Right";
            case TransformAction.Left: return "Rotate Left";
            case TransformAction.FlipHorizontal: return "Flip Horizontally";
            case TransformAction.FlipVertical: return "Flip Vertically";
            case TransformAction.Perspective: return "Perspective Distortion";
            default: return value.ToString();
        }
    }

    private void SetOptions()
    {
        options.SuspendLayout();
        try
        {
            options.Controls.Remove(lockRatio);
            foreach (Control control in new System.Collections.Generic.List<Control>(ControlsInOptions())) control.Dispose();
            fields.Clear();
            options.RowCount = 0;
            Rectangle area = areas[Target];
            switch (action)
            {
                case TransformAction.Crop:
                    Rectangle initial = Target == TransformTarget.Image && !currentSelection.IsEmpty ? currentSelection : area;
                    Number("Left offset (px)", initial.X - area.X, 0, Math.Max(0, area.Width - 1), 0);
                    Number("Top offset (px)", initial.Y - area.Y, 0, Math.Max(0, area.Height - 1), 0);
                    Number("Width (px)", initial.Width, 1, area.Width, 0);
                    Number("Height (px)", initial.Height, 1, area.Height, 0);
                    LinkSize(2, false);
                    break;
                case TransformAction.Resize:
                    Number("Width (px)", area.Width, 1, Math.Max(32768, area.Width), 0);
                    Number("Height (px)", area.Height, 1, Math.Max(32768, area.Height), 0);
                    LinkSize(0, true);
                    break;
                case TransformAction.Stretch:
                    Number("Horizontal (%)", 100, 1, 1000, 1);
                    Number("Vertical (%)", 100, 1, 1000, 1);
                    LinkSize(0, false);
                    break;
                case TransformAction.Rotate:
                    Number("Clockwise degrees", 0, -360, 360, 1);
                    break;
                case TransformAction.Skew:
                    Number("Horizontal degrees", 0, -75, 75, 1);
                    Number("Vertical degrees", 0, -75, 75, 1);
                    break;
                case TransformAction.Perspective:
                    foreach (string corner in new[] { "Top-left", "Top-right", "Bottom-right", "Bottom-left" })
                    {
                        Number(corner + " X offset (px)", 0, -32768, 32768, 1);
                        Number(corner + " Y offset (px)", 0, -32768, 32768, 1);
                    }
                    break;
            }
        }
        finally { options.ResumeLayout(true); }
    }

    private System.Collections.Generic.IEnumerable<Control> ControlsInOptions()
    {
        foreach (Control control in options.Controls) yield return control;
    }

    private void Number(string label, decimal value, decimal min, decimal max, int decimals)
    {
        var control = new StoneNumericUpDown { Minimum = min, Maximum = max, Value = value, DecimalPlaces = decimals, Dock = DockStyle.Fill };
        int row = fields.Count;
        fields.Add(control);
        options.Controls.Add(new Label { Text = label, AutoSize = true, Anchor = AnchorStyles.Left }, 0, row);
        options.Controls.Add(control, 1, row);
    }

    private void LinkSize(int index, bool enabled)
    {
        StoneNumericUpDown width = fields[index], height = fields[index + 1];
        ratio = (double)(width.Value / height.Value);
        lockRatio.Checked = enabled;
        options.Controls.Add(lockRatio, 1, fields.Count);
        width.ValueChanged += delegate { Link(height, (double)width.Value / ratio); };
        height.ValueChanged += delegate { Link(width, (double)height.Value * ratio); };
    }

    private void Link(StoneNumericUpDown control, double value)
    {
        if (!lockRatio.Checked || linking) return;
        linking = true;
        try { control.Value = Math.Min(control.Maximum, Math.Max(control.Minimum, Math.Round((decimal)value, control.DecimalPlaces))); }
        finally { linking = false; }
    }
}
internal sealed class ImageMap
{
    internal readonly double[] V;
    internal ImageMap(params double[] values) { V = values; }
    internal static ImageMap Identity { get { return Affine(1, 0, 0, 1, 0, 0); } }
    internal bool IsIdentity
    {
        get
        {
            for (int i = 0; i < 9; i++)
                if (Math.Abs(V[i] - (i % 4 == 0 ? 1 : 0)) > 1e-10) return false;
            return true;
        }
    }
    internal static ImageMap Affine(double a, double b, double c, double d, double x, double y)
    { return new ImageMap(a, b, x, c, d, y, 0, 0, 1); }
    internal static ImageMap Shift(double x, double y) { return Affine(1, 0, 0, 1, x, y); }

    internal ImageMap Then(ImageMap next)
    {
        var value = new double[9];
        for (int row = 0; row < 3; row++)
            for (int col = 0; col < 3; col++)
                for (int k = 0; k < 3; k++) value[row * 3 + col] += next.V[row * 3 + k] * V[k * 3 + col];
        return new ImageMap(value);
    }

    internal PointF Point(double x, double y)
    {
        double denominator = V[6] * x + V[7] * y + V[8];
        return new PointF((float)((V[0] * x + V[1] * y + V[2]) / denominator),
            (float)((V[3] * x + V[4] * y + V[5]) / denominator));
    }
    internal PointF Point(PointF point) { return Point(point.X, point.Y); }

    internal ImageMap Inverse()
    {
        double a = V[0], b = V[1], c = V[2], d = V[3], e = V[4], f = V[5], g = V[6], h = V[7], i = V[8];
        var adj = new[] { e*i-f*h, c*h-b*i, b*f-c*e, f*g-d*i, a*i-c*g, c*d-a*f, d*h-e*g, b*g-a*h, a*e-b*d };
        double determinant = a * adj[0] + b * adj[3] + c * adj[6];
        if (double.IsNaN(determinant) || double.IsInfinity(determinant) || Math.Abs(determinant) < 1e-14)
            throw new ArgumentException("The transformation collapses the image.");
        for (int j = 0; j < adj.Length; j++) adj[j] /= determinant;
        return new ImageMap(adj);
    }

    internal static PointF[] Corners(RectangleF rect)
    {
        return new[] { new PointF(rect.Left, rect.Top), new PointF(rect.Right, rect.Top),
            new PointF(rect.Right, rect.Bottom), new PointF(rect.Left, rect.Bottom) };
    }

    internal Rectangle Bounds(RectangleF rect)
    {
        var corners = Corners(rect);
        double left = double.PositiveInfinity, top = left, right = double.NegativeInfinity, bottom = right;
        foreach (PointF p in corners)
        {
            PointF point = Point(p);
            if (float.IsNaN(point.X) || float.IsNaN(point.Y) || Math.Abs(point.X) > 1000000 || Math.Abs(point.Y) > 1000000)
                throw new ArgumentException("The transformed bounds are too large.");
            left = Math.Min(left, point.X); top = Math.Min(top, point.Y);
            right = Math.Max(right, point.X); bottom = Math.Max(bottom, point.Y);
        }
        return Rectangle.FromLTRB((int)Math.Floor(left + .00001), (int)Math.Floor(top + .00001),
            (int)Math.Ceiling(right - .00001), (int)Math.Ceiling(bottom - .00001));
    }

    internal static ImageMap Perspective(Rectangle rect, PointF[] q)
    {
        double direction = 0;
        for (int i = 0; i < 4; i++)
        {
            PointF a = q[i], b = q[(i + 1) % 4], c = q[(i + 2) % 4];
            double cross = (b.X - a.X) * (c.Y - b.Y) - (b.Y - a.Y) * (c.X - b.X);
            if (Math.Abs(cross) < .001 || (i != 0 && Math.Sign(cross) != direction))
                throw new ArgumentException("The perspective corners must form a convex quadrilateral.");
            direction = Math.Sign(cross);
        }
        double x0 = q[0].X, x1 = q[1].X, x2 = q[2].X, x3 = q[3].X;
        double y0 = q[0].Y, y1 = q[1].Y, y2 = q[2].Y, y3 = q[3].Y;
        double dx1 = x1 - x2, dx2 = x3 - x2, dy1 = y1 - y2, dy2 = y3 - y2;
        double sx = x0 - x1 + x2 - x3, sy = y0 - y1 + y2 - y3;
        double determinant = dx1 * dy2 - dx2 * dy1;
        double g = (sx * dy2 - dx2 * sy) / determinant, h = (dx1 * sy - sx * dy1) / determinant;
        var unit = new ImageMap(x1 - x0 + g * x1, x3 - x0 + h * x3, x0,
            y1 - y0 + g * y1, y3 - y0 + h * y3, y0, g, h, 1);
        return Shift(-rect.X, -rect.Y).Then(Affine(1.0 / rect.Width, 0, 0, 1.0 / rect.Height, 0, 0)).Then(unit);
    }
}

internal static class RasterTransform
{
    internal static Bitmap Render(Bitmap image, Rectangle source, Rectangle destination, ImageMap map,
        System.Threading.CancellationToken cancellation = default(System.Threading.CancellationToken))
    {
        Validate(destination.Size);
        int[] pixels = SelectionPixels.Read(image, source);
        int[] transformed = Sample(pixels, source, destination, map, cancellation);
        var output = new Bitmap(destination.Width, destination.Height, PixelFormat.Format32bppArgb);
        try
        {
            if (image.HorizontalResolution > 0 && image.VerticalResolution > 0)
                output.SetResolution(image.HorizontalResolution, image.VerticalResolution);
            SelectionPixels.Write(output, new Rectangle(Point.Empty, output.Size), transformed);
            return output;
        }
        catch { output.Dispose(); throw; }
    }

    internal static PixelSelection Mask(PixelSelection selection, Rectangle destination, ImageMap map)
    {
        if (selection == null) return null;
        Rectangle source = selection.Bounds;
        var pixels = new int[source.Width * source.Height];
        for (int y = 0; y < source.Height; y++)
            for (int x = 0; x < source.Width; x++)
                pixels[y * source.Width + x] = selection.Coverage[(source.Y + y) * selection.Width + source.X + x] << 24;
        int[] transformed = Sample(pixels, source, destination, map);
        var coverage = new byte[transformed.Length];
        for (int i = 0; i < transformed.Length; i++) coverage[i] = (byte)((uint)transformed[i] >> 24);
        return new PixelSelection(destination.Width, destination.Height, coverage);
    }

    internal static void Validate(Size size)
    {
        if (size.Width < 1 || size.Height < 1 || size.Width > 32768 || size.Height > 32768 ||
            (long)size.Width * size.Height > 100000000)
            throw new ArgumentException("Choose a result up to 32768 pixels per side and 100 million pixels total.");
    }

    private static int[] Sample(int[] source, Rectangle input, Rectangle output, ImageMap forward,
        System.Threading.CancellationToken cancellation = default(System.Threading.CancellationToken))
    {
        var pixels = new int[checked(output.Width * output.Height)];
        double[] a = forward.Inverse().V;
        var parallel = PixelWork.Options(output.Width, output.Height, cancellation);
        System.Threading.Tasks.Parallel.For(0, output.Height, parallel, y =>
        {
            double py = output.Y + y + .5;
            for (int x = 0; x < output.Width; x++)
            {
                double px = output.X + x + .5;
                double z = a[6] * px + a[7] * py + a[8];
                double sx = (a[0] * px + a[1] * py + a[2]) / z - input.X - .5;
                double sy = (a[3] * px + a[4] * py + a[5]) / z - input.Y - .5;
                if (!(sx >= -.5 && sy >= -.5 && sx < input.Width - .5 && sy < input.Height - .5)) continue;
                sx = Math.Max(0, Math.Min(input.Width - 1, sx)); sy = Math.Max(0, Math.Min(input.Height - 1, sy));
                int ix = (int)sx, iy = (int)sy, nextX = Math.Min(ix + 1, input.Width - 1), nextY = Math.Min(iy + 1, input.Height - 1);
                int p = source[iy * input.Width + ix];
                double dx = sx - ix, dy = sy - iy;
                if (dx < 1e-10 && dy < 1e-10) { pixels[y * output.Width + x] = p; continue; }
                double alpha = 0, r = 0, g = 0, b = 0;
                Mix(p, (1 - dx) * (1 - dy), ref alpha, ref r, ref g, ref b);
                Mix(source[iy * input.Width + nextX], dx * (1 - dy), ref alpha, ref r, ref g, ref b);
                Mix(source[nextY * input.Width + ix], (1 - dx) * dy, ref alpha, ref r, ref g, ref b);
                Mix(source[nextY * input.Width + nextX], dx * dy, ref alpha, ref r, ref g, ref b);
                if (alpha >= .5) pixels[y * output.Width + x] = Color.FromArgb((int)Math.Round(alpha),
                    (int)Math.Round(r / alpha), (int)Math.Round(g / alpha), (int)Math.Round(b / alpha)).ToArgb();
            }
        });
        return pixels;
    }

    private static void Mix(int pixel, double weight, ref double alpha, ref double red, ref double green, ref double blue)
    {
        double a = ((uint)pixel >> 24) * weight;
        alpha += a; red += ((pixel >> 16) & 255) * a; green += ((pixel >> 8) & 255) * a; blue += (pixel & 255) * a;
    }

    internal static Bitmap Selected(Bitmap image, PixelSelection selection, ImageMap map, Rectangle canvas)
    {
        Bitmap result = LayerCompositor.Clone(image);
        try
        {
            Rectangle destination = Rectangle.Intersect(map.Bounds(selection.Bounds), canvas);
            using (Bitmap source = SelectionPixels.Copy(image, selection))
            {
                SelectionPixels.Delete(result, selection);
                if (destination.Width > 0 && destination.Height > 0)
                {
                    ImageMap localMap = ImageMap.Shift(selection.Bounds.X, selection.Bounds.Y).Then(map);
                    using (Bitmap moved = Render(source, new Rectangle(Point.Empty, source.Size), destination, localMap))
                    {
                        int[] foreground = SelectionPixels.Read(moved, new Rectangle(Point.Empty, moved.Size));
                        int[] background = SelectionPixels.Read(result, destination);
                        for (int i = 0; i < background.Length; i++)
                            background[i] = SelectionPixels.Composite(background[i], foreground[i]);
                        SelectionPixels.Write(result, destination, background);
                    }
                }
            }
            return result;
        }
        catch { result.Dispose(); throw; }
    }

    internal static PixelSelection OutsideCrop(PixelSelection selection, Rectangle keep)
    {
        var removal = (byte[])selection.Coverage.Clone();
        for (int y = keep.Top; y < keep.Bottom; y++)
            Array.Clear(removal, y * selection.Width + keep.Left, keep.Width);
        return new PixelSelection(selection.Width, selection.Height, removal);
    }
}
internal sealed partial class TextObject
{
    internal ImageMap Warp;
    internal PointF[][] Clips;

    internal void ApplyMap(ImageMap map)
    {
        Warp = Warp == null ? map : Warp.Then(map);
    }

    internal void CropTo(Rectangle crop)
    {
        var clips = new System.Collections.Generic.List<PointF[]>();
        if (Clips != null) clips.AddRange(Clips);
        PointF[] polygon = ImageMap.Corners(crop);
        for (int i = 0; i < polygon.Length; i++) polygon[i] = ToLocal(polygon[i]);
        clips.Add(polygon);
        Clips = clips.ToArray();
    }

    internal Rectangle ImageBounds()
    {
        PointF[] points = ImageMap.Corners(new RectangleF(PointF.Empty, LayoutSize));
        var bounds = new GraphicsPath();
        try
        {
            for (int i = 0; i < points.Length; i++) points[i] = ToImage(points[i]);
            bounds.AddPolygon(points);
            RectangleF rectangle = bounds.GetBounds();
            return Rectangle.FromLTRB((int)Math.Floor(rectangle.Left), (int)Math.Floor(rectangle.Top),
                (int)Math.Ceiling(rectangle.Right), (int)Math.Ceiling(rectangle.Bottom));
        }
        finally { bounds.Dispose(); }
    }

    private void ApplyTextClip(Graphics graphics)
    {
        if (BoxHeight > 0)
        {
            var corners = ImageMap.Corners(new RectangleF(0, 0, Width, BoxHeight));
            for (int i = 0; i < corners.Length; i++) corners[i] = ToImage(corners[i]);
            using (var box = new GraphicsPath())
            {
                box.AddPolygon(corners);
                graphics.SetClip(box, CombineMode.Intersect);
            }
        }
        if (Clips == null) return;
        foreach (PointF[] clip in Clips)
        {
            var points = new PointF[clip.Length];
            for (int i = 0; i < clip.Length; i++) points[i] = ToImage(clip[i]);
            using (var shape = new GraphicsPath())
            {
                shape.AddPolygon(points);
                graphics.SetClip(shape, CombineMode.Intersect);
            }
        }
    }

    private void PaintProjected(Graphics graphics)
    {
        if (Shadow > 0)
            using (GraphicsPath shadow = ProjectPath(glyphs, Shadow))
            using (var shade = new SolidBrush(System.Drawing.Color.FromArgb(140 * InkColor.A / 255, 0, 0, 0)))
                if (shadow != null) graphics.FillPath(shade, shadow);

        if (InkOutline > 0)
            using (var stroke = (GraphicsPath)glyphs.Clone())
            using (var pen = new Pen(System.Drawing.Color.Black, InkOutline * 2) { LineJoin = LineJoin.Round })
            {
                stroke.Widen(pen);
                using (GraphicsPath outline = ProjectPath(stroke, 0))
                using (var ink = new SolidBrush(System.Drawing.Color.FromArgb(InkColor.A, 0, 0, 0)))
                    if (outline != null) graphics.FillPath(ink, outline);
            }
        using (GraphicsPath shape = ProjectPath(glyphs, 0))
        using (var ink = new SolidBrush(InkColor))
            if (shape != null) graphics.FillPath(ink, shape);
    }

    private GraphicsPath ProjectPath(GraphicsPath path, float offset)
    {
        using (var flattened = (GraphicsPath)path.Clone())
        {
            flattened.Flatten(null, .2f);
            if (flattened.PointCount == 0) return null;
            PointF[] points = flattened.PathPoints;
            for (int i = 0; i < points.Length; i++)
            {
                points[i] = ToImage(new PointF(points[i].X + offset, points[i].Y + offset));
                if (!ValidCoordinate(points[i].X) || !ValidCoordinate(points[i].Y)) return null;
            }
            return new GraphicsPath(points, flattened.PathTypes, flattened.FillMode);
        }
    }

    internal static bool ValidCoordinate(float value) { return !float.IsNaN(value) && Math.Abs(value) <= 1000000; }

    internal void SaveTransform(BinaryWriter writer)
    {
        writer.Write(Warp != null);
        if (Warp != null) foreach (double value in Warp.V) writer.Write(value);
        int count = Clips == null ? 0 : Clips.Length;
        // Existing auto-height text starts directly with the nonnegative clip count.
        if (MemeStyle) writer.Write(-2);
        if (BoxHeight > 0) { writer.Write(-1); writer.Write(BoxHeight); }
        writer.Write(count);
        if (Clips != null)
            foreach (PointF[] clip in Clips)
                foreach (PointF p in clip) { writer.Write(p.X); writer.Write(p.Y); }
    }

    internal void LoadTransform(BinaryReader reader)
    {
        if (reader.ReadBoolean())
        {
            var values = new double[9];
            for (int i = 0; i < values.Length; i++)
            {
                values[i] = reader.ReadDouble();
                if (double.IsInfinity(values[i]) || double.IsNaN(values[i])) throw new InvalidDataException("Invalid layer transform.");
            }
            Warp = new ImageMap(values);
            Warp.Inverse();
        }
        int count = reader.ReadInt32();
        MemeStyle = count == -2;
        if (MemeStyle) count = reader.ReadInt32();
        if (count == -1)
        {
            BoxHeight = reader.ReadSingle();
            if (!ValidCoordinate(BoxHeight) || BoxHeight <= 0 || BoxHeight > 32768)
                throw new InvalidDataException("Invalid text box height.");
            count = reader.ReadInt32();
        }
        if (count < 0 || count > 10000) throw new InvalidDataException("Invalid text clipping count.");
        Clips = new PointF[count][];
        for (int i = 0; i < count; i++)
        {
            Clips[i] = new PointF[4];
            for (int j = 0; j < 4; j++)
            {
                float x = reader.ReadSingle(), y = reader.ReadSingle();
                if (!ValidCoordinate(x) || !ValidCoordinate(y)) throw new InvalidDataException("Invalid text clipping geometry.");
                Clips[i][j] = new PointF(x, y);
            }
        }
    }
}

internal sealed partial class SindriWindow
{
    private ToolStripMenuItem adjustmentsMenu, filtersMenu;

    private ToolStripMenuItem CreateFiltersMenu()
    {
        filtersMenu = new ToolStripMenuItem("Fi&lters");
        AddFilter("Gaussian Blur", RasterFilter.GaussianBlur);
        AddFilter("Motion Blur", RasterFilter.MotionBlur);
        AddFilter("Sharpen", RasterFilter.Sharpen);
        AddFilter("Noise Reduction", RasterFilter.NoiseReduction);
        AddFilter("Pixelation", RasterFilter.Pixelation);
        return filtersMenu;
    }

    private void AddFilter(string title, RasterFilter filter)
    {
        AddCommand(filtersMenu, title, Keys.None, () => FilterImage(title, filter));
    }

    private void FilterImage(string title, RasterFilter filter)
    {
        if (Image == null || !RasterEditable()) return;
        CancelSelectionGesture();
        Rectangle canvas = new Rectangle(Point.Empty, Image.Size);
        Rectangle target = selection == null ? canvas : selection.Bounds;
        int halo = RasterFilters.Halo(filter);
        Rectangle source = Rectangle.Inflate(target, halo, halo);
        source.Intersect(canvas);
        int[] pixels = SelectionPixels.Read(Image, source);
        ShowRasterEffect(target, present => new AdjustmentDialog(title, filter, pixels, source, target, selection, present));
    }

    private ToolStripMenuItem CreateAdjustmentsMenu()
    {
        adjustmentsMenu = new ToolStripMenuItem("&Adjust");
        AddAdjustment("Brightness / Contrast", ColorAdjustment.BrightnessContrast);
        AddAdjustment("Hue / Saturation / Lightness", ColorAdjustment.HueSaturationLightness);
        AddAdjustment("Exposure / Gamma", ColorAdjustment.ExposureGamma);
        AddAdjustment("Color Balance", ColorAdjustment.ColorBalance);
        AddAdjustment("Temperature", ColorAdjustment.Temperature);
        AddAdjustment("Levels", ColorAdjustment.Levels);
        AddAdjustment("Curves", ColorAdjustment.Curves);
        adjustmentsMenu.DropDownItems.Add(new ToolStripSeparator());
        AddAdjustment("Grayscale", ColorAdjustment.Grayscale);
        AddAdjustment("Sepia", ColorAdjustment.Sepia);
        AddAdjustment("Invert Colors", ColorAdjustment.Invert);
        AddAdjustment("Automatic Color Correction", ColorAdjustment.Automatic);
        return adjustmentsMenu;
    }

    private void AddAdjustment(string label, ColorAdjustment kind)
    {
        AddCommand(adjustmentsMenu, label, Keys.None, () => AdjustColors(label.TrimEnd('.'), kind));
    }

    private void AdjustColors(string caption, ColorAdjustment kind)
    {
        if (Image == null || !RasterEditable()) return;
        CancelSelectionGesture();
        Rectangle area = selection == null ? new Rectangle(Point.Empty, Image.Size) : selection.Bounds;
        int[] source = SelectionPixels.Read(Image, area);
        ShowRasterEffect(area, present => new AdjustmentDialog(caption, kind, source, area, selection, present));
    }

    private void ShowRasterEffect(Rectangle area, Func<Action<Bitmap>, AdjustmentDialog> create)
    {
        using (var dialog = create(bitmap => ShowLayerPreview(bitmap, area)))
        {
            if (dialog.ShowDialog(this) != DialogResult.OK || dialog.Result == null) return;
            int[] pixels = SelectionPixels.Read(dialog.Result, new Rectangle(Point.Empty, area.Size));
            SelectionPixels.Write(Image, area, pixels);
            FinishEdit(true, dialog.Text);
        }
    }
}

internal sealed class AdjustmentDialog : StoneDialog
{
    private readonly ColorAdjustment kind;
    private readonly RasterFilter? filter;
    private readonly Rectangle sourceArea;
    private readonly int[] source;
    private readonly Rectangle area;
    private readonly PixelSelection selection;
    private readonly Action<Bitmap> present;
    private readonly TableLayoutPanel panel = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(12), ColumnCount = 2 };
    private readonly System.Collections.Generic.List<AdjustmentValue> parameters = new System.Collections.Generic.List<AdjustmentValue>();
    private readonly CheckBox previewEnabled = new StoneCheckBox { Text = "Live preview", Checked = true, AutoSize = true };
    private readonly Label feedback = new Label { AutoSize = true };
    private readonly Button apply = new Button { Text = "Apply", DialogResult = DialogResult.OK };
    private readonly Timer timer = new Timer { Interval = 90 };
    private readonly StoneChoiceBox channel = new StoneChoiceBox(4);
    private readonly Point[][] curves = { IdentityCurve(), IdentityCurve(), IdentityCurve(), IdentityCurve() };
    private CurveEditor editor;
    private System.Threading.CancellationTokenSource pending;
    private Bitmap result;
    private bool ready, closed, resetting;
    internal Bitmap Result { get { return result; } }

    internal AdjustmentDialog(string title, ColorAdjustment operation, int[] pixels, Rectangle region,
        PixelSelection mask, Action<Bitmap> showPreview)
        : this(title, operation, null, pixels, region, region, mask, showPreview) { }

    internal AdjustmentDialog(string title, RasterFilter operation, int[] pixels, Rectangle sourceRegion,
        Rectangle region, PixelSelection mask, Action<Bitmap> showPreview)
        : this(title, default(ColorAdjustment), operation, pixels, sourceRegion, region, mask, showPreview) { }

    private AdjustmentDialog(string title, ColorAdjustment adjustment, RasterFilter? spatialFilter,
        int[] pixels, Rectangle sourceRegion, Rectangle region, PixelSelection mask, Action<Bitmap> showPreview)
    {
        Text = title; kind = adjustment; filter = spatialFilter; source = pixels; sourceArea = sourceRegion;
        area = region; selection = mask; present = showPreview;
        StartPosition = FormStartPosition.Manual;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = ShowInTaskbar = false;
        AutoSize = true; AutoSizeMode = AutoSizeMode.GrowAndShrink;
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 140));
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 245));
        MinimumSize = new Size(425, 0);
        Configure();
        var target = new Label { Text = mask == null ? "Raster layer" : "Selected pixels", AutoSize = true, Margin = new Padding(3, 10, 3, 3) };
        previewEnabled.CheckedChanged += delegate { present(previewEnabled.Checked ? result : null); };
        AddRow(target, previewEnabled);
        AddRow(feedback, null);
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, FlowDirection = FlowDirection.RightToLeft, Padding = new Padding(8) };
        var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel };
        var reset = new Button { Text = "Reset" };
        reset.Click += delegate { ResetPreview(); };
        buttons.Controls.Add(cancel); buttons.Controls.Add(apply); buttons.Controls.Add(reset);
        Controls.Add(buttons); Controls.Add(panel);
        AcceptButton = apply; CancelButton = cancel;
        timer.Tick += delegate { timer.Stop(); RenderPreview(); };
        Shown += delegate { PositionPreviewDialog(); QueuePreview(); };
        FormClosing += delegate(object sender, FormClosingEventArgs e)
        {
            if (DialogResult == DialogResult.OK && !ready) { e.Cancel = true; return; }
            closed = true;
            timer.Stop();
            if (pending != null) pending.Cancel();
            present(null);
        };
        apply.Enabled = false;
    }

    private void PositionPreviewDialog()
    {
        if (Owner == null) return;
        Rectangle bounds = Owner.Bounds, screen = Screen.FromControl(Owner).WorkingArea;
        int right = bounds.Right + 8, left = bounds.Left - Width - 8;
        int x = right + Width <= screen.Right ? right : left >= screen.Left ? left : bounds.Right - Width - 15;
        Location = new Point(Math.Min(screen.Right - Width, Math.Max(screen.Left, x)),
            Math.Min(screen.Bottom - Height, Math.Max(screen.Top, bounds.Top + 48)));
    }

    private void Configure()
    {
        if (filter.HasValue) { ConfigureFilter(filter.Value); return; }
        switch (kind)
        {
            case ColorAdjustment.BrightnessContrast:
                Value("Brightness", 0, -100, 100); Value("Contrast", 0, -100, 100); break;
            case ColorAdjustment.HueSaturationLightness:
                Value("Hue (degrees)", 0, -180, 180); Value("Saturation", 0, -100, 100); Value("Lightness", 0, -100, 100); break;
            case ColorAdjustment.ExposureGamma:
                Value("Exposure (EV)", 0, -5, 5, 2); Value("Gamma", 1, .10M, 4, 2); break;
            case ColorAdjustment.ColorBalance:
                Value("Cyan / Red", 0, -100, 100); Value("Magenta / Green", 0, -100, 100); Value("Yellow / Blue", 0, -100, 100); break;
            case ColorAdjustment.Temperature:
                Value("Cool / Warm", 0, -100, 100); break;
            case ColorAdjustment.Levels:
                AddChannel();
                Value("Input black", 0, 0, 254); Value("Input white", 255, 1, 255);
                Value("Midtone gamma", 1, .10M, 4, 2);
                Value("Output black", 0, 0, 255); Value("Output white", 255, 0, 255);
                break;
            case ColorAdjustment.Curves:
                AddChannel();
                editor = new CurveEditor();
                editor.LoadCurve(curves[0]);
                editor.CurveChanged += delegate { curves[channel.SelectedIndex] = editor.Points; QueuePreview(); };
                AddRow(new Label { Text = "Click to add or drag a point. Right-click a point to remove it.", AutoSize = true }, null);
                AddRow(editor, null);
                break;
            default:
                Value("Amount (%)", 100, 0, 100, 0, 0);
                break;
        }
    }

    private void ConfigureFilter(RasterFilter operation)
    {
        switch (operation)
        {
            case RasterFilter.GaussianBlur:
                Value("Radius (px)", 5, 0, RasterFilters.Halo(operation), 0, 0);
                break;
            case RasterFilter.MotionBlur:
                Value("Distance (px)", 14, 0, 200, 0, 0);
                Value("Direction (degrees)", 0, -180, 180);
                break;
            case RasterFilter.Sharpen:
                Value("Amount (%)", 100, 0, 300, 0, 0);
                Value("Radius (px)", 3, 1, RasterFilters.Halo(operation));
                Value("Threshold", 2, 0, 100);
                break;
            case RasterFilter.NoiseReduction:
                Value("Strength (%)", 60, 0, 100, 0, 0);
                Value("Radius (px)", 2, 1, RasterFilters.Halo(operation));
                Value("Color similarity", 24, 1, 100);
                break;
            case RasterFilter.Pixelation:
                Value("Block size (px)", 8, 1, RasterFilters.Halo(operation) + 1, 0, 1);
                break;
        }
    }

    private static Point[] IdentityCurve() { return new[] { Point.Empty, new Point(255, 255) }; }
    private void AddChannel()
    {
        channel.Items.AddRange(new[] { "RGB", "Red", "Green", "Blue" });
        channel.SelectedIndex = 0;
        channel.Dock = DockStyle.Fill;
        channel.SelectedIndexChanged += delegate
        {
            if (editor != null) editor.LoadCurve(curves[channel.SelectedIndex]);
            QueuePreview();
        };
        AddRow(new Label { Text = "Channel", AutoSize = true, Anchor = AnchorStyles.Left }, channel);
    }

    private void Value(string label, decimal initial, decimal min, decimal max, int decimals = 0, decimal? reset = null)
    {
        var input = new AdjustmentValue(initial, min, max, decimals, reset ?? initial);
        parameters.Add(input);
        input.Changed += delegate { QueuePreview(); };
        AddRow(new Label { Text = label, AutoSize = true, Anchor = AnchorStyles.Left }, input);
    }

    private void AddRow(Control first, Control second)
    {
        int row = panel.RowCount++;
        panel.Controls.Add(first, 0, row);
        if (second != null) panel.Controls.Add(second, 1, row);
        else panel.SetColumnSpan(first, 2);
    }

    private ColorSettings Snapshot()
    {
        var settings = new ColorSettings { Kind = kind, Numbers = new double[parameters.Count], Channel = channel.SelectedIndex, Curves = new Point[curves.Length][] };
        for (int i = 0; i < parameters.Count; i++) settings.Numbers[i] = (double)parameters[i].Current;
        for (int i = 0; i < curves.Length; i++) settings.Curves[i] = curves[i];
        return settings;
    }

    private void ResetPreview()
    {
        resetting = true;
        try
        {
            foreach (AdjustmentValue input in parameters) input.ResetValue();
            for (int i = 0; i < curves.Length; i++) curves[i] = IdentityCurve();
            if (editor != null) editor.LoadCurve(curves[channel.SelectedIndex]);
        }
        finally { resetting = false; }
        QueuePreview();
    }

    private void QueuePreview()
    {
        if (closed || resetting) return;
        timer.Stop();
        if (pending != null) { pending.Cancel(); pending = null; }
        ColorSettings settings = Snapshot();
        bool neutral = filter.HasValue ? RasterFilters.IsNeutral(filter.Value, settings.Numbers) : settings.IsNeutral;
        if (neutral)
        {
            Publish(null);
            feedback.Text = "";
            apply.Enabled = ready = true;
            return;
        }
        apply.Enabled = ready = false;
        if (kind == ColorAdjustment.Levels &&
            (settings.Numbers[0] >= settings.Numbers[1] || settings.Numbers[3] > settings.Numbers[4]))
        {
            Publish(null);
            feedback.Text = "Set input black below white and output black at or below white.";
            return;
        }
        feedback.Text = "Updating preview...";
        timer.Start();
    }

    private async void RenderPreview()
    {
        if (closed) return;
        var job = new System.Threading.CancellationTokenSource();
        pending = job;
        ColorSettings settings = Snapshot();
        Bitmap bitmap = null;
        try
        {
            bitmap = await System.Threading.Tasks.Task.Run(() => MakePreview(settings, job.Token), job.Token);
            if (closed || pending != job) return;
            Publish(bitmap);
            bitmap = null;
            feedback.Text = "";
            ready = apply.Enabled = true;
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            if (!closed && pending == job)
            {
                Publish(null);
                feedback.Text = "Preview failed: " + error.Message;
            }
        }
        finally
        {
            if (bitmap != null) bitmap.Dispose();
            if (pending == job) pending = null;
            job.Dispose();
        }
    }

    private Bitmap MakePreview(ColorSettings settings, System.Threading.CancellationToken token)
    {
        int[] pixels = filter.HasValue ? RasterFilters.Compute(filter.Value, settings.Numbers, source, sourceArea, area, selection, token) :
            ColorAdjustments.Compute(source, area, selection, settings, token);
        if (pixels == null) return null;
        token.ThrowIfCancellationRequested();
        var bitmap = new Bitmap(area.Width, area.Height, PixelFormat.Format32bppArgb);
        try { SelectionPixels.Write(bitmap, new Rectangle(Point.Empty, bitmap.Size), pixels); return bitmap; }
        catch { bitmap.Dispose(); throw; }
    }

    private void Publish(Bitmap bitmap)
    {
        present(previewEnabled.Checked ? bitmap : null);
        if (result != null) result.Dispose();
        result = bitmap;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            if (!closed) present(null);
            closed = true;
            if (pending != null) pending.Cancel();
            timer.Dispose();
            if (result != null) result.Dispose();
        }
        base.Dispose(disposing);
    }
}

internal sealed class AdjustmentValue : FlowLayoutPanel
{
    private readonly TrackBar slider;
    private readonly StoneNumericUpDown number;
    private readonly decimal resetValue, multiplier;
    private bool updating;
    internal event Action Changed;
    internal decimal Current { get { return number.Value; } }

    internal AdjustmentValue(decimal initial, decimal min, decimal max, int decimals, decimal reset)
    {
        AutoSize = true; WrapContents = false; Dock = DockStyle.Fill; Margin = new Padding(0);
        multiplier = decimals == 0 ? 1 : 100;
        resetValue = reset;
        slider = new TrackBar
        {
            Minimum = (int)(min * multiplier), Maximum = (int)(max * multiplier), Value = (int)(initial * multiplier),
            TickStyle = TickStyle.None, Width = 152, Height = 26, AutoSize = false, Margin = new Padding(0)
        };
        number = new StoneNumericUpDown
        {
            Minimum = min, Maximum = max, Value = initial, DecimalPlaces = decimals, Width = 70,
            Increment = decimals == 0 ? 1 : .05M
        };
        Controls.Add(slider); Controls.Add(number);
        slider.ValueChanged += delegate { if (!updating) number.Value = slider.Value / multiplier; };
        number.ValueChanged += delegate
        {
            updating = true;
            try { slider.Value = (int)(number.Value * multiplier); }
            finally { updating = false; }
            if (Changed != null) Changed();
        };
    }

    internal void ResetValue() { number.Value = resetValue; }
}
internal enum ColorAdjustment
{
    BrightnessContrast, HueSaturationLightness, ExposureGamma, ColorBalance, Temperature,
    Levels, Curves, Grayscale, Sepia, Invert, Automatic
}

internal sealed class ColorSettings
{
    internal ColorAdjustment Kind;
    internal double[] Numbers;
    internal int Channel;
    internal Point[][] Curves;

    internal bool IsNeutral
    {
        get
        {
            if (Kind == ColorAdjustment.Curves)
            {
                foreach (Point[] curve in Curves)
                    foreach (Point p in curve) if (p.X != p.Y) return false;
                return true;
            }
            if (Kind == ColorAdjustment.Levels)
                return Numbers[0] == 0 && Numbers[1] == 255 && Numbers[2] == 1 && Numbers[3] == 0 && Numbers[4] == 255;
            for (int i = 0; i < Numbers.Length; i++)
                if (Numbers[i] != (Kind == ColorAdjustment.ExposureGamma && i == 1 ? 1 : 0)) return false;
            return true;
        }
    }
}

internal static class ColorAdjustments
{
    internal static int[] Compute(int[] original, Rectangle area, PixelSelection selection, ColorSettings settings,
        System.Threading.CancellationToken cancellation)
    {
        if (settings.IsNeutral) return null;
        int[][] tables = Tables(original, area, selection, settings, cancellation);
        var adjusted = new int[original.Length];
        double[] n = settings.Numbers;
        int changed = 0;
        var options = PixelWork.Options(area.Width, area.Height, cancellation);
        System.Threading.Tasks.Parallel.For(0, area.Height, options, y =>
        {
            bool rowChanged = false;
            int start = y * area.Width, mask = selection == null ? 0 : (area.Top + y) * selection.Width + area.Left;
            for (int x = 0; x < area.Width; x++)
            {
                int i = start + x, pixel = original[i], coverage = selection == null ? 255 : selection.Coverage[mask + x];
                if (coverage == 0 || (uint)pixel >> 24 == 0) { adjusted[i] = pixel; continue; }
                int red = (pixel >> 16) & 255, green = (pixel >> 8) & 255, blue = pixel & 255;
                int r, g, b;
                if (tables != null)
                {
                    r = tables[0][red]; g = tables[1][green]; b = tables[2][blue];
                }
                else
                {
                    switch (settings.Kind)
                    {
                        case ColorAdjustment.HueSaturationLightness:
                            ShiftHsl(red, green, blue, n, out r, out g, out b);
                            break;
                        case ColorAdjustment.Grayscale:
                            r = g = b = Byte(.2126 * red + .7152 * green + .0722 * blue);
                            break;
                        default:
                            r = Byte(.393 * red + .769 * green + .189 * blue);
                            g = Byte(.349 * red + .686 * green + .168 * blue);
                            b = Byte(.272 * red + .534 * green + .131 * blue);
                            break;
                    }
                    if (settings.Kind != ColorAdjustment.HueSaturationLightness)
                        coverage = (int)Math.Round(coverage * n[0] / 100);
                }
                int result = (pixel & unchecked((int)0xFF000000)) |
                    (Blend(red, r, coverage) << 16) | (Blend(green, g, coverage) << 8) | Blend(blue, b, coverage);
                adjusted[i] = result;
                rowChanged |= pixel != result;
            }
            if (rowChanged) System.Threading.Interlocked.Exchange(ref changed, 1);
        });
        return changed == 0 ? null : adjusted;
    }

    private static int Blend(int src, int dst, int coverage) { return (src * (255 - coverage) + dst * coverage + 127) / 255; }
    private static int Byte(double value) { return (int)Math.Round(Math.Min(255, Math.Max(0, value))); }
    private static double Unit(double value) { return Math.Min(1, Math.Max(0, value)); }

    private static int[][] Tables(int[] original, Rectangle area, PixelSelection selection, ColorSettings settings,
        System.Threading.CancellationToken cancellation)
    {
        double[] n = settings.Numbers;
        switch (settings.Kind)
        {
            case ColorAdjustment.HueSaturationLightness:
            case ColorAdjustment.Grayscale:
            case ColorAdjustment.Sepia:
                return null;
            case ColorAdjustment.Automatic:
                return AutoTables(original, area, selection, n[0], cancellation);
            case ColorAdjustment.Curves:
                int[] rgb = CurveTable(settings.Curves[0]);
                var channels = new int[3][];
                for (int c = 0; c < 3; c++)
                {
                    int[] curve = CurveTable(settings.Curves[c + 1]);
                    channels[c] = Table(v => curve[rgb[v]]);
                }
                return channels;
            case ColorAdjustment.Levels:
                if (n[0] >= n[1] || n[3] > n[4]) throw new ArgumentException("Set black below white in Levels.");
                int[] level = Table(v => n[3] + (n[4] - n[3]) * Math.Pow(Unit((v - n[0]) / (n[1] - n[0])), 1 / n[2]));
                int[] identity = Table(v => v);
                return new[] { settings.Channel == 0 || settings.Channel == 1 ? level : identity,
                    settings.Channel == 0 || settings.Channel == 2 ? level : identity,
                    settings.Channel == 0 || settings.Channel == 3 ? level : identity };
            case ColorAdjustment.BrightnessContrast:
                double slope = n[1] < 0 ? (100 + n[1]) / 100 : Math.Pow(2, n[1] / 50);
                return Shared(v => (v - 127.5) * slope + 127.5 + n[0] * 2.55);
            case ColorAdjustment.ExposureGamma:
                double gain = Math.Pow(2, n[0]);
                return Shared(v => 255 * Math.Pow(EncodeSrgb(Unit(DecodeSrgb(v / 255.0) * gain)), 1 / n[1]));
            case ColorAdjustment.ColorBalance:
                return new[] { Table(v => v + n[0] * 1.28), Table(v => v + n[1] * 1.28), Table(v => v + n[2] * 1.28) };
            case ColorAdjustment.Temperature:
                return new[] { Table(v => v + n[0] * .64), Table(v => v + n[0] * .12), Table(v => v - n[0] * .76) };
            default:
                return Shared(v => v + (255 - 2 * v) * n[0] / 100);
        }
    }

    private static double DecodeSrgb(double x) { return x <= .04045 ? x / 12.92 : Math.Pow((x + .055) / 1.055, 2.4); }
    private static double EncodeSrgb(double x) { return x <= .0031308 ? x * 12.92 : 1.055 * Math.Pow(x, 1 / 2.4) - .055; }

    private static int[] Table(Func<int, double> evaluate)
    {
        var table = new int[256];
        for (int i = 0; i < table.Length; i++) table[i] = Byte(evaluate(i));
        return table;
    }

    private static int[][] Shared(Func<int, double> evaluate)
    {
        int[] table = Table(evaluate);
        return new[] { table, table, table };
    }

    private static int[][] AutoTables(int[] original, Rectangle area, PixelSelection selection, double amount,
        System.Threading.CancellationToken cancellation)
    {
        var histogram = new[] { new long[256], new long[256], new long[256] };
        long weight = 0;
        PixelWork.Blocks(area.Width, area.Height, (start, end) =>
        {
            var local = new long[3 * 256];
            long total = 0;
            for (int y = start; y < end; y++)
            {
                cancellation.ThrowIfCancellationRequested();
                int mask = selection == null ? 0 : (area.Top + y) * selection.Width + area.Left;
                for (int x = 0; x < area.Width; x++)
                {
                    int p = original[y * area.Width + x];
                    int alpha = (int)((uint)p >> 24) * (selection == null ? 255 : selection.Coverage[mask + x]);
                    if (alpha == 0) continue;
                    local[(p >> 16) & 255] += alpha; local[256 + ((p >> 8) & 255)] += alpha; local[512 + (p & 255)] += alpha;
                    total += alpha;
                }
            }
            lock (histogram)
            {
                weight += total;
                for (int channel = 0; channel < 3; channel++)
                    for (int i = 0; i < 256; i++) histogram[channel][i] += local[channel * 256 + i];
            }
        }, cancellation);
        var result = new int[3][];
        for (int c = 0; c < 3; c++)
        {
            if (weight == 0) { result[c] = Table(v => v); continue; }
            int low = Percentile(histogram[c], Math.Max(1, weight / 200));
            int high = Percentile(histogram[c], weight - weight / 200);
            result[c] = high - low < 12 ? Table(v => v) :
                Table(v => v + (Byte((v - low) * 255.0 / (high - low)) - v) * amount / 100);
        }
        return result;
    }

    private static int Percentile(long[] histogram, long tally)
    {
        for (int i = 0; i < 256; i++)
        {
            tally -= histogram[i];
            if (tally <= 0) return i;
        }
        return 255;
    }

    internal static int[] CurveTable(Point[] points)
    {
        var slope = new double[points.Length - 1];
        var tangent = new double[points.Length];
        for (int k = 0; k < slope.Length; k++)
            slope[k] = (points[k + 1].Y - points[k].Y) / (double)(points[k + 1].X - points[k].X);
        tangent[0] = slope[0]; tangent[tangent.Length - 1] = slope[slope.Length - 1];
        for (int k = 1; k < tangent.Length - 1; k++)
            tangent[k] = slope[k - 1] * slope[k] <= 0 ? 0 : 2 / (1 / slope[k - 1] + 1 / slope[k]);
        int segment = 0;
        return Table(x =>
        {
            while (segment < slope.Length - 1 && x > points[segment + 1].X) segment++;
            Point a = points[segment], b = points[segment + 1];
            double d = b.X - a.X, t = (x - a.X) / d, t2 = t * t, t3 = t2 * t;
            double y = (2 * t3 - 3 * t2 + 1) * a.Y + (t3 - 2 * t2 + t) * d * tangent[segment] +
                (-2 * t3 + 3 * t2) * b.Y + (t3 - t2) * d * tangent[segment + 1];
            return Math.Min(Math.Max(a.Y, b.Y), Math.Max(Math.Min(a.Y, b.Y), y));
        });
    }

    private static double Adjust(double input, double amount)
    {
        return amount < 0 ? input * (1 + amount / 100) : input + (1 - input) * amount / 100;
    }

    private static void ShiftHsl(int r, int g, int b, double[] options, out int red, out int green, out int blue)
    {
        double min = Math.Min(r, Math.Min(g, b)) / 255.0, max = Math.Max(r, Math.Max(g, b)) / 255.0;
        double l = (min + max) / 2, delta = max - min;
        double saturation = delta == 0 ? 0 : delta / (1 - Math.Abs(2 * l - 1));
        double h = delta == 0 ? 0 : Color.FromArgb(r, g, b).GetHue();
        h = (h + options[0] + 360) % 360;
        saturation = delta == 0 ? 0 : Adjust(saturation, options[1]);
        l = Adjust(l, options[2]);
        double c = (1 - Math.Abs(2 * l - 1)) * saturation;
        double x = c * (1 - Math.Abs(h / 60 % 2 - 1)), m = l - c / 2;
        red = Byte(255 * (m + (h < 60 || h >= 300 ? c : h < 120 || h >= 240 ? x : 0)));
        green = Byte(255 * (m + (h >= 60 && h < 180 ? c : h < 60 || (h >= 180 && h < 240) ? x : 0)));
        blue = Byte(255 * (m + (h >= 180 && h < 300 ? c : (h >= 120 && h < 180) || h >= 300 ? x : 0)));
    }
}
internal sealed class CurveEditor : Control
{
    private readonly System.Collections.Generic.List<Point> points = new System.Collections.Generic.List<Point>();
    private int active = -1;
    internal event Action CurveChanged;
    internal Point[] Points { get { return points.ToArray(); } }

    internal CurveEditor()
    {
        Size = new Size(385, 230);
        Dock = DockStyle.Fill;
        MinimumSize = Size;
        BackColor = Color.FromArgb(32, 34, 37);
        DoubleBuffered = true;
        ResizeRedraw = true;
        TabStop = false;
    }

    internal void LoadCurve(Point[] curve)
    {
        active = -1;
        points.Clear();
        points.AddRange(curve);
        Invalidate();
    }

    private Rectangle Graph
    {
        get
        {
            int x = EditorUiLayout.Pixels(this, 11), y = EditorUiLayout.Pixels(this, 10);
            return new Rectangle(x, y, Math.Max(1, Width - 2 * x), Math.Max(1, Height - 2 * y));
        }
    }

    private PointF ScreenPoint(Point point)
    {
        Rectangle r = Graph;
        return new PointF(r.Left + point.X * r.Width / 255f, r.Bottom - point.Y * r.Height / 255f);
    }

    private Point ValueAt(Point p)
    {
        Rectangle graph = Graph;
        return new Point(Clamp((int)Math.Round((p.X - graph.Left) * 255.0 / graph.Width), 0, 255),
            Clamp((int)Math.Round((graph.Bottom - p.Y) * 255.0 / graph.Height), 0, 255));
    }

    private static int Clamp(int x, int min, int max) { return Math.Min(max, Math.Max(min, x)); }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        Rectangle graph = Graph;
        using (var grid = new Pen(Color.FromArgb(83, 87, 94)))
        using (var diagonal = new Pen(Color.FromArgb(127, 131, 138)) { DashStyle = DashStyle.Dash })
        {
            e.Graphics.DrawRectangle(grid, graph);
            for (int i = 1; i < 4; i++)
            {
                float x = graph.Left + i * graph.Width / 4f, y = graph.Top + i * graph.Height / 4f;
                e.Graphics.DrawLine(grid, x, graph.Top, x, graph.Bottom);
                e.Graphics.DrawLine(grid, graph.Left, y, graph.Right, y);
            }
            e.Graphics.DrawLine(diagonal, graph.Left, graph.Bottom, graph.Right, graph.Top);
        }
        if (points.Count < 2) return;
        int[] curve = ColorAdjustments.CurveTable(Points);
        var plot = new PointF[256];
        for (int i = 0; i < plot.Length; i++) plot[i] = ScreenPoint(new Point(i, curve[i]));
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        using (var pen = new Pen(Color.White, 1.5f * EditorUiLayout.ScaleOf(this))) e.Graphics.DrawLines(pen, plot);
        int dot = EditorUiLayout.Pixels(this, 4);
        for (int i = 0; i < points.Count; i++)
        {
            PointF p = ScreenPoint(points[i]);
            e.Graphics.FillEllipse(i == active ? Brushes.LightSkyBlue : Brushes.White, p.X - dot, p.Y - dot, 2 * dot, 2 * dot);
        }
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        int hit = HitPoint(e.Location);
        if (e.Button == MouseButtons.Right)
        {
            if (hit > 0 && hit < points.Count - 1) { points.RemoveAt(hit); Changed(); }
            return;
        }
        if (e.Button != MouseButtons.Left || points.Count < 2) return;
        if (hit < 0 && Graph.Contains(e.Location))
        {
            Point p = ValueAt(e.Location);
            if (p.X == 0 || p.X == 255) return;
            hit = points.FindIndex(point => point.X >= p.X);
            if (points[hit].X != p.X) points.Insert(hit, p);
            else points[hit] = p;
            Changed();
        }
        if (hit < 0) return;
        active = hit;
        Capture = true;
        Invalidate();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (active < 0) return;
        Point p = ValueAt(e.Location);
        p.X = active == 0 ? 0 : active == points.Count - 1 ? 255 :
            Clamp(p.X, points[active - 1].X + 1, points[active + 1].X - 1);
        if (p == points[active]) return;
        points[active] = p;
        Changed();
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button == MouseButtons.Left && active >= 0) Capture = false;
    }

    protected override void OnMouseCaptureChanged(EventArgs e)
    {
        base.OnMouseCaptureChanged(e);
        if (!Capture) { active = -1; Invalidate(); }
    }

    private int HitPoint(Point p)
    {
        int reach = EditorUiLayout.Pixels(this, 7);
        for (int i = 0; i < points.Count; i++)
        {
            PointF screen = ScreenPoint(points[i]);
            if (Math.Abs(screen.X - p.X) <= reach && Math.Abs(screen.Y - p.Y) <= reach) return i;
        }
        return -1;
    }

    private void Changed()
    {
        Invalidate();
        if (CurveChanged != null) CurveChanged();
    }
}

internal enum RasterFilter { GaussianBlur, MotionBlur, Sharpen, NoiseReduction, Pixelation }

internal static class RasterFilters
{
    internal static int Halo(RasterFilter filter)
    {
        switch (filter)
        {
            case RasterFilter.GaussianBlur: return 30;
            case RasterFilter.MotionBlur: return 101;
            case RasterFilter.Sharpen: return 20;
            case RasterFilter.NoiseReduction: return 8;
            default: return 127;
        }
    }

    internal static bool IsNeutral(RasterFilter filter, double[] values)
    {
        return filter == RasterFilter.Pixelation ? values[0] <= 1 : values[0] == 0;
    }

    internal static int[] Compute(RasterFilter filter, double[] values, int[] pixels, Rectangle source,
        Rectangle target, PixelSelection selection, System.Threading.CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (IsNeutral(filter, values)) return null;
        var job = new FilterJob(pixels, source, target, selection, cancellation);
        switch (filter)
        {
            case RasterFilter.GaussianBlur: job.Gaussian((int)values[0], 0, 0); break;
            case RasterFilter.MotionBlur: job.Motion(values[0], values[1]); break;
            case RasterFilter.Sharpen: job.Gaussian((int)values[1], values[0] / 100, values[2]); break;
            case RasterFilter.NoiseReduction: job.ReduceNoise((int)values[1], values[0] / 100, values[2]); break;
            case RasterFilter.Pixelation: job.Pixelate((int)values[0]); break;
        }
        return job.Result;
    }

    private struct Sample
    {
        private float alpha, red, green, blue;

        internal void Add(int pixel, float weight)
        {
            float a = ((uint)pixel >> 24) * weight;
            alpha += a;
            red += ((pixel >> 16) & 255) * a;
            green += ((pixel >> 8) & 255) * a;
            blue += (pixel & 255) * a;
        }

        internal void Add(Sample p, float weight)
        {
            alpha += p.alpha * weight; red += p.red * weight;
            green += p.green * weight; blue += p.blue * weight;
        }

        internal int Pixel(float divisor = 1)
        {
            if (alpha < .5f * divisor) return 0;
            return Pack(Byte(alpha / divisor), Byte(red / alpha), Byte(green / alpha), Byte(blue / alpha));
        }
    }

    private static int Byte(double value) { return (int)Math.Round(Math.Min(255, Math.Max(0, value))); }
    private static int Pack(int a, int r, int g, int b) { return (a << 24) | (r << 16) | (g << 8) | b; }

    private sealed class FilterJob
    {
        private readonly int[] input, output;
        private readonly Rectangle source, target;
        private readonly PixelSelection selection;
        private readonly System.Threading.CancellationToken cancellation;
        private readonly System.Threading.Tasks.ParallelOptions parallel;
        private int changed;

        internal FilterJob(int[] pixels, Rectangle sourceArea, Rectangle targetArea, PixelSelection mask,
            System.Threading.CancellationToken token)
        {
            input = pixels; source = sourceArea; target = targetArea; selection = mask; cancellation = token;
            output = new int[checked(target.Width * target.Height)];
            parallel = PixelWork.Options(target.Width, target.Height, token, 4096);
        }

        internal int[] Result { get { return changed == 0 ? null : output; } }

        private int Read(int x, int y)
        {
            x = Math.Max(source.Left, Math.Min(source.Right - 1, x));
            y = Math.Max(source.Top, Math.Min(source.Bottom - 1, y));
            return input[(y - source.Top) * source.Width + x - source.Left];
        }

        private int Coverage(int x, int y) { return selection == null ? 255 : selection.Coverage[y * selection.Width + x]; }

        private void Output(int x, int y, int original, int filtered, int coverage)
        {
            if (coverage == 0) filtered = original;
            else if (coverage < 255 && original != filtered)
            {
                var blended = new Sample();
                blended.Add(original, 1 - coverage / 255f); blended.Add(filtered, coverage / 255f);
                filtered = blended.Pixel();
            }
            output[(y - target.Top) * target.Width + x - target.Left] = filtered;
            if (original != filtered && changed == 0) System.Threading.Interlocked.Exchange(ref changed, 1);
        }

        internal void Gaussian(int radius, double amount, double threshold)
        {
            float[] weights = GaussianWeights(radius);
            // Bound intermediate memory by processing horizontal and vertical passes in row blocks.
            int rows = Math.Max(1, Math.Min(64, 100000 / target.Width));
            int tiles = (target.Height + rows - 1) / rows;
            var blurOptions = PixelWork.Options(target.Width, target.Height, cancellation, 4096,
                (long)(rows + 2 * radius) * target.Width * 4 * sizeof(float));
            System.Threading.Tasks.Parallel.For(0, tiles, blurOptions, tile =>
            {
                int first = target.Top + tile * rows, last = Math.Min(target.Bottom, first + rows);
                int start = first - radius, end = last + radius;
                var horizontal = new Sample[checked((end - start) * target.Width)];
                for (int y = start; y < end; y++)
                {
                    cancellation.ThrowIfCancellationRequested();
                    for (int x = target.Left; x < target.Right; x++)
                    {
                        var sum = new Sample();
                        for (int k = -radius; k <= radius; k++) sum.Add(Read(x + k, y), weights[k + radius]);
                        horizontal[(y - start) * target.Width + x - target.Left] = sum;
                    }
                }
                for (int y = first; y < last; y++)
                {
                    cancellation.ThrowIfCancellationRequested();
                    for (int x = target.Left; x < target.Right; x++)
                    {
                        int original = Read(x, y), coverage = Coverage(x, y);
                        if (coverage == 0) { Output(x, y, original, original, 0); continue; }
                        var sum = new Sample();
                        for (int k = -radius; k <= radius; k++)
                            sum.Add(horizontal[(y + k - start) * target.Width + x - target.Left], weights[k + radius]);
                        int blurred = sum.Pixel();
                        Output(x, y, original, amount == 0 ? blurred : Sharpen(original, blurred, amount, threshold), coverage);
                    }
                }
            });
        }

        private static float[] GaussianWeights(int radius)
        {
            var weights = new float[radius * 2 + 1];
            double sigma = Math.Max(.5, radius / 2.5), sum = 0;
            for (int i = -radius; i <= radius; i++)
            {
                float weight = (float)Math.Exp(-i * i / (2 * sigma * sigma));
                weights[i + radius] = weight; sum += weight;
            }
            for (int i = 0; i < weights.Length; i++) weights[i] /= (float)sum;
            return weights;
        }

        private static int Sharpen(int original, int blurred, double amount, double threshold)
        {
            int alpha = (int)((uint)original >> 24);
            if (alpha == 0) return original;
            int rgb = 0;
            for (int shift = 0; shift <= 16; shift += 8)
            {
                int channel = (original >> shift) & 255, difference = channel - ((blurred >> shift) & 255);
                rgb |= (Math.Abs(difference) < threshold ? channel : Byte(channel + difference * amount)) << shift;
            }
            return (alpha << 24) | rgb;
        }

        internal void Motion(double distance, double degrees)
        {
            int radius = Math.Max(1, (int)Math.Ceiling(distance / 2));
            int taps = 2 * radius + 1;
            var offsets = new PointF[taps];
            double angle = degrees * Math.PI / 180;
            for (int n = -radius; n <= radius; n++)
            {
                double offset = n * distance / (2 * radius);
                offsets[n + radius] = new PointF((float)(Math.Cos(angle) * offset), (float)(Math.Sin(angle) * offset));
            }
            System.Threading.Tasks.Parallel.For(target.Top, target.Bottom, parallel, y =>
            {
                for (int x = target.Left; x < target.Right; x++)
                {
                    if ((x & 127) == 0) cancellation.ThrowIfCancellationRequested();
                    int original = Read(x, y), coverage = Coverage(x, y);
                    if (coverage == 0) { Output(x, y, original, original, 0); continue; }
                    var sum = new Sample();
                    foreach (PointF p in offsets)
                    {
                        float sx = x + p.X, sy = y + p.Y;
                        int ix = (int)Math.Floor(sx), iy = (int)Math.Floor(sy);
                        float fx = sx - ix, fy = sy - iy;
                        sum.Add(Read(ix, iy), (1 - fx) * (1 - fy));
                        if (fx != 0) sum.Add(Read(ix + 1, iy), fx * (1 - fy));
                        if (fy != 0) sum.Add(Read(ix, iy + 1), (1 - fx) * fy);
                        if (fx != 0 && fy != 0) sum.Add(Read(ix + 1, iy + 1), fx * fy);
                    }
                    Output(x, y, original, sum.Pixel(taps), coverage);
                }
            });
        }

        internal void ReduceNoise(int radius, double strength, double similarity)
        {
            var weights = new float[256];
            double sigma = Math.Max(1, similarity);
            for (int i = 0; i < weights.Length; i++) weights[i] = (float)Math.Exp(-i * i / (2 * sigma * sigma));
            int width = radius * 2 + 1;
            double scale = Math.Max(1, radius * radius);
            var spatial = new float[width * width];
            for (int y = -radius; y <= radius; y++)
                for (int x = -radius; x <= radius; x++)
                    spatial[(y + radius) * width + x + radius] = (float)Math.Exp(-(x * x + y * y) / scale);

            System.Threading.Tasks.Parallel.For(target.Top, target.Bottom, parallel, y =>
            {
                for (int x = target.Left; x < target.Right; x++)
                {
                    if ((x & 127) == 0) cancellation.ThrowIfCancellationRequested();
                    int original = Read(x, y), coverage = Coverage(x, y), alpha = (int)((uint)original >> 24);
                    if (coverage == 0 || alpha == 0) { Output(x, y, original, original, coverage); continue; }
                    int r = (original >> 16) & 255, g = (original >> 8) & 255, b = original & 255;
                    var sum = new Sample();
                    for (int dy = -radius; dy <= radius; dy++)
                        for (int dx = -radius; dx <= radius; dx++)
                        {
                            int sample = Read(x + dx, y + dy);
                            int dr = Math.Abs(((sample >> 16) & 255) - r), dg = Math.Abs(((sample >> 8) & 255) - g);
                            int db = Math.Abs((sample & 255) - b);
                            int difference = Math.Max(dr, Math.Max(dg, db));
                            sum.Add(sample, weights[difference] * spatial[(dy + radius) * width + dx + radius]);
                        }
                    int mean = sum.Pixel();
                    int filtered = Pack(alpha, Byte(r + (((mean >> 16) & 255) - r) * strength),
                        Byte(g + (((mean >> 8) & 255) - g) * strength), Byte(b + ((mean & 255) - b) * strength));
                    Output(x, y, original, filtered, coverage);
                }
            });
        }

        internal void Pixelate(int size)
        {
            int left = target.Left / size, right = (target.Right - 1) / size;
            int top = target.Top / size, bottom = (target.Bottom - 1) / size;
            System.Threading.Tasks.Parallel.For(top, bottom + 1, parallel, row =>
            {
                for (int col = left; col <= right; col++)
                {
                    cancellation.ThrowIfCancellationRequested();
                    int x0 = col * size, y0 = row * size;
                    int x1 = Math.Min(source.Right, x0 + size), y1 = Math.Min(source.Bottom, y0 + size);
                    var sum = new Sample();
                    for (int y = y0; y < y1; y++)
                        for (int x = x0; x < x1; x++) sum.Add(Read(x, y), 1);
                    int mean = sum.Pixel((x1 - x0) * (y1 - y0));
                    for (int y = Math.Max(y0, target.Top); y < Math.Min(y1, target.Bottom); y++)
                        for (int x = Math.Max(x0, target.Left); x < Math.Min(x1, target.Right); x++)
                            Output(x, y, Read(x, y), mean, Coverage(x, y));
                }
            });
        }
    }
}

internal sealed class SpotHealingStroke
{
    internal readonly Rectangle Area;
    internal readonly int[] Pixels;
    private readonly Rectangle brushArea;
    private readonly PointF[] points;
    private readonly PixelSelection selection;
    private readonly int size, hardness, strength;
    private const int NeighborhoodRadius = 3;

    private SpotHealingStroke(Bitmap image, PixelSelection selection, PointF[] points, Rectangle brushArea,
        int size, int hardness, int strength)
    {
        Area = Rectangle.Intersect(Rectangle.Inflate(brushArea, NeighborhoodRadius, NeighborhoodRadius),
            new Rectangle(Point.Empty, image.Size));
        Pixels = SelectionPixels.Read(image, Area);
        this.brushArea = brushArea;
        this.selection = selection;
        this.points = points;
        this.size = size;
        this.hardness = hardness;
        this.strength = strength;
    }

    internal static SpotHealingStroke Capture(Bitmap image, PixelSelection selection, PointF[] points,
        int size, int hardness, int strength)
    {
        if (points.Length == 0 || strength <= 0) return null;
        Rectangle bounds = DrawingPixels.StrokeBounds(image, selection, points, (size + 1) / 2 + 1);
        return bounds.Width <= 0 || bounds.Height <= 0 ? null
            : new SpotHealingStroke(image, selection, points, bounds, size, hardness, strength);
    }

    internal bool Blend(System.Threading.CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        byte[] brush = DrawingPixels.BrushCoverage(brushArea, points, size, hardness, cancellation: token);
        var mask = new byte[Pixels.Length];
        // Zero marks known pixels, -1 marks pixels to fill, and positive values mark successive inward fronts.
        var distance = new int[Pixels.Length];
        for (int y = brushArea.Top; y < brushArea.Bottom; y++)
        {
            token.ThrowIfCancellationRequested();
            for (int x = brushArea.Left; x < brushArea.Right; x++)
            {
                int i = (y - Area.Top) * Area.Width + x - Area.Left;
                if ((uint)Pixels[i] >> 24 == 0) continue;
                int coverage = brush[(y - brushArea.Top) * brushArea.Width + x - brushArea.Left];
                int selected = selection == null ? 255 : selection.Coverage[y * selection.Width + x];
                mask[i] = (byte)((coverage * selected * strength + 12750) / 25500);
                if (mask[i] != 0) distance[i] = -1;
            }
        }

        var front = new Queue<int>();
        for (int i = 0; i < distance.Length; i++)
        {
            if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
            if (distance[i] != 0 || (uint)Pixels[i] >> 24 == 0) continue;
            EnqueueNeighbors(i, 1, distance, front);
        }

        var filled = new int[Pixels.Length];
        int processed = 0;
        while (front.Count != 0)
        {
            if ((processed++ & 2047) == 0) token.ThrowIfCancellationRequested();
            int pixel = front.Dequeue();
            filled[pixel] = Fill(pixel, distance, filled);
            if (filled[pixel] != 0) EnqueueNeighbors(pixel, distance[pixel] + 1, distance, front);
        }

        bool changed = false;
        for (int i = 0; i < filled.Length; i++)
        {
            if (filled[i] == 0) continue;
            int original = Pixels[i], result = original & unchecked((int)0xff000000);
            for (int shift = 0; shift <= 16; shift += 8)
            {
                int before = (original >> shift) & 255, after = (filled[i] >> shift) & 255;
                result |= ((before * (255 - mask[i]) + after * mask[i] + 127) / 255) << shift;
            }
            if (result != original) { Pixels[i] = result; changed = true; }
        }
        return changed;
    }

    private void EnqueueNeighbors(int pixel, int next, int[] distance, Queue<int> front)
    {
        int col = pixel % Area.Width;
        if (col > 0) Enqueue(pixel - 1, next, distance, front);
        if (col + 1 < Area.Width) Enqueue(pixel + 1, next, distance, front);
        if (pixel >= Area.Width) Enqueue(pixel - Area.Width, next, distance, front);
        if (pixel + Area.Width < distance.Length) Enqueue(pixel + Area.Width, next, distance, front);
    }

    private static void Enqueue(int pixel, int next, int[] distance, Queue<int> front)
    {
        if (distance[pixel] != -1) return;
        distance[pixel] = next;
        front.Enqueue(pixel);
    }

    private int Fill(int pixel, int[] distance, int[] filled)
    {
        int x = pixel % Area.Width, y = pixel / Area.Width;
        double total = 0, red = 0, green = 0, blue = 0;
        for (int yy = Math.Max(0, y - NeighborhoodRadius); yy <= Math.Min(Area.Height - 1, y + NeighborhoodRadius); yy++)
            for (int xx = Math.Max(0, x - NeighborhoodRadius); xx <= Math.Min(Area.Width - 1, x + NeighborhoodRadius); xx++)
            {
                int dx = xx - x, dy = yy - y, square = dx * dx + dy * dy;
                if (square == 0 || square > NeighborhoodRadius * NeighborhoodRadius) continue;
                int neighbor = yy * Area.Width + xx, level = distance[neighbor];
                if (level < 0 || level >= distance[pixel]) continue;
                int value = level == 0 ? Pixels[neighbor] : filled[neighbor];
                int alpha = (int)((uint)value >> 24);
                if (alpha == 0) continue;
                // Favor nearby boundary samples and avoid order-dependent samples from the same front.
                double weight = alpha / ((double)square * (1 + distance[pixel] - level));
                total += weight;
                red += ((value >> 16) & 255) * weight;
                green += ((value >> 8) & 255) * weight;
                blue += (value & 255) * weight;
            }
        return total == 0 ? 0 : unchecked((int)0xff000000) | ((int)Math.Round(red / total) << 16) |
            ((int)Math.Round(green / total) << 8) | (int)Math.Round(blue / total);
    }
}

internal sealed class HealingStroke
{
    internal readonly Rectangle Area;
    internal readonly int[] Pixels;
    private readonly Rectangle brushArea, sourceArea;
    private readonly int[] source;
    private readonly Point offset;
    private readonly PointF[] points;
    private readonly PixelSelection selection;
    private readonly int size, hardness, strength;

    private HealingStroke(Bitmap image, PixelSelection selection, PointF[] points, Point offset, Rectangle brushArea,
        Rectangle sourceArea, int size, int hardness, int strength)
    {
        Area = Rectangle.Intersect(Rectangle.Inflate(brushArea, 1, 1), new Rectangle(Point.Empty, image.Size));
        Pixels = SelectionPixels.Read(image, Area);
        source = SelectionPixels.Read(image, sourceArea);
        this.brushArea = brushArea;
        this.sourceArea = sourceArea;
        this.selection = selection;
        this.points = points;
        this.offset = offset;
        this.size = size;
        this.hardness = hardness;
        this.strength = strength;
    }

    internal static HealingStroke Capture(Bitmap image, PixelSelection selection, PointF[] points, Point? sample,
        int size, int hardness, int strength)
    {
        if (points.Length == 0 || !sample.HasValue || strength <= 0) return null;
        var offset = new Point(sample.Value.X - (int)Math.Floor(points[0].X), sample.Value.Y - (int)Math.Floor(points[0].Y));
        if (offset == Point.Empty) return null;

        var validSource = new Rectangle(-offset.X, -offset.Y, image.Width, image.Height);
        Rectangle bounds = DrawingPixels.StrokeBounds(image, selection, points, (size + 1) / 2 + 1);
        Rectangle brush = Rectangle.Intersect(bounds, validSource);
        if (brush.Width <= 0 || brush.Height <= 0) return null;
        Rectangle sourceArea = Rectangle.Inflate(brush, 1, 1);
        sourceArea.Offset(offset);
        sourceArea.Intersect(new Rectangle(Point.Empty, image.Size));
        return new HealingStroke(image, selection, points, offset, brush, sourceArea, size, hardness, strength);
    }

    internal bool Blend(System.Threading.CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        byte[] brush = DrawingPixels.BrushCoverage(brushArea, points, size, hardness, cancellation: token);
        var map = new int[Pixels.Length];
        var selected = new List<int>();
        var weights = new List<byte>();
        for (int y = brushArea.Top; y < brushArea.Bottom; y++)
        {
            token.ThrowIfCancellationRequested();
            for (int x = brushArea.Left; x < brushArea.Right; x++)
            {
                int pixel = (y - Area.Top) * Area.Width + x - Area.Left;
                if ((uint)Pixels[pixel] >> 24 == 0) continue;
                int sampleAlpha = (int)((uint)Sample(x, y) >> 24);
                int coverage = brush[(y - brushArea.Top) * brushArea.Width + x - brushArea.Left];
                int selectedCoverage = selection == null ? 255 : selection.Coverage[y * selection.Width + x];
                int weight = (int)((coverage * (long)selectedCoverage * sampleAlpha * strength + 3251250) / 6502500);
                if (weight == 0) continue;
                map[pixel] = selected.Count + 1;
                selected.Add(pixel);
                weights.Add((byte)weight);
            }
        }
        if (selected.Count == 0) return false;

        // Solve for an RGB correction with zero correction outside the stroke.
        // This is the gradient-domain cloning model, with the destination as the boundary.
        // Solve the sparse pixel system directly for the brush mask rather than transforming a full rectangular image.
        var rhs = new float[selected.Count];
        var correction = new float[selected.Count];
        var output = new int[selected.Count];
        var neighbors = new int[checked(selected.Count * 4)];
        var delta = new int[checked(selected.Count * 3)];
        for (int i = 0; i < selected.Count; i++)
        {
            if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
            int pixel = selected[i], row = pixel / Area.Width, col = pixel % Area.Width;
            int x = Area.Left + col, y = Area.Top + row;
            int sample = Sample(x, y);
            SetEdge(i, 0, pixel, col > 0 ? pixel - 1 : -1, sample, Sample(x - 1, y), map, neighbors, delta);
            SetEdge(i, 1, pixel, col + 1 < Area.Width ? pixel + 1 : -1, sample, Sample(x + 1, y), map, neighbors, delta);
            SetEdge(i, 2, pixel, row > 0 ? pixel - Area.Width : -1, sample, Sample(x, y - 1), map, neighbors, delta);
            SetEdge(i, 3, pixel, row + 1 < Area.Height ? pixel + Area.Width : -1, sample, Sample(x, y + 1), map, neighbors, delta);
            output[i] = Pixels[pixel] & unchecked((int)0xff000000);
        }

        int iterations = Math.Min(420, Math.Max(40, size * 2));
        for (int channel = 0; channel < 3; channel++)
        {
            for (int i = 0; i < rhs.Length; i++) rhs[i] = delta[i * 3 + channel];
            Array.Clear(correction, 0, correction.Length);
            Solve(rhs, correction, neighbors, iterations, token);
            int shift = channel * 8;
            for (int i = 0; i < output.Length; i++)
            {
                int original = (Pixels[selected[i]] >> shift) & 255;
                int blended = (int)Math.Round(original + correction[i] * weights[i] / 255.0);
                output[i] |= Math.Max(0, Math.Min(255, blended)) << shift;
            }
        }

        bool changed = false;
        for (int i = 0; i < output.Length; i++)
        {
            int pixel = selected[i];
            if (Pixels[pixel] != output[i]) { Pixels[pixel] = output[i]; changed = true; }
        }
        return changed;
    }

    private int Sample(int x, int y)
    {
        x += offset.X;
        y += offset.Y;
        return sourceArea.Contains(x, y) ? source[(y - sourceArea.Top) * sourceArea.Width + x - sourceArea.Left] : 0;
    }

    private void SetEdge(int index, int direction, int pixel, int neighbor, int sample, int sampleNeighbor,
        int[] map, int[] neighbors, int[] delta)
    {
        neighbors[index * 4 + direction] = neighbor < 0 ? -1 : map[neighbor] - 1;
        if (neighbor < 0 || (uint)sampleNeighbor >> 24 == 0 || (uint)Pixels[neighbor] >> 24 == 0) return;
        for (int channel = 0; channel < 3; channel++)
        {
            int shift = channel * 8;
            int sourceGradient = ((sample >> shift) & 255) - ((sampleNeighbor >> shift) & 255);
            int targetGradient = ((Pixels[pixel] >> shift) & 255) - ((Pixels[neighbor] >> shift) & 255);
            delta[index * 3 + channel] += sourceGradient - targetGradient;
        }
    }

    private static void Solve(float[] residual, float[] solution, int[] neighbors, int limit,
        System.Threading.CancellationToken token)
    {
        var direction = (float[])residual.Clone();
        var applied = new float[residual.Length];
        double norm = 0;
        foreach (float value in residual) norm += (double)value * value;
        double tolerance = Math.Max(1e-8, norm * 1e-10);
        for (int iteration = 0; iteration < limit && norm > tolerance; iteration++)
        {
            token.ThrowIfCancellationRequested();
            double denominator = 0;
            for (int i = 0; i < direction.Length; i++)
            {
                float value = 4 * direction[i];
                for (int edge = 0; edge < 4; edge++)
                {
                    int neighbor = neighbors[i * 4 + edge];
                    if (neighbor >= 0) value -= direction[neighbor];
                }
                applied[i] = value;
                denominator += (double)direction[i] * value;
            }
            if (denominator <= 0) break;

            float step = (float)(norm / denominator);
            double next = 0;
            for (int i = 0; i < residual.Length; i++)
            {
                solution[i] += step * direction[i];
                residual[i] -= step * applied[i];
                next += (double)residual[i] * residual[i];
            }
            float ratio = (float)(next / norm);
            for (int i = 0; i < direction.Length; i++) direction[i] = residual[i] + ratio * direction[i];
            norm = next;
        }
    }
}

internal enum RetouchMode { Clone, Heal, Smudge, Dodge, Burn }

internal static class RetouchPixels
{
    internal static bool Stroke(Bitmap image, PixelSelection selection, PointF[] points, RetouchMode mode,
        Point? sourcePoint, int size, int hardness, int strength)
    {
        RasterEdit stroke = Capture(image, selection, points, mode, sourcePoint, size, hardness, strength);
        if (stroke == null || !stroke.Prepare(CancellationToken.None)) return false;
        SelectionPixels.Write(image, stroke.Area, stroke.Pixels);
        return true;
    }

    internal static RasterEdit Capture(Bitmap image, PixelSelection selection, PointF[] points, RetouchMode mode,
        Point? sourcePoint, int size, int hardness, int strength)
    {
        if (points.Length == 0 || strength == 0) return null;
        if (mode == RetouchMode.Smudge) return CaptureSmudge(image, selection, points, size, hardness, strength);
        if (mode == RetouchMode.Heal)
        {
            var stroke = HealingStroke.Capture(image, selection, points, sourcePoint, size, hardness, strength);
            return stroke == null ? null : new RasterEdit(stroke.Area, stroke.Pixels, stroke.Blend);
        }
        Rectangle area = DrawingPixels.StrokeBounds(image, selection, points, (size + 1) / 2 + 1);
        if (area.Width <= 0 || area.Height <= 0) return null;
        bool sampled = mode == RetouchMode.Clone;
        if (sampled && !sourcePoint.HasValue) return null;

        Point offset = sampled ? new Point(sourcePoint.Value.X - (int)Math.Floor(points[0].X),
            sourcePoint.Value.Y - (int)Math.Floor(points[0].Y)) : Point.Empty;
        var sourceArea = area;
        sourceArea.Offset(offset);
        PixelPatch sample = sampled ? new PixelPatch(image, sourceArea) : null;
        int[] pixels = SelectionPixels.Read(image, area);
        return new RasterEdit(area, pixels, token =>
        {
            byte[] brush = DrawingPixels.BrushCoverage(area, points, size, hardness, cancellation: token);
            bool changed = false;
            for (int y = area.Top; y < area.Bottom; y++)
            {
                token.ThrowIfCancellationRequested();
                for (int x = area.Left; x < area.Right; x++)
                {
                    int index = (y - area.Top) * area.Width + x - area.Left;
                    int weight = Weight(brush[index], selection, x, y, strength);
                    if (weight == 0) continue;
                    int pixel = pixels[index], desired;
                    if (sampled)
                    {
                        int sx = x + offset.X, sy = y + offset.Y;
                        if (!sample.Area.Contains(sx, sy)) continue;
                        desired = sample.At(sx, sy);
                    }
                    else desired = Tone(pixel, mode == RetouchMode.Dodge);
                    int blended = Mix(pixel, desired, weight);
                    if (blended != pixel) { pixels[index] = blended; changed = true; }
                }
            }
            return changed;
        });
    }

    private static int Tone(int pixel, bool dodge)
    {
        if (((uint)pixel >> 24) == 0) return pixel;
        int result = pixel & unchecked((int)0xFF000000);
        for (int shift = 0; shift <= 16; shift += 8)
        {
            double channel = ((pixel >> shift) & 255) / 255.0;
            double tone = dodge ? 1 - Math.Pow(1 - channel, 1.65) : Math.Pow(channel, 1.65);
            result |= Byte(tone * 255) << shift;
        }
        return result;
    }

    private static RasterEdit CaptureSmudge(Bitmap image, PixelSelection selection, PointF[] points, int size, int hardness, int strength)
    {
        if (points.Length < 2) return null;
        int padding = (size + 1) / 2 + 2;
        Rectangle area = DrawingPixels.StrokeBounds(image, null, points, padding);
        if (area.Width <= 0 || area.Height <= 0) return null;
        var patch = new PixelPatch(image, area);
        return new RasterEdit(area, patch.Pixels, token =>
        {
            int width = Math.Min(2 * padding + 1, area.Width), height = Math.Min(2 * padding + 1, area.Height);
            var sampled = new int[checked(width * height)];
            Point previous = Floor(points[0]);
            bool changed = false;
            for (int i = 1; i < points.Length; i++)
            {
                PointF begin = points[i - 1], end = points[i];
                double dx = end.X - begin.X, dy = end.Y - begin.Y;
                int samples = Math.Max(1, (int)Math.Ceiling(Math.Sqrt(dx * dx + dy * dy) / Math.Max(1, size / 5.0)));
                for (int j = 1; j <= samples; j++)
                {
                    token.ThrowIfCancellationRequested();
                    var point = new PointF((float)(begin.X + dx * j / samples), (float)(begin.Y + dy * j / samples));
                    Point current = Floor(point);
                    if (current == previous) continue;
                    Rectangle footprint = Rectangle.Intersect(area,
                        new Rectangle(current.X - padding, current.Y - padding, 2 * padding + 1, 2 * padding + 1));
                    for (int y = footprint.Top; y < footprint.Bottom; y++)
                        for (int x = footprint.Left; x < footprint.Right; x++)
                        {
                            int sx = x - current.X + previous.X, sy = y - current.Y + previous.Y;
                            sampled[(y - footprint.Top) * width + x - footprint.Left] =
                                area.Contains(sx, sy) ? patch.At(sx, sy) : patch.At(x, y);
                        }
                    for (int y = footprint.Top; y < footprint.Bottom; y++)
                        for (int x = footprint.Left; x < footprint.Right; x++)
                        {
                            int weight = Weight(DrawingPixels.BrushAlpha(point.X, point.Y, x, y, size, hardness),
                                selection, x, y, strength);
                            if (weight == 0) continue;
                            int index = (y - area.Top) * area.Width + x - area.Left;
                            int color = sampled[(y - footprint.Top) * width + x - footprint.Left];
                            int blended = Mix(patch.Pixels[index], color, weight);
                            if (blended != patch.Pixels[index]) { patch.Pixels[index] = blended; changed = true; }
                        }
                    previous = current;
                }
            }
            return changed;
        });
    }

    private static Point Floor(PointF p) { return new Point((int)Math.Floor(p.X), (int)Math.Floor(p.Y)); }

    private static int Weight(int mask, PixelSelection selection, int x, int y, int strength)
    {
        int coverage = selection == null ? 255 : selection.Coverage[y * selection.Width + x];
        return (mask * coverage * strength + 12750) / 25500;
    }

    private static int Mix(int a, int b, int weight)
    {
        if (a == b || weight == 0) return a;
        if (weight == 255) return b;
        int aWeight = (int)((uint)a >> 24) * (255 - weight), bWeight = (int)((uint)b >> 24) * weight;
        int total = aWeight + bWeight, alpha = (total + 127) / 255;
        if (alpha == 0) return 0;
        int rgb = 0;
        for (int shift = 0; shift <= 16; shift += 8)
            rgb |= ((((a >> shift) & 255) * aWeight + ((b >> shift) & 255) * bWeight + total / 2) / total) << shift;
        return (alpha << 24) | rgb;
    }

    private static int Byte(double value) { return (int)Math.Round(Math.Min(255, Math.Max(0, value))); }

    private sealed class PixelPatch
    {
        internal readonly Rectangle Area;
        internal readonly int[] Pixels;

        internal PixelPatch(Bitmap image, Rectangle area)
        {
            Area = Rectangle.Intersect(area, new Rectangle(Point.Empty, image.Size));
            Pixels = Area.Width <= 0 || Area.Height <= 0 ? new int[0] : SelectionPixels.Read(image, Area);
        }
        internal int At(int x, int y) { return Pixels[(y - Area.Top) * Area.Width + x - Area.Left]; }
    }
}

internal sealed partial class SindriWindow
{
    private System.Collections.Generic.List<EditorLayer> layers = new System.Collections.Generic.List<EditorLayer>();
    private readonly StoneTreeView layerTree = new StoneTreeView { Dock = DockStyle.Fill, CheckBoxes = true, HideSelection = false, BorderStyle = BorderStyle.FixedSingle };
    private EditorLayer activeLayer;
    private ToolStripMenuItem layerMenu;
    private Size canvasSize;
    private Bitmap layerComposite, effectComposite, emptyCanvas;
    private bool syncingLayers, editingMask;

    private ToolStripMenuItem CreateLayerMenu()
    {
        layerMenu = new ToolStripMenuItem("&Layer");
        AddCommand(layerMenu, "&New Raster Layer", Keys.Control | Keys.Shift | Keys.N, NewLayer);
        AddCommand(layerMenu, "&Import as Layer", Keys.None, ImportLayer);
        AddCommand(layerMenu, "D&uplicate Layer", Keys.Control | Keys.J, DuplicateLayer);
        AddCommand(layerMenu, "Transform Layer", Keys.Control | Keys.T, TransformActiveLayer);
        AddCommand(layerMenu, "&Rename Layer", Keys.F2, RenameLayer);
        AddCommand(layerMenu, "Delete Layer", Keys.None, DeleteLayer);
        AddCommand(layerMenu, "Adapt canvas to layer", Keys.None, AdaptCanvasToLayer);
        layerMenu.DropDownItems.Add(new ToolStripSeparator());
        AddCommand(layerMenu, "Move Layer &Up", Keys.None, () => ReorderLayer(1));
        AddCommand(layerMenu, "Move Layer &Down", Keys.None, () => ReorderLayer(-1));
        AddCommand(layerMenu, "&Group Layer", Keys.None, GroupLayer);
        AddCommand(layerMenu, "Move Layer into Group", Keys.None, MoveIntoGroup);
        AddCommand(layerMenu, "Move Layer out of Group", Keys.None, MoveOutOfGroup);
        AddCommand(layerMenu, "Ungroup", Keys.None, UngroupLayer);
        layerMenu.DropDownItems.Add(new ToolStripSeparator());
        AddCommand(layerMenu, "Toggle &Visibility", Keys.None, () => { if (activeLayer != null) { activeLayer.Visible = !activeLayer.Visible; LayerChangedNamed("Layer visibility"); } });
        AddCommand(layerMenu, "Toggle &Lock", Keys.None, () => { if (activeLayer != null) { activeLayer.Locked = !activeLayer.Locked; LayerChangedNamed("Layer lock"); } });
        AddCommand(layerMenu, "&Opacity and Blend Mode", Keys.None, LayerProperties);
        AddCommand(layerMenu, "Add Layer &Mask", Keys.None, AddLayerMask);
        AddCommand(layerMenu, "&Edit Layer Mask / Content", Keys.None, ToggleMaskEditing);
        AddCommand(layerMenu, "Invert Layer Mask", Keys.None, InvertLayerMask);
        AddCommand(layerMenu, "Remove Layer Mask", Keys.None, RemoveLayerMask);
        layerMenu.DropDownItems.Add(new ToolStripSeparator());
        AddCommand(layerMenu, "&Merge Down", Keys.None, MergeLayerDown);
        AddCommand(layerMenu, "&Flatten Image", Keys.None, FlattenLayers);
        return layerMenu;
    }

    private void TransformActiveLayer()
    {
        if (bulkRunning || drawingDrag || selecting || textDrag || !LayerEditable()) return;
        if (!activeLayer.IsVisible) { status.Text = "Show the layer before transforming it."; return; }
        CancelSelectionGesture();
        SyncTextLayers();
        Rectangle bounds = ActiveLayerBounds();
        if (bounds.IsEmpty) { status.Text = "This layer has no visible content to transform."; return; }
        using (var scene = new LayerDragPreview(canvasSize, layers, activeLayer))
        using (var transform = new LayerTransformView(preview, scene, canvasSize, bounds))
        {
            if (transform.ShowDialog(this) == DialogResult.OK && !transform.Map.IsIdentity)
                ApplyLayerTransform(transform.Map);
        }
        preview.Focus();
    }

    private void ApplyLayerTransform(ImageMap map)
    {
        if (!LayerEditable() || map.IsIdentity) return;
        Rectangle canvas = new Rectangle(Point.Empty, canvasSize);
        // Keep off-canvas pixels available for subsequent moves and transforms.
        if (activeLayer.Raster != null && activeLayer.Mask == null)
        {
            Point location = Point.Empty;
            using (Bitmap full = activeLayer.OverflowRaster == null ? null :
                activeLayer.CaptureUnclippedRaster(LayerAlphaBounds(activeLayer.Raster), out location))
            {
                Bitmap source = full ?? activeLayer.Raster;
                ImageMap placed = ImageMap.Shift(location.X, location.Y).Then(map);
                Rectangle extent = placed.Bounds(LayerAlphaBounds(source));
                bool overflow = !canvas.Contains(extent);
                Rectangle destination = overflow ? extent : canvas;
                Bitmap result = RasterTransform.Render(source, new Rectangle(Point.Empty, source.Size), destination, placed);
                Bitmap visible;
                try { visible = overflow ? CanvasPixels.Translate(result, canvasSize, extent.Location) : result; }
                catch { result.Dispose(); throw; }
                Bitmap old = activeLayer.Raster;
                if (activeLayer.OverflowRaster != null) activeLayer.OverflowRaster.Dispose();
                activeLayer.OverflowRaster = overflow ? result : null;
                activeLayer.OverflowLocation = overflow ? extent.Location : Point.Empty;
                activeLayer.Raster = visible;
                SetCanvasBacking();
                old.Dispose();
            }
            ClearRetouchSource();
            LayerChangedNamed("Transform layer");
            return;
        }
        TransformLayerGraph(TransformAction.Resize, TransformTarget.Group, canvas, canvas, map, map,
            selection, "Transform layer");
    }

    private Rectangle ActiveLayerBounds()
    {
        Rectangle bounds;
        if (activeLayer.Raster != null && activeLayer.Mask == null)
            bounds = LayerAlphaBounds(activeLayer.Raster);
        else
        {
            // Borrow the selected layer's content without changing its visibility or blend in the document.
            var source = new EditorLayer(activeLayer.Name)
            {
                Raster = activeLayer.Raster, Text = activeLayer.Text, Children = activeLayer.Children, Mask = activeLayer.Mask
            };
            using (Bitmap rendered = LayerCompositor.Render(canvasSize, new[] { source }))
                bounds = LayerAlphaBounds(rendered);
        }
        var canvas = new Rectangle(Point.Empty, canvasSize);
        bounds = Rectangle.Intersect(bounds, canvas);
        if (activeLayer.OverflowRaster != null)
        {
            Point location = activeLayer.OverflowLocation;
            Rectangle hidden = LayerAlphaBounds(activeLayer.OverflowRaster,
                new Rectangle(-location.X, -location.Y, canvas.Width, canvas.Height));
            if (!hidden.IsEmpty)
            {
                hidden.Offset(location);
                bounds = bounds.IsEmpty ? hidden : Rectangle.Union(bounds, hidden);
            }
        }
        return bounds;
    }

    private void AdaptCanvasToLayer()
    {
        if (activeLayer == null || bulkRunning) return;
        CancelSelectionGesture();
        SyncTextLayers();
        Rectangle bounds = ActiveLayerBounds();
        var canvas = new Rectangle(Point.Empty, canvasSize);
        if (bounds.Width == 0 || bounds.Height == 0)
        {
            status.Text = "The selected layer has no visible pixels to fit.";
            return;
        }
        if (bounds == canvas) return;
        if (!canvas.Contains(bounds))
        {
            RasterTransform.Validate(bounds.Size);
            ReframeLayersCanvas(bounds.Size, new Point(-bounds.X, -bounds.Y), "Adapt canvas to layer");
            return;
        }
        TransformLayerGraph(TransformAction.Crop, TransformTarget.Image, bounds, bounds, ImageMap.Identity,
            ImageMap.Shift(-bounds.X, -bounds.Y), null, "Adapt canvas to layer");
    }

    internal static Rectangle LayerAlphaBounds(Bitmap bitmap, Rectangle excluded = default(Rectangle))
    {
        lock (bitmap)
        {
            var area = new Rectangle(Point.Empty, bitmap.Size);
            var row = new int[area.Width];
            int left = area.Width, top = area.Height, right = -1, bottom = -1;
            BitmapData data = bitmap.LockBits(area, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                for (int y = 0; y < area.Height; y++)
                {
                    Marshal.Copy(IntPtr.Add(data.Scan0, y * data.Stride), row, 0, row.Length);
                    for (int x = 0; x < row.Length; x++)
                    {
                        if ((uint)row[x] >> 24 == 0 || excluded.Contains(x, y)) continue;
                        left = Math.Min(left, x); right = Math.Max(right, x);
                        top = Math.Min(top, y); bottom = y;
                    }
                }
            }
            finally { bitmap.UnlockBits(data); }
            return right < 0 ? Rectangle.Empty : Rectangle.FromLTRB(left, top, right + 1, bottom + 1);
        }
    }

    private Control CreateLayersPanel()
    {
        EditorTheme.StyleList(layerTree);
        layerTree.AllowDrop = true;
        layerTree.ItemDrag += delegate(object sender, ItemDragEventArgs e)
        {
            var node = e.Item as TreeNode;
            var layer = node == null ? null : node.Tag as EditorLayer;
            if (e.Button != MouseButtons.Left || layer == null || layer.IsLocked || bulkRunning) return;
            try { layerTree.DoDragDrop(node, DragDropEffects.Move); }
            finally { layerTree.ShowLayerDrop(null, false); }
        };
        layerTree.DragEnter += UpdateLayerDrop;
        layerTree.DragOver += UpdateLayerDrop;
        layerTree.DragLeave += delegate { layerTree.ShowLayerDrop(null, false); };
        layerTree.DragDrop += delegate(object sender, DragEventArgs e)
        {
            UpdateLayerDrop(sender, e);
            layerTree.ShowLayerDrop(null, false);
            if (e.Effect == DragDropEffects.Copy) { PreviewDragDrop(sender, e); return; }
            if (e.Effect != DragDropEffects.Move) return;
            Point point = layerTree.PointToClient(new Point(e.X, e.Y));
            TreeNode target = layerTree.GetNodeAt(point);
            var source = (TreeNode)e.Data.GetData(typeof(TreeNode));
            RunFileAction(() => MoveLayerRelative((EditorLayer)source.Tag, (EditorLayer)target.Tag,
                point.Y < target.Bounds.Top + target.Bounds.Height / 2));
        };
        layerTree.AfterSelect += delegate(object sender, TreeViewEventArgs e)
        {
            if (!syncingLayers) SelectLayer(e.Node.Tag as EditorLayer);
        };
        layerTree.NodeMouseDoubleClick += delegate(object sender, TreeNodeMouseClickEventArgs e)
        {
            var layer = e.Node.Tag as EditorLayer;
            if (layer != null && layer.Text != null && !layer.IsLocked)
            {
                selectionTools.SelectedItem = "Text";
                RunFileAction(EditExistingText);
            }
        };
        layerTree.AfterCheck += delegate(object sender, TreeViewEventArgs e)
        {
            if (syncingLayers) return;
            var layer = e.Node.Tag as EditorLayer;
            if (layer == null) return;
            layer.Visible = e.Node.Checked;
            LayerChangedNamed("Layer visibility");
        };
        var context = CreateOwnedContextMenu();
        context.Items.Add("New raster layer", null, delegate { RunFileAction(NewLayer); });
        context.Items.Add("Rename", null, delegate { RunFileAction(RenameLayer); });
        context.Items.Add("Opacity and blend mode", null, delegate { RunFileAction(LayerProperties); });
        context.Items.Add("Edit mask / content", null, delegate { RunFileAction(ToggleMaskEditing); });
        context.Items.Add("Duplicate", null, delegate { RunFileAction(DuplicateLayer); });
        context.Items.Add("Delete", null, delegate { RunFileAction(DeleteLayer); });
        layerTree.ContextMenuStrip = context;
        layerTree.NodeMouseClick += delegate(object sender, TreeNodeMouseClickEventArgs e)
        {
            if (e.Button == MouseButtons.Right) layerTree.SelectedNode = e.Node;
            else if (e.Button == MouseButtons.Left) RunFileAction(() => ClickLayerLabel(e.Location));
        };
        return CreateInspector();
    }

    private EditorLayer VisibleLayerAt(List<EditorLayer> stack, Point pixel)
    {
        var region = new Rectangle(pixel, new Size(1, 1));
        for (int i = stack.Count - 1; i >= 0; i--)
        {
            EditorLayer layer = stack[i];
            if (!layer.Visible || layer.Opacity <= 0) continue;
            if (layer.Raster != null && layer.Mask == null && layer.Opacity == 100 && layer.Raster.Size == canvasSize)
            {
                lock (layer.Raster)
                    if (layer.Raster.GetPixel(pixel.X, pixel.Y).A != 0) return layer;
                continue;
            }
            // Use the compositor for masks, group opacity and actual text coverage.
            using (Bitmap sample = LayerCompositor.Render(canvasSize, new[] { layer }, region: region))
                if (sample.GetPixel(0, 0).A == 0) continue;
            if (!layer.IsGroup || layer == activeLayer) return layer;
            return VisibleLayerAt(layer.Children, pixel);
        }
        return null;
    }

    private void SelectLayer(EditorLayer layer)
    {
        CancelSelectionGesture();
        activeLayer = layer;
        editingMask = false;
        selectedText = layer == null ? null : layer.Text;
        ClearRetouchSource();
        SetCanvasBacking();
        RefreshLayerTree();
        UpdateStatus();
    }

    private void RefreshLayerTree()
    {
        layerTree.BeginUpdate();
        syncingLayers = true;
        try
        {
            var expanded = new System.Collections.Generic.HashSet<EditorLayer>();
            CollectExpanded(layerTree.Nodes, expanded);
            layerTree.Nodes.Clear();
            TreeNode current = null;
            FillTree(layers, layerTree.Nodes, expanded, ref current);
            layerTree.SelectedNode = current;
            if (current != null) current.EnsureVisible();
        }
        finally { syncingLayers = false; layerTree.EndUpdate(); }
    }

    private bool ReuseLayerTree()
    {
        if (!SameLayerTree(layers, layerTree.Nodes)) return false;
        syncingLayers = true;
        try
        {
            TreeNode current = null;
            UpdateLayerNodes(layers, layerTree.Nodes, ref current);
            if (layerTree.SelectedNode != current)
            {
                layerTree.SelectedNode = current;
                if (current != null) current.EnsureVisible();
            }
        }
        finally { syncingLayers = false; }
        return true;
    }

    private static bool SameLayerTree(List<EditorLayer> items, TreeNodeCollection nodes)
    {
        if (items.Count != nodes.Count) return false;
        for (int i = 0; i < items.Count; i++)
        {
            EditorLayer layer = items[items.Count - i - 1];
            EditorLayer previous = (EditorLayer)nodes[i].Tag;
            if (layer.Name != previous.Name || layer.IsGroup != previous.IsGroup ||
                (layer.Text != null) != (previous.Text != null)) return false;
            if (layer.IsGroup && !SameLayerTree(layer.Children, nodes[i].Nodes)) return false;
        }
        return true;
    }

    private void UpdateLayerNodes(List<EditorLayer> items, TreeNodeCollection nodes, ref TreeNode current)
    {
        for (int i = 0; i < items.Count; i++)
        {
            EditorLayer layer = items[items.Count - i - 1];
            TreeNode node = nodes[i];
            node.Tag = layer;
            if (node.Checked != layer.Visible) node.Checked = layer.Visible;
            string label = LayerTreeLabel(layer);
            if (node.Text != label) node.Text = label;
            Color color = LayerTreeColor(layer);
            if (node.ForeColor != color) node.ForeColor = color;
            if (layer == activeLayer) current = node;
            if (layer.IsGroup) UpdateLayerNodes(layer.Children, node.Nodes, ref current);
        }
    }

    private string LayerTreeLabel(EditorLayer layer)
    {
        string kind = layer.IsGroup ? "[Group] " : layer.Text != null ? "[Text] " : "";
        return kind + layer.Name + (layer.IsLocked ? " [locked]" : "") +
            (layer.Mask == null ? "" : editingMask && layer == activeLayer ? " [editing mask]" : " [mask]");
    }

    private static Color LayerTreeColor(EditorLayer layer)
    {
        return layer.IsVisible ? SystemColors.WindowText : SystemColors.GrayText;
    }

    private static void CollectExpanded(TreeNodeCollection nodes, System.Collections.Generic.HashSet<EditorLayer> expanded)
    {
        foreach (TreeNode node in nodes)
        {
            if (node.IsExpanded) expanded.Add((EditorLayer)node.Tag);
            CollectExpanded(node.Nodes, expanded);
        }
    }

    private void FillTree(System.Collections.Generic.List<EditorLayer> items, TreeNodeCollection nodes,
        System.Collections.Generic.HashSet<EditorLayer> expanded, ref TreeNode current)
    {
        for (int i = items.Count - 1; i >= 0; i--)
        {
            EditorLayer layer = items[i];
            var node = new TreeNode(LayerTreeLabel(layer)) { Tag = layer, Checked = layer.Visible, ForeColor = LayerTreeColor(layer) };
            nodes.Add(node);
            if (layer == activeLayer) current = node;
            if (layer.Children != null)
            {
                FillTree(layer.Children, node.Nodes, expanded, ref current);
                if (expanded.Contains(layer)) node.Expand();
            }
        }
    }

    private void SetCanvasBacking()
    {
        if (canvasSize.IsEmpty) { preview.Image = null; return; }
        Bitmap backing = activeLayer == null ? null : editingMask ? activeLayer.Mask : activeLayer.Raster;
        if (backing == null)
            foreach (EditorLayer layer in LayerCompositor.Enumerate(layers))
                if (layer.Raster != null) { backing = layer.Raster; break; }
        if (backing == null)
        {
            if (emptyCanvas == null || emptyCanvas.Size != canvasSize)
            {
                if (emptyCanvas != null) emptyCanvas.Dispose();
                emptyCanvas = new Bitmap(canvasSize.Width, canvasSize.Height, PixelFormat.Format32bppArgb);
            }
            backing = emptyCanvas;
        }
        else if (emptyCanvas != null) { emptyCanvas.Dispose(); emptyCanvas = null; }
        preview.Image = backing;
    }

    // The text list is also the ordered editable registry used by the text tool.
    private void SyncTextLayers()
    {
        var represented = new System.Collections.Generic.HashSet<TextObject>();
        foreach (EditorLayer layer in LayerCompositor.Enumerate(layers))
            if (layer.Text != null) represented.Add(layer.Text);
        foreach (TextObject text in textItems)
            if (!represented.Contains(text)) layers.Add(new EditorLayer(TextName(text)) { Text = text });
        textItems.Clear();
        foreach (EditorLayer layer in LayerCompositor.Enumerate(layers))
            if (layer.Text != null) textItems.Add(layer.Text);
    }

    private static string TextName(TextObject text)
    {
        string name = text.Value.Split(new[] { '\r', '\n' }, 2)[0].Trim();
        return name.Length == 0 ? "Text" : name.Length > 36 ? name.Substring(0, 36) : name;
    }

    private bool NeedsProject()
    {
        return layers.Count != 1 || layers[0].Raster == null || !layers[0].Visible || layers[0].Locked ||
            layers[0].Mask != null || layers[0].OverflowRaster != null || layers[0].Opacity != 100 ||
            layers[0].Blend != LayerBlend.Normal || layers[0].Name != "Background";
    }

    private void RenderLayers()
    {
        if (canvasSize.IsEmpty) return;
        SyncTextLayers();
        bool layered = NeedsProject();
        baseCompositeDirty = layered;
        if (layered && ShouldProcessAsync) { RequestComposite(); return; }
        CancelComposite();
        Bitmap next = layered ? LayerCompositor.Render(canvasSize, layers) : null;
        preview.LayerComposite = next;
        preview.ClearRetainedPaintDrafts();
        if (layerComposite != null) layerComposite.Dispose();
        layerComposite = next;
        baseCompositeDirty = false;
        preview.Invalidate();
    }

    private void ShowLayerPreview(Bitmap bitmap, Rectangle area)
    {
        if (bitmap != null && NeedsProject() && activeLayer != null && ShouldProcessAsync)
        {
            preview.ColorPreview = null;
            RequestComposite(bitmap, area);
            return;
        }
        CancelComposite();
        Bitmap next = null;
        if (bitmap != null && NeedsProject() && activeLayer != null)
        {
            using (Bitmap patched = LayerCompositor.Clone(Image))
            {
                SelectionPixels.Write(patched, area, SelectionPixels.Read(bitmap, new Rectangle(Point.Empty, bitmap.Size)));
                next = LayerCompositor.Render(canvasSize, layers, activeLayer, patched, editingMask);
            }
        }
        preview.ColorPreview = next == null ? bitmap : null;
        preview.ColorPreviewArea = area;
        preview.LayerComposite = next ?? layerComposite;
        if (effectComposite != null) effectComposite.Dispose();
        effectComposite = next;
        if (bitmap == null && baseCompositeDirty) RenderLayers();
        preview.Invalidate();
    }

    private void LayerChanged()
    {
        if (activeLayer != null) BitmapRevision.MarkChanged(editingMask ? activeLayer.Mask : activeLayer.Raster);
        LayerChangedNamed("Edit layers");
    }

    private void LayerChangedNamed(string name)
    {
        dirty = true;
        SyncTextLayers();
        SetCanvasBacking();
        RefreshLayerTree();
        RecordEdit(name);
        RenderLayers();
        UpdateStatus();
    }

    private Color SampleEyedropper(Point pixel)
    {
        int size = ColorSampleSizes[eyedropperSampleSizeIndex];
        if (!eyedropperAllLayers && (editingMask || (activeLayer != null && activeLayer.Raster != null)))
            return PixelSelection.SampleColor(Image, pixel, size);
        if (!eyedropperAllLayers && activeLayer == null) return Color.FromArgb(0);
        if (eyedropperAllLayers && !baseCompositeDirty && !composingLayers &&
            (layerComposite != null || !NeedsProject()))
            return PixelSelection.SampleColor(layerComposite ?? Image, pixel, size);
        SyncTextLayers();
        Rectangle region = PixelSelection.SampleArea(canvasSize.Width, canvasSize.Height, pixel, size / 2);
        IEnumerable<EditorLayer> sampleLayers = eyedropperAllLayers ? layers : (IEnumerable<EditorLayer>)new[] { activeLayer };
        using (Bitmap sample = LayerCompositor.Render(canvasSize, sampleLayers, region: region))
            return PixelSelection.SampleColor(sample, new Point(pixel.X - region.X, pixel.Y - region.Y), size);
    }

    private bool RasterEditable()
    {
        if (activeLayer != null && !activeLayer.IsVisible) { status.Text = "The selected layer is hidden. Show it before changing it."; return false; }
        if (activeLayer != null && !activeLayer.IsLocked && (editingMask ? activeLayer.Mask != null : activeLayer.Raster != null)) return true;
        status.Text = activeLayer != null && activeLayer.IsLocked ? "The selected layer is locked." : "Select a raster layer or edit a layer mask.";
        return false;
    }

    private bool LayerEditable()
    {
        if (activeLayer == null) return false;
        if (!activeLayer.IsLocked) return true;
        status.Text = "The selected layer is locked.";
        return false;
    }

    private System.Collections.Generic.List<EditorLayer> Siblings(EditorLayer layer)
    { return layer.Parent == null ? layers : layer.Parent.Children; }

    private void InsertLayer(EditorLayer layer, string editName = "Add layer")
    {
        if (activeLayer != null && activeLayer.IsGroup && !activeLayer.IsLocked)
        { layer.Parent = activeLayer; activeLayer.Children.Add(layer); }
        else if (activeLayer != null && (activeLayer.Parent == null || !activeLayer.Parent.IsLocked))
        {
            layer.Parent = activeLayer.Parent;
            var siblings = Siblings(activeLayer);
            siblings.Insert(siblings.IndexOf(activeLayer) + 1, layer);
        }
        else layers.Add(layer);
        activeLayer = layer;
        editingMask = false;
        selectedText = layer.Text;
        LayerChangedNamed(editName);
    }

    private string NextRasterLayerName()
    {
        const string prefix = "Layer ";
        int highest = 0;
        foreach (EditorLayer layer in LayerCompositor.Enumerate(layers))
        {
            int number;
            if (layer.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(layer.Name.Substring(prefix.Length), out number) && number < int.MaxValue)
                highest = Math.Max(highest, number);
        }
        return prefix + (highest + 1);
    }

    private void NewLayer()
    {
        if (canvasSize.IsEmpty) return;
        InsertLayer(new EditorLayer(NextRasterLayerName())
            { Raster = new Bitmap(canvasSize.Width, canvasSize.Height, PixelFormat.Format32bppArgb) });
    }

    private void ImportLayer()
    {
        if (canvasSize.IsEmpty) return;
        using (var dialog = new OpenFileDialog { Title = "Import as Raster Layer", Filter = ImageFiles.OpenFilter.Replace("Images and Sindri projects|*.sindri;", "Images|") })
        {
            if (dialog.ShowDialog(this) != DialogResult.OK) return;
            using (Bitmap source = ImageFiles.Open(dialog.FileName))
            {
                Bitmap raster = source.Size == canvasSize ? LayerCompositor.Clone(source) : CanvasPixels.Resize(source, canvasSize, Point.Empty);
                InsertLayer(new EditorLayer(Path.GetFileNameWithoutExtension(dialog.FileName)) { Raster = raster }, "Import image");
            }
        }
    }

    private void DuplicateLayer()
    {
        if (activeLayer == null) return;
        EditorLayer copy = activeLayer.Duplicate();
        DocumentHistory.Entry recorded = currentDocument.History.Current;
        if (recorded != null && recorded.Content.Packed != null)
            foreach (var pair in System.Linq.Enumerable.Zip(LayerCompositor.Enumerate(new[] { activeLayer }), LayerCompositor.Enumerate(new[] { copy }),
                (from, to) => new[] { from, to }))
            {
                recorded.Content.Packed.Share(pair[0].Raster, pair[1].Raster);
                recorded.Content.Packed.Share(pair[0].Mask, pair[1].Mask);
                recorded.Content.Packed.Share(pair[0].OverflowRaster, pair[1].OverflowRaster);
                recorded.Content.Packed.Share(pair[0].OverflowMask, pair[1].OverflowMask);
            }
        copy.Name += " copy";
        var siblings = Siblings(activeLayer);
        copy.Parent = activeLayer.Parent;
        siblings.Insert(siblings.IndexOf(activeLayer) + 1, copy);
        activeLayer = copy;
        editingMask = false;
        selectedText = copy.Text;
        LayerChangedNamed("Duplicate layer");
    }

    private void RenameLayer()
    {
        if (activeLayer == null) return;
        using (var dialog = new LayerOptionsForm("Rename Layer"))
        {
            var name = dialog.Input("Name", activeLayer.Name);
            if (dialog.ShowDialog(this) != DialogResult.OK || string.IsNullOrWhiteSpace(name.Text)) return;
            activeLayer.Name = name.Text.Trim();
            LayerChangedNamed("Rename layer");
        }
    }

    private void DeleteLayer()
    {
        if (!LayerEditable()) return;
        CancelSelectionGesture();
        var siblings = Siblings(activeLayer);
        int index = siblings.IndexOf(activeLayer);
        EditorLayer removed = activeLayer;
        siblings.RemoveAt(index);
        activeLayer = siblings.Count == 0 ? removed.Parent : siblings[Math.Min(index, siblings.Count - 1)];
        selectedText = activeLayer == null ? null : activeLayer.Text;
        editingMask = false;
        RemoveTextReferences(removed);
        removed.Dispose();
        ClearRetouchSource();
        LayerChangedNamed("Delete layer");
    }

    private void RemoveTextReferences(EditorLayer layer)
    {
        foreach (EditorLayer item in LayerCompositor.Enumerate(new[] { layer }))
            if (item.Text != null) textItems.Remove(item.Text);
    }

    private void UpdateLayerDrop(object sender, DragEventArgs e)
    {
        PreviewDragEnter(sender, e);
        if (e.Effect == DragDropEffects.Copy) { layerTree.ShowLayerDrop(null, false); return; }
        Point point = layerTree.PointToClient(new Point(e.X, e.Y));
        TreeNode target = layerTree.GetNodeAt(point);
        var source = e.Data == null ? null : e.Data.GetData(typeof(TreeNode)) as TreeNode;
        bool valid = !bulkRunning && !endingWorkspace && (e.AllowedEffect & DragDropEffects.Move) != 0 &&
            source != null && source.TreeView == layerTree && target != null &&
            CanMoveLayerRelative((EditorLayer)source.Tag, (EditorLayer)target.Tag);
        e.Effect = valid ? DragDropEffects.Move : DragDropEffects.None;
        layerTree.ShowLayerDrop(valid ? target : null, valid && point.Y < target.Bounds.Top + target.Bounds.Height / 2);
    }

    private static bool CanMoveLayerRelative(EditorLayer source, EditorLayer target)
    {
        if (source == null || target == null || source.IsLocked ||
            (target.Parent != null && target.Parent.IsLocked)) return false;
        for (EditorLayer ancestor = target; ancestor != null; ancestor = ancestor.Parent)
            if (ancestor == source) return false;
        return true;
    }

    private void MoveLayerRelative(EditorLayer source, EditorLayer target, bool above)
    {
        if (!CanMoveLayerRelative(source, target)) return;
        var oldStack = Siblings(source);
        var newStack = Siblings(target);
        int oldIndex = oldStack.IndexOf(source);
        int targetIndex = newStack.IndexOf(target);
        if (oldIndex < 0 || targetIndex < 0) return;

        // The panel displays the topmost layer first, while compositing runs bottom to top.
        int insertion = targetIndex + (above ? 1 : 0);
        if (oldStack == newStack && oldIndex < insertion) insertion--;
        if (oldStack == newStack && oldIndex == insertion) return;

        CancelSelectionGesture();
        oldStack.RemoveAt(oldIndex);
        newStack.Insert(insertion, source);
        source.Parent = target.Parent;
        if (activeLayer != source)
        {
            activeLayer = source;
            editingMask = false;
            selectedText = source.Text;
            ClearRetouchSource();
        }
        LayerChangedNamed("Reorder layers");
    }

    private void ReorderLayer(int direction)
    {
        if (!LayerEditable()) return;
        var siblings = Siblings(activeLayer);
        int index = siblings.IndexOf(activeLayer), next = index + direction;
        if (next < 0 || next >= siblings.Count) return;
        siblings.RemoveAt(index); siblings.Insert(next, activeLayer);
        LayerChangedNamed("Reorder layers");
    }

    private void GroupLayer()
    {
        if (!LayerEditable()) return;
        EditorLayer layer = activeLayer;
        var group = EditorLayer.Group("Group");
        var siblings = Siblings(layer);
        group.Parent = layer.Parent;
        siblings[siblings.IndexOf(layer)] = group;
        group.Children.Add(layer);
        layer.Parent = group;
        LayerChangedNamed("Group layer");
    }

    private void MoveIntoGroup()
    {
        if (!LayerEditable()) return;
        var groups = new System.Collections.Generic.List<EditorLayer>();
        foreach (EditorLayer layer in LayerCompositor.Enumerate(layers))
        {
            if (!layer.IsGroup || layer.IsLocked || layer == activeLayer.Parent) continue;
            bool descendant = false;
            for (EditorLayer node = layer; node != null; node = node.Parent)
                if (node == activeLayer) { descendant = true; break; }
            if (!descendant) groups.Add(layer);
        }
        if (groups.Count == 0) { status.Text = "Create an unlocked group to move this layer into."; return; }
        using (var dialog = new LayerOptionsForm("Move Layer into Group"))
        {
            var names = groups.ConvertAll(LayerPath).ToArray();
            var choice = dialog.Choose("Group", names, 0);
            if (dialog.ShowDialog(this) != DialogResult.OK) return;
            Siblings(activeLayer).Remove(activeLayer);
            EditorLayer target = groups[choice.SelectedIndex];
            activeLayer.Parent = target;
            target.Children.Add(activeLayer);
            LayerChangedNamed("Move into group");
        }
    }

    private static string LayerPath(EditorLayer layer) { return layer.Parent == null ? layer.Name : LayerPath(layer.Parent) + " / " + layer.Name; }

    private void MoveOutOfGroup()
    {
        if (!LayerEditable() || activeLayer.Parent == null) return;
        EditorLayer group = activeLayer.Parent;
        var outer = Siblings(group);
        group.Children.Remove(activeLayer);
        activeLayer.Parent = group.Parent;
        outer.Insert(outer.IndexOf(group) + 1, activeLayer);
        LayerChangedNamed("Move out of group");
    }

    private void UngroupLayer()
    {
        if (!LayerEditable() || !activeLayer.IsGroup) return;
        EditorLayer group = activeLayer;
        var siblings = Siblings(group);
        int index = siblings.IndexOf(group);
        siblings.RemoveAt(index);
        foreach (EditorLayer child in group.Children) child.Parent = group.Parent;
        siblings.InsertRange(index, group.Children);
        activeLayer = group.Children.Count == 0 ? group.Parent : group.Children[group.Children.Count - 1];
        group.Children.Clear();
        group.Dispose();
        editingMask = false;
        selectedText = activeLayer == null ? null : activeLayer.Text;
        LayerChangedNamed("Ungroup layers");
    }

    private static readonly string[] LayerBlendNames = {
        "Normal", "Multiply", "Screen", "Overlay", "Darken", "Lighten", "Difference", "Add", "Soft light"
    };

    private void LayerProperties()
    {
        if (activeLayer == null) return;
        using (var dialog = new LayerOptionsForm("Layer Properties"))
        {
            var opacity = dialog.Number("Opacity (%)", activeLayer.Opacity);
            var blend = dialog.Choose("Blend mode", LayerBlendNames, (int)activeLayer.Blend);
            if (dialog.ShowDialog(this) != DialogResult.OK) return;
            SetLayerAppearance((int)opacity.Value, (LayerBlend)blend.SelectedIndex);
        }
    }

    private void SetLayerAppearance(int opacity, LayerBlend blend)
    {
        if (activeLayer.Opacity == opacity && activeLayer.Blend == blend) return;
        activeLayer.Opacity = opacity;
        activeLayer.Blend = blend;
        LayerChangedNamed("Layer opacity and blending");
    }

    private void AddLayerMask()
    {
        if (!LayerEditable()) return;
        if (activeLayer.Mask != null) { ToggleMaskEditing(); return; }
        int[] pixels = new int[checked(canvasSize.Width * canvasSize.Height)];
        for (int i = 0; i < pixels.Length; i++)
        {
            int value = selection == null ? 255 : selection.Coverage[i];
            pixels[i] = unchecked((int)0xFF000000) | value * 0x010101;
        }
        activeLayer.Mask = new Bitmap(canvasSize.Width, canvasSize.Height, PixelFormat.Format32bppArgb);
        SelectionPixels.Write(activeLayer.Mask, new Rectangle(Point.Empty, canvasSize), pixels);
        // Paint goes to the new mask from here on, never to the picture itself.
        CancelSelectionGesture();
        editingMask = true;
        if (ActiveTool == CanvasTool.Text) selectionTools.SelectedItem = "Brush";
        LayerChangedNamed("Add layer mask");
    }

    // Masks are painted in black and white. The colors for the picture return afterward.
    private Color? pictureForeground, pictureBackground;

    private void SyncMaskColors()
    {
        if (editingMask == pictureForeground.HasValue) return;
        if (editingMask)
        {
            pictureForeground = foreground; pictureBackground = background;
            foreground = Color.Black; background = Color.White;
        }
        else
        {
            foreground = pictureForeground.Value; background = pictureBackground.Value;
            pictureForeground = pictureBackground = null;
        }
        RefreshDrawingColors();
    }

    // Clicking [mask] beside a layer name selects the mask. Clicking the name selects the picture.
    private void ClickLayerLabel(Point location)
    {
        TreeNode node = layerTree.GetNodeAt(location);
        var layer = node == null ? null : node.Tag as EditorLayer;
        if (layer == null || layer != activeLayer || layer.Mask == null || bulkRunning) return;
        Rectangle label = node.Bounds;
        if (location.X < label.Left) return;
        string text = node.Text;
        int suffix = TextRenderer.MeasureText(text.Substring(text.LastIndexOf('[')), layerTree.Font, Size.Empty, TextFormatFlags.NoPadding).Width;
        if (location.X >= label.Right - suffix - 4 != editingMask) ToggleMaskEditing();
    }

    private void ToggleMaskEditing()
    {
        if (!LayerEditable() || activeLayer.Mask == null) return;
        CancelSelectionGesture();
        editingMask = !editingMask;
        if (editingMask && ActiveTool == CanvasTool.Text) selectionTools.SelectedItem = "Brush";
        SetCanvasBacking();
        RefreshLayerTree();
        UpdateStatus();
    }

    private void InvertLayerMask()
    {
        if (!LayerEditable() || activeLayer.Mask == null) return;
        Rectangle bounds = new Rectangle(Point.Empty, canvasSize);
        int[] pixels = SelectionPixels.Read(activeLayer.Mask, bounds);
        for (int i = 0; i < pixels.Length; i++)
        {
            int p = pixels[i];
            double gray = ((uint)p >> 24) / 255.0 * (.2126 * ((p >> 16) & 255) + .7152 * ((p >> 8) & 255) + .0722 * (p & 255));
            pixels[i] = unchecked((int)0xFF000000) | (255 - (int)Math.Round(gray)) * 0x010101;
        }
        SelectionPixels.Write(activeLayer.Mask, bounds, pixels);
        LayerChangedNamed("Invert layer mask");
    }

    private void RemoveLayerMask()
    {
        if (!LayerEditable() || activeLayer.Mask == null) return;
        Bitmap mask = activeLayer.Mask;
        activeLayer.Mask = null;
        if (activeLayer.OverflowMask != null) activeLayer.OverflowMask.Dispose();
        activeLayer.OverflowMask = null;
        editingMask = false;
        SetCanvasBacking();
        mask.Dispose();
        LayerChangedNamed("Remove layer mask");
    }

    private static void FindHiddenLayers(System.Collections.Generic.IEnumerable<EditorLayer> stack, System.Collections.Generic.List<string> names)
    {
        foreach (EditorLayer layer in stack)
        {
            if (layer.Visible) { if (layer.Children != null) FindHiddenLayers(layer.Children, names); }
            else if (!IsBlankPaper(layer) && (layer.Raster == null || !LayerAlphaBounds(layer.Raster).IsEmpty || layer.OverflowRaster != null))
                names.Add(layer.Name);
        }
    }

    private bool ConfirmHiddenLayers(System.Collections.Generic.IEnumerable<EditorLayer> stack, string title, string action)
    {
        var names = new System.Collections.Generic.List<string>();
        FindHiddenLayers(stack, names);
        if (names.Count == 0) return true;
        string list = string.Join("\r\n• ", names.GetRange(0, Math.Min(8, names.Count)));
        if (names.Count > 8) list += "\r\n• and " + (names.Count - 8) + " more";
        return SindriNotice.Ask(this, title, (names.Count == 1 ? "This layer is hidden and will be deleted:" :
            "These layers are hidden and will be deleted:") + "\r\n\r\n• " + list, action);
    }

    private static EditorLayer CreateMergedLayer(Size size, System.Collections.Generic.List<EditorLayer> below, EditorLayer lower, EditorLayer upper)
    {
        var pair = new System.Collections.Generic.List<EditorLayer>
            { Borrow(lower, LayerBlend.Normal, lower.Opacity, lower.Visible), Borrow(upper, upper.Blend, upper.Opacity, upper.Visible) };
        var merged = new EditorLayer("") { Raster = LayerCompositor.Render(size, pair), Blend = lower.Visible ? lower.Blend : LayerBlend.Normal };
        try
        {
            if (lower.Blend != LayerBlend.Normal || upper.Blend != LayerBlend.Normal)
            {
                // Blend modes depend on the layers below. Keep the lower one when that looks the same.
                // Otherwise the merged layer takes on the finished colors.
                var stack = new System.Collections.Generic.List<EditorLayer>(below) { lower, upper };
                using (Bitmap before = LayerCompositor.Render(size, stack))
                {
                    stack.RemoveRange(below.Count, 2);
                    stack.Add(merged);
                    bool same;
                    using (Bitmap after = LayerCompositor.Render(size, stack)) same = LooksEqual(before, after);
                    if (!same)
                    {
                        using (Bitmap backdrop = LayerCompositor.Render(size, below)) BakeDifference(backdrop, before, merged.Raster);
                        merged.Blend = LayerBlend.Normal;
                    }
                }
            }
            MergeOverflow(size, pair, merged);
            return merged;
        }
        catch { merged.Dispose(); throw; }
    }

    private static bool LooksEqual(Bitmap a, Bitmap b)
    {
        for (int y = 0; y < a.Height; y++)
        {
            var row = new Rectangle(0, y, a.Width, 1);
            int[] first = SelectionPixels.Read(a, row), second = SelectionPixels.Read(b, row);
            for (int x = 0; x < first.Length; x++)
            {
                int p = first[x], q = second[x];
                if (p == q) continue;
                int alpha = (int)((uint)p >> 24);
                if (Math.Abs(alpha - (int)((uint)q >> 24)) > 2) return false;
                for (int shift = 0; shift <= 16; shift += 8)
                    if (Math.Abs(((p >> shift) & 255) - ((q >> shift) & 255)) * alpha > 2 * 255) return false;
            }
        }
        return true;
    }

    // Finds the plain pixels that turn the backdrop into the finished picture.
    private static void BakeDifference(Bitmap backdrop, Bitmap finished, Bitmap result)
    {
        for (int y = 0; y < finished.Height; y++)
        {
            var row = new Rectangle(0, y, finished.Width, 1);
            int[] under = SelectionPixels.Read(backdrop, row), pixels = SelectionPixels.Read(finished, row);
            for (int x = 0; x < pixels.Length; x++)
            {
                int a = under[x], b = pixels[x];
                int underAlpha = (int)((uint)a >> 24), alpha = (int)((uint)b >> 24);
                if (a == b) { pixels[x] = 0; continue; }
                if (alpha == 255 || underAlpha == 0) continue;
                double part = (alpha - underAlpha) / (255.0 - underAlpha);
                if (part <= 0) { pixels[x] = 0; continue; }
                int rgb = 0;
                for (int shift = 0; shift <= 16; shift += 8)
                {
                    double color = (((b >> shift) & 255) * alpha - ((a >> shift) & 255) * underAlpha * (1 - part)) / (255 * part);
                    rgb |= (int)Math.Round(Math.Min(255, Math.Max(0, color))) << shift;
                }
                pixels[x] = (int)Math.Round(255 * part) << 24 | rgb;
            }
            SelectionPixels.Write(result, row, pixels);
        }
    }

    // Merges the parts of the two layers that lie outside the canvas.
    private static void MergeOverflow(Size size, System.Collections.Generic.List<EditorLayer> pair, EditorLayer merged)
    {
        var canvas = new Rectangle(Point.Empty, size);
        Rectangle extent = canvas;
        foreach (EditorLayer layer in pair)
            if (layer.Visible && layer.OverflowRaster != null)
                extent = Rectangle.Union(extent, new Rectangle(layer.OverflowLocation, layer.OverflowRaster.Size));
        if (extent == canvas) return;
        RasterTransform.Validate(extent.Size);
        var planes = new System.Collections.Generic.List<EditorLayer>();
        try
        {
            foreach (EditorLayer layer in pair)
            {
                if (!layer.Visible) continue;
                var plane = new EditorLayer("") { Blend = layer.Blend, Opacity = layer.Opacity };
                planes.Add(plane);
                Point location = Point.Empty;
                using (Bitmap full = layer.Raster == null
                    ? LayerCompositor.Render(size, new[] { Borrow(layer, LayerBlend.Normal, 100, true) })
                    : layer.OverflowRaster == null ? LayerCompositor.Clone(layer.Raster) : layer.CaptureUnclippedRaster(canvas, out location))
                    plane.Raster = CanvasPixels.Translate(full, extent.Size, new Point(location.X - extent.X, location.Y - extent.Y));
                if (layer.Raster == null || layer.Mask == null) continue;
                plane.Mask = new Bitmap(extent.Width, extent.Height, PixelFormat.Format32bppArgb);
                using (Graphics g = Graphics.FromImage(plane.Mask)) g.Clear(Color.White);
                if (layer.OverflowMask != null)
                    CopyMask(layer.OverflowMask, plane.Mask, Point.Subtract(layer.OverflowMaskLocation, new Size(extent.Location)));
                CopyMask(layer.Mask, plane.Mask, new Point(-extent.X, -extent.Y));
            }
            Bitmap outside = LayerCompositor.Render(extent.Size, planes);
            if (LayerAlphaBounds(outside, new Rectangle(-extent.X, -extent.Y, size.Width, size.Height)).IsEmpty) { outside.Dispose(); return; }
            merged.OverflowRaster = outside;
            merged.OverflowLocation = extent.Location;
        }
        finally { foreach (EditorLayer plane in planes) plane.Dispose(); }
    }

    private void MergeLayerDown()
    {
        if (!LayerEditable()) return;
        var siblings = Siblings(activeLayer);
        int index = siblings.IndexOf(activeLayer);
        if (index <= 0) return;
        EditorLayer lower = siblings[index - 1], upper = activeLayer;
        if (lower.IsLocked) { status.Text = "The layer below is locked."; return; }
        if (!ConfirmHiddenLayers(new[] { lower, upper }, "Merge layers", "Merge anyway")) return;
        SyncTextLayers();
        EditorLayer merged = CreateMergedLayer(canvasSize, siblings.GetRange(0, index - 1), lower, upper);
        merged.Name = upper.Name + " + " + lower.Name;
        merged.Parent = upper.Parent;
        siblings.RemoveAt(index);
        siblings[index - 1] = merged;
        RemoveTextReferences(lower); RemoveTextReferences(upper);
        lower.Dispose(); upper.Dispose();
        activeLayer = merged; selectedText = null; editingMask = false;
        ClearRetouchSource();
        LayerChangedNamed("Merge down");
    }

    private void FlattenLayers()
    {
        if (canvasSize.IsEmpty || !ConfirmHiddenLayers(layers, "Flatten image", "Flatten anyway")) return;
        SyncTextLayers();
        Bitmap flattened = LayerCompositor.Render(canvasSize, layers);
        CancelSelectionGesture();
        ReleaseCanvas();
        foreach (EditorLayer layer in layers) layer.Dispose();
        layers.Clear();
        textItems.Clear();
        activeLayer = new EditorLayer("Background") { Raster = flattened };
        layers.Add(activeLayer);
        selectedText = null;
        editingMask = false;
        SetSelection(null);
        ClearRetouchSource();
        LayerChangedNamed("Flatten image");
    }

    private void OpenLayerProject(string path, bool import)
    {
        using (LayerProject project = LayerProject.Open(path))
        {
            var content = new System.Collections.Generic.List<EditorLayer>(project.Layers);
            var all = new System.Collections.Generic.List<EditorLayer>(LayerCompositor.Enumerate(content));
            EditorLayer active = project.Active >= 0 && project.Active < all.Count ? all[project.Active] : all.Count == 0 ? null : all[all.Count - 1];
            AddDocument(Path.GetFileNameWithoutExtension(path), import ? null : path, project.Size, content, active, import);
            project.Layers.Clear();
        }
    }
}

internal sealed class LayerOptionsForm : StoneDialog
{
    private readonly TableLayoutPanel panel = new TableLayoutPanel { AutoSize = true, ColumnCount = 2, Dock = DockStyle.Top, Padding = new Padding(12) };
    internal LayerOptionsForm(string title)
    {
        MinimumSize = new Size(335, 0);
        Text = title; StartPosition = FormStartPosition.CenterParent; FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = ShowInTaskbar = false; AutoSize = true; AutoSizeMode = AutoSizeMode.GrowAndShrink;
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 115));
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 180));
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, FlowDirection = FlowDirection.RightToLeft, Padding = new Padding(8) };
        var ok = new Button { Text = "Apply", DialogResult = DialogResult.OK };
        var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel };
        buttons.Controls.Add(cancel); buttons.Controls.Add(ok); Controls.Add(buttons); Controls.Add(panel);
        AcceptButton = ok; CancelButton = cancel;
    }

    private T Add<T>(string label, T input) where T : Control
    {
        int row = panel.RowCount++;
        input.Dock = DockStyle.Fill;
        panel.Controls.Add(new Label { Text = label, AutoSize = true, Anchor = AnchorStyles.Left }, 0, row);
        panel.Controls.Add(input, 1, row);
        return input;
    }

    internal TextBox Input(string label, string value) { return Add(label, new TextBox { Text = value, MaxLength = 100 }); }
    internal StoneNumericUpDown Number(string label, int value, int minimum = 0, int maximum = 100)
    {
        return Add(label, new StoneNumericUpDown { Minimum = minimum, Maximum = maximum, Value = value });
    }
    internal StoneChoiceBox Choose(string label, string[] values, int index)
    {
        var input = Add(label, new StoneChoiceBox(5));
        input.Items.AddRange(values); input.SelectedIndex = index; return input;
    }
}
internal enum LayerBlend { Normal, Multiply, Screen, Overlay, Darken, Lighten, Difference, Add, SoftLight }

internal sealed class EditorLayer : IDisposable
{
    internal string Name;
    internal Bitmap Raster, Mask;
    internal Bitmap OverflowRaster;
    internal Bitmap OverflowMask;
    internal Point OverflowMaskLocation;
    internal Point OverflowLocation;
    internal TextObject Text;
    internal EditorLayer Parent;
    internal System.Collections.Generic.List<EditorLayer> Children;
    internal bool Visible = true, Locked;
    internal int Opacity = 100;
    internal LayerBlend Blend;
    internal bool IsGroup { get { return Children != null; } }
    internal bool IsLocked { get { return Locked || Parent != null && Parent.IsLocked; } }
    internal bool IsVisible { get { return Visible && (Parent == null || Parent.IsVisible); } }

    internal EditorLayer(string name) { Name = name; }

    internal Bitmap CaptureUnclippedRaster(Rectangle visibleContent, out Point location)
    {
        Rectangle original = new Rectangle(OverflowLocation, OverflowRaster.Size);
        Rectangle extent = visibleContent.IsEmpty ? original : Rectangle.Union(original, visibleContent);
        RasterTransform.Validate(extent.Size);
        location = extent.Location;
        Bitmap result = CanvasPixels.Translate(OverflowRaster, extent.Size,
            new Point(original.X - extent.X, original.Y - extent.Y));
        try
        {
            // Within the canvas, edits to the live raster take precedence over the stored pixels.
            Rectangle overlap = Rectangle.Intersect(extent, new Rectangle(Point.Empty, Raster.Size));
            if (overlap.Width > 0 && overlap.Height > 0)
                CanvasPixels.CopyRegion(Raster, overlap, result,
                    new Rectangle(overlap.X - extent.X, overlap.Y - extent.Y, overlap.Width, overlap.Height));
            return result;
        }
        catch { result.Dispose(); throw; }
    }

    internal static EditorLayer Group(string name)
    {
        return new EditorLayer(name) { Children = new System.Collections.Generic.List<EditorLayer>() };
    }
    internal EditorLayer Duplicate()
    {
        var copy = new EditorLayer(Name) { Visible = Visible, Locked = Locked, Opacity = Opacity, Blend = Blend };
        try
        {
            if (Raster != null) copy.Raster = LayerCompositor.Clone(Raster);
            if (OverflowRaster != null)
            {
                copy.OverflowRaster = LayerCompositor.Clone(OverflowRaster);
                copy.OverflowLocation = OverflowLocation;
            }
            if (Mask != null) copy.Mask = LayerCompositor.Clone(Mask);
            if (OverflowMask != null) copy.OverflowMask = LayerCompositor.Clone(OverflowMask);
            copy.OverflowMaskLocation = OverflowMaskLocation;
            if (Text != null) copy.Text = Text.Copy();
            if (Children != null)
            {
                copy.Children = new System.Collections.Generic.List<EditorLayer>();
                foreach (EditorLayer child in Children)
                {
                    EditorLayer duplicate = child.Duplicate();
                    duplicate.Parent = copy; copy.Children.Add(duplicate);
                }
            }
            return copy;
        }
        catch { copy.Dispose(); throw; }
    }
    public void Dispose()
    {
        if (Raster != null) Raster.Dispose();
        if (OverflowRaster != null) OverflowRaster.Dispose();
        if (OverflowMask != null) OverflowMask.Dispose();
        if (Mask != null) Mask.Dispose();
        if (Text != null) Text.Dispose();
        if (Children != null) foreach (EditorLayer child in Children) child.Dispose();
    }
}

internal sealed class LayerTransformView : EditorScaledForm
{
    private readonly CanvasView view;
    private readonly LayerDragPreview scene;
    private readonly Size canvas;
    private readonly Rectangle source;
    private readonly PointF[] handles = new PointF[9];
    private RectangleF board;
    private float scale, grip;
    private int drag = -1;
    private PointF start;
    private ImageMap initial;
    internal ImageMap Map { get; private set; }

    internal LayerTransformView(CanvasView view, LayerDragPreview scene, Size canvas, Rectangle source)
    {
        this.view = view; this.scene = scene; this.canvas = canvas; this.source = source;
        Text = "Transform Layer";
        Map = ImageMap.Identity;
        DoubleBuffered = true;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        Bounds = view.RectangleToScreen(view.ClientRectangle);
    }

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        Bounds = view.RectangleToScreen(view.ClientRectangle);
        grip = EditorUiLayout.Pixels(this, 5);
        Rectangle extent = Rectangle.Union(source, new Rectangle(Point.Empty, canvas));
        scale = Math.Max(.0001f, Math.Min((Width - 6 * grip) / extent.Width, (Height - 22 * grip) / extent.Height));
        scale = Math.Min(scale, (float)CanvasViewport.MaximumZoom);
        board = new RectangleF((Width - extent.Width * scale) / 2 - extent.X * scale,
            (Height - extent.Height * scale) / 2 - extent.Y * scale, canvas.Width * scale, canvas.Height * scale);
        UpdateHandles();
    }

    private PointF ImagePoint(Point p)
    {
        return new PointF((p.X - board.X) / scale, (p.Y - board.Y) / scale);
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        float next = (float)CanvasViewport.WheelZoom(scale, e.Delta);
        if (next == scale) return;
        PointF anchor = ImagePoint(e.Location);
        scale = next;
        board = new RectangleF(e.X - anchor.X * scale, e.Y - anchor.Y * scale,
            canvas.Width * scale, canvas.Height * scale);
        UpdateHandles();
    }

    private void UpdateHandles()
    {
        var corners = ImageMap.Corners(source);
        for (int i = 0; i < 4; i++)
        {
            PointF p = Map.Point(corners[i]);
            handles[i * 2] = new PointF(board.X + p.X * scale, board.Y + p.Y * scale);
        }
        for (int i = 1; i < 8; i += 2)
        {
            PointF a = handles[i - 1], b = handles[(i + 1) % 8];
            handles[i] = new PointF((a.X + b.X) / 2, (a.Y + b.Y) / 2);
        }
        double angle = Math.Atan2(Map.V[3], Map.V[0]);
        handles[8] = new PointF(handles[1].X + 6 * grip * (float)Math.Sin(angle),
            handles[1].Y - 6 * grip * (float)Math.Cos(angle));
        Invalidate();
    }

    private int Hit(Point p)
    {
        for (int i = 8; i >= 0; i--)
            if (Math.Abs(p.X - handles[i].X) <= grip * 1.4f && Math.Abs(p.Y - handles[i].Y) <= grip * 1.4f) return i;
        return ((RectangleF)source).Contains(Map.Inverse().Point(ImagePoint(p))) ? 9 : -1;
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left) return;
        drag = Hit(e.Location);
        if (drag < 0) return;
        initial = Map;
        start = ImagePoint(e.Location);
        Capture = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (drag >= 0 && Capture)
        {
            Map = DragMap(initial, source, drag, start, ImagePoint(e.Location));
            UpdateHandles();
            return;
        }
        int hit = Hit(e.Location);
        Cursor = hit < 0 ? Cursors.Default : hit == 9 ? Cursors.SizeAll : hit == 8 ? Cursors.Hand :
            hit % 4 == 0 ? Cursors.SizeNWSE : hit % 4 == 2 ? Cursors.SizeNESW :
            hit % 4 == 1 ? Cursors.SizeNS : Cursors.SizeWE;
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left || drag < 0) return;
        Map = DragMap(initial, source, drag, start, ImagePoint(e.Location));
        drag = -1;
        Capture = false;
        UpdateHandles();
    }

    internal static ImageMap DragMap(ImageMap original, Rectangle area, int handle, PointF from, PointF to)
    {
        if (from == to) return original;
        if (handle == 9) return original.Then(ImageMap.Shift(to.X - from.X, to.Y - from.Y));
        if (handle == 8)
        {
            PointF center = original.Point(area.X + area.Width / 2.0, area.Y + area.Height / 2.0);
            double angle = Math.Atan2(to.Y - center.Y, to.X - center.X) - Math.Atan2(from.Y - center.Y, from.X - center.X);
            double c = Math.Cos(angle), s = Math.Sin(angle);
            return original.Then(ImageMap.Shift(-center.X, -center.Y)).Then(ImageMap.Affine(c, -s, s, c, 0, 0))
                .Then(ImageMap.Shift(center.X, center.Y));
        }
        // Work in the layer's axes so resizing after rotation keeps the opposite handle fixed.
        ImageMap inverse = original.Inverse();
        PointF a = inverse.Point(from), b = inverse.Point(to);
        int x = handle == 1 || handle == 5 ? 0 : handle >= 2 && handle <= 4 ? 1 : -1;
        int y = handle == 3 || handle == 7 ? 0 : handle <= 2 ? -1 : 1;
        double w = area.Width * Math.Sqrt(original.V[0] * original.V[0] + original.V[3] * original.V[3]);
        double h = area.Height * Math.Sqrt(original.V[1] * original.V[1] + original.V[4] * original.V[4]);
        double sx = 1 + x * (b.X - a.X) / area.Width, sy = 1 + y * (b.Y - a.Y) / area.Height;
        if (x != 0 && y != 0)
            sx = sy = Math.Max(1 / Math.Min(w, h), (sx * w * w + sy * h * h) / (w * w + h * h));
        else { sx = Math.Max(1 / w, sx); sy = Math.Max(1 / h, sy); }
        if (w * sx > 32768 || h * sy > 32768) return original;
        return ImageMap.Affine(sx, 0, 0, sy, (1 - sx) * (x > 0 ? area.Left : area.Right),
            (1 - sy) * (y > 0 ? area.Top : area.Bottom)).Then(original);
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keys)
    {
        if (keys == Keys.Enter || keys == Keys.Escape)
        {
            DialogResult = keys == Keys.Enter ? DialogResult.OK : DialogResult.Cancel;
            return true;
        }
        return base.ProcessCmdKey(ref msg, keys);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        EditorTheme.PaintSurface(this, g, ClientRectangle, EditorTheme.Canvas);
        view.PaintTransformBackground(g, board);
        g.PixelOffsetMode = PixelOffsetMode.Half;
        g.InterpolationMode = InterpolationMode.NearestNeighbor;
        scene.Paint(g, board, Map);
        g.PixelOffsetMode = PixelOffsetMode.Default;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var corners = new[] { handles[0], handles[2], handles[4], handles[6] };
        float line = EditorUiLayout.ScaleOf(this);
        using (var outline = new Pen(Color.FromArgb(190, Color.Black), 3 * line))
        using (var edge = new Pen(EditorTheme.Ink, line))
        using (var fill = new SolidBrush(EditorTheme.Input))
        {
            foreach (Pen pen in new[] { outline, edge })
            {
                g.DrawPolygon(pen, corners);
                g.DrawLine(pen, handles[1], handles[8]);
            }
            for (int i = 0; i < handles.Length; i++)
            {
                var r = Rectangle.Round(new RectangleF(handles[i].X - grip, handles[i].Y - grip, grip * 2, grip * 2));
                if (i == 8) { g.FillEllipse(fill, r); g.DrawEllipse(edge, r); }
                else { g.FillRectangle(fill, r); g.DrawRectangle(edge, r); }
            }
        }
        double width = source.Width * Math.Sqrt(Map.V[0] * Map.V[0] + Map.V[3] * Map.V[3]);
        double height = source.Height * Math.Sqrt(Map.V[1] * Map.V[1] + Map.V[4] * Map.V[4]);
        string hint = string.Format("{0:0} × {1:0} px     •     Zoom {2:0.##}%     •     Enter to apply     •     Esc to cancel",
            width, height, scale * 100);
        TextRenderer.DrawText(g, hint, Font,
            new Rectangle(0, Height - Font.Height - (int)(2 * grip), Width, Font.Height + (int)grip), EditorTheme.Ink,
            EditorTheme.Canvas, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
    }
}

internal sealed class LayerDragPreview : IDisposable
{
    private readonly Size canvas, previewSize;
    private readonly List<EditorLayer> stack;
    private readonly EditorLayer moving;
    private readonly bool split;
    private Bitmap below, layer, above, composite;
    private Point renderedOffset;
    private ImageMap renderedTransform;
    private RectangleF layerCoverage;
    private RectangleF layerPlacement;
    internal PointF Offset;

    internal LayerDragPreview(Size size, List<EditorLayer> layers, EditorLayer active)
    {
        canvas = size;
        double scale = Math.Min(1, 1200.0 / Math.Max(size.Width, size.Height));
        previewSize = new Size(Math.Max(1, (int)Math.Round(size.Width * scale)), Math.Max(1, (int)Math.Round(size.Height * scale)));
        stack = layers;
        moving = active;
        int index = stack.IndexOf(moving);
        split = index >= 0 && stack.TrueForAll(item => !item.Visible || item.Blend == LayerBlend.Normal);
        if (!split) return;
        try
        {
            if (index > 0) below = LayerCompositor.Render(canvas, stack.GetRange(0, index), outputSize: previewSize);
            layerPlacement = new RectangleF(PointF.Empty, canvas);
            if (moving.OverflowRaster != null && moving.Mask == null)
            {
                Point location;
                using (Bitmap full = moving.CaptureUnclippedRaster(SindriWindow.LayerAlphaBounds(moving.Raster), out location))
                {
                    layerPlacement = new RectangleF(location, full.Size);
                    double fullScale = Math.Min(scale, 1200.0 / Math.Max(full.Width, full.Height));
                    var scaled = new Size(Math.Max(1, (int)Math.Round(full.Width * fullScale)),
                        Math.Max(1, (int)Math.Round(full.Height * fullScale)));
                    var source = new EditorLayer(moving.Name) { Raster = full, Visible = moving.Visible, Opacity = moving.Opacity };
                    layer = LayerCompositor.Render(full.Size, new[] { source }, outputSize: scaled);
                }
            }
            else layer = LayerCompositor.Render(canvas, new[] { moving }, outputSize: previewSize);
            Rectangle content = SindriWindow.LayerAlphaBounds(layer);
            if (!content.IsEmpty)
            {
                float sx = layerPlacement.Width / layer.Width, sy = layerPlacement.Height / layer.Height;
                layerCoverage = new RectangleF(layerPlacement.X + content.X * sx, layerPlacement.Y + content.Y * sy,
                    content.Width * sx, content.Height * sy);
            }
            if (index < stack.Count - 1)
                above = LayerCompositor.Render(canvas, stack.GetRange(index + 1, stack.Count - index - 1), outputSize: previewSize);
        }
        catch { Dispose(); throw; }
    }

    internal RectangleF DamageAt(PointF offset)
    {
        if (!split) return new RectangleF(PointF.Empty, canvas);
        RectangleF damage = layerCoverage;
        if (!damage.IsEmpty) damage.Offset(offset);
        return damage;
    }

    internal void Paint(Graphics graphics, RectangleF bounds, ImageMap transform = null)
    {
        GraphicsState state = graphics.Save();
        try
        {
            graphics.SetClip(bounds, CombineMode.Intersect);
            if (!split)
            {
                var rasterOffset = Point.Round(Offset);
                if (composite == null || rasterOffset != renderedOffset || transform != renderedTransform)
                {
                    Bitmap next = LayerCompositor.Render(canvas, stack, outputSize: previewSize, movingLayer: moving,
                        moveOffset: rasterOffset, previewTransform: transform);
                    renderedTransform = transform;
                    if (composite != null) composite.Dispose();
                    composite = next;
                    renderedOffset = rasterOffset;
                }
                Draw(graphics, composite, bounds);
                return;
            }
            Draw(graphics, below, bounds);
            float sx = bounds.Width / canvas.Width, sy = bounds.Height / canvas.Height;
            var position = new RectangleF(bounds.X + (layerPlacement.X + Offset.X) * sx,
                bounds.Y + (layerPlacement.Y + Offset.Y) * sy, layerPlacement.Width * sx, layerPlacement.Height * sy);
            if (transform == null) Draw(graphics, layer, position);
            else DrawMapped(graphics, layer, layerPlacement, transform, bounds, canvas);
            Draw(graphics, above, bounds);
        }
        finally { graphics.Restore(state); }
    }

    internal static void DrawMapped(Graphics graphics, Bitmap bitmap, RectangleF placement, ImageMap map,
        RectangleF bounds, Size canvas)
    {
        var points = ImageMap.Corners(placement);
        for (int i = 0; i < points.Length; i++)
        {
            PointF p = map.Point(points[i]);
            points[i] = new PointF(bounds.Left + p.X * bounds.Width / canvas.Width,
                bounds.Top + p.Y * bounds.Height / canvas.Height);
        }
        graphics.DrawImage(bitmap, new[] { points[0], points[1], points[3] },
            new RectangleF(PointF.Empty, bitmap.Size), GraphicsUnit.Pixel);
    }

    private static void Draw(Graphics graphics, Bitmap bitmap, RectangleF bounds)
    {
        if (bitmap == null) return;
        CanvasView.DrawClippedRaster(graphics, bitmap, bounds, cropSource: true);
    }

    public void Dispose()
    {
        if (below != null) below.Dispose();
        if (layer != null) layer.Dispose();
        if (above != null) above.Dispose();
        if (composite != null) composite.Dispose();
    }
}

internal sealed class OpenCvLiveWire : IDisposable
{
    private const string Library = "OpenCvSharpExtern.dll";
    private const int Bgr24 = 16; // CV_8UC3
    private static readonly object RuntimeLock = new object();
    private static IntPtr runtime;
    private IntPtr scissors, contour, output;
    private readonly Size sourceSize, mapSize;

    internal static Bitmap Snapshot(Bitmap source)
    {
        const int maxSide = 1024;
        double scale = Math.Min(1, (double)maxSide / Math.Max(source.Width, source.Height));
        var size = new Size(Math.Max(1, (int)Math.Round(source.Width * scale)),
            Math.Max(1, (int)Math.Round(source.Height * scale)));
        var snapshot = new Bitmap(size.Width, size.Height, PixelFormat.Format24bppRgb);
        try
        {
            using (Graphics graphics = Graphics.FromImage(snapshot))
            {
                graphics.Clear(Color.Gray);
                graphics.InterpolationMode = InterpolationMode.Bilinear;
                lock (source)
                    graphics.DrawImage(source, new Rectangle(Point.Empty, size),
                        new Rectangle(Point.Empty, source.Size), GraphicsUnit.Pixel);
            }
            return snapshot;
        }
        catch { snapshot.Dispose(); throw; }
    }

    internal OpenCvLiveWire(Bitmap image, Size sourceSize, string installationFolder)
    {
        this.sourceSize = sourceSize;
        mapSize = image.Size;
        lock (RuntimeLock)
            if (runtime == IntPtr.Zero) runtime = LoadRuntime(installationFolder);
        IntPtr mat = IntPtr.Zero, input = IntPtr.Zero;
        BitmapData data = image.LockBits(new Rectangle(Point.Empty, image.Size), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
        try
        {
            Check(CreateScissors(out scissors));
            Check(CreateImage(image.Height, image.Width, Bgr24, data.Scan0, new UIntPtr((uint)data.Stride), out mat));
            Check(CreateInput(mat, out input));
            Check(ApplyImage(scissors, input));
            Check(CreateMat(out contour));
            Check(CreateOutput(contour, out output));
        }
        catch { Dispose(); throw; }
        finally
        {
            if (input != IntPtr.Zero) DeleteInput(input);
            if (mat != IntPtr.Zero) DeleteMat(mat);
            image.UnlockBits(data);
        }
    }

    internal Point MapPoint(Point pixel)
    {
        return new Point(
            Math.Min(mapSize.Width - 1, (int)((pixel.X + .5) * mapSize.Width / sourceSize.Width)),
            Math.Min(mapSize.Height - 1, (int)((pixel.Y + .5) * mapSize.Height / sourceSize.Height)));
    }

    internal PointF CanvasPoint(Point pixel)
    {
        return new PointF((pixel.X + .5f) * sourceSize.Width / mapSize.Width,
            (pixel.Y + .5f) * sourceSize.Height / mapSize.Height);
    }

    internal void BuildMap(Point anchor) { Check(Build(scissors, anchor)); }

    internal PointF[] Trace(Point target)
    {
        Check(GetContour(scissors, target, output, 0));
        UIntPtr total;
        Check(MatTotal(contour, out total));
        int count = checked((int)total.ToUInt64());
        if (count < 1 || count > mapSize.Width * mapSize.Height)
            throw new InvalidOperationException("OpenCV returned an invalid Magnetic Lasso path.");
        IntPtr pixels;
        Check(MatData(contour, out pixels));
        var coordinates = new int[count * 2];
        Marshal.Copy(pixels, coordinates, 0, coordinates.Length);
        var points = new PointF[count];
        for (int i = 0; i < count; i++)
            points[i] = CanvasPoint(new Point(coordinates[i * 2], coordinates[i * 2 + 1]));
        return points;
    }

    public void Dispose()
    {
        if (output != IntPtr.Zero) { DeleteOutput(output); output = IntPtr.Zero; }
        if (contour != IntPtr.Zero) { DeleteMat(contour); contour = IntPtr.Zero; }
        if (scissors != IntPtr.Zero) { DeleteScissors(scissors); scissors = IntPtr.Zero; }
    }

    private static IntPtr LoadRuntime(string root)
    {
        if (!Environment.Is64BitProcess)
            throw new InvalidOperationException("Magnetic Lasso requires the 64-bit Windows version of Sindri.");
        string path = Path.Combine(root, ".sindri-checkout", "native", "opencv", Library);
        if (!File.Exists(path)) path = Path.Combine(root, "native", "opencv", Library);
        if (!File.Exists(path)) throw new FileNotFoundException("The Magnetic Lasso OpenCV runtime is missing.", path);
        // Search the trusted runtime folder and Windows System32 for native dependencies.
        IntPtr handle = LoadLibraryEx(path, IntPtr.Zero, 0x00000100 | 0x00000800);
        if (handle == IntPtr.Zero)
            throw new InvalidOperationException("Magnetic Lasso could not load OpenCV. Install the Microsoft Visual C++ x64 Redistributable (Windows error " +
                Marshal.GetLastWin32Error() + ").");
        return handle;
    }

    private static void Check(int result)
    {
        if (result != 0) throw new InvalidOperationException("OpenCV could not calculate the Magnetic Lasso path (error " + result + ").");
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadLibraryEx(string path, IntPtr reserved, uint flags);
    [DllImport(Library, EntryPoint = "imgproc_segmentation_IntelligentScissorsMB_new", CallingConvention = CallingConvention.Cdecl)]
    private static extern int CreateScissors(out IntPtr obj);
    [DllImport(Library, EntryPoint = "imgproc_segmentation_IntelligentScissorsMB_delete", CallingConvention = CallingConvention.Cdecl)]
    private static extern int DeleteScissors(IntPtr obj);
    [DllImport(Library, EntryPoint = "imgproc_segmentation_IntelligentScissorsMB_applyImage", CallingConvention = CallingConvention.Cdecl)]
    private static extern int ApplyImage(IntPtr obj, IntPtr input);
    [DllImport(Library, EntryPoint = "imgproc_segmentation_IntelligentScissorsMB_buildMap", CallingConvention = CallingConvention.Cdecl)]
    private static extern int Build(IntPtr obj, Point source);
    [DllImport(Library, EntryPoint = "imgproc_segmentation_IntelligentScissorsMB_getContour", CallingConvention = CallingConvention.Cdecl)]
    private static extern int GetContour(IntPtr obj, Point target, IntPtr output, int backward);
    [DllImport(Library, EntryPoint = "core_Mat_new1", CallingConvention = CallingConvention.Cdecl)]
    private static extern int CreateMat(out IntPtr mat);
    [DllImport(Library, EntryPoint = "core_Mat_new8", CallingConvention = CallingConvention.Cdecl)]
    private static extern int CreateImage(int rows, int columns, int type, IntPtr data, UIntPtr stride, out IntPtr mat);
    [DllImport(Library, EntryPoint = "core_Mat_delete", CallingConvention = CallingConvention.Cdecl)]
    private static extern int DeleteMat(IntPtr mat);
    [DllImport(Library, EntryPoint = "core_Mat_total1", CallingConvention = CallingConvention.Cdecl)]
    private static extern int MatTotal(IntPtr mat, out UIntPtr count);
    [DllImport(Library, EntryPoint = "core_Mat_data", CallingConvention = CallingConvention.Cdecl)]
    private static extern int MatData(IntPtr mat, out IntPtr data);
    [DllImport(Library, EntryPoint = "core_InputArray_new_byMat", CallingConvention = CallingConvention.Cdecl)]
    private static extern int CreateInput(IntPtr mat, out IntPtr input);
    [DllImport(Library, EntryPoint = "core_InputArray_delete", CallingConvention = CallingConvention.Cdecl)]
    private static extern int DeleteInput(IntPtr input);
    [DllImport(Library, EntryPoint = "core_OutputArray_new_byMat", CallingConvention = CallingConvention.Cdecl)]
    private static extern int CreateOutput(IntPtr mat, out IntPtr output);
    [DllImport(Library, EntryPoint = "core_OutputArray_delete", CallingConvention = CallingConvention.Cdecl)]
    private static extern int DeleteOutput(IntPtr output);
}

internal static class LayerCompositor
{
    internal static Bitmap Clone(Bitmap bitmap)
    {
        lock (bitmap) return bitmap.Clone(new Rectangle(Point.Empty, bitmap.Size), PixelFormat.Format32bppArgb);
    }

    internal static System.Collections.Generic.IEnumerable<EditorLayer> Enumerate(System.Collections.Generic.IEnumerable<EditorLayer> layers)
    {
        foreach (EditorLayer layer in layers)
        {
            yield return layer;
            if (layer.Children != null)
                foreach (EditorLayer child in Enumerate(layer.Children)) yield return child;
        }
    }

    internal static Bitmap Render(Size inputSize, System.Collections.Generic.IEnumerable<EditorLayer> layers,
        EditorLayer replacementLayer = null, Bitmap replacement = null, bool maskReplacement = false, Size outputSize = default(Size),
        System.Threading.CancellationToken cancellation = default(System.Threading.CancellationToken), Rectangle region = default(Rectangle),
        EditorLayer movingLayer = null, Point moveOffset = default(Point), ImageMap previewTransform = null)
    {
        bool regional = !region.IsEmpty;
        Size size = regional ? region.Size : outputSize.IsEmpty ? inputSize : outputSize;
        var result = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppArgb);
        try
        {
            foreach (EditorLayer layer in layers)
            {
                cancellation.ThrowIfCancellationRequested();
                if (!layer.Visible || layer.Opacity <= 0) continue;
                Bitmap raster = layer.Raster, scratch = null, scaledRaster = null, scaledMask = null;
                Bitmap movedRaster = null, movedMask = null;
                try
                {
                    if (layer.Children != null)
                        raster = scratch = Render(inputSize, layer.Children, replacementLayer, replacement, maskReplacement, size, cancellation, region, movingLayer, moveOffset, previewTransform);
                    else if (layer.Text != null)
                    {
                        scratch = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppArgb);
                        using (Graphics g = Graphics.FromImage(scratch))
                        {
                            if (regional) g.TranslateTransform(-region.X, -region.Y);
                            else g.ScaleTransform((float)size.Width / inputSize.Width, (float)size.Height / inputSize.Height);
                            TextProject.Render(g, new[] { layer.Text });
                        }
                        raster = scratch;
                    }
                    else if (layer == replacementLayer && !maskReplacement) raster = replacement;
                    if (raster == null) continue;
                    Bitmap mask = layer == replacementLayer && maskReplacement ? replacement : layer.Mask;
                    if (regional && scratch == null && raster.Size != size) scaledRaster = CropPlane(raster, inputSize, region);
                    else lock (raster)
                        if (raster.Size != size) scaledRaster = ImageFiles.Resize(raster, size.Width, size.Height);
                    if (scaledRaster != null) raster = scaledRaster;
                    if (mask != null)
                    {
                        if (regional && mask.Size != size) scaledMask = CropPlane(mask, inputSize, region);
                        else lock (mask)
                            if (mask.Size != size) scaledMask = ImageFiles.Resize(mask, size.Width, size.Height);
                        if (scaledMask != null) mask = scaledMask;
                    }
                    if (movingLayer == layer && previewTransform != null)
                    {
                        RectangleF placement = new RectangleF(PointF.Empty, inputSize);
                        var output = new RectangleF(PointF.Empty, size);
                        movedRaster = new Bitmap(size.Width, size.Height);
                        lock (raster) using (Graphics g = Graphics.FromImage(movedRaster))
                            LayerDragPreview.DrawMapped(g, raster, placement, previewTransform, output, inputSize);
                        raster = movedRaster;
                        if (mask != null)
                        {
                            movedMask = new Bitmap(size.Width, size.Height);
                            lock (mask) using (Graphics g = Graphics.FromImage(movedMask))
                                LayerDragPreview.DrawMapped(g, mask, placement, previewTransform, output, inputSize);
                            mask = movedMask;
                        }
                    }
                    else if (movingLayer == layer && moveOffset != Point.Empty)
                    {
                        var scaledOffset = new Point((int)Math.Round((double)moveOffset.X * size.Width / inputSize.Width),
                            (int)Math.Round((double)moveOffset.Y * size.Height / inputSize.Height));
                        lock (raster) movedRaster = CanvasPixels.Translate(raster, size, scaledOffset);
                        raster = movedRaster;
                        if (mask != null)
                        {
                            lock (mask) movedMask = CanvasPixels.Translate(mask, size, scaledOffset);
                            mask = movedMask;
                        }
                    }
                    lock (raster)
                    {
                        cancellation.ThrowIfCancellationRequested();
                        if (layer.Blend == LayerBlend.Normal && layer.Opacity == 100 && mask == null)
                        {
                            DrawPixels(result, raster);
                        }
                        else if (mask == null) Composite(result, raster, null, layer.Opacity, layer.Blend, cancellation);
                        else lock (mask) Composite(result, raster, mask, layer.Opacity, layer.Blend, cancellation);
                    }
                }
                finally
                {
                    if (scratch != null) scratch.Dispose();
                    if (scaledRaster != null) scaledRaster.Dispose();
                    if (scaledMask != null) scaledMask.Dispose();
                    if (movedRaster != null) movedRaster.Dispose();
                    if (movedMask != null) movedMask.Dispose();
                }
            }
            return result;
        }
        catch { result.Dispose(); throw; }
    }

    // A picture's own DPI must not change how many pixels it covers.
    private static void DrawPixels(Bitmap target, Bitmap image)
    {
        using (Graphics g = Graphics.FromImage(target))
        {
            g.InterpolationMode = InterpolationMode.NearestNeighbor;
            g.PixelOffsetMode = PixelOffsetMode.Half;
            g.DrawImage(image, new Rectangle(Point.Empty, target.Size), 0, 0, image.Width, image.Height, GraphicsUnit.Pixel);
        }
    }

    private static Bitmap CropPlane(Bitmap bitmap, Size canvas, Rectangle region)
    {
        lock (bitmap)
        {
            if (bitmap.Size == canvas) return bitmap.Clone(region, PixelFormat.Format32bppArgb);
            using (Bitmap resized = ImageFiles.Resize(bitmap, canvas.Width, canvas.Height))
                return resized.Clone(region, PixelFormat.Format32bppArgb);
        }
    }

    private static void Composite(Bitmap target, Bitmap image, Bitmap mask, int opacity, LayerBlend blend,
        System.Threading.CancellationToken cancellation)
    {
        Rectangle bounds = new Rectangle(Point.Empty, target.Size);
        BitmapData under = target.LockBits(bounds, ImageLockMode.ReadWrite, PixelFormat.Format32bppArgb);
        try
        {
            BitmapData over = image.LockBits(bounds, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                // The raster and mask can refer to the same plane. Reuse its native read lock.
                bool sharedPlane = ReferenceEquals(image, mask);
                BitmapData stencil = sharedPlane ? over : mask == null ? null :
                    mask.LockBits(bounds, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                try { CompositeRows(bounds.Size, under, over, stencil, opacity, blend, cancellation); }
                finally { if (stencil != null && !sharedPlane) mask.UnlockBits(stencil); }
            }
            finally { image.UnlockBits(over); }
        }
        finally { target.UnlockBits(under); }
    }

    private static void CompositeRows(Size size, BitmapData under, BitmapData over, BitmapData stencil,
        int opacity, LayerBlend mode, System.Threading.CancellationToken cancellation)
    {
        IntPtr underStart = under.Scan0, overStart = over.Scan0, maskStart = stencil == null ? IntPtr.Zero : stencil.Scan0;
        int underStride = under.Stride, overStride = over.Stride, maskStride = stencil == null ? 0 : stencil.Stride;
        double fraction = opacity / 100.0;
        double[] blends = BlendLookup[(int)mode].Value;
        int width = size.Width;
        var options = PixelWork.Options(width, size.Height, cancellation);
        System.Threading.Tasks.Parallel.For(0, size.Height, options,
            () => new[] { new int[width], new int[width], stencil == null ? null : new int[width] },
            (y, loop, rows) =>
            {
                int[] bottom = rows[0], top = rows[1], mask = rows[2];
                IntPtr line = IntPtr.Add(underStart, y * underStride);
                Marshal.Copy(line, bottom, 0, width);
                Marshal.Copy(IntPtr.Add(overStart, y * overStride), top, 0, width);
                if (mask != null) Marshal.Copy(IntPtr.Add(maskStart, y * maskStride), mask, 0, width);
                for (int i = 0; i < width; i++)
                {
                    int s = top[i], b = bottom[i];
                    double sa = ((uint)s >> 24) / 255.0 * fraction;
                    if (mask != null)
                    {
                        int m = mask[i];
                        sa *= ((uint)m >> 24) * (.2126 * ((m >> 16) & 255) + .7152 * ((m >> 8) & 255) + .0722 * (m & 255)) / 65025;
                    }
                    if (sa == 0) continue;
                    int backdropAlpha = (int)((uint)b >> 24);
                    if (backdropAlpha == 0)
                    {
                        bottom[i] = Byte(sa) << 24 | (s & 0xFFFFFF);
                        continue;
                    }
                    double remaining = 1 - sa, ba = backdropAlpha / 255.0;
                    double outAlpha = sa + ba * remaining;
                    int rgb = 0;
                    for (int shift = 0; shift <= 16; shift += 8)
                    {
                        int src = (s >> shift) & 255, dst = (b >> shift) & 255;
                        double blended = blends[(dst << 8) | src];
                        double channel = backdropAlpha == 255
                            ? dst * remaining + blended * sa
                            : (src * sa * (1 - ba) + dst * ba * remaining + blended * sa * ba) / outAlpha;
                        rgb |= (int)Math.Round(channel) << shift;
                    }
                    bottom[i] = Byte(outAlpha) << 24 | rgb;
                }
                Marshal.Copy(bottom, 0, line, width);
                return rows;
            }, rows => { });
    }

    private static readonly Lazy<double[]>[] BlendLookup = CreateBlendLookups();

    private static Lazy<double[]>[] CreateBlendLookups()
    {
        var modes = (LayerBlend[])Enum.GetValues(typeof(LayerBlend));
        var tables = new Lazy<double[]>[modes.Length];
        foreach (LayerBlend mode in modes)
        {
            LayerBlend captured = mode;
            tables[(int)mode] = new Lazy<double[]>(() =>
            {
                var table = new double[65536];
                for (int background = 0; background < 256; background++)
                    for (int source = 0; source < 256; source++)
                        table[(background << 8) | source] = 255 * Blend(background / 255.0, source / 255.0, captured);
                return table;
            });
        }
        return tables;
    }

    private static int Byte(double normalized) { return (int)Math.Round(255 * Math.Min(1, Math.Max(0, normalized))); }

    internal static double Blend(double b, double s, LayerBlend mode)
    {
        switch (mode)
        {
            case LayerBlend.Multiply: return b * s;
            case LayerBlend.Screen: return b + s - b * s;
            case LayerBlend.Overlay: return b <= .5 ? 2 * b * s : 1 - 2 * (1 - b) * (1 - s);
            case LayerBlend.Darken: return Math.Min(b, s);
            case LayerBlend.Lighten: return Math.Max(b, s);
            case LayerBlend.Difference: return Math.Abs(b - s);
            case LayerBlend.Add: return Math.Min(1, b + s);
            case LayerBlend.SoftLight:
                double d = b <= .25 ? ((16 * b - 12) * b + 4) * b : Math.Sqrt(b);
                return s <= .5 ? b - (1 - 2 * s) * b * (1 - b) : b + (2 * s - 1) * (d - b);
            default: return s;
        }
    }
}

internal sealed class LayerProject : IDisposable
{
    private const string Signature = "SindriLayerProject1";
    private const string RecoverySignature = "SindriRecovery1";
    internal string RecoveryTitle, RecoverySource;
    internal Size Size;
    internal int Active;
    internal readonly System.Collections.Generic.List<EditorLayer> Layers = new System.Collections.Generic.List<EditorLayer>();

    internal static bool IsLayered(string path)
    {
        using (var reader = new BinaryReader(File.OpenRead(path))) return reader.ReadString() == Signature;
    }

    internal static void Save(string path, Size size, System.Collections.Generic.List<EditorLayer> layers, EditorLayer active, string recoveryTitle = null, string recoverySource = null)
    {
        // Packing the pictures takes nearly all the time, so all processors share it.
        var pictures = new List<Bitmap>();
        foreach (EditorLayer layer in LayerCompositor.Enumerate(layers))
            foreach (Bitmap bitmap in new[] { layer.Mask, layer.OverflowMask, layer.Raster, layer.OverflowRaster })
                if (bitmap != null && !pictures.Contains(bitmap)) pictures.Add(bitmap);
        var packed = new System.Collections.Concurrent.ConcurrentDictionary<Bitmap, byte[]>();
        System.Threading.Tasks.Parallel.ForEach(pictures, bitmap =>
        {
            using (var buffer = new MemoryStream())
            using (var writer = new BinaryWriter(buffer))
            {
                WriteBitmap(writer, bitmap);
                packed[bitmap] = buffer.ToArray();
            }
        });
        ImageFiles.WriteAtomically(path, temporary =>
        {
            using (var writer = new BinaryWriter(File.Create(temporary)))
            {
                writer.Write(recoveryTitle == null ? Signature : RecoverySignature);
                if (recoveryTitle != null) { writer.Write(recoveryTitle); writer.Write(recoverySource ?? ""); }
                writer.Write(size.Width); writer.Write(size.Height);
                var all = new System.Collections.Generic.List<EditorLayer>(LayerCompositor.Enumerate(layers));
                writer.Write(all.IndexOf(active));
                WriteLayers(writer, layers, (output, bitmap) => output.Write(packed[bitmap]));
            }
        });
    }

    internal static void WriteLayers(BinaryWriter writer, List<EditorLayer> layers, Action<BinaryWriter, Bitmap> writeBitmap = null)
    {
        writer.Write(layers.Count);
        foreach (EditorLayer layer in layers)
        {
            writer.Write(layer.Name); writer.Write(layer.Visible); writer.Write(layer.Locked);
            writer.Write(layer.Opacity); writer.Write((int)layer.Blend);
            writer.Write(layer.Mask != null);
            if (layer.Mask != null) (writeBitmap ?? WriteBitmap)(writer, layer.Mask);
            byte kind = (byte)(layer.IsGroup ? 2 : layer.Text != null ? 1 : layer.OverflowRaster != null ? 3 : 0);
            // Bit 2 extends any layer kind with the off-canvas portion of its mask.
            writer.Write((byte)(kind | (layer.OverflowMask == null ? 0 : 4)));
            if (layer.OverflowMask != null)
            {
                writer.Write(layer.OverflowMaskLocation.X); writer.Write(layer.OverflowMaskLocation.Y);
                writer.Write(layer.OverflowMask.Width); writer.Write(layer.OverflowMask.Height);
                (writeBitmap ?? WriteBitmap)(writer, layer.OverflowMask);
            }
            if (kind == 2) WriteLayers(writer, layer.Children, writeBitmap);
            else if (kind == 1) WriteText(writer, layer.Text);
            else
            {
                (writeBitmap ?? WriteBitmap)(writer, layer.Raster);
                if (kind == 3)
                {
                    writer.Write(layer.OverflowLocation.X); writer.Write(layer.OverflowLocation.Y);
                    writer.Write(layer.OverflowRaster.Width); writer.Write(layer.OverflowRaster.Height);
                    (writeBitmap ?? WriteBitmap)(writer, layer.OverflowRaster);
                }
            }
        }
    }

    internal static void WriteBitmap(BinaryWriter writer, Bitmap bitmap)
    {
        using (var png = new MemoryStream())
        {
            lock (bitmap) bitmap.Save(png, ImageFormat.Png);
            writer.Write(checked((int)png.Length));
            writer.Write(png.GetBuffer(), 0, (int)png.Length);
        }
    }

    private static void WriteText(BinaryWriter writer, TextObject item)
    {
        writer.Write(item.Value); writer.Write(item.Family);
        writer.Write(item.X); writer.Write(item.Y); writer.Write(item.Width); writer.Write(item.Size);
        writer.Write(item.Angle); writer.Write(item.Outline); writer.Write(item.Shadow);
        writer.Write((int)item.Style); writer.Write((int)item.Alignment); writer.Write(item.Color.ToArgb());
        item.SaveTransform(writer);
    }

    internal static LayerProject Open(string path)
    {
        var result = new LayerProject();
        try
        {
            using (var reader = new BinaryReader(File.OpenRead(path)))
            {
                string signature = reader.ReadString();
                if (signature == RecoverySignature)
                {
                    result.RecoveryTitle = reader.ReadString();
                    string original = reader.ReadString();
                    result.RecoverySource = original.Length == 0 ? null : original;
                }
                else if (signature != Signature) throw new InvalidDataException("This is not a layered Sindri project.");
                result.Size = new Size(reader.ReadInt32(), reader.ReadInt32());
                RasterTransform.Validate(result.Size);
                result.Active = reader.ReadInt32();
                int remaining = 10000;
                ReadLayers(reader, result.Size, result.Layers, null, ref remaining, 0);
                if (reader.BaseStream.Position != reader.BaseStream.Length)
                    throw new InvalidDataException("Unexpected data after the layer stack.");
            }
            return result;
        }
        catch { result.Dispose(); throw; }
    }

    internal static void ReadLayers(BinaryReader reader, Size size, List<EditorLayer> layers,
        EditorLayer parent, ref int remaining, int depth, Func<BinaryReader, Size, Bitmap> readBitmap = null)
    {
        int count = reader.ReadInt32();
        if (count < 0 || count > remaining || depth > 64) throw new InvalidDataException("Invalid layer hierarchy.");
        for (int i = 0; i < count; i++)
        {
            if (--remaining < 0) throw new InvalidDataException("Too many layers.");
            var layer = new EditorLayer(reader.ReadString()) { Parent = parent, Visible = reader.ReadBoolean(),
                Locked = reader.ReadBoolean(), Opacity = reader.ReadInt32(), Blend = (LayerBlend)reader.ReadInt32() };
            layers.Add(layer);
            if (layer.Opacity < 0 || layer.Opacity > 100 || !Enum.IsDefined(typeof(LayerBlend), layer.Blend))
                throw new InvalidDataException("Invalid layer properties.");
            if (reader.ReadBoolean()) layer.Mask = (readBitmap ?? ReadBitmap)(reader, size);
            int kind = reader.ReadByte();
            if ((kind & 4) != 0)
            {
                if (layer.Mask == null) throw new InvalidDataException("Missing layer mask.");
                layer.OverflowMaskLocation = new Point(reader.ReadInt32(), reader.ReadInt32());
                Size maskSize = new Size(reader.ReadInt32(), reader.ReadInt32());
                RasterTransform.Validate(maskSize);
                layer.OverflowMask = (readBitmap ?? ReadBitmap)(reader, maskSize);
                kind &= ~4;
            }
            switch (kind)
            {
                case 0: layer.Raster = (readBitmap ?? ReadBitmap)(reader, size); break;
                case 3:
                    layer.Raster = (readBitmap ?? ReadBitmap)(reader, size);
                    layer.OverflowLocation = new Point(reader.ReadInt32(), reader.ReadInt32());
                    var overflowSize = new Size(reader.ReadInt32(), reader.ReadInt32());
                    RasterTransform.Validate(overflowSize);
                    layer.OverflowRaster = (readBitmap ?? ReadBitmap)(reader, overflowSize);
                    break;
                case 1: layer.Text = ReadText(reader); break;
                case 2:
                    layer.Children = new System.Collections.Generic.List<EditorLayer>();
                    ReadLayers(reader, size, layer.Children, layer, ref remaining, depth + 1, readBitmap);
                    break;
                default: throw new InvalidDataException("Unrecognized layer type.");
            }
        }
    }

    internal static Bitmap ReadBitmap(BinaryReader reader, Size size)
    {
        int count = reader.ReadInt32();
        if (count <= 0 || count > reader.BaseStream.Length - reader.BaseStream.Position)
            throw new InvalidDataException("Invalid layer image length.");
        using (var stream = new MemoryStream(reader.ReadBytes(count), false))
        {
            Bitmap bitmap = ImageFiles.Decode(stream);
            if (bitmap.Size == size) return bitmap;
            bitmap.Dispose();
            throw new InvalidDataException("Layer dimensions differ from the canvas.");
        }
    }

    private static TextObject ReadText(BinaryReader reader)
    {
        var item = new TextObject { Value = reader.ReadString(), Family = reader.ReadString(),
            X = reader.ReadSingle(), Y = reader.ReadSingle(), Width = reader.ReadSingle(), Size = reader.ReadSingle(),
            Angle = reader.ReadSingle(), Outline = reader.ReadSingle(), Shadow = reader.ReadSingle(),
            Style = (FontStyle)(reader.ReadInt32() & 7), Alignment = (StringAlignment)reader.ReadInt32(), Color = Color.FromArgb(reader.ReadInt32()) };
        if (item.Value.Length > 20000 || string.IsNullOrWhiteSpace(item.Value) || item.Family.Length > 255 ||
            !TextObject.ValidCoordinate(item.X) || !TextObject.ValidCoordinate(item.Y) ||
            !TextObject.ValidCoordinate(item.Width) || !TextObject.ValidCoordinate(item.Size) ||
            !TextObject.ValidCoordinate(item.Angle) || !TextObject.ValidCoordinate(item.Outline) || !TextObject.ValidCoordinate(item.Shadow) ||
            item.Width < 8 || item.Width > 32768 || item.Size < 1 || item.Size > 4096 ||
            Math.Abs(item.Angle) > 360 || item.Outline < 0 || item.Outline > 100 || item.Shadow < 0 || item.Shadow > 100 ||
            item.Alignment < StringAlignment.Near || item.Alignment > StringAlignment.Far)
            throw new InvalidDataException("Invalid text layer.");
        item.LoadTransform(reader);
        return item;
    }

    public void Dispose() { foreach (EditorLayer layer in Layers) layer.Dispose(); Layers.Clear(); }
}
internal sealed partial class SindriWindow
{
    private void ResizeLayersCanvas(Size size, Point anchor)
    {
        ReframeLayersCanvas(size, CanvasPixels.ResizeOffset(canvasSize, size, anchor), "Resize canvas");
    }

    private void ReframeLayersCanvas(Size size, Point offset, string historyName)
    {
        SyncTextLayers();
        Action<TextObject> shift = text =>
        {
            if (text.Warp != null) text.ApplyMap(ImageMap.Shift(offset.X, offset.Y));
            else { text.X += offset.X; text.Y += offset.Y; }
        };
        Action finished = () =>
        {
            canvasSize = size;
            ClearRetouchSource();
            SetSelection(null);
            LayerChangedNamed(historyName);
        };
        if (ShouldProcessAsync)
        {
            ProcessLayerPlanes(layers, (bitmap, token) => CanvasPixels.Translate(bitmap, size, offset), shift,
                historyName, finished, size, offset, true);
            return;
        }
        ChangeLayerPlanes(layers, bitmap => CanvasPixels.Translate(bitmap, size, offset), shift, size, offset, true);
        finished();
    }

    private void MoveActiveLayer(Point offset)
    {
        if (!LayerEditable() || System.Linq.Enumerable.Any(LayerCompositor.Enumerate(new[] { activeLayer }), layer => layer.IsLocked)) return;
        afterNudge = null;
        var target = new[] { activeLayer };
        Size size = canvasSize;
        Action<TextObject> shift = text =>
        {
            if (text.Warp != null) text.ApplyMap(ImageMap.Shift(offset.X, offset.Y));
            else { text.X += offset.X; text.Y += offset.Y; }
        };
        Action finished = () =>
        {
            ClearRetouchSource();
            LayerChangedNamed("Move layer");
            Action waiting = afterNudge;
            afterNudge = null;
            if (waiting != null) BeginInvoke(new Action(() => RunFileAction(waiting)));
        };
        if (ShouldProcessAsync)
        {
            ProcessLayerPlanes(target, (bitmap, token) => CanvasPixels.Translate(bitmap, size, offset), shift,
                "Move layer", finished, size, offset, true);
            return;
        }
        ChangeLayerPlanes(target, bitmap => CanvasPixels.Translate(bitmap, size, offset), shift, size, offset, true);
        finished();
    }

    private sealed class PlaneChange
    {
        internal EditorLayer Layer;
        internal Bitmap Raster, Mask;
        internal Bitmap OverflowMask;
        internal Point OverflowMaskLocation;
        internal Bitmap OverflowRaster;
        internal Point OverflowLocation;
    }

    private static void PreparePlacement(EditorLayer source, PlaneChange change, Size size, Point offset, bool reframe)
    {
        if (size.IsEmpty) return;
        var canvas = new Rectangle(Point.Empty, size);
        if (source.OverflowRaster != null)
        {
            Point location;
            change.OverflowRaster = source.CaptureUnclippedRaster(LayerAlphaBounds(source.Raster), out location);
            change.OverflowLocation = Point.Add(location, new Size(offset));
            change.Raster = CanvasPixels.Translate(change.OverflowRaster, size, change.OverflowLocation);
        }
        else if (reframe && source.Raster != null && !canvas.Contains(new Rectangle(offset, source.Raster.Size)))
        {
            Rectangle content = LayerAlphaBounds(source.Raster);
            content.Offset(offset);
            if (content.Width > 0 && !canvas.Contains(content))
            {
                change.OverflowRaster = LayerCompositor.Clone(source.Raster);
                change.OverflowLocation = offset;
            }
        }
        if (source.Mask == null || (!reframe && source.OverflowMask == null)) return;

        // Masks can also belong to text or groups. Newly exposed space is unmasked.
        Bitmap mask = source.Mask;
        Point placement = offset;
        if (source.OverflowMask != null || !canvas.Contains(new Rectangle(offset, mask.Size)))
        {
            Rectangle extent = new Rectangle(Point.Empty, mask.Size);
            if (source.OverflowMask != null)
                extent = Rectangle.Union(extent, new Rectangle(source.OverflowMaskLocation, source.OverflowMask.Size));
            RasterTransform.Validate(extent.Size);
            change.OverflowMask = new Bitmap(extent.Width, extent.Height, PixelFormat.Format32bppArgb);
            using (Graphics g = Graphics.FromImage(change.OverflowMask)) g.Clear(Color.White);
            if (source.OverflowMask != null)
                CopyMask(source.OverflowMask, change.OverflowMask, Point.Subtract(source.OverflowMaskLocation, new Size(extent.Location)));
            CopyMask(mask, change.OverflowMask, new Point(-extent.X, -extent.Y));
            mask = change.OverflowMask;
            placement = change.OverflowMaskLocation = Point.Add(extent.Location, new Size(offset));
        }
        change.Mask = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppArgb);
        using (Graphics g = Graphics.FromImage(change.Mask)) g.Clear(Color.White);
        CopyMask(mask, change.Mask, placement);
    }

    private static void CopyMask(Bitmap source, Bitmap target, Point offset)
    {
        Rectangle area = Rectangle.Intersect(new Rectangle(offset, source.Size), new Rectangle(Point.Empty, target.Size));
        if (area.Width > 0 && area.Height > 0)
            CanvasPixels.CopyRegion(source, new Rectangle(area.X - offset.X, area.Y - offset.Y, area.Width, area.Height), target, area);
    }

    private void ChangeLayerPlanes(System.Collections.Generic.IEnumerable<EditorLayer> target,
        Func<Bitmap, Bitmap> raster, Action<TextObject> text, Size placementSize = default(Size), Point offset = default(Point), bool reframe = false)
    {
        var changes = new System.Collections.Generic.List<PlaneChange>();
        try
        {
            foreach (EditorLayer layer in LayerCompositor.Enumerate(target))
            {
                var change = new PlaneChange { Layer = layer };
                changes.Add(change);
                PreparePlacement(layer, change, placementSize, offset, reframe);
                if (layer.Raster != null && change.Raster == null) change.Raster = raster(layer.Raster);
                if (layer.Mask != null && change.Mask == null) change.Mask = raster(layer.Mask);
            }
            ApplyPlaneChanges(changes, text);
        }
        finally
        {
            foreach (PlaneChange change in changes)
            {
                if (change.Raster != null) change.Raster.Dispose();
                if (change.OverflowRaster != null) change.OverflowRaster.Dispose();
                if (change.OverflowMask != null) change.OverflowMask.Dispose();
                if (change.Mask != null) change.Mask.Dispose();
            }
        }
    }

    private static void ApplyPlaneChanges(System.Collections.Generic.List<PlaneChange> changes, Action<TextObject> text)
    {
        foreach (PlaneChange change in changes)
        {
            TextObject item = change.Layer.Text;
            if (item != null && text != null) text(item);
            if (change.Raster != null)
            {
                change.Layer.Raster.Dispose(); change.Layer.Raster = change.Raster; change.Raster = null;
            }
            if (change.OverflowRaster != null)
            {
                if (change.Layer.OverflowRaster != null) change.Layer.OverflowRaster.Dispose();
                change.Layer.OverflowRaster = change.OverflowRaster; change.OverflowRaster = null;
                change.Layer.OverflowLocation = change.OverflowLocation;
            }
            if (change.OverflowMask != null)
            {
                if (change.Layer.OverflowMask != null) change.Layer.OverflowMask.Dispose();
                change.Layer.OverflowMask = change.OverflowMask; change.OverflowMask = null;
                change.Layer.OverflowMaskLocation = change.OverflowMaskLocation;
            }
            if (change.Mask != null)
            {
                change.Layer.Mask.Dispose(); change.Layer.Mask = change.Mask; change.Mask = null;
            }
        }
    }

    private void TransformLayerGraph(TransformAction action, TransformTarget target, Rectangle planarCrop,
        Rectangle destination, ImageMap map, ImageMap normalized, PixelSelection transformed, string historyName = null)
    {
        bool whole = target == TransformTarget.Image, group = target == TransformTarget.Group;
        bool maskOnly = editingMask && target == TransformTarget.Raster;
        if (!whole && !LayerEditable()) return;

        if (maskOnly)
        {
            Bitmap old = activeLayer.Mask;
            activeLayer.Mask = RasterTransform.Render(old, planarCrop, destination, map);
            SetCanvasBacking();
            old.Dispose();
        }
        else
        {
            System.Collections.Generic.IEnumerable<EditorLayer> items = whole ? (System.Collections.Generic.IEnumerable<EditorLayer>)layers : new[] { activeLayer };
            if (whole || group) SyncTextLayers();
            Func<Bitmap, System.Threading.CancellationToken, Bitmap> render = (bitmap, token) =>
            {
                token.ThrowIfCancellationRequested();
                if (whole && (action == TransformAction.Resize || action == TransformAction.Stretch))
                    return ImageFiles.Resize(bitmap, destination.Width, destination.Height);
                return RasterTransform.Render(bitmap, planarCrop, destination, map, token);
            };
            Action<TextObject> moveText = text =>
            {
                if (action == TransformAction.Crop) text.CropTo(planarCrop);
                text.ApplyMap(normalized);
            };
            if (ShouldProcessAsync)
            {
                ProcessLayerPlanes(items, render, moveText, EditName(action.ToString()), () =>
                    CompleteLayerTransform(action, whole, group, destination, transformed, historyName));
                return;
            }
            ChangeLayerPlanes(items, bitmap => render(bitmap, System.Threading.CancellationToken.None), moveText);
        }
        CompleteLayerTransform(action, whole, group, destination, transformed, historyName);
    }

    private void CompleteLayerTransform(TransformAction action, bool whole, bool group, Rectangle destination,
        PixelSelection transformed, string historyName)
    {
        if (whole) canvasSize = destination.Size;
        ClearRetouchSource();
        SetSelection(transformed);
        LayerChangedNamed(historyName ?? (EditName(action.ToString()) + (whole ? " image" : group ? " group" : " layer")));
    }
}

internal sealed class SindriColorPicker : StoneDialog
{
    private readonly SindriPalette palette;
    private readonly Color original;
    private Color color;
    private double hue, saturation, value;
    private int hexBaseAlpha;
    private bool syncing, valid = true;
    private readonly StoneNumericUpDown red = Number(0, 255), green = Number(0, 255), blue = Number(0, 255);
    private readonly StoneNumericUpDown h = Number(0, 360, 1), s = Number(0, 100, 1), v = Number(0, 100, 1);
    private readonly StoneNumericUpDown opacity = Number(0, 100, 1);
    private readonly TrackBar hueSlider = Slider(0, 360);
    private readonly TrackBar opacitySlider = Slider(0, 255);
    private readonly TextBox hex = new TextBox { Dock = DockStyle.Fill, BorderStyle = BorderStyle.FixedSingle,
        BackColor = EditorTheme.Input, ForeColor = EditorTheme.Ink };
    private readonly Label message = new Label { AutoSize = true, Dock = DockStyle.Fill, ForeColor = Color.FromArgb(255, 171, 160) };
    private readonly ColorPlane plane = new ColorPlane();
    private readonly ColorPatch current = new ColorPatch();
    private readonly FlowLayoutPanel saved = PaletteRow(true);
    private readonly FlowLayoutPanel recent = PaletteRow(false);
    private readonly Button apply = EditorTheme.Button("OK", true);
    private readonly Button add = EditorTheme.Button("Save swatch", false);
    private readonly Button remove = EditorTheme.Button("Remove swatch", false);
    private readonly ToolTip hints = new ToolTip();

    internal Color SelectedColor { get { return color; } }

    internal SindriColorPicker(string title, Color initial, SindriPalette store)
    {
        Text = title; palette = store ?? new SindriPalette(null); original = initial;
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = ShowInTaskbar = false;
        SuspendLayout();
        BackColor = EditorTheme.Surface;
        ForeColor = EditorTheme.Ink;

        var root = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 1, Padding = new Padding(12), Margin = new Padding(0), MinimumSize = new Size(540, 0) };
        var inputs = new TableLayoutPanel { AutoSize = true, ColumnCount = 2, Dock = DockStyle.Fill, Margin = new Padding(0) };
        inputs.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 202));
        inputs.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 307));
        plane.Dock = DockStyle.Fill;
        plane.MinimumSize = new Size(190, 160);
        plane.AccessibleName = "Saturation and value picker";
        plane.AccessibleDescription = "Drag to change saturation and value, or use arrow keys.";
        inputs.Controls.Add(plane, 0, 0);
        var controlRows = new TableLayoutPanel { AutoSize = true, ColumnCount = 2, Dock = DockStyle.Fill };
        controlRows.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 75));
        controlRows.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 218));
        AddRow(controlRows, 0, "RGB", NumberRow(new[] { "R", "G", "B" }, red, green, blue));
        AddRow(controlRows, 1, "HSV", NumberRow(new[] { "H", "S", "V" }, h, s, v));
        AddRow(controlRows, 2, "Hue", hueSlider);
        AddRow(controlRows, 3, "HEX", hex);
        AddRow(controlRows, 4, "Opacity", OpacityRow());
        var previews = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, WrapContents = false, Margin = new Padding(0) };
        previews.Controls.Add(new Label { Text = "Original", AutoSize = true, Margin = new Padding(2, 5, 3, 0) });
        previews.Controls.Add(new ColorPatch { Value = original });
        previews.Controls.Add(new Label { Text = "New", AutoSize = true, Margin = new Padding(7, 5, 3, 0) });
        previews.Controls.Add(current);
        AddRow(controlRows, 5, "Preview", previews);
        inputs.Controls.Add(controlRows, 1, 0);
        root.Controls.Add(inputs);
        root.Controls.Add(message);
        root.Controls.Add(Heading("Presets"));
        var presets = PaletteRow(false);
        foreach (Color preset in SindriPalette.Defaults) AddPatch(presets, preset);
        root.Controls.Add(presets);
        root.Controls.Add(Heading("Saved swatches"));
        root.Controls.Add(saved);
        var paletteActions = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, WrapContents = false };
        paletteActions.Controls.Add(add); paletteActions.Controls.Add(remove);
        root.Controls.Add(paletteActions);
        root.Controls.Add(Heading("Recent colors"));
        root.Controls.Add(recent);

        var body = new BufferedPanel { Dock = DockStyle.Fill, AutoScroll = true };
        body.Controls.Add(root);
        var actions = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft,
            WrapContents = false, Padding = new Padding(8) };
        var cancel = EditorTheme.Button("Cancel", false);
        apply.DialogResult = DialogResult.OK;
        cancel.DialogResult = DialogResult.Cancel;
        actions.Controls.Add(cancel);
        actions.Controls.Add(apply);
        Controls.Add(body);
        Controls.Add(actions);
        ClientSize = new Size(574, 540);
        AcceptButton = apply; CancelButton = cancel;
        hints.SetToolTip(hex, "Use #RRGGBB or #RRGGBBAA, with alpha last. Short HEX forms also work.");
        hints.SetToolTip(h, "Hue in degrees");
        hints.SetToolTip(s, "Saturation in percent");
        hints.SetToolTip(v, "Value in percent");
        hints.SetToolTip(opacity, "Selected color opacity in percent");

        foreach (StoneNumericUpDown control in new[] { red, green, blue }) control.ValueChanged += delegate { ReadRgb(); };
        foreach (StoneNumericUpDown control in new[] { h, s, v }) control.ValueChanged += delegate { ReadHsv(); };
        hueSlider.ValueChanged += delegate { if (!syncing) SetHsv(hueSlider.Value, saturation, value); };
        opacity.ValueChanged += delegate { if (!syncing) SetOpacity(PickerColor.Byte((double)opacity.Value * 255 / 100)); };
        opacitySlider.ValueChanged += delegate { if (!syncing) SetOpacity(opacitySlider.Value); };
        hex.Enter += delegate { hexBaseAlpha = color.A; };
        hex.TextChanged += delegate { ReadHex(); };
        plane.Picked += delegate(double nextSaturation, double nextValue) { SetHsv(hue, nextSaturation, nextValue); };
        add.Click += delegate { ChangeSwatch(true); };
        remove.Click += delegate { ChangeSwatch(false); };
        RebuildPalette();
        SetColor(initial, false);
        ResumeLayout(true);
    }


    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        Rectangle work = Screen.FromControl(this).WorkingArea;
        if (Width > work.Width) Width = work.Width;
        if (Left < work.Left || Right > work.Right) Left = work.Left;
        if (Height > work.Height) Height = work.Height;
        if (Top < work.Top || Bottom > work.Bottom) Top = work.Top;
    }

    private static StoneNumericUpDown Number(int min, int max, int decimals = 0)
    {
        return new StoneNumericUpDown { Minimum = min, Maximum = max, Width = 59, DecimalPlaces = decimals, Margin = new Padding(1, 1, 2, 1),
            BackColor = EditorTheme.Input, ForeColor = EditorTheme.Ink };
    }

    private static TrackBar Slider(int min, int max)
    {
        return new TrackBar { Minimum = min, Maximum = max, Height = 23, Width = 200, AutoSize = false, TickStyle = TickStyle.None };
    }

    private static Label Heading(string text) { return new Label { Text = text, AutoSize = true, Margin = new Padding(3, 8, 3, 2) }; }

    private static FlowLayoutPanel PaletteRow(bool scroll)
    {
        return new BufferedFlowPanel { Width = 510, Height = scroll ? 57 : 31,
            AutoScroll = scroll, WrapContents = scroll, Margin = new Padding(0) };
    }

    private static void AddRow(TableLayoutPanel panel, int index, string title, Control control)
    {
        panel.Controls.Add(new Label { Text = title, AutoSize = true, Anchor = AnchorStyles.Left }, 0, index);
        panel.Controls.Add(control, 1, index);
    }

    private static Control NumberRow(string[] labels, params StoneNumericUpDown[] controls)
    {
        var row = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0) };
        for (int i = 0; i < controls.Length; i++)
        {
            row.Controls.Add(new Label { Text = labels[i], AutoSize = true, Margin = new Padding(1, 4, 0, 0) });
            row.Controls.Add(controls[i]);
        }
        return row;
    }

    private Control OpacityRow()
    {
        var row = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0) };
        opacitySlider.Width = 132;
        opacitySlider.Margin = new Padding(0);
        row.Controls.Add(opacitySlider);
        row.Controls.Add(opacity);
        row.Controls.Add(new Label { Text = "%", AutoSize = true, Margin = new Padding(1, 4, 0, 0) });
        return row;
    }

    private void ReadRgb()
    {
        if (!syncing) SetColor(Color.FromArgb(color.A, (int)red.Value, (int)green.Value, (int)blue.Value), false);
    }
    private void ReadHsv()
    {
        if (!syncing) SetHsv((double)h.Value, (double)s.Value / 100, (double)v.Value / 100);
    }
    private void ReadHex()
    {
        if (syncing) return;
        Color parsed;
        if (PickerColor.TryHex(hex.Text, hexBaseAlpha, out parsed)) SetColor(parsed, true);
        else
        {
            valid = false;
            message.Text = "Enter RGB or RGBA hex. Alpha is the last component.";
            apply.Enabled = add.Enabled = remove.Enabled = false;
        }
    }

    private void SetOpacity(int alpha)
    {
        color = Color.FromArgb(alpha, color);
        Synchronize(false);
    }

    private void SetHsv(double newHue, double newSaturation, double newValue)
    {
        hue = newHue; saturation = newSaturation; value = newValue;
        color = PickerColor.FromHsv(hue, saturation, value, color.A);
        Synchronize(false);
    }

    private void SetColor(Color selected, bool keepHex)
    {
        color = selected;
        double measuredHue;
        PickerColor.ToHsv(color, out measuredHue, out saturation, out value);
        if (saturation != 0) hue = measuredHue;
        Synchronize(keepHex);
    }

    private void Synchronize(bool keepHex)
    {
        syncing = true;
        try
        {
            red.Value = color.R; green.Value = color.G; blue.Value = color.B;
            h.Value = Math.Round((decimal)hue, 1);
            s.Value = Math.Round((decimal)(saturation * 100), 1);
            v.Value = Math.Round((decimal)(value * 100), 1);
            hueSlider.Value = (int)Math.Round(hue);
            opacity.Value = Math.Round(color.A * 100M / 255, 1);
            opacitySlider.Value = color.A;
            if (!keepHex) { hexBaseAlpha = color.A; hex.Text = PickerColor.Hex(color, true); }
            current.Value = color;
            plane.SetColor(hue, saturation, value);
            valid = true;
            message.Text = "";
            apply.Enabled = add.Enabled = true;
            remove.Enabled = palette.Contains(color);
        }
        finally { syncing = false; }
    }

    private void ChangeSwatch(bool saving)
    {
        if (!valid) return;
        try
        {
            bool written = saving ? palette.Add(color) : palette.Remove(color);
            RebuildPalette();
            remove.Enabled = palette.Contains(color);
            message.Text = written ? (saving ? "Swatch saved." : "Swatch removed.") : "Palette updated for this session. The palette file is unavailable.";
        }
        catch (InvalidOperationException error) { message.Text = error.Message; }
    }

    private void RebuildPalette()
    {
        Populate(saved, palette.Swatches);
        Populate(recent, palette.Recent);
    }

    private void Populate(FlowLayoutPanel row, Color[] colors)
    {
        row.SuspendLayout();
        try
        {
            while (row.Controls.Count != 0)
            {
                Control previous = row.Controls[0];
                hints.SetToolTip(previous, null);
                row.Controls.RemoveAt(0);
                previous.Dispose();
            }
            if (colors.Length == 0) row.Controls.Add(new Label { Text = "None yet", AutoSize = true, Margin = new Padding(3, 5, 0, 0) });
            foreach (Color item in colors) AddPatch(row, item);
        }
        finally { row.ResumeLayout(true); }
    }

    private void AddPatch(FlowLayoutPanel row, Color swatch)
    {
        var patch = new ColorPatch { Value = swatch, Size = new Size(25, 23), SelectablePatch = true };
        patch.AccessibleName = PickerColor.Hex(swatch, true);
        hints.SetToolTip(patch, patch.AccessibleName);
        patch.Click += delegate { SetColor(swatch, false); };
        row.Controls.Add(patch);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) hints.Dispose();
        base.Dispose(disposing);
    }
}

internal sealed class ColorSwapButton : Button
{
    private readonly Bitmap artwork = LoadArtwork();
    private Bitmap largeArtwork;
    private bool glassArtwork;
    private bool hovered;

    internal ColorSwapButton()
    {
        Size = new Size(24, 23);
        FlatStyle = FlatStyle.Flat;
        Cursor = Cursors.Hand;
        AccessibleName = "Swap foreground and background colors";
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
    }

    protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); hovered = true; Invalidate(); }
    protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hovered = false; Invalidate(); }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics graphics = e.Graphics;
        EditorTheme.PaintInheritedSurface(this, graphics, e.ClipRectangle);
        graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
        Bitmap icon = artwork;
        if (EditorTheme.Current.Glass || Width > artwork.Width || Height > artwork.Height)
        {
            int size = Math.Max(72, Math.Max(Width, Height));
            if (largeArtwork == null || largeArtwork.Width != size || glassArtwork != EditorTheme.Current.Glass)
            {
                if (largeArtwork != null) largeArtwork.Dispose();
                glassArtwork = EditorTheme.Current.Glass;
                largeArtwork = CreateArtwork(size);
            }
            icon = largeArtwork;
        }
        graphics.DrawImage(icon, ClientRectangle);
        if (hovered || Focused)
            using (var pen = new Pen(EditorTheme.Accent))
                graphics.DrawRectangle(pen, 1, 1, Width - 3, Height - 3);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            artwork.Dispose();
            if (largeArtwork != null) largeArtwork.Dispose();
        }
        base.Dispose(disposing);
    }

    private static Bitmap LoadArtwork()
    {
        const string fileName = "Color Swap.png";
        try
        {
            using (Stream stream = typeof(ColorSwapButton).Assembly.GetManifestResourceStream("Sindri.ColorSwap.png"))
                if (stream != null)
                    using (var source = new Bitmap(stream)) return new Bitmap(source);
            string file = Path.Combine(Environment.CurrentDirectory, ".sindri-checkout", fileName);
            if (!File.Exists(file)) file = Path.Combine(Environment.CurrentDirectory, fileName);
            if (File.Exists(file))
                using (var source = new Bitmap(file)) return new Bitmap(source);
        }
        catch (IOException) { }
        catch (ArgumentException) { }
        return CreateArtwork();
    }

    internal static Bitmap CreateArtwork(int size = 72)
    {
        var bitmap = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using (var host = new Panel { ClientSize = new Size(72, 72) })
        using (Graphics graphics = Graphics.FromImage(bitmap))
        using (var path = new GraphicsPath())
        {
            // Use the stone bevel with glowing arrows that curl around one another.
            graphics.ScaleTransform(size / 72f, size / 72f);
            SlateFrame.Draw(host, graphics, new Rectangle(3, 3, 66, 66), false, EditorTheme.Canvas, null);
            path.StartFigure();
            path.AddBezier(20, 36, 20, 23, 35, 18, 49, 22);
            path.AddLines(new[] { new Point(41, 15), new Point(49, 22), new Point(41, 29) });
            path.StartFigure();
            path.AddBezier(52, 36, 52, 49, 37, 54, 23, 50);
            path.AddLines(new[] { new Point(31, 57), new Point(23, 50), new Point(31, 43) });
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using (var glow = new Pen(Color.FromArgb(110, 75, 156, 214), 9) { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round })
            using (var stroke = new Pen(EditorTheme.Current.Glass ? EditorTheme.Current.DefaultInk : Color.FromArgb(205, 239, 255), 3.8f) { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round })
            {
                graphics.DrawPath(glow, path);
                graphics.DrawPath(stroke, path);
            }
        }
        return bitmap;
    }
}

internal sealed class ColorPatch : Control
{
    private Color color;
    internal bool SelectablePatch { set { TabStop = value; SetStyle(ControlStyles.Selectable | ControlStyles.StandardClick, value); AccessibleRole = value ? AccessibleRole.PushButton : AccessibleRole.Graphic; Cursor = value ? Cursors.Hand : Cursors.Default; } }
    internal Color Value { get { return color; } set { color = value; Invalidate(); } }
    internal ColorPatch()
    {
        Size = new Size(46, 22); Margin = new Padding(2); TabStop = false;
        SetStyle(ControlStyles.ResizeRedraw | ControlStyles.OptimizedDoubleBuffer | ControlStyles.SupportsTransparentBackColor, true);
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        if (Width < 3 || Height < 3) return;
        SwatchPaint.Draw(e.Graphics, new Rectangle(1, 1, Width - 2, Height - 2), color, 5);
        if (Focused) ControlPaint.DrawFocusRectangle(e.Graphics, ClientRectangle);
    }
    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (TabStop && e.Button == MouseButtons.Left) Focus();
        base.OnMouseDown(e);
    }
    protected override bool IsInputKey(Keys keyData)
    {
        return TabStop && (keyData == Keys.Enter || keyData == Keys.Space) || base.IsInputKey(keyData);
    }
    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (TabStop && (e.KeyCode == Keys.Enter || e.KeyCode == Keys.Space))
        { OnClick(EventArgs.Empty); e.SuppressKeyPress = true; }
    }
    protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
    protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }
}

internal sealed class ColorPlane : Control
{
    private double hue, saturation, value;
    private bool dragging;
    internal event Action<double, double> Picked;
    internal event Action Committed;

    internal ColorPlane()
    {
        Cursor = Cursors.Cross;
        TabStop = true;
        SetStyle(ControlStyles.Selectable | ControlStyles.ResizeRedraw | ControlStyles.OptimizedDoubleBuffer, true);
    }

    internal void SetColor(double h, double s, double v)
    {
        hue = h; saturation = s; value = v; Invalidate();
    }

    private Rectangle BoundsInset
    {
        get
        {
            int inset = EditorUiLayout.Pixels(this, 4);
            return new Rectangle(inset, inset, Math.Max(1, Width - 2 * inset), Math.Max(1, Height - 2 * inset));
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        Rectangle bounds = BoundsInset;
        Color tint = PickerColor.FromHsv(hue, 1, 1, 255);
        using (var horizontal = new LinearGradientBrush(bounds, Color.White, tint, LinearGradientMode.Horizontal))
        using (var vertical = new LinearGradientBrush(bounds, Color.FromArgb(0, 0, 0, 0), Color.Black, LinearGradientMode.Vertical))
        {
            e.Graphics.FillRectangle(horizontal, bounds);
            e.Graphics.FillRectangle(vertical, bounds);
        }
        e.Graphics.DrawRectangle(SystemPens.ControlDark, bounds);
        float x = bounds.Left + (float)saturation * (bounds.Width - 1), y = bounds.Top + (float)(1 - value) * (bounds.Height - 1);
        PickerColor.DrawMarker(this, e.Graphics, x, y);
        if (Focused) ControlPaint.DrawFocusRectangle(e.Graphics, ClientRectangle);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left) return;
        Focus(); dragging = true; Capture = true; SelectAt(e.Location);
    }
    protected override void OnMouseMove(MouseEventArgs e) { base.OnMouseMove(e); if (dragging) SelectAt(e.Location); }
    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (!dragging || e.Button != MouseButtons.Left) return;
        SelectAt(e.Location); Capture = false;
    }
    protected override void OnMouseCaptureChanged(EventArgs e)
    {
        base.OnMouseCaptureChanged(e);
        if (Capture || !dragging) return;
        dragging = false;
        if (Committed != null) Committed();
    }
    protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
    protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }

    protected override bool IsInputKey(Keys keyData)
    {
        Keys key = keyData & Keys.KeyCode;
        return key == Keys.Left || key == Keys.Right || key == Keys.Up || key == Keys.Down || base.IsInputKey(keyData);
    }
    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        double s = saturation, v = value;
        switch (e.KeyCode)
        {
            case Keys.Left: s -= .01; break;
            case Keys.Right: s += .01; break;
            case Keys.Up: v += .01; break;
            case Keys.Down: v -= .01; break;
            default: return;
        }
        RaisePicked(s, v); e.Handled = true;
        if (Committed != null) Committed();
    }

    private void SelectAt(Point point)
    {
        Rectangle area = BoundsInset;
        RaisePicked((point.X - area.Left) / (double)Math.Max(1, area.Width - 1),
            1 - (point.Y - area.Top) / (double)Math.Max(1, area.Height - 1));
    }

    private void RaisePicked(double s, double v)
    {
        if (Picked != null) Picked(Math.Min(1, Math.Max(0, s)), Math.Min(1, Math.Max(0, v)));
    }
}
internal sealed class ColorWheel : Control
{
    private readonly ColorPlane plane = new ColorPlane { AccessibleName = "Saturation and brightness" };
    private Bitmap ring;
    private double hue, saturation, value;
    private int alpha = 255;
    private bool dragging;

    internal event Action<Color> ColorChanged;
    internal event Action ColorCommitted;

    internal ColorWheel()
    {
        AccessibleName = "Hue wheel";
        TabStop = true;
        SetStyle(ControlStyles.Selectable | ControlStyles.ResizeRedraw | ControlStyles.OptimizedDoubleBuffer |
            ControlStyles.SupportsTransparentBackColor, true);
        Controls.Add(plane);
        plane.Picked += delegate(double nextSaturation, double nextValue)
        {
            saturation = nextSaturation;
            value = nextValue;
            PublishColor();
        };
        plane.Committed += CommitColor;
    }

    internal void SetColor(Color color)
    {
        double measuredHue;
        PickerColor.ToHsv(color, out measuredHue, out saturation, out value);
        if (saturation > 0) hue = measuredHue;
        alpha = color.A;
        RefreshMarkers();
    }

    private int Diameter { get { return Math.Min(ClientSize.Width, ClientSize.Height) - EditorUiLayout.Pixels(this, 8); } }
    private Point RingOrigin { get { return new Point((Width - Diameter) / 2, (Height - Diameter) / 2); } }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        if (ring != null) { ring.Dispose(); ring = null; }
        if (plane == null) return;
        int side = Math.Max(0, (int)(Diameter * .52));
        plane.Bounds = new Rectangle((Width - side) / 2, (Height - side) / 2, side, side);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        int size = Diameter;
        if (size < 8) return;
        if (ring == null) ring = BuildRing(size);
        Point origin = RingOrigin;
        e.Graphics.DrawImageUnscaled(ring, origin);
        double angle = hue * Math.PI / 180;
        float x = origin.X + (size - 1) / 2f + (float)(Math.Cos(angle) * size * .4375);
        float y = origin.Y + (size - 1) / 2f - (float)(Math.Sin(angle) * size * .4375);
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        PickerColor.DrawMarker(this, e.Graphics, x, y);
        if (Focused) ControlPaint.DrawFocusRectangle(e.Graphics, ClientRectangle);
    }

    private static Bitmap BuildRing(int size)
    {
        var bitmap = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        var pixels = new int[size * size];
        double center = (size - 1) / 2.0, inner = size * .375;
        for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
            {
                double dx = x - center, dy = center - y;
                double distance = Math.Sqrt(dx * dx + dy * dy);
                double coverage = Math.Min(size / 2.0 - distance, distance - inner);
                if (coverage <= 0) continue;
                double angle = Math.Atan2(dy, dx) * 180 / Math.PI;
                pixels[y * size + x] = PickerColor.FromHsv(angle, 1, 1, (int)(Math.Min(1, coverage) * 255)).ToArgb();
            }
        BitmapData data = bitmap.LockBits(new Rectangle(0, 0, size, size), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        try { Marshal.Copy(pixels, 0, data.Scan0, pixels.Length); }
        finally { bitmap.UnlockBits(data); }
        return bitmap;
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        double x, y;
        RelativePoint(e.Location, out x, out y);
        double distance = Math.Sqrt(x * x + y * y);
        if (e.Button != MouseButtons.Left || distance < Diameter * .375 - 2 || distance > Diameter / 2.0 + 2) return;
        Focus();
        dragging = true;
        Capture = true;
        PickHue(x, y);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (!dragging) return;
        double x, y;
        RelativePoint(e.Location, out x, out y);
        PickHue(x, y);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button != MouseButtons.Left || !dragging) return;
        double x, y;
        RelativePoint(e.Location, out x, out y);
        PickHue(x, y);
        Capture = false;
    }

    protected override void OnMouseCaptureChanged(EventArgs e)
    {
        base.OnMouseCaptureChanged(e);
        if (Capture || !dragging) return;
        dragging = false;
        CommitColor();
    }

    protected override bool IsInputKey(Keys keyData)
    {
        Keys key = keyData & Keys.KeyCode;
        return key == Keys.Left || key == Keys.Right || base.IsInputKey(keyData);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.KeyCode != Keys.Left && e.KeyCode != Keys.Right) return;
        SetHue(hue + (e.KeyCode == Keys.Left ? -1 : 1));
        CommitColor();
        e.Handled = true;
    }

    protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
    protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }

    private void RelativePoint(Point p, out double x, out double y)
    {
        Point origin = RingOrigin;
        double center = (Diameter - 1) / 2.0;
        x = p.X - origin.X - center;
        y = origin.Y + center - p.Y;
    }

    private void PickHue(double x, double y)
    {
        if (x != 0 || y != 0) SetHue(Math.Atan2(y, x) * 180 / Math.PI);
    }

    private void SetHue(double angle)
    {
        hue = (angle % 360 + 360) % 360;
        if (saturation == 0) saturation = 1;
        if (value == 0) value = 1;
        PublishColor();
    }

    private void RefreshMarkers()
    {
        plane.SetColor(hue, saturation, value);
        Invalidate();
    }

    private void PublishColor()
    {
        RefreshMarkers();
        if (ColorChanged != null) ColorChanged(PickerColor.FromHsv(hue, saturation, value, alpha));
    }

    private void CommitColor()
    {
        if (ColorCommitted != null) ColorCommitted();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && ring != null) { ring.Dispose(); ring = null; }
        base.Dispose(disposing);
    }
}

internal static class PickerColor
{
    internal static void DrawMarker(Control owner, Graphics graphics, float x, float y)
    {
        float scale = EditorUiLayout.ScaleOf(owner), radius = 5 * scale;
        using (var outline = new Pen(Color.Black, 3 * scale)) graphics.DrawEllipse(outline, x - radius, y - radius, 2 * radius, 2 * radius);
        using (var ring = new Pen(Color.White, scale)) graphics.DrawEllipse(ring, x - radius, y - radius, 2 * radius, 2 * radius);
    }

    internal static Color FromHsv(double hue, double saturation, double value, int alpha)
    {
        hue = (hue % 360 + 360) % 360;
        saturation = Unit(saturation); value = Unit(value);
        double chroma = value * saturation, x = chroma * (1 - Math.Abs(hue / 60 % 2 - 1)), m = value - chroma;
        double r = hue < 60 || hue >= 300 ? chroma : hue < 120 || hue >= 240 ? x : 0;
        double g = hue >= 60 && hue < 180 ? chroma : hue < 60 || (hue >= 180 && hue < 240) ? x : 0;
        double b = hue >= 180 && hue < 300 ? chroma : (hue >= 120 && hue < 180) || hue >= 300 ? x : 0;
        return Color.FromArgb(alpha, Byte((r + m) * 255), Byte((g + m) * 255), Byte((b + m) * 255));
    }

    internal static void ToHsv(Color color, out double hue, out double saturation, out double value)
    {
        int max = Math.Max(color.R, Math.Max(color.G, color.B)), min = Math.Min(color.R, Math.Min(color.G, color.B));
        hue = max == min ? 0 : color.GetHue();
        value = max / 255.0;
        saturation = max == 0 ? 0 : (max - min) / (double)max;
    }

    internal static string Hex(Color color, bool includeAlpha)
    {
        string rgb = string.Format("#{0:X2}{1:X2}{2:X2}", color.R, color.G, color.B);
        return includeAlpha ? rgb + color.A.ToString("X2") : rgb;
    }

    internal static bool TryHex(string input, int currentAlpha, out Color color)
    {
        color = Color.Empty;
        string hex = input.Trim();
        if (hex.StartsWith("#", StringComparison.Ordinal)) hex = hex.Substring(1);
        if (hex.Length == 3 || hex.Length == 4)
        {
            var expanded = new System.Text.StringBuilder(hex.Length * 2);
            foreach (char digit in hex) expanded.Append(digit).Append(digit);
            hex = expanded.ToString();
        }
        if (hex.Length != 6 && hex.Length != 8) return false;
        uint value;
        if (!uint.TryParse(hex, System.Globalization.NumberStyles.AllowHexSpecifier,
            System.Globalization.CultureInfo.InvariantCulture, out value)) return false;
        int alpha = currentAlpha;
        if (hex.Length == 8) { alpha = (int)(value & 255); value >>= 8; }
        color = Color.FromArgb(alpha, (int)((value >> 16) & 255), (int)((value >> 8) & 255), (int)(value & 255));
        return true;
    }

    internal static int Interpolate(Color first, Color last, double t)
    {
        double a = first.A * (1 - t), b = last.A * t, combined = a + b;
        if (combined < .5) return 0;
        return Color.FromArgb(Byte(combined), Byte((first.R * a + last.R * b) / combined),
            Byte((first.G * a + last.G * b) / combined), Byte((first.B * a + last.B * b) / combined)).ToArgb();
    }

    internal static int Byte(double value) { return (int)Math.Round(Math.Min(255, Math.Max(0, value))); }
    private static double Unit(double value) { return Math.Min(1, Math.Max(0, value)); }
}

internal sealed class SindriPalette
{
    internal const int MaximumSwatches = 128;
    private const int RecentLimit = 16;
    private const string Header = "Sindri colors 1";
    private readonly string path;
    private bool sessionOnly;
    private readonly System.Collections.Generic.List<int> swatches = new System.Collections.Generic.List<int>();
    private readonly System.Collections.Generic.List<int> recent = new System.Collections.Generic.List<int>();
    internal static readonly Color[] Defaults = { Color.Black, Color.White, Color.Gray, Color.Red, Color.Orange,
        Color.Yellow, Color.Lime, Color.Cyan, Color.Blue, Color.Magenta, Color.Transparent };

    internal SindriPalette(string file)
    {
        path = file;
        Read(swatches, recent);
    }

    internal static SindriPalette OpenDefault()
    {
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return new SindriPalette(string.IsNullOrEmpty(local) ? null : Path.Combine(local, "Sindri", "colors.txt"));
    }

    internal Color[] Swatches { get { return swatches.ConvertAll(v => Color.FromArgb(v)).ToArray(); } }
    internal Color[] Recent { get { return recent.ConvertAll(v => Color.FromArgb(v)).ToArray(); } }
    internal bool Contains(Color color) { return swatches.Contains(color.ToArgb()); }

    internal bool Add(Color color)
    {
        return Change((saved, used) =>
        {
            int value = color.ToArgb();
            if (saved.Contains(value)) return;
            if (saved.Count == MaximumSwatches) throw new InvalidOperationException("The saved swatch palette is full.");
            saved.Add(value);
        });
    }

    internal bool Remove(Color color) { return Change((saved, used) => saved.Remove(color.ToArgb())); }

    internal bool Record(Color color)
    {
        return Change((saved, used) =>
        {
            int value = color.ToArgb();
            used.Remove(value);
            used.Insert(0, value);
            if (used.Count > RecentLimit) used.RemoveAt(RecentLimit);
        });
    }

    private bool Change(Action<System.Collections.Generic.List<int>, System.Collections.Generic.List<int>> change)
    {
        if (path == null || sessionOnly) { change(swatches, recent); return path == null; }
        using (var mutex = new System.Threading.Mutex(false, @"Local\SindriColorPalette"))
        {
            bool acquired = false;
            try
            {
                try { acquired = mutex.WaitOne(1200); }
                catch (System.Threading.AbandonedMutexException) { acquired = true; }
                if (!acquired) { change(swatches, recent); sessionOnly = true; return false; }
                var saved = new System.Collections.Generic.List<int>();
                var used = new System.Collections.Generic.List<int>();
                if (!Read(saved, used)) { saved.AddRange(swatches); used.AddRange(recent); }
                change(saved, used);
                swatches.Clear(); swatches.AddRange(saved);
                recent.Clear(); recent.AddRange(used);
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(path));
                    ImageFiles.WriteAtomically(path, temporary =>
                    {
                        using (var writer = new StreamWriter(temporary))
                        {
                            writer.WriteLine(Header);
                            foreach (int value in saved) writer.WriteLine("S " + value.ToString("X8"));
                            foreach (int value in used) writer.WriteLine("R " + value.ToString("X8"));
                        }
                    });
                    return true;
                }
                catch (IOException) { sessionOnly = true; return false; }
                catch (UnauthorizedAccessException) { sessionOnly = true; return false; }
            }
            finally { if (acquired) mutex.ReleaseMutex(); }
        }
    }

    private bool Read(System.Collections.Generic.List<int> saved, System.Collections.Generic.List<int> used)
    {
        if (path == null || !File.Exists(path)) return false;
        try
        {
            if (new FileInfo(path).Length > 16384) return false;
            using (var reader = new StreamReader(path))
            {
                if (reader.ReadLine() != Header) return false;
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    uint number;
                    if (line.Length != 10 || line[1] != ' ' ||
                        !uint.TryParse(line.Substring(2), System.Globalization.NumberStyles.AllowHexSpecifier,
                            System.Globalization.CultureInfo.InvariantCulture, out number)) continue;
                    if (line[0] == 'S' && saved.Count < MaximumSwatches && !saved.Contains(unchecked((int)number))) saved.Add(unchecked((int)number));
                    else if (line[0] == 'R' && used.Count < RecentLimit && !used.Contains(unchecked((int)number))) used.Add(unchecked((int)number));
                }
            }
            return true;
        }
        catch (IOException) { saved.Clear(); used.Clear(); return false; }
        catch (UnauthorizedAccessException) { saved.Clear(); used.Clear(); return false; }
    }
}

internal static class SwatchPaint
{
    internal static void Draw(Graphics graphics, Rectangle area, Color color, int check = 6)
    {
        if (color.A < 255)
        {
            using (var light = new SolidBrush(Color.FromArgb(235, 235, 235)))
            using (var dark = new SolidBrush(Color.FromArgb(177, 177, 177)))
            {
                graphics.FillRectangle(light, area);
                for (int y = 0; y < area.Height; y += check)
                    for (int x = 0; x < area.Width; x += check)
                        if ((x / check + y / check) % 2 != 0)
                            graphics.FillRectangle(dark, area.Left + x, area.Top + y, Math.Min(check, area.Width - x), Math.Min(check, area.Height - y));
            }
        }
        using (var brush = new SolidBrush(color)) graphics.FillRectangle(brush, area);
        graphics.DrawRectangle(SystemPens.ControlDark, area.X, area.Y, area.Width - 1, area.Height - 1);
    }

    internal static Bitmap Icon(Color color)
    {
        var bitmap = new Bitmap(16, 16, PixelFormat.Format32bppArgb);
        using (Graphics graphics = Graphics.FromImage(bitmap)) Draw(graphics, new Rectangle(0, 0, 16, 16), color, 4);
        return bitmap;
    }

}


internal sealed partial class SindriWindow
{
    private readonly System.Collections.Generic.List<EditingDocument> documents = new System.Collections.Generic.List<EditingDocument>();
    private readonly EditorTabs documentTabs = new EditorTabs(true) { Dock = DockStyle.Top, Height = 31, Visible = false };
    private readonly ListBox historyList = new StoneListBox { Dock = DockStyle.Fill, IntegralHeight = false, BorderStyle = BorderStyle.FixedSingle };
    private readonly Timer recoveryTimer = new Timer { Interval = 12000 };
    private readonly System.Collections.Generic.List<ContextMenuStrip> contextMenus =
        new System.Collections.Generic.List<ContextMenuStrip>();
    private bool documentsDisposed;

    private ContextMenuStrip CreateOwnedContextMenu()
    {
        var menu = new ContextMenuStrip { Renderer = EditorTheme.Renderer };
        contextMenus.Add(menu);
        return menu;
    }
    private readonly RecoveryStore recovery = RecoveryStore.ForCurrentUser();
    private EditingDocument currentDocument;
    private ToolStripMenuItem undoCommand, redoCommand, closeTabCommand;
    private bool syncingTabs, applyingHistory, endingWorkspace, recoveryDisabled;
    private bool workspaceReady, closingCheckpoint, workspaceCanClose, closeWhenRestored;
    private const string UpdateWorkspaceVariable = "SINDRI_UPDATE_WORKSPACE";
    private string workspaceFolder, startupImagePath, startupUpdateWorkspace;
    private ProcessStartInfo updateRestart;
    private bool updatingApplication;

    private void RequestUpdate()
    {
        if (closingCheckpoint || endingWorkspace || updatingApplication) return;
        if (bulkRunning || exportingImage)
        {
            status.Text = "Wait for the current operation to finish before updating.";
            return;
        }
        if (!workspaceReady || recoveryDisabled)
        {
            ShowError("Workspace recovery must be available to update from the editor.");
            return;
        }
#if PORTABLE
        CheckPortableUpdate();
#else
        if (!File.Exists(Path.Combine(installationFolder, "Sindri.vbs")) ||
            !File.Exists(Path.Combine(installationFolder, "Launch Sindri.cmd")))
        {
            ShowError("Open Sindri from its installation folder to use Update.");
            return;
        }
        updatingApplication = true;
        Close();
#endif
    }

    private static ProcessStartInfo CreateUpdateRestart(string folder, string workspace)
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "wscript.exe"),
            "\"" + Path.Combine(folder, "Sindri.vbs") + "\"")
        {
            UseShellExecute = false,
            WorkingDirectory = folder,
            CreateNoWindow = true
        };
        start.EnvironmentVariables.Remove("SINDRI_OPEN_IMAGE");
        start.EnvironmentVariables[UpdateWorkspaceVariable] = Path.GetFileName(workspace);
        return start;
    }
    private Task workspaceWrite = Task.FromResult(0);
    private ToolStripMenuItem restoreSessionCommand;

    private void InitializeWorkflow(ToolStripMenuItem file, ToolStripMenuItem edit)
    {
        var create = AddCommand(file, "&New Image", Keys.Control | Keys.N, NewDocument);
        file.DropDownItems.Remove(create);
        file.DropDownItems.Insert(0, create);
        closeTabCommand = AddCommand(file, "&Close Tab", Keys.Control | Keys.W, () => CloseDocument(currentDocument));
        file.DropDownItems.Add(new ToolStripSeparator());
        restoreSessionCommand = AddCommand(file, "Restore previous session on startup", Keys.None, ToggleWorkspaceRestore);
        restoreSessionCommand.Checked = true;
        undoCommand = AddCommand(edit, "&Undo", Keys.Control | Keys.Z, () => StepHistory(-1));
        redoCommand = AddCommand(edit, "&Redo", Keys.Control | Keys.Y, () => StepHistory(1));
        edit.DropDownItems.Remove(undoCommand); edit.DropDownItems.Remove(redoCommand);
        edit.DropDownItems.Insert(0, new ToolStripSeparator());
        edit.DropDownItems.Insert(0, redoCommand); edit.DropDownItems.Insert(0, undoCommand);

        documentTabs.SelectedIndexChanged += delegate
        {
            if (!syncingTabs && documentTabs.SelectedTab != null)
                RunFileAction(() => ActivateDocument((EditingDocument)documentTabs.SelectedTab.Tag));
        };
        documentTabs.CloseRequested += page => RunFileAction(() => CloseDocument((EditingDocument)page.Tag));
        var tabsMenu = CreateOwnedContextMenu();
        tabsMenu.Items.Add("Save", null, delegate { if (currentDocument != null) RunFileAction(() => SaveImage(false)); });
        tabsMenu.Items.Add("Close tab", null, delegate { RunFileAction(() => CloseDocument(currentDocument)); });
        documentTabs.ContextMenuStrip = tabsMenu;
        documentTabs.MouseDown += delegate(object sender, MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Right && e.Button != MouseButtons.Middle) return;
            for (int i = 0; i < documentTabs.TabCount; i++)
            {
                if (!documentTabs.GetTabRect(i).Contains(e.Location)) continue;
                if (e.Button == MouseButtons.Middle)
                    RunFileAction(() => CloseDocument((EditingDocument)documentTabs.TabPages[i].Tag));
                else documentTabs.SelectedIndex = i;
                break;
            }
        };

        historyList.DoubleClick += delegate { if (historyList.SelectedIndex >= 0) RunFileAction(() => RestoreHistory(historyList.SelectedIndex)); };
        historyList.KeyDown += delegate(object sender, KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Enter && historyList.SelectedIndex >= 0)
            { RunFileAction(() => RestoreHistory(historyList.SelectedIndex)); e.SuppressKeyPress = true; }
        };
        var historyMenu = CreateOwnedContextMenu();
        historyMenu.Items.Add("Go to selected step", null, delegate { if (historyList.SelectedIndex >= 0) RunFileAction(() => RestoreHistory(historyList.SelectedIndex)); });
        historyList.ContextMenuStrip = historyMenu;

        var canvasMenu = CreateOwnedContextMenu();
        var selectSliceMode = new ToolStripMenuItem("Select", null, delegate { RunFileAction(() => SetSliceMode(true)); });
        var drawSliceMode = new ToolStripMenuItem("Slice", null, delegate { RunFileAction(() => SetSliceMode(false)); });
        int contextSlice = -1;
        var deleteContextSlice = new ToolStripMenuItem("Delete slice", null, delegate
        {
            if (bulkRunning || currentDocument == null || contextSlice < 0 || contextSlice >= currentDocument.Slices.Count) return;
            RunFileAction(() =>
            {
                if (!currentDocument.IsSliceSelected(contextSlice))
                {
                    currentDocument.SelectedSlice = contextSlice;
                    currentDocument.AdditionalSelectedSlices.Clear();
                }
                DeleteSlice();
            });
        });
        var sliceModeSeparator = new ToolStripSeparator();
        canvasMenu.Items.AddRange(new ToolStripItem[] { selectSliceMode, drawSliceMode, deleteContextSlice, sliceModeSeparator });
        var deselectPixels = canvasMenu.Items.Add("Deselect", null, delegate { if (!bulkRunning && selection != null) ChangeSelection(null, "Deselect"); });
        var layerCut = canvasMenu.Items.Add("Layer via cut", null, delegate { RunFileAction(() => LayerViaSelection(true)); });
        var layerCopy = canvasMenu.Items.Add("Layer via copy", null, delegate { RunFileAction(() => LayerViaSelection(false)); });
        var copyPixels = canvasMenu.Items.Add("Copy image or selection", null, delegate { if (Image != null) RunFileAction(CopyImage); });
        canvasMenu.Items.Add("Paste image", null, delegate { RunFileAction(PasteImage); });
        var fitCanvas = canvasMenu.Items.Add("Fit to window", null, delegate { if (Image != null) preview.SetFit(true); });
        canvasMenu.Opening += delegate(object sender, System.ComponentModel.CancelEventArgs args)
        {
            if (suppressBrushMenu) { args.Cancel = true; return; }
            bool sliceTool = Image != null && ActiveTool == CanvasTool.Slice;
            selectSliceMode.Available = drawSliceMode.Available = sliceModeSeparator.Available = sliceTool;
            deselectPixels.Available = layerCut.Available = layerCopy.Available = !sliceTool;
            selectSliceMode.Enabled = drawSliceMode.Enabled = !bulkRunning;
            selectSliceMode.Checked = selectSlices;
            drawSliceMode.Checked = !selectSlices;
            contextSlice = sliceTool && selectSlices && sliceContextPoint.HasValue && currentDocument != null
                ? currentDocument.Slices.FindLastIndex(slice => slice.Contains(sliceContextPoint.Value)) : -1;
            sliceContextPoint = null;
            deleteContextSlice.Available = contextSlice >= 0;
            deleteContextSlice.Text = contextSlice >= 0 && currentDocument.IsSliceSelected(contextSlice) &&
                currentDocument.AdditionalSelectedSlices.Count > 0 ? "Delete selected slices" : "Delete slice";
            deleteContextSlice.Enabled = !bulkRunning;
            layerCopy.Enabled = !bulkRunning && selection != null && activeLayer != null && activeLayer.Raster != null && !editingMask;
            layerCut.Enabled = layerCopy.Enabled && !activeLayer.IsLocked;
            copyPixels.Enabled = fitCanvas.Enabled = Image != null;
            deselectPixels.Enabled = selection != null;
        };
        preview.ContextMenuStrip = canvasMenu;
        recoveryTimer.Tick += delegate { WriteRecovery(); };
        Shown += delegate { InitializeWorkspace(); };
    }

    protected override bool ProcessCmdKey(ref Message message, Keys keys)
    {
        if (textInput != null && textInput.Focused)
        {
            if (keys == (Keys.Control | Keys.Enter)) { RunFileAction(ApplySidebarText); return true; }
            if (keys == (Keys.Control | Keys.A)) { textInput.SelectAll(); return true; }
            if (keys == (Keys.Control | Keys.C)) { textInput.Copy(); return true; }
            if (keys == (Keys.Control | Keys.X)) { textInput.Cut(); return true; }
            if (keys == (Keys.Control | Keys.V)) { textInput.Paste(); return true; }
            if (keys == (Keys.Control | Keys.Z)) { textInput.Undo(); return true; }
        }
        if (keys == Keys.Enter && toolOptions != null && toolOptions.ContainsFocus)
        {
            for (Control child = Control.FromHandle(message.HWnd); child != null && child != toolOptions; child = child.Parent)
            {
                var field = child as StoneNumericUpDown;
                if (field == null) continue;
                field.CommitEdit();
                preview.Focus();
                return true;
            }
        }
        if (keys == NextTabShortcut || keys == PreviousTabShortcut)
        {
            if (documents.Count > 1)
            {
                int offset = (keys & Keys.Shift) == 0 ? 1 : -1;
                int index = documents.IndexOf(currentDocument);
                RunFileAction(() => ActivateDocument(documents[(index + offset + documents.Count) % documents.Count]));
            }
            return true;
        }
        if (keys == AlternateRedoShortcut)
        {
            RunFileAction(() => StepHistory(1)); return true;
        }
        if (keys == Keys.Delete && layerTree.ContainsFocus)
        {
            // Holding Delete must not remove each layer that becomes selected.
            if (!endingWorkspace && (message.LParam.ToInt64() & (1L << 30)) == 0)
                RunFileAction(DeleteLayer);
            return true;
        }
        if (keys == Keys.Delete && preview.ContainsFocus && ActiveTool == CanvasTool.Slice)
        {
            if (selectSlices && !endingWorkspace && !bulkRunning && !selecting && currentDocument != null &&
                currentDocument.SelectedSlice >= 0 && (message.LParam.ToInt64() & (1L << 30)) == 0)
                RunFileAction(DeleteSlice);
            return true;
        }
        if (NudgeKey(keys)) return true;
        return ProcessToolShortcut(message, keys) || base.ProcessCmdKey(ref message, keys);
    }

    private void NewDocument()
    {
        using (var dialog = new CanvasSizeDialog(new Size(1024, 768), true))
        {
            DialogResult result = dialog.ShowDialog(this);
            if (result == CanvasSizeDialog.ClipboardResult)
            {
                OpenClipboardImage();
                return;
            }
            if (result != DialogResult.OK) return;
            RasterTransform.Validate(dialog.CanvasSize);
            SetImage(new Bitmap(dialog.CanvasSize.Width, dialog.CanvasSize.Height, PixelFormat.Format32bppArgb), "Untitled", null, true);
        }
    }

    private void AddDocument(string title, string path, Size size,
        System.Collections.Generic.List<EditorLayer> content, EditorLayer active, bool modified, string recoveryFile = null)
    {
        var document = new EditingDocument
        {
            Title = title, Path = path, Size = size, Layers = content, Active = active, Dirty = modified,
            SavedRevision = modified ? -1 : 0, RecoveryFile = recoveryFile, Recovered = recoveryFile != null,
            View = CanvasViewport.ViewState.Fit()
        };
        document.Page.Tag = document;
        var all = new System.Collections.Generic.List<EditorLayer>(LayerCompositor.Enumerate(content));
        try { document.History.Add(recoveryFile != null ? "Recovered image" : modified ? "New or imported image" : "Opened image",
            content, size, 0, null, all.IndexOf(active), false, true); }
        catch { document.History.Dispose(); document.Page.Dispose(); throw; }
        document.Page.Text = TabCaption(document);
        documents.Add(document);
        syncingTabs = true;
        try { documentTabs.TabPages.Add(document.Page); documentTabs.Visible = true; }
        finally { syncingTabs = false; }
        ActivateDocument(document);
    }

    private void CaptureDocument()
    {
        if (currentDocument == null) return;
        currentDocument.Title = imageName; currentDocument.Path = sourcePath; currentDocument.Dirty = dirty;
        currentDocument.Size = canvasSize; currentDocument.Active = activeLayer;
        currentDocument.Selection = selection; currentDocument.EditingMask = editingMask;
        currentDocument.View = preview.CaptureView(); currentDocument.RetouchSource = retouchSource;
    }

    private void ActivateDocument(EditingDocument document)
    {
        if (currentDocument == document) return;
        CancelSelectionGesture();
        CaptureDocument();
        ReleaseCanvas();
        currentDocument = document;
        syncingTabs = true;
        try { if (document != null) documentTabs.SelectedTab = document.Page; }
        finally { syncingTabs = false; }
        layers = document == null ? new System.Collections.Generic.List<EditorLayer>() : document.Layers;
        canvasSize = document == null ? Size.Empty : document.Size;
        activeLayer = document == null ? null : document.Active;
        selectedText = activeLayer == null ? null : activeLayer.Text;
        imageName = document == null ? null : document.Title;
        sourcePath = document == null ? null : document.Path;
        dirty = document != null && document.Dirty;
        editingMask = document != null && document.EditingMask;
        retouchSource = document == null ? null : document.RetouchSource;
        textItems.Clear();
        SetCanvasBacking();
        SetSelection(document == null ? null : document.Selection);
        RefreshSlices();
        if (document != null) preview.RestoreView(document.View);
        UpdateRetouchSource();
        SyncTextLayers(); RefreshLayerTree(); RenderLayers(); UpdateStatus();
    }

    private void RecordSliceEdit(string name)
    {
        RecordHistoryEdit(name, false, currentDocument.Slices.ToArray(), currentDocument.SelectedSlice);
    }

    private void RecordEdit(string name, bool pixelsChanged = true)
    {
        RecordHistoryEdit(name, pixelsChanged, null, -1);
    }

    private void RecordGuideEdit(string name)
    {
        RecordHistoryEdit(name, false, null, -1,
            System.Linq.Enumerable.ToArray(currentDocument.VerticalGuides),
            System.Linq.Enumerable.ToArray(currentDocument.HorizontalGuides));
    }

    private void RecordHistoryEdit(string name, bool pixelsChanged, Rectangle[] slices, int selectedSlice,
        int[] verticalGuides = null, int[] horizontalGuides = null)
    {
        if (currentDocument == null || applyingHistory) return;
        SyncTextLayers();
        var all = new System.Collections.Generic.List<EditorLayer>(LayerCompositor.Enumerate(layers));
        long revision = pixelsChanged ? ++currentDocument.NextRevision : currentDocument.History.Current.Content.Revision;
        currentDocument.History.Add(name, layers, canvasSize, revision, selection, all.IndexOf(activeLayer), editingMask,
            pixelsChanged, slices, selectedSlice, verticalGuides, horizontalGuides);
        dirty = revision != currentDocument.SavedRevision;
        CaptureDocument();
        RefreshHistory();
        TidyMemoryLater();
    }

    // Large pictures leave used buffers behind that .NET would otherwise keep for a long time.
    // They are released once nothing has been edited for a moment.
    private Timer tidyTimer;
    private bool tidying;
    private long tidiedBytes;
    private const long WorthTidying = 512L * 1024 * 1024;

    private void TidyMemoryLater()
    {
        if (tidyTimer == null)
        {
            tidyTimer = new Timer { Interval = 3000 };
            tidyTimer.Tick += delegate { TidyMemory(); };
            Disposed += delegate { tidyTimer.Dispose(); };
        }
        tidyTimer.Stop();
        tidyTimer.Start();
    }

    private async void TidyMemory()
    {
        // Wait for the next quiet moment while something is still being drawn or computed.
        if (tidying || drawingDrag || selecting || textDrag || bulkRunning || composingLayers) return;
        tidyTimer.Stop();
        if (UsedMemory() < tidiedBytes + WorthTidying) return;
        tidying = true;
        try
        {
            await System.Threading.Tasks.Task.Run(() =>
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
            });
            tidiedBytes = UsedMemory();
        }
        finally { tidying = false; }
    }

    private static long UsedMemory()
    {
        using (var process = System.Diagnostics.Process.GetCurrentProcess()) return process.PrivateMemorySize64;
    }

    private void ChangeSelection(PixelSelection next, string title)
    {
        if (selection == null && (next == null || next.Bounds.IsEmpty)) return;
        SetSelection(next);
        RecordEdit(title, false);
    }

    private void StepHistory(int direction)
    {
        if (currentDocument == null) return;
        RestoreHistory(currentDocument.History.Index + direction);
    }

    private void RestoreHistory(int index)
    {
        if (bulkRunning) return;
        if (currentDocument == null) return;
        var history = currentDocument.History;
        if (index < 0 || index >= history.Count || index == history.Index) return;
        CancelSelectionGesture();
        var entry = history.At(index);
        bool contentChanged = entry.Content != history.Current.Content;
        if (contentChanged) CancelComposite();
        applyingHistory = true;
        try
        {
            if (contentChanged)
            {
                var replacement = entry.Content.CreateEditableCopy();
                ReleaseCanvas();
                foreach (EditorLayer layer in layers) layer.Dispose();
                layers.Clear(); layers.AddRange(replacement);
                canvasSize = entry.Content.Size;
                textItems.Clear();
                ClearRetouchSource();
                var all = new System.Collections.Generic.List<EditorLayer>(LayerCompositor.Enumerate(layers));
                activeLayer = entry.Active >= 0 && entry.Active < all.Count ? all[entry.Active] : null;
                selectedText = activeLayer == null ? null : activeLayer.Text;
                editingMask = entry.EditMask && activeLayer != null && activeLayer.Mask != null;
                SetCanvasBacking();
                SyncTextLayers();
                if (!ReuseLayerTree()) RefreshLayerTree();
            }
            history.MoveTo(index);
            dirty = entry.Content.Revision != currentDocument.SavedRevision;
            if (!dirty) ForgetRecovery(currentDocument);
            SetSelection(entry.Selection);
            currentDocument.RestoreSlices(entry);
            RefreshSlices();
            if (contentChanged) RenderLayers();
            UpdateStatus();
            CaptureDocument();
        }
        finally { applyingHistory = false; }
    }

    private void RefreshHistory()
    {
        var history = currentDocument == null ? null : currentDocument.History;
        undoCommand.Enabled = history != null && history.Index > 0;
        redoCommand.Enabled = history != null && history.Index + 1 < history.Count;
        closeTabCommand.Enabled = currentDocument != null;
        historyList.BeginUpdate();
        try
        {
            historyList.Items.Clear();
            if (history == null) return;
            for (int i = 0; i < history.Count; i++)
                historyList.Items.Add((i == history.Index ? "> " : "   ") + history.At(i).Name);
            historyList.SelectedIndex = history.Index;
            currentDocument.Title = imageName;
            currentDocument.Dirty = dirty;
            currentDocument.Page.Text = TabCaption(currentDocument);
        }
        finally { historyList.EndUpdate(); }
    }

    private static string TabCaption(EditingDocument document)
    {
        return document.Title + (document.Recovered ? " [Recovered]" : "") + (document.Dirty ? " *" : "");
    }

    private void CloseDocument(EditingDocument document)
    {
        if (document == null) return;
        CaptureDocument();
        if (document.Dirty)
        {
            using (var warning = new DiscardChangesDialog(document.Title))
                if (warning.ShowDialog(this) != DialogResult.Yes) return;
        }
        int index = documents.IndexOf(document);
        if (index < 0) return;
        recovery.DiscardWorkspaceDocument(document.RecoveryId);
        ForgetRecovery(document);
        if (currentDocument == document)
            ActivateDocument(documents.Count == 1 ? null : documents[index == documents.Count - 1 ? index - 1 : index + 1]);
        syncingTabs = true;
        try { documentTabs.TabPages.Remove(document.Page); documents.RemoveAt(index); documentTabs.Visible = documents.Count != 0; }
        finally { syncingTabs = false; }
        document.Dispose();
    }

    private void CloseWorkspace(FormClosingEventArgs e)
    {
        if (!nudge.IsEmpty && e.CloseReason != CloseReason.WindowsShutDown)
        {
            RunFileAction(() => { });
            // Let a large layer finish moving. The window closes right after.
            if (bulkRunning) { closeAfterWork = true; e.Cancel = true; return; }
        }
        if (exportingImage && e.CloseReason != CloseReason.WindowsShutDown)
        {
            closeAfterExport = true;
            status.Text = "Waiting for image export to finish...";
            e.Cancel = true;
            return;
        }
        if (bulkRunning && e.CloseReason != CloseReason.WindowsShutDown)
        {
            closeAfterWork = true;
            if (bulkCancellation != null) bulkCancellation.Cancel();
            e.Cancel = true;
            return;
        }
        if (workspaceCanClose || recoveryDisabled)
        {
            endingWorkspace = true;
            recoveryTimer.Stop();
            return;
        }
        if (e.CloseReason == CloseReason.WindowsShutDown)
        {
            endingWorkspace = true;
            recoveryTimer.Stop();
            return;
        }
        e.Cancel = true;
        if (!workspaceReady) { closeWhenRestored = true; return; }
        if (!closingCheckpoint) FinishWorkspaceClose();
    }

    private async void FinishWorkspaceClose()
    {
        closingCheckpoint = true;
        recoveryTimer.Stop();
        CancelSelectionGesture();
        preview.CancelPan();
        Enabled = false;
        status.Text = "Saving workspace recovery...";
        try
        {
            try { await workspaceWrite; }
            catch (Exception) { /* Retry with the final snapshot. */ }
            await SaveRecoveryBatch();
            if (updatingApplication)
#if PORTABLE
                updateRestart = PortableRestart(portableFolder, workspaceFolder);
#else
                updateRestart = CreateUpdateRestart(installationFolder, workspaceFolder);
#endif
            workspaceCanClose = true;
            BeginInvoke((Action)Close);
        }
        catch (Exception error)
        {
            updatingApplication = false;
            closingCheckpoint = false;
            Enabled = true;
            recoveryTimer.Start();
            ShowError("Could not save your workspace. Sindri is still open. " + error.Message);
        }
    }

    private void ReleaseCanvas()
    {
        CancelComposite();
        baseCompositeDirty = false;
        if (!preview.IsDisposed)
        {
            preview.CancelPan();
            preview.SetSelectionModeCursor(SelectionMode.New);
            preview.TextSelection = null;
            preview.LayerComposite = null;
            preview.ColorPreview = null;
            preview.Image = null;
        }
        if (layerComposite != null) layerComposite.Dispose();
        if (effectComposite != null) effectComposite.Dispose();
        if (emptyCanvas != null) emptyCanvas.Dispose();
        layerComposite = effectComposite = emptyCanvas = null;
    }

    private void DisposeDocuments()
    {
        if (documentsDisposed) return;
        documentsDisposed = true;
        endingWorkspace = true;
        if (bulkCancellation != null) bulkCancellation.Cancel();
        recoveryTimer.Dispose();
        if (!preview.IsDisposed) CancelSelectionGesture();
        ReleaseCanvas();
        syncingTabs = true;
        // Each document owns its page. Disposing the page also detaches it from a live tab control.
        foreach (EditingDocument document in documents) document.Dispose();
        documents.Clear();
        currentDocument = null;
        textItems.Clear();
        foreach (ContextMenuStrip menu in contextMenus) menu.Dispose();
        contextMenus.Clear();
        recovery.Dispose();
    }

    private void MarkDocumentSaved()
    {
        if (currentDocument == null) return;
        currentDocument.SavedRevision = currentDocument.History.Current.Content.Revision;
        currentDocument.Recovered = false;
        CaptureDocument();
        ForgetRecovery(currentDocument);
    }

    private static void ForgetRecovery(EditingDocument document)
    {

        RecoveryStore.Remove(document.RecoveryFile);
        document.RecoveryFile = null;

    }

    private void RestoreRecoveredDocuments()
    {
        try
        {
            foreach (string file in recovery.Claim())
            {
                try
                {
                    using (LayerProject project = LayerProject.Open(file))
                    {
                        var content = new System.Collections.Generic.List<EditorLayer>(project.Layers);
                        var all = new System.Collections.Generic.List<EditorLayer>(LayerCompositor.Enumerate(content));
                        EditorLayer active = project.Active >= 0 && project.Active < all.Count ? all[project.Active] : null;
                        string title = string.IsNullOrWhiteSpace(project.RecoveryTitle) ? "Recovered image" : project.RecoveryTitle;
                        AddDocument(title, project.RecoverySource, project.Size, content, active, true, file);
                        project.Layers.Clear();

                    }
                }
                catch (Exception error)
                {
                    status.Text = "Recovery file could not be opened: " + error.Message;
                }
            }
        }
        catch (Exception error) { status.Text = "Recovery unavailable: " + error.Message; recoveryDisabled = true; }
    }

    private void ToggleWorkspaceRestore()
    {
        bool enabled = !restoreSessionCommand.Checked;
        recovery.RestoreEnabled = enabled;
        restoreSessionCommand.Checked = enabled;
    }

    private async void InitializeWorkspace()
    {
        Enabled = false;
        try
        {
            if (!recoveryDisabled)
            {
                bool restore = recovery.RestoreEnabled;
                restoreSessionCommand.Checked = restore;
                string requestedWorkspace = startupUpdateWorkspace;
                startupUpdateWorkspace = null;
                if (!string.IsNullOrEmpty(requestedWorkspace) && WorkspaceCheckpoint.IsId(requestedWorkspace)) restore = true;
                else requestedWorkspace = null;
                using (WorkspaceSnapshot snapshot = await Task.Run(() =>
                {
                    workspaceFolder = recovery.WorkspaceDirectory(restore, requestedWorkspace);
                    return restore && workspaceFolder != null ? WorkspaceCheckpoint.Read(workspaceFolder) : null;
                }))
                {
                    if (snapshot != null) ApplyWorkspace(snapshot);
                    else if (restore) RestoreRecoveredDocuments();
                }
            }
        }
        catch (Exception error)
        {
            status.Text = "Workspace recovery unavailable: " + error.Message;
            // Keep the previous checkpoint intact if it could not be read.
            recoveryDisabled = true;
        }
        finally
        {
            workspaceReady = true;
            Enabled = true;
        }
        if (!string.IsNullOrEmpty(startupImagePath))
        {
            string path = startupImagePath;
            startupImagePath = null;
            RunFileAction(() => LoadImage(path, false));
        }
        if (!recoveryDisabled)
        {
            recoveryTimer.Start();
            if (documents.Count != 0 && !closeWhenRestored) WriteRecovery();
        }
        if (closeWhenRestored) BeginInvoke((Action)Close);
    }

    // Version 1 stores these groups positionally, without a count. Keep the
    // on-disk order independent of additions and rearrangements in the UI.
    private static readonly Keys[] WorkspaceShortcutKeys = {
        Keys.V, Keys.M, Keys.L, Keys.W, Keys.B, Keys.E, Keys.I,
        Keys.G, Keys.U, Keys.T, Keys.S, Keys.J, Keys.R, Keys.O
    };

    private byte[] CaptureWorkspaceToolSettings()
    {
        using (var stream = new MemoryStream())
        using (var writer = new BinaryWriter(stream))
        {
            writer.Write(2);
            // Workspace tool ID 22 belonged to the retired Background Removal tool.
            int toolIndex = selectionTools.SelectedIndex;
            writer.Write(toolIndex >= 22 ? toolIndex + 1 : toolIndex);
            foreach (Keys key in WorkspaceShortcutKeys)
            {
                var shortcut = Array.Find(toolShortcuts, s => s.Key == key);
                writer.Write(shortcut == null ? 0 : shortcut.Last);
            }
            writer.Write(foreground.ToArgb()); writer.Write(background.ToArgb());
            writer.Write(paletteTargetsForeground);
            writer.Write(wandTolerance); writer.Write(brushSize); writer.Write(brushHardness);
            writer.Write(drawingOpacity); writer.Write(fillTolerance); writer.Write(retouchStrength);
            writer.Write(32); writer.Write(fillShapes); // Preserve the legacy tolerance slot.
            WritePaintSettings(writer, pencilSettings);
            WritePaintSettings(writer, brushSettings);
            writer.Write(wandContiguous);
            writer.Write((int)sliceStyle);
            writer.Write(sliceRatio.Width); writer.Write(sliceRatio.Height);
            writer.Write(sliceSize.Width); writer.Write(sliceSize.Height);
            writer.Write(wandSampleSizeIndex);
            writer.Write(highlightSlices);
            writer.Write(selectSlices);
            writer.Write(snapSlices);
            writer.Write(eyedropperSampleSizeIndex);
            writer.Write(eyedropperAllLayers);
            writer.Write((byte)eraserMode);
            KeepToolSettings();
            foreach (int[] group in toolSettings) foreach (int value in group) writer.Write(value);
            writer.Write(cropRatio); writer.Write(cropTurned); writer.Write(customCropRatio.Width); writer.Write(customCropRatio.Height);
            writer.Write((int)gradientShape); writer.Write(gradientColors); writer.Write(gradientReversed);
            writer.Write(customGradient.Length);
            foreach (GradientStop stop in customGradient) { writer.Write(stop.Position); writer.Write(stop.Color.ToArgb()); }
            return stream.ToArray();
        }
    }

    private void ApplyWorkspaceToolSettings(byte[] data)
    {
        using (var reader = new BinaryReader(new MemoryStream(data, false)))
        {
            int version = reader.ReadInt32();
            if (version != 1 && version != 2) return;
            int tool = reader.ReadInt32();
            if (tool == 22) tool = (int)CanvasTool.Rectangle;
            else if (tool > 22) tool--;
            // The first Crop build wrote an extra C slot before V (303 bytes
            // instead of 299). Earlier versions also have shorter optional tails.
            if (version == 1 && data.Length == 303) reader.ReadInt32();
            var shortcutChoices = new int[WorkspaceShortcutKeys.Length];
            for (int i = 0; i < shortcutChoices.Length; i++) shortcutChoices[i] = reader.ReadInt32();
            foreground = Color.FromArgb(reader.ReadInt32()); background = Color.FromArgb(reader.ReadInt32());
            paletteTargetsForeground = reader.ReadBoolean();
            wandTolerance = reader.ReadInt32(); brushSize = reader.ReadInt32(); brushHardness = reader.ReadInt32();
            drawingOpacity = reader.ReadInt32(); fillTolerance = reader.ReadInt32(); retouchStrength = reader.ReadInt32();
            reader.ReadInt32(); fillShapes = reader.ReadBoolean();
            ReadPaintSettings(reader, pencilSettings);
            ReadPaintSettings(reader, brushSettings);
            wandContiguous = reader.BaseStream.Position == reader.BaseStream.Length || reader.ReadBoolean();
            if (reader.BaseStream.Length - reader.BaseStream.Position >= 5 * sizeof(int))
            {
                sliceStyle = (SliceStyle)Math.Max(0, Math.Min((int)SliceStyle.FixedSize, reader.ReadInt32()));
                sliceRatio = ReadSliceDimensions(reader);
                sliceSize = ReadSliceDimensions(reader);
            }
            wandSampleSizeIndex = ReadColorSampleIndex(reader);
            highlightSlices = reader.BaseStream.Position == reader.BaseStream.Length || reader.ReadBoolean();
            selectSlices = reader.BaseStream.Position < reader.BaseStream.Length && reader.ReadBoolean();
            snapSlices = reader.BaseStream.Position < reader.BaseStream.Length && reader.ReadBoolean();
            eyedropperSampleSizeIndex = ReadColorSampleIndex(reader);
            eyedropperAllLayers = reader.BaseStream.Position == reader.BaseStream.Length || reader.ReadBoolean();
            int mode = version >= 2 && reader.BaseStream.Position < reader.BaseStream.Length ? reader.ReadByte() : 0;
            eraserMode = mode <= (int)EraserMode.Block ? (EraserMode)mode : EraserMode.Brush;
            // Sessions from before separate settings give every tool the shared values.
            bool separate = reader.BaseStream.Length - reader.BaseStream.Position >= 9 * sizeof(int);
            for (int i = 0; i < toolSettings.Length; i++)
                toolSettings[i] = new[] {
                    Math.Max(1, Math.Min(500, separate ? reader.ReadInt32() : brushSize)),
                    Math.Max(0, Math.Min(100, separate ? reader.ReadInt32() : brushHardness)),
                    Math.Max(1, Math.Min(100, separate ? reader.ReadInt32() : drawingOpacity)) };
            if (reader.BaseStream.Position < reader.BaseStream.Length)
            {
                cropRatio = Math.Max(0, Math.Min(CropRatios.Length - 1, reader.ReadInt32()));
                cropTurned = reader.ReadBoolean();
                customCropRatio = new Size(Math.Max(1, Math.Min(9999, reader.ReadInt32())), Math.Max(1, Math.Min(9999, reader.ReadInt32())));
                gradientShape = (GradientShape)Math.Max(0, Math.Min(GradientShapeNames.Length - 1, reader.ReadInt32()));
                gradientColors = Math.Max(0, Math.Min(GradientColorNames.Length - 1, reader.ReadInt32()));
                gradientReversed = reader.ReadBoolean();
                var stops = new GradientStop[Math.Max(2, Math.Min(GradientBar.MostStops, reader.ReadInt32()))];
                double least = 0;
                for (int i = 0; i < stops.Length; i++)
                {
                    double position = reader.ReadDouble();
                    least = position > least ? Math.Min(1, position) : least;
                    stops[i] = new GradientStop(least, Color.FromArgb(reader.ReadInt32()));
                }
                customGradient = stops;
            }
            toolSettingsGroup = -1;
            if (tool >= 0 && tool < selectionTools.Items.Count) selectionTools.SelectedIndex = tool;
            SwitchToolSettings();
            for (int i = 0; i < shortcutChoices.Length; i++)
            {
                var shortcut = Array.Find(toolShortcuts, s => s.Key == WorkspaceShortcutKeys[i]);
                if (shortcut != null && shortcutChoices[i] >= 0 && shortcutChoices[i] < shortcut.Tools.Length)
                    shortcut.Last = shortcutChoices[i];
            }
            RefreshDrawingColors();
            RefreshSlices();
            SyncBrushPanel();
            RefreshToolOptions(Image != null);
        }
    }

    private static int ReadColorSampleIndex(BinaryReader reader)
    {
        int index = reader.BaseStream.Length - reader.BaseStream.Position >= sizeof(int) ? reader.ReadInt32() : 0;
        return index >= 0 && index < ColorSampleSizes.Length ? index : 0;
    }

    private static Size ReadSliceDimensions(BinaryReader reader)
    {
        return new Size(Math.Max(1, Math.Min(32767, reader.ReadInt32())),
            Math.Max(1, Math.Min(32767, reader.ReadInt32())));
    }

    private static void WritePaintSettings(BinaryWriter writer, PaintSettings settings)
    {
        writer.Write(settings.Preset);
        writer.Write(settings.Size);
        writer.Write(settings.Hardness);
        writer.Write(settings.Opacity);
        writer.Write(settings.Flow);
        writer.Write(settings.Smoothing);
        writer.Write(settings.Angle);
        writer.Write(settings.TipShape);
        writer.Write(settings.Roundness);
        writer.Write(settings.Spacing);
        writer.Write(settings.ShapeDynamics);
        writer.Write(settings.Scattering);
        writer.Write(settings.Texture);
        writer.Write(settings.DualBrush);
        writer.Write(settings.ColorDynamics);
        writer.Write(settings.Transfer);
        writer.Write(settings.Noise);
        writer.Write(settings.Symmetry);
        writer.Write(settings.AutoErase);
        writer.Write(settings.Airbrush);
        writer.Write(settings.PenPressure);
        writer.Write(settings.WetEdges);
        writer.Write(settings.BuildUp);
        writer.Write(settings.ProtectTexture);
        writer.Write((int)settings.Mode);
    }

    private static int ReadPaintChoice(BinaryReader reader, int count)
    {
        int index = reader.ReadInt32();
        return index >= 0 && index < count ? index : 0;
    }

    private static void ReadPaintSettings(BinaryReader reader, PaintSettings settings)
    {
        settings.Preset = ReadPaintChoice(reader, 4);
        settings.Size = reader.ReadInt32();
        settings.Hardness = reader.ReadInt32();
        settings.Opacity = reader.ReadInt32();
        settings.Flow = reader.ReadInt32();
        settings.Smoothing = reader.ReadInt32();
        settings.Angle = reader.ReadInt32();
        settings.TipShape = ReadPaintChoice(reader, 2);
        settings.Roundness = reader.ReadInt32();
        settings.Spacing = reader.ReadInt32();
        settings.ShapeDynamics = reader.ReadInt32();
        settings.Scattering = reader.ReadInt32();
        settings.Texture = reader.ReadInt32();
        settings.DualBrush = reader.ReadInt32();
        settings.ColorDynamics = reader.ReadInt32();
        settings.Transfer = reader.ReadInt32();
        settings.Noise = reader.ReadInt32();
        settings.Symmetry = ReadPaintChoice(reader, 4);
        settings.AutoErase = reader.ReadBoolean();
        settings.Airbrush = reader.ReadBoolean();
        settings.PenPressure = reader.ReadBoolean();
        settings.WetEdges = reader.ReadBoolean();
        settings.BuildUp = reader.ReadBoolean();
        settings.ProtectTexture = reader.ReadBoolean();
        settings.Mode = (LayerBlend)ReadPaintChoice(reader, LayerBlendNames.Length);
    }

    private void ApplyWorkspace(WorkspaceSnapshot snapshot)
    {
        ApplyWorkspaceToolSettings(snapshot.ToolSettings);
        Rectangle bounds = snapshot.WindowBounds;
        if (bounds.Width >= MinimumSize.Width && bounds.Height >= MinimumSize.Height &&
            Screen.FromRectangle(bounds).WorkingArea.IntersectsWith(bounds))
            Bounds = bounds;
        if (snapshot.Maximized) WindowState = FormWindowState.Maximized;

        syncingTabs = true;
        EditingDocument active = null;
        try
        {
            foreach (WorkspaceTab tab in snapshot.Tabs)
            {
                DocumentHistory.Entry entry = tab.History.Current;
                var all = new List<EditorLayer>(LayerCompositor.Enumerate(tab.LiveLayers));
                EditorLayer layer = tab.Active >= 0 && tab.Active < all.Count ? all[tab.Active] : null;
                var document = new EditingDocument
                {
                    RecoveryId = tab.Id, Title = tab.Title, Path = tab.Path, Size = entry.Content.Size,
                    Layers = tab.LiveLayers, History = tab.History, Active = layer,
                    EditingMask = tab.EditMask && layer != null && layer.Mask != null,
                    Selection = tab.CustomSelection ? tab.Selection : entry.Selection, View = tab.View,
                    RetouchSource = tab.RetouchSource, Dirty = tab.Dirty, Recovered = tab.Recovered,
                    SavedRevision = tab.SavedRevision, NextRevision = tab.NextRevision,
                    WorkspaceFile = tab.FileName, WorkspaceGeneration = tab.History.Generation,
                    WorkspaceSelection = tab.Selection
                };
                document.RestoreSlices(entry);
                tab.History = null;
                tab.LiveLayers = null;
                document.Page.Tag = document;
                document.Page.Text = TabCaption(document);
                documents.Add(document);
                documentTabs.TabPages.Add(document.Page);
                if (tab.Id == snapshot.ActiveId) active = document;
            }
            documentTabs.Visible = documents.Count != 0;
        }
        finally { syncingTabs = false; }
        if (documents.Count != 0) ActivateDocument(active ?? documents[0]);
    }

    private async void WriteRecovery()
    {
        if (!workspaceReady || endingWorkspace || closingCheckpoint || recoveryDisabled || !workspaceWrite.IsCompleted ||
            bulkRunning || drawingDrag || selecting || textDrag || preview.IsPanning) return;
        try
        {
            workspaceWrite = SaveRecoveryBatch();
            await workspaceWrite;
        }
        catch (Exception error)
        {
            if (!endingWorkspace) status.Text = "Workspace autosave failed: " + error.Message;
        }
    }

    private WorkspaceSnapshot CaptureWorkspace()
    {
        CaptureDocument();
        var snapshot = new WorkspaceSnapshot
        {
            ActiveId = currentDocument == null ? null : currentDocument.RecoveryId,
            WindowBounds = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds,
            Maximized = WindowState == FormWindowState.Maximized,
            ToolSettings = CaptureWorkspaceToolSettings()
        };
        try
        {
            foreach (EditingDocument document in documents)
            {
                var history = document.History;
                bool customSelection = !ReferenceEquals(document.Selection, history.Current.Selection);
                var tab = new WorkspaceTab
                {
                    Id = document.RecoveryId, Title = document.Title, Path = document.Path, FileName = document.WorkspaceFile,
                    Index = history.Index, Active = new List<EditorLayer>(LayerCompositor.Enumerate(document.Layers)).IndexOf(document.Active),
                    NextRevision = document.NextRevision, SavedRevision = document.SavedRevision, Generation = history.Generation,
                    Dirty = document.Dirty, Recovered = document.Recovered, EditMask = document.EditingMask,
                    View = document.View, RetouchSource = document.RetouchSource,
                    CustomSelection = customSelection, Selection = customSelection ? document.Selection : null
                };
                snapshot.Tabs.Add(tab);
                if (tab.FileName == null || tab.Generation != document.WorkspaceGeneration ||
                    !ReferenceEquals(tab.Selection, document.WorkspaceSelection))
                    tab.Entries = history.ShareEntries();
            }
            return snapshot;
        }
        catch { snapshot.Dispose(); throw; }
    }

    private async Task SaveRecoveryBatch()
    {
        if (workspaceFolder == null) workspaceFolder = recovery.WorkspaceDirectory(false);
        using (WorkspaceSnapshot snapshot = CaptureWorkspace())
        {
            await Task.Run(() =>
            {
                WorkspaceCheckpoint.Write(workspaceFolder, snapshot);
                recovery.PruneObsoleteWorkspaces(workspaceFolder);
            });
            if (endingWorkspace) return;
            foreach (WorkspaceTab tab in snapshot.Tabs)
            {
                EditingDocument document = documents.Find(item => item.RecoveryId == tab.Id);
                if (document == null) continue;
                document.WorkspaceFile = tab.FileName;
                document.WorkspaceGeneration = tab.Generation;
                document.WorkspaceSelection = tab.Selection;
                if (document.RecoveryFile != null) ForgetRecovery(document);
            }
        }
    }
}

internal sealed class DocumentHistory : IDisposable
{
    // Recovery can still be writing a snapshot after its document closes.
    // Each displaced tile keeps its delete-on-close backing stream alive.
    internal sealed class Tile
    {
        private byte[] data;
        private FileStream file;
        private long offset;
        internal readonly int Length;
        // Blocks can be shared by several layers and places, but use memory only once.
        internal bool Tracked;
        internal Tile(byte[] bytes) { data = bytes; Length = bytes.Length; }

        internal void Spill(FileStream stream)
        {
            lock (this)
            lock (stream)
            {
                if (data == null) return;
                offset = stream.Seek(0, SeekOrigin.End);
                stream.Write(data, 0, Length);
                file = stream;
                data = null;
            }
        }

        internal byte[] Read()
        {
            lock (this)
            {
                if (data != null) return data;
                var result = new byte[Length];
                lock (file)
                {
                    file.Position = offset;
                    for (int n = 0; n < Length;)
                    {
                        int read = file.Read(result, n, Length - n);
                        if (read == 0) throw new EndOfStreamException();
                        n += read;
                    }
                }
                return result;
            }
        }
    }

    // History owns immutable pixel blocks. Rendering still gets ordinary independent bitmaps.
    internal sealed class PixelPlane
    {
        internal readonly Size Size;
        internal readonly float DpiX, DpiY;
        internal readonly Tile[] Tiles;
        private const int Edge = 128;
        private static readonly byte[] Blank = new byte[Edge * Edge * 4];

        [DllImport("msvcrt.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int memcmp(byte[] left, byte[] right, UIntPtr length);

        internal PixelPlane(Size size, float dpiX, float dpiY)
        {
            Size = size; DpiX = dpiX; DpiY = dpiY;
            Tiles = new Tile[((size.Width + Edge - 1) / Edge) * ((size.Height + Edge - 1) / Edge)];
        }

        internal int TileBytes(int index)
        {
            int columns = (Size.Width + Edge - 1) / Edge;
            return 4 * Math.Min(Edge, Size.Width - index % columns * Edge) *
                Math.Min(Edge, Size.Height - index / columns * Edge);
        }

        internal PixelPlane(Bitmap source, PixelPlane previous)
            : this(source.Size, source.HorizontalResolution, source.VerticalResolution)
        {
            Transfer(source, true, previous != null && previous.Size == Size ? previous : null);
        }

        internal Bitmap Restore()
        {
            var result = new Bitmap(Size.Width, Size.Height, PixelFormat.Format32bppArgb);
            try
            {
                if (DpiX > 0 && DpiY > 0) result.SetResolution(DpiX, DpiY);
                Transfer(result, false, null);
                return result;
            }
            catch { result.Dispose(); throw; }
        }

        private void Transfer(Bitmap bitmap, bool capture, PixelPlane previous)
        {
            var data = bitmap.LockBits(new Rectangle(Point.Empty, Size),
                capture ? ImageLockMode.ReadOnly : ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
            try
            {
                int columns = (Size.Width + Edge - 1) / Edge;
                // Areas of one color, common in masks and fills, share one block.
                var plain = new System.Collections.Concurrent.ConcurrentDictionary<long, Tile>();
                PixelWork.Blocks(Edge * Edge, Tiles.Length, (first, last) =>
                {
                    byte[] scratch = null;
                    for (int i = first; i < last; i++)
                    {
                        int x = i % columns * Edge, y = i / columns * Edge;
                        int stride = Math.Min(Edge, Size.Width - x) * 4;
                        int rows = Math.Min(Edge, Size.Height - y);
                        int length = rows * stride;
                        if (capture && (scratch == null || scratch.Length < length)) scratch = new byte[Edge * Edge * 4];
                        byte[] bytes = capture ? scratch : Tiles[i] == null ? Blank : Tiles[i].Read();
                        for (int j = 0; j < rows; j++)
                        {
                            IntPtr row = IntPtr.Add(data.Scan0, (y + j) * data.Stride + x * 4);
                            if (capture) Marshal.Copy(row, bytes, j * stride, stride);
                            else Marshal.Copy(bytes, j * stride, row, stride);
                        }
                        if (!capture) continue;
                        Tile old = previous == null ? null : previous.Tiles[i];
                        if (memcmp(bytes, old == null ? Blank : old.Read(), (UIntPtr)length) == 0) Tiles[i] = old;
                        else if (old == null || memcmp(bytes, Blank, (UIntPtr)length) != 0)
                        {
                            int same = 4;
                            while (same < length && bytes[same] == bytes[same - 4]) same++;
                            long key = same < length ? 0 : (long)BitConverter.ToInt32(bytes, 0) << 32 | (uint)length;
                            if (same == length && plain.TryGetValue(key, out Tiles[i])) continue;
                            if (bytes.Length != length) Array.Resize(ref bytes, length);
                            Tiles[i] = new Tile(bytes);
                            if (same == length) Tiles[i] = plain.GetOrAdd(key, Tiles[i]);
                            scratch = null;
                        }
                    }
                }, pixelsPerWorker: 262144);
            }
            finally { bitmap.UnlockBits(data); }
        }
    }

    internal sealed class PackedState
    {
        internal readonly byte[] Description;
        internal readonly List<PixelPlane> Planes = new List<PixelPlane>();
        private readonly System.Runtime.CompilerServices.ConditionalWeakTable<Bitmap, Source> sources =
            new System.Runtime.CompilerServices.ConditionalWeakTable<Bitmap, Source>();
        private sealed class Source { internal long Stamp; internal PixelPlane Plane; }

        internal PackedState(byte[] description) { Description = description; }

        internal PackedState(List<EditorLayer> layers, PackedState previous, DocumentHistory owner)
        {
            using (var buffer = new MemoryStream())
            using (var writer = new BinaryWriter(buffer))
            {
                LayerProject.WriteLayers(writer, layers, (output, bitmap) =>
                {
                    Source old = null;
                    if (previous != null) previous.sources.TryGetValue(bitmap, out old);
                    long stamp = BitmapRevision.Read(bitmap);
                    PixelPlane prior = old != null ? old.Plane :
                        previous != null && Planes.Count < previous.Planes.Count ? previous.Planes[Planes.Count] : null;
                    PixelPlane plane = old != null && old.Stamp == stamp ? prior : new PixelPlane(bitmap, prior);
                    if (plane != prior)
                        for (int i = 0; i < plane.Tiles.Length; i++)
                            if (plane.Tiles[i] != null && (prior == null || prior.Size != plane.Size || plane.Tiles[i] != prior.Tiles[i]))
                                owner.Track(plane.Tiles[i]);
                    Planes.Add(plane);
                    sources.GetValue(bitmap, key => new Source { Stamp = stamp, Plane = plane });
                });
                Description = buffer.ToArray();
            }
        }

        // An exact copy uses the pixels that the history already has.
        internal void Share(Bitmap from, Bitmap to)
        {
            Source old;
            if (from == null || to == null || !sources.TryGetValue(from, out old) || old.Stamp != BitmapRevision.Read(from)) return;
            sources.GetValue(to, key => new Source { Stamp = BitmapRevision.Read(to), Plane = old.Plane });
        }

        internal List<EditorLayer> Restore(Size size)
        {
            var layers = new List<EditorLayer>();
            try
            {
                using (var reader = new BinaryReader(new MemoryStream(Description)))
                {
                    int remaining = 10000, index = 0;
                    LayerProject.ReadLayers(reader, size, layers, null, ref remaining, 0, (input, dimensions) =>
                    {
                        if (index >= Planes.Count || Planes[index].Size != dimensions)
                            throw new InvalidDataException("Invalid history pixels.");
                        return Planes[index++].Restore();
                    });
                    if (index != Planes.Count || reader.BaseStream.Position != Description.Length)
                        throw new InvalidDataException("Invalid history layers.");
                }
                return layers;
            }
            catch { foreach (var layer in layers) layer.Dispose(); throw; }
        }
    }

    internal sealed class LayerState : IDisposable
    {
        internal readonly System.Collections.Generic.List<EditorLayer> Layers = new System.Collections.Generic.List<EditorLayer>();
        internal readonly Size Size;
        internal readonly long Revision;
        private readonly System.Collections.Generic.Dictionary<Bitmap, ImmutablePlane> planes =
            new System.Collections.Generic.Dictionary<Bitmap, ImmutablePlane>();
        private int references = 1;

        internal LayerState(System.Collections.Generic.List<EditorLayer> layers, Size size, long revision, LayerState previous = null)
        {
            Size = size; Revision = revision;
            try
            {
                foreach (EditorLayer layer in layers) Layers.Add(CaptureLayer(layer, previous, null));
            }
            catch { Dispose(); throw; }
        }

        internal readonly PackedState Packed;

        internal LayerState(PackedState packed, Size size, long revision)
        {
            Packed = packed; Size = size; Revision = revision;
        }

        internal void ClearRenderCache()
        {
            foreach (ImmutablePlane plane in planes.Values) plane.Dispose();
            planes.Clear();
        }

        private EditorLayer CaptureLayer(EditorLayer layer, LayerState previous, EditorLayer parent)
        {
            var copy = new EditorLayer(layer.Name)
            {
                Parent = parent, Visible = layer.Visible, Locked = layer.Locked,
                Opacity = layer.Opacity, Blend = layer.Blend
            };
            try
            {
                copy.Raster = CapturePlane(layer.Raster, previous);
                copy.OverflowRaster = CapturePlane(layer.OverflowRaster, previous);
                copy.OverflowLocation = layer.OverflowLocation;
                copy.Mask = CapturePlane(layer.Mask, previous);
                copy.OverflowMask = CapturePlane(layer.OverflowMask, previous);
                copy.OverflowMaskLocation = layer.OverflowMaskLocation;
                if (layer.Text != null) copy.Text = layer.Text.Copy();
                if (layer.Children != null)
                {
                    copy.Children = new System.Collections.Generic.List<EditorLayer>();
                    foreach (EditorLayer child in layer.Children) copy.Children.Add(CaptureLayer(child, previous, copy));
                }
                return copy;
            }
            catch { DisposeText(copy); throw; }
        }

        private Bitmap CapturePlane(Bitmap bitmap, LayerState previous)
        {
            if (bitmap == null) return null;
            ImmutablePlane saved;
            if (planes.TryGetValue(bitmap, out saved)) return saved.Bitmap;
            long stamp = BitmapRevision.Read(bitmap);
            if (previous != null && previous.planes.TryGetValue(bitmap, out saved) && saved.Stamp == stamp)
                saved.Share();
            else
            {
                saved = new ImmutablePlane(bitmap, stamp);
                if (previous != null && previous.Packed != null)
                {
                    ImmutablePlane stale;
                    if (previous.planes.TryGetValue(bitmap, out stale)) stale.Dispose();
                    previous.planes[bitmap] = saved.Share();
                }
            }
            planes.Add(bitmap, saved);
            return saved.Bitmap;
        }

        internal LayerState Share()
        {
            System.Threading.Interlocked.Increment(ref references);
            return this;
        }

        internal System.Collections.Generic.List<EditorLayer> CreateEditableCopy()
        {
            if (Packed != null) return Packed.Restore(Size);
            var result = new System.Collections.Generic.List<EditorLayer>();
            try
            {
                foreach (EditorLayer layer in Layers) result.Add(layer.Duplicate());
                return result;
            }
            catch { foreach (EditorLayer layer in result) layer.Dispose(); throw; }
        }

        private static void DisposeText(EditorLayer layer)
        {
            if (layer.Text != null) layer.Text.Dispose();
            if (layer.Children != null) foreach (EditorLayer child in layer.Children) DisposeText(child);
        }

        public void Dispose()
        {
            if (System.Threading.Interlocked.Decrement(ref references) != 0) return;
            foreach (EditorLayer layer in Layers) DisposeText(layer);
            foreach (ImmutablePlane plane in planes.Values) plane.Dispose();
        }
    }

    internal sealed class Entry
    {
        internal string Name;
        internal LayerState Content;
        internal PixelSelection Selection;
        internal int Active;
        internal bool EditMask;
        internal Rectangle[] Slices;
        internal int SelectedSlice = -1;
        internal int[] VerticalGuides, HorizontalGuides;
    }

    private readonly System.Collections.Generic.List<Entry> entries = new System.Collections.Generic.List<Entry>();
    private const long Budget = 192L * 1024 * 1024;
    private readonly Queue<KeyValuePair<WeakReference, int>> resident = new Queue<KeyValuePair<WeakReference, int>>();
    private readonly long budget;
    private long residentBytes;
    private FileStream spool;

    internal DocumentHistory(long memoryBudget = Budget) { budget = memoryBudget; }

    // Older blocks move to disk in the background. Until then they are still read from memory.
    private readonly System.Collections.Concurrent.ConcurrentQueue<Tile> leaving = new System.Collections.Concurrent.ConcurrentQueue<Tile>(),
        kept = new System.Collections.Concurrent.ConcurrentQueue<Tile>();
    private long leavingBytes;
    private int spilling;
    private const long MostLeaving = 768L * 1024 * 1024;

    internal void Track(Tile tile)
    {
        Tile returned;
        // The disk refused these before. Try again with the next edit.
        while (kept.TryDequeue(out returned)) Enlist(returned);
        if (tile.Tracked) return;
        tile.Tracked = true;
        Enlist(tile);
        while (residentBytes > budget && resident.Count > 0)
        {
            var oldest = resident.Peek().Key.Target as Tile;
            residentBytes -= resident.Dequeue().Value;
            if (oldest == null) continue;
            System.Threading.Interlocked.Add(ref leavingBytes, oldest.Length);
            leaving.Enqueue(oldest);
            StartSpill();
        }
        // A slow disk must not let the waiting blocks fill the memory.
        while (System.Threading.Interlocked.Read(ref leavingBytes) > MostLeaving) System.Threading.Thread.Sleep(5);
    }

    private void Enlist(Tile tile)
    {
        resident.Enqueue(new KeyValuePair<WeakReference, int>(new WeakReference(tile), tile.Length));
        residentBytes += tile.Length;
    }

    private void StartSpill()
    {
        if (System.Threading.Interlocked.CompareExchange(ref spilling, 1, 0) == 0) System.Threading.Tasks.Task.Run((Action)SpillLeaving);
    }

    private void SpillLeaving()
    {
        Tile tile;
        bool refused = false;
        while (leaving.TryDequeue(out tile))
        {
            try
            {
                if (!refused)
                {
                    if (spool == null || spool.Length >= 64L * 1024 * 1024)
                        spool = new FileStream(Path.Combine(Path.GetTempPath(), "sindri-" + Guid.NewGuid().ToString("N") + ".undo"),
                            FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 4096,
                            FileOptions.DeleteOnClose | FileOptions.RandomAccess);
                    tile.Spill(spool);
                }
            }
            catch (IOException) { refused = true; }
            catch (UnauthorizedAccessException) { refused = true; }
            if (refused) kept.Enqueue(tile);
            System.Threading.Interlocked.Add(ref leavingBytes, -tile.Length);
        }
        System.Threading.Interlocked.Exchange(ref spilling, 0);
        // A block can arrive after the last look and before this worker is marked as finished.
        if (!leaving.IsEmpty) StartSpill();
    }

    internal long Generation { get; private set; }
    internal int Index { get; private set; }
    internal int Count { get { return entries.Count; } }
    internal Entry Current { get { return entries.Count == 0 ? null : entries[Index]; } }
    internal Entry At(int index) { return entries[index]; }

    internal void Add(string name, System.Collections.Generic.List<EditorLayer> layers, Size size, long revision,
        PixelSelection selection, int active, bool editMask, bool pixelsChanged,
        Rectangle[] slices = null, int selectedSlice = -1, int[] verticalGuides = null, int[] horizontalGuides = null)
    {
        LayerState content = pixelsChanged || Current == null
            ? new LayerState(new PackedState(layers, Current == null ? null : Current.Content.Packed, this), size, revision)
            : Current.Content.Share();
        if (Current != null && Current.Content != content) Current.Content.ClearRenderCache();
        if (slices == null && Current != null)
        {
            slices = Current.Slices;
            selectedSlice = Current.SelectedSlice;
        }
        if (Current != null)
        {
            verticalGuides = verticalGuides ?? Current.VerticalGuides;
            horizontalGuides = horizontalGuides ?? Current.HorizontalGuides;
        }
        while (entries.Count > Index + 1) Remove(entries.Count - 1);
        entries.Add(new Entry { Content = content, Name = name, Selection = selection, Active = active,
            EditMask = editMask, Slices = slices, SelectedSlice = selectedSlice,
            VerticalGuides = verticalGuides, HorizontalGuides = horizontalGuides });
        Generation++;
        Index = entries.Count - 1;
    }

    internal void MoveTo(int index)
    {
        if (Current != null && Current.Content != entries[index].Content) Current.Content.ClearRenderCache();
        Index = index;
    }

    internal Entry[] ShareEntries()
    {
        Entry[] snapshot = entries.ToArray();
        foreach (Entry entry in snapshot) entry.Content.Share();
        return snapshot;
    }

    internal void AppendRestored(Entry entry) { entries.Add(entry); }

    private void Remove(int index)
    {
        entries[index].Content.Dispose();
        entries.RemoveAt(index);
    }

    public void Dispose() { while (entries.Count != 0) Remove(entries.Count - 1); }
}

internal sealed class EditingDocument : IDisposable
{
    // Where the Eraser last stopped, for Shift+click.
    internal PointF? EraseEnd, PaintEnd;
    internal Size EraseEndCanvas, PaintEndCanvas;
    internal System.Collections.Generic.List<EditorLayer> Layers = new System.Collections.Generic.List<EditorLayer>();
    internal DocumentHistory History = new DocumentHistory();
    internal string RecoveryId = Guid.NewGuid().ToString("N");
    internal string WorkspaceFile;
    internal long WorkspaceGeneration = -1;
    internal PixelSelection WorkspaceSelection;
    internal readonly TabPage Page = new TabPage();
    internal Size Size;
    internal string Title, Path, RecoveryFile;
    internal EditorLayer Active;
    internal PixelSelection Selection;
    internal readonly System.Collections.Generic.List<Rectangle> Slices = new System.Collections.Generic.List<Rectangle>();
    internal int SelectedSlice = -1;
    internal void RestoreSlices(DocumentHistory.Entry entry)
    {
        Slices.Clear();
        if (entry.Slices != null) Slices.AddRange(entry.Slices);
        SelectedSlice = entry.SelectedSlice;
        AdditionalSelectedSlices.Clear();
        VerticalGuides.Clear();
        HorizontalGuides.Clear();
        if (entry.VerticalGuides != null) VerticalGuides.UnionWith(entry.VerticalGuides);
        if (entry.HorizontalGuides != null) HorizontalGuides.UnionWith(entry.HorizontalGuides);
    }

    internal readonly HashSet<int> AdditionalSelectedSlices = new HashSet<int>();
    internal bool IsSliceSelected(int index) { return index == SelectedSlice || AdditionalSelectedSlices.Contains(index); }
    internal readonly System.Collections.Generic.SortedSet<int> VerticalGuides = new System.Collections.Generic.SortedSet<int>();
    internal readonly System.Collections.Generic.SortedSet<int> HorizontalGuides = new System.Collections.Generic.SortedSet<int>();
    internal CanvasViewport.ViewState View;
    internal Point? RetouchSource;
    internal bool EditingMask, Dirty, Recovered;
    internal long NextRevision, SavedRevision;


    public void Dispose()
    {
        foreach (EditorLayer layer in Layers) layer.Dispose();
        Layers.Clear();
        History.Dispose();
        Page.Dispose();
    }
}

internal sealed class WorkspaceTab : IDisposable
{
    internal string Id, Title, Path, FileName;
    internal int Index, Active;
    internal long NextRevision, SavedRevision, Generation;
    internal bool Dirty, EditMask, Recovered, CustomSelection;
    internal CanvasViewport.ViewState View;
    internal Point? RetouchSource;
    internal PixelSelection Selection;
    internal DocumentHistory.Entry[] Entries;
    internal DocumentHistory History;
    internal List<EditorLayer> LiveLayers;

    public void Dispose()
    {
        if (Entries != null)
            foreach (var entry in Entries) entry.Content.Dispose();
        if (History != null) History.Dispose();
        if (LiveLayers != null)
            foreach (var layer in LiveLayers) layer.Dispose();
    }
}

internal sealed class WorkspaceSnapshot : IDisposable
{
    internal readonly List<WorkspaceTab> Tabs = new List<WorkspaceTab>();
    internal string ActiveId;
    internal Rectangle WindowBounds;
    internal bool Maximized;
    internal byte[] ToolSettings;

    public void Dispose() { foreach (var tab in Tabs) tab.Dispose(); }
}

internal static class WorkspaceCheckpoint
{
    internal const string Manifest = "workspace.session";
    private const string Signature = "SindriWorkspace1";
    private const string LegacyHistorySignature = "SindriWorkspaceHistory1";
    private const string SliceHistorySignature = "SindriWorkspaceHistory2";
    private const string GuideHistorySignature = "SindriWorkspaceHistory3";
    private const string HistorySignature = "SindriWorkspaceHistory4";

    internal static bool IsId(string value)
    {
        Guid id;
        return Guid.TryParseExact(value, "N", out id);
    }

    private static bool IsHistoryName(string value, string id)
    {
        string[] pieces = value.Split('.');
        return pieces.Length == 3 && pieces[0] == id && IsId(pieces[1]) && pieces[2] == "history";
    }

    internal static void Discard(string folder, string id)
    {
        if (!IsId(id)) throw new InvalidDataException("Invalid document ID.");
        DurableWrite(Path.Combine(folder, id + ".discarded"), writer => writer.Write(id));
    }

    internal static void Write(string folder, WorkspaceSnapshot snapshot)
    {
        if (folder == null) throw new IOException("The recovery directory is unavailable.");
        foreach (WorkspaceTab tab in snapshot.Tabs)
        {
            if (tab.Entries == null) continue;
            tab.FileName = tab.Id + "." + Guid.NewGuid().ToString("N") + ".history";
            WriteHistory(Path.Combine(folder, tab.FileName), tab);
        }
        DurableWrite(Path.Combine(folder, Manifest), writer =>
        {
            writer.Write(Signature);
            writer.Write(snapshot.ActiveId ?? "");
            Rectangle bounds = snapshot.WindowBounds;
            writer.Write(bounds.X); writer.Write(bounds.Y); writer.Write(bounds.Width); writer.Write(bounds.Height);
            writer.Write(snapshot.Maximized);
            writer.Write(snapshot.ToolSettings.Length);
            writer.Write(snapshot.ToolSettings);
            writer.Write(snapshot.Tabs.Count);
            foreach (WorkspaceTab tab in snapshot.Tabs) WriteTab(writer, tab);
        });

        var retained = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (WorkspaceTab tab in snapshot.Tabs)
        {
            retained.Add(tab.FileName);
            retained.Add(tab.Id + ".discarded");
        }
        foreach (string file in Directory.GetFiles(folder))
        {
            string name = Path.GetFileName(file);
            if (retained.Contains(name)) continue;
            if (name.EndsWith(".history", StringComparison.Ordinal) || name.EndsWith(".discarded", StringComparison.Ordinal) ||
                name.StartsWith(".sindri-", StringComparison.Ordinal) && name.EndsWith(".tmp", StringComparison.Ordinal))
                RecoveryStore.Remove(file);
        }
    }

    internal static WorkspaceSnapshot Read(string folder)
    {
        string path = Path.Combine(folder, Manifest);
        if (!File.Exists(path)) return null;
        var snapshot = new WorkspaceSnapshot();
        try
        {
            using (var reader = new BinaryReader(File.OpenRead(path)))
            {
                if (reader.ReadString() != Signature) throw new InvalidDataException("Unrecognized Sindri workspace.");
                snapshot.ActiveId = reader.ReadString();
                snapshot.WindowBounds = new Rectangle(reader.ReadInt32(), reader.ReadInt32(), reader.ReadInt32(), reader.ReadInt32());
                snapshot.Maximized = reader.ReadBoolean();
                snapshot.ToolSettings = ReadExact(reader, ReadCount(reader, 4096));
                int count = ReadCount(reader, 4096);
                var seen = new HashSet<string>(StringComparer.Ordinal);
                for (int i = 0; i < count; i++)
                {
                    WorkspaceTab tab = ReadTab(reader);
                    if (!seen.Add(tab.Id)) throw new InvalidDataException("Duplicate document ID in workspace.");
                    if (File.Exists(Path.Combine(folder, tab.Id + ".discarded"))) continue;
                    snapshot.Tabs.Add(tab);
                    ReadHistory(Path.Combine(folder, tab.FileName), tab);
                }
                if (reader.BaseStream.Position != reader.BaseStream.Length)
                    throw new InvalidDataException("Unexpected workspace data.");
            }
            return snapshot;
        }
        catch { snapshot.Dispose(); throw; }
    }

    private static void WriteTab(BinaryWriter writer, WorkspaceTab tab)
    {
        writer.Write(tab.Id); writer.Write(tab.FileName); writer.Write(tab.Title); writer.Write(tab.Path ?? "");
        writer.Write(tab.Index); writer.Write(tab.Active); writer.Write(tab.NextRevision); writer.Write(tab.SavedRevision);
        writer.Write(tab.Dirty); writer.Write(tab.EditMask); writer.Write(tab.Recovered); writer.Write(tab.CustomSelection);
        writer.Write(tab.View.IsFit); writer.Write(tab.View.Scale); writer.Write(tab.View.X); writer.Write(tab.View.Y);
        writer.Write(tab.RetouchSource.HasValue);
        if (tab.RetouchSource.HasValue) { writer.Write(tab.RetouchSource.Value.X); writer.Write(tab.RetouchSource.Value.Y); }
    }

    private static WorkspaceTab ReadTab(BinaryReader reader)
    {
        var tab = new WorkspaceTab { Id = reader.ReadString(), FileName = reader.ReadString(), Title = reader.ReadString(),
            Path = reader.ReadString(), Index = reader.ReadInt32(), Active = reader.ReadInt32(),
            NextRevision = reader.ReadInt64(), SavedRevision = reader.ReadInt64(), Dirty = reader.ReadBoolean(),
            EditMask = reader.ReadBoolean(), Recovered = reader.ReadBoolean(), CustomSelection = reader.ReadBoolean() };
        if (!IsId(tab.Id) || !IsHistoryName(tab.FileName, tab.Id)) throw new InvalidDataException("Invalid history file name.");
        if (tab.Path.Length == 0) tab.Path = null;
        tab.View = new CanvasViewport.ViewState { IsFit = reader.ReadBoolean(), Scale = reader.ReadDouble(),
            X = reader.ReadDouble(), Y = reader.ReadDouble() };
        if (!(tab.View.Scale >= CanvasViewport.MinimumZoom && tab.View.Scale <= CanvasViewport.MaximumZoom) ||
            !Finite(tab.View.X) || !Finite(tab.View.Y)) throw new InvalidDataException("Invalid canvas view.");
        if (reader.ReadBoolean()) tab.RetouchSource = new Point(reader.ReadInt32(), reader.ReadInt32());
        return tab;
    }

    private static bool Finite(double value) { return !double.IsInfinity(value) && !double.IsNaN(value); }

    private static void WriteHistory(string path, WorkspaceTab tab)
    {
        ImageFiles.WriteAtomically(path, staged =>
        {
            using (var file = File.Create(staged))
            {
                using (var zip = new System.IO.Compression.DeflateStream(file, System.IO.Compression.CompressionLevel.Fastest, true))
                using (var writer = new BinaryWriter(zip))
                {
                    writer.Write(HistorySignature);
                    var states = new Dictionary<DocumentHistory.LayerState, int>();
                    var planes = new Dictionary<DocumentHistory.PixelPlane, int>();
                    var tiles = new Dictionary<DocumentHistory.Tile, int>();
                    var selections = new Dictionary<PixelSelection, int>();
                    var slices = new Dictionary<Rectangle[], int>();
                    writer.Write(tab.Entries.Length);
                    foreach (var entry in tab.Entries)
                    {
                        writer.Write(entry.Name); writer.Write(entry.Active); writer.Write(entry.EditMask);
                        if (WriteReference(writer, states, entry.Content))
                        {
                            Size size = entry.Content.Size;
                            writer.Write(size.Width); writer.Write(size.Height); writer.Write(entry.Content.Revision);
                            var packed = entry.Content.Packed;
                            writer.Write(packed.Description.Length);
                            writer.Write(packed.Description);
                            writer.Write(packed.Planes.Count);
                            foreach (var plane in packed.Planes)
                            {
                                if (!WriteReference(writer, planes, plane)) continue;
                                WritePlane(writer, plane, tiles);
                            }
                        }
                        WriteSelection(writer, selections, entry.Selection);
                        writer.Write(entry.SelectedSlice);
                        if (entry.Slices == null) writer.Write(-1);
                        else if (WriteReference(writer, slices, entry.Slices))
                        {
                            writer.Write(entry.Slices.Length);
                            foreach (Rectangle slice in entry.Slices)
                            {
                                writer.Write(slice.X); writer.Write(slice.Y);
                                writer.Write(slice.Width); writer.Write(slice.Height);
                            }
                        }
                        WriteGuidePositions(writer, entry.VerticalGuides);
                        WriteGuidePositions(writer, entry.HorizontalGuides);
                    }
                    WriteSelection(writer, selections, tab.Selection);
                }
                file.Flush(true);
            }
        });
    }

    private static void WriteGuidePositions(BinaryWriter writer, int[] positions)
    {
        writer.Write(positions == null ? 0 : positions.Length);
        if (positions != null)
            foreach (int position in positions) writer.Write(position);
    }

    private static int[] ReadGuidePositions(BinaryReader reader)
    {
        var positions = new int[ReadCount(reader, 32767)];
        for (int i = 0; i < positions.Length; i++) positions[i] = reader.ReadInt32();
        return positions;
    }

    private static bool WriteReference<T>(BinaryWriter writer, Dictionary<T, int> known, T item)
    {
        int id;
        if (known.TryGetValue(item, out id)) { writer.Write(id); return false; }
        writer.Write(known.Count);
        known.Add(item, known.Count);
        return true;
    }

    private static void WriteSelection(BinaryWriter writer, Dictionary<PixelSelection, int> known, PixelSelection selection)
    {
        if (selection == null) { writer.Write(-1); return; }
        if (!WriteReference(writer, known, selection)) return;
        writer.Write(selection.Width); writer.Write(selection.Height); writer.Write(selection.Coverage);
    }

    internal static void WritePlane(BinaryWriter writer, DocumentHistory.PixelPlane plane, Dictionary<DocumentHistory.Tile, int> tiles)
    {
        writer.Write(plane.Size.Width); writer.Write(plane.Size.Height);
        writer.Write(plane.DpiX); writer.Write(plane.DpiY);
        foreach (var tile in plane.Tiles)
        {
            if (tile == null) writer.Write(-1);
            else if (WriteReference(writer, tiles, tile)) writer.Write(tile.Read());
        }
    }

    private static DocumentHistory.PackedState ReadPacked(BinaryReader reader,
        List<DocumentHistory.PixelPlane> known, List<DocumentHistory.Tile> tiles, DocumentHistory history)
    {
        var packed = new DocumentHistory.PackedState(ReadExact(reader, ReadCount(reader, 128 * 1024 * 1024)));
        int count = ReadCount(reader, 40000);
        for (int p = 0; p < count; p++)
        {
            int id = ReadCount(reader, known.Count);
            if (id == known.Count)
            {
                var size = new Size(reader.ReadInt32(), reader.ReadInt32());
                RasterTransform.Validate(size);
                var plane = new DocumentHistory.PixelPlane(size, reader.ReadSingle(), reader.ReadSingle());
                for (int i = 0; i < plane.Tiles.Length; i++)
                {
                    int tile = reader.ReadInt32();
                    if (tile == -1) continue;
                    if (tile < 0 || tile > tiles.Count) throw new InvalidDataException("Invalid history tile.");
                    int bytes = plane.TileBytes(i);
                    if (tile == tiles.Count)
                    {
                        var block = new DocumentHistory.Tile(ReadExact(reader, bytes));
                        history.Track(block);
                        tiles.Add(block);
                    }
                    if (tiles[tile].Length != bytes) throw new InvalidDataException("Invalid history tile size.");
                    plane.Tiles[i] = tiles[tile];
                }
                known.Add(plane);
            }
            packed.Planes.Add(known[id]);
        }
        return packed;
    }

    private static void ReadHistory(string path, WorkspaceTab tab)
    {
        tab.History = new DocumentHistory();
        var states = new List<DocumentHistory.LayerState>();
        var packedPlanes = new List<DocumentHistory.PixelPlane>();
        var tiles = new List<DocumentHistory.Tile>();
        var planes = new List<Bitmap>();
        var selections = new List<PixelSelection>();
        var slices = new List<Rectangle[]>();
        try
        {
            using (var file = File.OpenRead(path))
            using (var zip = new System.IO.Compression.DeflateStream(file, System.IO.Compression.CompressionMode.Decompress))
            using (var reader = new BinaryReader(zip))
            {
                string signature = reader.ReadString();
                if (signature != HistorySignature && signature != GuideHistorySignature &&
                    signature != SliceHistorySignature && signature != LegacyHistorySignature)
                    throw new InvalidDataException("Unrecognized Sindri history.");
                int count = ReadCount(reader, int.MaxValue);
                if (tab.Index < 0 || tab.Index >= count) throw new InvalidDataException("Invalid history cursor.");
                for (int n = 0; n < count; n++)
                {
                    var entry = new DocumentHistory.Entry { Name = reader.ReadString(), Active = reader.ReadInt32(), EditMask = reader.ReadBoolean() };
                    int stateId = ReadCount(reader, states.Count);
                    if (stateId == states.Count)
                    {
                        var size = new Size(reader.ReadInt32(), reader.ReadInt32());
                        RasterTransform.Validate(size);
                        long revision = reader.ReadInt64();
                        if (signature == HistorySignature)
                            states.Add(new DocumentHistory.LayerState(ReadPacked(reader, packedPlanes, tiles, tab.History), size, revision));
                        else
                        {
                            var layers = new List<EditorLayer>();
                            try
                            {
                                int remaining = 10000;
                                LayerProject.ReadLayers(reader, size, layers, null, ref remaining, 0,
                                    (input, dimensions) => ReadPlaneReference(input, dimensions, planes));
                                var previous = states.Count == 0 ? null : states[states.Count - 1].Packed;
                                states.Add(new DocumentHistory.LayerState(new DocumentHistory.PackedState(layers, previous, tab.History), size, revision));
                            }
                            finally
                            {
                                // Planes are shared by all decoded trees and are released separately.
                                foreach (EditorLayer layer in LayerCompositor.Enumerate(layers))
                                    if (layer.Text != null) layer.Text.Dispose();
                            }
                        }
                    }
                    entry.Selection = ReadSelection(reader, selections, states[stateId].Size);
                    if (signature != LegacyHistorySignature)
                    {
                        entry.SelectedSlice = reader.ReadInt32();
                        int id = reader.ReadInt32();
                        if (id < -1 || id > slices.Count) throw new InvalidDataException("Invalid slice history reference.");
                        if (id == slices.Count)
                        {
                            var regions = new Rectangle[ReadCount(reader, 1000000)];
                            for (int i = 0; i < regions.Length; i++)
                                regions[i] = new Rectangle(reader.ReadInt32(), reader.ReadInt32(), reader.ReadInt32(), reader.ReadInt32());
                            slices.Add(regions);
                        }
                        if (id >= 0) entry.Slices = slices[id];
                        if (entry.SelectedSlice < -1 || (entry.SelectedSlice >= 0 &&
                            (entry.Slices == null || entry.SelectedSlice >= entry.Slices.Length)))
                            throw new InvalidDataException("Invalid selected slice.");
                    }
                    if (signature == HistorySignature || signature == GuideHistorySignature)
                    {
                        entry.VerticalGuides = ReadGuidePositions(reader);
                        entry.HorizontalGuides = ReadGuidePositions(reader);
                    }
                    entry.Content = states[stateId].Share();
                    tab.History.AppendRestored(entry);
                }

                tab.History.MoveTo(tab.Index);
                Size currentSize = tab.History.Current.Content.Size;
                PixelSelection custom = ReadSelection(reader, selections, currentSize);
                tab.Selection = tab.CustomSelection ? custom : null;
                if (zip.ReadByte() != -1) throw new InvalidDataException("Unexpected data after workspace history.");
                tab.LiveLayers = tab.History.Current.Content.CreateEditableCopy();
            }
        }
        finally
        {
            foreach (var state in states) state.Dispose();
            foreach (var plane in planes) plane.Dispose();
        }
    }

    private static PixelSelection ReadSelection(BinaryReader reader, List<PixelSelection> known, Size size)
    {
        int id = reader.ReadInt32();
        if (id == -1) return null;
        if (id < 0 || id > known.Count) throw new InvalidDataException("Invalid selection reference.");
        if (id == known.Count)
        {
            if (reader.ReadInt32() != size.Width || reader.ReadInt32() != size.Height)
                throw new InvalidDataException("Selection dimensions differ from the canvas.");
            known.Add(new PixelSelection(size.Width, size.Height, ReadExact(reader, checked(size.Width * size.Height))));
        }
        PixelSelection selection = known[id];
        if (selection.Width != size.Width || selection.Height != size.Height) throw new InvalidDataException("Selection dimensions differ from the canvas.");
        return selection;
    }

    private static Bitmap ReadPlaneReference(BinaryReader reader, Size size, List<Bitmap> planes)
    {
        int id = ReadCount(reader, planes.Count);
        if (id == planes.Count) planes.Add(ReadPlane(reader, size));
        if (planes[id].Size != size) throw new InvalidDataException("Plane dimensions differ from the canvas.");
        return planes[id];
    }

    private static Bitmap ReadPlane(BinaryReader reader, Size size)
    {
        float dpiX = reader.ReadSingle(), dpiY = reader.ReadSingle();
        var plane = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppArgb);
        try
        {
            if (dpiX > 0 && dpiY > 0 && Finite(dpiX) && Finite(dpiY)) plane.SetResolution(dpiX, dpiY);
            BitmapData data = plane.LockBits(new Rectangle(Point.Empty, size), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
            try
            {
                var row = new byte[checked(size.Width * 4)];
                for (int y = 0; y < size.Height; y++)
                {
                    Fill(reader, row);
                    Marshal.Copy(row, 0, IntPtr.Add(data.Scan0, y * data.Stride), row.Length);
                }
            }
            finally { plane.UnlockBits(data); }
            return plane;
        }
        catch { plane.Dispose(); throw; }
    }

    private static int ReadCount(BinaryReader reader, int max)
    {
        int count = reader.ReadInt32();
        if (count < 0 || count > max) throw new InvalidDataException("Invalid workspace count.");
        return count;
    }

    private static byte[] ReadExact(BinaryReader reader, int count)
    {
        var buffer = new byte[count];
        Fill(reader, buffer);
        return buffer;
    }

    private static void Fill(BinaryReader reader, byte[] buffer)
    {
        int offset = 0;
        while (offset != buffer.Length)
        {
            int read = reader.Read(buffer, offset, buffer.Length - offset);
            if (read == 0) throw new EndOfStreamException();
            offset += read;
        }
    }

    private static void DurableWrite(string path, Action<BinaryWriter> write)
    {
        ImageFiles.WriteAtomically(path, staged =>
        {
            using (var file = File.Create(staged))
            using (var writer = new BinaryWriter(file))
            {
                write(writer);
                writer.Flush();
                file.Flush(true);
            }
        });
    }
}

internal sealed class RecoveryStore : IDisposable
{
    private readonly string root;
    private string session;
    private FileStream lease;

    internal RecoveryStore(string directory) { root = directory; }

    internal static RecoveryStore ForCurrentUser()
    {
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return new RecoveryStore(string.IsNullOrEmpty(local) ? null : Path.Combine(local, "Sindri", "Recovery"));
    }

    internal string Destination(string id)
    {
        if (root == null) return null;
        EnsureSession();
        return Path.Combine(session, id + ".recovery");
    }

    internal bool RestoreEnabled
    {
        get
        {
            if (root == null) return true;
            string file = Path.Combine(root, "restore-session.txt");
            return !File.Exists(file) || File.ReadAllText(file) != "off";
        }
        set
        {
            if (root == null) throw new IOException("The recovery directory is unavailable.");
            Directory.CreateDirectory(root);
            ImageFiles.WriteAtomically(Path.Combine(root, "restore-session.txt"),
                staged => File.WriteAllText(staged, value ? "on" : "off"));
        }
    }

    internal string WorkspaceDirectory(bool restore, string requestedWorkspace = null)
    {
        if (root == null) return null;
        if (lease != null) return session;
        if (restore && Directory.Exists(root))
        {
            var candidates = new List<string>();
            foreach (string folder in Directory.GetDirectories(root))
                if ((requestedWorkspace == null || requestedWorkspace == Path.GetFileName(folder)) &&
                    WorkspaceCheckpoint.IsId(Path.GetFileName(folder)) &&
                    File.Exists(Path.Combine(folder, WorkspaceCheckpoint.Manifest))) candidates.Add(folder);
            candidates.Sort((a, b) => File.GetLastWriteTimeUtc(Path.Combine(b, WorkspaceCheckpoint.Manifest))
                .CompareTo(File.GetLastWriteTimeUtc(Path.Combine(a, WorkspaceCheckpoint.Manifest))));
            foreach (string folder in candidates)
            {
                try
                {
                    lease = new FileStream(Path.Combine(folder, "session.lock"), FileMode.OpenOrCreate,
                        FileAccess.ReadWrite, FileShare.None);
                    session = folder;
                    return session;
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
        EnsureSession();
        return session;
    }

    internal void PruneObsoleteWorkspaces(string current)
    {
        try
        {
            var folders = new List<string>(Directory.GetDirectories(root));
            folders.RemoveAll(folder => folder == current || !WorkspaceCheckpoint.IsId(Path.GetFileName(folder)));
            folders.Sort((left, right) => Directory.GetLastWriteTimeUtc(right).CompareTo(Directory.GetLastWriteTimeUtc(left)));
            int retained = 0;
            foreach (string folder in folders)
            {
                string lockFile = Path.Combine(folder, "session.lock");
                try
                {
                    using (var abandoned = new FileStream(lockFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                    {
                        if (File.Exists(Path.Combine(folder, WorkspaceCheckpoint.Manifest)) && retained++ < 2) continue;
                        foreach (string file in Directory.GetFiles(folder))
                        {
                            string name = Path.GetFileName(file);
                            if (name == WorkspaceCheckpoint.Manifest || name.EndsWith(".history", StringComparison.Ordinal) ||
                                name.EndsWith(".discarded", StringComparison.Ordinal) ||
                                name.StartsWith(".sindri-", StringComparison.Ordinal) && name.EndsWith(".tmp", StringComparison.Ordinal))
                                Remove(file);
                        }
                    }
                    CleanEmptySession(folder);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    internal void DiscardWorkspaceDocument(string id)
    {
        if (session == null) return;
        WorkspaceCheckpoint.Discard(session, id);
    }

    private void EnsureSession()
    {
        if (lease != null) return;
        session = Path.Combine(root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(session);
        lease = new FileStream(Path.Combine(session, "session.lock"), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
    }

    internal System.Collections.Generic.List<string> Claim()
    {
        var owned = new System.Collections.Generic.List<string>();
        if (root == null || !Directory.Exists(root)) return owned;
        foreach (string folder in Directory.GetDirectories(root))
        {
            Guid sessionId;
            if (folder == session || !Guid.TryParseExact(Path.GetFileName(folder), "N", out sessionId)) continue;
            try
            {
                using (var abandoned = new FileStream(Path.Combine(folder, "session.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
                {
                    foreach (string path in Directory.GetFiles(folder, "*.recovery"))
                    {
                        EnsureSession();
                        string destination = Destination(Guid.NewGuid().ToString("N"));
                        File.Move(path, destination);
                        owned.Add(destination);
                    }
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            CleanEmptySession(folder);
        }
        return owned;
    }

    internal static void Commit(string staged, string destination)
    {
        if (File.Exists(destination)) File.Replace(staged, destination, null);
        else File.Move(staged, destination);
    }

    internal static void Remove(string path)
    {
        if (path == null) return;
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static void CleanEmptySession(string folder)
    {
        try
        {
            string lockFile = Path.Combine(folder, "session.lock");
            // Keep the lock file and the directory together if another instance owns them.
            using (var abandoned = new FileStream(lockFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                foreach (string path in Directory.GetFiles(folder, "*.pending")) Remove(path);
                if (Directory.GetFiles(folder).Length != 1) return;
            }
            File.Delete(lockFile);
            Directory.Delete(folder, false);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    public void Dispose()
    {
        if (lease == null) return;
        lease.Dispose(); lease = null;
        CleanEmptySession(session);
    }
}

internal static class BitmapRevision
{
    private sealed class Counter { internal long Value; }
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Bitmap, Counter> versions =
        new System.Runtime.CompilerServices.ConditionalWeakTable<Bitmap, Counter>();

    internal static long Read(Bitmap bitmap)
    {
        Counter counter;
        return versions.TryGetValue(bitmap, out counter) ? System.Threading.Interlocked.Read(ref counter.Value) : 0;
    }

    internal static void MarkChanged(Bitmap bitmap)
    {
        if (bitmap == null) return;
        Counter counter = versions.GetValue(bitmap, value => new Counter());
        System.Threading.Interlocked.Increment(ref counter.Value);
    }
}

internal sealed class ImmutablePlane : IDisposable
{
    internal readonly Bitmap Bitmap;
    internal readonly long Stamp, Bytes;
    private int references = 1;

    internal ImmutablePlane(Bitmap source, long stamp)
    {
        Bitmap = LayerCompositor.Clone(source);
        Stamp = stamp;
        Bytes = (long)Bitmap.Width * Bitmap.Height * 4;
    }

    internal ImmutablePlane Share()
    {
        System.Threading.Interlocked.Increment(ref references);
        return this;
    }

    public void Dispose()
    {
        if (System.Threading.Interlocked.Decrement(ref references) == 0) Bitmap.Dispose();
    }
}

internal sealed class CompositeRequest : IDisposable
{
    internal readonly EditingDocument Document;
    internal readonly DocumentHistory.LayerState State;
    internal readonly Rectangle PatchArea;
    internal readonly Bitmap Patch;
    internal readonly EditorLayer PatchLayer;
    internal readonly bool PatchMask;
    internal bool IsPreview { get { return Patch != null; } }

    internal CompositeRequest(EditingDocument document, DocumentHistory.LayerState state, Bitmap patch, Rectangle area,
        EditorLayer layer, bool mask)
    {
        Document = document; State = state; Patch = patch; PatchArea = area; PatchLayer = layer; PatchMask = mask;
    }

    internal Bitmap Render(System.Threading.CancellationToken cancellation)
    {
        if (!IsPreview) return LayerCompositor.Render(State.Size, State.Layers, cancellation: cancellation);
        if (PatchLayer == null) return LayerCompositor.Render(State.Size, State.Layers, cancellation: cancellation);
        using (Bitmap patched = LayerCompositor.Clone(PatchMask ? PatchLayer.Mask : PatchLayer.Raster))
        {
            cancellation.ThrowIfCancellationRequested();
            SelectionPixels.Write(patched, PatchArea, SelectionPixels.Read(Patch, new Rectangle(Point.Empty, Patch.Size)));
            return LayerCompositor.Render(State.Size, State.Layers, PatchLayer, patched, PatchMask, cancellation: cancellation);
        }
    }

    public void Dispose()
    {
        if (Patch != null) Patch.Dispose();
        State.Dispose();
    }
}

internal sealed partial class SindriWindow
{
    private CompositeRequest pendingComposite;
    private System.Threading.CancellationTokenSource composition;
    private bool composingLayers, baseCompositeDirty;
    private bool bulkRunning, closeAfterWork, exportingImage, closeAfterExport;
    private System.Threading.CancellationTokenSource bulkCancellation;
    private readonly ToolStripStatusLabel workStatus = new ToolStripStatusLabel();
    private readonly ToolStripButton cancelWork = new ToolStripButton("Cancel") { Visible = false };

    private void CancelComposite()
    {
        if (pendingComposite != null) { pendingComposite.Dispose(); pendingComposite = null; }
        if (composition != null) composition.Cancel();
        preview.WaitingForComposite = false;
    }

    private void RequestComposite(Bitmap patch = null, Rectangle area = default(Rectangle))
    {
        if (pendingComposite != null) { pendingComposite.Dispose(); pendingComposite = null; }
        if (composition != null) composition.Cancel();
        var history = currentDocument.History.Current.Content;
        var snapshot = new DocumentHistory.LayerState(layers, canvasSize, history.Revision, history);
        Bitmap copy = null;
        try
        {
            EditorLayer target = null;
            if (patch != null)
            {
                var live = new System.Collections.Generic.List<EditorLayer>(LayerCompositor.Enumerate(layers));
                var frozen = new System.Collections.Generic.List<EditorLayer>(LayerCompositor.Enumerate(snapshot.Layers));
                int index = live.IndexOf(activeLayer);
                if (index >= 0) target = frozen[index];
                copy = LayerCompositor.Clone(patch);
            }
            pendingComposite = new CompositeRequest(currentDocument, snapshot, copy, area, target, editingMask);
        }
        catch
        {
            if (copy != null) copy.Dispose();
            snapshot.Dispose();
            throw;
        }
        if (layerComposite != null && layerComposite.Size != canvasSize)
        {
            preview.LayerComposite = null;
            layerComposite.Dispose();
            layerComposite = null;
        }
        preview.WaitingForComposite = preview.LayerComposite == null;
        preview.Invalidate();
        if (!composingLayers) PumpComposites();
    }

    private async void PumpComposites()
    {
        composingLayers = true;
        try
        {
            while (pendingComposite != null)
            {
                CompositeRequest request = pendingComposite;
                pendingComposite = null;
                using (var cancellation = new System.Threading.CancellationTokenSource())
                using (request)
                {
                    composition = cancellation;
                    Bitmap bitmap = null;
                    try
                    {
                        bitmap = await System.Threading.Tasks.Task.Run(() => request.Render(cancellation.Token), cancellation.Token);
                        if (!cancellation.IsCancellationRequested && request.Document == currentDocument && !endingWorkspace)
                        {
                            if (request.IsPreview)
                            {
                                if (effectComposite != null) effectComposite.Dispose();
                                effectComposite = bitmap;
                            }
                            else
                            {
                                if (layerComposite != null) layerComposite.Dispose();
                                if (effectComposite != null) { effectComposite.Dispose(); effectComposite = null; }
                                layerComposite = bitmap;
                                baseCompositeDirty = false;
                            }
                            preview.ColorPreview = null;
                            preview.LayerComposite = bitmap;
                            if (!request.IsPreview) preview.ClearRetainedPaintDrafts(pendingPaintDraft);
                            preview.WaitingForComposite = false;
                            bitmap = null;
                            preview.Invalidate();
                        }
                    }
                    catch (OperationCanceledException) { }
                    catch (Exception error)
                    {
                        if (!endingWorkspace && !cancellation.IsCancellationRequested && request.Document == currentDocument)
                        {
                            preview.WaitingForComposite = false;
                            workStatus.Text = "Layer preview failed: " + error.Message;
                            preview.Invalidate();
                        }
                    }
                    finally
                    {
                        composition = null;
                        if (bitmap != null) bitmap.Dispose();
                    }
                }
            }
        }
        finally { composingLayers = false; }
    }

    private void ConfigureWorkStatus(StatusStrip bar)
    {
        bar.Items.Add(workStatus);
        bar.Items.Add(cancelWork);
        cancelWork.Click += delegate { if (bulkCancellation != null) bulkCancellation.Cancel(); };
    }

    private bool ShouldProcessAsync
    {
        get { return currentDocument != null && Visible && IsHandleCreated && (long)canvasSize.Width * canvasSize.Height >= 1500000; }
    }

    private async void ProcessLayerPlanes(System.Collections.Generic.IEnumerable<EditorLayer> target,
        Func<Bitmap, System.Threading.CancellationToken, Bitmap> raster, Action<TextObject> text, string label, Action committed,
        Size placementSize = default(Size), Point offset = default(Point), bool reframe = false)
    {
        if (bulkRunning) return;
        CancelSelectionGesture();
        CancelComposite();
        var history = currentDocument.History.Current.Content;
        var snapshot = new DocumentHistory.LayerState(layers, canvasSize, history.Revision, history);
        var live = new System.Collections.Generic.List<EditorLayer>(LayerCompositor.Enumerate(layers));
        var snapshots = new System.Collections.Generic.List<EditorLayer>(LayerCompositor.Enumerate(snapshot.Layers));
        var requested = new System.Collections.Generic.List<EditorLayer>(LayerCompositor.Enumerate(target));
        bulkRunning = true;
        layerTree.Enabled = documentTabs.Enabled = selectionTools.Enabled = false;
        RefreshEditorChrome();
        workStatus.Text = label + "...";
        cancelWork.Visible = true;
        var cancellation = new System.Threading.CancellationTokenSource();
        bulkCancellation = cancellation;
        var changes = new System.Collections.Generic.List<PlaneChange>();
        try
        {
            await System.Threading.Tasks.Task.Run(() =>
            {
                foreach (EditorLayer layer in requested)
                {
                    cancellation.Token.ThrowIfCancellationRequested();
                    EditorLayer source = snapshots[live.IndexOf(layer)];
                    var change = new PlaneChange { Layer = layer };
                    changes.Add(change);
                    PreparePlacement(source, change, placementSize, offset, reframe);
                    if (source.Raster != null && change.Raster == null)
                        lock (source.Raster) change.Raster = raster(source.Raster, cancellation.Token);
                    cancellation.Token.ThrowIfCancellationRequested();
                    if (source.Mask != null && change.Mask == null)
                        lock (source.Mask) change.Mask = raster(source.Mask, cancellation.Token);
                }
            }, cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            if (endingWorkspace) return;
            ApplyPlaneChanges(changes, text);
            SetCanvasBacking();
            committed();
            workStatus.Text = "";
        }
        catch (OperationCanceledException)
        {
            workStatus.Text = "Canceled";
            if (layerComposite == null) RenderLayers();
        }
        catch (Exception error)
        {
            workStatus.Text = "";
            ShowError(error.Message);
            if (layerComposite == null) RenderLayers();
        }
        finally
        {
            foreach (PlaneChange change in changes)
            {
                if (change.Raster != null) change.Raster.Dispose();
                if (change.OverflowRaster != null) change.OverflowRaster.Dispose();
                if (change.OverflowMask != null) change.OverflowMask.Dispose();
                if (change.Mask != null) change.Mask.Dispose();
            }
            snapshot.Dispose();
            bulkCancellation = null;
            cancellation.Dispose();
            if (!endingWorkspace && !IsDisposed)
            {
                cancelWork.Visible = false;
                layerTree.Enabled = documentTabs.Enabled = true;
                UpdateStatus();
            }
            bulkRunning = false;
            if (!endingWorkspace && !IsDisposed) RefreshEditorChrome();
            if (closeAfterWork && !endingWorkspace)
            {
                closeAfterWork = false;
                BeginInvoke(new Action(Close));
            }
        }
    }
}

internal sealed class CanvasViewport
{
    internal const double MinimumZoom = .00001, MaximumZoom = 64;
    internal bool IsFit { get; private set; }
    internal double Scale { get; private set; }
    internal double Left { get; private set; }
    internal double Top { get; private set; }
    private Size client, image;
    private double panX, panY;

    internal struct ViewState
    {
        internal bool IsFit;
        internal double Scale, X, Y;
        internal static ViewState Fit() { return new ViewState { IsFit = true, Scale = 1 }; }
    }

    internal ViewState Capture() { return new ViewState { IsFit = IsFit, Scale = Scale, X = panX, Y = panY }; }

    internal void Restore(ViewState state)
    {
        IsFit = state.IsFit;
        Scale = state.Scale;
        panX = state.X; panY = state.Y;
        Layout(client, image);
    }

    internal CanvasViewport() { IsFit = true; Scale = 1; }

    internal void Layout(Size clientSize, Size imageSize, bool keepFitScale = false)
    {
        client = clientSize;
        image = imageSize;
        if (!keepFitScale && IsFit && image.Width > 0 && image.Height > 0)
        {
            double fit = Math.Min((double)Math.Max(1, client.Width) / image.Width,
                (double)Math.Max(1, client.Height) / image.Height);
            Scale = Math.Max(MinimumZoom, Math.Min(MaximumZoom, fit));
        }
        Position();
    }

    internal void SetFit(bool fit)
    {
        IsFit = fit;
        panX = 0;
        panY = 0;
        if (!fit) Scale = 1;
        Layout(client, image);
    }

    internal static double WheelZoom(double current, int wheelDelta)
    {
        return Math.Max(MinimumZoom, Math.Min(MaximumZoom, current * Math.Pow(1.2, wheelDelta / 120.0)));
    }

    internal void ZoomAt(Point anchor, int wheelDelta)
    {
        if (wheelDelta == 0) return;
        double x = ImageX(anchor.X), y = ImageY(anchor.Y);
        double next = WheelZoom(Scale, wheelDelta);
        if (next == Scale) return;
        IsFit = false;
        Scale = next;
        Position();
        Pan(anchor.X - (Left + x * Scale), anchor.Y - (Top + y * Scale));
    }

    internal void Pan(double x, double y)
    {
        panX += x;
        panY += y;
        Position();
    }

    internal double ImageX(double x) { return (x - Left) / Scale; }
    internal double ImageY(double y) { return (y - Top) / Scale; }

    internal bool TryPixel(Point point, out Point pixel)
    {
        int x = (int)Math.Floor(ImageX(point.X)), y = (int)Math.Floor(ImageY(point.Y));
        pixel = new Point(x, y);
        return x >= 0 && y >= 0 && x < image.Width && y < image.Height;
    }

    private void Position()
    {
        Left = Math.Floor((client.Width - image.Width * Scale) / 2) + panX;
        Top = Math.Floor((client.Height - image.Height * Scale) / 2) + panY;
    }
}

internal struct ToolFootprint : IEquatable<ToolFootprint>
{
    internal PointF Center;
    internal float Width, Height, Angle;
    internal bool Rectangular;
    internal int Symmetry;

    internal static ToolFootprint Pixel(Point pixel)
    {
        return new ToolFootprint { Center = new PointF(pixel.X + .5f, pixel.Y + .5f), Width = 1, Height = 1, Rectangular = true };
    }

    internal static ToolFootprint Round(PointF center, float size)
    {
        return new ToolFootprint { Center = center, Width = size, Height = size };
    }

    internal static ToolFootprint PaintTip(PointF center, Point pixel, PaintSettings settings, bool pencil, float pressure)
    {
        double effective = Math.Max(1, settings.Size * pressure);
        ToolFootprint tip;
        if (pencil)
        {
            int diameter = (int)Math.Round(effective);
            float offset = diameter % 2 == 0 ? 1f : .5f;
            tip = diameter == 1 ? Pixel(pixel) : Round(new PointF(pixel.X + offset, pixel.Y + offset), diameter);
        }
        else
        {
            tip = Round(center, (float)effective);
            tip.Height *= settings.Roundness / 100f;
            tip.Rectangular = settings.TipShape == 1;
            tip.Angle = settings.Angle;
        }
        tip.Symmetry = settings.Symmetry;
        return tip;
    }

    internal ToolFootprint Mirror(int axes, Size size)
    {
        var tip = this;
        if ((axes & 1) != 0) tip.Center.X = size.Width - tip.Center.X;
        if ((axes & 2) != 0) tip.Center.Y = size.Height - tip.Center.Y;
        if (axes == 1 || axes == 2) tip.Angle = -tip.Angle;
        return tip;
    }

    public bool Equals(ToolFootprint other)
    {
        return Width == other.Width && Height == other.Height && Center == other.Center &&
            Angle == other.Angle && Rectangular == other.Rectangular && Symmetry == other.Symmetry;
    }
}

internal sealed partial class CanvasView : Control
{
    private readonly CanvasViewport viewport = new CanvasViewport();
    private readonly Bitmap tile;
    private readonly TextureBrush checkerboard;
    private Bitmap image;
    private MouseButtons panButton;
    private Point lastPointer;
    private float penPressure = 1;
    internal float PenPressure { get { return penPressure; } }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePointer
    {
        internal uint Type, Id, Frame, Flags;
        internal IntPtr Source, Target;
        internal Point Pixel, Himetric, PixelRaw, HimetricRaw;
        internal uint Time, History;
        internal int InputData;
        internal uint KeyStates;
        internal ulong PerformanceCount;
        internal uint ButtonChange;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePen
    {
        internal NativePointer Pointer;
        internal uint Flags, Mask, Pressure, Rotation;
        internal int TiltX, TiltY;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetPointerPenInfo(uint pointerId, out NativePen pen);

    protected override void WndProc(ref Message message)
    {
        const int pointerUpdate = 0x0245, pointerDown = 0x0246, pointerUp = 0x0247,
            pointerLeave = 0x024A, pointerCaptureChanged = 0x024C;
        if (message.Msg == pointerDown || message.Msg == pointerUpdate)
        {
            NativePen pen;
            uint id = (uint)(message.WParam.ToInt64() & 65535);
            if (GetPointerPenInfo(id, out pen))
                penPressure = (pen.Mask & 1) != 0 && (pen.Pointer.Flags & 4) != 0
                    ? Math.Min(1f, pen.Pressure / 1024f) : 1f;
        }
        base.WndProc(ref message);
        if (message.Msg == pointerUp || message.Msg == pointerLeave || message.Msg == pointerCaptureChanged)
            penPressure = 1;
    }
    private bool spacePressed;
    internal event EventHandler ViewChanged;
    private GraphicsPath drawingDraft;
    private sealed class RetainedPaintDraft
    {
        internal PaintStroke Brush;
        internal GraphicsPath Path;
        internal Color Color;
        internal float Width;
        internal bool Aliased;
        internal PixelSelection Selection;
    }
    private PixelSelection drawingDraftSelection, cachedPaintSelection;
    private Region cachedPaintClip;
    private readonly List<RetainedPaintDraft> retainedPaintDrafts = new List<RetainedPaintDraft>();
    internal TextObject TextSelection;
    internal TextObject TextDraft { get; private set; }

    internal void SetTextDraft(TextObject draft)
    {
        if (TextDraft == draft) return;
        if (TextDraft != null) TextDraft.Dispose();
        TextDraft = draft;
        InvalidateOverlayPixels(ClientRectangle);
    }
    private Point? retouchMarker;
    internal Point? RetouchSource
    {
        get { return retouchMarker; }
        set
        {
            if (retouchMarker == value) return;
            InvalidateRetouchMarker(retouchMarker);
            retouchMarker = value;
            InvalidateRetouchMarker(retouchMarker);
        }
    }

    private void InvalidateRetouchMarker(Point? marker)
    {
        if (image != null && marker.HasValue)
            InvalidateOverlayPixels(ProjectDamage(new Rectangle(marker.Value, new Size(1, 1)), Px(8)));
    }
    internal Bitmap ColorPreview, LayerComposite;
    internal bool WaitingForComposite;
    internal Rectangle ColorPreviewArea;
    private Color paintDraftColor;
    private float paintDraftWidth;
    private bool aliasedDrawingDraft;

    internal Func<bool> HasEditingGesture;
    internal Func<bool> DrawingShapeGesture;
    internal Func<int, bool> ResizeToolWithWheel;
    internal bool IsPanning { get { return panButton != MouseButtons.None; } }
    private bool InEditingGesture { get { return HasEditingGesture != null && HasEditingGesture(); } }
    internal bool SpacePressed { get { return spacePressed; } }
    internal PointF ImagePoint(Point point)
    {
        return new PointF(PreservePixel(viewport.ImageX(point.X)), PreservePixel(viewport.ImageY(point.Y)));
    }

    internal static float PreservePixel(double value)
    {
        float rounded = (float)value;
        if (Math.Floor(rounded) > Math.Floor(value))
            return (float)(value - Math.Max(1e-7, Math.Abs(value) * 1.2e-7));
        return rounded;
    }

    private PaintStroke activeBrush;
    private readonly Timer brushRefresh = new Timer { Interval = 16 };

    private void RefreshBrushPixels(PaintStroke brush)
    {
        if (brush == null) return;
        Rectangle damage = brush.TakeDamage();
        if (!damage.IsEmpty) InvalidateOverlay(damage);
    }

    internal CanvasView()
    {
        brushRefresh.Tick += delegate {
            RefreshBrushPixels(activeBrush);
            foreach (var draft in retainedPaintDrafts) RefreshBrushPixels(draft.Brush);
            if (activeBrush == null && retainedPaintDrafts.Count == 0) brushRefresh.Stop();
        };
        SetStyle(ControlStyles.Selectable | ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
            ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.StandardDoubleClick, true);
        TabStop = true;
        tile = new Bitmap(16, 16, PixelFormat.Format32bppArgb);
        using (Graphics g = Graphics.FromImage(tile))
        using (var shade = new SolidBrush(Color.FromArgb(190, 190, 190)))
        {
            g.Clear(Color.FromArgb(235, 235, 235));
            g.FillRectangle(shade, 0, 0, 8, 8);
            g.FillRectangle(shade, 8, 8, 8, 8);
        }
        checkerboard = new TextureBrush(tile, WrapMode.Tile);
    }

    internal Bitmap Image
    {
        get { return image; }
        set
        {
            image = value;
            if (value == null)
            {
                toolFootprint = default(ToolFootprint);
                ClearRetainedPaintDrafts();
                ClearViewportRasters();
            }
            UpdateGeometry();
        }
    }

    internal double Zoom { get { return viewport.Scale; } }
    internal CanvasViewport.ViewState CaptureView() { return viewport.Capture(); }
    internal void RestoreView(CanvasViewport.ViewState state) { viewport.Restore(state); Redraw(); }
    internal bool TryGetPixel(Point clientPoint, out Point pixel) { return viewport.TryPixel(clientPoint, out pixel); }

    internal void CancelPan()
    {
        if (!IsPanning) return;
        panButton = MouseButtons.None;
        if (Capture) Capture = false;
        UpdateCursor();
    }

    private bool keepFitScale;

    internal void KeepZoomDuring(Action layout)
    {
        keepFitScale = true;
        try { layout(); }
        finally { keepFitScale = false; }
    }

    internal void UpdateGeometry()
    {
        viewport.Layout(ClientSize, image == null ? Size.Empty : image.Size, keepFitScale);
        Redraw();
    }

    internal void SetFit(bool fit)
    {
        viewport.SetFit(fit);
        Redraw();
    }

    internal void SetSpacePressed(bool pressed)
    {
        if (spacePressed == pressed) return;
        spacePressed = pressed;
        NotifyViewChanged();
        UpdateCursor();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        if (image == null) return;
        var bounds = new RectangleF((float)viewport.Left, (float)viewport.Top,
            (float)(image.Width * viewport.Scale), (float)(image.Height * viewport.Scale));
        PaintCanvasBackdrop(e, bounds);
        if (movingLayerPreview != null)
        {
            bounds = PixelAlignedCanvas(bounds);
            e.Graphics.FillRectangle(checkerboard, RectangleF.Intersect(bounds, e.ClipRectangle));
            e.Graphics.InterpolationMode = InterpolationMode.NearestNeighbor;
            e.Graphics.PixelOffsetMode = PixelOffsetMode.Half;
            movingLayerPreview.Paint(e.Graphics, bounds);
        }
        else
        {
            DrawTextObjects(e.Graphics, bounds);
            if (RetouchSource.HasValue)
            {
                Point marker = RetouchSource.Value;
                float scale = (float)viewport.Scale;
                DrawSampleMarker(e.Graphics, bounds.Left + (marker.X + .5f) * scale, bounds.Top + (marker.Y + .5f) * scale);
            }
        }
        foreach (RetainedPaintDraft draft in retainedPaintDrafts)
            DrawPaintDraft(e.Graphics, bounds, draft.Path, draft.Color, draft.Width, draft.Aliased, draft.Selection, draft.Brush);
        if (paintDraftColor.IsEmpty) DrawSelection(e.Graphics, drawingDraft, Point.Empty);
        else DrawPaintDraft(e.Graphics, bounds, drawingDraft, paintDraftColor, paintDraftWidth, aliasedDrawingDraft, drawingDraftSelection, activeBrush);
        if (EraseStroke != null)
        {
            var state = e.Graphics.Save();
            e.Graphics.InterpolationMode = InterpolationMode.NearestNeighbor;
            e.Graphics.PixelOffsetMode = PixelOffsetMode.Half;
            EraseStroke.Paint(e.Graphics, PixelAlignedCanvas(bounds), checkerboard);
            e.Graphics.Restore(state);
        }
        PaintSelectionFeedback(e.Graphics);
        PaintEyedropperPreview(e.Graphics);
        PaintToolFootprint(e.Graphics);
        if (CropBounds.HasValue) PaintCrop(e.Graphics, bounds);
    }

    private void DrawPaintDraft(Graphics graphics, RectangleF bounds, GraphicsPath path, Color color, float width, bool aliased, PixelSelection selection, PaintStroke brush)
    {
        if (path == null || path.PointCount == 0) return;
        GraphicsState state = graphics.Save();
        try
        {
            graphics.SetClip(bounds, CombineMode.Intersect);
            if (brush != null && brush.OnMask)
            {
                graphics.InterpolationMode = InterpolationMode.NearestNeighbor;
                graphics.PixelOffsetMode = PixelOffsetMode.Half;
                brush.DrawMasked(graphics, PixelAlignedCanvas(bounds), checkerboard);
                return;
            }
            graphics.TranslateTransform((float)viewport.Left, (float)viewport.Top);
            float scale = (float)viewport.Scale;
            graphics.ScaleTransform(scale, scale);
            if (brush != null)
            {
                brush.DrawPreview(graphics);
                return;
            }
            if (selection != null)
            {
                if (cachedPaintSelection != selection)
                {
                    if (cachedPaintClip != null) cachedPaintClip.Dispose();
                    cachedPaintClip = selection.CreatePaintClip();
                    cachedPaintSelection = selection;
                }
                graphics.SetClip(cachedPaintClip, CombineMode.Intersect);
            }
            graphics.SmoothingMode = aliased ? SmoothingMode.None : SmoothingMode.AntiAlias;
            using (var pen = new Pen(color, width)
            { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
                graphics.DrawPath(pen, path);
        }
        finally { graphics.Restore(state); }
    }

    internal void PaintTransformBackground(Graphics graphics, RectangleF bounds)
    {
        graphics.FillRectangle(checkerboard, bounds);
    }

    private static Rectangle PixelAlignedCanvas(RectangleF bounds)
    {
        // GDI+ rounds texture fills and image draws differently at fractional zoom.
        // Snap the outer edges once, before clipping to a repaint region.
        int left = (int)Math.Round(bounds.Left), top = (int)Math.Round(bounds.Top);
        return Rectangle.FromLTRB(left, top, Math.Max(left + 1, (int)Math.Round(bounds.Right)),
            Math.Max(top + 1, (int)Math.Round(bounds.Bottom)));
    }

    private void PaintImage(Graphics graphics, RectangleF bounds, Rectangle clip, bool localSource = false)
    {
        bounds = PixelAlignedCanvas(bounds);
        graphics.FillRectangle(checkerboard, RectangleF.Intersect(bounds, clip));
        graphics.InterpolationMode = InterpolationMode.NearestNeighbor;
        graphics.PixelOffsetMode = PixelOffsetMode.Half;
        if (!WaitingForComposite) DrawRaster(graphics, bounds, localSource);
    }

    private void DrawSampleMarker(Graphics graphics, float x, float y)
    {
        int arm = Px(6);
        foreach (Color color in new[] { Color.Black, Color.White })
            using (var pen = new Pen(color, (color == Color.Black ? 3 : 1) * UiScale))
            {
                graphics.DrawLine(pen, x - arm, y, x + arm, y);
                graphics.DrawLine(pen, x, y - arm, x, y + arm);
            }
    }

    private LayerDragPreview movingLayerPreview;

    internal void SetLayerDragPreview(LayerDragPreview value, PointF offset = default(PointF))
    {
        if (movingLayerPreview == value)
        {
            if (value == null || value.Offset == offset) return;
            RectangleF previous = value.DamageAt(value.Offset);
            value.Offset = offset;
            RectangleF current = value.DamageAt(offset);
            if (!previous.IsEmpty) InvalidateOverlay(previous);
            if (!current.IsEmpty && previous != current) InvalidateOverlay(current);
            return;
        }

        movingLayerPreview = value;
        if (value != null) value.Offset = offset;
        if (image != null) InvalidateOverlay(new Rectangle(Point.Empty, image.Size));
    }

    private void DrawRaster(Graphics graphics, RectangleF bounds, bool localSource)
    {
        if (ColorPreview == null)
        {
            DrawViewportRaster(graphics, LayerComposite ?? image, bounds, localSource);
            return;
        }

        float scale = (float)viewport.Scale;
        var adjusted = new RectangleF(bounds.X + ColorPreviewArea.X * scale, bounds.Y + ColorPreviewArea.Y * scale,
            ColorPreviewArea.Width * scale, ColorPreviewArea.Height * scale);
        GraphicsState original = graphics.Save();
        try
        {
            graphics.SetClip(adjusted, CombineMode.Exclude);
            DrawViewportRaster(graphics, LayerComposite ?? image, bounds, localSource);
        }
        finally { graphics.Restore(original); }
        graphics.DrawImage(ColorPreview, adjusted, new RectangleF(0, 0, ColorPreview.Width, ColorPreview.Height), GraphicsUnit.Pixel);
    }

    private void DrawViewportRaster(Graphics graphics, Bitmap source, RectangleF bounds, bool localSource)
    {
        lock (source)
        {
            // Small canvases can keep bicubic scaling without paying the large-image resampling cost.
            bool smallDownsample = viewport.Scale < 1 && (long)source.Width * source.Height <= 400000;
            if (smallDownsample)
            {
                // Bicubic filtering samples beyond the outer pixels. Mirror the
                // image there so opaque edges don't blend with transparent black.
                graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
                using (var edges = new ImageAttributes())
                {
                    edges.SetWrapMode(WrapMode.TileFlipXY);
                    graphics.DrawImage(source, Rectangle.Round(bounds), 0, 0, source.Width, source.Height,
                        GraphicsUnit.Pixel, edges);
                }
                return;
            }
            graphics.InterpolationMode = InterpolationMode.NearestNeighbor;
            Bitmap bitmap = localSource ? source : ViewportRaster(source, viewport.Scale);
            DrawClippedRaster(graphics, bitmap, bounds, localSource);
        }
    }

    internal static void DrawClippedRaster(Graphics graphics, Bitmap bitmap, RectangleF bounds, bool cropSource)
    {
        RectangleF visible = RectangleF.Intersect(bounds, graphics.VisibleClipBounds);
        if (visible.Width <= 0 || visible.Height <= 0) return;
        var crop = new Rectangle(Point.Empty, bitmap.Size);
        if (visible != bounds)
        {
            float scaleX = bounds.Width / bitmap.Width, scaleY = bounds.Height / bitmap.Height;
            int left = Math.Max(0, (int)Math.Floor((visible.Left - bounds.Left) / scaleX) - 2);
            int top = Math.Max(0, (int)Math.Floor((visible.Top - bounds.Top) / scaleY) - 2);
            int right = Math.Min(bitmap.Width, (int)Math.Ceiling((visible.Right - bounds.Left) / scaleX) + 2);
            int bottom = Math.Min(bitmap.Height, (int)Math.Ceiling((visible.Bottom - bounds.Top) / scaleY) + 2);
            crop = Rectangle.FromLTRB(left, top, right, bottom);
            bounds = new RectangleF(bounds.X + left * scaleX, bounds.Y + top * scaleY, crop.Width * scaleX, crop.Height * scaleY);
        }

        if (cropSource && crop.Size != bitmap.Size)
        {
            using (Bitmap cropped = bitmap.Clone(crop, PixelFormat.Format32bppArgb))
                graphics.DrawImage(cropped, bounds, new Rectangle(Point.Empty, cropped.Size), GraphicsUnit.Pixel);
        }
        else graphics.DrawImage(bitmap, bounds, crop, GraphicsUnit.Pixel);
    }

    private void DrawTextObjects(Graphics graphics, RectangleF imageBounds)
    {
        var item = TextDraft ?? TextSelection;
        if (item == null) return;
        float scale = (float)viewport.Scale;
        bool empty = TextDraft != null && string.IsNullOrEmpty(item.Value);
        SizeF size = empty ? new SizeF(item.Width, item.BoxHeight > 0 ? item.BoxHeight : item.Size * 1.25f) : item.LayoutSize;
        if (TextDraft != null && !empty)
        {
            var state = graphics.Save();
            try
            {
                graphics.SetClip(imageBounds, CombineMode.Intersect);
                graphics.TranslateTransform(imageBounds.Left, imageBounds.Top);
                graphics.ScaleTransform(scale, scale);
                TextProject.Render(graphics, new[] { item });
            }
            finally { graphics.Restore(state); }
        }
        var corners = new[] { PointF.Empty, new PointF(size.Width, 0), new PointF(size.Width, size.Height), new PointF(0, size.Height) };
        for (int i = 0; i < corners.Length; i++)
        {
            PointF point = item.ToImage(corners[i]);
            corners[i] = new PointF(imageBounds.X + point.X * scale, imageBounds.Y + point.Y * scale);
        }
        using (var dark = new Pen(Color.Black, 2 * UiScale))
        using (var light = new Pen(Color.White, UiScale) { DashStyle = DashStyle.Dash })
        {
            graphics.DrawPolygon(dark, corners);
            graphics.DrawPolygon(light, corners);
            if (TextDraft != null)
            {
                if (empty)
                {
                    light.DashStyle = DashStyle.Solid;
                    graphics.DrawLine(dark, corners[0], corners[3]);
                    graphics.DrawLine(light, corners[0], corners[3]);
                }
                return;
            }
            DrawGrip(graphics, corners[2], Brushes.White);
        }
    }

    private void DrawGrip(Graphics graphics, PointF center, Brush fill)
    {
        int half = Px(4);
        var grip = new RectangleF(center.X - half, center.Y - half, 2 * half, 2 * half);
        graphics.FillRectangle(fill, grip);
        using (var edge = new Pen(Color.Black, UiScale)) graphics.DrawRectangle(edge, grip.X, grip.Y, grip.Width, grip.Height);
    }

    private void DrawSelection(Graphics graphics, GraphicsPath path, Point offset)
    {
        if (path == null || path.PointCount == 0) return;
        GraphicsState state = graphics.Save();
        float scale = (float)viewport.Scale;
        try
        {
            using (var matrix = new Matrix(scale, 0, 0, scale, (float)viewport.Left + offset.X * scale, (float)viewport.Top + offset.Y * scale))
            using (var shadow = new Pen(Color.Black, 2 * UiScale / scale))
            using (var dashes = new Pen(Color.White, UiScale / scale) { DashPattern = new[] { 4f, 4f } })
            {
                graphics.Transform = matrix;
                graphics.PixelOffsetMode = PixelOffsetMode.Default;
                graphics.DrawPath(shadow, path);
                graphics.DrawPath(dashes, path);
            }
        }
        finally { graphics.Restore(state); }
    }

    protected override void OnResize(EventArgs e)
    {
        // ResizeRedraw invalidates the viewport, not the underlying image pixels.
        bool previous = viewportInvalidation;
        viewportInvalidation = true;
        try { base.OnResize(e); }
        finally { viewportInvalidation = previous; }
        if (viewport != null) UpdateGeometry();
    }

    protected override void OnMouseEnter(EventArgs e)
    {
        base.OnMouseEnter(e);
        // Hover updates the preview. Only a click should move focus out of an editor.
        NotifyViewChanged();
    }

    protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); NotifyViewChanged(); }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        if (image == null) { base.OnMouseWheel(e); return; }
        HandleCanvasWheel(e, ModifierKeys);
    }

    internal bool TryResizeToolWithWheel(int delta)
    {
        return image != null && !InEditingGesture && ResizeToolWithWheel != null && ResizeToolWithWheel(delta);
    }

    private void HandleCanvasWheel(MouseEventArgs e, Keys modifiers)
    {
        double previousZoom = viewport.Scale;
        bool zoomShape = (modifiers & Keys.Alt) == 0 && DrawingShapeGesture != null && DrawingShapeGesture();
        if (zoomShape || (!InEditingGesture && ((modifiers & Keys.Alt) == 0 ||
            !TryResizeToolWithWheel(e.Delta))))
            viewport.ZoomAt(e.Location, e.Delta);
        var handled = e as HandledMouseEventArgs;
        if (handled != null) handled.Handled = true;
        if (viewport.Scale != previousZoom) Redraw();
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        Focus();
        if (image == null || InEditingGesture || panButton != MouseButtons.None ||
            (e.Button != MouseButtons.Middle && !(spacePressed && e.Button == MouseButtons.Left))) return;
        panButton = e.Button;
        lastPointer = e.Location;
        Capture = true;
        UpdateCursor();
        NotifyViewChanged();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (panButton != MouseButtons.None)
        {
            if (e.Location == lastPointer) return;
            viewport.Pan(e.X - lastPointer.X, e.Y - lastPointer.Y);
            lastPointer = e.Location;
            Redraw();
        }
        else if (movingLayerPreview == null) NotifyViewChanged();
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button == panButton) Capture = false;
    }

    protected override void OnMouseCaptureChanged(EventArgs e)
    {
        base.OnMouseCaptureChanged(e);
        if (!Capture && IsPanning)
        {
            panButton = MouseButtons.None;
            UpdateCursor();
            NotifyViewChanged();
        }
    }

    private SelectionMode selectionCursorMode;
    private bool moveCursor, sampleCursor;
    private const int EyedropperCursorIndex = 4;
    private readonly Cursor[] selectionCursors = new Cursor[EyedropperCursorIndex + 1];
    private readonly IntPtr[] selectionCursorHandles = new IntPtr[EyedropperCursorIndex + 1];

    internal void SetSelectionModeCursor(SelectionMode mode, bool move = false, bool sample = false)
    {
        if (selectionCursorMode == mode && moveCursor == move && sampleCursor == sample) return;
        sampleCursor = sample;
        selectionCursorMode = mode;
        moveCursor = move;
        UpdateCursor();
    }

    private void UpdateCursor()
    {
        int index = sampleCursor ? EyedropperCursorIndex : (int)selectionCursorMode;
        if (index != 0 && selectionCursors[index] == null)
        {
            selectionCursorHandles[index] = sampleCursor ? SelectionCursor.CreateEyedropper() :
                SelectionCursor.Create(selectionCursorMode);
            selectionCursors[index] = selectionCursorHandles[index] == IntPtr.Zero
                ? Cursors.Cross : new Cursor(selectionCursorHandles[index]);
        }
        Cursor = spacePressed || panButton != MouseButtons.None ? Cursors.Hand :
            guidePreviewVertical.HasValue ? Cursors.Cross :
            !sliceResizeCursor.IsEmpty ? SliceHandleCursor(sliceResizeCursor) :
            moveCursor ? Cursors.SizeAll : index == 0 ? Cursors.Default : selectionCursors[index];
    }

    private Point sliceResizeCursor;

    internal void SetSliceResizeCursor(Point handle)
    {
        if (sliceResizeCursor == handle) return;
        sliceResizeCursor = handle;
        UpdateCursor();
    }

    private static Cursor SliceHandleCursor(Point handle)
    {
        if (handle.X == 0) return Cursors.SizeNS;
        if (handle.Y == 0) return Cursors.SizeWE;
        return handle.X == handle.Y ? Cursors.SizeNWSE : Cursors.SizeNESW;
    }

    private void Redraw()
    {
        viewportInvalidation = true;
        try { Invalidate(); }
        finally { viewportInvalidation = false; }
        NotifyViewChanged();
    }

    private void NotifyViewChanged()
    {
        var changed = ViewChanged;
        if (changed != null) changed(this, EventArgs.Empty);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            if (selectionOutline != null) selectionOutline.Dispose();
            selectionShape.Dispose();
            lassoPath.Dispose();
            magneticTail.Dispose();
            if (canvasBackdrop != null) canvasBackdrop.Dispose();
            if (canvasSurround != null) canvasSurround.Dispose();
            brushRefresh.Dispose();
            if (TextDraft != null) TextDraft.Dispose();
            if (drawingDraft != null) drawingDraft.Dispose();
            if (cachedPaintClip != null) cachedPaintClip.Dispose();
            Cursor = Cursors.Default;
            for (int i = 1; i < selectionCursorHandles.Length; i++)
            {
                if (selectionCursorHandles[i] == IntPtr.Zero) continue;
                selectionCursors[i].Dispose();
                SelectionCursor.DestroyCursor(selectionCursorHandles[i]);
            }
            ClearRetainedPaintDrafts();
            footprintOutline.Dispose();
            footprintHighlight.Dispose();
            ClearViewportRasters();
            if (EraseStroke != null) EraseStroke.Dispose();
            checkerboard.Dispose();
            tile.Dispose();
        }
        base.Dispose(disposing);
    }
}

internal sealed partial class CanvasView
{
    private readonly GraphicsPath selectionShape = new GraphicsPath();
    private readonly GraphicsPath lassoPath = new GraphicsPath();
    private GraphicsPath selectionOutline;
    private RectangleF outlineBounds, lassoBounds;
    private Rectangle selectionShapeBounds;
    private Point selectionOffset;
    private PointF? lastVertex, polygonPointer;
    private bool ellipseDraft, overlayInvalidation, canvasBackdropValid;
    private Bitmap canvasBackdrop;
    private Bitmap canvasSurround;
    private Point surroundOrigin;
    private Size surroundWindowSize;
    private Color surroundColor;
    private RectangleF drawingDraftBounds;
    private readonly System.Collections.Generic.List<Bitmap> viewportRasters = new System.Collections.Generic.List<Bitmap>();
    private Bitmap viewportRasterSource;
    private bool viewportInvalidation;

    private Bitmap ViewportRaster(Bitmap source, double zoom)
    {
        if (zoom > .5) return source;
        if (source != viewportRasterSource)
        {
            ClearViewportRasters();
            viewportRasterSource = source;
        }

        Bitmap current = source;
        int divisor = 2;
        // Bound retained memory even for documents near the maximum canvas size.
        const int maxLevelPixels = 6000000;
        while ((long)((source.Width + divisor - 1) / divisor) * ((source.Height + divisor - 1) / divisor) > maxLevelPixels)
            divisor *= 2;

        for (int level = 0; zoom <= 1.0 / divisor; level++, divisor *= 2)
        {
            int width = (source.Width + divisor - 1) / divisor;
            int height = (source.Height + divisor - 1) / divisor;
            if (width == current.Width && height == current.Height) break;
            if (level == viewportRasters.Count)
            {
                var smaller = new Bitmap(width, height, PixelFormat.Format32bppPArgb);
                try
                {
                    using (var graphics = Graphics.FromImage(smaller))
                    {
                        graphics.CompositingMode = CompositingMode.SourceCopy;
                        graphics.InterpolationMode = InterpolationMode.Bilinear;
                        graphics.PixelOffsetMode = PixelOffsetMode.Half;
                        graphics.DrawImage(current, new Rectangle(0, 0, width, height),
                            new Rectangle(Point.Empty, current.Size), GraphicsUnit.Pixel);
                    }
                    viewportRasters.Add(smaller);
                }
                catch { smaller.Dispose(); throw; }
            }
            current = viewportRasters[level];
        }
        return current;
    }

    private void ClearViewportRasters()
    {
        if (viewportRasters == null) return;
        foreach (Bitmap raster in viewportRasters) raster.Dispose();
        viewportRasters.Clear();
        viewportRasterSource = null;
    }

    internal GraphicsPath RetainDrawingDraft()
    {
        if (paintDraftColor.IsEmpty || drawingDraft == null || drawingDraft.PointCount == 0) return null;
        GraphicsPath path = drawingDraft;
        retainedPaintDrafts.Add(new RetainedPaintDraft { Path = path, Color = paintDraftColor,
            Width = paintDraftWidth, Aliased = aliasedDrawingDraft, Selection = drawingDraftSelection, Brush = activeBrush });
        activeBrush = null;
        drawingDraft = null;
        drawingDraftSelection = null;
        return path;
    }

    internal void RemoveRetainedPaintDraft(GraphicsPath path)
    {
        if (path == null) return;
        int index = retainedPaintDrafts.FindIndex(draft => draft.Path == path);
        if (index < 0) return;
        retainedPaintDrafts.RemoveAt(index);
        path.Dispose();
        Invalidate();
    }

    internal void ClearRetainedPaintDrafts(GraphicsPath preserve = null)
    {
        for (int i = retainedPaintDrafts.Count - 1; i >= 0; i--)
        {
            GraphicsPath path = retainedPaintDrafts[i].Path;
            if (path == preserve) continue;
            retainedPaintDrafts.RemoveAt(i);
            path.Dispose();
        }
    }

    internal void SetDrawingDraft(GraphicsPath path, Color color, float width, bool aliased = false,
        PixelSelection selection = null, PaintStroke brush = null)
    {
        if (drawingDraft == null && path == null) return;
        InvalidateDrawingDraft();
        if (drawingDraft != null) drawingDraft.Dispose();
        drawingDraft = path;
        // A replaced stroke needs only its overlay drawn again. The picture below has not changed.
        if (activeBrush != null && brush != null && image != null) InvalidateOverlay(new RectangleF(PointF.Empty, image.Size));
        else if (activeBrush != null) Invalidate();
        activeBrush = brush;
        if (brush != null) brushRefresh.Start();
        drawingDraftSelection = selection;
        drawingDraftBounds = path != null && path.PointCount != 0 ? path.GetBounds() : RectangleF.Empty;
        paintDraftColor = color;
        paintDraftWidth = width;
        aliasedDrawingDraft = aliased;
        InvalidateDrawingDraft();
    }

    internal void AppendDrawingSegment(PointF start, PointF end)
    {
        bool isFirst = drawingDraft.PointCount == 0;
        drawingDraft.AddLine(start, end);
        RectangleF segment = SegmentBounds(start, end);
        drawingDraftBounds = isFirst ? segment : RectangleF.Union(drawingDraftBounds, segment);
        InvalidateDrawingArea(segment);
    }

    private void InvalidateDrawingDraft()
    {
        if (drawingDraft != null && drawingDraft.PointCount != 0) InvalidateDrawingArea(drawingDraftBounds);
    }

    private void InvalidateDrawingArea(RectangleF bounds)
    {
        if (!paintDraftColor.IsEmpty) bounds.Inflate(paintDraftWidth / 2, paintDraftWidth / 2);
        InvalidateOverlay(bounds);
    }

    protected override void OnInvalidated(InvalidateEventArgs e)
    {
        if (!overlayInvalidation)
        {
            canvasBackdropValid = false;
            if (!viewportInvalidation) ClearViewportRasters();
        }
        base.OnInvalidated(e);
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        if (image == null) base.OnPaintBackground(e);
    }

    internal void PaintResizePreview(Graphics graphics, Size size)
    {
        var clip = new Rectangle(Point.Empty, size);
        if (image == null) { graphics.Clear(BackColor); return; }
        viewport.Layout(size, image.Size);
        try
        {
            var bounds = new RectangleF((float)viewport.Left, (float)viewport.Top,
                (float)(image.Width * viewport.Scale), (float)(image.Height * viewport.Scale));
            PaintCanvasSurround(graphics, clip, bounds);
            PaintImage(graphics, bounds, clip);
        }
        finally { viewport.Layout(ClientSize, image.Size); }
    }

    private void PaintCanvasSurround(Graphics graphics, Rectangle clip, RectangleF imageBounds)
    {
        // The opaque checkerboard covers the interior before the image is drawn.
        Rectangle inside = Rectangle.Intersect(clip, Rectangle.FromLTRB(
            (int)Math.Ceiling(imageBounds.Left) + 1, (int)Math.Ceiling(imageBounds.Top) + 1,
            (int)Math.Floor(imageBounds.Right) - 1, (int)Math.Floor(imageBounds.Bottom) - 1));
        if (inside.Width <= 0 || inside.Height <= 0)
        {
            PaintSurroundStrip(graphics, clip);
            return;
        }

        PaintSurroundStrip(graphics, Rectangle.FromLTRB(clip.Left, clip.Top, clip.Right, inside.Top));
        PaintSurroundStrip(graphics, Rectangle.FromLTRB(clip.Left, inside.Bottom, clip.Right, clip.Bottom));
        PaintSurroundStrip(graphics, Rectangle.FromLTRB(clip.Left, inside.Top, inside.Left, inside.Bottom));
        PaintSurroundStrip(graphics, Rectangle.FromLTRB(inside.Right, inside.Top, clip.Right, inside.Bottom));
    }

    private void PaintSurroundStrip(Graphics graphics, Rectangle strip)
    {
        if (strip.Width <= 0 || strip.Height <= 0) return;
        if (InteractiveResize)
        {
            EditorTheme.PaintSurface(this, graphics, strip, BackColor);
            return;
        }
        Point origin;
        Size windowSize;
        EditorTheme.SurfaceGeometry(this, out origin, out windowSize);
        if (canvasSurround == null || canvasSurround.Size != ClientSize || surroundOrigin != origin ||
            surroundWindowSize != windowSize || surroundColor != BackColor)
        {
            if (canvasSurround != null) canvasSurround.Dispose();
            canvasSurround = new Bitmap(ClientSize.Width, ClientSize.Height, PixelFormat.Format32bppPArgb);
            using (var surface = Graphics.FromImage(canvasSurround))
                EditorTheme.PaintSurface(this, surface, ClientRectangle, BackColor);
            surroundOrigin = origin;
            surroundWindowSize = windowSize;
            surroundColor = BackColor;
        }

        GraphicsState state = graphics.Save();
        try
        {
            graphics.CompositingMode = CompositingMode.SourceCopy;
            graphics.InterpolationMode = InterpolationMode.NearestNeighbor;
            graphics.PixelOffsetMode = PixelOffsetMode.Half;
            graphics.DrawImage(canvasSurround, strip, strip, GraphicsUnit.Pixel);
        }
        finally { graphics.Restore(state); }
    }

    private bool InteractiveResize
    {
        get { var window = FindForm() as SindriWindow; return window != null && window.ResizingWindow; }
    }

    private void PaintCanvasBackdrop(PaintEventArgs e, RectangleF bounds)
    {
        if (ClientSize.Width <= 0 || ClientSize.Height <= 0) return;
        if (InteractiveResize)
        {
            // The control is already double-buffered. Avoid two new full-size bitmaps per frame.
            PaintCanvasSurround(e.Graphics, e.ClipRectangle, bounds);
            PaintImage(e.Graphics, bounds, e.ClipRectangle);
            return;
        }
        if (canvasBackdrop == null || canvasBackdrop.Size != ClientSize)
        {
            if (canvasBackdrop != null) canvasBackdrop.Dispose();
            canvasBackdrop = new Bitmap(ClientSize.Width, ClientSize.Height, PixelFormat.Format32bppPArgb);
            canvasBackdropValid = false;
        }

        // Image, checkerboard, and zoom are stable during a selection gesture.
        if (!canvasBackdropValid)
        {
            using (var graphics = Graphics.FromImage(canvasBackdrop))
            {
                PaintCanvasSurround(graphics, ClientRectangle, bounds);
                PaintImage(graphics, bounds, ClientRectangle);
            }
            canvasBackdropValid = true;
        }

        Rectangle clip = Rectangle.Intersect(e.ClipRectangle, ClientRectangle);
        if (clip.Width <= 0 || clip.Height <= 0) return;
        GraphicsState state = e.Graphics.Save();
        try
        {
            e.Graphics.CompositingMode = CompositingMode.SourceCopy;
            e.Graphics.InterpolationMode = InterpolationMode.NearestNeighbor;
            e.Graphics.PixelOffsetMode = PixelOffsetMode.Half;
            e.Graphics.DrawImage(canvasBackdrop, clip, clip, GraphicsUnit.Pixel);
        }
        finally { e.Graphics.Restore(state); }
        e.Graphics.PixelOffsetMode = PixelOffsetMode.Half;
    }

    internal static void AddSelectionShape(GraphicsPath path, Rectangle bounds, bool ellipse)
    {
        if (ellipse) path.AddEllipse(bounds);
        else path.AddRectangle(bounds);
    }

    internal void SetSelectionShape(Rectangle bounds, bool ellipse)
    {
        if (selectionShapeBounds == bounds && ellipseDraft == ellipse) return;
        InvalidateShape();
        selectionShapeBounds = bounds;
        ellipseDraft = ellipse;
        selectionShape.Reset();
        AddSelectionShape(selectionShape, bounds, ellipse);
        InvalidateShape();
    }

    private void InvalidateShape()
    {
        if (selectionShape.PointCount == 0) return;
        if (ellipseDraft) { InvalidateOverlay(selectionShapeBounds); return; }
        Rectangle r = selectionShapeBounds;
        InvalidateOverlay(RectangleF.FromLTRB(r.Left, r.Top, r.Right, r.Top));
        InvalidateOverlay(RectangleF.FromLTRB(r.Left, r.Bottom, r.Right, r.Bottom));
        InvalidateOverlay(RectangleF.FromLTRB(r.Left, r.Top, r.Left, r.Bottom));
        InvalidateOverlay(RectangleF.FromLTRB(r.Right, r.Top, r.Right, r.Bottom));
    }

    internal void AppendSelectionVertex(PointF vertex)
    {
        ClearPolygonTail();
        if (lastVertex.HasValue)
        {
            PointF previous = lastVertex.Value;
            lassoPath.AddLine(previous, vertex);
            RectangleF segment = SegmentBounds(previous, vertex);
            lassoBounds = lassoPath.PointCount == 2 ? segment : RectangleF.Union(lassoBounds, segment);
            InvalidateLasso(segment);
        }
        lastVertex = vertex;
    }

    private readonly GraphicsPath magneticTail = new GraphicsPath();

    internal void SetMagneticTail(PointF[] points)
    {
        if (magneticTail.PointCount != 0) InvalidateLasso(magneticTail.GetBounds());
        magneticTail.Reset();
        if (points == null || points.Length < 2) return;
        magneticTail.AddLines(points);
        InvalidateLasso(magneticTail.GetBounds());
    }

    internal void AppendMagneticSegment(PointF[] segment)
    {
        if (segment.Length < 2) return;
        lassoPath.AddLines(segment);
        lastVertex = segment[segment.Length - 1];
        using (var path = new GraphicsPath())
        {
            path.AddLines(segment);
            RectangleF bounds = path.GetBounds();
            lassoBounds = lassoPath.PointCount == segment.Length ? bounds : RectangleF.Union(lassoBounds, bounds);
            InvalidateLasso(bounds);
        }
    }

    internal void SetPolygonPointer(PointF pointer)
    {
        if (!lastVertex.HasValue || polygonPointer == pointer) return;
        ClearPolygonTail();
        polygonPointer = pointer;
        InvalidateLasso(SegmentBounds(lastVertex.Value, pointer));
    }

    private void ClearPolygonTail()
    {
        if (!polygonPointer.HasValue) return;
        InvalidateLasso(SegmentBounds(lastVertex.Value, polygonPointer.Value));
        polygonPointer = null;
    }

    private static RectangleF SegmentBounds(PointF a, PointF b)
    {
        return RectangleF.FromLTRB(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Max(a.X, b.X), Math.Max(a.Y, b.Y));
    }

    internal void ClearSelectionFeedback()
    {
        SetSelectionOffset(Point.Empty);
        InvalidateShape();
        selectionShape.Reset();
        selectionShapeBounds = Rectangle.Empty;
        SetMagneticTail(null);
        ClearPolygonTail();
        if (lassoPath.PointCount != 0) InvalidateLasso(lassoBounds);
        lassoPath.Reset();
        lastVertex = null;
    }

    internal void ReplaceSelectionOutline(GraphicsPath outline)
    {
        InvalidateOutline();
        if (selectionOutline != null) selectionOutline.Dispose();
        selectionOutline = outline;
        selectionOffset = Point.Empty;
        outlineBounds = outline == null ? RectangleF.Empty : outline.GetBounds();
        InvalidateOutline();
    }

    internal void SetSelectionOffset(Point offset)
    {
        if (selectionOffset == offset) return;
        InvalidateOutline();
        selectionOffset = offset;
        InvalidateOutline();
    }

    private void InvalidateOutline()
    {
        if (selectionOutline == null) return;
        RectangleF bounds = outlineBounds;
        bounds.Offset(selectionOffset);
        InvalidateOverlay(bounds);
    }

    private ToolFootprint toolFootprint;
    private readonly Pen footprintOutline = new Pen(Color.Black, 2.5f);
    private readonly Pen footprintHighlight = new Pen(Color.White, 1f);

    internal void SetToolFootprint(ToolFootprint next)
    {
        if (next.Equals(toolFootprint)) return;
        InvalidateToolFootprint(toolFootprint);
        toolFootprint = next;
        InvalidateToolFootprint(next);
    }

    private void InvalidateToolFootprint(ToolFootprint footprint)
    {
        if (image == null || footprint.Width <= 0) return;
        for (int axes = 0; axes <= footprint.Symmetry; axes++)
        {
            if ((axes & footprint.Symmetry) != axes) continue;
            ToolFootprint tip = footprint.Mirror(axes, image.Size);
            PointF center = FootprintCenter(tip);
            // Bound rotated tips and leave room for the point marker and anti-aliased edges.
            float radius = Math.Max(5 * UiScale, (float)(Math.Sqrt(tip.Width * tip.Width + tip.Height * tip.Height) * viewport.Scale / 2)) + 3 * UiScale;
            InvalidateOverlayPixels(Rectangle.Intersect(ClientRectangle, Rectangle.Ceiling(
                RectangleF.FromLTRB((float)Math.Floor(center.X - radius), (float)Math.Floor(center.Y - radius),
                    center.X + radius, center.Y + radius))));
        }
    }

    private PointF FootprintCenter(ToolFootprint tip)
    {
        return new PointF((float)(viewport.Left + tip.Center.X * viewport.Scale),
            (float)(viewport.Top + tip.Center.Y * viewport.Scale));
    }

    private void PaintToolFootprint(Graphics graphics)
    {
        if (toolFootprint.Width <= 0 || SpacePressed || IsPanning) return;
        GraphicsState saved = graphics.Save();
        try
        {
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            graphics.PixelOffsetMode = PixelOffsetMode.Default;
            footprintOutline.Width = 2.5f * UiScale;
            footprintHighlight.Width = UiScale;
            for (int axes = 0; axes <= toolFootprint.Symmetry; axes++)
            {
                if ((axes & toolFootprint.Symmetry) != axes) continue;
                ToolFootprint tip = toolFootprint.Mirror(axes, image.Size);
                PointF center = FootprintCenter(tip);
                float width = (float)(tip.Width * viewport.Scale), height = (float)(tip.Height * viewport.Scale);
                GraphicsState mirror = graphics.Save();
                try
                {
                    graphics.TranslateTransform(center.X, center.Y);
                    graphics.RotateTransform(tip.Angle);
                    DrawFootprint(graphics, footprintOutline, tip.Rectangular, width, height);
                    DrawFootprint(graphics, footprintHighlight, tip.Rectangular, width, height);
                }
                finally { graphics.Restore(mirror); }
            }
        }
        finally { graphics.Restore(saved); }
    }

    private void DrawFootprint(Graphics graphics, Pen pen, bool rectangular, float width, float height)
    {
        if (Math.Max(width, height) < Px(5))
        {
            int arm = Px(4);
            graphics.DrawLine(pen, -arm, 0, arm, 0);
            graphics.DrawLine(pen, 0, -arm, 0, arm);
        }
        else if (rectangular)
            graphics.DrawRectangle(pen, -width / 2, -height / 2, width, height);
        else
            graphics.DrawEllipse(pen, -width / 2, -height / 2, width, height);
    }

    internal EraseStroke EraseStroke;

    internal void ExtendErase(PointF from, PointF to)
    {
        Rectangle area = EraseStroke.Extend(from, to);
        if (!area.IsEmpty) InvalidateOverlay(area);
    }

    internal void ExtendEraseLine(PointF from, PointF to)
    {
        Rectangle area = EraseStroke.ExtendLine(from, to);
        if (!area.IsEmpty) InvalidateOverlay(area);
    }

    internal void ClearEraseStroke()
    {
        if (EraseStroke == null) return;
        EraseStroke.Dispose();
        EraseStroke = null;
        Invalidate();
    }

    // Handles, outlines and markers keep the same visible size on every display.
    private float UiScale { get { return EditorUiLayout.ScaleOf(this); } }
    private int Px(int value) { return EditorUiLayout.Pixels(this, value); }

    private void InvalidateOverlay(RectangleF imageBounds)
    {
        InvalidateOverlayPixels(ProjectDamage(imageBounds, Px(4)));
    }

    private void InvalidateLasso(RectangleF bounds)
    {
        // GDI+ can shift dash pixels where a clipped line meets the rest of the figure.
        // Repaint the outline bounds from the retained image, including its sharp joins.
        if (lassoPath.PointCount != 0) bounds = RectangleF.Union(lassoBounds, bounds);
        InvalidateOverlayPixels(ProjectDamage(bounds, Px(24)));
    }

    private Rectangle ProjectDamage(RectangleF imageBounds, int fringe)
    {
        double scale = viewport.Scale;
        Rectangle pixels = Rectangle.FromLTRB(
            (int)Math.Floor(viewport.Left + imageBounds.Left * scale) - fringe,
            (int)Math.Floor(viewport.Top + imageBounds.Top * scale) - fringe,
            (int)Math.Ceiling(viewport.Left + imageBounds.Right * scale) + fringe,
            (int)Math.Ceiling(viewport.Top + imageBounds.Bottom * scale) + fringe);
        pixels.Intersect(ClientRectangle);
        return pixels;
    }

    internal void UpdateCompositeRegion(Rectangle area)
    {
        ClearViewportRasters();
        int fringe = Math.Max(8, (int)Math.Ceiling(viewport.Scale * 2));
        Rectangle dirty = ProjectDamage(area, fringe);
        if (dirty.Width <= 0 || dirty.Height <= 0) return;
        if (canvasBackdropValid)
        {
            using (var graphics = Graphics.FromImage(canvasBackdrop))
            {
                graphics.SetClip(dirty);
                var bounds = new RectangleF((float)viewport.Left, (float)viewport.Top,
                    (float)(image.Width * viewport.Scale), (float)(image.Height * viewport.Scale));
                PaintCanvasSurround(graphics, dirty, bounds);
                PaintImage(graphics, bounds, dirty, true);
            }
        }
        InvalidateOverlayPixels(dirty);
    }

    internal void InvalidateTextHandles(Rectangle imageBounds) { InvalidateOverlayPixels(ProjectDamage(imageBounds, Px(8))); }

    private void InvalidateOverlayPixels(Rectangle pixels)
    {
        if (pixels.Width <= 0 || pixels.Height <= 0) return;
        overlayInvalidation = true;
        try { Invalidate(pixels); }
        finally { overlayInvalidation = false; }
    }

    private PointF? eyedropperPreviewPoint;
    private Color eyedropperRingColor;

    internal void SetEyedropperPreview(PointF? point, Color color)
    {
        if (eyedropperPreviewPoint == point && eyedropperRingColor == color) return;
        if (eyedropperPreviewPoint.HasValue) InvalidateOverlayPixels(Rectangle.Ceiling(EyedropperRingBounds(eyedropperPreviewPoint.Value)));
        eyedropperPreviewPoint = point;
        eyedropperRingColor = color;
        if (point.HasValue) InvalidateOverlayPixels(Rectangle.Ceiling(EyedropperRingBounds(point.Value)));
    }

    private RectangleF EyedropperRingBounds(PointF point)
    {
        float radius = EditorUiLayout.Pixels(this, 49);
        return new RectangleF((float)(viewport.Left + point.X * viewport.Scale) - radius,
            (float)(viewport.Top + point.Y * viewport.Scale) - radius, radius * 2, radius * 2);
    }

    private void PaintEyedropperPreview(Graphics graphics)
    {
        if (!eyedropperPreviewPoint.HasValue) return;
        RectangleF bounds = EyedropperRingBounds(eyedropperPreviewPoint.Value);
        int inset = EditorUiLayout.Pixels(this, 10);
        bounds.Inflate(-inset, -inset);
        GraphicsState state = graphics.Save();
        try
        {
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using (var outline = new Pen(Color.FromArgb(142, 149, 156), inset * 1.7f))
                graphics.DrawEllipse(outline, bounds);
            bounds.Inflate(-inset * .35f, -inset * .35f);
            using (var sample = new Pen(eyedropperRingColor, inset * .85f))
                graphics.DrawEllipse(sample, bounds);
        }
        finally { graphics.Restore(state); }
    }

    private void PaintSelectionFeedback(Graphics graphics)
    {
        PaintSlices(graphics);
        PaintSliceGuidePreview(graphics);
        DrawSelection(graphics, selectionOutline, selectionOffset);
        DrawSelection(graphics, selectionShape, Point.Empty);
        DrawSelection(graphics, magneticTail, Point.Empty);
        if (!polygonPointer.HasValue)
        {
            DrawSelection(graphics, lassoPath, Point.Empty);
            return;
        }
        // Draw the moving edge as part of the figure so GDI+ preserves native dash joins.
        using (var polygon = (GraphicsPath)lassoPath.Clone())
        {
            polygon.AddLine(lastVertex.Value, polygonPointer.Value);
            DrawSelection(graphics, polygon, Point.Empty);
        }
    }

    private Rectangle[] slices = new Rectangle[0];
    private int[] sliceColumns = new int[0], sliceRows = new int[0];
    private Rectangle sliceDraft;
    private int movingSliceIndex = -1;
    private int selectedSlice = -1;
    private readonly HashSet<int> additionalSelectedSlices = new HashSet<int>();
    private Point sliceGroupOffset;
    private bool sliceMarquee;
    private bool showSlices;
    private bool showSliceHandles;
    private bool highlightSliceTiles;
    private Size resolvedSliceSize;
    private List<SliceLayout.Tile> resolvedSlices;

    internal void SetSlices(Rectangle[] regions, int selected, bool show, bool highlight, HashSet<int> additional, bool handles)
    {
        bool sameRegions = System.Linq.Enumerable.SequenceEqual(regions, slices);
        bool sameSelection = additional == null ? additionalSelectedSlices.Count == 0 : additionalSelectedSlices.SetEquals(additional);
        if (sameRegions && sameSelection && show == showSlices && selected == selectedSlice &&
            highlight == highlightSliceTiles && handles == showSliceHandles) return;
        if (!sameRegions) resolvedSlices = null;
        slices = regions;
        selectedSlice = selected;
        additionalSelectedSlices.Clear();
        if (additional != null) additionalSelectedSlices.UnionWith(additional);
        showSlices = show;
        showSliceHandles = handles;
        highlightSliceTiles = highlight;
        InvalidateOverlayPixels(ClientRectangle);
    }

    private static readonly Point[] SliceHandleDirections = {
        new Point(-1, -1), new Point(1, -1), new Point(-1, 1), new Point(1, 1),
        new Point(0, -1), new Point(0, 1), new Point(-1, 0), new Point(1, 0)
    };

    internal Rectangle? CropBounds { get; set; }

    internal Point CropHandle(Point client)
    {
        if (!CropBounds.HasValue) return Point.Empty;
        RectangleF r = ProjectSlice(CropBounds.Value);
        int reach = Px(7);
        if (!RectangleF.Inflate(r, reach, reach).Contains(client)) return Point.Empty;
        int x = Math.Abs(client.X - r.Left) <= reach && client.X <= r.Left + r.Width / 2 ? -1 :
            Math.Abs(client.X - r.Right) <= reach ? 1 : 0;
        int y = Math.Abs(client.Y - r.Top) <= reach && client.Y <= r.Top + r.Height / 2 ? -1 :
            Math.Abs(client.Y - r.Bottom) <= reach ? 1 : 0;
        return new Point(x, y);
    }

    private void PaintCrop(Graphics g, RectangleF canvas)
    {
        RectangleF r = ProjectSlice(CropBounds.Value);
        GraphicsState saved = g.Save();
        g.SetClip(canvas, CombineMode.Exclude);
        g.FillRectangle(checkerboard, r);
        g.Restore(saved);
        saved = g.Save();
        g.SetClip(r, CombineMode.Exclude);
        using (var shade = new SolidBrush(Color.FromArgb(155, Color.Black)))
            g.FillRectangle(shade, canvas);
        g.Restore(saved);
        using (var outline = new Pen(Color.Black, 3 * UiScale))
        using (var edge = new Pen(EditorTheme.Ink, UiScale))
        using (var grid = new Pen(Color.FromArgb(125, Color.White)))
        using (var fill = new SolidBrush(EditorTheme.Ink))
        {
            for (int i = 1; i < 3; i++)
            {
                float x = r.Left + i * r.Width / 3, y = r.Top + i * r.Height / 3;
                g.DrawLine(grid, x, r.Top, x, r.Bottom);
                g.DrawLine(grid, r.Left, y, r.Right, y);
            }
            g.DrawRectangle(outline, r.X, r.Y, r.Width, r.Height);
            g.DrawRectangle(edge, r.X, r.Y, r.Width, r.Height);
            foreach (Point direction in SliceHandleDirections)
                DrawGrip(g, Point.Round(SliceHandlePosition(r, direction)), fill);
        }
    }

    private RectangleF ProjectSlice(Rectangle region)
    {
        float scale = (float)viewport.Scale;
        return new RectangleF((float)viewport.Left + region.X * scale, (float)viewport.Top + region.Y * scale,
            region.Width * scale, region.Height * scale);
    }

    private static PointF SliceHandlePosition(RectangleF bounds, Point handle)
    {
        return new PointF(bounds.Left + (handle.X + 1) * bounds.Width / 2,
            bounds.Top + (handle.Y + 1) * bounds.Height / 2);
    }

    private float SliceHandleRadius(RectangleF bounds)
    {
        return Math.Min(EditorUiLayout.Pixels(this, 5), Math.Min(bounds.Width, bounds.Height) / 5);
    }

    internal bool TryGetSliceHandle(Point pixel, out int owner, out Point direction)
    {
        owner = -1;
        direction = Point.Empty;
        if (!showSlices || !showSliceHandles) return false;
        float closest = float.MaxValue;
        for (int i = slices.Length - 1; i >= 0; i--)
        {
            if (i != selectedSlice && !additionalSelectedSlices.Contains(i)) continue;
            RectangleF bounds = ProjectSlice(slices[i]);
            float radius = SliceHandleRadius(bounds);
            foreach (Point handle in SliceHandleDirections)
            {
                PointF position = SliceHandlePosition(bounds, handle);
                float dx = pixel.X - position.X, dy = pixel.Y - position.Y;
                float distance = dx * dx + dy * dy;
                if (Math.Abs(dx) > radius || Math.Abs(dy) > radius || distance >= closest) continue;
                closest = distance;
                owner = i;
                direction = handle;
            }
        }
        return owner >= 0;
    }

    internal void SetSliceDraft(Rectangle bounds, int movingIndex = -1, bool marquee = false, Point groupOffset = default(Point))
    {
        if (sliceDraft == bounds && movingSliceIndex == movingIndex && sliceMarquee == marquee && sliceGroupOffset == groupOffset) return;
        if (sliceGroupOffset != groupOffset)
        {
            foreach (int i in additionalSelectedSlices)
                InvalidateSliceMove(slices[i], sliceGroupOffset, groupOffset);
            if (selectedSlice >= 0 && selectedSlice < slices.Length)
                InvalidateSliceMove(slices[selectedSlice], sliceGroupOffset, groupOffset);
        }
        if (movingSliceIndex != movingIndex)
        {
            int previousOwner = movingSliceIndex;
            if (resolvedSlices != null)
                foreach (SliceLayout.Tile tile in resolvedSlices)
                    if (tile.Owner >= 0 && (tile.Owner == previousOwner || tile.Owner == movingIndex))
                        InvalidateOverlayPixels(ProjectDamage(tile.Bounds, Px(42)));
        }
        if (!sliceDraft.IsEmpty) InvalidateOverlayPixels(ProjectDamage(sliceDraft, Px(42)));
        sliceDraft = bounds;
        movingSliceIndex = movingIndex;
        sliceMarquee = marquee;
        sliceGroupOffset = groupOffset;
        if (!sliceDraft.IsEmpty) InvalidateOverlayPixels(ProjectDamage(sliceDraft, Px(42)));
    }

    private void InvalidateSliceMove(Rectangle bounds, Point before, Point after)
    {
        bounds.Offset(before);
        InvalidateOverlayPixels(ProjectDamage(bounds, Px(42)));
        bounds.Offset(after.X - before.X, after.Y - before.Y);
        InvalidateOverlayPixels(ProjectDamage(bounds, Px(42)));
    }

    internal void SetSliceGuides(int[] columns, int[] rows)
    {
        if (System.Linq.Enumerable.SequenceEqual(columns, sliceColumns) &&
            System.Linq.Enumerable.SequenceEqual(rows, sliceRows)) return;
        sliceColumns = columns;
        sliceRows = rows;
        InvalidateOverlayPixels(ClientRectangle);
    }

    private bool? guidePreviewVertical;
    private int? guidePreviewPosition;

    internal void SetSliceGuidePreview(bool? vertical, int? position)
    {
        if (guidePreviewVertical == vertical && guidePreviewPosition == position) return;
        if (image != null && guidePreviewPosition.HasValue)
            InvalidateOverlayPixels(ProjectDamage(SliceGuideLine(), Px(4)));
        guidePreviewVertical = vertical;
        guidePreviewPosition = position;
        if (image != null && position.HasValue)
            InvalidateOverlayPixels(ProjectDamage(SliceGuideLine(), Px(4)));
        UpdateCursor();
    }

    private Rectangle SliceGuideLine()
    {
        int position = guidePreviewPosition.Value;
        return guidePreviewVertical == true ? new Rectangle(position, 0, 1, image.Height) :
            new Rectangle(0, position, image.Width, 1);
    }

    private void PaintSliceGuidePreview(Graphics graphics)
    {
        if (image == null || !guidePreviewPosition.HasValue) return;
        RectangleF bounds = ProjectSlice(SliceGuideLine());
        using (var line = new Pen(EditorTheme.Accent, UiScale) { DashStyle = DashStyle.Dash })
            graphics.DrawLine(line, bounds.Left, bounds.Top,
                guidePreviewVertical == true ? bounds.Left : bounds.Right,
                guidePreviewVertical == true ? bounds.Bottom : bounds.Top);
    }

    private void PaintSlices(Graphics graphics)
    {
        float scale = (float)viewport.Scale;
        if (image != null && (sliceColumns.Length != 0 || sliceRows.Length != 0))
        {
            float left = (float)viewport.Left, top = (float)viewport.Top;
            using (var guide = new Pen(EditorTheme.Ink, UiScale) { DashStyle = DashStyle.Dot })
            {
                foreach (int column in sliceColumns)
                    if (column < image.Width)
                        graphics.DrawLine(guide, left + column * scale, top, left + column * scale, top + image.Height * scale);
                foreach (int row in sliceRows)
                    if (row < image.Height)
                        graphics.DrawLine(guide, left, top + row * scale, left + image.Width * scale, top + row * scale);
            }
        }
        if (!showSlices || image == null) return;
        if (resolvedSlices == null || resolvedSliceSize != image.Size)
        {
            resolvedSliceSize = image.Size;
            resolvedSlices = SliceLayout.Resolve(resolvedSliceSize, slices);
        }
        Color selectable = Color.FromArgb(102, 194, 245);
        Color selected = Color.FromArgb(255, 202, 105);
        using (var outline = new Pen(Color.FromArgb(25, 32, 42), 3 * UiScale))
        using (var edge = new Pen(selectable))
        using (var labelBackground = new SolidBrush(outline.Color))
        using (var tint = new SolidBrush(Color.Transparent))
        {
            for (int i = 0; i <= resolvedSlices.Count; i++)
            {
                bool draft = i == resolvedSlices.Count;
                int owner = draft ? movingSliceIndex : resolvedSlices[i].Owner;
                if (!draft && movingSliceIndex >= 0 && owner == movingSliceIndex) continue;
                Rectangle region = draft ? sliceDraft : resolvedSlices[i].Bounds;
                if (region.IsEmpty) continue;
                bool isSelected = owner >= 0 && (owner == selectedSlice || additionalSelectedSlices.Contains(owner));
                if (!draft && isSelected) region.Offset(sliceGroupOffset);
                RectangleF bounds = ProjectSlice(region);
                edge.Width = (isSelected ? 2 : 1) * UiScale;
                edge.Color = draft && sliceMarquee ? selectable :
                    draft || isSelected ? selected : owner >= 0 ? selectable : EditorTheme.Muted;
                edge.DashStyle = draft ? DashStyle.Dash : owner < 0 ? DashStyle.Dot : DashStyle.Solid;
                if (highlightSliceTiles && (owner >= 0 || (draft && !sliceMarquee)))
                {
                    tint.Color = Color.FromArgb(isSelected || draft ? 35 : 25, edge.Color);
                    graphics.FillRectangle(tint, bounds);
                }
                graphics.DrawRectangle(outline, bounds.X, bounds.Y, bounds.Width, bounds.Height);
                graphics.DrawRectangle(edge, bounds.X, bounds.Y, bounds.Width, bounds.Height);
                if (draft) continue;
                string number = (i + 1).ToString();
                Size label = TextRenderer.MeasureText(number, Font);
                var tag = new Rectangle(Point.Round(bounds.Location), label);
                graphics.FillRectangle(labelBackground, tag);
                TextRenderer.DrawText(graphics, number, Font, tag, edge.Color);
            }
        }
        if (!showSliceHandles) return;
        using (var fill = new SolidBrush(selectable))
        using (var border = new Pen(EditorTheme.Canvas))
            for (int i = 0; i < slices.Length; i++)
            {
                if (i != selectedSlice && !additionalSelectedSlices.Contains(i)) continue;
                Rectangle region = i == movingSliceIndex ? sliceDraft : slices[i];
                region.Offset(sliceGroupOffset);
                RectangleF bounds = ProjectSlice(region);
                float radius = SliceHandleRadius(bounds) * .75f;
                foreach (Point handle in SliceHandleDirections)
                {
                    PointF position = SliceHandlePosition(bounds, handle);
                    var box = new RectangleF(position.X - radius, position.Y - radius, radius * 2, radius * 2);
                    graphics.FillRectangle(fill, box);
                    if (radius >= 1) graphics.DrawRectangle(border, box.X, box.Y, box.Width, box.Height);
                }
            }
    }
}

internal static class SliceLayout
{
    internal sealed class Tile
    {
        internal Rectangle Bounds;
        internal readonly int Owner;
        internal Tile(Rectangle bounds, int owner) { Bounds = bounds; Owner = owner; }
    }

    internal static List<Tile> Resolve(Size snapshotSize, IList<Rectangle> slices)
    {
        var canvas = new Rectangle(Point.Empty, snapshotSize);
        var result = new List<Tile>();
        if (canvas.Width <= 0 || canvas.Height <= 0) return result;
        var rectangles = new Rectangle[slices.Count];
        var bands = new SortedDictionary<int, List<int>> { { 0, new List<int>() }, { canvas.Height, new List<int>() } };
        for (int i = 0; i < slices.Count; i++)
        {
            Rectangle bounds = rectangles[i] = Rectangle.Intersect(canvas, slices[i]);
            if (bounds.Width <= 0 || bounds.Height <= 0) continue;
            AddEdge(bands, bounds.Top, i);
            AddEdge(bands, bounds.Bottom, i);
        }

        var active = new HashSet<int>();
        var previous = new Dictionary<Tuple<int, int, int>, Tile>();
        int top = 0;
        foreach (var band in bands)
        {
            if (band.Key > top)
            {
                var edges = new SortedDictionary<int, List<int>> { { 0, new List<int>() }, { canvas.Width, new List<int>() } };
                foreach (int i in active)
                {
                    AddEdge(edges, rectangles[i].Left, i);
                    AddEdge(edges, rectangles[i].Right, i);
                }
                var covering = new SortedSet<int>();
                var next = new Dictionary<Tuple<int, int, int>, Tile>();
                int left = 0, owner = -1;
                foreach (var edge in edges)
                {
                    foreach (int i in edge.Value)
                        if (rectangles[i].Right == edge.Key) covering.Remove(i); else covering.Add(i);
                    int nextOwner = covering.Count == 0 ? -1 : covering.Max;
                    if (nextOwner == owner && edge.Key != canvas.Width) continue;
                    if (left < edge.Key)
                    {
                        var key = Tuple.Create(left, edge.Key, owner);
                        Tile tile;
                        if (previous.TryGetValue(key, out tile))
                            tile.Bounds = Rectangle.FromLTRB(left, tile.Bounds.Top, edge.Key, band.Key);
                        else
                        {
                            tile = new Tile(Rectangle.FromLTRB(left, top, edge.Key, band.Key), owner);
                            result.Add(tile);
                        }
                        next.Add(key, tile);
                    }
                    left = edge.Key;
                    owner = nextOwner;
                }
                previous = next;
            }
            foreach (int i in band.Value)
                if (rectangles[i].Bottom == band.Key) active.Remove(i); else active.Add(i);
            top = band.Key;
        }
        return result;
    }

    private static void AddEdge(SortedDictionary<int, List<int>> edges, int position, int index)
    {
        List<int> items;
        if (!edges.TryGetValue(position, out items)) edges.Add(position, items = new List<int>());
        items.Add(index);
    }
}

internal static class SelectionCursor
{
    [StructLayout(LayoutKind.Sequential)]
    private struct IconInfo
    {
        internal int Icon, X, Y;
        internal IntPtr Mask, Color;
    }

    [DllImport("user32.dll")] private static extern bool GetIconInfo(IntPtr icon, out IconInfo info);
    [DllImport("user32.dll")] private static extern IntPtr CreateIconIndirect(ref IconInfo info);
    [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr icon);
    [DllImport("user32.dll")] internal static extern bool DestroyCursor(IntPtr cursor);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr bitmap);

    internal static IntPtr Create(SelectionMode mode)
    {
        Size size = SystemInformation.CursorSize;
        using (var bitmap = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppArgb))
        {
            using (Graphics graphics = Graphics.FromImage(bitmap))
            {
                graphics.ScaleTransform(size.Width / 32f, size.Height / 32f);
                var arrow = new[] { new Point(1, 1), new Point(1, 19), new Point(6, 14),
                    new Point(10, 22), new Point(13, 20), new Point(9, 12), new Point(16, 12) };
                graphics.FillPolygon(Brushes.White, arrow);
                graphics.DrawPolygon(Pens.Black, arrow);
                if (mode == SelectionMode.Intersect)
                {
                    using (var outline = new Pen(Color.Black, 5))
                    using (var mark = new Pen(Color.White, 3))
                    {
                        graphics.DrawLine(outline, 19, 16, 28, 27);
                        graphics.DrawLine(outline, 28, 16, 19, 27);
                        graphics.DrawLine(mark, 19, 16, 28, 27);
                        graphics.DrawLine(mark, 28, 16, 19, 27);
                    }
                }
                else
                {
                    if (mode == SelectionMode.Add)
                        graphics.FillRectangle(Brushes.Black, 21, 14, 5, 15);
                    graphics.FillRectangle(Brushes.Black, 16, 19, 15, 5);
                    if (mode == SelectionMode.Add)
                        graphics.FillRectangle(Brushes.White, 22, 15, 3, 13);
                    graphics.FillRectangle(Brushes.White, 17, 20, 13, 3);
                }
            }
            return CreateCursor(bitmap, 1, 1);
        }
    }

    internal static IntPtr CreateEyedropper()
    {
        Size size = SystemInformation.CursorSize;
        using (var bitmap = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppArgb))
        {
            using (var g = Graphics.FromImage(bitmap))
            using (var outline = new Pen(Color.Black, 1.5f) { LineJoin = LineJoin.Round })
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.ScaleTransform(size.Width / 32f, size.Height / 32f);
                var tube = new[] { new Point(2, 29), new Point(4, 23), new Point(17, 10),
                    new Point(22, 15), new Point(9, 28), new Point(2, 29) };
                g.FillPolygon(Brushes.White, tube);
                g.DrawLines(outline, tube);
                g.DrawLine(outline, 7, 24, 14, 17);
                var bulb = new[] { new Point(12, 10), new Point(15, 7), new Point(18, 10),
                    new Point(24, 4), new Point(28, 4), new Point(30, 6), new Point(30, 10),
                    new Point(24, 16), new Point(27, 19), new Point(24, 22) };
                g.FillPolygon(Brushes.White, bulb);
                g.DrawPolygon(outline, bulb);
                g.DrawLine(outline, 15, 10, 24, 19);
            }
            return CreateCursor(bitmap, (int)Math.Round(size.Width * 2 / 32.0), (int)Math.Round(size.Height * 29 / 32.0));
        }
    }

    private static IntPtr CreateCursor(Bitmap bitmap, int x, int y)
    {
        IntPtr icon = bitmap.GetHicon();
        try
        {
            IconInfo info;
            if (!GetIconInfo(icon, out info)) return IntPtr.Zero;
            try { info.Icon = 0; info.X = x; info.Y = y; return CreateIconIndirect(ref info); }
            finally { DeleteObject(info.Mask); DeleteObject(info.Color); }
        }
        finally { DestroyIcon(icon); }
    }
}

internal sealed class CanvasSizeDialog : StoneDialog
{
    internal const DialogResult ClipboardResult = DialogResult.Yes;
    private readonly StoneNumericUpDown width, height;
    private readonly StoneChoiceBox anchor;
    internal Size CanvasSize { get { return new Size((int)width.Value, (int)height.Value); } }
    internal Point AnchorIndex { get { return anchor == null ? new Point(1, 1) : new Point(anchor.SelectedIndex % 3, anchor.SelectedIndex / 3); } }

    internal CanvasSizeDialog(Size current, bool newImage = false)
    {
        SuspendLayout();
        Text = newImage ? "New Image" : "Resize Canvas";
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = ShowInTaskbar = false;
        BackColor = EditorTheme.Surface;
        ForeColor = EditorTheme.Ink;

        width = Dimension(current.Width);
        height = Dimension(current.Height);
        var panel = new TableLayoutPanel { ColumnCount = 2, Dock = DockStyle.Fill, Padding = new Padding(18, 14, 18, 14) };
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        AddRow(panel, "Width (pixels)", width);
        AddRow(panel, "Height (pixels)", height);
        if (!newImage)
        {
            anchor = new StoneChoiceBox(5);
            anchor.Items.AddRange(new object[] { "Top left", "Top center", "Top right", "Middle left", "Center",
                "Middle right", "Bottom left", "Bottom center", "Bottom right" });
            anchor.SelectedIndex = 4;
            AddRow(panel, "Anchor", anchor);
            AddWideRow(panel, new Label
            {
                Text = "Shrinking hides pixels outside the canvas. Expand it to reveal them again.",
                Dock = DockStyle.Fill, ForeColor = EditorTheme.Muted, Margin = new Padding(0, 5, 0, 0)
            }, new RowStyle(SizeType.Absolute, 42));
        }

        var error = new Label { ForeColor = Color.FromArgb(255, 171, 160), Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft };
        AddWideRow(panel, error, new RowStyle(SizeType.Percent, 100));
        var ok = EditorTheme.Button(newImage ? "Create" : "Apply", true);
        var cancel = EditorTheme.Button("Cancel", false);
        ok.DialogResult = DialogResult.OK;
        cancel.DialogResult = DialogResult.Cancel;
        var buttons = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.RightToLeft, WrapContents = false, Margin = Padding.Empty };
        buttons.Controls.Add(cancel);
        buttons.Controls.Add(ok);
        if (newImage)
        {
            var clipboard = EditorTheme.Button("From clipboard", false);
            clipboard.DialogResult = ClipboardResult;
            buttons.Controls.Add(clipboard);
        }
        AddWideRow(panel, buttons, new RowStyle(SizeType.AutoSize));
        Controls.Add(panel);
        AcceptButton = ok;
        CancelButton = cancel;
        ActiveControl = width;
        ok.Click += delegate
        {
            if ((long)CanvasSize.Width * CanvasSize.Height <= 100000000) return;
            error.Text = "Choose a canvas of at most 100 million pixels.";
            DialogResult = DialogResult.None;
            width.Focus();
        };
        width.ValueChanged += delegate { error.Text = ""; };
        height.ValueChanged += delegate { error.Text = ""; };

        ClientSize = new Size(360, newImage ? 147 : 302);
        ResumeLayout(true);
    }


    private static StoneNumericUpDown Dimension(int pixels)
    {
        return new StoneNumericUpDown(enableDrag: false) { Minimum = 1, Maximum = Math.Max(32768, pixels), Value = pixels, ThousandsSeparator = true,
            BackColor = EditorTheme.Input, ForeColor = EditorTheme.Ink };
    }

    private static void AddRow(TableLayoutPanel panel, string label, Control control)
    {
        int row = panel.RowCount++;
        panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        panel.Controls.Add(new Label { Text = label, AutoSize = true, Anchor = AnchorStyles.Left,
            Margin = new Padding(0, 0, 16, 0) }, 0, row);
        control.AccessibleName = label;
        control.Dock = DockStyle.Fill;
        control.Margin = new Padding(0, 3, 0, 5);
        panel.Controls.Add(control, 1, row);
    }

    private static void AddWideRow(TableLayoutPanel panel, Control control, RowStyle style)
    {
        int row = panel.RowCount++;
        panel.RowStyles.Add(style);
        panel.Controls.Add(control, 0, row);
        panel.SetColumnSpan(control, 2);
    }
}

internal enum GradientShape { Linear, Radial, Angle, Reflected, Diamond }

internal struct GradientStop
{
    internal readonly double Position;
    internal readonly Color Color;

    internal GradientStop(double position, Color color) { Position = Math.Min(1, Math.Max(0, position)); Color = color; }

    // The stops are in order from first to last.
    internal static int At(GradientStop[] stops, double position)
    {
        if (position < stops[0].Position) return stops[0].Color.ToArgb();
        for (int i = 1; i < stops.Length; i++)
            if (position < stops[i].Position)
                return PickerColor.Interpolate(stops[i - 1].Color, stops[i].Color,
                    (position - stops[i - 1].Position) / (stops[i].Position - stops[i - 1].Position));
        return stops[stops.Length - 1].Color.ToArgb();
    }

    internal static GradientStop[] Even(params int[] colors)
    {
        var stops = new GradientStop[colors.Length];
        for (int i = 0; i < stops.Length; i++) stops[i] = new GradientStop((double)i / (stops.Length - 1), Color.FromArgb(255, Color.FromArgb(colors[i])));
        return stops;
    }

    internal static GradientStop[] Reverse(GradientStop[] stops)
    {
        var turned = new GradientStop[stops.Length];
        for (int i = 0; i < stops.Length; i++) turned[i] = new GradientStop(1 - stops[stops.Length - 1 - i].Position, stops[stops.Length - 1 - i].Color);
        return turned;
    }
}

// Shows the gradient with a marker for each color. Click to add, drag to move, double-click to change, right-click to remove.
internal sealed class GradientBar : Control
{
    internal const int MostStops = 16;
    internal Func<GradientStop[]> Read;
    internal Action<GradientStop[]> Changed;
    internal Func<Color, Color?> PickColor;
    private int selected, dragging = -1;

    internal GradientBar()
    {
        TabStop = true;
        AccessibleName = "Gradient colors";
        AccessibleRole = AccessibleRole.Slider;
        SetStyle(ControlStyles.Selectable | ControlStyles.StandardClick | ControlStyles.StandardDoubleClick | ControlStyles.ResizeRedraw |
            ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.SupportsTransparentBackColor, true);
    }

    private int Grip { get { return Math.Max(4, Height / 7); } }
    private Rectangle Track { get { return new Rectangle(Grip, 1, Math.Max(2, Width - 2 * Grip), Math.Max(2, Height - 2 * Grip - 4)); } }
    private float MarkerX(GradientStop stop) { return Track.Left + (float)stop.Position * (Track.Width - 1); }
    private double PositionAt(int x) { return Math.Min(1, Math.Max(0, (double)(x - Track.Left) / (Track.Width - 1))); }

    private int MarkerAt(int x)
    {
        GradientStop[] stops = Read();
        int best = -1;
        float distance = Grip + 1;
        for (int i = 0; i < stops.Length; i++)
        {
            float gap = Math.Abs(MarkerX(stops[i]) - x);
            // At the same place, prefer the one that can still move.
            if (gap < distance || gap == distance && best >= 0 && stops[i].Position < 1) { distance = gap; best = i; }
        }
        return best;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        GradientStop[] stops = Read();
        Rectangle track = Track;
        SwatchPaint.Draw(e.Graphics, track, Color.Transparent, 5);
        for (int x = 1; x < track.Width - 1; x++)
            using (var pen = new Pen(Color.FromArgb(GradientStop.At(stops, (double)x / (track.Width - 1)))))
                e.Graphics.DrawLine(pen, track.Left + x, track.Top + 1, track.Left + x, track.Bottom - 2);
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        for (int i = 0; i < stops.Length; i++)
        {
            float x = MarkerX(stops[i]), top = track.Bottom + 1;
            var marker = new[] { new PointF(x, top), new PointF(x + Grip, top + Grip), new PointF(x + Grip, Height - 2),
                new PointF(x - Grip, Height - 2), new PointF(x - Grip, top + Grip) };
            using (var fill = new SolidBrush(Color.FromArgb(255, stops[i].Color)))
            using (var edge = new Pen(i == Math.Min(selected, stops.Length - 1) ? EditorTheme.Accent : EditorTheme.Ink,
                (i == selected ? 2 : 1) * EditorUiLayout.ScaleOf(this)))
            {
                e.Graphics.FillPolygon(fill, marker);
                e.Graphics.DrawPolygon(edge, marker);
            }
        }
        if (Focused && ShowFocusCues) ControlPaint.DrawFocusRectangle(e.Graphics, ClientRectangle);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        Focus();
        base.OnMouseDown(e);
        int hit = MarkerAt(e.X);
        if (e.Button == MouseButtons.Right) { if (hit >= 0) Remove(hit); return; }
        if (e.Button != MouseButtons.Left) return;
        if (hit < 0)
        {
            var stops = new System.Collections.Generic.List<GradientStop>(Read());
            if (stops.Count >= MostStops) return;
            double position = PositionAt(e.X);
            hit = stops.FindIndex(stop => stop.Position > position);
            if (hit < 0) hit = stops.Count;
            stops.Insert(hit, new GradientStop(position, Color.FromArgb(GradientStop.At(stops.ToArray(), position))));
            Changed(stops.ToArray());
        }
        selected = dragging = hit;
        Invalidate();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (dragging < 0) { Cursor = MarkerAt(e.X) >= 0 ? Cursors.SizeWE : Cursors.Hand; return; }
        MoveSelected(PositionAt(e.X));
    }

    protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); dragging = -1; }
    protected override void OnMouseCaptureChanged(EventArgs e) { base.OnMouseCaptureChanged(e); dragging = -1; }

    protected override void OnMouseDoubleClick(MouseEventArgs e)
    {
        base.OnMouseDoubleClick(e);
        dragging = -1;
        if (e.Button == MouseButtons.Left && MarkerAt(e.X) >= 0) EditSelected();
    }

    // A marker stops at its neighbors, so the colors keep their order.
    private void MoveSelected(double position)
    {
        GradientStop[] stops = (GradientStop[])Read().Clone();
        if (selected >= stops.Length) return;
        if (selected > 0) position = Math.Max(position, stops[selected - 1].Position);
        if (selected < stops.Length - 1) position = Math.Min(position, stops[selected + 1].Position);
        if (Math.Min(1, Math.Max(0, position)) == stops[selected].Position) return;
        stops[selected] = new GradientStop(position, stops[selected].Color);
        Changed(stops);
        Invalidate();
    }

    private void EditSelected()
    {
        GradientStop[] stops = (GradientStop[])Read().Clone();
        selected = Math.Min(selected, stops.Length - 1);
        Color? color = PickColor(stops[selected].Color);
        if (!color.HasValue) return;
        stops[selected] = new GradientStop(stops[selected].Position, color.Value);
        Changed(stops);
        Invalidate();
    }

    private void Remove(int index)
    {
        var stops = new System.Collections.Generic.List<GradientStop>(Read());
        if (stops.Count <= 2 || index >= stops.Count) return;
        stops.RemoveAt(index);
        selected = Math.Min(index, stops.Count - 1);
        Changed(stops.ToArray());
        Invalidate();
    }

    protected override bool IsInputKey(Keys keyData)
    {
        Keys key = keyData & Keys.KeyCode;
        return key == Keys.Left || key == Keys.Right || key == Keys.Up || key == Keys.Down || key == Keys.Enter || base.IsInputKey(keyData);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        int count = Read().Length;
        selected = Math.Min(selected, count - 1);
        if (e.KeyCode == Keys.Up || e.KeyCode == Keys.Down) selected = (selected + (e.KeyCode == Keys.Up ? count - 1 : 1)) % count;
        else if (e.KeyCode == Keys.Left || e.KeyCode == Keys.Right) MoveSelected(Read()[selected].Position + (e.KeyCode == Keys.Left ? -.01 : .01));
        else if (e.KeyCode == Keys.Delete) Remove(selected);
        else if (e.KeyCode == Keys.Enter || e.KeyCode == Keys.Space) EditSelected();
        else return;
        e.Handled = e.SuppressKeyPress = true;
        Invalidate();
    }

    protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
    protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }
}

// Chooses the 255 colors that suit one picture best. Pictures with fewer colors keep them exactly.
internal sealed class GifColors
{
    private sealed class Cell { internal double Count, R, G, B; }

    private sealed class Box
    {
        internal System.Collections.Generic.List<Cell> Cells;
        internal double Count, R, G, B, Spread;
        internal int Axis;

        internal Box(System.Collections.Generic.List<Cell> cells)
        {
            Cells = cells;
            foreach (Cell cell in cells) { Count += cell.Count; R += cell.R * cell.Count; G += cell.G * cell.Count; B += cell.B * cell.Count; }
            R /= Count; G /= Count; B /= Count;
            double r = 0, g = 0, b = 0;
            foreach (Cell cell in cells)
            {
                r += (cell.R - R) * (cell.R - R) * cell.Count;
                g += (cell.G - G) * (cell.G - G) * cell.Count;
                b += (cell.B - B) * (cell.B - B) * cell.Count;
            }
            Axis = g >= r && g >= b ? 1 : r >= b ? 0 : 2;
            Spread = cells.Count < 2 ? 0 : Math.Max(g, Math.Max(r, b));
        }

        internal double Value(Cell cell) { return Axis == 0 ? cell.R : Axis == 1 ? cell.G : cell.B; }
        internal double Mean { get { return Axis == 0 ? R : Axis == 1 ? G : B; } }
    }

    internal readonly byte[] Red = new byte[255], Green = new byte[255], Blue = new byte[255];
    internal readonly int Count;
    private readonly System.Collections.Generic.Dictionary<int, byte> exact = new System.Collections.Generic.Dictionary<int, byte>();
    private readonly short[] nearest;
    private readonly float[] error, next;

    internal GifColors(Bitmap image)
    {
        // Six bits per channel find the clusters. Each cell still counts its true average color.
        var sums = new long[262144][];
        bool few = true;
        int previous = 0;
        for (int y = 0; y < image.Height; y++)
            foreach (int pixel in SelectionPixels.Read(image, new Rectangle(0, y, image.Width, 1)))
            {
                if ((uint)pixel >> 24 < 128) continue;
                int r = (pixel >> 16) & 255, g = (pixel >> 8) & 255, b = pixel & 255;
                if (few && (exact.Count == 0 || pixel != previous) && !exact.ContainsKey(pixel & 0xFFFFFF))
                {
                    if (exact.Count == 255) few = false;
                    else
                    {
                        Red[exact.Count] = (byte)r; Green[exact.Count] = (byte)g; Blue[exact.Count] = (byte)b;
                        exact.Add(pixel & 0xFFFFFF, (byte)(exact.Count + 1));
                    }
                }
                previous = pixel;
                int key = r >> 2 << 12 | g >> 2 << 6 | b >> 2;
                long[] sum = sums[key] ?? (sums[key] = new long[4]);
                sum[0]++; sum[1] += r; sum[2] += g; sum[3] += b;
            }
        if (few) { Count = exact.Count; return; }

        exact = null;
        var cells = new System.Collections.Generic.List<Cell>();
        foreach (long[] sum in sums)
            if (sum != null) cells.Add(new Cell { Count = sum[0], R = (double)sum[1] / sum[0], G = (double)sum[2] / sum[0], B = (double)sum[3] / sum[0] });
        var boxes = new System.Collections.Generic.List<Box> { new Box(cells) };
        while (boxes.Count < 255)
        {
            int widest = 0;
            for (int i = 1; i < boxes.Count; i++) if (boxes[i].Spread > boxes[widest].Spread) widest = i;
            Box box = boxes[widest];
            if (box.Spread <= 0) break;
            var low = box.Cells.FindAll(cell => box.Value(cell) <= box.Mean);
            var high = box.Cells.FindAll(cell => box.Value(cell) > box.Mean);
            if (low.Count == 0 || high.Count == 0) { box.Spread = 0; continue; }
            boxes[widest] = new Box(low);
            boxes.Add(new Box(high));
        }
        Count = boxes.Count;
        for (int i = 0; i < Count; i++)
        {
            Red[i] = (byte)Math.Round(boxes[i].R); Green[i] = (byte)Math.Round(boxes[i].G); Blue[i] = (byte)Math.Round(boxes[i].B);
        }
        nearest = new short[262144];
        error = new float[(image.Width + 2) * 3];
        next = new float[error.Length];
    }

    // Rows must come in order, because the rounding error of each pixel carries on to its neighbors.
    internal byte[] MapRow(int[] pixels, int y)
    {
        var row = new byte[pixels.Length];
        if (exact != null)
        {
            for (int x = 0; x < row.Length; x++) if ((uint)pixels[x] >> 24 >= 128) row[x] = exact[pixels[x] & 0xFFFFFF];
            return row;
        }
        int step = y % 2 == 0 ? 1 : -1;
        for (int x = step > 0 ? 0 : row.Length - 1; x >= 0 && x < row.Length; x += step)
        {
            int pixel = pixels[x], at = (x + 1) * 3;
            if ((uint)pixel >> 24 < 128) continue;
            float r = Limit(((pixel >> 16) & 255) + error[at]), g = Limit(((pixel >> 8) & 255) + error[at + 1]), b = Limit((pixel & 255) + error[at + 2]);
            int color = Nearest((int)(r + .5f), (int)(g + .5f), (int)(b + .5f));
            row[x] = (byte)(color + 1);
            Spread(at, step, 0, r - Red[color]); Spread(at, step, 1, g - Green[color]); Spread(at, step, 2, b - Blue[color]);
        }
        Array.Copy(next, error, error.Length);
        Array.Clear(next, 0, next.Length);
        return row;
    }

    private static float Limit(float value) { return Math.Min(255, Math.Max(0, value)); }

    private void Spread(int at, int step, int channel, float amount)
    {
        error[at + step * 3 + channel] += amount * 7 / 16;
        next[at - step * 3 + channel] += amount * 3 / 16;
        next[at + channel] += amount * 5 / 16;
        next[at + step * 3 + channel] += amount / 16;
    }

    private int Nearest(int r, int g, int b)
    {
        int key = r >> 2 << 12 | g >> 2 << 6 | b >> 2;
        if (nearest[key] != 0) return nearest[key] - 1;
        r = r & 252 | 2; g = g & 252 | 2; b = b & 252 | 2;
        int best = 0, distance = int.MaxValue;
        for (int i = 0; i < Count; i++)
        {
            int dr = r - Red[i], dg = g - Green[i], db = b - Blue[i], d = dr * dr + dg * dg + db * db;
            if (d < distance) { distance = d; best = i; }
        }
        nearest[key] = (short)(best + 1);
        return best;
    }
}

internal static class CanvasPixels
{
    internal static Bitmap Resize(Bitmap source, Size dimension, Point anchor)
    {
        return Translate(source, dimension, ResizeOffset(source.Size, dimension, anchor));
    }

    internal static Bitmap Translate(Bitmap source, Size dimension, Point offset)
    {
        int x = offset.X, y = offset.Y;
        var output = new Bitmap(dimension.Width, dimension.Height, PixelFormat.Format32bppArgb);
        try
        {
            if (source.HorizontalResolution > 0 && source.VerticalResolution > 0)
                output.SetResolution(source.HorizontalResolution, source.VerticalResolution);
            Rectangle destination = Rectangle.Intersect(new Rectangle(x, y, source.Width, source.Height),
                new Rectangle(Point.Empty, dimension));
            var sourceRect = new Rectangle(destination.X - x, destination.Y - y, destination.Width, destination.Height);
            if (destination.Width > 0 && destination.Height > 0) CopyRegion(source, sourceRect, output, destination);
            return output;
        }
        catch { output.Dispose(); throw; }
    }

    internal static Point ResizeOffset(Size source, Size destination, Point anchor)
    {
        return new Point((int)Math.Floor((destination.Width - source.Width) * anchor.X / 2.0),
            (int)Math.Floor((destination.Height - source.Height) * anchor.Y / 2.0));
    }

    internal static void CopyRegion(Bitmap source, Rectangle sourceRect, Bitmap target, Rectangle destination)
    {
        if (ReferenceEquals(source, target))
        {
            // Snapshot the source before writing so overlapping regions are safe.
            lock (source)
                SelectionPixels.Write(target, destination, SelectionPixels.Read(source, sourceRect));
            return;
        }

        lock (source)
        lock (target)
        {
            BitmapData input = source.LockBits(sourceRect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                BitmapData output = target.LockBits(destination, ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
                try
                {
                    PixelWork.Blocks(destination.Width, destination.Height, (start, end) =>
                    {
                        var row = new int[destination.Width];
                        for (int y = start; y < end; y++)
                        {
                            Marshal.Copy(IntPtr.Add(input.Scan0, y * input.Stride), row, 0, row.Length);
                            Marshal.Copy(row, 0, IntPtr.Add(output.Scan0, y * output.Stride), row.Length);
                        }
                    }, pixelsPerWorker: 262144);
                }
                finally { target.UnlockBits(output); }
            }
            finally { source.UnlockBits(input); }
        }
    }
}

internal sealed class ExportOptions : StoneDialog
{
    private readonly StoneChoiceBox format = new StoneChoiceBox(6);
    private readonly StoneNumericUpDown width, height;
    private readonly StoneNumericUpDown quality = new StoneNumericUpDown { Minimum = 1, Maximum = 100, Value = 90 };
    private readonly CheckBox proportional = new StoneCheckBox { Text = "Keep proportions", Checked = true, AutoSize = true };
    private readonly CheckBox lossless = new StoneCheckBox { Text = "Lossless WebP", AutoSize = true };
    private bool updating;
    internal int PixelWidth { get { return (int)width.Value; } }
    internal int PixelHeight { get { return (int)height.Value; } }
    internal int FormatIndex { get { return format.SelectedIndex + 1; } }
    internal int Quality { get { return (int)quality.Value; } }
    internal bool Lossless { get { return FormatIndex == 3 && lossless.Checked; } }

    internal ExportOptions(int imageWidth, int imageHeight)
    {
        Text = "Export settings";
        MinimumSize = new Size(320, 0);
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = ShowInTaskbar = false;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        var layout = new TableLayoutPanel { AutoSize = true, ColumnCount = 2, Padding = new Padding(12), Dock = DockStyle.Top };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 115));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 165));
        format.Items.AddRange(new object[] { "PNG", "JPEG", "WebP", "BMP", "GIF", "TIFF" });
        width = Dimension(imageWidth);
        height = Dimension(imageHeight);
        Row(layout, 0, "Format", format);
        Row(layout, 1, "Width (pixels)", width);
        Row(layout, 2, "Height (pixels)", height);
        Row(layout, 3, "", proportional);
        Row(layout, 4, "Quality", quality);
        Row(layout, 5, "", lossless);
        var ok = new Button { Text = "Export", DialogResult = DialogResult.OK };
        var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel };
        var buttons = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Dock = DockStyle.Fill };
        buttons.Controls.Add(cancel);
        buttons.Controls.Add(ok);
        layout.Controls.Add(buttons, 0, 6);
        layout.SetColumnSpan(buttons, 2);
        Controls.Add(layout);
        AcceptButton = ok;
        CancelButton = cancel;

        width.ValueChanged += delegate { LinkDimension(height, width.Value * imageHeight / imageWidth); };
        height.ValueChanged += delegate { LinkDimension(width, height.Value * imageWidth / imageHeight); };
        format.SelectedIndexChanged += delegate { UpdateCompression(); };
        lossless.CheckedChanged += delegate { UpdateCompression(); };
        format.SelectedIndex = 0;
        ok.Click += delegate
        {
            if ((long)PixelWidth * PixelHeight <= 100000000) return;
            SindriNotice.ShowMessage(this, "Sindri", "Choose an export resolution of at most 100 million pixels.");
            DialogResult = DialogResult.None;
        };
    }

    private static StoneNumericUpDown Dimension(int pixels)
    {
        return new StoneNumericUpDown { Minimum = 1, Maximum = Math.Max(32768, pixels), Value = pixels, ThousandsSeparator = true };
    }

    private static void Row(TableLayoutPanel layout, int index, string label, Control control)
    {
        layout.Controls.Add(new Label { Text = label, AutoSize = true, Anchor = AnchorStyles.Left }, 0, index);
        control.Dock = DockStyle.Fill;
        layout.Controls.Add(control, 1, index);
    }

    private void LinkDimension(StoneNumericUpDown target, decimal value)
    {
        if (updating || !proportional.Checked) return;
        updating = true;
        try { target.Value = Math.Min(target.Maximum, Math.Max(target.Minimum, Math.Round(value))); }
        finally { updating = false; }
    }

    private void UpdateCompression()
    {
        lossless.Enabled = FormatIndex == 3;
        quality.Enabled = FormatIndex == 2 || (FormatIndex == 3 && !lossless.Checked);
    }
}

internal static class ImageFiles
{
    private static readonly string[] filters = {
        "PNG image|*.png", "JPEG image|*.jpg;*.jpeg", "WebP image|*.webp",
        "Bitmap image|*.bmp", "GIF image|*.gif", "TIFF image|*.tif;*.tiff"
    };
    internal const string OpenFilter = "Images and Sindri projects|*.sindri;*.psd;*.psb;*.png;*.jpg;*.jpeg;*.webp;*.bmp;*.gif;*.tif;*.tiff;*.ico|All files|*.*";
    internal static string SaveFilter { get { return string.Join("|", filters); } }
    internal static string SingleFilter(int format) { return filters[format - 1]; }
    internal static bool CanWrite(string path) { return Format(path) != 0; }
    internal static int FilterIndex(string path) { return Math.Max(1, Format(path)); }

    private static int Format(string path)
    {
        switch ((Path.GetExtension(path) ?? "").ToLowerInvariant())
        {
            case ".png": return 1;
            case ".jpg": case ".jpeg": return 2;
            case ".webp": return 3;
            case ".bmp": return 4;
            case ".gif": return 5;
            case ".tif": case ".tiff": return 6;
            default: return 0;
        }
    }

    internal static void RequireFormat(string path, int format)
    {
        if (Format(path) != format) throw new ArgumentException("Choose a filename with the selected image format's extension.");
    }

    internal static Bitmap Open(string path)
    {
        if (PsdFile.Opens(path)) return PsdFile.OpenFlat(path);
        if (Format(path) != 3)
        {
            using (var stream = File.OpenRead(path)) return Decode(stream);
        }
        string temporaryPng = TemporaryPng();
        try
        {
            RunWebP("dwebp", "-quiet -o " + Quote(temporaryPng) + " -- " + Quote(path));
            using (var stream = File.OpenRead(temporaryPng)) return Decode(stream);
        }
        finally { File.Delete(temporaryPng); }
    }

    internal static Bitmap Decode(Stream stream)
    {
        using (Image image = Image.FromStream(stream, true, true))
        {
            Bitmap bitmap = Resize(image, image.Width, image.Height);
            RotateFlipType turn = CameraRotation(image);
            if (turn != RotateFlipType.RotateNoneFlipNone) bitmap.RotateFlip(turn);
            return bitmap;
        }
    }

    // Cameras store the picture as the sensor saw it and note which way is up.
    private static RotateFlipType CameraRotation(Image image)
    {
        const int orientation = 0x112;
        if (Array.IndexOf(image.PropertyIdList, orientation) < 0) return RotateFlipType.RotateNoneFlipNone;
        byte[] value = image.GetPropertyItem(orientation).Value;
        switch (value == null || value.Length < 2 ? 1 : BitConverter.ToUInt16(value, 0))
        {
            case 2: return RotateFlipType.RotateNoneFlipX;
            case 3: return RotateFlipType.Rotate180FlipNone;
            case 4: return RotateFlipType.Rotate180FlipX;
            case 5: return RotateFlipType.Rotate90FlipX;
            case 6: return RotateFlipType.Rotate90FlipNone;
            case 7: return RotateFlipType.Rotate270FlipX;
            case 8: return RotateFlipType.Rotate270FlipNone;
            default: return RotateFlipType.RotateNoneFlipNone;
        }
    }

    // Sindri opens one frame, so saving over an animation or a multi-page file would lose the rest.
    internal static bool HasSeveralFrames(string path)
    {
        int format = Format(path);
        if (format != 5 && format != 6 || !File.Exists(path)) return false;
        using (var stream = File.OpenRead(path))
        using (Image image = Image.FromStream(stream, false, false))
            return Array.Exists(image.FrameDimensionsList, id => image.GetFrameCount(new FrameDimension(id)) > 1);
    }

    internal static Bitmap FromClipboard(IDataObject data)
    {
        if (data == null) return null;
        foreach (string format in new[] { "PNG", "image/png", "image/jpeg" })
        {
            Bitmap decoded = ReadEncodedImage(data, format);
            if (decoded != null) return decoded;
        }
        var image = data.GetData(DataFormats.Bitmap, true) as Image;
        if (image == null) return null;
        return Resize(image, image.Width, image.Height);
    }

    [DllImport("ole32.dll")]
    private static extern void ReleaseStgMedium(ref System.Runtime.InteropServices.ComTypes.STGMEDIUM medium);

    internal static Bitmap ReadVirtualPicture(IDataObject data)
    {
        // Browsers can expose a virtual file as an indexed OLE stream instead of a disk path.
        var source = data as System.Runtime.InteropServices.ComTypes.IDataObject;
        if (source != null && data.GetDataPresent("FileContents", false))
        {
            var format = new System.Runtime.InteropServices.ComTypes.FORMATETC {
                cfFormat = unchecked((short)DataFormats.GetFormat("FileContents").Id),
                dwAspect = System.Runtime.InteropServices.ComTypes.DVASPECT.DVASPECT_CONTENT,
                tymed = System.Runtime.InteropServices.ComTypes.TYMED.TYMED_ISTREAM, lindex = 0
            };
            System.Runtime.InteropServices.ComTypes.STGMEDIUM medium;
            try
            {
                source.GetData(ref format, out medium);
                try
                {
                    if (medium.tymed == format.tymed && medium.unionmember != IntPtr.Zero)
                    {
                        var input = (System.Runtime.InteropServices.ComTypes.IStream)Marshal.GetObjectForIUnknown(medium.unionmember);
                        IntPtr count = Marshal.AllocHGlobal(sizeof(int));
                        try
                        {
                            using (var buffer = new MemoryStream())
                            {
                                var bytes = new byte[65536];
                                while (true)
                                {
                                    input.Read(bytes, bytes.Length, count);
                                    int n = Marshal.ReadInt32(count);
                                    if (n == 0) break;
                                    if (buffer.Length + n > 256L * 1024 * 1024)
                                        throw new InvalidDataException("Save this large picture to disk and drop the file instead.");
                                    buffer.Write(bytes, 0, n);
                                }
                                buffer.Position = 0;
                                return Decode(buffer);
                            }
                        }
                        finally { Marshal.FreeHGlobal(count); }
                    }
                }
                finally { ReleaseStgMedium(ref medium); }
            }
            catch (COMException) { }
            catch (NotSupportedException) { }
        }
        return ReadEncodedImage(data, "FileContents");
    }

    private static Bitmap ReadEncodedImage(IDataObject data, string format)
    {
        if (!data.GetDataPresent(format, false)) return null;
        try
        {
            object png = data.GetData(format, false);
            var stream = png as Stream;
            if (stream != null)
            {
                if (stream.CanSeek) stream.Position = 0;
                return Decode(stream);
            }
            var bytes = png as byte[];
            if (bytes != null)
                using (var buffer = new MemoryStream(bytes, false)) return Decode(buffer);
        }
        catch (ArgumentException) { }
        catch (ExternalException) { }
        return null;
    }

    internal static Bitmap Resize(Image image, int width, int height)
    {
        var bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        try
        {
            if (image.HorizontalResolution > 0 && image.VerticalResolution > 0)
                bitmap.SetResolution(image.HorizontalResolution, image.VerticalResolution);
            using (Graphics graphics = Graphics.FromImage(bitmap))
            {
                graphics.CompositingMode = CompositingMode.SourceCopy;
                if (width == image.Width && height == image.Height) graphics.DrawImageUnscaled(image, 0, 0);
                else
                {
                    graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    using (var attributes = new ImageAttributes())
                    {
                        attributes.SetWrapMode(WrapMode.TileFlipXY);
                        graphics.DrawImage(image, new Rectangle(0, 0, width, height), 0, 0, image.Width, image.Height, GraphicsUnit.Pixel, attributes);
                    }
                }
            }
            return bitmap;
        }
        catch { bitmap.Dispose(); throw; }
    }

    internal static void Save(Bitmap image, string path, int quality, bool losslessWebP)
    {
        int format = Format(path);
        if (format == 0) throw new ArgumentException("Choose a PNG, JPEG, WebP, BMP, GIF, TIFF, PSD, or Sindri project filename.");
        WriteAtomically(path, temporary =>
        {
            switch (format)
            {
                case 1: image.Save(temporary, ImageFormat.Png); break;
                case 2: WriteOpaque(image, temporary, ImageFormat.Jpeg, quality); break;
                case 3: WriteWebP(image, temporary, quality, losslessWebP); break;
                case 4: WriteOpaque(image, temporary, ImageFormat.Bmp, 100); break;
                case 5: WriteGif(image, temporary); break;
                case 6: image.Save(temporary, ImageFormat.Tiff); break;
            }
        });
    }

    internal static void WriteAtomically(string path, Action<string> write)
    {
        string temporary = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path)), ".sindri-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            write(temporary);
            if (File.Exists(path)) File.Replace(temporary, path, null);
            else File.Move(temporary, path);
        }
        finally { File.Delete(temporary); }
    }

    private static void WriteOpaque(Bitmap source, string path, ImageFormat format, int quality)
    {
        using (var matte = new Bitmap(source.Width, source.Height, PixelFormat.Format24bppRgb))
        {
            matte.SetResolution(source.HorizontalResolution, source.VerticalResolution);
            using (Graphics graphics = Graphics.FromImage(matte))
            {
                graphics.Clear(Color.White);
                graphics.DrawImageUnscaled(source, 0, 0);
            }
            if (format == ImageFormat.Bmp) { matte.Save(path, format); return; }
            ImageCodecInfo codec = Array.Find(ImageCodecInfo.GetImageEncoders(), c => c.FormatID == ImageFormat.Jpeg.Guid);
            using (var parameters = new EncoderParameters(1))
            {
                parameters.Param[0] = new EncoderParameter(Encoder.Quality, (long)quality);
                matte.Save(path, codec, parameters);
            }
        }
    }

    private static void WriteGif(Bitmap image, string path)
    {
        using (var indexed = new Bitmap(image.Width, image.Height, PixelFormat.Format8bppIndexed))
        {
            var colors = new GifColors(image);
            ColorPalette palette = indexed.Palette;
            palette.Entries[0] = Color.Transparent;
            for (int i = 1; i < 256; i++)
                palette.Entries[i] = i <= colors.Count ? Color.FromArgb(colors.Red[i - 1], colors.Green[i - 1], colors.Blue[i - 1]) : Color.Black;
            indexed.Palette = palette;
            BitmapData target = indexed.LockBits(new Rectangle(Point.Empty, image.Size), ImageLockMode.WriteOnly, PixelFormat.Format8bppIndexed);
            try
            {
                for (int y = 0; y < image.Height; y++)
                    Marshal.Copy(colors.MapRow(SelectionPixels.Read(image, new Rectangle(0, y, image.Width, 1)), y), 0,
                        IntPtr.Add(target.Scan0, y * target.Stride), image.Width);
            }
            finally { indexed.UnlockBits(target); }
            indexed.Save(path, ImageFormat.Gif);
        }
    }

    private static void WriteWebP(Bitmap image, string path, int quality, bool lossless)
    {
        string temporaryPng = TemporaryPng();
        try
        {
            image.Save(temporaryPng, ImageFormat.Png);
            string options = lossless ? "-lossless" : "-q " + quality;
            RunWebP("cwebp", "-quiet -mt " + options + " -o " + Quote(path) + " -- " + Quote(temporaryPng));
        }
        finally { File.Delete(temporaryPng); }
    }

    private static string TemporaryPng() { return Path.Combine(Path.GetTempPath(), "sindri-" + Guid.NewGuid().ToString("N") + ".png"); }
    private static string Quote(string path) { return "\"" + Path.GetFullPath(path) + "\""; }

    private static void RunWebP(string utility, string arguments)
    {
        string name = utility + ".exe";
        string root = Environment.CurrentDirectory;
        string tool = Path.Combine(root, ".sindri-checkout", "webp", name);
        if (!File.Exists(tool)) tool = Path.Combine(root, "webp", name);
        if (!File.Exists(tool)) throw new IOException("The bundled WebP tools are missing. Reopen Sindri through its launcher.");
        using (var process = Process.Start(new ProcessStartInfo(tool, arguments)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true
        }))
        {
            string diagnostics = process.StandardError.ReadToEnd().Trim();
            process.WaitForExit();
            if (process.ExitCode != 0)
                throw new IOException("WebP conversion failed." + (diagnostics.Length == 0 ? "" : Environment.NewLine + diagnostics));
        }
    }
}


internal sealed partial class SindriWindow
{
    private ToolStrip toolRail, layerActions;
    private Control toolOptions;
    private const int ToolSettingRowWidth = 156, ToolSettingNumberWidth = 56, ToolSettingArrowWidth = 20;
    private FlowLayoutPanel toolOptionList;
    private Label toolOptionTitle, toolOptionHint;
    private readonly System.Collections.Generic.List<Action<CanvasTool>> refreshToolOptions =
        new System.Collections.Generic.List<Action<CanvasTool>>();
    private Panel startPage;
    private Label layerNameLabel, layerDetailLabel;
    private Control adjustmentActions, propertiesActions, layerAppearance;
    private StoneComboBox layerBlend;
    private StoneNumericUpDown layerOpacity;
    private bool syncingChrome;

    private Control CreateToolRail()
    {
        var rail = new BufferedPanel { Dock = DockStyle.Left, Width = 96, BackColor = EditorTheme.Edge, AutoScroll = true,
            Padding = new Padding(0, 0, 1, 0) };
        toolRail = EditorTheme.Bar(DockStyle.Top);
        toolRail.AutoSize = false;
        rail.Layout += delegate
        {
            int width = EditorUiLayout.Pixels(rail, 96);
            if (rail.ClientSize.Height < toolRail.Height) width += SystemInformation.VerticalScrollBarWidth;
            if (rail.Width != width) rail.Width = width;
        };
        toolRail.LayoutStyle = ToolStripLayoutStyle.Table;
        toolRail.Padding = new Padding(5, 6, 5, 5);
        var layout = (TableLayoutSettings)toolRail.LayoutSettings;
        layout.ColumnCount = 2;
        layout.GrowStyle = TableLayoutPanelGrowStyle.AddRows;
        foreach (CanvasTool tool in new[] {
            CanvasTool.Move, CanvasTool.Rectangle, CanvasTool.Ellipse, CanvasTool.Lasso, CanvasTool.PolygonLasso, CanvasTool.Wand,
            CanvasTool.MagneticLasso, CanvasTool.Slice,
            CanvasTool.Brush, CanvasTool.Pencil, CanvasTool.Eraser, CanvasTool.Eyedropper, CanvasTool.Bucket, CanvasTool.Gradient,
            CanvasTool.Line, CanvasTool.RectangleShape, CanvasTool.EllipseShape, CanvasTool.Polygon,
            CanvasTool.CloneStamp, CanvasTool.SpotHealingBrush, CanvasTool.Text, CanvasTool.HealingBrush,
            CanvasTool.Smudge, CanvasTool.Dodge, CanvasTool.Burn, CanvasTool.Crop })
        {
            string name = (string)selectionTools.Items[(int)tool];
            ToolShortcut shortcut = ShortcutFor(tool);
            var button = new ToolArtworkButton(name, EditorGlyph.Create(tool)) {
                ToolTipText = shortcut == null ? name : shortcut.Tooltip(name),
                DisplayStyle = ToolStripItemDisplayStyle.Image, ImageScaling = ToolStripItemImageScaling.None,
                Tag = tool, AutoSize = false, Size = new Size(41, 38), Margin = new Padding(0, 0, 1, 1)
            };
            button.Click += delegate(object sender, EventArgs e)
            {
                if (bulkRunning) return;
                selectionTools.SelectedIndex = (int)(CanvasTool)((ToolStripButton)sender).Tag;
                preview.Focus();
            };
            toolRail.Items.Add(button);
        }

        toolRail.Height = ((toolRail.Items.Count + layout.ColumnCount - 1) / layout.ColumnCount) * 39 + toolRail.Padding.Vertical + 5;
        EditorTheme.ApplySurface(rail, EditorTheme.Edge);
        rail.Controls.Add(toolRail);
        return rail;
    }

    private Control CreateToolOptions()
    {
        var panel = new Panel { Dock = DockStyle.Left, Width = ToolSettingRowWidth + 32, BackColor = EditorTheme.Edge, Padding = new Padding(0, 0, 1, 0),
            AccessibleName = "Active tool options" };
        toolOptions = panel;
        toolOptionList = new BufferedFlowPanel { Dock = DockStyle.Fill, BackColor = EditorTheme.Surface,
            ForeColor = EditorTheme.Ink, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true,
            Padding = new Padding(7, 7, 4, 7) };
        EditorTheme.ApplySurface(panel, EditorTheme.Edge);
        EditorTheme.ApplySurface(toolOptionList, EditorTheme.Surface);
        panel.Controls.Add(toolOptionList);
        toolOptionTitle = CreateToolHeading(String.Empty, true);
        toolOptionList.Controls.Add(toolOptionTitle);

        AddToolChoice("Selection mode", new[] { "New", "Add", "Subtract", "Intersect" }, null,
            () => (int)selectionMode, value =>
            {
                selectionMode = (SelectionMode)value;
                UpdateSelectionCursor(ModifierKeys);
            }, IsSelectionTool);

        AddPaintToolOptions();
        AddToolChoice("Mode", new[] { "Brush", "Pencil", "Block" }, null, () => (int)eraserMode, value =>
        {
            eraserMode = (EraserMode)value;
            RefreshToolOptions(Image != null);
            UpdateCanvasStatus();
        }, tool => tool == CanvasTool.Eraser);
        sharedSizeField = AddNumberOption("Size (px)", 1, 500, () => brushSize, value => brushSize = value,
            tool => StrokeToolSelected && !IsPaintTool || IsShapeTool(tool));
        AddNumberOption("Hardness (%)", 0, 100, () => brushHardness, value => brushHardness = value,
            tool => tool == CanvasTool.Eraser && eraserMode == EraserMode.Brush || RetouchStrokeSelected);
        AddGradientOptions();
        AddNumberOption("Opacity (%)", 1, 100, () => drawingOpacity, value => drawingOpacity = value,
            tool => tool == CanvasTool.Eraser || IsShapeTool(tool) || tool == CanvasTool.Gradient || tool == CanvasTool.Bucket);
        AddNumberOption("Strength (%)", 0, 100, () => retouchStrength, value => retouchStrength = value,
            tool => RetouchStrokeSelected);
        string[] sampleSizes = Array.ConvertAll(ColorSampleSizes, size => size == 1 ? "Point Sample" :
            string.Format("{0} by {0} Average", size));
        AddToolChoice("Sample size", sampleSizes, null, () => wandSampleSizeIndex,
            value => wandSampleSizeIndex = value, tool => tool == CanvasTool.Wand);
        AddToolChoice("Sample size", sampleSizes, null, () => eyedropperSampleSizeIndex,
            value => eyedropperSampleSizeIndex = value, tool => tool == CanvasTool.Eyedropper);
        AddToolChoice("Layer", new[] { "Current Layer", "All Layers" }, null,
            () => eyedropperAllLayers ? 1 : 0, value => eyedropperAllLayers = value == 1,
            tool => tool == CanvasTool.Eyedropper);
        AddNumberOption("Tolerance", 0, 255, () => wandTolerance, value => wandTolerance = value, tool => tool == CanvasTool.Wand);
        AddToggleOption("Contiguous", () => wandContiguous, value => wandContiguous = value, tool => tool == CanvasTool.Wand);
        AddNumberOption("Tolerance", 0, 255, () => fillTolerance, value => fillTolerance = value, tool => tool == CanvasTool.Bucket);
        AddToggleOption("Fill shape", () => fillShapes, value => fillShapes = value,
            tool => IsShapeTool(tool) && tool != CanvasTool.Line);


        AddToolChoice("Ratio", CropRatioNames, null, () => cropRatio,
            value => ChangeCropRatio(() => cropRatio = value), tool => tool == CanvasTool.Crop);
        AddNumberOption("Ratio width", 1, 9999, () => customCropRatio.Width, value => ChangeCropRatio(() => customCropRatio.Width = value),
            tool => tool == CanvasTool.Crop && cropRatio == CropRatios.Length - 1);
        AddNumberOption("Ratio height", 1, 9999, () => customCropRatio.Height, value => ChangeCropRatio(() => customCropRatio.Height = value),
            tool => tool == CanvasTool.Crop && cropRatio == CropRatios.Length - 1);
        AddToolAction("Swap width and height", () => ChangeCropRatio(() => cropTurned = !cropTurned),
            tool => tool == CanvasTool.Crop && cropRatio != 0);
        AddToolAction("Apply crop", ApplyCrop, tool => tool == CanvasTool.Crop);
        AddToolAction("Reset", ResetCrop, tool => tool == CanvasTool.Crop);
        AddToolAction("Finish polygon", FinishPolygon, tool => tool == CanvasTool.PolygonLasso);
        AddToolAction("Finish selection", FinishPolygon, tool => tool == CanvasTool.MagneticLasso);
        AddSliceModeToggle();
        AddToolChoice("Style", new[] { "Normal", "Fixed Ratio", "Fixed Size" }, null,
            () => (int)sliceStyle, value => { sliceStyle = (SliceStyle)value; RefreshEditorChrome(); },
            tool => tool == CanvasTool.Slice);
        AddToggleOption("Highlight", () => highlightSlices,
            value => { highlightSlices = value; RefreshSlices(); }, tool => tool == CanvasTool.Slice);
        AddToggleOption("Snap to slices", () => snapSlices, value => snapSlices = value, tool => tool == CanvasTool.Slice);
        AddNumberOption("Width", 1, 32767, () => sliceRatio.Width, value => sliceRatio.Width = value,
            tool => tool == CanvasTool.Slice && sliceStyle == SliceStyle.FixedRatio);
        AddNumberOption("Height", 1, 32767, () => sliceRatio.Height, value => sliceRatio.Height = value,
            tool => tool == CanvasTool.Slice && sliceStyle == SliceStyle.FixedRatio);
        AddNumberOption("Width (px)", 1, 32767, () => sliceSize.Width, value => sliceSize.Width = value,
            tool => tool == CanvasTool.Slice && sliceStyle == SliceStyle.FixedSize);
        AddNumberOption("Height (px)", 1, 32767, () => sliceSize.Height, value => sliceSize.Height = value,
            tool => tool == CanvasTool.Slice && sliceStyle == SliceStyle.FixedSize);
        AddToolAction("Swap width and height", () =>
        {
            if (sliceStyle == SliceStyle.FixedRatio) sliceRatio = new Size(sliceRatio.Height, sliceRatio.Width);
            else sliceSize = new Size(sliceSize.Height, sliceSize.Width);
            RefreshEditorChrome();
        }, tool => tool == CanvasTool.Slice && sliceStyle != SliceStyle.Normal);
        AddSliceGuideOption(true);
        AddSliceGuideOption(false);
        AddToolAction("Clear guides", ClearSliceGuides, tool => tool == CanvasTool.Slice,
            () => currentDocument != null && (currentDocument.VerticalGuides.Count > 0 || currentDocument.HorizontalGuides.Count > 0));
        AddToolAction("Slices From Guides", CreateSlicesFromGuides, tool => tool == CanvasTool.Slice,
            () => currentDocument != null && (currentDocument.VerticalGuides.Count > 0 || currentDocument.HorizontalGuides.Count > 0));
        AddToolAction("Delete slice", DeleteSlice, tool => tool == CanvasTool.Slice,
            () => selectSlices && currentDocument != null && currentDocument.SelectedSlice >= 0);
        AddToolAction("Export slices", ExportSlices, tool => tool == CanvasTool.Slice, () => currentDocument != null && currentDocument.Slices.Count > 0);
        AddToolAction("Finish polygon", FinishDrawingPolygon, tool => tool == CanvasTool.Polygon);
        AddToolAction("Select all", SelectAllPixels, IsSelectionTool);
        AddToolAction("Deselect", () => ChangeSelection(null, "Deselect"), IsSelectionTool, () => selection != null);
        AddToolAction("Invert", InvertSelection, IsSelectionTool);
        AddSelectionRadiusOption("Expand", SelectionChange.Expand, () => expandRadius, value => expandRadius = value);
        AddSelectionRadiusOption("Contract", SelectionChange.Contract, () => contractRadius, value => contractRadius = value);
        AddSelectionRadiusOption("Feather", SelectionChange.Feather, () => featherRadius, value => featherRadius = value);
        CreateTextOptions();
        AddToolAction("Delete text", DeleteExistingText, tool => tool == CanvasTool.Text, () => selectedText != null && activeLayer != null && !activeLayer.IsLocked);
        AddToolAction("Resample", ClearRetouchSource, tool => tool == CanvasTool.CloneStamp || tool == CanvasTool.HealingBrush);

        toolOptionHint = new Label { AutoSize = true, MaximumSize = new Size(ToolSettingRowWidth, 0), Margin = new Padding(0, 7, 0, 0),
            ForeColor = EditorTheme.Muted };
        toolOptionList.Controls.Add(toolOptionHint);
        EditorTheme.StyleContainers(toolOptionList);
        return panel;
    }

    private void AddSelectionRadiusOption(string caption, SelectionChange change, Func<int> read, Action<int> write)
    {
        AddToolAction(caption, () => ApplySelectionRadius(change, read()), IsSelectionTool, () => selection != null);
        AddNumberOption("Radius", 1, 200, read, write, IsSelectionTool);
    }

    private void SetSliceMode(bool select)
    {
        CancelSelectionGesture();
        selectSlices = select;
        RefreshSlices();
        RefreshToolOptions(Image != null);
        preview.Focus();
    }

    private void AddSliceModeToggle()
    {
        var row = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0, 0, 0, 4),
            AccessibleName = "Slice interaction mode" };
        var selectButton = EditorAction("Select", () => SetSliceMode(true));
        var sliceButton = EditorAction("Slice", () => SetSliceMode(false));
        foreach (Button button in new[] { selectButton, sliceButton })
        {
            button.AutoSize = false;
            button.Size = new Size(ToolSettingRowWidth / 2 - 1, 26);
            button.Margin = new Padding(0, 0, 1, 0);
            row.Controls.Add(button);
        }
        toolOptionList.Controls.Add(row);
        refreshToolOptions.Add(tool =>
        {
            row.Visible = tool == CanvasTool.Slice;
            if (!row.Visible) return;
            EditorTheme.ApplySurface(selectButton, selectSlices ? EditorTheme.Selected : EditorTheme.Input);
            EditorTheme.ApplySurface(sliceButton, selectSlices ? EditorTheme.Input : EditorTheme.Selected);
            selectButton.FlatAppearance.BorderColor = selectSlices ? EditorTheme.Accent : EditorTheme.Hover;
            sliceButton.FlatAppearance.BorderColor = selectSlices ? EditorTheme.Hover : EditorTheme.Accent;
        });
    }

    private void AddSliceGuideOption(bool vertical)
    {
        AddToolAction(vertical ? "Add vertical guide" : "Add horizontal guide",
            () => BeginSliceGuidePlacement(vertical), tool => tool == CanvasTool.Slice,
            () => currentDocument != null && (vertical ? canvasSize.Width : canvasSize.Height) > 1);
    }

    private Control CreateToolDisclosure(string caption, Control content)
    {
        var row = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.TopDown, WrapContents = false, Margin = new Padding(0, 0, 0, 4),
            AccessibleName = caption };
        var header = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = Padding.Empty };
        bool expanded = false;
        Button arrow = null;
        Action setExpanded = () =>
        {
            expanded = !expanded;
            content.Visible = expanded;
            arrow.Text = expanded ? "▾" : "▸";
            arrow.AccessibleName = (expanded ? "Collapse " : "Expand ") + caption;
        };
        var command = EditorAction(caption, setExpanded);
        command.AutoSize = false;
        command.Size = new Size(ToolSettingRowWidth - ToolSettingArrowWidth - 1, 26);
        command.Margin = Padding.Empty;
        command.Padding = Padding.Empty;
        arrow = EditorAction("▸", setExpanded);
        arrow.AutoSize = false;
        arrow.Size = new Size(ToolSettingArrowWidth, 26);
        arrow.Margin = new Padding(1, 0, 0, 0);
        arrow.Padding = Padding.Empty;
        arrow.AccessibleName = "Expand " + caption;
        header.Controls.Add(command);
        header.Controls.Add(arrow);
        content.Visible = false;
        content.Margin = new Padding(0, 4, 0, 0);
        row.Controls.Add(header);
        row.Controls.Add(content);
        return row;
    }

    private static bool IsSelectionTool(CanvasTool tool) { return tool < CanvasTool.Move || tool == CanvasTool.MagneticLasso; }
    private static bool IsShapeTool(CanvasTool tool) { return tool >= CanvasTool.Line && tool <= CanvasTool.Polygon; }

    private Control brushSettingsPanel;
    private readonly System.Collections.Generic.List<Action> syncBrushPanel = new System.Collections.Generic.List<Action>();
    private bool syncingBrushPanel;

    private void AddPaintToolOptions()
    {
        Func<CanvasTool, bool> paint = tool => tool == CanvasTool.Pencil || tool == CanvasTool.Brush;
        Func<CanvasTool, bool> brush = tool => tool == CanvasTool.Brush;
        Func<CanvasTool, bool> pencil = tool => tool == CanvasTool.Pencil;

        AddToolChoice("Brush Preset", new[] { "Custom", "Hard Round", "Soft Round", "Flat Tip" },
            new[] { "Custom", "Pixel", "Hard Round", "Large Round" }, () => ActivePaintSettings.Preset, preset =>
            {
                ActivePaintSettings.ApplyPreset(preset, ActiveTool == CanvasTool.Pencil);
                SyncBrushPanel();
                RefreshToolOptions(Image != null);
                UpdateCanvasStatus();
            }, paint);
        paintSizeField = AddNumberOption("Size", 1, 500, () => ActivePaintSettings.Size, value => ActivePaintSettings.Size = value, paint);
        AddNumberOption("Hardness", 0, 100, () => brushSettings.Hardness, value => brushSettings.Hardness = value, brush);
        AddToolChoice("Mode", LayerBlendNames, null, () => (int)ActivePaintSettings.Mode,
            value => ActivePaintSettings.Mode = (LayerBlend)value, paint);
        AddNumberOption("Opacity", 0, 100, () => ActivePaintSettings.Opacity, value => ActivePaintSettings.Opacity = value, paint);
        AddNumberOption("Flow", 0, 100, () => brushSettings.Flow, value => brushSettings.Flow = value, brush);
        AddNumberOption("Smoothing", 0, 100, () => ActivePaintSettings.Smoothing, value => ActivePaintSettings.Smoothing = value, paint);
        AddNumberOption("Angle", -180, 180, () => brushSettings.Angle, value => brushSettings.Angle = value, brush);
        AddToggleOption("Airbrush", () => brushSettings.Airbrush, value => brushSettings.Airbrush = value, brush);
        AddToggleOption("Auto Erase", () => pencilSettings.AutoErase, value => pencilSettings.AutoErase = value, pencil);
        AddToggleOption("Pen Pressure", () => ActivePaintSettings.PenPressure, value => ActivePaintSettings.PenPressure = value, paint);
        AddToolChoice("Symmetry", new[] { "Off", "Vertical", "Horizontal", "Dual Axis" }, null,
            () => ActivePaintSettings.Symmetry, value => ActivePaintSettings.Symmetry = value, paint);
        brushSettingsPanel = CreateBrushSettings();
        var advanced = CreateToolDisclosure("Brush Settings", brushSettingsPanel);
        toolOptionList.Controls.Add(advanced);
        refreshToolOptions.Add(tool => advanced.Visible = brush(tool));
    }

    private void AddToolChoice(string caption, string[] items, string[] pencilItems, Func<int> read, Action<int> write,
        Func<CanvasTool, bool> applies)
    {
        var choice = CreateToolChoiceList(caption);
        var row = ToolChoiceGroup(caption, choice);
        toolOptionList.Controls.Add(row);
        bool syncingChoice = false;
        choice.SelectedIndexChanged += delegate
        {
            if (!syncingChoice && choice.SelectedIndex >= 0) write(choice.SelectedIndex);
        };
        string[] lastItems = null;
        refreshToolOptions.Add(tool =>
        {
            row.Visible = applies(tool);
            if (!applies(tool)) return;
            string[] names = tool == CanvasTool.Pencil && pencilItems != null ? pencilItems : items;
            syncingChoice = true;
            try
            {
                if (lastItems != names)
                {
                    choice.Items.Clear();
                    choice.Items.AddRange(names);
                    lastItems = names;
                    FitToolChoiceList(choice);
                }
                choice.SelectedIndex = read();
            }
            finally { syncingChoice = false; }
        });
    }

    private static Control ToolChoiceGroup(string caption, ListBox choice)
    {
        var group = new BufferedFlowPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.TopDown, WrapContents = false, Margin = new Padding(0, 0, 0, 6) };
        group.Controls.Add(CreateToolHeading(caption, false));
        group.Controls.Add(FrameToolChoices(choice));
        return group;
    }

    private static Control FrameToolChoices(ListBox choice)
    {
        const int inset = 6;
        var frame = new BufferedFlowPanel {
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false,
            Margin = Padding.Empty, Padding = new Padding(inset), BackColor = EditorTheme.Input
        };
        choice.Width = ToolSettingRowWidth - 2 * inset;
        frame.Controls.Add(choice);
        frame.Paint += delegate(object sender, PaintEventArgs e) {
            SlateFrame.Draw(frame, e.Graphics, frame.ClientRectangle, false, EditorTheme.Input, null);
        };
        return frame;
    }

    private static Label CreateToolHeading(string caption, bool title)
    {
        Size column = new Size(ToolSettingRowWidth, 0);
        Font baseline = Control.DefaultFont;
        var headingFont = new Font(baseline.FontFamily, baseline.SizeInPoints * (title ? 1.22f : 1.13f), FontStyle.Bold);
        var heading = new Label {
            AutoSize = true, MinimumSize = column, MaximumSize = column,
            TextAlign = ContentAlignment.MiddleCenter, Font = headingFont, Text = caption,
            Margin = title ? new Padding(0, 2, 0, 10) : new Padding(0, 0, 0, 3)
        };
        heading.Disposed += delegate { headingFont.Dispose(); };
        return heading;
    }

    private static ListBox CreateToolChoiceList(string caption)
    {
        var list = new StoneListBox { Width = ToolSettingRowWidth, AccessibleName = caption,
            IntegralHeight = false, Margin = Padding.Empty, InheritSurface = true };
        EditorTheme.StyleList(list);
        list.FontChanged += delegate { FitToolChoiceList(list); };
        return list;
    }

    private static void FitToolChoiceList(ListBox list)
    {
        list.ItemHeight = list.Font.Height + EditorUiLayout.Pixels(list, 2);
        var choices = list as StoneListBox;
        list.Height = (choices == null ? Math.Max(1, list.Items.Count) : choices.VisibleRows) * list.ItemHeight;
    }

    private Control CreateBrushSettings()
    {
        var rows = new TableLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1, Margin = Padding.Empty, Visible = false, AccessibleName = "Advanced Brush Settings" };
        rows.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        var tip = CreateToolChoiceList("Brush Tip Shape");
        tip.Items.AddRange(new[] { "Round", "Square" });
        FitToolChoiceList(tip);
        tip.SelectedIndexChanged += delegate
        {
            if (!syncingBrushPanel && tip.SelectedIndex >= 0) brushSettings.TipShape = tip.SelectedIndex;
        };
        rows.Controls.Add(ToolChoiceGroup("Brush Tip Shape", tip), 0, rows.RowCount++);
        syncBrushPanel.Add(() => tip.SelectedIndex = brushSettings.TipShape);
        AddBrushNumber(rows, "Roundness", 1, 100, () => brushSettings.Roundness, v => brushSettings.Roundness = v);
        AddBrushNumber(rows, "Spacing", 1, 200, () => brushSettings.Spacing, v => brushSettings.Spacing = v);
        AddBrushNumber(rows, "Shape Dynamics", 0, 100, () => brushSettings.ShapeDynamics, v => brushSettings.ShapeDynamics = v);
        AddBrushNumber(rows, "Scattering", 0, 100, () => brushSettings.Scattering, v => brushSettings.Scattering = v);
        AddBrushNumber(rows, "Texture", 0, 100, () => brushSettings.Texture, v => brushSettings.Texture = v);
        AddBrushNumber(rows, "Dual Brush", 0, 100, () => brushSettings.DualBrush, v => brushSettings.DualBrush = v);
        AddBrushNumber(rows, "Color Dynamics", 0, 100, () => brushSettings.ColorDynamics, v => brushSettings.ColorDynamics = v);
        AddBrushNumber(rows, "Transfer", 0, 100, () => brushSettings.Transfer, v => brushSettings.Transfer = v);
        AddBrushNumber(rows, "Noise", 0, 100, () => brushSettings.Noise, v => brushSettings.Noise = v);
        AddBrushToggle(rows, "Wet Edges", () => brushSettings.WetEdges, value => brushSettings.WetEdges = value);
        AddBrushToggle(rows, "Build-up", () => brushSettings.BuildUp, value => brushSettings.BuildUp = value);
        AddBrushToggle(rows, "Protect Texture", () => brushSettings.ProtectTexture, value => brushSettings.ProtectTexture = value);
        SyncBrushPanel();
        return rows;
    }

    private static TableLayoutPanel CreateToolSettingRow(string caption, Control field)
    {
        var row = new TableLayoutPanel { ColumnCount = 2, RowCount = 1, AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink, Margin = new Padding(0, 0, 0, 8) };
        int fieldWidth = field is StoneNumericUpDown ? field.Width : ToolSettingNumberWidth;
        row.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, ToolSettingRowWidth - fieldWidth));
        row.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, fieldWidth));
        row.Controls.Add(new Label { Text = caption, AutoSize = true, Anchor = AnchorStyles.Left,
            Margin = new Padding(0, 0, 4, 0) }, 0, 0);
        field.Anchor = AnchorStyles.Right;
        field.Margin = Padding.Empty;
        row.Controls.Add(field, 1, 0);
        return row;
    }

    private static void AddBrushRow(TableLayoutPanel panel, string caption, Control control)
    {
        int row = panel.RowCount++;
        panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        panel.Controls.Add(CreateToolSettingRow(caption, control), 0, row);
    }

    private void AddBrushNumber(TableLayoutPanel panel, string caption, int min, int max, Func<int> read, Action<int> write)
    {
        var number = new StoneNumericUpDown { Minimum = min, Maximum = max, Width = ToolSettingNumberWidth, AccessibleName = caption,
            BackColor = EditorTheme.Input, ForeColor = EditorTheme.Ink };
        number.ValueChanged += delegate { if (!syncingBrushPanel) write((int)number.Value); };
        AddBrushRow(panel, caption, number);
        syncBrushPanel.Add(() => number.Value = read());
    }

    private void AddBrushToggle(TableLayoutPanel panel, string caption, Func<bool> read, Action<bool> write)
    {
        var check = new StoneCheckBox { AutoSize = true, AccessibleName = caption };
        check.CheckedChanged += delegate { if (!syncingBrushPanel) write(check.Checked); };
        AddBrushRow(panel, caption, check);
        syncBrushPanel.Add(() => check.Checked = read());
    }

    private void SyncBrushPanel()
    {
        syncingBrushPanel = true;
        try { foreach (Action sync in syncBrushPanel) sync(); }
        finally { syncingBrushPanel = false; }
    }

    private StoneNumericUpDown paintSizeField, sharedSizeField;
    private StoneNumericUpDown ActiveSizeField { get { return IsPaintTool ? paintSizeField : sharedSizeField; } }
    private CanvasTool wheelSizeTool;
    private int sizeWheelRemainder;

    private bool ResizeActiveToolWithWheel(int delta)
    {
        CanvasTool tool = ActiveTool;
        if (!StrokeToolSelected && !IsShapeTool(tool)) return false;
        if (bulkRunning || endingWorkspace || preview.IsPanning) return true;
        if (wheelSizeTool != tool)
        {
            wheelSizeTool = tool;
            sizeWheelRemainder = 0;
        }
        sizeWheelRemainder += delta;
        int steps = sizeWheelRemainder / SystemInformation.MouseWheelScrollDelta;
        sizeWheelRemainder %= SystemInformation.MouseWheelScrollDelta;
        var field = ActiveSizeField;
        int size = (int)field.Value;
        int direction = Math.Sign(steps);
        int limit = (int)(direction > 0 ? field.Maximum : field.Minimum);
        for (int remaining = Math.Abs(steps); remaining > 0 && size != limit; remaining--)
        {
            // Keep one-pixel precision for small tips and speed up as the diameter grows.
            int increment = Math.Max(1, size / 10);
            size = direction > 0 ? Math.Min(limit, size + increment) : Math.Max(limit, size - increment);
        }
        field.Value = size;
        return true;
    }

    private StoneNumericUpDown AddNumberOption(string caption, int min, int max, Func<int> read, Action<int> write,
        Func<CanvasTool, bool> applies, Func<bool> enabled = null, Func<int> maximum = null)
    {
        var field = new StoneNumericUpDown { Minimum = min, Maximum = max, Width = ToolSettingNumberWidth, AccessibleName = caption,
            BackColor = EditorTheme.Input, ForeColor = EditorTheme.Ink };
        var row = CreateToolSettingRow(caption, field);
        toolOptionList.Controls.Add(row);
        bool updatingField = false;
        field.ValueChanged += delegate
        {
            if (syncingChrome || updatingField) return;
            write((int)field.Value);
            UpdateCanvasStatus();
        };
        refreshToolOptions.Add(tool =>
        {
            row.Visible = applies(tool);
            if (applies(tool))
            {
                field.Enabled = enabled == null || enabled();
                updatingField = true;
                try
                {
                    if (maximum != null) field.Maximum = maximum();
                    field.Value = read();
                }
                finally { updatingField = false; }
            }
        });
        return field;
    }

    private void AddToggleOption(string caption, Func<bool> read, Action<bool> write, Func<CanvasTool, bool> applies)
    {
        var toggle = new StoneCheckBox { Text = caption, Margin = new Padding(0, 0, 0, 6) };
        toggle.Size = new Size(ToolSettingRowWidth, toggle.PreferredSize.Height);
        toolOptionList.Controls.Add(toggle);
        toggle.CheckedChanged += delegate { if (!syncingChrome) write(toggle.Checked); };
        refreshToolOptions.Add(tool =>
        {
            toggle.Visible = applies(tool);
            if (applies(tool)) toggle.Checked = read();
        });
    }

    private void AddToolAction(string caption, Action action, Func<CanvasTool, bool> applies, Func<bool> enabled = null)
    {
        var button = EditorAction(caption, action);
        button.AutoSize = false;
        button.Size = new Size(ToolSettingRowWidth, 26);
        button.Margin = new Padding(0, 0, 0, 4);
        toolOptionList.Controls.Add(button);
        refreshToolOptions.Add(tool =>
        {
            button.Visible = applies(tool);
            if (applies(tool)) button.Enabled = enabled == null || enabled();
        });
    }

    // Windows Forms moves a row to the end when it is shown for the first time, so the intended order is kept here.
    private Control[] toolOptionOrder;

    private void RefreshToolOptions(bool loaded)
    {
        var tool = ActiveTool;
        if (toolOptionOrder == null)
        {
            toolOptionOrder = new Control[toolOptionList.Controls.Count];
            toolOptionList.Controls.CopyTo(toolOptionOrder, 0);
        }
        if (loaded && tool == CanvasTool.Crop)
        {
            if (cropDocument != currentDocument || cropCanvas != canvasSize || !preview.CropBounds.HasValue)
            {
                cropDocument = currentDocument;
                cropCanvas = canvasSize;
                ResetCrop();
            }
        }
        else if (preview.CropBounds.HasValue)
        {
            cropDocument = null;
            preview.CropBounds = null;
            preview.Invalidate();
        }
        toolOptions.Visible = loaded;
        toolOptions.Enabled = !bulkRunning;
        toolOptionList.SuspendLayout();
        try
        {
            toolOptionTitle.Text = (string)selectionTools.SelectedItem;
            foreach (var refresh in refreshToolOptions) refresh(tool);
            for (int i = 0; i < toolOptionOrder.Length; i++)
                if (toolOptionList.Controls[i] != toolOptionOrder[i]) toolOptionList.Controls.SetChildIndex(toolOptionOrder[i], i);
            string hint = "";
            switch (tool)
            {
                case CanvasTool.MagneticLasso: hint = "Click along an edge to place anchors. Press Enter or click the first anchor to close."; break;
                case CanvasTool.Crop: hint = loaded ? CropHint() : ""; break;
                case CanvasTool.Slice: hint = placingVerticalGuide.HasValue
                    ? (placingVerticalGuide.Value ? "Click to place the vertical guide. Esc cancels." :
                        "Click to place the horizontal guide. Esc cancels.")
                    : selectSlices
                    ? "Drag handles to resize. Drag inside a slice to move it. Shift-drag to select several slices."
                    : "Drag to draw a new slice, including over existing slices."; break;
                case CanvasTool.PolygonLasso:
                case CanvasTool.Polygon: hint = "Click the corners, then finish the polygon."; break;
                case CanvasTool.Text: hint = "Drag a box or click to place text. Height 0 grows with the text. Ctrl+Enter applies."; break;
                case CanvasTool.CloneStamp:
                case CanvasTool.HealingBrush: hint = "Click to sample, then paint. Alt-click to sample again."; break;
                case CanvasTool.SpotHealingBrush: hint = "Click a blemish or brush over a mark to heal it from surrounding pixels."; break;
                case CanvasTool.Gradient: hint = "Click the color bar to add a color. Drag a marker to move it, double-click to change it, right-click to remove it."; break;
                case CanvasTool.Eyedropper: hint = "Click or drag to preview a color. Release to pick it."; break;
            }
            toolOptionHint.Text = hint;
            toolOptionHint.Visible = hint.Length > 0;
        }
        finally { toolOptionList.ResumeLayout(); }
    }
    private void RefreshEditorChrome()
    {
        if (toolRail == null || syncingChrome) return;
        syncingChrome = true;
        try
        {
            bool loaded = Image != null;
            CanvasTool active = ActiveTool;
            foreach (ToolStripButton button in toolRail.Items)
            {
                button.Checked = (CanvasTool)button.Tag == active;
                button.Enabled = loaded && !bulkRunning;
            }
            RefreshToolOptions(loaded);
            startPage.Visible = !loaded;
            preview.Visible = loaded;
            layerNameLabel.Text = activeLayer == null ? "No layer selected" : activeLayer.Name;
            layerDetailLabel.Text = activeLayer != null
                ? string.Format("{0}  |  {1}% opacity{2}", EditName(activeLayer.Blend.ToString()), activeLayer.Opacity,
                    activeLayer.IsLocked ? "  |  Locked" : "")
                : loaded ? string.Format("{0} × {1} px", canvasSize.Width, canvasSize.Height) : "";
            layerAppearance.Enabled = activeLayer != null && !bulkRunning;
            layerBlend.SelectedIndex = activeLayer == null ? -1 : (int)activeLayer.Blend;
            layerOpacity.Value = activeLayer == null ? 100 : activeLayer.Opacity;
            adjustmentActions.Enabled = loaded && !bulkRunning;

            propertiesActions.Enabled = loaded && !bulkRunning;
            layerActions.Enabled = loaded && !bulkRunning;
        }
        finally { syncingChrome = false; }
    }

    private void AddStartActions(Panel workspace)
    {
        startPage = new Panel { Dock = DockStyle.Fill, BackColor = EditorTheme.Canvas, AllowDrop = true };
        startPage.DragEnter += PreviewDragEnter;
        startPage.DragDrop += PreviewDragDrop;
        var startActions = EditorTheme.Actions();
        EditorTheme.ApplySurface(startPage, EditorTheme.Canvas);
        EditorTheme.ApplySurface(startActions, EditorTheme.Canvas);
        startActions.WrapContents = true;
        startActions.AutoScroll = false;
        startActions.AutoSize = true;
        startActions.AutoSizeMode = AutoSizeMode.GrowAndShrink;
        startActions.Controls.Add(EditorAction("Open image", () => OpenImage(false), true));
        startActions.Controls.Add(EditorAction("New image", NewDocument));
        startActions.Controls.Add(EditorAction("Open from clipboard", OpenClipboardImage));
        startActions.AllowDrop = true;
        startActions.DragEnter += PreviewDragEnter;
        startActions.DragDrop += PreviewDragDrop;
        Action center = () => startActions.Location = new Point(
            Math.Max(0, (startPage.ClientSize.Width - startActions.Width) / 2),
            Math.Max(0, (startPage.ClientSize.Height - startActions.Height) / 2));
        startPage.SizeChanged += delegate
        {
            startActions.MaximumSize = new Size(Math.Max(1, startPage.ClientSize.Width), 0);
            center();
        };
        startActions.SizeChanged += delegate { center(); };
        startPage.Controls.Add(startActions);
        workspace.Controls.Add(startPage);
        foreach (Control button in startActions.Controls)
        {
            button.AllowDrop = true;
            button.DragEnter += PreviewDragEnter;
            button.DragDrop += PreviewDragDrop;
        }
        center();
    }

    private Button EditorAction(string caption, Action action, bool primary = false)
    {
        var button = EditorTheme.Button(caption, primary);
        button.Click += delegate { RunFileAction(action); };
        return button;
    }

    private Control CreateInspector()
    {
        var inspector = new Panel { Dock = DockStyle.Right, Width = 278, Padding = new Padding(1, 0, 0, 0), BackColor = EditorTheme.Edge };
        var lower = new EditorTabs { Dock = DockStyle.Fill, SizeMode = TabSizeMode.Fixed, ItemSize = new Size(89, 27) };
        var layersPage = lower.AddPage("Layers");
        var historyPage = lower.AddPage("History");
        EditorTheme.StyleList(historyList);
        historyPage.Controls.Add(historyList);
        layerActions = EditorTheme.Bar(DockStyle.Bottom);
        layerActions.Padding = new Padding(3, 2, 3, 2);
        AddLayerAction("+", "New raster layer", NewLayer);
        AddLayerAction("Group", "Group selected layer", GroupLayer);
        AddLayerAction("Mask", "Add a layer mask, or switch between the mask and the image", AddLayerMask);
        AddLayerAction("↑", "Move layer up", () => ReorderLayer(1));
        AddLayerAction("↓", "Move layer down", () => ReorderLayer(-1));
        AddLayerAction("Delete", "Delete selected layer (Delete key in Layers)", DeleteLayer).Overflow = ToolStripItemOverflow.Never;
        layerTree.ItemHeight = 28;
        layersPage.Controls.Add(layerTree);
        layersPage.Controls.Add(CreateLayerAppearance());
        layersPage.Controls.Add(layerActions);

        var upper = new EditorTabs { Dock = DockStyle.Top, Height = 322, SizeMode = TabSizeMode.Fixed, ItemSize = new Size(89, 27) };
        palettePage = upper.AddPage("Colors");
        palettePage.AutoScroll = true;
        Control colorPalette = CreateColorPalette();
        colorPalette.Dock = DockStyle.Top;
        colorPalette.Height = 274;
        palettePage.Controls.Add(colorPalette);
        EditorTheme.StyleContainers(palettePage);
        var properties = upper.AddPage("Properties");
        var adjustments = upper.AddPage("Adjustments");
        layerNameLabel = new Label { Dock = DockStyle.Top, Height = 36, Padding = new Padding(9, 8, 8, 0), AutoEllipsis = true };
        layerDetailLabel = new Label { Dock = DockStyle.Top, Height = 23, Padding = new Padding(9, 0, 8, 0), ForeColor = EditorTheme.Muted };
        var shortcuts = EditorTheme.Actions();
        shortcuts.Dock = DockStyle.Fill;
        shortcuts.Controls.Add(EditorAction("Layer properties", LayerProperties));
        shortcuts.Controls.Add(EditorAction("Fit", () => preview.SetFit(true)));
        shortcuts.Controls.Add(EditorAction("100%", () => preview.SetFit(false)));
        propertiesActions = shortcuts;
        properties.Controls.Add(shortcuts);
        properties.Controls.Add(layerDetailLabel);
        properties.Controls.Add(layerNameLabel);
        var adjustmentButtons = EditorTheme.Actions();
        adjustmentButtons.Dock = DockStyle.Fill;
        AddAdjustmentButton(adjustmentButtons, "Brightness / contrast", ColorAdjustment.BrightnessContrast);
        AddAdjustmentButton(adjustmentButtons, "Hue / saturation", ColorAdjustment.HueSaturationLightness);
        AddAdjustmentButton(adjustmentButtons, "Levels", ColorAdjustment.Levels);
        AddAdjustmentButton(adjustmentButtons, "Curves", ColorAdjustment.Curves);
        AddAdjustmentButton(adjustmentButtons, "Color balance", ColorAdjustment.ColorBalance);
        AddAdjustmentButton(adjustmentButtons, "Auto color", ColorAdjustment.Automatic);
        adjustmentActions = adjustmentButtons;
        adjustments.Controls.Add(adjustmentButtons);
        EditorTheme.ApplySurface(inspector, EditorTheme.Edge);
        inspector.Controls.Add(lower);
        inspector.Controls.Add(new Panel { Dock = DockStyle.Top, Height = 1, BackColor = EditorTheme.Edge });
        inspector.Controls.Add(upper);
        inspector.SizeChanged += delegate
        {
            int desiredHeight = EditorUiLayout.Pixels(inspector, 322);
            upper.Height = Math.Min(desiredHeight, Math.Max(EditorUiLayout.Pixels(inspector, 90), inspector.ClientSize.Height * 7 / 10));
        };
        return inspector;
    }

    private TabPage palettePage;
    private readonly ToolTip paletteHints = new ToolTip();
    private ColorPatch foregroundPatch, backgroundPatch;
    private ColorWheel paletteWheel;
    private Label paletteTarget;
    private FlowLayoutPanel paletteSaved, paletteRecent;

    private Control CreateColorPalette()
    {
        var panel = new Panel { Dock = DockStyle.Fill, Padding = new Padding(6) };
        var pickerRow = new Panel { Dock = DockStyle.Top, Height = 176 };
        var targets = new Panel { Dock = DockStyle.Right, Width = 75 };
        foregroundPatch = CreateColorTarget(true, new Point(2, 8));
        backgroundPatch = CreateColorTarget(false, new Point(20, 23));
        targets.Controls.Add(foregroundPatch);
        targets.Controls.Add(backgroundPatch);
        paletteTarget = new Label { Location = new Point(2, 61), AutoSize = true };
        targets.Controls.Add(paletteTarget);
        var swap = new ColorSwapButton { Location = new Point(49, 0) };
        swap.Click += delegate { RunFileAction(SwapDrawingColors); };
        paletteHints.SetToolTip(swap, "Swap foreground and background colors (X)");
        targets.Controls.Add(swap);
        var reset = EditorAction("Reset", ResetDrawingColors);
        reset.Location = new Point(0, 81);
        targets.Controls.Add(reset);
        var picker = EditorAction("Picker", () => ChooseDrawingColor(paletteTargetsForeground));
        picker.Location = new Point(0, 113);
        targets.Controls.Add(picker);
        paletteWheel = new ColorWheel { Dock = DockStyle.Fill };
        paletteWheel.ColorChanged += delegate(Color color)
        {
            if (bulkRunning || endingWorkspace) return;
            if (paletteTargetsForeground) foreground = color;
            else background = color;
            RefreshColorTargets();
        };
        paletteWheel.ColorCommitted += delegate
        {
            if (bulkRunning || endingWorkspace) return;
            palette.Record(paletteTargetsForeground ? foreground : background);
            FillDockSwatches(paletteRecent, "Recent", palette.Recent);
        };
        pickerRow.Controls.Add(paletteWheel);
        pickerRow.Controls.Add(targets);

        var rows = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3 };
        rows.RowStyles.Add(new RowStyle(SizeType.Absolute, 28));
        rows.RowStyles.Add(new RowStyle(SizeType.Absolute, 28));
        rows.RowStyles.Add(new RowStyle(SizeType.Absolute, 28));
        var presets = DockSwatchRow();
        foreach (Color color in SindriPalette.Defaults) AddDockSwatch(presets, color);
        rows.Controls.Add(presets, 0, 0);
        paletteSaved = DockSwatchRow();
        paletteRecent = DockSwatchRow();
        rows.Controls.Add(paletteSaved, 0, 1);
        rows.Controls.Add(paletteRecent, 0, 2);
        panel.Controls.Add(rows);
        panel.Controls.Add(pickerRow);
        RefreshDrawingColors();
        return panel;
    }

    private ColorPatch CreateColorTarget(bool front, Point location)
    {
        var swatch = new ColorPatch { Location = location, Size = new Size(34, 30), SelectablePatch = true,
            AccessibleName = front ? "Foreground color" : "Background color" };
        swatch.Click += delegate
        {
            paletteTargetsForeground = front;
            RefreshDrawingColors();
        };
        return swatch;
    }

    private static FlowLayoutPanel DockSwatchRow()
    {
        return new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false, Margin = Padding.Empty };
    }

    private void AddDockSwatch(FlowLayoutPanel row, Color color)
    {
        string hex = PickerColor.Hex(color, true);
        int size = EditorUiLayout.Pixels(row, 19);
        var swatch = new ColorPatch { Value = color, Size = new Size(size, size), Margin = new Padding(EditorUiLayout.Pixels(row, 1)),
            SelectablePatch = true, AccessibleName = hex };
        paletteHints.SetToolTip(swatch, hex);
        swatch.Click += delegate { RunFileAction(() => SetDrawingColor(color, paletteTargetsForeground)); };
        row.Controls.Add(swatch);
    }

    private void FillDockSwatches(FlowLayoutPanel row, string label, Color[] colors)
    {
        row.SuspendLayout();
        try
        {
            while (row.Controls.Count != 0)
            {
                Control previous = row.Controls[0];
                paletteHints.SetToolTip(previous, null);
                previous.Dispose();
            }
            row.Controls.Add(new Label { Text = label, Width = EditorUiLayout.Pixels(row, 60), Height = EditorUiLayout.Pixels(row, 22), TextAlign = ContentAlignment.MiddleLeft,
                ForeColor = EditorTheme.Muted, Margin = Padding.Empty });
            for (int i = 0; i < Math.Min(8, colors.Length); i++) AddDockSwatch(row, colors[i]);
        }
        finally { row.ResumeLayout(); }
    }

    private void RefreshDrawingColors()
    {
        if (foregroundPatch == null) return;
        RefreshColorTargets();
        paletteWheel.SetColor(paletteTargetsForeground ? foreground : background);
        FillDockSwatches();
    }

    private void FillDockSwatches()
    {
        FillDockSwatches(paletteSaved, "Saved", palette.Swatches);
        FillDockSwatches(paletteRecent, "Recent", palette.Recent);
    }

    private void RefreshColorTargets()
    {
        foregroundPatch.Value = foreground;
        backgroundPatch.Value = background;
        if (gradientBar != null) gradientBar.Invalidate();
        paletteTarget.Text = paletteTargetsForeground ? "Foreground" : "Background";
        paletteHints.SetToolTip(foregroundPatch, "Foreground " + PickerColor.Hex(foreground, true));
        paletteHints.SetToolTip(backgroundPatch, "Background " + PickerColor.Hex(background, true));
    }

    private Control CreateLayerAppearance()
    {
        var row = EditorTheme.Actions();
        row.Dock = DockStyle.Top;
        row.Height = 36;
        row.WrapContents = false;
        row.AutoScroll = false;
        layerBlend = new StoneComboBox { Width = 104, MaxDropDownItems = 9,
            BackColor = EditorTheme.Input, ForeColor = EditorTheme.Ink, AccessibleName = "Layer blend mode" };
        layerBlend.Items.AddRange(LayerBlendNames);
        layerBlend.SelectionChangeCommitted += delegate
        {
            if (!syncingChrome && activeLayer != null && layerBlend.SelectedIndex >= 0)
                RunFileAction(() => SetLayerAppearance(activeLayer.Opacity, (LayerBlend)layerBlend.SelectedIndex));
        };
        layerOpacity = new StoneNumericUpDown { Width = 50, Minimum = 0, Maximum = 100,
            BackColor = EditorTheme.Input, ForeColor = EditorTheme.Ink, AccessibleName = "Layer opacity percent" };
        Action applyOpacity = () =>
        {
            if (!syncingChrome && activeLayer != null)
                RunFileAction(() => SetLayerAppearance((int)layerOpacity.Value, activeLayer.Blend));
        };
        layerOpacity.Validated += delegate { applyOpacity(); };
        layerOpacity.DragCompleted += delegate { applyOpacity(); };
        layerOpacity.KeyDown += delegate(object sender, KeyEventArgs e)
        {
            if (e.KeyCode != Keys.Enter) return;
            applyOpacity();
            e.SuppressKeyPress = true;
        };
        row.Controls.Add(layerBlend);
        row.Controls.Add(new Label { Text = "Opacity %", AutoSize = true, Margin = new Padding(6, 6, 0, 0) });
        row.Controls.Add(layerOpacity);
        layerAppearance = row;
        return row;
    }

    private void AddAdjustmentButton(Control panel, string caption, ColorAdjustment adjustment)
    {
        panel.Controls.Add(EditorAction(caption, () => AdjustColors(caption, adjustment)));
    }

    private ToolStripButton AddLayerAction(string caption, string description, Action action)
    {
        var button = new ToolStripButton(caption) { ToolTipText = description, AccessibleName = description };
        button.Click += delegate { RunFileAction(action); };
        layerActions.Items.Add(button);
        return button;
    }
}


internal static class DisplayScalePreference
{
    internal static readonly int[] Options = { 0, 75, 100, 125, 150, 175, 200 };
    internal static int Percent;

    internal static string DefaultPath
    {
        get
        {
            string path = InterfaceTextPreference.DefaultPath;
            return path == null ? null : Path.Combine(Path.GetDirectoryName(path), "display-scale.txt");
        }
    }

    internal static int Load(string path)
    {
        try
        {
            int value;
            return path != null && File.Exists(path) && int.TryParse(File.ReadAllText(path), out value) &&
                Array.IndexOf(Options, value) >= 0 ? value : 0;
        }
        catch (IOException) { return 0; }
        catch (UnauthorizedAccessException) { return 0; }
    }

    internal static void Save(string path, int value)
    {
        if (Array.IndexOf(Options, value) < 0) throw new ArgumentOutOfRangeException("value");
        if (path == null) throw new IOException("The display settings directory is unavailable.");
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        ImageFiles.WriteAtomically(path, temporary => File.WriteAllText(temporary, value.ToString(System.Globalization.CultureInfo.InvariantCulture)));
    }

    internal static float Factor(int percent, int dpi) { return percent == 0 ? (dpi > 0 ? dpi / 96f : 1f) : percent / 100f; }
}

internal sealed class CenteredUpdateMenuStrip : MenuStrip
{
    private ToolStripItem update, previous;
    private readonly ToolStripLabel counter = new ToolStripLabel("#9") {
        Name = "UpdateNumber", ToolTipText = "Installed update", AccessibleName = "Installed update number"
    };

    internal CenteredUpdateMenuStrip()
    {
        LayoutStyle = ToolStripLayoutStyle.Flow;
        ((FlowLayoutSettings)LayoutSettings).WrapContents = true;
    }

    internal void AddUpdateButton(ToolStripItem button)
    {
        previous = Items[Items.Count - 1];
        update = button;
        Items.Add(button);
        Items.Add(counter);
    }

    private bool NeedsUpdateRow(int width)
    {
        int menuRight = Padding.Left;
        foreach (ToolStripItem item in Items)
            if (item != update && item != counter && item.Available)
                menuRight += item.GetPreferredSize(Size.Empty).Width + item.Margin.Horizontal;
        return (width - update.GetPreferredSize(Size.Empty).Width) / 2 <
            menuRight + EditorUiLayout.Pixels(this, 8);
    }

    private void SetUpdateRow(int width)
    {
        if (previous == null || width <= 0) return;
        var flow = (FlowLayoutSettings)LayoutSettings;
        bool separate = NeedsUpdateRow(width);
        if (flow.GetFlowBreak(previous) != separate) flow.SetFlowBreak(previous, separate);
    }

    public override Size GetPreferredSize(Size proposedSize)
    {
        int width = proposedSize.Width > 0 && proposedSize.Width < int.MaxValue ? proposedSize.Width : ClientSize.Width;
        SetUpdateRow(width);
        return base.GetPreferredSize(proposedSize);
    }

    protected override void OnLayout(LayoutEventArgs e)
    {
        SetUpdateRow(ClientSize.Width);
        base.OnLayout(e);
        if (update == null || counter.Owner != this || update.Owner != this) return;
        SetItemLocation(update, new Point((ClientSize.Width - update.Width) / 2, update.Bounds.Y));
        SetItemLocation(counter, new Point(update.Bounds.Right + EditorUiLayout.Pixels(this, 6),
            update.Bounds.Top + (update.Height - counter.Height) / 2));
    }
}

internal sealed class KeyboardShortcutsDialog : StoneDialog
{
    internal KeyboardShortcutsDialog(List<string> rows)
    {
        Text = "Keyboard Shortcuts";
        StartPosition = FormStartPosition.CenterParent;
        MaximizeBox = MinimizeBox = ShowInTaskbar = false;
        ClientSize = new Size(620, 420);
        Padding = new Padding(12);

        var list = new StoneListBox { Dock = DockStyle.Fill, IntegralHeight = false, HorizontalScrollbar = true,
            AccessibleName = "Keyboard shortcuts" };
        list.Items.AddRange(rows.ToArray());
        list.FontChanged += delegate { list.ItemHeight = list.Font.Height + EditorUiLayout.Pixels(list, 4); };
        var footer = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 36, FlowDirection = FlowDirection.RightToLeft };
        var close = EditorTheme.Button("Close", false);
        close.DialogResult = DialogResult.OK;
        footer.Controls.Add(close);
        Controls.Add(list);
        Controls.Add(footer);
        CancelButton = close;
    }
}

internal sealed class DisplaySettingsDialog : StoneDialog
{
    internal DisplaySettingsDialog(Action<int> apply)
    {
        Text = "Display Settings";
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = ShowInTaskbar = false;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;

        var rows = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 2,
            Padding = new Padding(12), Margin = Padding.Empty };
        rows.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 90));
        rows.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 205));
        rows.Controls.Add(new Label { Text = "UI scale", AutoSize = true, Anchor = AnchorStyles.Left }, 0, 0);
        var choices = new StoneChoiceBox(7) { Width = 185, AccessibleName = "UI scale" };
        foreach (int value in DisplayScalePreference.Options)
            choices.Items.Add(value == 0 ? "Automatic (monitor DPI)" : value + "%");
        choices.SelectedIndex = Math.Max(0, Array.IndexOf(DisplayScalePreference.Options, DisplayScalePreference.Percent));
        choices.SelectedIndexChanged += delegate
        {
            if (choices.SelectedIndex < 0) return;
            apply(DisplayScalePreference.Options[choices.SelectedIndex]);
            RefreshDisplayScale();
        };
        rows.Controls.Add(choices, 1, 0);
        var close = EditorTheme.Button("Close", false);
        close.Anchor = AnchorStyles.Right;
        close.DialogResult = DialogResult.OK;
        rows.Controls.Add(close, 1, 1);
        Controls.Add(rows);
        CancelButton = close;
    }
}

internal abstract class EditorScaledForm : Form
{
    private readonly Icon windowIcon;
    private EditorUiLayout scaleLayout;
    private float appliedFactor;
    private const int DpiChangedMessage = 0x02E0;

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorBounds { internal int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr window);

    protected EditorScaledForm()
    {
        AutoScaleMode = AutoScaleMode.None;
        string root = Environment.CurrentDirectory;
        string asset = Path.Combine(root, ".sindri-checkout", "Sindri.ico");
        if (!File.Exists(asset)) asset = Path.Combine(root, "Sindri.ico");
        if (!File.Exists(asset)) asset = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Sindri.ico");
        if (File.Exists(asset)) windowIcon = new Icon(asset);
        ShowIcon = windowIcon != null;
        if (windowIcon != null) Icon = windowIcon;
    }

    protected override void Dispose(bool disposing)
    {
        try { base.Dispose(disposing); }
        finally { if (disposing && windowIcon != null) windowIcon.Dispose(); }
    }

    protected override void OnLoad(EventArgs e)
    {
        RefreshDisplayScale();
        base.OnLoad(e);
    }

    internal void RefreshDisplayScale(int dpi = 0, Rectangle? suggested = null)
    {
        if (dpi == 0)
        {
            try { dpi = (int)GetDpiForWindow(Handle); }
            catch (EntryPointNotFoundException)
            {
                using (Graphics graphics = CreateGraphics()) dpi = (int)Math.Round(graphics.DpiX);
            }
        }

        float factor = DisplayScalePreference.Factor(DisplayScalePreference.Percent, dpi);
        if (scaleLayout == null) scaleLayout = new EditorUiLayout(this);
        if (appliedFactor == factor && !suggested.HasValue) return;
        bool first = appliedFactor == 0;
        appliedFactor = factor;
        ApplyUiLayout(() => scaleLayout.Apply(factor, first, suggested));
    }

    protected virtual void ApplyUiLayout(Action layout) { layout(); }

    protected override void WndProc(ref Message message)
    {
        if (message.Msg == DpiChangedMessage && scaleLayout != null)
        {
            Rectangle? bounds = null;
            if (message.LParam != IntPtr.Zero && WindowState == FormWindowState.Normal)
            {
                var native = (MonitorBounds)Marshal.PtrToStructure(message.LParam, typeof(MonitorBounds));
                bounds = DisplayScalePreference.Percent == 0
                    ? Rectangle.FromLTRB(native.Left, native.Top, native.Right, native.Bottom)
                    : new Rectangle(new Point(native.Left, native.Top), Size);
            }
            RefreshDisplayScale((int)(message.WParam.ToInt64() & 65535), bounds);
            message.Result = IntPtr.Zero;
            return;
        }
        base.WndProc(ref message);
    }
}

internal sealed class EditorUiLayout
{
    private readonly Form form;
    private readonly Size initialClient, initialMinimum;
    private readonly List<ControlMetrics> controls = new List<ControlMetrics>();
    private readonly HashSet<Control> captured = new HashSet<Control>();
    private readonly List<ItemMetrics> items = new List<ItemMetrics>();
    private readonly Dictionary<string, Font> fonts = new Dictionary<string, Font>();
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Control, ControlMetrics> metrics =
        new System.Runtime.CompilerServices.ConditionalWeakTable<Control, ControlMetrics>();

    internal EditorUiLayout(Form form)
    {
        this.form = form;
        initialClient = form.ClientSize;
        initialMinimum = form.MinimumSize;
        Capture(form);
        form.Disposed += delegate { foreach (Font font in fonts.Values) font.Dispose(); };
    }

    private void Capture(Control control)
    {
        if (!captured.Add(control)) return;
        var entry = new ControlMetrics(control);
        controls.Add(entry);
        metrics.Add(control, entry);

        var strip = control as ToolStrip;
        if (strip != null) CaptureItems(strip.Items);
        if (control.ContextMenuStrip != null) Capture(control.ContextMenuStrip);
        if (control is ColorWheel || control is CanvasView || control is StoneNumericUpDown) return;
        foreach (Control child in control.Controls) Capture(child);
    }

    private void CaptureItems(ToolStripItemCollection collection)
    {
        foreach (ToolStripItem item in collection)
        {
            items.Add(new ItemMetrics(item));
            var menu = item as ToolStripDropDownItem;
            if (menu != null && menu.HasDropDownItems) CaptureItems(menu.DropDownItems);
        }
    }

    internal static float ScaleOf(Control control)
    {
        for (; control != null; control = control.Parent)
        {
            ControlMetrics entry;
            if (metrics.TryGetValue(control, out entry)) return entry.Factor;
            var popup = control as ToolStripDropDown;
            if (popup != null && popup.OwnerItem != null) return ScaleOf(popup.OwnerItem.Owner);
        }
        return 1f;
    }

    internal static int Pixels(Control control, int value) { return Scale(value, ScaleOf(control)); }

    private static int Scale(int value, float factor) { return (int)Math.Round(value * factor, MidpointRounding.AwayFromZero); }
    private static Size Scale(Size value, float factor) { return new Size(Scale(value.Width, factor), Scale(value.Height, factor)); }
    private static Padding Scale(Padding p, float factor)
    {
        return new Padding(Scale(p.Left, factor), Scale(p.Top, factor), Scale(p.Right, factor), Scale(p.Bottom, factor));
    }

    private Font PixelFont(Font baseline, float factor)
    {
        float size = baseline.SizeInPoints * (96f / 72f) * factor;
        string key = baseline.Name + "|" + baseline.Style + "|" + size.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
        Font font;
        if (!fonts.TryGetValue(key, out font))
        {
            font = new Font(baseline.FontFamily, size, baseline.Style, GraphicsUnit.Pixel);
            fonts.Add(key, font);
        }
        return font;
    }

    internal void Apply(float factor, bool first, Rectangle? suggested)
    {
        Rectangle work = suggested.HasValue ? Screen.FromRectangle(suggested.Value).WorkingArea : Screen.FromControl(form).WorkingArea;
        foreach (ControlMetrics entry in controls)
        {
            entry.Factor = factor;
            if (!entry.Control.IsDisposed) entry.Control.SuspendLayout();
        }
        try
        {
            foreach (ControlMetrics entry in controls)
            {
                if (entry.Control.IsDisposed) continue;
                entry.Control.Font = PixelFont(entry.Font, factor);
                entry.Apply(factor);
            }
            foreach (ItemMetrics item in items) item.Apply(factor, PixelFont(item.Font, factor));

            Size scaledMinimum = Scale(initialMinimum, factor);
            form.MinimumSize = new Size(Math.Min(work.Width, scaledMinimum.Width), Math.Min(work.Height, scaledMinimum.Height));
            if (suggested.HasValue) form.Bounds = suggested.Value;
            else if (!form.AutoSize && (first || !(form is SindriWindow)))
            {
                Size desired = Scale(initialClient, factor);
                Size frame = form.Size - form.ClientSize;
                form.ClientSize = new Size(Math.Min(desired.Width, Math.Max(1, work.Width - frame.Width)),
                    Math.Min(desired.Height, Math.Max(1, work.Height - frame.Height)));
            }
        }
        finally
        {
            for (int i = controls.Count - 1; i >= 0; i--)
            {
                Control control = controls[i].Control;
                if (!control.IsDisposed) control.ResumeLayout(true);
            }
        }
        form.Invalidate(true);
    }

    private sealed class ControlMetrics
    {
        internal readonly Control Control;
        internal readonly Font Font;
        internal float Factor = 1;
        private readonly Rectangle bounds;
        private readonly Padding margin, padding;
        private readonly Size minimum, maximum, tabSize, stripSize;
        private readonly Point tabPadding;
        private readonly int itemHeight;
        private readonly float[] columns, rows;

        internal ControlMetrics(Control control)
        {
            Control = control;
            Font = control.Font;
            bounds = control.Bounds;
            padding = control.Padding;
            margin = control.Margin;
            minimum = control.MinimumSize;
            maximum = control.MaximumSize;
            var tabs = control as TabControl;
            if (tabs != null) { tabSize = tabs.ItemSize; tabPadding = tabs.Padding; }
            var strip = control as ToolStrip;
            if (strip != null) stripSize = strip.ImageScalingSize;
            var tree = control as TreeView;
            var list = control as ListBox;
            if (tree != null) itemHeight = tree.ItemHeight;
            if (list != null) itemHeight = list.ItemHeight;
            var table = control as TableLayoutPanel;
            if (table != null)
            {
                columns = new float[table.ColumnStyles.Count];
                rows = new float[table.RowStyles.Count];
                for (int i = 0; i < columns.Length; i++) columns[i] = table.ColumnStyles[i].Width;
                for (int i = 0; i < rows.Length; i++) rows[i] = table.RowStyles[i].Height;
            }
        }

        internal void Apply(float factor)
        {
            Control.Margin = Scale(margin, factor);
            Control.Padding = Scale(padding, factor);
            if (!(Control is Form) && !(Control is TabPage) && !(Control is ToolStripDropDown))
            {
                Control.MinimumSize = Scale(minimum, factor);
                Control.MaximumSize = Scale(maximum, factor);
                Size size = Scale(bounds.Size, factor);
                if (Control.Dock == DockStyle.Left || Control.Dock == DockStyle.Right) Control.Width = size.Width;
                else if (Control.Dock == DockStyle.Top || Control.Dock == DockStyle.Bottom)
                {
                    if (!Control.AutoSize) Control.Height = size.Height;
                }
                else if (Control.Dock == DockStyle.None)
                {
                    if (!(Control.Parent is FlowLayoutPanel) && !(Control.Parent is TableLayoutPanel))
                        Control.Location = new Point(Scale(bounds.X, factor), Scale(bounds.Y, factor));
                    // A button only grows by itself, so it needs its own size back when the scale goes down.
                    if (!Control.AutoSize || Control is Button) Control.Size = size;
                }
            }

            var tabs = Control as TabControl;
            if (tabs != null)
            {
                tabs.Padding = new Point(Scale(tabPadding.X, factor), Scale(tabPadding.Y, factor));
                tabs.ItemSize = Scale(tabSize, factor);
            }
            var strip = Control as ToolStrip;
            if (strip != null) strip.ImageScalingSize = Scale(stripSize, factor);
            var tree = Control as StoneTreeView;
            if (tree != null)
            {
                tree.ItemHeight = Scale(itemHeight, factor);
                tree.UpdateCheckmarkSize();
            }
            var list = Control as ListBox;
            if (list != null)
            {
                list.ItemHeight = Scale(itemHeight, factor);
                // Scale each row before summing so fractional zoom never clips the last choice.
                var choices = list as StoneListBox;
                if (choices != null && choices.InheritSurface && choices.Dock == DockStyle.None)
                    choices.Height = choices.VisibleRows * choices.ItemHeight;
            }
            var table = Control as TableLayoutPanel;
            if (table == null) return;
            for (int i = 0; i < columns.Length && i < table.ColumnStyles.Count; i++)
                if (table.ColumnStyles[i].SizeType == SizeType.Absolute) table.ColumnStyles[i].Width = Scale((int)columns[i], factor);
            for (int i = 0; i < rows.Length && i < table.RowStyles.Count; i++)
                if (table.RowStyles[i].SizeType == SizeType.Absolute) table.RowStyles[i].Height = Scale((int)rows[i], factor);
        }
    }

    private sealed class ItemMetrics
    {
        private readonly ToolStripItem item;
        internal readonly Font Font;
        private readonly Padding padding, margin;
        private readonly Size size;

        internal ItemMetrics(ToolStripItem item)
        {
            this.item = item;
            Font = item.Font;
            padding = item.Padding;
            margin = item.Margin;
            size = item.Size;
        }

        internal void Apply(float factor, Font font)
        {
            item.Font = font;
            item.Padding = Scale(padding, factor);
            item.Margin = Scale(margin, factor);
            if (!item.AutoSize || item is ToolStripControlHost) item.Size = Scale(size, factor);
            var artwork = item as SindriWindow.ToolArtworkButton;
            if (artwork != null) artwork.ScaleArtwork(factor);
        }
    }
}

internal sealed class InterfaceTheme
{
    internal readonly string Id, Name, Texture;
    internal readonly Color Canvas, Surface, Input, Edge, Hover, Selected, Accent;
    internal bool Glass { get { return Texture == null; } }
    internal Color DefaultInk { get { return Glass ? Color.FromArgb(20, 47, 80) : EditorTheme.BlueInk; } }
    internal Color Neutral { get { return Glass ? Color.FromArgb(43, 53, 65) : EditorTheme.NeutralInk; } }

    private InterfaceTheme(string id, string name, string texture, Color canvas, Color surface,
        Color input, Color edge, Color hover, Color selected, Color accent)
    {
        Id = id;
        Name = name;
        Texture = texture;
        Canvas = canvas;
        Surface = surface;
        Input = input;
        Edge = edge;
        Hover = hover;
        Selected = selected;
        Accent = accent;
    }

    internal static readonly InterfaceTheme[] Presets = {
        new InterfaceTheme("sindri-slate", "Sindri Slate", "Stone.png",
            Color.FromArgb(25, 27, 30), Color.FromArgb(43, 46, 51),
            Color.FromArgb(33, 36, 41), Color.FromArgb(24, 26, 29),
            Color.FromArgb(65, 72, 81), Color.FromArgb(57, 78, 99), Color.FromArgb(122, 184, 231)),
        new InterfaceTheme("frosted-glass", "Frosted Glass", null,
            Color.FromArgb(176, 202, 228), Color.FromArgb(218, 234, 249),
            Color.FromArgb(238, 247, 255), Color.FromArgb(155, 184, 212),
            Color.FromArgb(183, 226, 255), Color.FromArgb(139, 208, 255), Color.FromArgb(0, 100, 198))
    };
}

internal static class InterfaceTextPreference
{
    internal static string DefaultPath
    {
        get
        {
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return string.IsNullOrEmpty(local) ? null : Path.Combine(local, "Sindri", "interface-text.txt");
        }
    }

    internal static Color Load(string path)
    {
        InterfaceTheme theme;
        return Load(path, out theme);
    }

    internal static Color Load(string path, out InterfaceTheme theme)
    {
        theme = InterfaceTheme.Presets[0];
        try
        {
            if (path != null && File.Exists(path))
            {
                // Older settings contain just the font color.
                string[] lines = File.ReadAllLines(path);
                if (lines.Length > 1)
                    theme = Array.Find(InterfaceTheme.Presets, item => item.Id == lines[1].Trim()) ?? theme;
                string saved = lines.Length == 0 ? "" : lines[0].Trim();
                if (saved == "neutral") return theme.Neutral;
                int rgb;
                if (saved.Length == 7 && saved[0] == '#' && int.TryParse(saved.Substring(1),
                    System.Globalization.NumberStyles.AllowHexSpecifier, System.Globalization.CultureInfo.InvariantCulture, out rgb))
                    return Color.FromArgb(unchecked((int)0xff000000) | rgb);
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return theme.DefaultInk;
    }

    internal static void Save(string path, Color color, InterfaceTheme theme = null)
    {
        if (path == null) throw new IOException("The interface settings directory is unavailable.");
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        string saved = color.ToArgb() == EditorTheme.BlueInk.ToArgb() ? "light-blue" :
            color.ToArgb() == EditorTheme.NeutralInk.ToArgb() ? "neutral" : "#" + (color.ToArgb() & 0xffffff).ToString("X6");
        string id = (theme ?? EditorTheme.Current).Id;
        ImageFiles.WriteAtomically(path, temporary => File.WriteAllLines(temporary, new[] { saved, id }));
    }
}

internal sealed class InterfaceSettingsDialog : StoneDialog
{
    private readonly StoneChoiceBox themes = new StoneChoiceBox(Math.Min(4, InterfaceTheme.Presets.Length))
        { Width = 158, AccessibleName = "Theme" };
    internal InterfaceTheme Theme { get { return InterfaceTheme.Presets[themes.SelectedIndex]; } }
    private readonly StoneChoiceBox tint = new StoneChoiceBox(3) { Width = 158, AccessibleName = "Font color" };
    private Color customColor;

    internal Color FontColor
    {
        get { return tint.SelectedIndex == 1 ? Theme.Neutral : tint.SelectedIndex == 2 ? customColor : Theme.DefaultInk; }
    }

    internal InterfaceSettingsDialog(Color color)
    {
        Text = "UI Settings";
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = ShowInTaskbar = false;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 2,
            Padding = new Padding(12), Margin = Padding.Empty };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 90));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 190));
        var label = new Label { Text = "Font color", AutoSize = true, Anchor = AnchorStyles.Left };
        foreach (var preset in InterfaceTheme.Presets) themes.Items.Add(preset.Name);
        themes.SelectedIndex = Array.IndexOf(InterfaceTheme.Presets, EditorTheme.Current);
        tint.Items.AddRange(new[] { "Theme default", "Neutral", "Custom" });
        customColor = color;
        tint.SelectedIndex = color.ToArgb() == Theme.DefaultInk.ToArgb() ? 0 :
            color.ToArgb() == Theme.Neutral.ToArgb() ? 1 : 2;
        var sample = new Label { Text = "Interface text preview", AutoSize = true, Margin = new Padding(3, 5, 3, 8) };
        sample.Padding = new Padding(9, 6, 9, 6);
        sample.Dock = DockStyle.Fill;
        Action update = () => { sample.ForeColor = FontColor; sample.BackColor = Theme.Input; };
        var choose = EditorTheme.Button("Choose color", false);
        choose.Click += delegate
        {
            using (var picker = new SindriColorPicker("UI font color", FontColor, null))
            {
                if (picker.ShowDialog(this) != DialogResult.OK) return;
                Color selected = picker.SelectedColor;
                customColor = Color.FromArgb(selected.R, selected.G, selected.B);
                tint.SelectedIndex = 2;
                update();
            }
        };
        tint.SelectedIndexChanged += delegate { update(); };
        update();
        themes.SelectedIndexChanged += delegate { if (themes.SelectedIndex >= 0) { tint.SelectedIndex = 0; update(); } };
        Shown += delegate { update(); };
        layout.Controls.Add(new Label { Text = "Theme", AutoSize = true, Anchor = AnchorStyles.Left }, 0, 0);
        layout.Controls.Add(themes, 1, 0);
        layout.Controls.Add(label, 0, 1);
        layout.Controls.Add(tint, 1, 1);
        layout.Controls.Add(choose, 0, 2);
        layout.SetColumnSpan(choose, 2);
        layout.Controls.Add(sample, 0, 3);
        layout.SetColumnSpan(sample, 2);

        var actions = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft };
        var apply = EditorTheme.Button("Apply", true);
        var cancel = EditorTheme.Button("Cancel", false);
        apply.DialogResult = DialogResult.OK;
        cancel.DialogResult = DialogResult.Cancel;
        actions.Controls.Add(apply);
        actions.Controls.Add(cancel);
        layout.Controls.Add(actions, 0, 4);
        layout.SetColumnSpan(actions, 2);
        Controls.Add(layout);
        AcceptButton = apply;
        CancelButton = cancel;
    }
}

internal sealed class DiscardChangesDialog : StoneDialog
{
    internal DiscardChangesDialog(string documentTitle)
    {
        Text = "Discard unsaved changes?";
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = ShowInTaskbar = false;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, AutoSize = true,
            Padding = new Padding(12), Margin = Padding.Empty };
        layout.Controls.Add(new Label { Text = "Close " + documentTitle + " and discard its unsaved changes?",
            AutoSize = true, MaximumSize = new Size(320, 0), Margin = new Padding(3, 3, 3, 12) }, 0, 0);

        var actions = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.RightToLeft, WrapContents = false, Margin = Padding.Empty };
        var no = EditorTheme.Button("No", false);
        no.DialogResult = DialogResult.No;
        var yes = EditorTheme.Button("Yes", false);
        yes.DialogResult = DialogResult.Yes;
        actions.Controls.Add(no);
        actions.Controls.Add(yes);
        layout.Controls.Add(actions, 0, 1);
        Controls.Add(layout);
        AcceptButton = CancelButton = no;
        ActiveControl = no;
    }
}

internal sealed class SindriNotice : StoneDialog
{
    private SindriNotice(string title, string message, string action = null)
    {
        Text = title;
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = ShowInTaskbar = false;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        var panel = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, Padding = new Padding(12), ColumnCount = 1 };
        panel.Controls.Add(new Label { Text = message, AutoSize = true, MaximumSize = new Size(420, 0) });
        var ok = EditorTheme.Button(action ?? "OK", action == null);
        ok.Anchor = AnchorStyles.Right;
        ok.DialogResult = DialogResult.OK;
        if (action == null)
        {
            panel.Controls.Add(ok);
            AcceptButton = CancelButton = ok;
        }
        else
        {
            var cancel = EditorTheme.Button("Cancel", true);
            cancel.DialogResult = DialogResult.Cancel;
            var buttons = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false,
                Anchor = AnchorStyles.Right, Margin = Padding.Empty };
            buttons.Controls.Add(ok);
            buttons.Controls.Add(cancel);
            panel.Controls.Add(buttons);
            AcceptButton = CancelButton = cancel;
            Shown += delegate { cancel.Focus(); };
        }
        Controls.Add(panel);
    }

    // Cancel is the default, so a stray Enter deletes nothing.
    internal static bool Ask(IWin32Window owner, string title, string message, string action)
    {
        using (var dialog = new SindriNotice(title, message, action)) return dialog.ShowDialog(owner) == DialogResult.OK;
    }

    internal static void ShowMessage(IWin32Window owner, string title, string message)
    {
        using (var dialog = new SindriNotice(title, message)) dialog.ShowDialog(owner);
    }
}

internal abstract class StoneDialog : EditorScaledForm
{
    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        EditorTheme.UseDarkCaption(Handle);
    }

    protected override void OnLoad(EventArgs e)
    {
        EditorTheme.ApplySurface(this, EditorTheme.Surface);
        ForeColor = EditorTheme.Ink;
        EditorTheme.StyleDialog(this);
        base.OnLoad(e);
    }
}

internal static class EditorTheme
{
    private static InterfaceTheme current = InterfaceTheme.Presets[0];
    internal static InterfaceTheme Current { get { return current; } }
    internal static Color Canvas { get { return current.Canvas; } }
    internal static Color Surface { get { return current.Surface; } }
    internal static Color Input { get { return current.Input; } }
    internal static Color Edge { get { return current.Edge; } }
    internal static Color Hover { get { return current.Hover; } }
    internal static Color Selected { get { return current.Selected; } }
    internal static Color Accent { get { return current.Accent; } }

    internal static void UseTheme(InterfaceTheme theme, Color color, Control root)
    {
        var previous = current;
        Color oldInk = Ink, oldMuted = Muted;
        current = theme;
        ink = color;
        if (root == null) return;
        if (previous != theme)
        {
            RefreshSurfaces(root, previous);
            if (root.IsHandleCreated) UseDarkCaption(root.Handle);
        }
        RefreshTextColors(root, oldInk, oldMuted);
        root.Invalidate(true);
    }

    private static Color ReplaceTone(Color value, InterfaceTheme old)
    {
        if (value == old.Canvas) return Canvas;
        if (value == old.Surface) return Surface;
        if (value == old.Input) return Input;
        if (value == old.Edge) return Edge;
        if (value == old.Hover) return Hover;
        if (value == old.Selected) return Selected;
        if (value == old.Accent) return Accent;
        return value;
    }

    private static void RefreshSurfaces(Control control, InterfaceTheme old)
    {
        SurfaceStyle style;
        if (surfaces.TryGetValue(control, out style)) style.Tone = ReplaceTone(style.Tone, old);
        Color next = ReplaceTone(control.BackColor, old);
        if (control is NumericUpDown) next = Current.Glass ? Input : Canvas;
        if (next != control.BackColor) control.BackColor = next;
        var tree = control as StoneTreeView;
        if (tree != null) tree.UpdateCheckmarkSize();
        var button = control as Button;
        if (button != null && button.FlatStyle == FlatStyle.Flat)
        {
            button.FlatAppearance.BorderColor = ReplaceTone(button.FlatAppearance.BorderColor, old);
            button.FlatAppearance.MouseOverBackColor = ReplaceTone(button.FlatAppearance.MouseOverBackColor, old);
        }
        var choice = control as StoneChoiceBox;
        if (choice != null) choice.RefreshScrollTheme();
        foreach (Control child in control.Controls) RefreshSurfaces(child, old);
    }
    internal static readonly Color BlueInk = Color.FromArgb(176, 218, 250);
    internal static readonly Color NeutralInk = Color.FromArgb(232, 236, 242);
    private static readonly Color NeutralMuted = Color.FromArgb(178, 186, 198);
    private static Color ink = BlueInk;
    internal static Color Ink { get { return ink; } }
    internal static Color Muted
    {
        get
        {
            return Ink == NeutralInk ? NeutralMuted : Color.FromArgb(
                (Ink.R * 4 + Surface.R) / 5, (Ink.G * 4 + Surface.G) / 5, (Ink.B * 4 + Surface.B) / 5);
        }
    }

    internal static void UseFontColor(Color color, Control root)
    {
        Color oldInk = Ink, oldMuted = Muted;
        ink = color;
        if (root == null) return;
        RefreshTextColors(root, oldInk, oldMuted);
        root.Invalidate(true);
    }

    private static void RefreshTextColors(Control control, Color oldInk, Color oldMuted)
    {
        if (control.ForeColor == oldInk) control.ForeColor = Ink;
        else if (control.ForeColor == oldMuted) control.ForeColor = Muted;
        var strip = control as ToolStrip;
        if (strip != null)
            foreach (ToolStripItem item in strip.Items)
            {
                var artwork = item as SindriWindow.ToolArtworkButton;
                if (artwork != null) artwork.RefreshArtworkColor();
            }
        foreach (Control child in control.Controls) RefreshTextColors(child, oldInk, oldMuted);
    }
    internal static readonly ToolStripRenderer Renderer = new DarkRenderer();

    private static readonly Lazy<StoneSurfaces> stone = new Lazy<StoneSurfaces>(() => new StoneSurfaces());

    private static readonly Lazy<TextureBrush> nativeStoneGrain = new Lazy<TextureBrush>(() =>
    {
        using (Bitmap source = CreateStoneGrain()) return new TextureBrush(source, WrapMode.Tile);
    });

    internal static Bitmap CreateStoneGrain()
    {
        const int size = 512;
        var grain = new Bitmap(size, size, PixelFormat.Format32bppPArgb);
        BitmapData data = grain.LockBits(new Rectangle(0, 0, size, size), ImageLockMode.WriteOnly, PixelFormat.Format32bppPArgb);
        try
        {
            var row = new int[size];
            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < row.Length; x++)
                {
                    uint hash = MixStoneGrain(x, y);
                    int alpha = (int)(hash & 7);
                    row[x] = alpha << 24;
                    if ((hash & 8) != 0) row[x] |= alpha * 0x010101;
                }
                Marshal.Copy(row, 0, IntPtr.Add(data.Scan0, y * data.Stride), row.Length);
            }
        }
        finally { grain.UnlockBits(data); }
        return grain;
    }

    private static uint MixStoneGrain(int x, int y)
    {
        unchecked
        {
            uint value = (uint)(x * 73856093 ^ y * 19349663) ^ 0x9e3779b9;
            value = (value ^ (value >> 16)) * 0x7feb352d;
            value = (value ^ (value >> 15)) * 0x846ca68b;
            return value ^ (value >> 16);
        }
    }

    private static void PaintNativeStoneGrain(Graphics graphics, Rectangle area, Point origin)
    {
        const int region = 256;
        int left = (int)Math.Floor((area.Left + origin.X) / (double)region);
        int top = (int)Math.Floor((area.Top + origin.Y) / (double)region);
        int right = (int)Math.Ceiling((area.Right + origin.X) / (double)region);
        int bottom = (int)Math.Ceiling((area.Bottom + origin.Y) / (double)region);
        CompositingMode mode = graphics.CompositingMode;
        graphics.CompositingMode = CompositingMode.SourceOver;
        try
        {
            TextureBrush brush = nativeStoneGrain.Value;
            using (var map = new Matrix())
                for (int y = top; y < bottom; y++)
                    for (int x = left; x < right; x++)
                    {
                        // Each screen region uses a different offset at a physical-pixel scale.
                        // Derive the offset from window coordinates so partial repaint strips align.
                        uint hash = MixStoneGrain(x, y);
                        map.Reset();
                        map.Translate((hash & 511) - origin.X, ((hash >> 9) & 511) - origin.Y);
                        brush.Transform = map;
                        var bounds = new Rectangle(x * region - origin.X, y * region - origin.Y, region, region);
                        graphics.FillRectangle(brush, Rectangle.Intersect(area, bounds));
                    }
        }
        finally { graphics.CompositingMode = mode; }
    }

    private sealed class StoneSurfaces
    {
        private readonly System.Collections.Generic.Dictionary<Color, TextureBrush> brushes =
            new System.Collections.Generic.Dictionary<Color, TextureBrush>();
        private Size dimensions;
        internal StoneSurfaces()
        {
            using (Bitmap source = ReadStone())
            {
                if (source == null) return;
                dimensions = source.Size;
                Add(source, Surface, .52f);
                Add(source, Edge, .43f);
                Add(source, Input, .33f);
                Add(source, Canvas, .24f);
                Add(source, Selected, .25f);
                Add(source, Hover, .32f);
            }
        }

        private static Bitmap ReadStone()
        {
            try
            {
                using (Stream embedded = typeof(EditorTheme).Assembly.GetManifestResourceStream("Sindri." + Current.Texture))
                    if (embedded != null)
                        using (var decoded = new Bitmap(embedded)) return new Bitmap(decoded);
                string root = Environment.CurrentDirectory;
                string file = Path.Combine(root, ".sindri-checkout", Current.Texture);
                if (!File.Exists(file)) file = Path.Combine(root, Current.Texture);
                if (File.Exists(file))
                    using (var decoded = new Bitmap(file)) return new Bitmap(decoded);
            }
            catch (IOException) { }
            catch (ArgumentException) { }
            return null;
        }

        private void Add(Bitmap source, Color tone, float relief)
        {
            const float middle = 64f;
            float r = .2126f * relief, g = .7152f * relief, b = .0722f * relief;
            var matrix = new ColorMatrix(new[] {
                new[] { r, r, r, 0, 0 }, new[] { g, g, g, 0, 0 }, new[] { b, b, b, 0, 0 },
                new[] { 0f, 0f, 0f, 1f, 0f },
                new[] { (tone.R - middle * relief) / 255, (tone.G - middle * relief) / 255,
                    (tone.B - middle * relief) / 255, 0f, 1f }
            });
            using (var tinted = new Bitmap(source.Width, source.Height, PixelFormat.Format32bppPArgb))
            using (var attributes = new ImageAttributes())
            {
                attributes.SetColorMatrix(matrix);
                using (var graphics = Graphics.FromImage(tinted))
                    graphics.DrawImage(source, new Rectangle(Point.Empty, tinted.Size), 0, 0, source.Width, source.Height, GraphicsUnit.Pixel, attributes);
                // Normal painting scales the texture to cover the window with a one-pixel bleed.
                // Tiling also covers windows larger than the native image during live resizing.
                brushes.Add(tone, new TextureBrush(tinted, WrapMode.Tile));
            }
        }

        internal bool Paint(Control control, Graphics graphics, Rectangle area, Color tone)
        {
            TextureBrush brush;
            if (!brushes.TryGetValue(tone, out brush)) return false;
            // Paint each crop in window coordinates, even when only a strip is dirty.
            Point origin;
            Size size;
            SurfaceGeometry(control, out origin, out size);
            var window = control.FindForm() as SindriWindow;
            if (window != null && window.ResizingWindow)
            {
                // Use integer coordinates while dragging so GDI+ can copy native stone pixels.
                brush.ResetTransform();
                brush.TranslateTransform(-origin.X, -origin.Y);
                graphics.FillRectangle(brush, area);
                return true;
            }
            float scale = Math.Max((size.Width + 2f) / dimensions.Width, (size.Height + 2f) / dimensions.Height);
            float x = (size.Width - dimensions.Width * scale) / 2 - origin.X;
            float y = (size.Height - dimensions.Height * scale) / 2 - origin.Y;
            using (var map = new Matrix(scale, 0, 0, scale, x, y))
            {
                brush.Transform = map;
                graphics.FillRectangle(brush, area);
            }
            if (scale > 1.5f) PaintNativeStoneGrain(graphics, area, origin);
            return true;
        }
    }

    internal static void SurfaceGeometry(Control control, out Point origin, out Size windowSize)
    {
        origin = Point.Empty;
        while (control.Parent != null)
        {
            origin.Offset(control.Left, control.Top);
            control = control.Parent;
        }
        windowSize = control.ClientSize;
    }

    private sealed class SurfaceStyle { internal Color Tone; }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Control, SurfaceStyle> surfaces =
        new System.Runtime.CompilerServices.ConditionalWeakTable<Control, SurfaceStyle>();

    internal static void ApplySurface(Control control, Color tone)
    {
        control.BackColor = tone;
        SurfaceStyle style;
        if (!surfaces.TryGetValue(control, out style))
        {
            style = new SurfaceStyle();
            surfaces.Add(control, style);
            control.Paint += PaintControlSurface;
        }
        style.Tone = tone;
        control.Invalidate();
    }

    private static void PaintControlSurface(object sender, PaintEventArgs e)
    {
        var control = (Control)sender;
        Color tone = surfaces.GetValue(control, key => new SurfaceStyle()).Tone;
        var button = control as Button;
        if (button == null)
        {
            PaintSurface(control, e.Graphics, e.ClipRectangle, tone);
            return;
        }

        bool hover = button.Enabled && button.ClientRectangle.Contains(button.PointToClient(Control.MousePosition));
        Rectangle bounds = button.ClientRectangle;
        if (Current.Glass)
        {
            PaintInheritedSurface(button, e.Graphics, bounds);
            bool primary = tone == Selected && button.Enabled;
            GlassFrame(e.Graphics, bounds, primary, hover, button.Capture && hover);
            DrawControlCaption(e.Graphics, button.Text, button.Font, Rectangle.Inflate(bounds, -4, 0),
                primary ? Color.White : button.Enabled ? Ink : Muted, StringAlignment.Center, false);
            if (button.Focused)
                ControlPaint.DrawFocusRectangle(e.Graphics, Rectangle.Inflate(bounds, -5, -4), Ink, tone);
            return;
        }
        PaintSurface(button, e.Graphics, bounds, hover ? Hover : tone);
        using (var border = new Pen(tone == Selected ? Accent : Hover))
            e.Graphics.DrawRectangle(border, 0, 0, bounds.Width - 1, bounds.Height - 1);
        DrawControlCaption(e.Graphics, button.Text, button.Font, Rectangle.Inflate(bounds, -4, 0),
            button.Enabled ? Ink : Muted, StringAlignment.Center, false);
        if (button.Focused) ControlPaint.DrawFocusRectangle(e.Graphics, Rectangle.Inflate(bounds, -3, -3), Ink, tone);
    }

    internal static void DrawControlCaption(Graphics graphics, string text, Font font, Rectangle bounds, Color color,
        StringAlignment alignment, bool showMnemonic)
    {
        if (bounds.Width <= 0 || bounds.Height <= 0 || text.Length == 0) return;
        // GDI+ keeps the parent's transform and invalid region when a control paints into a shared buffer.
        using (var format = new StringFormat {
            Alignment = alignment, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter,
            FormatFlags = StringFormatFlags.NoWrap,
            HotkeyPrefix = showMnemonic ? System.Drawing.Text.HotkeyPrefix.Show : System.Drawing.Text.HotkeyPrefix.Hide
        })
        using (var ink = new SolidBrush(color))
        {
            GraphicsState state = graphics.Save();
            try
            {
                graphics.SetClip(bounds, CombineMode.Intersect);
                graphics.DrawString(text, font, ink, bounds, format);
            }
            finally { graphics.Restore(state); }
        }
    }

    internal static void GlassFrame(Graphics g, Rectangle area, bool primary, bool hover, bool pressed)
    {
        var r = Rectangle.Inflate(area, -1, -1);
        r.Width--; r.Height -= 2;
        if (r.Width < 4 || r.Height < 4) return;
        int d = Math.Min(20, Math.Min(r.Width, r.Height) * 2 / 3);
        Color top = primary ? Color.FromArgb(29, 171, 249) : Color.FromArgb(251, 254, 255);
        Color bottom = primary ? Color.FromArgb(0, 89, 205) :
            hover ? Color.FromArgb(146, 219, 255) : Color.FromArgb(194, 216, 238);
        GraphicsState saved = g.Save();
        try
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var shape = new GraphicsPath())
            using (var fill = new LinearGradientBrush(r, pressed ? bottom : top, pressed ? top : bottom, 90f))
            using (var shadow = new Pen(Color.FromArgb(48, 41, 98, 158), 2f))
            using (var rim = new Pen(hover ? Color.FromArgb(0, 165, 240) : Color.FromArgb(222, 255, 255, 255)))
            {
                shape.AddArc(r.Left, r.Top, d, d, 180, 90);
                shape.AddArc(r.Right - d, r.Top, d, d, 270, 90);
                shape.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
                shape.AddArc(r.Left, r.Bottom - d, d, d, 90, 90);
                shape.CloseFigure();
                g.TranslateTransform(0, 1);
                g.DrawPath(shadow, shape);
                g.TranslateTransform(0, -1);
                g.FillPath(fill, shape);
                g.DrawPath(rim, shape);
            }
        }
        finally { g.Restore(saved); }
    }

    internal static void PaintSurface(Control control, Graphics graphics, Rectangle area, Color tone)
    {
        if (area.Width <= 0 || area.Height <= 0) return;
        if (Current.Glass)
        {
            Point origin;
            Size size;
            SurfaceGeometry(control, out origin, out size);
            var window = new Rectangle(-origin.X - 1, -origin.Y - 1, size.Width + 2, size.Height + 2);
            using (var wash = new LinearGradientBrush(window, tone, tone, 34f))
            {
                wash.InterpolationColors = new ColorBlend {
                    Positions = new[] { 0f, .29f, .56f, .82f, 1f },
                    Colors = new[] { ControlPaint.Light(tone, .32f), tone,
                        Color.FromArgb(Math.Min(255, tone.R + 13), Math.Max(0, tone.G - 3), tone.B),
                        Color.FromArgb(Math.Max(0, tone.R - 10), Math.Min(255, tone.G + 8), tone.B), tone }
                };
                graphics.FillRectangle(wash, area);
            }
            return;
        }
        if (stone.Value.Paint(control, graphics, area, tone)) return;
        using (var brush = new SolidBrush(tone)) graphics.FillRectangle(brush, area);
    }
    internal static void PaintInheritedSurface(Control control, Graphics graphics, Rectangle area)
    {
        for (Control parent = control.Parent; parent != null; parent = parent.Parent)
        {
            SurfaceStyle style;
            if (surfaces.TryGetValue(parent, out style))
            {
                PaintSurface(control, graphics, area, style.Tone);
                return;
            }
            if (parent.BackColor.A == 255)
            {
                PaintSurface(control, graphics, area, parent.BackColor);
                return;
            }
        }
        PaintSurface(control, graphics, area, Surface);
    }

    internal static void StyleContainers(Control parent)
    {
        foreach (Control child in parent.Controls)
        {
            if (child is Panel || child is Label || child is ColorWheel || child is ColorPatch)
                child.BackColor = Color.Transparent;
            StyleContainers(child);
        }
    }

    internal static void StyleDialog(Control parent)
    {
        foreach (Control child in parent.Controls)
        {
            if (child is StoneNumericUpDown || child is TextBoxBase || child is StoneChoiceBox)
            {
                child.BackColor = child is StoneNumericUpDown ? Canvas : Input;
                child.ForeColor = Ink;
                continue;
            }

            if (child is TrackBar) child.BackColor = Surface;
            var button = child as Button;
            if (button != null)
            {
                button.FlatStyle = FlatStyle.Flat;
                button.UseVisualStyleBackColor = false;
                button.FlatAppearance.BorderColor = Hover;
                button.FlatAppearance.MouseOverBackColor = Hover;
                button.ForeColor = Ink;
                ApplySurface(button, button.DialogResult == DialogResult.OK ? Selected : Input);
            }
            else if (child is Panel || child is Label || child is GroupBox)
                child.BackColor = Color.Transparent;
            StyleDialog(child);
        }
    }

    internal static void UseDarkCaption(IntPtr window)
    {
        int enabled = Current.Glass ? 0 : 1;
        if (DwmSetWindowAttribute(window, 20, ref enabled, sizeof(int)) != 0)
            DwmSetWindowAttribute(window, 19, ref enabled, sizeof(int));
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

    internal static ToolStrip Bar(DockStyle dock)
    {
        return new ToolStrip { Dock = dock, GripStyle = ToolStripGripStyle.Hidden, Renderer = Renderer, BackColor = Surface, ForeColor = Ink };
    }

    internal static void StyleList(Control list)
    {
        list.BackColor = Input;
        list.ForeColor = Ink;
        if (list is TreeView) ((TreeView)list).BorderStyle = BorderStyle.None;
        if (list is ListBox) ((ListBox)list).BorderStyle = BorderStyle.None;
    }

    internal static void PaintLayerName(TreeView tree, Graphics graphics, TreeNode node, Rectangle row)
    {
        bool selected = node == tree.SelectedNode;
        var bounds = Rectangle.FromLTRB(row.X, row.Top, tree.ClientSize.Width, row.Bottom);
        if (bounds.Width <= 0) return;
        PaintSurface(tree, graphics, bounds, selected ? Surface : Input);
        var layer = node.Tag as EditorLayer;
        DrawControlCaption(graphics, node.Text, tree.Font, bounds, layer != null && !layer.IsVisible ? Muted : Ink,
            StringAlignment.Near, false);
        if (selected && tree.Focused)
            ControlPaint.DrawFocusRectangle(graphics, Rectangle.Inflate(bounds, -1, -2), Muted, Surface);
    }

    internal static FlowLayoutPanel Actions()
    {
        var panel = new BufferedFlowPanel { Padding = new Padding(6), ForeColor = Ink, AutoScroll = true };
        ApplySurface(panel, Surface);
        return panel;
    }

    internal static Button Button(string caption, bool primary)
    {
        var button = new Button { AutoSize = true, Text = caption, FlatStyle = FlatStyle.Flat,
            BackColor = primary ? Selected : Input, ForeColor = Ink, Margin = new Padding(3), Padding = new Padding(5, 1, 5, 1) };
        ApplySurface(button, primary ? Selected : Input);
        button.FlatAppearance.BorderColor = primary ? Accent : Hover;
        button.FlatAppearance.MouseOverBackColor = Hover;
        return button;
    }

    private sealed class DarkRenderer : ToolStripProfessionalRenderer
    {
        internal DarkRenderer() : base(new DarkColors()) { RoundedEdges = false; }

        protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
        {
            Color tone = e.ToolStrip is MenuStrip || e.ToolStrip is StatusStrip ? Input : Surface;
            PaintSurface(e.ToolStrip, e.Graphics, e.AffectedBounds, tone);
        }

        protected override void OnRenderImageMargin(ToolStripRenderEventArgs e)
        {
            PaintSurface(e.ToolStrip, e.Graphics, e.AffectedBounds, Surface);
        }

        protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
        {
            if (!(e.ToolStrip is MenuStrip))
            {
                base.OnRenderMenuItemBackground(e);
                return;
            }

            Rectangle bounds = e.Item.Bounds;
            GraphicsState state = e.Graphics.Save();
            try
            {
                // ToolStrip renders in item coordinates; align the stone with the full menu bar.
                e.Graphics.TranslateTransform(-bounds.X, -bounds.Y);
                Color fill = e.Item.Pressed ? Selected : e.Item.Selected ? Hover : Input;
                SlateFrame.Draw(e.ToolStrip, e.Graphics, Rectangle.Inflate(bounds, -1, 0), e.Item.Selected || e.Item.Pressed,
                    fill, null);
            }
            finally { e.Graphics.Restore(state); }
        }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = Current.Glass && e.Item.Pressed && e.ToolStrip is MenuStrip ? Color.White :
                e.Item.Enabled ? Ink : Muted;
            base.OnRenderItemText(e);
        }

        protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
        {
            var menuItem = e.Item as ToolStripMenuItem;
            if (menuItem == null)
            {
                base.OnRenderItemCheck(e);
                return;
            }

            Rectangle area = e.ImageRectangle;
            int size = EditorUiLayout.Pixels(e.ToolStrip, SlateCheckmark.Size);
            var glyph = new Rectangle(area.Left + (area.Width - size) / 2,
                area.Top + (area.Height - size) / 2, size, size);
            SlateCheckmark.Draw(e.ToolStrip, e.Graphics, glyph, menuItem.CheckState, menuItem.Enabled, menuItem.Selected);
        }

        protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e)
        {
            e.ArrowColor = Muted;
            base.OnRenderArrow(e);
        }
    }

    private sealed class DarkColors : ProfessionalColorTable
    {
        internal DarkColors() { UseSystemColors = false; }
        public override Color ToolStripGradientBegin { get { return Surface; } }
        public override Color ToolStripGradientMiddle { get { return Surface; } }
        public override Color ToolStripGradientEnd { get { return Surface; } }
        public override Color ToolStripDropDownBackground { get { return Surface; } }
        public override Color MenuStripGradientBegin { get { return Input; } }
        public override Color MenuStripGradientEnd { get { return Input; } }
        public override Color StatusStripGradientBegin { get { return Input; } }
        public override Color StatusStripGradientEnd { get { return Input; } }
        public override Color ImageMarginGradientBegin { get { return Surface; } }
        public override Color ImageMarginGradientMiddle { get { return Surface; } }
        public override Color ImageMarginGradientEnd { get { return Surface; } }
        public override Color MenuItemSelected { get { return Selected; } }
        public override Color MenuItemSelectedGradientBegin { get { return Selected; } }
        public override Color MenuItemSelectedGradientEnd { get { return Selected; } }
        public override Color MenuItemPressedGradientBegin { get { return Selected; } }
        public override Color MenuItemPressedGradientMiddle { get { return Selected; } }
        public override Color MenuItemPressedGradientEnd { get { return Selected; } }
        public override Color MenuItemBorder { get { return Hover; } }
        public override Color MenuBorder { get { return Edge; } }
        public override Color ButtonSelectedGradientBegin { get { return Hover; } }
        public override Color ButtonSelectedGradientEnd { get { return Hover; } }
        public override Color ButtonSelectedBorder { get { return Hover; } }
        public override Color ButtonPressedGradientBegin { get { return Selected; } }
        public override Color ButtonPressedGradientEnd { get { return Selected; } }
        public override Color ButtonCheckedGradientBegin { get { return Selected; } }
        public override Color ButtonCheckedGradientMiddle { get { return Selected; } }
        public override Color ButtonCheckedGradientEnd { get { return Selected; } }
        public override Color ButtonCheckedHighlight { get { return Selected; } }
        public override Color ButtonCheckedHighlightBorder { get { return Accent; } }
        public override Color ToolStripBorder { get { return Edge; } }
        public override Color SeparatorDark { get { return Hover; } }
        public override Color SeparatorLight { get { return Surface; } }
        public override Color OverflowButtonGradientBegin { get { return Input; } }
        public override Color OverflowButtonGradientMiddle { get { return Input; } }
        public override Color OverflowButtonGradientEnd { get { return Input; } }
    }
}

internal static class NativeControlPaint
{
    [StructLayout(LayoutKind.Sequential)]
    private struct PaintState
    {
        internal IntPtr Device;
        internal int Erase, Left, Top, Right, Bottom, Restore, Incremental;
        internal int Reserved0, Reserved1, Reserved2, Reserved3, Reserved4, Reserved5, Reserved6, Reserved7;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr BeginPaint(IntPtr window, out PaintState paint);

    [DllImport("user32.dll")]
    private static extern bool EndPaint(IntPtr window, ref PaintState paint);


    internal static void Paint(ref Message message, Action<IntPtr> render)
    {
        PaintState paint;
        IntPtr device = BeginPaint(message.HWnd, out paint);
        try
        {
            if (device != IntPtr.Zero && paint.Right > paint.Left && paint.Bottom > paint.Top)
                render(device);
        }
        finally { EndPaint(message.HWnd, ref paint); }
        message.Result = IntPtr.Zero;
    }
}

internal sealed class StoneComboBox : ComboBox
{
    private const int PaintMessage = 0x000F, EraseBackground = 0x0014, Print = 0x0317, PrintClient = 0x0318;
    private bool hovered;

    internal StoneComboBox()
    {
        DropDownStyle = ComboBoxStyle.DropDownList;
        DrawMode = DrawMode.OwnerDrawFixed;
        FlatStyle = FlatStyle.Flat;
        BackColor = EditorTheme.Input;
        ForeColor = EditorTheme.Ink;
        ItemHeight = Font.Height + EditorUiLayout.Pixels(this, 4);
    }

    protected override void OnFontChanged(EventArgs e)
    {
        base.OnFontChanged(e);
        ItemHeight = Font.Height + EditorUiLayout.Pixels(this, 4);
    }

    protected override void OnSelectedIndexChanged(EventArgs e) { base.OnSelectedIndexChanged(e); Invalidate(); }
    protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
    protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }
    protected override void OnEnabledChanged(EventArgs e) { base.OnEnabledChanged(e); Invalidate(); }
    protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); hovered = true; Invalidate(); }
    protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hovered = false; Invalidate(); }
    protected override void OnDropDownClosed(EventArgs e) { base.OnDropDownClosed(e); Invalidate(); }

    protected override void OnDropDown(EventArgs e)
    {
        int width = Width;
        foreach (object item in Items)
            width = Math.Max(width, TextRenderer.MeasureText(GetItemText(item), Font).Width +
                12 + SystemInformation.VerticalScrollBarWidth);
        DropDownWidth = width;
        base.OnDropDown(e);
        Invalidate();
    }

    protected override void OnDrawItem(DrawItemEventArgs e)
    {
        if ((e.State & DrawItemState.ComboBoxEdit) != 0) return;
        bool selected = (e.State & DrawItemState.Selected) != 0;
        EditorTheme.PaintSurface(this, e.Graphics, e.Bounds, selected ? EditorTheme.Selected : EditorTheme.Input);
        if (e.Index >= 0)
            TextRenderer.DrawText(e.Graphics, GetItemText(Items[e.Index]), e.Font, Rectangle.Inflate(e.Bounds, -5, 0),
                EditorTheme.Ink, TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        if ((e.State & DrawItemState.Focus) != 0)
            using (var pen = new Pen(EditorTheme.Accent))
                e.Graphics.DrawLine(pen, e.Bounds.Left, e.Bounds.Bottom - 1, e.Bounds.Right, e.Bounds.Bottom - 1);
    }

    protected override void WndProc(ref Message message)
    {
        switch (message.Msg)
        {
            case EraseBackground:
                message.Result = new IntPtr(1);
                return;
            case PaintMessage:
                if (message.WParam == IntPtr.Zero) NativeControlPaint.Paint(ref message, PaintBuffered);
                else PaintToDevice(message.WParam);
                return;
            case PrintClient:
                PaintToDevice(message.WParam);
                return;
            case Print:
                if ((message.LParam.ToInt64() & 4) != 0) PaintToDevice(message.WParam);
                return;
            default:
                base.WndProc(ref message);
                return;
        }
    }

    private void PaintToDevice(IntPtr device)
    {
        if (device == IntPtr.Zero) return;
        using (Graphics graphics = Graphics.FromHdc(device)) PaintFrame(graphics);
    }

    private void PaintBuffered(IntPtr device)
    {
        Rectangle bounds = ClientRectangle;
        if (bounds.Width < 1 || bounds.Height < 1) return;
        using (Graphics target = Graphics.FromHdc(device))
        using (BufferedGraphics frame = BufferedGraphicsManager.Current.Allocate(target, bounds))
        {
            PaintFrame(frame.Graphics);
            frame.Render(target);
        }
    }

    private void PaintFrame(Graphics graphics)
    {
        Rectangle bounds = ClientRectangle;
        EditorTheme.PaintSurface(this, graphics, bounds, EditorTheme.Surface);
        if (bounds.Width < 26 || bounds.Height < 12) return;

        Rectangle inset = SlateFrame.Inset(this, bounds);
        bool open = DroppedDown;
        bool lit = Enabled && (hovered || Focused || open);
        int divider = inset.Right - SlateFrame.ButtonWidthFor(this);
        SlateFrame.Draw(this, graphics, bounds, lit, EditorTheme.Canvas,
            open ? EditorTheme.Selected : lit ? EditorTheme.Hover : EditorTheme.Input);
        SlateFrame.DrawArrow(graphics, new Point(divider + SlateFrame.ButtonWidthFor(this) / 2, inset.Top + inset.Height / 2),
            open, Enabled, EditorUiLayout.Pixels(this, 4), EditorUiLayout.Pixels(this, 3), EditorUiLayout.ScaleOf(this));

        string label = SelectedIndex >= 0 ? GetItemText(SelectedItem) : Text;
        var textBounds = Rectangle.FromLTRB(inset.Left + EditorUiLayout.Pixels(this, 4), inset.Top, divider - EditorUiLayout.Pixels(this, 2), inset.Bottom);
        TextRenderer.DrawText(graphics, label, Font, textBounds, Enabled ? ForeColor : EditorTheme.Muted,
            TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
    }

}

internal sealed class StoneChoiceBox : Panel
{
    [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
    private static extern int SetWindowTheme(IntPtr handle, string appName, string subIdList);

    private readonly StoneListBox list = new StoneListBox {
        Dock = DockStyle.Fill, IntegralHeight = false, InheritSurface = true, Margin = Padding.Empty
    };

    internal StoneChoiceBox(int rows)
    {
        DoubleBuffered = true;
        Padding = new Padding(6);
        BackColor = EditorTheme.Input;
        EditorTheme.StyleList(list);
        list.ItemHeight = list.Font.Height + 2;
        list.HandleCreated += delegate { RefreshScrollTheme(); };
        Height = rows * list.ItemHeight + Padding.Vertical;
        Controls.Add(list);
    }

    protected override void OnLayout(LayoutEventArgs e)
    {
        base.OnLayout(e);
        if (list != null && list.AccessibleName != AccessibleName) list.AccessibleName = AccessibleName;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        SlateFrame.Draw(this, e.Graphics, ClientRectangle, false, EditorTheme.Input, null);
    }

    internal void RefreshScrollTheme()
    {
        if (list.IsHandleCreated) SetWindowTheme(list.Handle, EditorTheme.Current.Glass ? "Explorer" : "DarkMode_Explorer", null);
    }

    internal ListBox.ObjectCollection Items { get { return list.Items; } }
    internal bool Sorted { set { list.Sorted = value; } }
    internal object SelectedItem { get { return list.SelectedItem; } set { list.SelectedItem = value; } }
    internal int SelectedIndex { get { return list.SelectedIndex; } set { list.SelectedIndex = value; } }
    internal event EventHandler SelectedIndexChanged
    {
        add { list.SelectedIndexChanged += value; }
        remove { list.SelectedIndexChanged -= value; }
    }
}

internal static class SlateFrame
{
    internal static int ButtonWidthFor(Control owner) { return EditorUiLayout.Pixels(owner, 18); }
    private static readonly Color BevelEdge = Color.FromArgb(95, 106, 118);
    private static readonly Color RecessEdge = Color.FromArgb(54, 80, 100);

    internal static Rectangle Inset(Control owner, Rectangle bounds)
    {
        int inset = EditorUiLayout.Pixels(owner, 4);
        return Rectangle.Inflate(bounds, -inset, -inset);
    }

    internal static void Draw(Control owner, Graphics graphics, Rectangle bounds, bool lit, Color fill, Color? button)
    {
        if (bounds.Width < 12 || bounds.Height < 12) return;
        int one = EditorUiLayout.Pixels(owner, 1);
        Rectangle outer = Rectangle.Inflate(bounds, -one, -one);
        int smallInset = EditorUiLayout.Pixels(owner, 3);
        Rectangle inset = bounds.Width <= ButtonWidthFor(owner) ? Rectangle.Inflate(bounds, -smallInset, -smallInset) : Inset(owner, bounds);
        if (inset.Width <= 0 || inset.Height <= 0) return;
        int divider = inset.Right - ButtonWidthFor(owner);
        if (EditorTheme.Current.Glass)
        {
            EditorTheme.GlassFrame(graphics, bounds, fill == EditorTheme.Selected, lit || fill == EditorTheme.Hover, false);
            if (button.HasValue)
                using (var line = new Pen(EditorTheme.Edge)) graphics.DrawLine(line, divider, inset.Top, divider, inset.Bottom);
            return;
        }
        GraphicsState drawing = graphics.Save();
        try
        {
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using (GraphicsPath border = BevelPath(outer, Math.Min(outer.Height / 2, EditorUiLayout.Pixels(owner, 4))))
            using (GraphicsPath recess = BevelPath(inset, Math.Min(inset.Height / 2, EditorUiLayout.Pixels(owner, 2))))
            using (var outerPen = new Pen(BevelEdge, EditorUiLayout.ScaleOf(owner)))
            using (var innerPen = new Pen(lit ? EditorTheme.Accent : RecessEdge, EditorUiLayout.ScaleOf(owner)))
            {
                GraphicsState clip = graphics.Save();
                graphics.SetClip(border, CombineMode.Intersect);
                EditorTheme.PaintSurface(owner, graphics, bounds, EditorTheme.Hover);
                graphics.Restore(clip);

                clip = graphics.Save();
                graphics.SetClip(recess, CombineMode.Intersect);
                EditorTheme.PaintSurface(owner, graphics, inset, fill);
                if (button.HasValue)
                    EditorTheme.PaintSurface(owner, graphics, Rectangle.FromLTRB(divider, inset.Top, inset.Right, inset.Bottom),
                        button.Value);
                graphics.Restore(clip);
                graphics.DrawPath(outerPen, border);
                graphics.DrawPath(innerPen, recess);
                if (button.HasValue) graphics.DrawLine(innerPen, divider, inset.Top, divider, inset.Bottom);
            }
        }
        finally { graphics.Restore(drawing); }
    }

    internal static void DrawArrow(Graphics graphics, Point center, bool up, bool enabled, int halfWidth, int tipLength, float factor = 1f)
    {
        using (var arrow = new Pen(enabled ? EditorTheme.Accent : EditorTheme.Muted, 1.15f * factor))
        {
            arrow.LineJoin = LineJoin.Round;
            int direction = up ? -1 : 1;
            SmoothingMode smoothing = graphics.SmoothingMode;
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            graphics.DrawPolygon(arrow, new[] {
                new Point(center.X - halfWidth, center.Y - (int)Math.Round(2 * factor) * direction),
                new Point(center.X + halfWidth, center.Y - (int)Math.Round(2 * factor) * direction),
                new Point(center.X, center.Y + tipLength * direction) });
            graphics.SmoothingMode = smoothing;
        }
    }

    private static GraphicsPath BevelPath(Rectangle area, int corner)
    {
        var path = new GraphicsPath();
        path.AddPolygon(new[] {
            new Point(area.Left + corner, area.Top), new Point(area.Right - corner, area.Top),
            new Point(area.Right, area.Top + corner), new Point(area.Right, area.Bottom - corner),
            new Point(area.Right - corner, area.Bottom), new Point(area.Left + corner, area.Bottom),
            new Point(area.Left, area.Bottom - corner), new Point(area.Left, area.Top + corner) });
        return path;
    }
}

internal sealed class StoneNumericUpDown : UserControl
{
    private decimal dragStart;
    private bool dragging;
    internal event EventHandler DragCompleted;
    private readonly NumericUpDown number;
    private readonly Stepper stepper;
    private readonly Control nativeButtons;

    internal StoneNumericUpDown() : this(true) { }

    internal StoneNumericUpDown(bool enableDrag)
    {
        ForeColor = EditorTheme.Ink;
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
        TabStop = false;
        Width = 120;
        number = new NumericUpDown { BorderStyle = BorderStyle.None, BackColor = EditorTheme.Current.Glass ? EditorTheme.Input : EditorTheme.Canvas, ForeColor = EditorTheme.Ink,
            Margin = Padding.Empty };
        Controls.Add(number);
        Height = number.PreferredHeight + EditorUiLayout.Pixels(this, 9);
        number.ValueChanged += delegate { if (ValueChanged != null) ValueChanged(this, EventArgs.Empty); };
        number.Validated += delegate { OnValidated(EventArgs.Empty); };
        number.KeyDown += delegate(object sender, KeyEventArgs e) { OnKeyDown(e); };
        number.GotFocus += delegate { Invalidate(); };
        number.LostFocus += delegate { Invalidate(); };
        foreach (Control child in number.Controls)
        {
            if (child is TextBox)
            {
                child.ForeColor = ForeColor;
                if (enableDrag) new NumericDragWindow(this, (TextBox)child);
            }
            else nativeButtons = child;
        }
        if (nativeButtons != null) nativeButtons.Visible = false;
        stepper = new Stepper(number);
        Controls.Add(stepper);
        stepper.BringToFront();
        PerformLayout();
    }

    internal event EventHandler ValueChanged;
    // Intercept horizontal drags before the native edit box scrolls its text selection.
    private sealed class NumericDragWindow : NativeWindow
    {
        private readonly StoneNumericUpDown field;
        private readonly TextBox editor;
        private int? dragOrigin;

        internal NumericDragWindow(StoneNumericUpDown field, TextBox editor)
        {
            this.field = field;
            this.editor = editor;
            editor.HandleCreated += delegate { AssignHandle(editor.Handle); };
            editor.HandleDestroyed += delegate { ReleaseHandle(); };
            if (editor.IsHandleCreated) AssignHandle(editor.Handle);
        }

        protected override void WndProc(ref Message message)
        {
            const int down = 0x201, move = 0x200, up = 0x202, captureChanged = 0x215;
            int x = unchecked((short)message.LParam.ToInt64());
            if (message.Msg == down)
            {
                base.WndProc(ref message);
                if (editor.Capture && field.Maximum > field.Minimum) dragOrigin = x;
                return;
            }
            if (message.Msg == move && dragOrigin.HasValue && editor.Capture)
            {
                field.AdjustValue(editor, x - dragOrigin.Value);
                if (field.dragging) return;
            }
            if (message.Msg == up || message.Msg == captureChanged)
            {
                dragOrigin = null;
                field.EndAdjustment(editor);
            }
            base.WndProc(ref message);
        }
    }

    private void AdjustValue(TextBox editor, int delta)
    {
        if (!dragging)
        {
            if (Math.Abs(delta) < SystemInformation.DragSize.Width) return;
            dragStart = Value;
            dragging = true;
            editor.Cursor = Cursors.SizeWE;
        }
        int step = Math.Max(1, EditorUiLayout.Pixels(this, 2));
        Value = Math.Max(Minimum, Math.Min(Maximum, dragStart + delta / step * Increment));
        editor.Select(0, 0);
        Invalidate();
    }

    private void EndAdjustment(TextBox editor)
    {
        if (!dragging) return;
        dragging = false;
        editor.Cursor = Cursors.IBeam;
        Invalidate();
        if (!Disposing && !IsDisposed && DragCompleted != null) DragCompleted(this, EventArgs.Empty);
    }

    internal void CommitEdit()
    {
        // Reading Value validates pending text against the numeric bounds.
        decimal value = number.Value;
        number.Select(0, 0);
    }
    internal decimal Minimum { get { return number.Minimum; } set { number.Minimum = value; } }
    internal decimal Maximum { get { return number.Maximum; } set { number.Maximum = value; } }
    internal decimal Value { get { return number.Value; } set { number.Value = value; } }
    internal decimal Increment { get { return number.Increment; } set { number.Increment = value; } }
    internal int DecimalPlaces { get { return number.DecimalPlaces; } set { number.DecimalPlaces = value; } }
    internal bool ThousandsSeparator { get { return number.ThousandsSeparator; } set { number.ThousandsSeparator = value; } }

    protected override void OnLayout(LayoutEventArgs e)
    {
        base.OnLayout(e);
        if (number == null) return;
        Rectangle inset = SlateFrame.Inset(this, ClientRectangle);
        int start = inset.Left + EditorUiLayout.Pixels(this, 2);
        int divider = inset.Right - SlateFrame.ButtonWidthFor(this);
        int nativeWidth = nativeButtons == null ? 0 : nativeButtons.Width;
        Rectangle bounds = new Rectangle(start, (ClientSize.Height - number.PreferredHeight) / 2,
            Math.Max(1, divider - start + nativeWidth), number.PreferredHeight);
        if (stepper != null)
            stepper.Bounds = Rectangle.FromLTRB(divider + 1, inset.Top + 1, inset.Right - 1, inset.Bottom);
        if (number.Bounds != bounds) number.Bounds = bounds;
        if (number.AccessibleName != AccessibleName) number.AccessibleName = AccessibleName;
    }

    protected override void OnFontChanged(EventArgs e)
    {
        base.OnFontChanged(e);
        if (number != null)
        {
            Height = number.PreferredHeight + EditorUiLayout.Pixels(this, 9);
            PerformLayout();
        }
    }

    public override Size GetPreferredSize(Size proposedSize)
    {
        return new Size(Width, number == null ? Height : number.PreferredHeight + EditorUiLayout.Pixels(this, 9));
    }

    protected override void OnEnabledChanged(EventArgs e)
    {
        base.OnEnabledChanged(e);
        Invalidate(true);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        EditorTheme.PaintSurface(this, e.Graphics, ClientRectangle, EditorTheme.Surface);
        SlateFrame.Draw(this, e.Graphics, ClientRectangle, Enabled && ContainsFocus, EditorTheme.Canvas, EditorTheme.Input);
        if (dragging && Maximum > Minimum)
        {
            int height = Math.Max(2, EditorUiLayout.Pixels(this, 3));
            int width = Math.Max(1, Width - 2 * height);
            int top = Height - height - 1;
            int fill = (int)Math.Round(width * (Value - Minimum) / (Maximum - Minimum));
            using (var track = new SolidBrush(EditorTheme.Edge))
            using (var bar = new SolidBrush(EditorTheme.Ink))
            {
                e.Graphics.FillRectangle(track, height, top, width, height);
                e.Graphics.FillRectangle(bar, height, top, fill, height);
            }
        }
    }

    private sealed class Stepper : Control
    {
        private readonly NumericUpDown number;
        private readonly Timer repeat = new Timer();
        private int hovered, pressed;

        internal Stepper(NumericUpDown editor)
        {
            number = editor;
            TabStop = false;
            AccessibleRole = AccessibleRole.SpinButton;
            AccessibleName = "Increase or decrease";
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
            repeat.Tick += delegate
            {
                if (pressed == 0 || !Capture) { repeat.Stop(); return; }
                repeat.Interval = 80;
                if (hovered == pressed) Step();
            };
        }

        private int Half(int y) { return y < Height / 2 ? 1 : 2; }

        protected override void OnPaint(PaintEventArgs e)
        {
            int middle = Height / 2;
            DrawHalf(e.Graphics, new Rectangle(0, 0, Width, middle), 1);
            DrawHalf(e.Graphics, Rectangle.FromLTRB(0, middle, Width, Height), 2);
            using (var line = new Pen(EditorTheme.Hover))
                e.Graphics.DrawLine(line, 0, middle, Width, middle);
        }

        private void DrawHalf(Graphics graphics, Rectangle area, int half)
        {
            Color tone = Enabled && pressed == half ? EditorTheme.Selected :
                Enabled && hovered == half ? EditorTheme.Hover : EditorTheme.Input;
            EditorTheme.PaintSurface(this, graphics, area, tone);
            SlateFrame.DrawArrow(graphics, new Point(area.Width / 2, area.Top + area.Height / 2), half == 1, Enabled,
                EditorUiLayout.Pixels(this, 3), EditorUiLayout.Pixels(this, 2), EditorUiLayout.ScaleOf(this));
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (!Enabled || e.Button != MouseButtons.Left) return;
            number.Focus();
            hovered = pressed = Half(e.Y);
            Capture = true;
            Step();
            repeat.Interval = 400;
            repeat.Start();
            Invalidate();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            int next = ClientRectangle.Contains(e.Location) ? Half(e.Y) : 0;
            if (next != hovered) { hovered = next; Invalidate(); }
        }

        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hovered = 0; Invalidate(); }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button == MouseButtons.Left) Capture = false;
        }

        protected override void OnMouseCaptureChanged(EventArgs e)
        {
            base.OnMouseCaptureChanged(e);
            if (Capture) return;
            pressed = 0;
            repeat.Stop();
            Invalidate();
        }

        private void Step()
        {
            if (pressed == 1) number.UpButton();
            else number.DownButton();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) repeat.Dispose();
            base.Dispose(disposing);
        }
    }
}

internal static class SlateCheckmark
{
    internal const int Size = 16;

    internal static void Draw(Control owner, Graphics graphics, Rectangle bounds, CheckState state, bool enabled, bool highlighted)
    {
        bool marked = state != CheckState.Unchecked;
        SlateFrame.Draw(owner, graphics, bounds, enabled && (marked || highlighted),
            enabled && marked ? (highlighted ? EditorTheme.Hover : EditorTheme.Selected) : EditorTheme.Canvas, null);
        if (!marked) return;

        GraphicsState drawing = graphics.Save();
        try
        {
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            graphics.TranslateTransform(bounds.Left, bounds.Top);
            graphics.ScaleTransform(bounds.Width / (float)Size, bounds.Height / (float)Size);
            const int x = 0, y = 0;
            using (var pen = new Pen(!enabled ? EditorTheme.Muted : EditorTheme.Current.Glass ?
                (highlighted ? EditorTheme.Ink : Color.White) : Color.FromArgb(176, 222, 250), 1.65f))
            {
                pen.StartCap = pen.EndCap = LineCap.Round;
                pen.LineJoin = LineJoin.Round;
                if (state == CheckState.Indeterminate)
                    graphics.DrawLine(pen, x + 5, y + 8, x + 11, y + 8);
                else
                    graphics.DrawLines(pen, new[] { new Point(x + 5, y + 8), new Point(x + 7, y + 10), new Point(x + 11, y + 6) });
            }
        }
        finally { graphics.Restore(drawing); }
    }

    internal static Bitmap Create(Control owner, CheckState state, int size)
    {
        var bitmap = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using (Graphics graphics = Graphics.FromImage(bitmap))
            Draw(owner, graphics, new Rectangle(0, 0, size, size), state, true, false);
        return bitmap;
    }
}

internal sealed class StoneCheckBox : CheckBox
{
    private bool hovered;

    internal StoneCheckBox()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
            ControlStyles.Opaque, true);
        SetStyle(ControlStyles.SupportsTransparentBackColor, false);
        BackColor = EditorTheme.Surface;
        ForeColor = EditorTheme.Ink;
    }

    private int GlyphSize { get { return EditorUiLayout.Pixels(this, SlateCheckmark.Size); } }
    private Rectangle GlyphBounds { get { return new Rectangle(0, (Height - GlyphSize) / 2, GlyphSize, GlyphSize); } }

    protected override void OnMouseEnter(EventArgs e)
    {
        base.OnMouseEnter(e);
        hovered = true;
        Invalidate(GlyphBounds);
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        hovered = false;
        Invalidate(GlyphBounds);
    }

    protected override void OnCheckStateChanged(EventArgs e)
    {
        base.OnCheckStateChanged(e);
        Invalidate(GlyphBounds);
    }
    protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
    protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }

    public override Size GetPreferredSize(Size proposedSize)
    {
        Size size = base.GetPreferredSize(proposedSize);
        // The painted mark grows with the interface, unlike the one that Windows measures.
        size.Width = Math.Max(size.Width + Math.Max(0, GlyphSize - 14), GlyphSize + EditorUiLayout.Pixels(this, 9) +
            (Text.Length == 0 ? 0 : TextRenderer.MeasureText(Text, Font).Width));
        size.Height = Math.Max(size.Height, GlyphSize + EditorUiLayout.Pixels(this, 2));
        return size;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        GraphicsState drawing = e.Graphics.Save();
        try
        {
            e.Graphics.SetClip(e.ClipRectangle, CombineMode.Intersect);
            EditorTheme.PaintInheritedSurface(this, e.Graphics, e.ClipRectangle);
            DrawContents(e);
        }
        finally { e.Graphics.Restore(drawing); }
    }

    private void DrawContents(PaintEventArgs e)
    {
        Rectangle glyph = GlyphBounds;
        if (e.ClipRectangle.IntersectsWith(glyph))
            SlateCheckmark.Draw(this, e.Graphics, glyph, CheckState, Enabled, hovered || Focused);
        if (Text.Length == 0) return;

        Rectangle label = Rectangle.FromLTRB(glyph.Right + EditorUiLayout.Pixels(this, 3), 0, Width, Height);
        if (!e.ClipRectangle.IntersectsWith(label)) return;
        EditorTheme.DrawControlCaption(e.Graphics, Text, Font, label, Enabled ? ForeColor : EditorTheme.Muted,
            StringAlignment.Near, ShowKeyboardCues);
        if (Focused && ShowFocusCues)
            ControlPaint.DrawFocusRectangle(e.Graphics, Rectangle.Inflate(label, -1, -1), EditorTheme.Muted, EditorTheme.Surface);
    }
}

internal sealed class StoneTreeView : TreeView
{
    private const int PaintMessage = 0x000F, EraseBackground = 0x0014, Print = 0x0317, PrintClient = 0x0318;
    private const int PrintClientArea = 0x0004;
    private const int ReflectedNotify = 0x204E, CustomDraw = -12;
    private const int SetImageList = 0x1109, StateImages = 2;
    private ImageList checkmarks, scaledCheckmarks;
    private InterfaceTheme checkmarkTheme;
    private TreeNode layerDropNode;
    private bool layerDropAbove;

    internal void ShowLayerDrop(TreeNode node, bool above)
    {
        if (layerDropNode == node && layerDropAbove == above) return;
        layerDropNode = node;
        layerDropAbove = above;
        Invalidate();
    }



    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        UpdateCheckmarkSize();
    }

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr window, int message, IntPtr kind, IntPtr list);

    // .NET shrinks state images to 16 pixels, so Windows gets the ones for this scale directly.
    private void ShowScaledCheckmarks()
    {
        SendMessage(Handle, SetImageList, new IntPtr(StateImages), scaledCheckmarks.Handle);
    }

    internal void UpdateCheckmarkSize()
    {
        if (!CheckBoxes || !IsHandleCreated) return;
        int size = EditorUiLayout.Pixels(this, SlateCheckmark.Size);
        if (checkmarks != null && checkmarks.ImageSize.Width == size && checkmarkTheme == EditorTheme.Current)
        {
            ShowScaledCheckmarks();
            return;
        }
        checkmarkTheme = EditorTheme.Current;
        ImageList previous = checkmarks, previousScaled = scaledCheckmarks;
        checkmarks = new ImageList { ImageSize = new Size(size, size), ColorDepth = ColorDepth.Depth32Bit };
        using (Bitmap uncheckedIcon = SlateCheckmark.Create(this, CheckState.Unchecked, size))
        using (Bitmap checkedIcon = SlateCheckmark.Create(this, CheckState.Checked, size))
        {
            checkmarks.Images.Add(uncheckedIcon);
            checkmarks.Images.Add(checkedIcon);
            // Windows never shows the first state image.
            scaledCheckmarks = new ImageList { ImageSize = new Size(size, size), ColorDepth = ColorDepth.Depth32Bit };
            scaledCheckmarks.Images.Add(uncheckedIcon);
            scaledCheckmarks.Images.Add(uncheckedIcon);
            scaledCheckmarks.Images.Add(checkedIcon);
            StateImageList = checkmarks;
            ShowScaledCheckmarks();
        }
        if (previous != null) previous.Dispose();
        if (previousScaled != null) previousScaled.Dispose();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && checkmarks != null)
        {
            StateImageList = null;
            checkmarks.Dispose();
            checkmarks = null;
        }
        if (disposing && scaledCheckmarks != null)
        {
            scaledCheckmarks.Dispose();
            scaledCheckmarks = null;
        }
        base.Dispose(disposing);
    }

    protected override void WndProc(ref Message message)
    {
        if (message.Msg == SetImageList && message.WParam.ToInt64() == StateImages && message.LParam != IntPtr.Zero && scaledCheckmarks != null)
            message.LParam = scaledCheckmarks.Handle;
        // A list with checkboxes destroys its images along with itself, so take them back first.
        const int destroy = 0x0002;
        if (message.Msg == destroy) SendMessage(Handle, SetImageList, new IntPtr(StateImages), IntPtr.Zero);
        if (message.Msg == EraseBackground)
        {
            // The complete client background is presented with the rows in the next paint.
            message.Result = new IntPtr(1);
            return;
        }

        if (message.Msg == PaintMessage && message.WParam == IntPtr.Zero)
        {
            NativeControlPaint.Paint(ref message, PaintBuffered);
            return;
        }

        // WinForms' TreeView.CustomDraw dereferences a row during paint notifications, even while
        // the native control can still report a row that was detached. Draw labels in the buffer instead.
        if (message.Msg == ReflectedNotify && message.LParam != IntPtr.Zero &&
            Marshal.ReadInt32(message.LParam, IntPtr.Size * 2) == CustomDraw)
        {
            message.Result = IntPtr.Zero;
            return;
        }

        base.WndProc(ref message);
        if ((message.Msg == Print || message.Msg == PrintClient) && message.WParam != IntPtr.Zero && IsHandleCreated && !Disposing)
            using (Graphics graphics = Graphics.FromHdc(message.WParam)) PaintRows(graphics);
    }

    private void PaintBuffered(IntPtr device)
    {
        Rectangle bounds = ClientRectangle;
        if (bounds.Width == 0 || bounds.Height == 0) return;
        using (Graphics target = Graphics.FromHdc(device))
        using (BufferedGraphics frame = BufferedGraphicsManager.Current.Allocate(target, bounds))
        {
            frame.Graphics.Clear(BackColor);
            IntPtr buffer = frame.Graphics.GetHdc();
            try
            {
                Message print = Message.Create(Handle, PrintClient, buffer, new IntPtr(PrintClientArea));
                base.WndProc(ref print);
            }
            finally { frame.Graphics.ReleaseHdc(buffer); }
            PaintRows(frame.Graphics);
            frame.Render(target);
        }
    }

    private void PaintRows(Graphics graphics)
    {
        Rectangle area = ClientRectangle;
        if (Disposing || IsDisposed || area.IsEmpty) return;

        int bottom = 0;
        for (TreeNode node = TopNode; node != null && node.TreeView == this && bottom < area.Height; node = node.NextVisibleNode)
        {
            Rectangle row = node.Bounds;
            if (row.Height <= 0) break;
            EditorTheme.PaintLayerName(this, graphics, node, row);
            bottom = row.Bottom;
        }
        if (bottom < area.Bottom)
            EditorTheme.PaintSurface(this, graphics, Rectangle.FromLTRB(area.Left, Math.Max(0, bottom), area.Right, area.Bottom), EditorTheme.Input);
        if (layerDropNode != null && layerDropNode.TreeView == this)
        {
            Rectangle row = layerDropNode.Bounds;
            int y = layerDropAbove ? row.Top : row.Bottom - 1;
            using (var line = new Pen(EditorTheme.Accent, EditorUiLayout.Pixels(this, 2)))
                graphics.DrawLine(line, row.Left, y, area.Right - 1, y);
        }
    }
}

// While the user drags a window edge, move the sidebars as single surfaces.
// The canvas is rendered independently so its pixels and aspect ratio stay intact.
internal sealed class ResizeSurface : Control
{
    private readonly Bitmap chrome;
    private readonly CanvasView view;
    private readonly int left, right, tabHeight;

    internal ResizeSurface(Control body, Control workspace, CanvasView view)
    {
        this.view = view;
        left = workspace.Left;
        right = body.Width - workspace.Right;
        tabHeight = view.Top;
        SetStyle(ControlStyles.Opaque | ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
            ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        TabStop = false;
        chrome = new Bitmap(body.Width, body.Height, PixelFormat.Format32bppPArgb);
        body.DrawToBitmap(chrome, body.ClientRectangle);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.CompositingMode = CompositingMode.SourceCopy;
        g.InterpolationMode = InterpolationMode.NearestNeighbor;
        g.PixelOffsetMode = PixelOffsetMode.Default;
        int width = Math.Max(1, Width - left - right);
        int height = Math.Min(Height, chrome.Height);
        if (height < Height)
            EditorTheme.PaintSurface(this, g, new Rectangle(0, height, Width, Height - height), EditorTheme.Surface);
        g.DrawImage(chrome, new Rectangle(0, 0, left, height), new Rectangle(0, 0, left, height), GraphicsUnit.Pixel);
        g.DrawImage(chrome, new Rectangle(Width - right, 0, right, height),
            new Rectangle(chrome.Width - right, 0, right, height), GraphicsUnit.Pixel);
        int tabs = Math.Min(width, chrome.Width - left - right);
        g.DrawImage(chrome, new Rectangle(left, 0, tabs, tabHeight),
            new Rectangle(left, 0, tabs, tabHeight), GraphicsUnit.Pixel);
        if (tabs < width) EditorTheme.PaintSurface(this, g,
            new Rectangle(left + tabs, 0, width - tabs, tabHeight), EditorTheme.Canvas);
        if (Height <= tabHeight) return;
        var area = new Rectangle(left, tabHeight, width, Height - tabHeight);
        g.SetClip(area, CombineMode.Intersect);
        g.TranslateTransform(left, tabHeight);
        g.CompositingMode = CompositingMode.SourceOver;
        view.PaintResizePreview(g, area.Size);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && chrome != null) chrome.Dispose();
        base.Dispose(disposing);
    }
}

internal sealed class BufferedPanel : Panel
{
    internal BufferedPanel() { DoubleBuffered = true; }
}

internal sealed class BufferedFlowPanel : FlowLayoutPanel
{
    internal BufferedFlowPanel() { DoubleBuffered = true; }
}

internal sealed class BufferedTabPage : TabPage
{
    internal BufferedTabPage(string title) : base(title) { DoubleBuffered = true; }
}

internal sealed class StoneListBox : ListBox
{
    internal int FixedRows { get; set; }
    internal int VisibleRows { get { return FixedRows > 0 ? FixedRows : Math.Max(1, Items.Count); } }
    internal bool InheritSurface { get; set; }
    internal StoneListBox() { DrawMode = DrawMode.OwnerDrawFixed; ItemHeight = 19; }

    protected override void OnSelectedIndexChanged(EventArgs e)
    {
        base.OnSelectedIndexChanged(e);
        // Native list boxes request owner drawing directly on a click. Repaint through our buffer.
        Invalidate();
    }

    protected override void OnGotFocus(EventArgs e)
    {
        base.OnGotFocus(e);
        Invalidate();
    }

    protected override void OnLostFocus(EventArgs e)
    {
        base.OnLostFocus(e);
        Invalidate();
    }

    private void PaintSelectedChoice(Graphics graphics, Rectangle row, string label)
    {
        Color ink = EditorTheme.Ink;
        Color bright = EditorTheme.Current.Glass ? EditorTheme.Accent : ControlPaint.Light(ink, 0.32f);
        Rectangle bounds = Rectangle.Inflate(row, -4, 0);
        const TextFormatFlags flags = TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis |
            TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine;
        FontStyle style = Font.Style | FontStyle.Bold;
        if (Focused && ShowFocusCues) style |= FontStyle.Underline;
        using (var emphasis = new Font(Font, style))
        using (var larger = new Font(Font.FontFamily, Font.Size * 1.09f, emphasis.Style, Font.Unit))
        {
            Font face = TextRenderer.MeasureText(graphics, label, larger, Size.Empty, flags).Width <= bounds.Width
                ? larger : emphasis;
            TextRenderer.DrawText(graphics, label, face, bounds, bright, flags);
        }
    }

    private void PaintRows(Graphics graphics)
    {
        Rectangle client = ClientRectangle;
        if (InheritSurface) EditorTheme.PaintInheritedSurface(this, graphics, client);
        else EditorTheme.PaintSurface(this, graphics, client, EditorTheme.Input);
        for (int i = Math.Max(0, TopIndex); i < Items.Count; i++)
        {
            Rectangle row = GetItemRectangle(i);
            if (row.Top >= client.Bottom) break;
            if (InheritSurface && GetSelected(i))
            {
                PaintSelectedChoice(graphics, row, GetItemText(Items[i]));
                continue;
            }
            if (GetSelected(i)) EditorTheme.PaintSurface(this, graphics, row, EditorTheme.Selected);
            Rectangle text = Rectangle.Inflate(row, -4, 0);
            TextRenderer.DrawText(graphics, GetItemText(Items[i]), Font, text, EditorTheme.Ink,
                TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            if (Focused && ShowFocusCues && i == SelectedIndex)
                ControlPaint.DrawFocusRectangle(graphics, row, EditorTheme.Ink, EditorTheme.Selected);
        }
    }

    protected override void WndProc(ref Message message)
    {
        const int paint = 0x000F, erase = 0x0014, printClient = 0x0318;
        if (message.Msg == erase)
        {
            message.Result = new IntPtr(1);
            return;
        }
        if (message.Msg == paint && message.WParam == IntPtr.Zero)
        {
            NativeControlPaint.Paint(ref message, device =>
            {
                if (ClientSize.Width <= 0 || ClientSize.Height <= 0) return;
                using (Graphics target = Graphics.FromHdc(device))
                using (BufferedGraphics frame = BufferedGraphicsManager.Current.Allocate(target, ClientRectangle))
                {
                    PaintRows(frame.Graphics);
                    frame.Render(target);
                }
            });
            return;
        }
        if (message.Msg == printClient && message.WParam != IntPtr.Zero)
        {
            using (Graphics graphics = Graphics.FromHdc(message.WParam)) PaintRows(graphics);
            return;
        }
        bool scroll = message.Msg == 0x0115 || message.Msg == 0x0114 || message.Msg == 0x020A ||
            message.Msg == 0x0100 || message.Msg == 0x0197;
        base.WndProc(ref message);
        if (scroll && IsHandleCreated && !IsDisposed) Invalidate();
    }
}

internal sealed class EditorTabs : TabControl
{
    private const int LeftButtonDown = 0x0201, LeftButtonUp = 0x0202, LeftButtonDoubleClick = 0x0203;
    private readonly bool showCloseButtons;
    private TabPage pressedClose, hoverClose;

    internal event Action<TabPage> CloseRequested;

    internal EditorTabs(bool showCloseButtons = false)
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
        this.showCloseButtons = showCloseButtons;
        Padding = new Point(showCloseButtons ? 21 : 11, 4);
        DoubleBuffered = true;
        ItemSize = new Size(0, 27);
    }

    internal TabPage AddPage(string title)
    {
        var page = new BufferedTabPage(title) { BackColor = EditorTheme.Surface, ForeColor = EditorTheme.Ink,
            UseVisualStyleBackColor = false, Padding = new Padding(4) };
        EditorTheme.ApplySurface(page, EditorTheme.Surface);
        TabPages.Add(page);
        return page;
    }

    protected override void OnPaint(PaintEventArgs paint)
    {
        EditorTheme.PaintSurface(this, paint.Graphics, paint.ClipRectangle, EditorTheme.Edge);
        for (int i = 0; i < TabCount; i++)
            DrawTab(paint.Graphics, GetTabRect(i), i);
    }

    protected override void OnSelectedIndexChanged(EventArgs e)
    {
        base.OnSelectedIndexChanged(e);
        Invalidate();
    }

    protected override void WndProc(ref Message message)
    {
        if (showCloseButtons && (message.Msg == LeftButtonDown || message.Msg == LeftButtonUp ||
            message.Msg == LeftButtonDoubleClick))
        {
            long coordinates = message.LParam.ToInt64();
            var point = new Point(unchecked((short)coordinates), unchecked((short)(coordinates >> 16)));
            TabPage target = CloseButtonAt(point);
            if (message.Msg != LeftButtonUp && target != null)
            {
                // Intercept the down message before the native tab control switches documents.
                pressedClose = target;
                SetCloseHover(target);
                Capture = true;
                InvalidateClose(target);
                return;
            }
            if (message.Msg == LeftButtonUp && pressedClose != null)
            {
                TabPage pressed = pressedClose;
                pressedClose = null;
                Capture = false;
                SetCloseHover(null);
                InvalidateClose(pressed);
                var close = CloseRequested;
                if (pressed == target && close != null) close(pressed);
                return;
            }
        }
        base.WndProc(ref message);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (showCloseButtons) SetCloseHover(CloseButtonAt(e.Location));
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        SetCloseHover(null);
        base.OnMouseLeave(e);
    }

    protected override void OnMouseCaptureChanged(EventArgs e)
    {
        base.OnMouseCaptureChanged(e);
        if (!Capture && pressedClose != null)
        {
            TabPage pressed = pressedClose;
            pressedClose = null;
            InvalidateClose(pressed);
        }
    }

    private Rectangle CloseButtonBounds(Rectangle tab)
    {
        int size = EditorUiLayout.Pixels(this, 18);
        return new Rectangle(tab.Right - size - EditorUiLayout.Pixels(this, 5), tab.Top + (tab.Height - size) / 2, size, size);
    }

    private TabPage CloseButtonAt(Point point)
    {
        if (!ClientRectangle.Contains(point)) return null;
        for (int i = 0; i < TabCount; i++)
            if (CloseButtonBounds(GetTabRect(i)).Contains(point)) return TabPages[i];
        return null;
    }

    private void SetCloseHover(TabPage page)
    {
        if (hoverClose == page) return;
        InvalidateClose(hoverClose);
        hoverClose = page;
        InvalidateClose(page);
    }

    private void InvalidateClose(TabPage page)
    {
        if (page == null) return;
        int index = TabPages.IndexOf(page);
        if (index >= 0) Invalidate(CloseButtonBounds(GetTabRect(index)));
    }

    private void DrawTab(Graphics graphics, Rectangle bounds, int index)
    {
        bool selected = index == SelectedIndex;
        EditorTheme.PaintSurface(this, graphics, bounds, selected ? EditorTheme.Surface : EditorTheme.Input);
        if (EditorTheme.Current.Glass)
            EditorTheme.GlassFrame(graphics, Rectangle.Inflate(bounds, -1, -1), selected, false, false);
        else if (selected)
            using (var accent = new SolidBrush(EditorTheme.Accent))
                graphics.FillRectangle(accent, bounds.X, bounds.Bottom - 2, bounds.Width, 2);
        Rectangle label = Rectangle.Inflate(bounds, -5, 0);
        if (showCloseButtons)
        {
            Rectangle button = CloseButtonBounds(bounds);
            label.Width = Math.Max(0, button.Left - label.Left - 3);
            DrawCloseButton(graphics, button, TabPages[index], selected);
        }
        TextRenderer.DrawText(graphics, TabPages[index].Text, Font, label,
            selected ? (EditorTheme.Current.Glass ? Color.White : EditorTheme.Ink) : EditorTheme.Muted,
            TextFormatFlags.VerticalCenter | TextFormatFlags.HorizontalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        if (Focused && selected)
            ControlPaint.DrawFocusRectangle(graphics, Rectangle.Inflate(bounds, -3, -3), EditorTheme.Muted, EditorTheme.Surface);
    }

    private void DrawCloseButton(Graphics graphics, Rectangle bounds, TabPage page, bool selected)
    {
        bool highlighted = hoverClose == page;
        if (highlighted)
            EditorTheme.PaintSurface(this, graphics, bounds, pressedClose == page ? EditorTheme.Selected : EditorTheme.Hover);

        int x = bounds.Left + bounds.Width / 2, y = bounds.Top + bounds.Height / 2;
        int arm = EditorUiLayout.Pixels(this, 3);
        using (var pen = new Pen(selected && !highlighted && EditorTheme.Current.Glass ? Color.White :
            selected || highlighted ? EditorTheme.Ink : EditorTheme.Muted, 1.4f * EditorUiLayout.ScaleOf(this)))
        {
            graphics.DrawLine(pen, x - arm, y - arm, x + arm, y + arm);
            graphics.DrawLine(pen, x - arm, y + arm, x + arm, y - arm);
        }
    }
}

internal sealed partial class SindriWindow
{
    internal sealed class ToolArtworkButton : ToolStripButton
    {
        private float artworkScale = 1f;
        private Color artworkColor = EditorTheme.Ink;
        private bool glass = EditorTheme.Current.Glass;
        internal ToolArtworkButton(string caption, Bitmap artwork) : base(caption, artwork) { }

        internal void RefreshArtworkColor() { ScaleArtwork(artworkScale); }

        internal void ScaleArtwork(float factor)
        {
            Color tint = EditorTheme.Ink;
            if (artworkScale == factor && artworkColor == tint && glass == EditorTheme.Current.Glass) return;
            glass = EditorTheme.Current.Glass;
            Bitmap next = EditorGlyph.Create((CanvasTool)Tag, factor);
            Image previous = Image;
            Image = next;
            artworkScale = factor;
            artworkColor = tint;
            if (previous != null) previous.Dispose();
        }

        protected override void OnPaint(PaintEventArgs paint)
        {
            base.OnPaint(paint);
            if (!Checked || !Enabled) return;
            Rectangle frame = Rectangle.Inflate(new Rectangle(Point.Empty, Size), -2, -2);
            int corner = Math.Max(4, (int)Math.Round(7 * artworkScale));
            using (var path = new GraphicsPath())
            using (var pen = new Pen(EditorTheme.Accent, 1.6f * artworkScale))
            {
                path.AddArc(frame.Left, frame.Top, corner, corner, 180, 90);
                path.AddArc(frame.Right - corner, frame.Top, corner, corner, 270, 90);
                path.AddArc(frame.Right - corner, frame.Bottom - corner, corner, corner, 0, 90);
                path.AddArc(frame.Left, frame.Bottom - corner, corner, corner, 90, 90);
                path.CloseFigure();
                SmoothingMode smoothing = paint.Graphics.SmoothingMode;
                paint.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                paint.Graphics.DrawPath(pen, path);
                paint.Graphics.SmoothingMode = smoothing;
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && Image != null) Image.Dispose();
            base.Dispose(disposing);
        }
    }

    private static class EditorGlyph
    {
        private static readonly Lazy<Bitmap> Artwork = new Lazy<Bitmap>(LoadArtwork);
        private static readonly Lazy<Bitmap> BlankToolTile = new Lazy<Bitmap>(LoadBlankToolTile);
        private static readonly int[] RowEdges = { 13, 140, 265, 388, 511, 632, 741, 851, 961, 1071, 1183, 1300, 1426 };

        private static Bitmap LoadArtwork()
        {
            Stream embedded = typeof(EditorGlyph).Assembly.GetManifestResourceStream("Sindri.ToolIcons.png");
            if (embedded != null)
                using (embedded)
                using (var decoded = new Bitmap(embedded)) return new Bitmap(decoded);

            string root = Environment.CurrentDirectory;
            string file = Path.Combine(root, ".sindri-checkout", "Tool Icons.png");
            if (!File.Exists(file)) file = Path.Combine(root, "Tool Icons.png");
            if (!File.Exists(file)) return null;
            using (var decoded = new Bitmap(file)) return new Bitmap(decoded);
        }

        private static Bitmap LoadBlankToolTile()
        {
            string root = Environment.CurrentDirectory;
            string relative = Path.Combine("assets", "ui-reference", "Tool Rail", "Blank.png");
            string file = Path.Combine(root, ".sindri-checkout", relative);
            if (!File.Exists(file)) file = Path.Combine(root, relative);
            if (!File.Exists(file)) return null;
            using (var decoded = new Bitmap(file)) return new Bitmap(decoded);
        }

        private static int ArtworkIndex(CanvasTool tool)
        {
            switch (tool)
            {
                case CanvasTool.Move: return 0;
                case CanvasTool.Rectangle: return 1;
                case CanvasTool.Ellipse: return 2;
                case CanvasTool.Lasso:
                case CanvasTool.MagneticLasso: return 3;
                case CanvasTool.PolygonLasso: return 4;
                case CanvasTool.Wand: return 5;
                case CanvasTool.Pencil: return 6;
                case CanvasTool.Brush: return 7;
                case CanvasTool.Eraser: return 8;
                case CanvasTool.Eyedropper: return 9;
                case CanvasTool.Bucket: return 10;
                case CanvasTool.Gradient: return 11;
                case CanvasTool.Line: return 12;
                case CanvasTool.RectangleShape: return 13;
                case CanvasTool.EllipseShape: return 14;
                case CanvasTool.Polygon: return 15;
                case CanvasTool.Text: return 16;
                case CanvasTool.CloneStamp: return 17;
                case CanvasTool.HealingBrush:
                case CanvasTool.SpotHealingBrush: return 18;
                case CanvasTool.Dodge: return 20;
                case CanvasTool.Burn: return 21;
                default: return -1;
            }
        }

        internal static Bitmap Create(CanvasTool tool, float factor = 1f)
        {
            int width = Math.Max(1, (int)Math.Round(39 * factor)), height = Math.Max(1, (int)Math.Round(36 * factor));
            if (EditorTheme.Current.Glass) return DrawVector(tool, width, height);
            if (tool == CanvasTool.Smudge || tool == CanvasTool.Slice || tool == CanvasTool.Crop) return DrawVector(tool, width, height, BlankToolTile.Value);
            Bitmap sheet = Artwork.Value;
            int index = ArtworkIndex(tool);
            if (sheet == null || sheet.Width < 691 || sheet.Height < 1426 || index < 0) return DrawVector(tool, width, height);

            int row = index / 2, x = index % 2 == 0 ? 394 : 548;
            var crop = new Rectangle(x, RowEdges[row], 143, RowEdges[row + 1] - RowEdges[row]);
            if (Math.Min((float)width / crop.Width, (float)height / crop.Height) > 1)
                return DrawVector(tool, width, height);
            using (var tile = sheet.Clone(crop, PixelFormat.Format32bppArgb))
            {
                if (tool == CanvasTool.Eraser)
                    using (var neutral = sheet.Clone(new Rectangle(548, crop.Y, crop.Width, crop.Height), PixelFormat.Format32bppArgb))
                        NeutralizeEraserFrame(tile, neutral);
                if (tool == CanvasTool.SpotHealingBrush) DrawSpotMarker(tile);
                if (tool == CanvasTool.MagneticLasso) DrawMagneticMarker(tile);
                TintAtlasGlyph(tile, EditorTheme.Ink);
                var result = new Bitmap(width, height, PixelFormat.Format32bppArgb);
                float scale = Math.Min((float)result.Width / tile.Width, (float)result.Height / tile.Height);
                var dest = new RectangleF((result.Width - tile.Width * scale) / 2, (result.Height - tile.Height * scale) / 2,
                    tile.Width * scale, tile.Height * scale);
                using (var graphics = Graphics.FromImage(result))
                {
                    graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    graphics.DrawImage(tile, dest);
                }
                return result;
            }
        }

        private static void TintAtlasGlyph(Bitmap tile, Color tint)
        {
            // The atlas bevels sit outside the central glyph region. Preserve their original stone artwork.
            var glyph = Rectangle.Inflate(new Rectangle(Point.Empty, tile.Size), -tile.Width / 7, -tile.Height / 7);
            int[] pixels = SelectionPixels.Read(tile, glyph);
            for (int i = 0; i < pixels.Length; i++)
            {
                int argb = pixels[i];
                if ((uint)argb >> 24 == 0) continue;
                int red = (argb >> 16) & 255, green = (argb >> 8) & 255, blue = argb & 255;
                int light = Math.Max(red, Math.Max(green, blue));
                // Keep the dark slate and the soft edges of each glyph while recoloring its light.
                int blend = Math.Min(64, light - 65);
                if (blend <= 0) continue;
                red += (light * tint.R / 255 - red) * blend / 64;
                green += (light * tint.G / 255 - green) * blend / 64;
                blue += (light * tint.B / 255 - blue) * blend / 64;
                pixels[i] = (argb & unchecked((int)0xff000000)) | (red << 16) | (green << 8) | blue;
            }
            SelectionPixels.Write(tile, glyph, pixels);
        }

        private static void DrawMagneticMarker(Bitmap tile)
        {
            using (var graphics = Graphics.FromImage(tile))
            using (var pen = new Pen(Color.White, 3.5f))
            {
                graphics.SmoothingMode = SmoothingMode.AntiAlias;
                pen.StartCap = pen.EndCap = LineCap.Round;
                pen.LineJoin = LineJoin.Round;
                Line(graphics, pen, 96, 27, 96, 38, 108, 38, 108, 27);
            }
        }

        private static void DrawSpotMarker(Bitmap tile)
        {
            using (var graphics = Graphics.FromImage(tile))
            using (var pen = new Pen(Color.White, 3.5f))
            {
                graphics.SmoothingMode = SmoothingMode.AntiAlias;
                pen.StartCap = pen.EndCap = LineCap.Round;
                graphics.DrawLine(pen, 104, 27, 116, 27);
                graphics.DrawLine(pen, 110, 21, 110, 33);
            }
        }

        private static void NeutralizeEraserFrame(Bitmap tile, Bitmap neutral)
        {
            // The supplied Eraser tile has a baked-in selected frame. Use its neighbor's neutral bevel.
            for (int y = 0; y < tile.Height; y++)
                for (int x = 0; x < tile.Width; x++)
                {
                    int edge = Math.Min(Math.Min(x, tile.Width - 1 - x), Math.Min(y, tile.Height - 1 - y));
                    if (edge < 22) { tile.SetPixel(x, y, neutral.GetPixel(x, y)); continue; }
                    Color pixel = tile.GetPixel(x, y);
                    if (pixel.A != 0)
                    {
                        // Remove the lighter selected fill without dimming the bright outline.
                        int light = Math.Max(pixel.R, Math.Max(pixel.G, pixel.B));
                        int dim = Math.Max(0, Math.Min(18, (140 - light) / 5));
                        pixel = Color.FromArgb(pixel.A, Math.Max(0, pixel.R - dim),
                            Math.Max(0, pixel.G - dim), Math.Max(0, pixel.B - dim));
                    }
                    if (edge < 28)
                    {
                        Color frame = neutral.GetPixel(x, y);
                        int blend = edge - 22;
                        pixel = Color.FromArgb((frame.A * (6 - blend) + pixel.A * blend) / 6,
                            (frame.R * (6 - blend) + pixel.R * blend) / 6,
                            (frame.G * (6 - blend) + pixel.G * blend) / 6,
                            (frame.B * (6 - blend) + pixel.B * blend) / 6);
                    }
                    tile.SetPixel(x, y, pixel);
                }
        }

        private static void DrawSmudgeHand(Graphics graphics, Pen pen)
        {
            using (var outline = new GraphicsPath())
            {
                outline.AddBezier(5.2f, 16.4f, 5.1f, 14.8f, 4.3f, 13.4f, 3.4f, 12.2f);
                outline.AddLine(3.4f, 12.2f, 2.5f, 10.9f);
                outline.AddBezier(2.5f, 10.9f, 1.5f, 9.5f, 3.1f, 8.3f, 4.1f, 9.3f);
                outline.AddLine(4.1f, 9.3f, 6, 11.1f);
                outline.AddLine(6, 11.1f, 6, 3.8f);
                outline.AddBezier(6, 3.8f, 6, 1.5f, 8.4f, 1.5f, 8.4f, 3.8f);
                outline.AddLine(8.4f, 3.8f, 8.4f, 7.6f);
                outline.AddBezier(8.4f, 7.6f, 8.9f, 6.7f, 10.5f, 6.8f, 10.9f, 7.8f);
                outline.AddBezier(10.9f, 7.8f, 11.6f, 7.1f, 12.7f, 7.5f, 13.1f, 8.5f);
                outline.AddBezier(13.1f, 8.5f, 14.3f, 7.9f, 15.6f, 8.7f, 15.6f, 10);
                outline.AddLine(15.6f, 10, 15.6f, 11.6f);
                outline.AddBezier(15.6f, 11.6f, 15.6f, 13.5f, 14.6f, 14.8f, 14.2f, 16.4f);
                outline.CloseFigure();
                graphics.DrawPath(pen, outline);
            }
            graphics.DrawLine(pen, 8.4f, 7.6f, 8.4f, 9.8f);
            graphics.DrawLine(pen, 10.9f, 7.8f, 10.9f, 10.1f);
            graphics.DrawLine(pen, 13.1f, 8.5f, 13.1f, 10.4f);
        }

        private static Bitmap DrawVector(CanvasTool tool, int width, int height, Bitmap tile = null)
        {
            var icon = new Bitmap(width, height, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(icon))
            using (var host = new Panel { ClientSize = icon.Size })
            using (var pen = new Pen(EditorTheme.Ink, 1.4f))
            {
                if (tile != null && width <= tile.Width && height <= tile.Height)
                {
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.DrawImage(tile, new Rectangle(0, 0, width, height));
                }
                else SlateFrame.Draw(host, g, new Rectangle(1, 1, width - 2, height - 2), false, EditorTheme.Canvas, null);
                float unit = Math.Min(width, height) / (tool == CanvasTool.Smudge ? 27f : 30f);
                g.TranslateTransform((width - 18 * unit) / 2, (height - 18 * unit) / 2);
                g.ScaleTransform(unit, unit);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                pen.LineJoin = LineJoin.Round;
                pen.StartCap = pen.EndCap = LineCap.Round;
                switch (tool)
                {
                    case CanvasTool.Crop:
                        pen.Width = .8f;
                        g.DrawLines(pen, new[] { new Point(5, 2), new Point(5, 13), new Point(16, 13) });
                        g.DrawLines(pen, new[] { new Point(2, 5), new Point(13, 5), new Point(13, 16) });
                        break;
                    case CanvasTool.Slice:
                        pen.Width = .75f;
                        g.DrawRectangle(pen, 3, 4, 12, 10);
                        Line(g, pen, 8, 4, 8, 14);
                        Line(g, pen, 8, 9, 15, 9);
                        break;
                    case CanvasTool.Rectangle:
                    case CanvasTool.Ellipse:
                        pen.DashStyle = DashStyle.Dash;
                        if (tool == CanvasTool.Rectangle) g.DrawRectangle(pen, 3, 4, 12, 10);
                        else g.DrawEllipse(pen, 3, 4, 12, 10);
                        break;
                    case CanvasTool.Lasso:
                        g.DrawBezier(pen, 9, 14, -4, 10, 5, 0, 12, 4);
                        g.DrawBezier(pen, 12, 4, 22, 8, 11, 16, 5, 12);
                        Line(g, pen, 5, 12, 4, 16);
                        break;
                    case CanvasTool.PolygonLasso:
                        Line(g, pen, 3, 14, 3, 7, 10, 3, 15, 8, 13, 13, 6, 12, 3, 14);
                        break;
                    case CanvasTool.MagneticLasso:
                        g.DrawArc(pen, 2, 2, 13, 11, 0, 325);
                        Line(g, pen, 12, 9, 12, 15, 16, 15, 16, 9);
                        break;
                    case CanvasTool.Wand:
                        Line(g, pen, 3, 15, 12, 6);
                        Line(g, pen, 13, 2, 13, 5);
                        Line(g, pen, 15, 6, 17, 6);
                        Line(g, pen, 8, 4, 10, 5);
                        break;
                    case CanvasTool.Move:
                        Line(g, pen, 9, 2, 9, 16);
                        Line(g, pen, 2, 9, 16, 9);
                        Line(g, pen, 6, 5, 9, 2, 12, 5);
                        Line(g, pen, 6, 13, 9, 16, 12, 13);
                        Line(g, pen, 5, 6, 2, 9, 5, 12);
                        Line(g, pen, 13, 6, 16, 9, 13, 12);
                        break;
                    case CanvasTool.Brush:
                        Line(g, pen, 6, 10, 13, 3, 16, 2, 15, 5, 9, 13);
                        g.DrawBezier(pen, 9, 13, 7, 18, 2, 13, 2, 16);
                        g.DrawBezier(pen, 2, 16, 4, 13, 3, 9, 6, 10);
                        break;
                    case CanvasTool.Pencil:
                        Line(g, pen, 3, 15, 4, 11, 13, 2, 16, 5, 7, 14, 3, 15);
                        Line(g, pen, 11, 4, 14, 7);
                        break;
                    case CanvasTool.Eraser:
                        Line(g, pen, 7, 15, 2, 10, 10, 2, 15, 7, 8, 15, 16, 15);
                        Line(g, pen, 5, 7, 11, 12);
                        break;
                    case CanvasTool.Eyedropper:
                        Line(g, pen, 2, 16, 3, 12, 10, 5, 12, 2, 16, 6, 13, 8, 6, 15, 2, 16);
                        Line(g, pen, 8, 4, 14, 10);
                        break;
                    case CanvasTool.Bucket:
                        Line(g, pen, 3, 9, 9, 3, 15, 9, 9, 15, 3, 9, 14, 9);
                        Line(g, pen, 6, 2, 10, 6);
                        g.DrawEllipse(pen, 14, 12, 2, 3);
                        break;
                    case CanvasTool.Gradient:
                        using (var fill = new LinearGradientBrush(new Rectangle(2, 4, 14, 10), EditorTheme.Ink, Color.Transparent, 0f))
                            g.FillRectangle(fill, 2, 4, 14, 10);
                        g.DrawRectangle(pen, 2, 4, 14, 10);
                        break;
                    case CanvasTool.Line: Line(g, pen, 3, 15, 15, 3); break;
                    case CanvasTool.RectangleShape: g.DrawRectangle(pen, 3, 4, 12, 10); break;
                    case CanvasTool.EllipseShape: g.DrawEllipse(pen, 3, 4, 12, 10); break;
                    case CanvasTool.Polygon: Line(g, pen, 9, 3, 16, 8, 13, 15, 5, 15, 2, 8, 9, 3); break;
                    case CanvasTool.Text:
                        Line(g, pen, 4, 5, 4, 3, 14, 3, 14, 5);
                        Line(g, pen, 9, 3, 9, 15);
                        Line(g, pen, 6, 15, 12, 15);
                        break;
                    case CanvasTool.CloneStamp:
                        g.DrawEllipse(pen, 6, 2, 6, 6);
                        Line(g, pen, 7, 8, 7, 10, 3, 11, 3, 15, 15, 15, 15, 11, 11, 10, 11, 8);
                        break;
                    case CanvasTool.SpotHealingBrush:
                        pen.Width = 1f;
                        Line(g, pen, 2, 12, 9, 5, 13, 9, 6, 16, 2, 12);
                        Line(g, pen, 5, 9, 9, 13);
                        Line(g, pen, 8, 6, 12, 10);
                        Line(g, pen, 14, 1, 14, 5);
                        Line(g, pen, 12, 3, 16, 3);
                        break;
                    case CanvasTool.HealingBrush:
                        Line(g, pen, 2, 12, 12, 2, 16, 6, 6, 16, 2, 12);
                        Line(g, pen, 6, 8, 10, 12);
                        Line(g, pen, 8, 6, 12, 10);
                        break;
                    case CanvasTool.Smudge:
                        pen.Width = .68f;
                        DrawSmudgeHand(g, pen);
                        break;
                    case CanvasTool.Dodge:
                        g.DrawEllipse(pen, 3, 3, 8, 8);
                        Line(g, pen, 10, 10, 15, 15);
                        break;
                    case CanvasTool.Burn:
                        g.DrawBezier(pen, 8, 16, 1, 15, 3, 9, 7, 6);
                        g.DrawBezier(pen, 7, 6, 8, 10, 12, 6, 10, 2);
                        g.DrawBezier(pen, 10, 2, 20, 13, 13, 17, 8, 16);
                        break;
                }
            }
            return icon;
        }

        private static void Line(Graphics g, Pen pen, params int[] coordinates)
        {
            var points = new Point[coordinates.Length / 2];
            for (int i = 0; i < points.Length; i++)
                points[i] = new Point(coordinates[i * 2], coordinates[i * 2 + 1]);
            g.DrawLines(pen, points);
        }
    }
}

// Layered Photoshop documents. The layout follows Adobe's published file format specification.
internal sealed class PsdFile : IDisposable
{
    internal const string Filter = "Photoshop document|*.psd";
    internal const int FilterIndex = TextProject.FilterIndex + 1;
    private const int LongestSide = 30000;
    private static readonly string[] BlendKeys = { "norm", "mul ", "scrn", "over", "dark", "lite", "diff", "lddg", "sLit" };

    internal Size Size;
    internal readonly List<EditorLayer> Layers = new List<EditorLayer>();
    // What the file contains that Sindri can only show in a simpler form.
    internal readonly List<string> Simplified = new List<string>();

    internal static bool IsPsd(string path)
    {
        return string.Equals(Path.GetExtension(path), ".psd", StringComparison.OrdinalIgnoreCase);
    }

    // The large format can be opened, but not written.
    internal static bool Opens(string path)
    {
        return IsPsd(path) || string.Equals(Path.GetExtension(path), ".psb", StringComparison.OrdinalIgnoreCase);
    }

    public void Dispose() { foreach (EditorLayer layer in Layers) layer.Dispose(); Layers.Clear(); }

    // ---- Saving ----

    private sealed class Record
    {
        internal string Name = "", Blend = "norm";
        internal Rectangle Area, MaskArea;
        internal int Opacity = 255, Flags, Section = -1, Fill = 255, MaskDefault = 255, MaskFlags;
        internal bool Locked, Clipped, HasMask;
        internal readonly List<short> Ids = new List<short>();
        internal readonly List<byte[]> Planes = new List<byte[]>();
        internal readonly List<int> Lengths = new List<int>();
        internal readonly HashSet<string> Blocks = new HashSet<string>();
        internal Color? Solid;
        internal Dictionary<string, object> Gradient;
        internal int VectorAt, VectorLength;
    }

    private sealed class Output : IDisposable
    {
        private readonly Stream stream;
        internal Output(Stream stream) { this.stream = stream; }
        internal void Bytes(byte[] value) { stream.Write(value, 0, value.Length); }
        internal void Byte(int value) { stream.WriteByte((byte)value); }
        internal void Short(int value) { Byte(value >> 8); Byte(value); }
        internal void Int(int value) { Short(value >> 16); Short(value); }
        internal void Tag(string value) { foreach (char c in value) Byte(c); }
        internal void Area(Rectangle area) { Int(area.Top); Int(area.Left); Int(area.Bottom); Int(area.Right); }
        internal void Text(string value) { foreach (char c in value) Short(c); }
        public void Dispose() { stream.Dispose(); }
    }

    internal static void Save(string path, Size size, List<EditorLayer> layers)
    {
        if (size.Width > LongestSide || size.Height > LongestSide)
            throw new InvalidDataException("A Photoshop document can be at most 30,000 pixels wide or high. Save as a Sindri project instead.");
        ImageFiles.WriteAtomically(path, temporary =>
        {
            using (var output = new Output(new BufferedStream(File.Create(temporary), 1 << 16)))
            using (Bitmap merged = LayerCompositor.Render(size, layers))
            {
                int[] pixels = SelectionPixels.Read(merged, new Rectangle(Point.Empty, size));
                bool transparent = Array.Exists(pixels, pixel => (uint)pixel >> 24 != 255);
                output.Tag("8BPS"); output.Short(1); output.Bytes(new byte[6]);
                output.Short(transparent ? 4 : 3);
                output.Int(size.Height); output.Int(size.Width); output.Short(8); output.Short(3);
                output.Int(0);
                WriteResources(output);
                byte[] info = LayerInfo(size, layers, transparent);
                output.Int(checked(info.Length + 8));
                output.Int(info.Length); output.Bytes(info);
                output.Int(0);
                WriteMerged(output, pixels, size, transparent);
            }
            if (new FileInfo(temporary).Length > int.MaxValue)
                throw new InvalidDataException("This picture is too large for a Photoshop document. Save as a Sindri project instead.");
        });
    }

    private static void WriteResources(Output output)
    {
        // Tell readers that the merged picture at the end of the file is a real one.
        const string name = "Sindri";
        int length = 4 + 1 + 2 * (4 + 2 * name.Length) + 4;
        output.Int(12 + length + length % 2);
        output.Tag("8BIM"); output.Short(1057); output.Short(0); output.Int(length);
        output.Int(1); output.Byte(1);
        for (int i = 0; i < 2; i++) { output.Int(name.Length); output.Text(name); }
        output.Int(1);
        if (length % 2 != 0) output.Byte(0);
    }

    private static byte[] LayerInfo(Size size, List<EditorLayer> layers, bool transparent)
    {
        var records = new List<Record>();
        AddRecords(records, size, layers);
        if (records.Count > short.MaxValue) throw new InvalidDataException("There are too many layers for a Photoshop document.");
        var stream = new MemoryStream();
        using (var output = new Output(stream))
        {
            // A negative count marks the fourth merged channel as transparency.
            output.Short(transparent ? -records.Count : records.Count);
            foreach (Record record in records) WriteRecord(output, record);
            foreach (Record record in records)
                foreach (byte[] plane in record.Planes) output.Bytes(plane);
            while (stream.Length % 4 != 0) output.Byte(0);
            return stream.ToArray();
        }
    }

    // Layers are stored from the bottom up. A hidden marker below the first child closes a group.
    private static void AddRecords(List<Record> records, Size size, List<EditorLayer> layers)
    {
        foreach (EditorLayer layer in layers)
        {
            var record = new Record {
                Name = layer.Name, Blend = BlendKeys[(int)layer.Blend], Locked = layer.Locked,
                Opacity = (layer.Opacity * 255 + 50) / 100, Flags = layer.Visible ? 8 : 10
            };
            if (layer.IsGroup)
            {
                var end = new Record { Name = "</Layer group>", Section = 3, Flags = 10 };
                AddPixels(end, null, Point.Empty);
                records.Add(end);
                AddRecords(records, size, layer.Children);
                record.Section = 1;
                AddPixels(record, null, Point.Empty);
            }
            else if (layer.Text != null)
                using (Bitmap text = LayerCompositor.Render(size, new[] { new EditorLayer("") { Text = layer.Text } }))
                    AddPixels(record, text, Point.Empty);
            else if (layer.OverflowRaster != null)
            {
                Point location;
                using (Bitmap whole = layer.CaptureUnclippedRaster(new Rectangle(Point.Empty, size), out location))
                    AddPixels(record, whole, location);
            }
            else AddPixels(record, layer.Raster, Point.Empty);
            if (layer.Mask != null) AddMask(record, layer, size);
            records.Add(record);
        }
    }

    private static void AddPixels(Record record, Bitmap bitmap, Point location)
    {
        Rectangle area = bitmap == null ? Rectangle.Empty : SindriWindow.LayerAlphaBounds(bitmap);
        int[] pixels = area.IsEmpty ? new int[0] : SelectionPixels.Read(bitmap, area);
        var planes = new byte[4][];
        System.Threading.Tasks.Parallel.For(0, 4, i => { planes[i] = Compress(Plane(pixels, 24 - 8 * i), area.Width, area.Height); });
        for (int i = 0; i < 4; i++) { record.Ids.Add((short)(i - 1)); record.Planes.Add(planes[i]); }
        if (area.IsEmpty) return;
        area.Offset(location);
        record.Area = area;
    }

    private static void AddMask(Record record, EditorLayer layer, Size size)
    {
        var canvas = new Rectangle(Point.Empty, size);
        Rectangle area = canvas;
        int[] pixels = SelectionPixels.Read(layer.Mask, canvas);
        if (layer.OverflowMask != null)
        {
            // Within the canvas, the live mask takes precedence over the stored one.
            var stored = new Rectangle(layer.OverflowMaskLocation, layer.OverflowMask.Size);
            area = Rectangle.Union(canvas, stored);
            using (var whole = new Bitmap(area.Width, area.Height, PixelFormat.Format32bppArgb))
            {
                using (Graphics graphics = Graphics.FromImage(whole)) graphics.Clear(Color.White);
                SelectionPixels.Write(whole, new Rectangle(stored.X - area.X, stored.Y - area.Y, stored.Width, stored.Height),
                    SelectionPixels.Read(layer.OverflowMask, new Rectangle(Point.Empty, stored.Size)));
                SelectionPixels.Write(whole, new Rectangle(-area.X, -area.Y, size.Width, size.Height), pixels);
                pixels = SelectionPixels.Read(whole, new Rectangle(Point.Empty, area.Size));
            }
        }
        var plane = new byte[pixels.Length];
        for (int i = 0; i < plane.Length; i++) plane[i] = Reveal(pixels[i]);
        record.HasMask = true;
        record.MaskArea = area;
        record.Ids.Add(-2);
        record.Planes.Add(Compress(plane, area.Width, area.Height));
    }

    private static byte Reveal(int mask)
    {
        return (byte)Math.Round(((uint)mask >> 24) * (.2126 * ((mask >> 16) & 255) + .7152 * ((mask >> 8) & 255) + .0722 * (mask & 255)) / 255);
    }

    private static void WriteRecord(Output output, Record record)
    {
        output.Area(record.Area);
        output.Short(record.Ids.Count);
        for (int i = 0; i < record.Ids.Count; i++) { output.Short(record.Ids[i]); output.Int(record.Planes[i].Length); }
        output.Tag("8BIM"); output.Tag(record.Blend);
        output.Byte(record.Opacity); output.Byte(0); output.Byte(record.Flags); output.Byte(0);

        string name = record.Name.Length > 255 ? record.Name.Substring(0, 255) : record.Name;
        int shortName = (1 + name.Length + 3) / 4 * 4, longName = (4 + 2 * name.Length + 3) / 4 * 4;
        output.Int((record.HasMask ? 24 : 4) + 4 + shortName + 12 + longName + (record.Section < 0 ? 0 : 24) + (record.Locked ? 16 : 0));
        output.Int(record.HasMask ? 20 : 0);
        if (record.HasMask) { output.Area(record.MaskArea); output.Byte(255); output.Byte(0); output.Short(0); }
        output.Int(0);
        output.Byte(name.Length);
        foreach (char c in name) output.Byte(c < 127 ? c : '_');
        output.Bytes(new byte[shortName - 1 - name.Length]);
        output.Tag("8BIMluni"); output.Int(longName); output.Int(name.Length); output.Text(name);
        output.Bytes(new byte[longName - 4 - 2 * name.Length]);
        if (record.Section >= 0)
        {
            output.Tag("8BIMlsct"); output.Int(12); output.Int(record.Section);
            output.Tag("8BIM"); output.Tag(record.Blend);
        }
        if (record.Locked) { output.Tag("8BIMlspf"); output.Int(4); output.Int(unchecked((int)0x80000007)); }
    }

    private static void WriteMerged(Output output, int[] pixels, Size size, bool transparent)
    {
        // Photoshop keeps the merged picture on white, with its transparency beside it.
        if (transparent)
            for (int i = 0; i < pixels.Length; i++) pixels[i] = OnWhite(pixels[i]);
        int channels = transparent ? 4 : 3;
        var counts = new byte[channels][];
        var rows = new byte[channels][];
        System.Threading.Tasks.Parallel.For(0, channels, i =>
        {
            rows[i] = PackRows(Plane(pixels, i == 3 ? 24 : 16 - 8 * i), size.Width, size.Height, out counts[i]);
        });
        output.Short(1);
        foreach (byte[] count in counts) output.Bytes(count);
        foreach (byte[] row in rows) output.Bytes(row);
    }

    private static int OnWhite(int pixel)
    {
        int alpha = (int)((uint)pixel >> 24), result = alpha << 24;
        for (int shift = 0; shift <= 16; shift += 8)
            result |= (255 - alpha + (((pixel >> shift) & 255) * alpha + 127) / 255) << shift;
        return result;
    }

    private static int OffWhite(int pixel)
    {
        int alpha = (int)((uint)pixel >> 24), result = alpha << 24;
        if (alpha == 0) return 0;
        for (int shift = 0; shift <= 16; shift += 8)
            result |= Math.Min(255, Math.Max(0, (((pixel >> shift) & 255) - 255 + alpha) * 255 + alpha / 2) / alpha) << shift;
        return result;
    }

    private static byte[] Plane(int[] pixels, int shift)
    {
        var plane = new byte[pixels.Length];
        for (int i = 0; i < plane.Length; i++) plane[i] = (byte)(pixels[i] >> shift);
        return plane;
    }

    private static byte[] Compress(byte[] plane, int width, int height)
    {
        if (plane.Length == 0) return new byte[2];
        byte[] counts, rows = PackRows(plane, width, height, out counts);
        var result = new byte[2 + counts.Length + rows.Length];
        result[1] = 1;
        counts.CopyTo(result, 2);
        rows.CopyTo(result, 2 + counts.Length);
        return result;
    }

    // PackBits: a count of 0 to 127 precedes literal bytes, a negative one precedes a repeated byte.
    private static byte[] PackRows(byte[] plane, int width, int height, out byte[] counts)
    {
        counts = new byte[2 * height];
        // Literal bytes need at most one count for every 128.
        var row = new byte[width + width / 128 + 2];
        using (var packed = new MemoryStream(plane.Length / 2 + 256))
        {
            for (int y = 0; y < height; y++)
            {
                int at = y * width, end = at + width, used = 0;
                while (at < end)
                {
                    int run = 1;
                    byte value = plane[at];
                    while (run < 128 && at + run < end && plane[at + run] == value) run++;
                    if (run > 1)
                    {
                        row[used++] = (byte)(257 - run);
                        row[used++] = value;
                        at += run;
                        continue;
                    }
                    int stop = at + 1;
                    while (stop < end && stop - at < 128 &&
                        (stop + 2 >= end || plane[stop] != plane[stop + 1] || plane[stop] != plane[stop + 2])) stop++;
                    row[used++] = (byte)(stop - at - 1);
                    Buffer.BlockCopy(plane, at, row, used, stop - at);
                    used += stop - at;
                    at = stop;
                }
                packed.Write(row, 0, used);
                counts[2 * y] = (byte)(used >> 8);
                counts[2 * y + 1] = (byte)used;
            }
            return packed.ToArray();
        }
    }

    // ---- Opening ----

    private sealed class Input
    {
        internal readonly byte[] Data;
        internal int Position;
        // Large documents (PSB) store some lengths in eight bytes instead of four.
        internal bool Large;
        internal Input(byte[] data) { Data = data; }
        internal int Length()
        {
            if (Large && Int() != 0) throw Damaged();
            return Int();
        }

        // Every length in the file passes through here before it is used.
        internal int Take(int count)
        {
            if (count < 0 || count > Data.Length - Position) throw Damaged();
            int start = Position;
            Position += count;
            return start;
        }
        internal int Byte() { return Data[Take(1)]; }
        internal int Short() { int at = Take(2); return (short)(Data[at] << 8 | Data[at + 1]); }
        internal int Int() { return Short() << 16 | (ushort)Short(); }
        internal string Tag() { int at = Take(4); return Latin(at, 4); }
        internal string Latin(int at, int count)
        {
            var text = new char[count];
            for (int i = 0; i < count; i++) text[i] = (char)Data[at + i];
            return new string(text);
        }
        internal string Text()
        {
            int count = Int();
            if (count < 0 || count > (Data.Length - Position) / 2) throw Damaged();
            var text = new char[count];
            for (int i = 0; i < count; i++) text[i] = (char)Short();
            return new string(text).TrimEnd('\0');
        }
        internal double Double()
        {
            int at = Take(8);
            var number = new byte[8];
            for (int i = 0; i < 8; i++) number[7 - i] = Data[at + i];
            return BitConverter.ToDouble(number, 0);
        }
        internal int End(int length) { Take(length); int end = Position; Position -= length; return end; }
        internal Rectangle Area()
        {
            int top = Int(), left = Int(), bottom = Int(), right = Int();
            if (Math.Abs((long)top) > 1000000 || Math.Abs((long)left) > 1000000 || Math.Abs((long)bottom) > 1000000 || Math.Abs((long)right) > 1000000)
                throw Damaged();
            return right <= left || bottom <= top ? Rectangle.Empty : Rectangle.FromLTRB(left, top, right, bottom);
        }
    }

    private static InvalidDataException Damaged()
    {
        return new InvalidDataException("This Photoshop document is damaged or incomplete.");
    }

    private int depth, mode;
    private Input document;
    private byte[] palette;

    internal static PsdFile Open(string path)
    {
        var result = new PsdFile();
        try { result.ReadFile(path, false); return result; }
        catch { result.Dispose(); throw; }
    }

    // One flat picture, for commands that place a file as a single layer.
    internal static Bitmap OpenFlat(string path)
    {
        using (var file = new PsdFile())
        {
            file.ReadFile(path, true);
            return LayerCompositor.Render(file.Size, file.Layers);
        }
    }

    private void ReadFile(string path, bool flat)
    {
        try { Read(new Input(File.ReadAllBytes(path)), flat); }
        catch (AggregateException error)
        {
            // A worker found the problem. Report its reason.
            var damage = error.Flatten().InnerExceptions[0] as InvalidDataException;
            if (damage == null) throw;
            throw new InvalidDataException(damage.Message, error);
        }
    }

    private void Note(string feature) { if (!Simplified.Contains(feature)) Simplified.Add(feature); }

    private void Read(Input input, bool flat)
    {
        if (input.Tag() != "8BPS") throw new InvalidDataException("This is not a Photoshop document.");
        document = input;
        int version = input.Short();
        if (version != 1 && version != 2) throw Damaged();
        input.Large = version == 2;
        if (input.Large) Note("the large document format (PSB), which can only be saved as PSD or a Sindri project");
        input.Take(6);
        int channels = input.Short(), height = input.Int(), width = input.Int();
        depth = input.Short(); mode = input.Short();
        Size = new Size(width, height);
        RasterTransform.Validate(Size);
        if (channels < 1 || channels > 56) throw Damaged();
        if (depth != 8 && depth != 16 && depth != 32 || mode != 1 && mode != 2 && mode != 3 && mode != 4 && mode != 8 && mode != 9)
            throw new InvalidDataException("This Photoshop document uses a color format that Sindri cannot open. Convert it to 8-bit RGB in Photoshop first.");
        if (depth != 8) Note(depth + "-bit color");
        if (mode == 9) Note("Lab colors");
        if (mode == 4) Note("CMYK colors");
        int length = input.Int(), at = input.Take(length);
        if (mode == 2)
        {
            if (length < 768) throw Damaged();
            palette = new byte[768];
            Array.Copy(input.Data, at, palette, 0, 768);
        }

        bool realMerged = ReadResources(input);
        int end = input.End(input.Length());
        bool transparency = false;
        List<Record> records = null;
        if (end > input.Position)
        {
            length = input.Length();
            int infoEnd = input.End(length);
            if (length > 0) records = ReadRecords(input, infoEnd, out transparency);
            input.Position = infoEnd;
            if (end - input.Position >= 4) input.Take(input.Int());
            // Photoshop keeps the layers of a 16-bit picture in a block of their own.
            while (records == null && end - input.Position >= 12)
            {
                input.Tag();
                string key = input.Tag();
                length = LongBlocks.Contains(key) ? input.Length() : input.Int();
                int blockEnd = input.End(length);
                if (key == "Lr16" || key == "Lr32" || key == "Layr") records = ReadRecords(input, blockEnd, out transparency);
                input.Position = blockEnd + Math.Min(end - blockEnd, (4 - length % 4) % 4);
            }
        }
        input.Position = end;
        if (records != null && !(flat && realMerged)) BuildLayers(records);
        if (Layers.Count == 0) ReadMerged(input, channels, transparency);
    }

    private bool ReadResources(Input input)
    {
        bool merged = false;
        int end = input.End(input.Int());
        while (end - input.Position >= 12)
        {
            input.Tag();
            int id = input.Short(), name = input.Byte();
            input.Take(name + (name + 1) % 2);
            int length = input.Int(), at = input.Take(length);
            if (length % 2 != 0 && input.Position < end) input.Take(1);
            if (id == 1057 && length > 4) merged = input.Data[at + 4] != 0;
            if (id == 1039 && input.Latin(at, Math.Min(length, 4096)).Replace("\0", "").IndexOf("sRGB", StringComparison.OrdinalIgnoreCase) < 0)
                Note("the color profile");
        }
        input.Position = end;
        return merged;
    }

    private List<Record> ReadRecords(Input input, int end, out bool transparency)
    {
        int count = input.Short();
        transparency = count < 0;
        var records = new List<Record>();
        for (int i = Math.Abs(count); i > 0; i--) records.Add(ReadRecord(input));
        foreach (Record record in records)
            foreach (int length in record.Lengths)
            {
                int start = input.Take(length);
                var plane = new byte[length];
                Array.Copy(input.Data, start, plane, 0, length);
                record.Planes.Add(plane);
            }
        if (input.Position > end) throw Damaged();
        return records;
    }

    private static Record ReadRecord(Input input)
    {
        var record = new Record { Area = input.Area() };
        int channels = input.Short();
        if (channels < 0 || channels > 60) throw Damaged();
        for (int i = 0; i < channels; i++) { record.Ids.Add((short)input.Short()); record.Lengths.Add(input.Length()); }
        input.Tag();
        record.Blend = input.Tag();
        record.Opacity = input.Byte();
        record.Clipped = input.Byte() != 0;
        record.Flags = input.Byte();
        input.Take(1);
        int end = input.End(input.Int());

        int maskEnd = input.End(input.Int());
        if (maskEnd - input.Position >= 18)
        {
            record.HasMask = true;
            record.MaskArea = input.Area();
            record.MaskDefault = input.Byte();
            record.MaskFlags = input.Byte();
            if ((record.MaskFlags & 16) != 0 && maskEnd > input.Position)
            {
                // Full density without feathering is an ordinary mask.
                int parts = input.Byte();
                bool plain = (parts & 12) == 0 && ((parts & 1) == 0 || input.Byte() == 255);
                if (plain && (parts & 2) != 0) plain = input.Int() == 0 & input.Int() == 0;
                if (plain) record.MaskFlags &= ~16;
            }
        }
        input.Position = maskEnd;
        input.Take(input.Int());
        int name = input.Byte();
        record.Name = input.Latin(input.Take(name), name);
        input.Take((4 - (name + 1) % 4) % 4);
        while (end - input.Position >= 12)
        {
            string signature = input.Tag();
            // Some programs pad these blocks and others do not.
            for (int i = 0; i < 3 && signature != "8BIM" && signature != "8B64"; i++) { input.Position -= 3; signature = input.Tag(); }
            if (signature != "8BIM" && signature != "8B64") break;
            string key = input.Tag();
            int length = LongBlocks.Contains(key) ? input.Length() : input.Int(), blockEnd = input.End(length);
            record.Blocks.Add(key);
            if (key == "luni") record.Name = input.Text();
            else if ((key == "lsct" || key == "lsdk") && length >= 4)
            {
                record.Section = input.Int();
                if (length >= 12) { input.Tag(); record.Blend = input.Tag(); }
            }
            else if (key == "lspf" && length >= 4) { int locks = input.Int(); record.Locked = locks < 0 || (locks & 7) == 7; }
            else if (key == "iOpa" && length >= 1) record.Fill = input.Byte();
            else if (key == "SoCo") record.Solid = SolidColor(ReadFill(input));
            else if (key == "GdFl") record.Gradient = ReadFill(input);
            else if (key == "vmsk" || key == "vsms") { record.VectorAt = input.Position; record.VectorLength = length; }
            input.Position = blockEnd;
        }
        input.Position = end;
        return record;
    }

    private static readonly HashSet<string> LongBlocks = new HashSet<string> { "LMsk", "Lr16", "Lr32", "Layr", "Mt16", "Mt32", "Mtrn",
        "Alph", "FMsk", "lnk2", "FEid", "FXid", "PxSD" };

    // Fill layers describe themselves with named values.
    private static Dictionary<string, object> ReadFill(Input input)
    {
        try { input.Int(); return Values(input, 0); }
        catch (InvalidDataException) { return null; }
    }

    private static string Name(Input input)
    {
        int length = input.Int();
        if (length == 0) length = 4;
        return input.Latin(input.Take(length), length);
    }

    private static Dictionary<string, object> Values(Input input, int level)
    {
        if (level > 20) throw Damaged();
        var values = new Dictionary<string, object>();
        input.Text();
        Name(input);
        for (int count = input.Int(); count > 0; count--)
        {
            string key = Name(input);
            values[key] = Value(input, level);
        }
        return values;
    }

    private static object Value(Input input, int level)
    {
        switch (input.Tag())
        {
            case "Objc": case "GlbO": return Values(input, level + 1);
            case "VlLs":
                var list = new List<object>();
                for (int count = input.Int(); count > 0; count--) list.Add(Value(input, level + 1));
                return list;
            case "doub": return input.Double();
            case "UntF": input.Tag(); return input.Double();
            case "long": return (double)input.Int();
            case "bool": return input.Byte() != 0;
            case "TEXT": return input.Text();
            case "enum": Name(input); return Name(input);
            case "comp": input.Take(8); return null;
            case "type": case "GlbC": input.Text(); return Name(input);
            case "tdta": case "alis": input.Take(input.Int()); return null;
            default: throw Damaged();
        }
    }

    private static T Get<T>(Dictionary<string, object> values, string key, T missing)
    {
        object value;
        return values != null && values.TryGetValue(key, out value) && value is T ? (T)value : missing;
    }

    private static Color? SolidColor(Dictionary<string, object> fill)
    {
        var color = Get<Dictionary<string, object>>(fill, "Clr ", null);
        double red = Get(color, "Rd  ", -1.0), green = Get(color, "Grn ", -1.0), blue = Get(color, "Bl  ", -1.0);
        if (!(red >= 0 && red <= 255 && green >= 0 && green <= 255 && blue >= 0 && blue <= 255)) return null;
        return Color.FromArgb((int)Math.Round(red), (int)Math.Round(green), (int)Math.Round(blue));
    }

    private bool PaintGradient(Bitmap target, Record record, RectangleF area)
    {
        Dictionary<string, object> fill = record.Gradient, gradient = Get<Dictionary<string, object>>(fill, "Grad", null);
        var colors = new List<GradientStop>();
        foreach (object item in Get(gradient, "Clrs", new List<object>()))
        {
            Color? color = SolidColor(item as Dictionary<string, object>);
            if (!color.HasValue) return false;
            colors.Add(new GradientStop(Get(item as Dictionary<string, object>, "Lctn", 0.0) / 4096, color.Value));
        }
        if (colors.Count == 0) return false;
        var opacities = new List<GradientStop>();
        foreach (object item in Get(gradient, "Trns", new List<object>()))
        {
            double opacity = Get(item as Dictionary<string, object>, "Opct", 100.0);
            opacities.Add(new GradientStop(Get(item as Dictionary<string, object>, "Lctn", 0.0) / 4096,
                Color.FromArgb(PickerColor.Byte(opacity * 2.55), Color.Black)));
        }
        if (opacities.Count == 0) opacities.Add(new GradientStop(0, Color.Black));
        colors.Sort((x, y) => x.Position.CompareTo(y.Position));
        opacities.Sort((x, y) => x.Position.CompareTo(y.Position));
        // Colors and opacities have their own places. One list needs both at every place.
        var places = new SortedSet<double> { 0, 1 };
        foreach (GradientStop stop in colors) places.Add(stop.Position);
        foreach (GradientStop stop in opacities) places.Add(stop.Position);
        var stops = new List<GradientStop>();
        foreach (double place in places)
            stops.Add(new GradientStop(place, Color.FromArgb(Color.FromArgb(GradientStop.At(opacities.ToArray(), place)).A,
                Color.FromArgb(GradientStop.At(colors.ToArray(), place)))));
        GradientStop[] result = Get(fill, "Rvrs", false) ? GradientStop.Reverse(stops.ToArray()) : stops.ToArray();

        int kind = Array.IndexOf(new[] { "Lnr ", "Rdl ", "Angl", "Rflc", "Dmnd" }, Get(fill, "Type", "Lnr "));
        double angle = Get(fill, "Angl", 90.0) * Math.PI / 180, x0 = Math.Cos(angle), y0 = -Math.Sin(angle);
        double half = (Math.Abs(area.Width * x0) + Math.Abs(area.Height * y0)) / 2 * Get(fill, "Scl ", 100.0) / 100;
        var center = new PointF(area.X + area.Width / 2, area.Y + area.Height / 2);
        var offset = new SizeF((float)(half * x0), (float)(half * y0));
        return DrawingPixels.Gradient(target, null, kind == 0 ? PointF.Subtract(center, offset) : center, PointF.Add(center, offset),
            result, (GradientShape)Math.Max(0, kind), 100);
    }

    // Draws the curves of a shape or vector mask. The result says how visible each pixel is.
    private byte[] VectorCoverage(Record record, out RectangleF bounds)
    {
        bounds = new RectangleF(PointF.Empty, Size);
        if (record.VectorLength < 8 + 26) return null;
        var input = new Input(document.Data) { Position = record.VectorAt };
        input.Int();
        int flags = input.Int();
        if ((flags & 4) != 0) return null;
        var parts = new List<KeyValuePair<int, GraphicsPath>>();
        bool filled = false;
        try
        {
            var knots = new List<PointF[]>();
            int waiting = 0;
            bool closed = true;
            for (int count = (record.VectorLength - 8) / 26; count > 0; count--)
            {
                int next = input.Position + 26, kind = input.Short();
                if (kind == 0 || kind == 3)
                {
                    knots.Clear();
                    closed = kind == 0;
                    waiting = input.Short();
                    int operation = input.Short();
                    // Subpaths marked -1 belong to the shape before them, like the hole in a ring.
                    if (operation >= 0 || parts.Count == 0)
                        parts.Add(new KeyValuePair<int, GraphicsPath>(operation < 0 ? 1 : operation, new GraphicsPath(FillMode.Alternate)));
                }
                else if (kind == 8) filled = input.Short() == 1;
                else if ((kind == 1 || kind == 2 || kind == 4 || kind == 5) && waiting > 0)
                {
                    var knot = new PointF[3];
                    for (int i = 0; i < 3; i++)
                    {
                        double y = input.Int() / 16777216.0, x = input.Int() / 16777216.0;
                        knot[i] = new PointF((float)(x * Size.Width), (float)(y * Size.Height));
                    }
                    knots.Add(knot);
                    if (--waiting == 0 && knots.Count > 1) AddCurve(parts[parts.Count - 1].Value, knots, closed);
                }
                input.Position = next;
            }
            if (parts.Count == 0) return null;
            var coverage = new byte[Size.Width * Size.Height];
            // A shape that starts by cutting something away starts from a full canvas.
            if (filled || parts[0].Key > 1) for (int i = 0; i < coverage.Length; i++) coverage[i] = 255;
            var canvas = new Rectangle(Point.Empty, Size);
            using (var all = new GraphicsPath())
            using (var drawing = new Bitmap(Size.Width, Size.Height, PixelFormat.Format32bppArgb))
            using (Graphics graphics = Graphics.FromImage(drawing))
            {
                graphics.SmoothingMode = SmoothingMode.AntiAlias;
                graphics.PixelOffsetMode = PixelOffsetMode.Half;
                foreach (var part in parts)
                {
                    if (part.Value.PointCount == 0) continue;
                    all.AddPath(part.Value, false);
                    graphics.Clear(Color.Transparent);
                    graphics.FillPath(Brushes.Black, part.Value);
                    int[] pixels = SelectionPixels.Read(drawing, canvas);
                    for (int i = 0; i < coverage.Length; i++)
                    {
                        int old = coverage[i], add = (int)((uint)pixels[i] >> 24), both = (old * add + 127) / 255;
                        coverage[i] = (byte)(part.Key == 0 ? old + add - 2 * both : part.Key == 2 ? old - both : part.Key == 3 ? both : old + add - both);
                    }
                }
                if (all.PointCount != 0 && !filled && parts[0].Key < 2) bounds = all.GetBounds();
            }
            if ((flags & 1) != 0) for (int i = 0; i < coverage.Length; i++) coverage[i] = (byte)(255 - coverage[i]);
            return coverage;
        }
        finally { foreach (var part in parts) part.Value.Dispose(); }
    }

    private static void AddCurve(GraphicsPath path, List<PointF[]> knots, bool closed)
    {
        path.StartFigure();
        for (int i = 1; i < knots.Count; i++) path.AddBezier(knots[i - 1][1], knots[i - 1][2], knots[i][0], knots[i][1]);
        if (closed) path.AddBezier(knots[knots.Count - 1][1], knots[knots.Count - 1][2], knots[0][0], knots[0][1]);
        path.CloseFigure();
    }

    private sealed class Level
    {
        internal readonly List<EditorLayer> Layers = new List<EditorLayer>();
        internal EditorLayer Base;
    }

    private static readonly HashSet<string> Adjustments = new HashSet<string> { "levl", "curv", "brit", "blnc", "hue ", "hue2",
        "selc", "mixr", "grdm", "post", "thrs", "nvrt", "expA", "vibA", "blwh", "phfl", "clrL", "CgEd" };

    private void BuildLayers(List<Record> records)
    {
        var levels = new Stack<Level>();
        levels.Push(new Level());
        try
        {
            foreach (Record record in records)
            {
                if (record.Section == 3)
                {
                    if (levels.Count > 60) throw new InvalidDataException("The groups in this Photoshop document are nested too deeply.");
                    levels.Push(new Level());
                    continue;
                }
                var layer = new EditorLayer(record.Name.Length == 0 ? "Layer" : record.Name) {
                    Visible = (record.Flags & 2) == 0, Locked = record.Locked,
                    Opacity = (int)Math.Round(record.Opacity * record.Fill / 650.25)
                };
                bool added = false;
                try
                {
                    if (record.Section == 1 || record.Section == 2)
                    {
                        layer.Children = new List<EditorLayer>();
                        if (levels.Count > 1)
                        {
                            layer.Children.AddRange(levels.Pop().Layers);
                            foreach (EditorLayer child in layer.Children) child.Parent = layer;
                        }
                        if (record.Blend == "pass" && layer.Children.Exists(child => child.Blend != LayerBlend.Normal))
                            Note("how some groups blend with the layers below");
                    }
                    else if (!AddRaster(layer, record))
                    {
                        if (!record.Clipped) levels.Peek().Base = null;
                        continue;
                    }
                    int blend = Array.IndexOf(BlendKeys, record.Blend);
                    if (blend >= 0) layer.Blend = (LayerBlend)blend;
                    else if (record.Blend != "pass") Note("blend modes that Sindri does not have");
                    if (record.HasMask) ReadMask(layer, record);
                    // The stored pixels of a shape already have its outline. A mask marked with 8 already includes the curves.
                    bool drawn = !record.Area.IsEmpty && (record.Solid.HasValue || record.Gradient != null);
                    if (record.VectorLength != 0 && !drawn && (!record.HasMask || (record.MaskFlags & 10) != 8))
                    {
                        RectangleF bounds;
                        byte[] shape = VectorCoverage(record, out bounds);
                        if (shape != null) Restrict(layer, shape);
                    }
                    NoteFeatures(record);
                    Level level = levels.Peek();
                    if (!record.Clipped) level.Base = layer;
                    else if (level.Base != null) { ClipTo(layer, level.Base); Note("clipping masks, which became ordinary masks"); }
                    level.Layers.Add(layer);
                    added = true;
                }
                finally { if (!added) layer.Dispose(); }
            }
            // A damaged file can leave groups open. Keep their layers.
            while (levels.Count > 1)
            {
                Level open = levels.Pop();
                levels.Peek().Layers.AddRange(open.Layers);
            }
            Layers.AddRange(levels.Pop().Layers);
        }
        finally { foreach (Level level in levels) foreach (EditorLayer layer in level.Layers) layer.Dispose(); }
    }

    private void NoteFeatures(Record record)
    {
        if (record.Blocks.Contains("TySh") || record.Blocks.Contains("tySh")) Note("text, which became a picture");
        if (record.Blocks.Contains("lfx2") || record.Blocks.Contains("lmfx") || record.Blocks.Contains("lrFX")) Note("layer effects, such as shadows and outlines");
        if (record.Blocks.Contains("SoLd") || record.Blocks.Contains("SoLE") || record.Blocks.Contains("PlLd")) Note("smart objects");
        if (record.Blocks.Contains("vmsk") || record.Blocks.Contains("vsms")) Note("vector shapes and masks, which became pixels");
    }

    private bool AddRaster(EditorLayer layer, Record record)
    {
        if (record.Blocks.Overlaps(Adjustments)) { Note("adjustment layers, which were left out"); return false; }
        if (record.Area.IsEmpty && (record.Blocks.Contains("SoCo") || record.Blocks.Contains("GdFl") || record.Blocks.Contains("PtFl")))
        {
            Note("fill layers, which became ordinary layers");
            var fill = new Bitmap(Size.Width, Size.Height, PixelFormat.Format32bppArgb);
            bool painted = false;
            try
            {
                if (record.Solid.HasValue)
                {
                    using (Graphics graphics = Graphics.FromImage(fill)) graphics.Clear(record.Solid.Value);
                    painted = true;
                }
                else if (record.Gradient != null)
                {
                    RectangleF bounds;
                    VectorCoverage(record, out bounds);
                    painted = PaintGradient(fill, record, Get(record.Gradient, "Algn", true) ? bounds : new RectangleF(PointF.Empty, Size));
                }
            }
            finally { if (!painted) fill.Dispose(); }
            if (!painted) Note("pattern fills, which were left out");
            else layer.Raster = fill;
            return painted;
        }
        if (record.Area.IsEmpty)
        {
            layer.Raster = new Bitmap(Size.Width, Size.Height, PixelFormat.Format32bppArgb);
            return true;
        }
        RasterTransform.Validate(record.Area.Size);
        int colors = mode == 3 || mode == 9 ? 3 : mode == 4 ? 4 : 1;
        var planes = new byte[colors + 1][];
        System.Threading.Tasks.Parallel.For(0, record.Ids.Count, i =>
        {
            int id = record.Ids[i] == -1 ? colors : record.Ids[i];
            if (id >= 0 && id <= colors && (id < colors || record.Ids[i] == -1)) planes[id] = Unpack(record.Planes[i], record.Area.Size, id < colors);
        });
        int[] pixels = Combine(planes, record.Area.Width * record.Area.Height);
        Bitmap whole = Picture(pixels, record.Area.Size);
        var canvas = new Rectangle(Point.Empty, Size);
        if (record.Area == canvas) { layer.Raster = whole; return true; }
        try { layer.Raster = CanvasPixels.Translate(whole, Size, record.Area.Location); }
        catch { whole.Dispose(); throw; }
        if (canvas.Contains(record.Area)) whole.Dispose();
        else { layer.OverflowRaster = whole; layer.OverflowLocation = record.Area.Location; }
        return true;
    }

    private void ReadMask(EditorLayer layer, Record record)
    {
        int index = record.Ids.IndexOf(-2);
        if (index < 0) return;
        if ((record.MaskFlags & 2) != 0) { Note("masks that were switched off"); return; }
        if ((record.MaskFlags & 16) != 0) Note("mask density and feathering");
        var canvas = new Rectangle(Point.Empty, Size);
        Rectangle extent = canvas;
        if (!record.MaskArea.IsEmpty) extent = Rectangle.Union(extent, record.MaskArea);
        if (layer.OverflowRaster != null) extent = Rectangle.Union(extent, record.Area);
        if ((long)extent.Width * extent.Height > 100000000 || Math.Max(extent.Width, extent.Height) > 32768) extent = canvas;
        var pixels = new int[extent.Width * extent.Height];
        int outside = Gray(record.MaskDefault);
        for (int i = 0; i < pixels.Length; i++) pixels[i] = outside;
        if (!record.MaskArea.IsEmpty)
        {
            RasterTransform.Validate(record.MaskArea.Size);
            byte[] plane = Unpack(record.Planes[index], record.MaskArea.Size, false);
            Rectangle inside = Rectangle.Intersect(extent, record.MaskArea);
            for (int y = inside.Top; y < inside.Bottom; y++)
                for (int x = inside.Left; x < inside.Right; x++)
                    pixels[(y - extent.Y) * extent.Width + x - extent.X] =
                        Gray(plane[(y - record.MaskArea.Y) * record.MaskArea.Width + x - record.MaskArea.X]);
        }
        Bitmap whole = Picture(pixels, extent.Size);
        if (extent == canvas) { layer.Mask = whole; return; }
        layer.OverflowMask = whole;
        layer.OverflowMaskLocation = extent.Location;
        layer.Mask = CanvasPixels.Translate(whole, Size, extent.Location);
    }

    private static double Intensity(double linear)
    {
        return linear <= .0031308 ? 12.92 * linear : 1.055 * Math.Pow(linear, 1 / 2.4) - .055;
    }

    // Lab uses the light of a 5000 K print booth, sRGB that of a 6500 K screen.
    private static int FromLab(int lightness, int a, int b)
    {
        double y = (lightness / 2.55 + 16) / 116, x = y + (a - 128) / 500.0, z = y - (b - 128) / 200.0;
        x = .96422 * Inverse(x); y = Inverse(y); z = .82521 * Inverse(z);
        return PickerColor.Byte(255 * Intensity(3.1338561 * x - 1.6168667 * y - .4906146 * z)) << 16 |
            PickerColor.Byte(255 * Intensity(-.9787684 * x + 1.9161415 * y + .0334540 * z)) << 8 |
            PickerColor.Byte(255 * Intensity(.0719453 * x - .2289914 * y + 1.4052427 * z));
    }

    private static double Inverse(double value)
    {
        return value > 6 / 29.0 ? value * value * value : (value - 16 / 116.0) * 108 / 841;
    }

    private static int Gray(int value) { return unchecked((int)0xFF000000) | value * 0x010101; }

    // A clipped layer shows only where the layer below it does.
    private void ClipTo(EditorLayer layer, EditorLayer below)
    {
        if (!below.Visible) layer.Visible = false;
        bool visible = below.Visible;
        var canvas = new Rectangle(Point.Empty, Size);
        int[] cover;
        below.Visible = true;
        try { using (Bitmap shape = LayerCompositor.Render(Size, new[] { below })) cover = SelectionPixels.Read(shape, canvas); }
        finally { below.Visible = visible; }
        var alpha = new byte[cover.Length];
        for (int i = 0; i < cover.Length; i++) alpha[i] = (byte)((uint)cover[i] >> 24);
        Restrict(layer, alpha);
    }

    // Adds a limit to the mask of the layer.
    private void Restrict(EditorLayer layer, byte[] coverage)
    {
        var canvas = new Rectangle(Point.Empty, Size);
        int[] mask = layer.Mask == null ? null : SelectionPixels.Read(layer.Mask, canvas);
        var pixels = new int[coverage.Length];
        for (int i = 0; i < pixels.Length; i++)
            pixels[i] = Gray(mask == null ? coverage[i] : (coverage[i] * Reveal(mask[i]) + 127) / 255);
        if (layer.Mask == null) layer.Mask = new Bitmap(Size.Width, Size.Height, PixelFormat.Format32bppArgb);
        SelectionPixels.Write(layer.Mask, canvas, pixels);
    }

    private void ReadMerged(Input input, int channels, bool transparency)
    {
        int colors = mode == 3 || mode == 9 ? 3 : mode == 4 ? 4 : 1, compression = input.Short();
        int used = Math.Min(channels, transparency ? colors + 1 : colors);
        if (used < colors || compression != 0 && compression != 1)
            throw new InvalidDataException("This Photoshop document has no picture that Sindri can read.");
        int rowBytes = Size.Width * depth / 8;
        var planes = new byte[colors + 1][];
        int wide = input.Large ? 4 : 2, counts = compression == 1 ? input.Take(checked(wide * Size.Height * channels)) : 0;
        for (int channel = 0; channel < used; channel++)
        {
            var raw = new byte[checked(rowBytes * Size.Height)];
            if (compression == 0) Array.Copy(input.Data, input.Take(raw.Length), raw, 0, raw.Length);
            else
                for (int y = 0; y < Size.Height; y++)
                {
                    int count = RowLength(input.Data, counts, wide);
                    counts += wide;
                    UnpackRow(input.Data, input.Take(count), count, raw, y * rowBytes, rowBytes);
                }
            planes[channel] = ToBytes(raw, channel < colors);
        }
        int[] pixels = Combine(planes, Size.Width * Size.Height);
        if (planes[colors] != null)
            for (int i = 0; i < pixels.Length; i++) pixels[i] = OffWhite(pixels[i]);
        Layers.Add(new EditorLayer("Background") { Raster = Picture(pixels, Size) });
    }

    private static Bitmap Picture(int[] pixels, Size size)
    {
        var bitmap = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppArgb);
        SelectionPixels.Write(bitmap, new Rectangle(Point.Empty, size), pixels);
        return bitmap;
    }

    private int[] Combine(byte[][] planes, int count)
    {
        var pixels = new int[count];
        int colors = planes.Length - 1;
        byte[] alpha = planes[colors], first = planes[0] ?? new byte[count];
        byte[] second = colors < 3 ? first : planes[1] ?? new byte[count], third = colors < 3 ? first : planes[2] ?? new byte[count];
        byte[] black = colors < 4 ? null : planes[3] ?? new byte[count];
        for (int i = 0; i < count; i++)
        {
            int r = first[i], g = second[i], b = third[i];
            if (palette != null) { int index = r; r = palette[index]; g = palette[index + 256]; b = palette[index + 512]; }
            // Ink is stored inverted, so this is the plain CMYK conversion.
            if (black != null) { int k = black[i]; r = r * k / 255; g = g * k / 255; b = b * k / 255; }
            pixels[i] = (alpha == null ? 255 : alpha[i]) << 24 | (mode == 9 ? FromLab(r, g, b) : r << 16 | g << 8 | b);
        }
        return pixels;
    }

    private byte[] ToBytes(byte[] raw, bool color)
    {
        if (depth == 8) return raw;
        if (depth == 32)
        {
            // Colors are stored as light intensity. Opacity and masks are plain fractions.
            var bytes = new byte[raw.Length / 4];
            System.Threading.Tasks.Parallel.For(0, 16, part =>
            {
                var number = new byte[4];
                for (int i = (int)((long)bytes.Length * part / 16), end = (int)((long)bytes.Length * (part + 1) / 16); i < end; i++)
                {
                    for (int j = 0; j < 4; j++) number[3 - j] = raw[4 * i + j];
                    double value = BitConverter.ToSingle(number, 0);
                    bytes[i] = (byte)PickerColor.Byte(255 * (color ? Intensity(value) : value));
                }
            });
            return bytes;
        }
        var plane = new byte[raw.Length / 2];
        for (int i = 0; i < plane.Length; i++) plane[i] = (byte)(((raw[2 * i] << 8 | raw[2 * i + 1]) * 255 + 32767) / 65535);
        return plane;
    }

    private byte[] Unpack(byte[] source, Size size, bool color)
    {
        int rowBytes = size.Width * depth / 8;
        var raw = new byte[checked(rowBytes * size.Height)];
        if (source.Length < 2) throw Damaged();
        int compression = source[0] << 8 | source[1];
        if (compression == 0)
        {
            if (source.Length - 2 < raw.Length) throw Damaged();
            Array.Copy(source, 2, raw, 0, raw.Length);
        }
        else if (compression == 1)
        {
            int wide = document.Large ? 4 : 2, at = checked(2 + wide * size.Height);
            if (source.Length < at) throw Damaged();
            for (int y = 0; y < size.Height; y++)
            {
                int count = RowLength(source, 2 + wide * y, wide);
                if (count < 0 || count > source.Length - at) throw Damaged();
                UnpackRow(source, at, count, raw, y * rowBytes, rowBytes);
                at += count;
            }
        }
        else if (compression == 2 || compression == 3)
        {
            // The two bytes before the deflated data are the zlib header.
            if (source.Length < 4) throw Damaged();
            using (var inflate = new System.IO.Compression.DeflateStream(new MemoryStream(source, 4, source.Length - 4), System.IO.Compression.CompressionMode.Decompress))
                for (int done = 0; done < raw.Length; )
                {
                    int read = inflate.Read(raw, done, raw.Length - done);
                    if (read == 0) throw Damaged();
                    done += read;
                }
            if (compression == 3)
                for (int y = 0; y < size.Height; y++)
                {
                    int start = y * rowBytes, end = start + rowBytes;
                    if (depth != 16) for (int i = start + 1; i < end; i++) raw[i] += raw[i - 1];
                    if (depth == 8) continue;
                    if (depth == 32)
                    {
                        // The four bytes of each number are kept in four separate runs.
                        var row = new byte[rowBytes];
                        for (int i = 0; i < size.Width; i++)
                            for (int j = 0; j < 4; j++) row[4 * i + j] = raw[start + j * size.Width + i];
                        row.CopyTo(raw, start);
                    }
                    else
                        for (int i = start + 2; i < end; i += 2)
                        {
                            int value = (raw[i] << 8 | raw[i + 1]) + (raw[i - 2] << 8 | raw[i - 1]);
                            raw[i] = (byte)(value >> 8);
                            raw[i + 1] = (byte)value;
                        }
                }
        }
        else throw Damaged();
        return ToBytes(raw, color);
    }

    private static int RowLength(byte[] data, int at, int wide)
    {
        int length = data[at] << 8 | data[at + 1];
        return wide == 2 ? length : length << 16 | data[at + 2] << 8 | data[at + 3];
    }

    private static void UnpackRow(byte[] source, int at, int count, byte[] target, int to, int length)
    {
        int end = at + count, stop = to + length;
        while (at < end && to < stop)
        {
            int control = (sbyte)source[at++];
            if (control == -128) continue;
            int run = control >= 0 ? control + 1 : 1 - control;
            if (run > stop - to || (control >= 0 ? run : 1) > end - at) throw Damaged();
            if (control >= 0) { Array.Copy(source, at, target, to, run); at += run; to += run; }
            else { byte value = source[at++]; while (run-- > 0) target[to++] = value; }
        }
        if (to != stop) throw Damaged();
    }
}
