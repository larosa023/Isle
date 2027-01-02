using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Isle.Controls;
using Isle.Core;
using Isle.Services;

namespace Isle;

public partial class App : Application
{
    public static App Instance => (App)Current;

    public AppSettings Settings { get; private set; } = new();
    public ActivityHub Hub { get; private set; } = null!;
    public TimerService Timers { get; private set; } = null!;
    public UpdateService Updates { get; private set; } = null!;

    readonly List<IModule> _modules = new();
    MainWindow? _island;
    TrayIcon? _tray;
    SettingsWindow? _settingsWindow;
    Mutex? _mutex;
    bool _ownsMutex;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        bool justUpdated = e.Args.Contains("--updated");
        _mutex = new Mutex(false, @"Local\Isle.SingleInstance.larosa023");
        try
        {
            // After an update the old process may still be shutting down; give it a moment.
            _ownsMutex = _mutex.WaitOne(justUpdated ? TimeSpan.FromSeconds(15) : TimeSpan.Zero);
        }
        catch (AbandonedMutexException)
        {
            _ownsMutex = true;
        }
        if (!_ownsMutex)
        {
            // Isle is already running: hand it this command line (no arguments = open Settings).
            ForwardToRunningInstance(e.Args);
            Shutdown();
            return;
        }

        DispatcherUnhandledException += (_, ex) => { Log.Error("ui", ex.Exception); ex.Handled = true; };
        AppDomain.CurrentDomain.UnhandledException += (_, ex) => Log.Error("fatal", ex.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, ex) => { Log.Error("task", ex.Exception); ex.SetObserved(); };

        Log.Info($"Isle {AppInfo.VersionString} starting");
        ThemeMode = ThemeMode.System; // Windows 11 (Fluent) menus and dialogs, following light/dark
        Settings = AppSettings.Load();
        AppSettings.Current = Settings;
        ThemeManager.Apply(Settings);
        Visualizer.Mode = Settings.VisualizerMode;
        if (Settings.StartWithWindows) StartupRegistration.Set(true); // keep the path fresh if the exe moved
        UpdateService.CleanupOldBinaries();

        Hub = new ActivityHub
        {
            Filter = a => Settings.Kind(a.Kind).Enabled && AppRegistry.IsEnabled(a.AppKey),
            RankOf = a => a.Priority + Settings.Kind(a.Kind).Boost + AppRegistry.Boost(a.AppKey),
            PeekAllowed = ShouldPeek,
        };
        AppRegistry.Changed += () => Hub.Reorder();
        Timers = new TimerService(Hub);
        Timers.FocusChanged += () => Hub.Reorder();
        Updates = new UpdateService(Hub, Settings);

        Shelf.Changed += SyncShelf;
        SyncShelf();

        // Build check: "--snap-settings <folder>" saves a picture of every Settings page, then quits.
        int snap = Array.IndexOf(e.Args, "--snap-settings");
        if (snap >= 0)
        {
            var dir = snap + 1 < e.Args.Length ? e.Args[snap + 1] : "snaps";
            Dispatcher.InvokeAsync(async () =>
            {
                try { await SettingsWindow.SnapAllAsync(Settings, dir); }
                catch (Exception ex) { Log.Error("snap", ex); Console.Error.WriteLine(ex); }
                Shutdown();
            }, DispatcherPriority.ApplicationIdle);
            return;
        }

        _island = new MainWindow(Hub, Settings);

