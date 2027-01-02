using System;
using System.Collections.Generic;
using System.ComponentModel;
using Process = System.Diagnostics.Process;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Isle.Controls;
using Isle.Core;
using Isle.Services;
using Microsoft.Win32;
using Forms = System.Windows.Forms;

namespace Isle;

/// <summary>
/// The island. A fixed-size, transparent, click-through, topmost tool window; only the pill (and the
/// companion bubble) are hit-testable. Size changes are spring animations on the pill, never on the
/// window, which keeps them smooth and flicker-free. Everything about it is driven by settings.
/// </summary>
public partial class MainWindow : Window
{
    const double SidePad = 24;
    const double BubbleRoom = 110;  // space kept beside the compact pill for the companion bubble
    const double RadiusCap = 32;    // big cards get soft corners, small states stay full pills
    const int HotkeyId = 0x1515, HideHotkeyId = 0x1516, MixerHotkeyId = 0x1517;

    readonly ActivityHub _hub;
    readonly DispatcherTimer _hoverTimer, _leaveTimer, _peekTimer, _guardTimer, _hideTimer, _dropDone;
    AppSettings _s;
    IntPtr _hwnd;
    Activity? _bound, _bubbleItem;
    bool _hover, _sticky, _menuOpen, _peeking, _expanded, _mixer, _shelf, _dragOver;
    bool _fullscreenHidden, _userHidden, _appHidden, _overMaximized;
    bool _hotkeyRegistered, _hideHotkeyRegistered, _mixerHotkeyRegistered, _clipboardListening, _accentBorder;
    double _glowTarget;
    int _guardTicks;
    (double w, double h, double o) _target = (-1, -1, -1);
    int _fps = 60;
    string? _screenName;
    uint _lastFgPid;
    string _lastFgName = "";
    DateTime _lastChange = DateTime.UtcNow, _lastTrim = DateTime.MinValue;

    public event Action<bool>? UserHiddenChanged;
    public bool IsUserHidden => _userHidden;
    public bool IsExpanded => _expanded;

    public MainWindow(ActivityHub hub, AppSettings settings)
    {
        InitializeComponent();
        _hub = hub;
        _s = settings;

        _hoverTimer = Timer(200, t => { t.Stop(); if (_hover) Expand(); });
        _leaveTimer = Timer(380, t => { t.Stop(); if (!_hover && !Holding) Collapse(); });
        _peekTimer = Timer(3500, t =>
        {
            t.Stop();
            _peeking = false;
            if (_expanded)
            {
                if (!_hover && !_sticky && !_menuOpen) Collapse();
            }
            else if (_hub.Pinned != null)
            {
                _hub.Pinned = null; // a "bump" peek pinned it to the pill for a moment
            }
        });
        _guardTimer = Timer(1000, _ => Guard());
        _hideTimer = Timer(3_600_000, t => { t.Stop(); SetUserHidden(false); });

        _hub.Changed += Refresh;
        _hub.PeekRequested += OnPeek;
        MixerLayer.MenuRequested += (menu, target) => OpenMenu(menu, target);
        MixerLayer.CloseRequested += Collapse;
        MixerLayer.LayoutChanged += () => { if (_mixer) Dispatcher.InvokeAsync(Refresh, DispatcherPriority.Loaded); };
        ShelfLayer.MenuRequested += (menu, target) => OpenMenu(menu, target);
        ShelfLayer.CloseRequested += Collapse;
        ShelfLayer.LayoutChanged += () => { if (ShelfShown) Dispatcher.InvokeAsync(Refresh, DispatcherPriority.Loaded); };
        Shelf.Changed += () => { if (ShelfShown) Refresh(); };
        _dropDone = Timer(1600, t => { t.Stop(); if (!Pill.IsMouseOver && !_dragOver && !_menuOpen) Collapse(); });
        WeatherService.Updated += OnWeather;

        SourceInitialized += (_, _) =>
        {
            _hwnd = new WindowInteropHelper(this).Handle;
            long ex = Native.GetWindowLongPtr(_hwnd, Native.GWL_EXSTYLE).ToInt64();
            ex |= Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE; // no Alt+Tab, never steals focus
            Native.SetWindowLongPtr(_hwnd, Native.GWL_EXSTYLE, new IntPtr(ex));
            HwndSource.FromHwnd(_hwnd)?.AddHook(WndProc);
        };
        Loaded += (_, _) =>
        {
            ApplySettings(_s);
            _guardTimer.Start();
        };

        SystemEvents.DisplaySettingsChanged += OnDisplayChanged;
        Closed += (_, _) =>
        {
            SystemEvents.DisplaySettingsChanged -= OnDisplayChanged;
            WeatherService.Updated -= OnWeather;
            if (_hotkeyRegistered) Native.UnregisterHotKey(_hwnd, HotkeyId);
            if (_hideHotkeyRegistered) Native.UnregisterHotKey(_hwnd, HideHotkeyId);
            if (_mixerHotkeyRegistered) Native.UnregisterHotKey(_hwnd, MixerHotkeyId);
            MixerLayer.Close();
            if (_clipboardListening) Native.RemoveClipboardFormatListener(_hwnd);
        };
    }

    bool Holding => _sticky || _peeking || _menuOpen;

    DispatcherTimer Timer(int ms, Action<DispatcherTimer> tick)
    {
        var t = new DispatcherTimer(DispatcherPriority.Normal, Dispatcher) { Interval = TimeSpan.FromMilliseconds(ms) };
        t.Tick += (_, _) => tick(t);
        return t;
    }

    /// <summary>Every animation runs at the display's refresh rate (or the cap in settings).</summary>
    DoubleAnimation Anim(double to, double ms, IEasingFunction? ease = null, double? from = null)
    {
        var a = new DoubleAnimation(to, TimeSpan.FromMilliseconds(ms / Speed)) { EasingFunction = ease };
        if (from.HasValue) a.From = from;
        Timeline.SetDesiredFrameRate(a, _fps);
        return a;
    }

    // ───────────────────────────── settings & placement ─────────────────────────────

    double IdleW => Math.Clamp(_s.IdleWidth, 40, 400);
    double IdleH => Math.Clamp(_s.IdleHeight, 8, 60);
    double CompactW => Math.Clamp(_s.CompactWidth, 120, 600);
    double CompactH => Math.Clamp(_s.CompactHeight, 24, 60);
    double ExpandedW => Math.Clamp(_s.ExpandedWidth, 300, 640);
    double Roundness => Math.Clamp(_s.Roundness, 0, 1);
    double Speed => _s.ReduceMotion ? 1 : Math.Clamp(_s.AnimationSpeed, 0.3, 3);