        // Build check: "--film-island <folder>" films the island opening and closing, then quits.
        int film = Array.IndexOf(e.Args, "--film-island");
        if (film >= 0)
        {
            var dir = film + 1 < e.Args.Length ? e.Args[film + 1] : "film";
            _island.Show();
            Dispatcher.InvokeAsync(async () =>
            {
                try { await _island.FilmAsync(dir); }
                catch (Exception ex) { Log.Error("film", ex); }
                Shutdown();
            }, DispatcherPriority.ApplicationIdle);
            return;
        }
        // Build check: "--snap-strata <folder>" pictures the Strata copy card (running, paused, done), then quits.
        int snapStrata = Array.IndexOf(e.Args, "--snap-strata");
        if (snapStrata >= 0)
        {
            var dir = snapStrata + 1 < e.Args.Length ? e.Args[snapStrata + 1] : "strata";
            _island.Show();
            Dispatcher.InvokeAsync(async () =>
            {
                try { await _island.SnapStrataAsync(dir); }
                catch (Exception ex) { Log.Error("snap strata", ex); }
                Shutdown();
            }, DispatcherPriority.ApplicationIdle);
            return;
        }
        // Build check: "--bench <file>" measures start-up, memory, CPU and smoothness, then quits.
        int bench = Array.IndexOf(e.Args, "--bench");
        Bench.Active = bench >= 0;
        if (Bench.Active) _island.ContentRendered += (_, _) => Bench.FirstFrame();

        // Build check: "--film-preview <folder>" films the short clip shown at the top of the README.
        int filmPreview = Array.IndexOf(e.Args, "--film-preview");
        if (filmPreview >= 0)
        {
            var dir = filmPreview + 1 < e.Args.Length ? e.Args[filmPreview + 1] : "preview";
            _island.Show();
            Dispatcher.InvokeAsync(async () =>
            {
                try { await _island.FilmPreviewAsync(dir); }
                catch (Exception ex) { Log.Error("film preview", ex); }
                Shutdown();
            }, DispatcherPriority.ApplicationIdle);
            return;
        }

        _island.UserHiddenChanged += hidden => _tray?.SetHidden(hidden);
        _island.Show();

        // The island appears first; the tray icon and the modules (media, calls, downloads…) start
        // right after its first frame, so Isle is on screen sooner.
        Dispatcher.InvokeAsync(() =>
        {
            if (_tray == null)
            {
                _tray = new TrayIcon(this);
                if (_island.IsUserHidden) _tray.SetHidden(true);
            }
            if (!_modulesStarted) StartModules();
        }, DispatcherPriority.Background);

        if (Bench.Active)
        {
            var file = bench + 1 < e.Args.Length ? e.Args[bench + 1] : "bench.txt";
            var island = _island;
            Dispatcher.InvokeAsync(async () =>
            {
                try { await Bench.RunAsync(island, file); }
                catch (Exception ex) { Log.Error("bench", ex); }
                Shutdown();
            }, DispatcherPriority.ApplicationIdle);
            return;
        }
        Updates.Start();

        var commands = e.Args.Where(x => x != "--updated" && x != "--autostart").ToArray();
        if (commands.Length > 0) Dispatcher.InvokeAsync(() => HandleCommand(commands), DispatcherPriority.ApplicationIdle);