    public void ApplySettings(AppSettings s)
    {
        _s = s;
        double scale = Math.Clamp(s.Scale, 0.6, 2.0);
        Root.LayoutTransform = Math.Abs(scale - 1) < 0.001 ? Transform.Identity : new ScaleTransform(scale, scale);

        double top = Math.Clamp(s.TopOffset, 0, 120);
        double bubble = s.CompanionBubble ? BubbleRoom * 2 : 0;
        double widest = Math.Max(ExpandedW, Math.Max(CompactW + bubble, IdleW));
        Width = (widest + SidePad * 2) * scale;
        // Tall enough for the sound panel when it's open; otherwise just what the pill needs (FitWindow).
        _winLogical = -1;
        FitWindow(Math.Max(Pill.ActualHeight, Math.Max(CompactH, IdleH)), shrink: true);

        // Pill and bubble share a three-column stage. Centered: the pill stays dead center and the
        // bubble hangs off its right side. Left/right: the bubble sits on the inner side.
        var align = (s.Align ?? "center").ToLowerInvariant();
        Stage.Margin = new Thickness(align == "left" ? SidePad : 0, top, align == "right" ? SidePad : 0, 0);
        Col0.Width = align == "left" ? GridLength.Auto : new GridLength(1, GridUnitType.Star);
        Col1.Width = GridLength.Auto;
        Col2.Width = align == "right" ? GridLength.Auto : new GridLength(1, GridUnitType.Star);
        switch (align)
        {
            case "left":
                Grid.SetColumn(Pill, 0); Grid.SetColumn(Bubble, 1);
                Bubble.HorizontalAlignment = HorizontalAlignment.Left; Bubble.Margin = new Thickness(8, 0, 0, 0);
                break;
            case "right":
                Grid.SetColumn(Pill, 2); Grid.SetColumn(Bubble, 1);
                Bubble.HorizontalAlignment = HorizontalAlignment.Right; Bubble.Margin = new Thickness(0, 0, 8, 0);
                break;
            default:
                Grid.SetColumn(Pill, 1); Grid.SetColumn(Bubble, 2);
                Bubble.HorizontalAlignment = HorizontalAlignment.Left; Bubble.Margin = new Thickness(8, 0, 0, 0);
                break;
        }
        Pill.HorizontalAlignment = HorizontalAlignment.Center;
        Bubble.Height = CompactH;
        Bubble.MinWidth = CompactH;
        Bubble.CornerRadius = new CornerRadius(CompactH / 2 * Roundness);
        Bubble.Padding = new Thickness(Math.Max(4, (CompactH - 22) / 2), 0, Math.Max(4, (CompactH - 22) / 2), 0);

        Root.Opacity = Math.Clamp(s.Opacity, 0.3, 1);
        double border = Math.Clamp(s.BorderThickness, 0, 4);
        if (s.AccentBorder && border < 1) border = 1.5;
        Pill.BorderThickness = new Thickness(border);
        Bubble.BorderThickness = new Thickness(border);
        FontFamily = new FontFamily(string.IsNullOrWhiteSpace(s.FontFamily)
            ? "Segoe UI Variable Text, Segoe UI"
            : s.FontFamily.Trim() + ", Segoe UI");

        CompactArtHost.Visibility = Vis(s.CompactShowArt);
        CompactTitle.Visibility = Vis(s.CompactShowTitle);
        CompactProgressHost.Visibility = Vis(s.CompactShowProgress);
        CompactLiveHost.Visibility = Vis(s.CompactShowLiveDot);
        CompactTrailingHost.Visibility = Vis(s.CompactShowTrailing);
        SourceHost.Visibility = Vis(s.ExpandedShowSource);
        ProgressHost.Visibility = Vis(s.ExpandedShowProgress);
        ActionsHost.Visibility = Vis(s.ExpandedShowActions);
        PositionText.Visibility = Vis(s.ExpandedShowCount);
        BuildQuickActions();
        UpdateWeather();

        _hoverTimer.Interval = TimeSpan.FromMilliseconds(Math.Clamp(s.HoverDelayMs, 1, 3000));
        _leaveTimer.Interval = TimeSpan.FromMilliseconds(Math.Clamp(s.CollapseDelayMs, 1, 5000));
        Visualizer.Mode = s.ReduceMotion && s.VisualizerMode == "animated" ? "off" : s.VisualizerMode;
        Visualizer.Refresh();

        UpdateClipboardListener();
        RegisterHotkey();
        _screenName = null;
        Position();
        _target = (-1, -1, -1);
        Refresh();
    }

    static Visibility Vis(bool show) => show ? Visibility.Visible : Visibility.Collapsed;

    void UpdateClipboardListener()
    {
        if (_hwnd == IntPtr.Zero) return;
        bool want = _s.ClipboardFlash && _s.Kind("system").Enabled;
        if (want == _clipboardListening) return;
        if (want)
        {
            _clipboardListening = Native.AddClipboardFormatListener(_hwnd);
        }
        else
        {
            Native.RemoveClipboardFormatListener(_hwnd);
            _clipboardListening = false;
        }
    }