        if (justUpdated)
        {
            var a = new Activity("isle:updated", ActivityKind.Update)
            {
                Title = $"Updated to Isle {AppInfo.VersionString}",
                Subtitle = "You're on the latest version.",
                Glyph = Glyphs.Check,
                Priority = 45,
            };
            a.SetTtl(TimeSpan.FromSeconds(8));
            Hub.Add(a);
            Dispatcher.InvokeAsync(() => Hub.Peek(a), DispatcherPriority.ApplicationIdle);
        }
    }

    bool ShouldPeek(Activity a)
    {
        var s = Settings;
        if (!s.PeekOnNewActivity || !s.Kind(a.Kind).Peek || !AppRegistry.CanPeek(a.AppKey)) return false;
        bool urgent = a.Kind == ActivityKind.Call || (a.Kind == ActivityKind.Timer && a.Priority >= 95);
        bool quiet = s.DoNotDisturb || s.InQuietHours(DateTime.Now) || (s.FocusDndDuringFocus && Timers.InFocus && a.AppKey != "timer:focus");
        return !quiet || (urgent && s.AlertUrgentWhenQuiet);
    }

    bool _modulesStarted;

    void StartModules()
    {
        _modulesStarted = true;
        var s = Settings;
        if (s.Kind("media").Enabled) _modules.Add(new MediaService(Hub, s));
        if (s.Kind("media").Enabled && s.AmpliteEnabled) _modules.Add(new AmpliteService(Hub));
        if (s.Kind("download").Enabled) _modules.Add(new DownloadService(Hub, s));
        if (s.Kind("download").Enabled && s.StrataEnabled) _modules.Add(new StrataService(Hub));
        if (s.Kind("call").Enabled) _modules.Add(new CallService(Hub, s));
        if (s.Kind("call").Enabled && s.DiscordVoice) _modules.Add(new DiscordService(Hub));
        if (s.Kind("notification").Enabled) _modules.Add(new NotificationService(Hub, s));
        if (s.Kind("sports").Enabled) _modules.Add(new SportsService(Hub, s));
        if (s.ApiEnabled) _modules.Add(new IntegrationServer(Hub, s, Timers));
        if (s.Kind("system").Enabled) _modules.Add(new SystemService(Hub));
        _modules.Add(new WeatherService());

        foreach (var m in _modules)
        {
            try { m.Start(); }
            catch (Exception ex) { Log.Error("start " + m.GetType().Name, ex); }
        }
    }

    void StopModules()
    {
        foreach (var m in _modules)
        {
            try { m.Dispose(); }
            catch (Exception ex) { Log.Error("stop " + m.GetType().Name, ex); }
        }
        _modules.Clear();
    }

    /// <summary>Applies settings live. Modules only restart when something they depend on changed.</summary>
    public void ApplySettings(AppSettings s)
    {
        var old = Settings;
        bool restart = old.ModuleSignature() != s.ModuleSignature();
        bool startupChanged = s.StartWithWindows != old.StartWithWindows;
        Settings = s;
        AppSettings.Current = s;
        s.Save();

        ThemeManager.Apply(s);
        foreach (var a in Hub.All) a.RefreshTheme();
        _island?.ApplySettings(s);
        Updates.UpdateSettings(s);

        if (restart)
        {
            StopModules();
            StartModules();
        }
        Hub.Reorder();
        SyncShelf();

        if (startupChanged) StartupRegistration.Set(s.StartWithWindows);
        SettingsApplied?.Invoke();
    }

    public event Action? SettingsApplied;

    /// <summary>Puts sample cards on the island so settings changes can be previewed.</summary>
    public void ShowDemo(string which)
    {
        switch (which)
        {
            case "timer":
                Timers.Start(TimeSpan.FromSeconds(15), "Demo timer");
                break;
            case "notification":
            {
                var n = new Activity("demo:notification", ActivityKind.Custom)
                {
                    Source = "Isle",
                    Title = "This is a notification",
                    Subtitle = "It peeks for a few seconds, then tucks away.",
                    Glyph = Glyphs.Bell,
                    Priority = 90,
                };
                n.SetTtl(TimeSpan.FromSeconds(Math.Max(4, Settings.PeekSeconds + 1.5)));
                Hub.Add(n);
                Hub.ForcePeek(n);
                break;
            }
            default:
            {
                var m = new Activity("demo:media", ActivityKind.Custom)
                {
                    Source = "Preview",
                    Title = "Midnight City",
                    Subtitle = "M83",
                    Glyph = Glyphs.Music,
                    Accent = System.Windows.Media.Color.FromRgb(0xBF, 0x5A, 0xF2),
                    Progress = 0.42,
                    ProgressLeft = "1:46",
                    ProgressRight = "-2:17",
                    Trailing = "Preview",
                    Priority = 89,
                };
                m.Actions = new[]
                {
                    new IslandAction(Glyphs.Previous, null, () => { }),
                    new IslandAction(Glyphs.Pause, null, () => { }, primary: true),
                    new IslandAction(Glyphs.Next, null, () => { }),
                    new IslandAction(Glyphs.Close, "Close preview", () => Hub.Remove("demo:media")),
                };
                m.SetTtl(TimeSpan.FromSeconds(30));
                Hub.Add(m);
                Hub.ForcePeek(m);
                break;
            }
        }
    }

    public void ShowSettings() => ShowSettings(null);

    public void ShowSettings(string? page)
    {
        if (_settingsWindow != null)
        {
            if (_settingsWindow.WindowState == WindowState.Minimized) _settingsWindow.WindowState = WindowState.Normal;
            if (page != null) _settingsWindow.GoTo(page);
            _settingsWindow.Activate();
            return;
        }
        _settingsWindow = new SettingsWindow(Settings, page);
        _settingsWindow.Closed += (_, _) => _settingsWindow = null;
        _settingsWindow.Show();
        _settingsWindow.Activate();
    }

    // ───────────────────────────── command line & commands ─────────────────────────────

    /// <summary>Sends this process's arguments to the Isle that's already running.</summary>
    static void ForwardToRunningInstance(string[] args)
    {
        try
        {
            var hwnd = IntPtr.Zero;
            for (int i = 0; i < 20 && hwnd == IntPtr.Zero; i++)
            {
                hwnd = Native.FindWindow(null, "Isle Island");
                if (hwnd == IntPtr.Zero) Thread.Sleep(150); // it may still be starting up
            }
            if (hwnd == IntPtr.Zero) return;
            Native.GetWindowThreadProcessId(hwnd, out var pid);
            Native.AllowSetForegroundWindow((int)pid); // so Settings can come to the front
            var text = string.Join("\n", args.Length == 0 ? new[] { "--settings" } : args);
            var ptr = Marshal.StringToHGlobalUni(text);
            try
            {
                var cds = new Native.COPYDATASTRUCT { dwData = new IntPtr(0x1515), cbData = (text.Length + 1) * 2, lpData = ptr };
                Native.SendMessage(hwnd, Native.WM_COPYDATA, IntPtr.Zero, ref cds);
            }
            finally
            {
                Marshal.FreeHGlobal(ptr);
            }
        }
        catch (Exception ex)
        {
            Log.Error("forward command", ex);
        }
    }

    /// <summary>
    /// Runs a command from the command line, a second launch, or the local API:
    /// --settings, --toggle, --expand, --hide, --show, --toggle-hide, --timer 5m [--label Tea],
    /// --stopwatch, --focus, --stop-focus, --dnd on|off|toggle, --mixer, --preview, --quit.
    /// </summary>
    public string HandleCommand(IReadOnlyList<string> args)
    {
        string? label = null;
        for (int i = 0; i < args.Count; i++)
            if (args[i] is "--label" && i + 1 < args.Count) label = args[i + 1];

        var done = new List<string>();
        for (int i = 0; i < args.Count; i++)
        {
            var cmd = args[i].Trim().TrimStart('-', '/').ToLowerInvariant();
            string? next = i + 1 < args.Count && !args[i + 1].StartsWith("--") ? args[i + 1] : null;
            switch (cmd)
            {
                case "settings": ShowSettings(next); if (next != null) i++; break;
                case "toggle": case "expand": _island?.ToggleExpanded(); break;
                case "mixer": case "sound": _island?.ToggleMixer(); break;
                case "shelf": _island?.OpenShelf(false); break;
                case "hide": _island?.SetUserHidden(true); break;
                case "show": _island?.SetUserHidden(false); break;
                case "toggle-hide": ToggleIslandHidden(); break;
                case "timer":
                    var d = ParseDuration(next) ?? TimeSpan.FromMinutes(5);
                    if (next != null) i++;
                    Timers.Start(d, label);
                    break;
                case "stopwatch": Timers.ToggleStopwatch(); break;
                case "focus": Timers.StartFocus(); break;
                case "stop-focus": Timers.StopFocus(); break;
                case "dnd":
                {
                    var st = Settings.Clone();
                    st.DoNotDisturb = next switch { "on" => true, "off" => false, _ => !st.DoNotDisturb };
                    if (next != null) i++;
                    ApplySettings(st);
                    break;
                }
                case "preview": ShowDemo(next ?? "media"); if (next != null) i++; break;
                case "quit": case "exit": Quit(); break;
                case "label": i++; continue;
                case "updated": case "autostart": continue;
                default: return $"unknown command: {args[i]}";
            }
            done.Add(cmd);
        }
        return done.Count == 0 ? "nothing to do" : "ok";
    }

    /// <summary>"90s", "5m", "1h30m", "1:30" (m:ss), or a plain number of minutes.</summary>
    public static TimeSpan? ParseDuration(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        text = text.Trim().ToLowerInvariant();
        if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var minutes))
            return minutes > 0 ? TimeSpan.FromMinutes(minutes) : null;
        if (TimeSpan.TryParseExact(text, new[] { @"m\:ss", @"h\:mm\:ss" }, CultureInfo.InvariantCulture, out var ts)) return ts;
        var m = Regex.Match(text, @"^(?:(\d+(?:\.\d+)?)h)?\s*(?:(\d+(?:\.\d+)?)m(?:in)?)?\s*(?:(\d+)s(?:ec)?)?$");
        if (!m.Success || m.Value.Length == 0) return null;
        double h = m.Groups[1].Success ? double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) : 0;
        double mi = m.Groups[2].Success ? double.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture) : 0;
        double s = m.Groups[3].Success ? double.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture) : 0;
        var total = TimeSpan.FromHours(h) + TimeSpan.FromMinutes(mi) + TimeSpan.FromSeconds(s);
        return total > TimeSpan.Zero ? total : null;
    }

    public (bool open, bool hide) HotkeysActive => _island?.HotkeysActive ?? (false, false);
    public bool MixerHotkeyActive => _island?.MixerHotkeyActive ?? false;

    /// <summary>While Settings records a new shortcut, the current ones must not fire.</summary>
    public void SuspendHotkeys(bool suspend) => _island?.SuspendHotkeys(suspend);

    /// <summary>The menu shared by the tray icon and right-clicking the island.</summary>
    public ContextMenu BuildMenu(Activity? current, bool includeHeader = false)
    {
        var menu = new ContextMenu();
        if (includeHeader)
        {
            menu.Items.Add(new MenuItem { Header = $"Isle {AppInfo.VersionString}", IsEnabled = false });
            menu.Items.Add(new Separator());
        }

        var timers = new MenuItem { Header = "New timer" };
        foreach (var minutes in new[] { 1, 3, 5, 10, 15, 25, 45, 60 })
        {
            var m = minutes;
            timers.Items.Add(Item(m == 60 ? "1 hour" : $"{m} min", () => Timers.Start(TimeSpan.FromMinutes(m))));
        }
        menu.Items.Add(timers);
        menu.Items.Add(Item("Stopwatch", Timers.ToggleStopwatch));
        menu.Items.Add(Timers.InFocus ? Item("End focus session", Timers.StopFocus) : Item("Start a focus session", Timers.StartFocus));
        menu.Items.Add(Item("Sound mixer", () => _island?.OpenMixer(), Shortcut(Settings.MixerHotkey)));
        if (Settings.ShelfEnabled) menu.Items.Add(Item(Shelf.Items.Count > 0 ? $"Shelf ({Shelf.Items.Count})" : "Shelf", () => _island?.OpenShelf(false)));

        if (current is { AppKey: string key })
        {
            var name = AppRegistry.Get(key)?.Name ?? current.Source ?? "this app";
            menu.Items.Add(Item($"Don't show {name}", () =>
            {
                var rule = AppRegistry.Get(key) ?? AppRegistry.Seen(key, name, key.Split(':')[0]);
                rule.Enabled = false;
                AppRegistry.Update(rule);
            }));
        }

        var dnd = new MenuItem { Header = "Do not disturb", IsCheckable = true, IsChecked = Settings.DoNotDisturb };
        dnd.Click += (_, _) =>
        {
            var s = Settings.Clone();
            s.DoNotDisturb = !s.DoNotDisturb;
            ApplySettings(s);
        };
        menu.Items.Add(dnd);

        bool hidden = _island?.IsUserHidden == true;
        menu.Items.Add(Item(hidden ? "Show the island" : "Hide the island", ToggleIslandHidden, Shortcut(Settings.HideHotkey)));
        if (!hidden) menu.Items.Add(Item("Hide for 1 hour", () => _island?.SetUserHidden(true, TimeSpan.FromHours(1))));

        menu.Items.Add(new Separator());
        menu.Items.Add(Item("Settings…", ShowSettings));
        menu.Items.Add(Item("Check for updates", () => _ = Updates.CheckAsync(manual: true)));
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("Quit Isle", Quit));
        return menu;

        static MenuItem Item(string header, Action action, string? gesture = null)
        {
            var mi = new MenuItem { Header = header, InputGestureText = gesture ?? "" };
            mi.Click += (_, _) => action();
            return mi;
        }

        static string? Shortcut(string? hotkey) => string.IsNullOrWhiteSpace(hotkey) ? null : hotkey;
    }

    /// <summary>
    /// The shelf's card: "Shelf · 3 files" with their pictures, while it holds files. Hovering it
    /// opens the shelf itself.
    /// </summary>
    public void SyncShelf()
    {
        var items = Shelf.Items;
        if (items.Count == 0 || !Settings.ShelfEnabled || !Settings.ShelfInPill)
        {
            Hub.Remove("isle:shelf");
            return;
        }
        var a = Hub.GetOrAdd("isle:shelf", ActivityKind.Shelf, x =>
        {
            x.Title = "Shelf";
            x.Glyph = "\uE7B8"; // package
            x.Priority = 12;    // below paused music
            x.Source = "Shelf";
        });
        a.Subtitle = items.Count == 1 ? Shelf.DisplayName(items[0]) : $"{items.Count} files \u00B7 drag them out anywhere";
        a.Trailing = items.Count.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var pics = items.Take(4).Select(Shelf.Icon).OfType<System.Windows.Media.ImageSource>().ToList();
        a.Image = pics.Count == 1 ? pics[0] : null;
        a.Faces = pics.Count > 1 ? pics : Array.Empty<System.Windows.Media.ImageSource>();
    }

    /// <summary>The island was dragged somewhere: keep it there.</summary>
    public void IslandMoved(string monitor, string align, double offsetX)
    {
        Settings.Monitor = monitor;
        Settings.Align = align;
        Settings.OffsetX = offsetX;
        Settings.Save();
        _island?.ApplySettings(Settings);
        _settingsWindow?.SyncPlacement(monitor, align, offsetX);
    }

    /// <summary>The sound panel: every app's volume and the microphone.</summary>
    public void OpenMixer() => _island?.OpenMixer();

    /// <summary>The file shelf, open on the island.</summary>
    public void OpenShelf() => _island?.OpenShelf(false);

    public void ToggleIslandHidden()
    {
        if (_island == null) return;
        _island.SetUserHidden(!_island.IsUserHidden);
    }

    public void Quit() => Shutdown();

    protected override void OnExit(ExitEventArgs e)
    {
        StopModules();
        AppRegistry.SaveNow();
        _tray?.Dispose();
        if (_ownsMutex)
        {
            try { _mutex?.ReleaseMutex(); } catch { }
        }
        _mutex?.Dispose();
        base.OnExit(e);
    }
}