    /// <summary>
    /// Corner radius tracks the pill's live size every frame (so it's always a proper pill shape,
    /// never wider corners than the height allows), and content is clipped to the same rounded shape.
    /// </summary>
    void Pill_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        double w = Pill.ActualWidth, h = Pill.ActualHeight;
        double r = Math.Min(h / 2, RadiusCap) * Roundness;
        Pill.CornerRadius = new CornerRadius(r);
        double bt = Pill.BorderThickness.Left;
        double iw = Math.Max(0, w - bt * 2), ih = Math.Max(0, h - bt * 2), ir = Math.Max(0, r - bt);
        var clip = new RectangleGeometry(new Rect(0, 0, iw, ih), ir, ir);
        clip.Freeze();
        PillContent.Clip = clip;
    }

    void BuildQuickActions()
    {
        QuickTimersPanel.Children.Clear();
        var icons = (FontFamily)FindResource("Icons");
        foreach (var minutes in (_s.QuickTimers ?? new()).Where(m => m > 0).Distinct().Take(5))
        {
            var b = new Button
            {
                Style = (Style)FindResource("IslandButton"),
                Content = minutes >= 60 && minutes % 60 == 0 ? $"{minutes / 60} hr" : $"{minutes} min",
                Tag = minutes.ToString(),
                Margin = new Thickness(4, 4, 4, 0),
                ToolTip = $"Start a {minutes}-minute timer",
            };
            b.Click += OnQuickTimer;
            QuickTimersPanel.Children.Add(b);
        }
        if (!_s.IdleShowQuickActions) return;
        foreach (var (glyph, tip, action) in new (string, string, Action)[]
                 {
                     ("", "Stopwatch", () => App.Instance.Timers.ToggleStopwatch()),
                     ("", "Focus session", () => App.Instance.Timers.StartFocus()),
                     ("", "Sound mixer", OpenMixer),
                     ("", "Shelf", () => OpenShelf(false)),
                 })
        {
            var b = new Button
            {
                Style = (Style)FindResource("IslandButton"),
                Content = new TextBlock { Text = glyph, FontFamily = icons, FontSize = 14 },
                Margin = new Thickness(4, 4, 4, 0),
                ToolTip = tip,
            };
            var act = action;
            b.Click += (_, e) => { e.Handled = true; _sticky = false; act(); };
            QuickTimersPanel.Children.Add(b);
        }
    }

    void Position()
    {
        if (_hwnd == IntPtr.Zero)
        {
            Left = (SystemParameters.PrimaryScreenWidth - Width) / 2;
            Top = 0;
            return;
        }

        var screen = TargetScreen();
        _screenName = screen.DeviceName;
        _fps = _s.FrameRate > 0 ? Math.Clamp(_s.FrameRate, 20, 360) : Math.Clamp(Native.RefreshRate(screen.DeviceName), 30, 360);
        var b = screen.Bounds; // physical pixels

        // Step onto the target monitor first so WPF adopts its DPI and resizes itself,
        // then place it precisely using the window's real pixel size.
        Native.SetWindowPos(_hwnd, Native.HWND_TOPMOST, b.Left + 1, b.Top + 1, 0, 0, Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
        if (!Native.GetWindowRect(_hwnd, out var r)) return;
        int w = r.Right - r.Left;
        double dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
        int offset = (int)Math.Round(_s.OffsetX * dpi);

        int x = (_s.Align ?? "center").ToLowerInvariant() switch
        {
            "left" => b.Left + offset,
            "right" => b.Right - w - offset,
            _ => b.Left + (b.Width - w) / 2 + offset,
        };
        Native.SetWindowPos(_hwnd, Native.HWND_TOPMOST, x, b.Top, 0, 0, Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
    }

    Forms.Screen TargetScreen()
    {
        var screens = Forms.Screen.AllScreens;
        var main = Forms.Screen.PrimaryScreen ?? screens[0];
        if (_s.Monitor == "follow")
        {
            var fg = Native.GetForegroundWindow();
            if (fg != IntPtr.Zero && fg != _hwnd && fg != Native.GetShellWindow() && fg != Native.GetDesktopWindow())
                return Forms.Screen.FromHandle(fg);
            return screens.FirstOrDefault(x => x.DeviceName == _screenName) ?? main;
        }
        return screens.FirstOrDefault(x => x.DeviceName == _s.Monitor) ?? main;
    }

    void OnDisplayChanged(object? sender, EventArgs e) => Ui.Post(() => { _screenName = null; Position(); });

    // ───────────────────────────── hotkeys & messages ─────────────────────────────

    void RegisterHotkey()
    {
        if (_hwnd == IntPtr.Zero) return;
        _hotkeyRegistered = Register(HotkeyId, _s.Hotkey, _hotkeyRegistered);
        _hideHotkeyRegistered = Register(HideHotkeyId, _s.HideHotkey, _hideHotkeyRegistered);
        _mixerHotkeyRegistered = Register(MixerHotkeyId, _s.MixerHotkey, _mixerHotkeyRegistered);
    }

    bool Register(int id, string? text, bool wasRegistered)
    {
        if (wasRegistered) Native.UnregisterHotKey(_hwnd, id);
        if (!TryParseHotkey(text, out var mods, out var vk)) return false;
        bool ok = Native.RegisterHotKey(_hwnd, id, mods | Native.MOD_NOREPEAT, vk);
        if (!ok) Log.Info($"hotkey {text} is taken by another app");
        return ok;
    }

    public void SuspendHotkeys(bool suspend)
    {
        if (_hwnd == IntPtr.Zero) return;
        if (suspend)
        {
            if (_hotkeyRegistered) Native.UnregisterHotKey(_hwnd, HotkeyId);
            if (_hideHotkeyRegistered) Native.UnregisterHotKey(_hwnd, HideHotkeyId);
            if (_mixerHotkeyRegistered) Native.UnregisterHotKey(_hwnd, MixerHotkeyId);
            _hotkeyRegistered = _hideHotkeyRegistered = _mixerHotkeyRegistered = false;
        }
        else
        {
            RegisterHotkey();
        }
    }

    /// <summary>Whether each shortcut is registered (false = empty, invalid, or taken by another app).</summary>
    public (bool open, bool hide) HotkeysActive => (_hotkeyRegistered, _hideHotkeyRegistered);
    public bool MixerHotkeyActive => _mixerHotkeyRegistered;

    public static bool TryParseHotkey(string? text, out uint mods, out uint vk)
    {
        mods = 0;
        vk = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;
        foreach (var raw in text.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            switch (raw.ToLowerInvariant())
            {
                case "ctrl": case "control": mods |= Native.MOD_CONTROL; break;
                case "alt": mods |= Native.MOD_ALT; break;
                case "shift": mods |= Native.MOD_SHIFT; break;
                case "win": case "windows": mods |= Native.MOD_WIN; break;
                default:
                    Key key;
                    if (raw.Length == 1 && char.IsDigit(raw[0])) key = Key.D0 + (raw[0] - '0');
                    else if (!Enum.TryParse(raw, true, out key)) return false;
                    vk = (uint)KeyInterop.VirtualKeyFromKey(key);
                    break;
            }
        }
        return vk != 0 && mods != 0;
    }

    IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        switch (msg)
        {
            case Native.WM_HOTKEY when wParam.ToInt32() == HideHotkeyId:
                handled = true;
                SetUserHidden(!_userHidden);
                break;
            case Native.WM_HOTKEY when wParam.ToInt32() == MixerHotkeyId:
                handled = true;
                ToggleMixer();
                break;
            case Native.WM_HOTKEY when wParam.ToInt32() == HotkeyId:
                handled = true;
                ToggleExpanded();
                break;
            case Native.WM_CLIPBOARDUPDATE:
                SystemService.RaiseClipboard();
                break;
            case Native.WM_COPYDATA:
                // Another "Isle.exe --something" passing its command line to this one.
                try
                {
                    var cds = Marshal.PtrToStructure<Native.COPYDATASTRUCT>(lParam);
                    if (cds.dwData == new IntPtr(0x1515) && cds.cbData > 0 && cds.cbData < 64 * 1024)
                    {
                        var text = (Marshal.PtrToStringUni(cds.lpData, cds.cbData / 2) ?? "").TrimEnd('\0');
                        var args = text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
                        Dispatcher.InvokeAsync(() => App.Instance.HandleCommand(args));
                        handled = true;
                        return new IntPtr(1);
                    }
                    // Strata sending its copy / move queue (see docs/integration.md).
                    if (cds.dwData == new IntPtr(Services.StrataService.ReportMessage) && cds.cbData > 0 && cds.cbData < 256 * 1024)
                    {
                        var json = (Marshal.PtrToStringUni(cds.lpData, cds.cbData / 2) ?? "").TrimEnd('\0');
                        handled = true;
                        return new IntPtr(Services.StrataService.Receive(wParam, json) ? 1 : 0);
                    }
                }
                catch (Exception ex)
                {
                    Log.Error("copydata", ex);
                }
                break;
        }
        return IntPtr.Zero;
    }

    // ───────────────────────────── state machine ─────────────────────────────

    /// <summary>
    /// For the build: puts a sample song on the island, then saves frames (about 60 a second) while
    /// it opens and while it closes, so the motion can be checked without a PC.
    /// </summary>
    public async System.Threading.Tasks.Task FilmAsync(string dir)
    {
        System.IO.Directory.CreateDirectory(dir);
        _s.ArtworkGlow = false;
        App.Instance.ShowDemo("media");
        await System.Threading.Tasks.Task.Delay(1500);

        async System.Threading.Tasks.Task Roll(string name, Action start, int ms)
        {
            var frames = new List<(double t, System.Windows.Media.Imaging.RenderTargetBitmap bmp)>();
            var clock = System.Diagnostics.Stopwatch.StartNew();
            double last = -100;
            void OnFrame(object? s, EventArgs e)
            {
                double t = clock.Elapsed.TotalMilliseconds;
                if (t - last < 15) return;
                last = t;
                var size = new Size(Math.Max(1, Stage.ActualWidth), Math.Max(1, Stage.ActualHeight + 20));
                var dv = new DrawingVisual();
                using (var dc = dv.RenderOpen())
                    dc.DrawRectangle(new VisualBrush(Stage) { Stretch = Stretch.None, AlignmentX = AlignmentX.Left, AlignmentY = AlignmentY.Top, ViewboxUnits = BrushMappingMode.Absolute, Viewbox = new Rect(size) }, null, new Rect(size));
                var bmp = new System.Windows.Media.Imaging.RenderTargetBitmap((int)size.Width, (int)size.Height, 96, 96, PixelFormats.Pbgra32);
                bmp.Render(dv);
                frames.Add((t, bmp));
            }
            CompositionTarget.Rendering += OnFrame;
            start();
            await System.Threading.Tasks.Task.Delay(ms);
            CompositionTarget.Rendering -= OnFrame;
            foreach (var (t, bmp) in frames)
            {
                var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
                enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
                using var f = System.IO.File.Create(System.IO.Path.Combine(dir, $"{name}-{(int)t:0000}.png"));
                enc.Save(f);
            }
        }

        await Roll("open", ToggleExpanded, 1000);
        await System.Threading.Tasks.Task.Delay(800);
        await Roll("close", Collapse, 1000);
        await System.Threading.Tasks.Task.Delay(300);
    }

    /// <summary>
    /// Build check for the Strata card: sends this window sample Strata reports through the real
    /// WM_COPYDATA path (running, paused, done), saves a picture of each, and presses Pause and
    /// "Open in Strata" (they reach a window named like Strata's if one is open). Writes what the
    /// island showed to strata.txt.
    /// </summary>
    public async System.Threading.Tasks.Task SnapStrataAsync(string dir)
    {
        System.IO.Directory.CreateDirectory(dir);
        var notes = new System.Text.StringBuilder();
        var strata = new Services.StrataService(_hub);
        strata.Start();
        var fake = Native.FindWindow("StrataMain", null!);
        notes.AppendLine($"strata window: {(fake != IntPtr.Zero ? "found" : "none")}");
        if (_expanded) Collapse();

        void Report(string state, long done, string extra = "")
        {
            var json = "{\"v\":1,\"controls\":true,\"jobs\":[{\"id\":7,\"kind\":\"copy\",\"state\":\"" + state + "\"," +
                       "\"title\":\"Copying 1,204 items to Bids\",\"dest\":\"D:\\\\Work\\\\Bids\",\"current\":\"D:\\\\Jobs\\\\Takeoff_Level1.pdf\"," +
                       "\"totalBytes\":40802189312,\"doneBytes\":" + done + ",\"totalFiles\":1204,\"doneFiles\":" + (done * 1204 / 40802189312) + "," +
                       "\"bytesPerSec\":432013312,\"etaSec\":" + ((40802189312 - done) / 432013312) + ",\"errors\":0,\"skipped\":0}" + extra + "]}";
            var ptr = Marshal.StringToHGlobalUni(json);
            try
            {
                var cds = new Native.COPYDATASTRUCT { dwData = new IntPtr(Services.StrataService.ReportMessage), cbData = (json.Length + 1) * 2, lpData = ptr };
                var r = Native.SendMessage(_hwnd, Native.WM_COPYDATA, fake, ref cds);
                notes.AppendLine($"report {state}: answered {r}");
            }
            finally { Marshal.FreeHGlobal(ptr); }
        }
        void Note(string step)
        {
            var a = _hub.Get("strata:7") ?? _hub.Get("strata:7:done");
            notes.AppendLine(a == null ? $"{step}: no card"
                : $"{step}: {a.Id} | {a.Title} | {a.Subtitle} | {a.ProgressLeft} | {a.ProgressRight} | pill {a.Trailing} | buttons {string.Join(", ", a.Actions.Select(x => x.Label))}");
        }
        void Save(string name)
        {
            var size = new Size(Math.Max(1, Stage.ActualWidth), Math.Max(1, Stage.ActualHeight + 20));
            var dv = new DrawingVisual();
            using (var dc = dv.RenderOpen())
            {
                dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(0x24, 0x30, 0x46)), null, new Rect(size));
                dc.DrawRectangle(new VisualBrush(Stage) { Stretch = Stretch.None, AlignmentX = AlignmentX.Left, AlignmentY = AlignmentY.Top, ViewboxUnits = BrushMappingMode.Absolute, Viewbox = new Rect(size) }, null, new Rect(size));
            }
            var bmp = new System.Windows.Media.Imaging.RenderTargetBitmap((int)size.Width, (int)size.Height, 96, 96, PixelFormats.Pbgra32);
            bmp.Render(dv);
            var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
            enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
            using var f = System.IO.File.Create(System.IO.Path.Combine(dir, name + ".png"));
            enc.Save(f);
        }
        const string Queued = ",{\"id\":8,\"kind\":\"move\",\"state\":\"queued\",\"title\":\"Moving 3 items to Archive\"}";

        Report("scanning", 0, Queued);
        Note("scanning");
        await System.Threading.Tasks.Task.Delay(1500);
        Report("running", 15032385536, Queued);
        Note("running");
        if (_expanded) Collapse();
        await System.Threading.Tasks.Task.Delay(1200);
        Save("strata-pill");
        ToggleExpanded();
        await System.Threading.Tasks.Task.Delay(1200);
        Save("strata-open");

        _hub.Get("strata:7")?.Actions.FirstOrDefault(x => x.Primary)?.Invoke(); // Pause
        notes.AppendLine("pressed Pause");
        Report("paused", 15032385536, Queued);
        Note("paused");
        await System.Threading.Tasks.Task.Delay(600);
        Save("strata-paused");

        Report("running", 40802189312, Queued);
        Report("done", 40802189312, Queued);
        Note("done");
        await System.Threading.Tasks.Task.Delay(1500);
        if (!_expanded) ToggleExpanded();
        await System.Threading.Tasks.Task.Delay(1000);
        Save("strata-done");
        _hub.Get("strata:7:done")?.Actions.FirstOrDefault(x => x.Primary)?.Invoke(); // Open in Strata
        notes.AppendLine("pressed Open in Strata");
        Note("after open");
        await System.Threading.Tasks.Task.Delay(300);
        strata.Dispose();
        System.IO.File.WriteAllText(System.IO.Path.Combine(dir, "strata.txt"), notes.ToString());
    }

    /// <summary>
    /// For the README: films a short preview (sample song on the pill, the card opening and closing,
    /// then a timer splitting off into the bubble) at the island's real size, about 30 frames a second.
    /// Frame files are named by their time in milliseconds.
    /// </summary>
    public async System.Threading.Tasks.Task FilmPreviewAsync(string dir)
    {
        System.IO.Directory.CreateDirectory(dir);
        _s.ArtworkGlow = false;
        Visualizer.Mode = "animated";
        Visualizer.Refresh();
        var song = new Activity("preview:media", ActivityKind.Media)
        {
            Source = "Preview",
            Title = "Midnight City",
            Subtitle = "M83",
            Glyph = Glyphs.Music,
            Accent = Color.FromRgb(0xBF, 0x5A, 0xF2),
            Progress = 0.42,
            ProgressLeft = "1:46",
            ProgressRight = "-2:17",
            Priority = 89,
            IsPlaying = true,
        };
        song.Actions = new[]
        {
            new IslandAction(Glyphs.Previous, null, () => { }),
            new IslandAction(Glyphs.Pause, null, () => { }, primary: true),
            new IslandAction(Glyphs.Next, null, () => { }),
        };
        _hub.Add(song);
        if (_expanded) Collapse();
        await System.Threading.Tasks.Task.Delay(1500);

        var frames = new List<(double t, System.Windows.Media.Imaging.RenderTargetBitmap bmp)>();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        double last = -100;
        var size = new Size(Math.Max(1, Stage.ActualWidth), 230);
        void OnFrame(object? s, EventArgs e)
        {
            double t = clock.Elapsed.TotalMilliseconds;
            if (t - last < 30) return;
            last = t;
            var dv = new DrawingVisual();
            using (var dc = dv.RenderOpen())
                dc.DrawRectangle(new VisualBrush(Stage) { Stretch = Stretch.None, AlignmentX = AlignmentX.Left, AlignmentY = AlignmentY.Top, ViewboxUnits = BrushMappingMode.Absolute, Viewbox = new Rect(size) }, null, new Rect(size));
            var bmp = new System.Windows.Media.Imaging.RenderTargetBitmap((int)size.Width, (int)size.Height, 96, 96, PixelFormats.Pbgra32);
            bmp.Render(dv);
            frames.Add((t, bmp));
        }
        CompositionTarget.Rendering += OnFrame;
        await System.Threading.Tasks.Task.Delay(1400);
        ToggleExpanded();
        await System.Threading.Tasks.Task.Delay(2600);
        Collapse();
        await System.Threading.Tasks.Task.Delay(1600);
        // A second activity splits off into the bubble beside the pill.
        _hub.Add(new Activity("preview:timer", ActivityKind.Timer)
        {
            Source = "Timer",
            Title = "Tea",
            Glyph = Glyphs.Timer,
            Accent = Color.FromRgb(0xFF, 0x9F, 0x0A),
            Trailing = "4:59",
            Badge = "4:59",
            Priority = 50,
        });
        await System.Threading.Tasks.Task.Delay(2400);
        CompositionTarget.Rendering -= OnFrame;

        foreach (var (t, bmp) in frames)
        {
            var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
            enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
            using var f = System.IO.File.Create(System.IO.Path.Combine(dir, $"preview-{(int)t:00000}.png"));
            enc.Save(f);
        }
    }

    /// <summary>Opens the sound panel on the island (or closes it if it's open).</summary>
    public void ToggleMixer()
    {
        if (_mixer && _expanded)
        {
            Collapse();
            return;
        }
        OpenMixer();
    }

    public void OpenMixer()
    {
        if (_userHidden) SetUserHidden(false);
        if (_fullscreenHidden || _appHidden)
        {
            // Opened over a game: show the island for this.
            _fullscreenHidden = _appHidden = false;
            UpdateVisibility();
        }
        _peekTimer.Stop();
        _peeking = false;
        _mixer = true;
        MixerLayer.Open();
        _sticky = true;
        _expanded = true;
        Refresh();
    }

    /// <summary>The shelf is what the open island is showing.</summary>
    bool ShelfShown => _expanded && !_mixer && (_shelf || _hub.Current?.Kind == ActivityKind.Shelf);

    /// <summary>Opens the file shelf on the island. byDrag: files are being dragged over it.</summary>
    public void OpenShelf(bool byDrag)
    {
        if (!_s.ShelfEnabled) return;
        if (_userHidden) SetUserHidden(false);
        _peekTimer.Stop();
        _peeking = false;
        if (_mixer)
        {
            _mixer = false;
            MixerLayer.Close();
        }
        _shelf = true;
        _sticky = !byDrag;
        _expanded = true;
        Refresh();
    }

    public void ToggleExpanded()
    {
        if (_userHidden) SetUserHidden(false);
        if (_expanded) Collapse();
        else
        {
            _sticky = true;
            Expand();
        }
    }

    void Expand()
    {
        if (_expanded) return;
        _expanded = true;
        Refresh();
    }

    void Collapse()
    {
        _peekTimer.Stop();
        _expanded = false;
        _sticky = false;
        _peeking = false;
        if (_mixer)
        {
            _mixer = false;
            MixerLayer.Close();
        }
        _shelf = false;
        _dragOver = false;
        ShelfLayer.DropHint = false;
        if (_hub.Pinned != null) _hub.Pinned = null; // raises Changed → Refresh
        Refresh();
    }

    void OnPeek(Activity a)
    {
        if (_fullscreenHidden || _userHidden || _appHidden) return;
        if (_hover || _sticky || _menuOpen || (_expanded && !_peeking)) return; // the user is already looking

        bool bump = _s.PeekStyle == "bump";
        _peeking = true;
        _hub.Pinned = a;
        if (bump && !_expanded) Bump();
        else
        {
            _expanded = true;
            Refresh();
        }
        _peekTimer.Stop();
        _peekTimer.Interval = TimeSpan.FromSeconds(Math.Clamp(_s.PeekSeconds, 1, 20));
        _peekTimer.Start();
    }

    /// <summary>A quick pulse of the pill — the "bump" peek style.</summary>
    void Bump()
    {
        if (_s.ReduceMotion) return;
        var up = Anim(1.07, 140, new CubicEase { EasingMode = EasingMode.EaseOut });
        up.AutoReverse = true;
        PillScale.BeginAnimation(ScaleTransform.ScaleXProperty, up);
        PillScale.BeginAnimation(ScaleTransform.ScaleYProperty, up.Clone());
    }

    void Refresh()
    {
        _lastChange = DateTime.UtcNow;
        var a = _hub.Current;
        Bind(a);

        int count = _hub.Items.Count;
        PositionText.Text = count > 1 ? $"{_hub.CurrentIndex + 1} of {count}" : "";

        double w, h, o = 1;
        // Opening, closing, or just a different card in the same state.
        var move = _expanded == _contentOpen ? Move.Swap : _expanded ? Move.Open : Move.Close;
        _contentOpen = _expanded;
        if (_expanded)
        {
            FrameworkElement layer = _mixer ? MixerLayer : ShelfShown ? ShelfLayer : a == null ? IdleLayer : ExpandedLayer;
            if (ReferenceEquals(layer, ShelfLayer)) ShelfLayer.Sync();
            if (ReferenceEquals(layer, IdleLayer)) UpdateClock();
            w = ExpandedW;
            FixWidth(layer, w);
            h = MeasureLayer(layer, w);
            ShowOnly(layer, move);
        }
        else if (a == null)
        {
            w = IdleW;
            h = IdleH;
            o = _s.HideWhenIdle || _overMaximized ? 0 : 1;
            if (_s.IdleShowClock && o > 0)
            {
                UpdateClock();
                ShowOnly(IdleCompactLayer, move);
            }
            else
            {
                ShowOnly(null, move);
            }
        }
        else
        {
            w = _s.CompactAutoWidth ? FitCompactWidth() : CompactW;
            h = CompactH;
            FixWidth(CompactLayer, w);
            ShowOnly(CompactLayer, move);
        }

        UpdateAccentBorder(a);
        UpdateGlow(a);
        UpdateBubble(a);
        AnimateTo(w, h, o);
    }

    void UpdateAccentBorder(Activity? a)
    {
        if (_s.AccentBorder && a != null)
        {
            Pill.BorderBrush = a.AccentBrush;
            _accentBorder = true;
        }
        else if (_accentBorder)
        {
            Pill.SetResourceReference(Border.BorderBrushProperty, "Island.Border");
            _accentBorder = false;
        }
    }

    void UpdateGlow(Activity? a)
    {
        var src = _expanded && !_mixer && !ShelfShown && _s.ArtworkGlow && a != null ? a.GlowSource : null;
        if (src != null) GlowBrush.ImageSource = src;
        double target = src != null ? Math.Clamp(_s.GlowStrength, 0.05, 0.8) : 0;
        if (Math.Abs(target - _glowTarget) < 0.001) return;
        _glowTarget = target;
        GlowLayer.BeginAnimation(OpacityProperty, Anim(target, src != null ? 420 : 160, new CubicEase { EasingMode = EasingMode.EaseOut }));
    }

    void UpdateBubble(Activity? current)
    {
        Activity? second = null;
        if (_s.CompanionBubble && !_expanded && current != null)
            second = _hub.Items.FirstOrDefault(x => !ReferenceEquals(x, current) && !x.IsTransient);

        if (ReferenceEquals(second, _bubbleItem)) return;
        bool wasShown = _bubbleItem != null;
        _bubbleItem = second;

        if (second != null)
        {
            BubbleContent.DataContext = second;
            if (!wasShown)
            {
                Bubble.Visibility = Visibility.Visible;
                // Splits off the pill: slides out from behind it and swells into a circle.
                var ease = _s.ReduceMotion ? (IEasingFunction)new CubicEase { EasingMode = EasingMode.EaseOut } : BezierEase.Morph();
                BubbleScale.BeginAnimation(ScaleTransform.ScaleXProperty, Anim(1, 560, ease, 0.4));
                BubbleScale.BeginAnimation(ScaleTransform.ScaleYProperty, Anim(1, 560, ease, 0.4));
                BubbleShift.BeginAnimation(TranslateTransform.XProperty, Anim(0, 560, ease, _s.ReduceMotion ? 0 : -30));
                Bubble.BeginAnimation(OpacityProperty, Anim(1, 220, null, 0));
            }
        }
        else if (wasShown)
        {
            var fade = Anim(0, 200, BezierEase.Leave());
            fade.Completed += (_, _) =>
            {
                if (_bubbleItem != null) return;
                Bubble.Visibility = Visibility.Collapsed;
                BubbleContent.DataContext = null;
            };
            // Tucks back in behind the pill.
            var leave = BezierEase.Leave();
            BubbleScale.BeginAnimation(ScaleTransform.ScaleXProperty, Anim(0.45, 240, leave));
            BubbleScale.BeginAnimation(ScaleTransform.ScaleYProperty, Anim(0.45, 240, leave));
            BubbleShift.BeginAnimation(TranslateTransform.XProperty, Anim(_s.ReduceMotion ? 0 : -26, 240, leave));
            Bubble.BeginAnimation(OpacityProperty, fade);
        }
    }

    /// <summary>
    /// Layers get the final width up front, so text and buttons don't reflow while the pill grows —
    /// the pill just reveals them (and clips them) as it opens.
    /// </summary>
    static void FixWidth(FrameworkElement layer, double pillWidth)
    {
        var m = layer.Margin;
        layer.Width = Math.Max(0, pillWidth - 2 - m.Left - m.Right);
    }

    /// <summary>Compact pill sized to its content, between a sensible minimum and the configured width.</summary>
    double FitCompactWidth()
    {
        double max = CompactW;
        // Lines of lyrics (or names) change every few seconds; resizing for each would be restless.
        if (_bound?.CompactText != null) return max;
        double min = Math.Min(max, 150);
        CompactLayer.Width = double.NaN;
        CompactLayer.Measure(new Size(double.PositiveInfinity, CompactH));
        var m = CompactLayer.Margin;
        double want = Math.Ceiling(CompactLayer.DesiredSize.Width) + 2;
        if (want < m.Left + m.Right + 24) want = min;
        // Round up to 8 px so small text changes don't nudge the width.
        want = Math.Ceiling(want / 8) * 8;
        return Math.Clamp(want, min, max);
    }

    void Bind(Activity? a)
    {
        if (ReferenceEquals(a, _bound)) return;
        if (_bound != null) _bound.PropertyChanged -= OnActivityChanged;
        _bound = a;
        if (a != null) a.PropertyChanged += OnActivityChanged;
        bool swap = CompactLayer.DataContext != null && a != null;
        CompactLayer.DataContext = a;
        ExpandedLayer.DataContext = a;
        SeekArea.Cursor = a?.Seek != null && _s.ClickToSeek ? Cursors.Hand : null;
        if (swap) CardSwapFade(_expanded ? ExpandedLayer : CompactLayer);
        // Bindings and item containers settle during layout; re-measure once they have.
        Dispatcher.InvokeAsync(Refresh, DispatcherPriority.Loaded);
    }

    /// <summary>A quick dip-and-return when the island switches to a different card.</summary>
    void CardSwapFade(FrameworkElement layer)
    {
        if (layer.Tag as string != "on" || _s.ReduceMotion) return;
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var tt = new TranslateTransform(0, 4);
        layer.RenderTransform = tt;
        layer.BeginAnimation(OpacityProperty, Anim(1, 220, ease, 0.15));
        tt.BeginAnimation(TranslateTransform.YProperty, Anim(0, 220, ease, 4));
    }

    void OnActivityChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(Activity.Trailing) && !_expanded && _bound?.Kind == ActivityKind.Sports) Flip(CompactTrailingText);
        if (!_expanded)
        {
            if (_s.CompactAutoWidth && e.PropertyName is nameof(Activity.CompactTitle) or nameof(Activity.HasFaces) or nameof(Activity.HasTrailing) or nameof(Activity.ShowVisualizer) or nameof(Activity.IsLive) or nameof(Activity.Trailing))
                Dispatcher.InvokeAsync(Refresh, DispatcherPriority.Loaded);
            return;
        }
        switch (e.PropertyName)
        {
            case nameof(Activity.HasActions):
            case nameof(Activity.Actions):
            case nameof(Activity.HasProgress):
            case nameof(Activity.HasSubtitle):
            case nameof(Activity.Subtitle):
            case nameof(Activity.HasSource):
            case nameof(Activity.GlowSource):
            case nameof(Activity.HasLyric):
            case nameof(Activity.HasFaces):
                Dispatcher.InvokeAsync(Refresh, DispatcherPriority.Loaded);
                break;
            case nameof(Activity.Lyric):
                LyricIn();
                break;
            case "LyricTiming":
                LyricFill();
                break;
            case nameof(Activity.Image):
                if (_bound?.Kind == ActivityKind.Media) ArtIn();
                break;
            case nameof(Activity.Badge):
                if (_bound?.Kind == ActivityKind.Sports) Flip(BadgeText);
                break;
        }
    }

    /// <summary>A new score flips into place with a flash of the team color (animation hub: Score flip).</summary>
    void Flip(FrameworkElement el)
    {
        if (_s.ReduceMotion || !el.IsVisible) return;
        var st = new ScaleTransform(1, 0);
        el.RenderTransform = st;
        st.BeginAnimation(ScaleTransform.ScaleYProperty, Anim(1, 520, BezierEase.Morph(), 0));
        el.BeginAnimation(OpacityProperty, Anim(1, 200, null, 0.3));
    }

    /// <summary>New album art slides in from the side with a little tilt (animation hub: Album color wash).</summary>
    void ArtIn()
    {
        if (_s.ReduceMotion || !ExpandedArt.IsVisible) return;
        var st = new ScaleTransform(0.78, 0.78);
        var rt = new RotateTransform(10);
        var tt = new TranslateTransform(22, 0);
        ExpandedArt.RenderTransform = new TransformGroup { Children = { st, rt, tt } };
        var pop = BezierEase.Pop();
        st.BeginAnimation(ScaleTransform.ScaleXProperty, Anim(1, 560, pop));
        st.BeginAnimation(ScaleTransform.ScaleYProperty, Anim(1, 560, pop));
        rt.BeginAnimation(RotateTransform.AngleProperty, Anim(0, 560, pop));
        tt.BeginAnimation(TranslateTransform.XProperty, Anim(0, 560, pop));
        ExpandedArt.BeginAnimation(OpacityProperty, Anim(1, 260, null, 0));
    }

    LinearGradientBrush? _lyricBrush;
    GradientStop? _lyricSung, _lyricAhead;

    /// <summary>The line fills from left to right as it's sung (animation hub: Lyric roll).</summary>
    void LyricFill()
    {
        var a = _bound;
        if (a == null || LyricHost.Visibility != Visibility.Visible) return;
        if (_lyricBrush == null)
        {
            var fg = (TryFindResource("Island.Foreground") as SolidColorBrush)?.Color ?? Colors.White;
            _lyricSung = new GradientStop(fg, 0);
            _lyricAhead = new GradientStop(Color.FromArgb(0x70, fg.R, fg.G, fg.B), 0);
            _lyricBrush = new LinearGradientBrush { StartPoint = new Point(0, 0.5), EndPoint = new Point(1, 0.5), GradientStops = { _lyricSung, _lyricAhead } };
            LyricText.Foreground = _lyricBrush;
        }
        double from = a.LyricFraction;
        if (_s.ReduceMotion || !a.LyricPlaying || a.LyricRemaining <= 0.05)
        {
            _lyricSung!.BeginAnimation(GradientStop.OffsetProperty, null);
            _lyricAhead!.BeginAnimation(GradientStop.OffsetProperty, null);
            _lyricSung.Offset = _lyricAhead.Offset = a.LyricRemaining <= 0.05 && a.LyricPlaying ? 1 : from;
            return;
        }
        // Real time (not the motion-speed setting): the song sets the pace.
        var fill = new DoubleAnimation(from, 1, TimeSpan.FromSeconds(a.LyricRemaining));
        Timeline.SetDesiredFrameRate(fill, Math.Min(_fps, 60));
        _lyricSung!.BeginAnimation(GradientStop.OffsetProperty, fill);
        _lyricAhead!.BeginAnimation(GradientStop.OffsetProperty, fill);
    }

    string? _shownLyric;

    /// <summary>The old line rolls up and away while the next one rolls in (animation hub: Lyric roll).</summary>
    void LyricIn()
    {
        var old = _shownLyric;
        _shownLyric = _bound?.Lyric;
        _lyricBrush = null; // each line starts unsung
        LyricText.Foreground = TryFindResource("Island.Foreground") as Brush ?? Brushes.White;
        if (_s.ReduceMotion || LyricHost.Visibility != Visibility.Visible) return;

        if (!string.IsNullOrEmpty(old) && old != _shownLyric)
        {
            var ghost = new TextBlock
            {
                Text = old,
                FontSize = LyricText.FontSize,
                FontWeight = LyricText.FontWeight,
                TextAlignment = TextAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxHeight = LyricText.MaxHeight,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = LyricText.Foreground,
                IsHitTestVisible = false,
            };
            var gt = new TranslateTransform();
            ghost.RenderTransform = gt;
            LyricHost.Children.Add(ghost);
            var up = Anim(-20, 340, BezierEase.Settle());
            var fade = Anim(0, 260, BezierEase.Leave(), 0.8);
            fade.Completed += (_, _) => LyricHost.Children.Remove(ghost);
            gt.BeginAnimation(TranslateTransform.YProperty, up);
            ghost.BeginAnimation(OpacityProperty, fade);
        }

        var tt = LyricText.RenderTransform as TranslateTransform;
        if (tt == null || tt.IsFrozen) LyricText.RenderTransform = tt = new TranslateTransform();
        var rollIn = Anim(0, 420, BezierEase.Arrive(), 18);
        rollIn.BeginTime = TimeSpan.FromMilliseconds(60 / Speed);
        var show = Anim(1, 320, BezierEase.Arrive(), 0);
        show.BeginTime = rollIn.BeginTime;
        tt.BeginAnimation(TranslateTransform.YProperty, rollIn);
        LyricText.BeginAnimation(OpacityProperty, show);
    }

    static double MeasureLayer(FrameworkElement layer, double width)
    {
        layer.Measure(new Size(width - 2, double.PositiveInfinity));
        return Math.Ceiling(layer.DesiredSize.Height) + 2; // + pill border
    }

    enum Move { Swap, Open, Close }
    bool _contentOpen;

    void ShowOnly(FrameworkElement? visible, Move move)
    {
        SetLayer(CompactLayer, ReferenceEquals(visible, CompactLayer), move);
        SetLayer(ExpandedLayer, ReferenceEquals(visible, ExpandedLayer), move);
        SetLayer(IdleLayer, ReferenceEquals(visible, IdleLayer), move);
        SetLayer(IdleCompactLayer, ReferenceEquals(visible, IdleCompactLayer), move);
        SetLayer(MixerLayer, ReferenceEquals(visible, MixerLayer), move);
        SetLayer(ShelfLayer, ReferenceEquals(visible, ShelfLayer), move);
    }

    /// <summary>
    /// Shows or hides one layer of content. Opening: the content rises and grows into place as the
    /// island opens. Closing: it gathers in toward the top and fades as the island shrinks, and
    /// the small pill's content only arrives once the island has nearly closed — so nothing is
    /// rushed or overlapping.
    /// </summary>
    void SetLayer(FrameworkElement el, bool show, Move move)
    {
        var state = el.Tag as string;
        bool motion = !_s.ReduceMotion;
        if (show)
        {
            if (state == "on") return;
            el.Tag = "on";
            el.Visibility = Visibility.Visible;
            el.IsHitTestVisible = true;
            var begin = TimeSpan.FromMilliseconds((move switch { Move.Open => 90, Move.Close => 200, _ => 60 }) / Speed);
            var fadeIn = Anim(1, move == Move.Close ? 280 : 240, BezierEase.Arrive());
            fadeIn.BeginTime = begin;
            el.BeginAnimation(OpacityProperty, fadeIn);

            if (motion && move != Move.Swap)
            {
                double s0 = move == Move.Open ? 0.96 : 0.94, y0 = move == Move.Open ? 8 : -2;
                var st = new ScaleTransform(s0, s0);
                var tt = new TranslateTransform(0, y0);
                el.RenderTransformOrigin = new Point(0.5, 0);
                el.RenderTransform = new TransformGroup { Children = { st, tt } };
                double ms = move == Move.Open ? 460 : 380;
                var grow = Anim(1, ms, BezierEase.Arrive());
                grow.BeginTime = begin;
                var rise = Anim(0, ms, BezierEase.Arrive());
                rise.BeginTime = begin;
                st.BeginAnimation(ScaleTransform.ScaleXProperty, grow);
                st.BeginAnimation(ScaleTransform.ScaleYProperty, grow);
                tt.BeginAnimation(TranslateTransform.YProperty, rise);
            }
            else
            {
                el.RenderTransform = Transform.Identity;
            }
        }
        else
        {
            if (state != "on") return;
            el.Tag = "off";
            el.IsHitTestVisible = false;
            var fade = Anim(0, move switch { Move.Close => 200, Move.Open => 120, _ => 90 }, move == Move.Swap ? null : BezierEase.Leave());
            fade.Completed += (_, _) => { if (el.Tag as string == "off") el.Visibility = Visibility.Hidden; };
            el.BeginAnimation(OpacityProperty, fade);

            if (motion && move == Move.Close)
            {
                // Gathers in toward the top as the island shrinks around it.
                var st = new ScaleTransform(1, 1);
                var tt = new TranslateTransform(0, 0);
                el.RenderTransformOrigin = new Point(0.5, 0);
                el.RenderTransform = new TransformGroup { Children = { st, tt } };
                var shrink = Anim(0.92, 300, BezierEase.Settle());
                st.BeginAnimation(ScaleTransform.ScaleXProperty, shrink);
                st.BeginAnimation(ScaleTransform.ScaleYProperty, shrink);
                tt.BeginAnimation(TranslateTransform.YProperty, Anim(-6, 300, BezierEase.Settle()));
            }
        }
    }

    void AnimateTo(double w, double h, double o)
    {
        if (_target == (w, h, o)) return;
        bool growing = w * h > Math.Max(0, _target.w) * Math.Max(0, _target.h);
        _target = (w, h, o);

        double bounce = Math.Clamp(_s.Springiness, 0, 0.7);
        double ms;
        IEasingFunction ease;
        if (_s.ReduceMotion)
        {
            ms = 160;
            ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        }
        else if (growing)
        {
            // Opening: a lively spring, like the real island.
            ms = 560;
            ease = new SpringEase { Damping = 1 - bounce };
        }
        else
        {
            // Closing: eases out of the open state and lands softly, instead of snapping shut.
            ms = 600;
            ease = BezierEase.Settle();
        }

        // Make room for the tallest the pill gets on the way (a spring overshoots) before it moves,
        // and hand the rest back once it has settled.
        double from = Pill.ActualHeight;
        if (double.IsNaN(from) || from <= 0) from = h;
        double peak = Math.Max(from, from + (h - from) * PeakOf(ease));
        FitWindow(peak, shrink: false);
        _fitTimer ??= Timer(100, t => { t.Stop(); FitWindow(Math.Max(_target.h, Pill.ActualHeight), shrink: true); });
        _fitTimer.Stop();
        _fitTimer.Interval = TimeSpan.FromMilliseconds(ms / Speed + 150);
        _fitTimer.Start();

        Pill.BeginAnimation(WidthProperty, Anim(w, ms, ease));
        Pill.BeginAnimation(HeightProperty, Anim(h, ms, ease));
        Pill.BeginAnimation(OpacityProperty, Anim(o, growing ? 220 : 320));
    }

    /// <summary>For the build check: room left in the window below the pill (negative = the pill is cut off).</summary>
    public double SpareBelowPill()
    {
        double scale = Math.Clamp(_s.Scale, 0.6, 2.0);
        double bottom = Stage.Margin.Top + Pill.ActualHeight * Math.Max(1, PillScale.ScaleY);
        return ActualHeight / scale - bottom;
    }

    DispatcherTimer? _fitTimer;
    double _winLogical = -1;

    /// <summary>The furthest an easing curve goes past its end (1 = it never overshoots).</summary>
    static double PeakOf(IEasingFunction ease)
    {
        double peak = 1;
        for (int i = 1; i <= 120; i++) peak = Math.Max(peak, ease.Ease(i / 120.0));
        return peak + 0.02;
    }

    /// <summary>
    /// The window covers only what the island needs right now, up to the full height the sound panel
    /// can use. A see-through window is copied to the screen whole on every frame, so the smaller it is,
    /// the less each frame costs. Everything below the pill is empty and click-through either way.
    /// </summary>
    void FitWindow(double pillHeight, bool shrink)
    {
        double scale = Math.Clamp(_s.Scale, 0.6, 2.0);
        double top = Math.Clamp(_s.TopOffset, 0, 120);
        // + room for the "bump" peek (the pill grows 7% downward) and the border.
        double logical = Math.Min(top + 600, Math.Ceiling(top + pillHeight * 1.08 + 16));
        if (Math.Abs(logical - _winLogical) < 0.5 || (!shrink && logical < _winLogical)) return;
        _winLogical = logical;
        Height = logical * scale;
    }

    void UpdateClock()
    {
        var now = DateTime.Now;
        IdleTime.Text = now.ToString("h:mm tt");
        IdleDate.Text = now.ToString("dddd, MMMM d");
        var w = WeatherService.Current;
        IdleCompactLayer.Text = _s.IdleShowWeather && w != null
            ? $"{now:h:mm}  ·  {Math.Round(w.Temp)}°"
            : now.ToString("h:mm");
    }

    void OnWeather()
    {
        UpdateWeather();
        if (_hub.Current == null) Refresh();
    }

    void UpdateWeather()
    {
        var w = WeatherService.Current;
        bool show = _s.IdleShowWeather && w != null;
        WeatherPanel.Visibility = Vis(show);
        if (!show) return;
        WeatherGlyph.Text = w!.Glyph;
        WeatherTemp.Text = $"{Math.Round(w.Temp)}°";
        WeatherText.Text = $"{w.Text} · H {Math.Round(w.High)}° L {Math.Round(w.Low)}°";
        WeatherPanel.ToolTip = string.IsNullOrEmpty(w.Place) ? null : w.Place;
    }

    // ───────────────────────────── guard: visibility, placement, memory ─────────────────────────────

    void Guard()
    {
        if (_hwnd == IntPtr.Zero) return;

        bool fs = _s.HideInFullscreen && Native.IsFullscreenActive(_hwnd);
        bool app = _s.HideForApps.Count > 0 && ForegroundIsHiddenApp();
        if (_mixer && _expanded) fs = app = false; // the sound panel was opened on purpose, even over a game
        if (fs != _fullscreenHidden || app != _appHidden)
        {
            _fullscreenHidden = fs;
            _appHidden = app;
            if ((fs || app) && _expanded) Collapse();
            UpdateVisibility();
        }

        bool maxed = _s.MaximizedBehavior == "hideidle" && Native.IsForegroundMaximized(_hwnd);
        if (maxed != _overMaximized)
        {
            _overMaximized = maxed;
            if (_hub.Current == null && !_expanded) Refresh();
        }

        if (_s.Monitor == "follow" && !_expanded && TargetScreen().DeviceName != _screenName) Position();

        if (IsVisible)
        {
            // Some shell surfaces (taskbar, Start) can climb over topmost windows; reassert now and then.
            if (++_guardTicks % 3 == 0)
                Native.SetWindowPos(_hwnd, Native.HWND_TOPMOST, 0, 0, 0, 0,
                    Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE | Native.SWP_NOOWNERZORDER);
            if (_hub.Current == null && (_expanded || _s.IdleShowClock)) UpdateClock();
        }

        // Don't let a short-lived card (volume, caps lock…) vanish while you're hovering it.
        if (_expanded && _hover && _hub.Current is { IsTransient: true, ExpiresAt: not null } t)
            t.ExpiresAt = DateTime.UtcNow.AddSeconds(2);

        // After a quiet spell, hand unused memory back to Windows.
        var now = DateTime.UtcNow;
        if (_s.TrimMemory && !_expanded && now - _lastChange > TimeSpan.FromSeconds(30) && now - _lastTrim > TimeSpan.FromMinutes(5))
        {
            _lastTrim = now;
            GC.Collect(2, GCCollectionMode.Optimized, blocking: false, compacting: true);
            Native.TrimWorkingSet();
        }
    }

    bool ForegroundIsHiddenApp()
    {
        uint pid = Native.ForegroundProcessId();
        if (pid == 0) return false;
        if (pid != _lastFgPid)
        {
            _lastFgPid = pid;
            try
            {
                using var p = Process.GetProcessById((int)pid);
                _lastFgName = p.ProcessName;
            }
            catch
            {
                _lastFgName = "";
            }
        }
        if (_lastFgName.Length == 0) return false;
        return _s.HideForApps.Any(n =>
        {
            var name = n.Trim();
            if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
            return name.Equals(_lastFgName, StringComparison.OrdinalIgnoreCase);
        });
    }

    public void SetUserHidden(bool hidden, TimeSpan? duration = null)
    {
        _userHidden = hidden;
        _hideTimer.Stop();
        if (hidden && duration is TimeSpan d)
        {
            _hideTimer.Interval = d;
            _hideTimer.Start();
        }
        if (hidden && _expanded) Collapse();
        UpdateVisibility();
        UserHiddenChanged?.Invoke(hidden);
    }

    void UpdateVisibility()
    {
        bool hide = _userHidden || _fullscreenHidden || _appHidden;
        if (hide && IsVisible) Hide();
        else if (!hide && !IsVisible)
        {
            Show();
            Position();
        }
    }

    // ───────────────────────────── input ─────────────────────────────

    void Pill_MouseEnter(object sender, MouseEventArgs e)
    {
        _hover = true;
        _leaveTimer.Stop();
        if (_s.HoverToExpand && !_expanded) _hoverTimer.Start();
    }

    void Pill_MouseLeave(object sender, MouseEventArgs e)
    {
        _hover = false;
        if (_mixer) _sticky = false; // the sound panel closes once you move away from it
        _hoverTimer.Stop();
        _leaveTimer.Start();
    }

    void Pill_Click(object sender, MouseButtonEventArgs e)
    {
        if (_moving)
        {
            EndMove(save: true);
            e.Handled = true;
            return;
        }
        _movePending = false;
        if (_mixer || ShelfShown) return; // clicks between the sliders or tiles shouldn't close the panel
        if (!_expanded)
        {
            _sticky = true;
            Expand();
            return;
        }

        var open = _s.ClickOpensActivity ? _hub.Current?.OnOpen : null;
        if (open != null)
        {
            try { open(); } catch (Exception ex) { Log.Error("open activity", ex); }
            Collapse();
        }
        else if (_sticky || !_hover || !_s.HoverToExpand)
        {
            Collapse(); // clicked open earlier: a second click closes it
        }
    }

    void Seek_Click(object sender, MouseButtonEventArgs e)
    {
        var a = _hub.Current;
        if (!_expanded || !_s.ClickToSeek || a?.Seek == null || SeekTrack.ActualWidth <= 0) return;
        e.Handled = true;
        double f = Math.Clamp(e.GetPosition(SeekTrack).X / SeekTrack.ActualWidth, 0, 1);
        try { a.Seek(f); } catch (Exception ex) { Log.Error("seek", ex); }
    }

    void Bubble_Click(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (_bubbleItem != null) _hub.Pinned = _bubbleItem;
    }

    // ───────────────────────────── file shelf: drops ─────────────────────────────

    static bool HasFiles(DragEventArgs e) => e.Data.GetDataPresent(DataFormats.FileDrop);

    void Pill_DragEnter(object sender, DragEventArgs e)
    {
        e.Handled = true;
        if (!_s.ShelfEnabled || ShelfLayer.DraggingOut || !HasFiles(e))
        {
            e.Effects = DragDropEffects.None;
            return;
        }
        e.Effects = DragDropEffects.Copy;
        _dragOver = true;
        _leaveTimer.Stop();
        _dropDone.Stop();
        if (!ShelfShown) OpenShelf(byDrag: true);
        ShelfLayer.DropHint = true;
    }

    void Pill_DragOver(object sender, DragEventArgs e)
    {
        e.Handled = true;
        e.Effects = _s.ShelfEnabled && !ShelfLayer.DraggingOut && HasFiles(e) ? DragDropEffects.Copy : DragDropEffects.None;
    }

    void Pill_DragLeave(object sender, DragEventArgs e)
    {
        // Also raised moving between parts of the island; DragEnter right after cancels this.
        _dragOver = false;
        ShelfLayer.DropHint = false;
        if (!_sticky) _leaveTimer.Start();
    }

    void Pill_Drop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        _dragOver = false;
        ShelfLayer.DropHint = false;
        if (!_s.ShelfEnabled || ShelfLayer.DraggingOut || e.Data.GetData(DataFormats.FileDrop) is not string[] files) return;
        Shelf.Add(files);
        _sticky = false;
        _dropDone.Stop();
        _dropDone.Start(); // stays a moment so you see them land
    }

    // ───────────────────────────── drag the island to move it ─────────────────────────────

    bool _movePending, _moving;
    System.Drawing.Point _moveFrom;
    int _moveX0;

    void Pill_MouseDown(object sender, MouseButtonEventArgs e)
    {
        // Buttons, sliders and shelf tiles handle their own presses, so this is the pill itself.
        if (!_s.DragToMove || _hwnd == IntPtr.Zero || !Native.GetWindowRect(_hwnd, out var r)) return;
        _movePending = true;
        _moveFrom = Forms.Cursor.Position;
        _moveX0 = r.Left;
    }

    void Pill_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_movePending && !_moving) return;
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            if (_moving) EndMove(save: true);
            _movePending = false;
            return;
        }
        var p = Forms.Cursor.Position;
        if (!_moving)
        {
            if (Math.Abs(p.X - _moveFrom.X) < 8 && Math.Abs(p.Y - _moveFrom.Y) < 8) return;
            _moving = true;
            _hoverTimer.Stop();
            Pill.CaptureMouse();
            Pill.Cursor = Cursors.SizeWE;
        }
        // Follows the mouse along the top edge, onto whichever screen it's over.
        var screen = Forms.Screen.FromPoint(p);
        int x = _moveX0 + (p.X - _moveFrom.X);
        Native.SetWindowPos(_hwnd, Native.HWND_TOPMOST, x, screen.Bounds.Top, 0, 0, Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
    }

    void Pill_LostCapture(object sender, MouseEventArgs e)
    {
        if (_moving) EndMove(save: true);
    }

    void EndMove(bool save)
    {
        if (!_moving) return;
        _moving = false;
        _movePending = false;
        Pill.Cursor = null;
        if (Pill.IsMouseCaptured) Pill.ReleaseMouseCapture();
        if (!save || !Native.GetWindowRect(_hwnd, out var r)) return;

        // Saved as "centered on this screen, this far off center" (snaps to the middle).
        var screen = Forms.Screen.FromPoint(Forms.Cursor.Position);
        var b = screen.Bounds;
        double dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
        double offset = ((r.Left + r.Right) / 2.0 - (b.Left + b.Width / 2.0)) / dpi;
        double limit = Math.Max(0, b.Width / dpi / 2 - Math.Max(IdleW, CompactW) / 2 - 8);
        offset = Math.Clamp(offset, -limit, limit);
        if (Math.Abs(offset) < 24) offset = 0;
        offset = Math.Round(offset);
        App.Instance.IslandMoved(screen.Primary ? "" : screen.DeviceName, "center", offset);
    }

    void Pill_Wheel(object sender, MouseWheelEventArgs e)
    {
        if (_mixer) return; // the sliders handle the wheel themselves
        var a = _hub.Current;
        if (_expanded && _s.ScrollAdjustsVolume && a?.OnScroll != null)
        {
            try { a.OnScroll(e.Delta > 0 ? 1 : -1); } catch (Exception ex) { Log.Error("scroll", ex); }
            e.Handled = true;
            return;
        }
        if (!_s.ScrollToSwitch || _hub.Items.Count < 2) return;
        _hub.Cycle(e.Delta < 0 ? 1 : -1);
        e.Handled = true;
    }

    void Pill_RightClick(object sender, MouseButtonEventArgs e)
    {
        var target = ReferenceEquals(sender, Bubble) ? _bubbleItem : _hub.Current;
        OpenMenu(App.Instance.BuildMenu(target), (UIElement)sender);
        e.Handled = true;
    }

    void OpenMenu(ContextMenu menu, UIElement target)
    {
        menu.PlacementTarget = target;
        menu.Placement = PlacementMode.Bottom;
        _menuOpen = true;
        _leaveTimer.Stop();
        menu.Closed += (_, _) =>
        {
            _menuOpen = false;
            if (!_hover) _leaveTimer.Start();
        };
        menu.IsOpen = true;
    }

    void OnActionClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if ((sender as FrameworkElement)?.DataContext is not IslandAction action) return;

        if (action.Menu is { Count: > 0 } items)
        {
            var menu = new ContextMenu();
            foreach (var item in items)
            {
                var it = item;
                var mi = new MenuItem { Header = it.Label, IsChecked = it.Checked };
                mi.Click += (_, _) => it.Invoke();
                menu.Items.Add(mi);
            }
            OpenMenu(menu, (UIElement)sender);
            return;
        }

        try { action.Invoke(); }
        catch (Exception ex) { Log.Error("island action", ex); }
    }

    void OnQuickTimer(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is FrameworkElement { Tag: string tag } && int.TryParse(tag, out var minutes))
        {
            _sticky = false;
            App.Instance.Timers.Start(TimeSpan.FromMinutes(minutes));
        }
    }
}
