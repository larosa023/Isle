using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows.Media;
using System.Windows.Threading;
using Isle.Core;

namespace Isle.Services;

/// <summary>
/// Copies and moves in Strata (Anthony's file manager) on the island: progress, speed, time left,
/// Pause / Cancel, and a "done" card that opens the folder in Strata.
///
/// Two sources, best first:
/// 1. Strata's own report: Strata sends its transfer queue to Isle's window as WM_COPYDATA
///    (dwData <see cref="ReportMessage"/>, UTF-16 JSON; see docs/integration.md). Full detail.
/// 2. Until Strata sends reports, a guess from what Strata already exposes: while Strata's
///    window is open, Isle reads its disk-write counters every few seconds; a sustained burst of
///    writing shows a "copying" card with the speed, and the job's line in Strata's own log
///    (strata.log: "Job N (Copying 12 items to Bids) finished …") turns it into a done card.
/// Costs nothing while Strata isn't running beyond one window lookup every 3 seconds.
/// </summary>
public sealed class StrataService : IModule
{
    /// <summary>WM_COPYDATA id Strata uses to send its transfer queue to Isle ("Isle Island" window).</summary>
    public const int ReportMessage = 0x1520;
    /// <summary>Strata already opens the folder in this WM_COPYDATA (what a second Strata launch sends).</summary>
    const int StrataOpenPath = 0x5354;
    /// <summary>Isle → Strata: "pause:ID", "resume:ID", "cancel:ID" (only when the report says controls: true).</summary>
    public const int StrataControl = 0x5360;
    const string StrataWindowClass = "StrataMain";

    static readonly Color Blue = Color.FromRgb(0x4A, 0xA3, 0xF0);
    static readonly Color Green = Color.FromRgb(0x30, 0xD1, 0x58);
    static readonly Color Orange = Color.FromRgb(0xFF, 0x9F, 0x0A);
    const string CopyGlyph = "\uE8C8", MoveGlyph = "\uE8DE", ZipGlyph = "\uE7B8", WarningGlyph = "\uE7BA";
    const string AppKey = "download:strata";

    /// <summary>The running service, for the window's message hook (UI thread).</summary>
    static StrataService? _current;

    readonly ActivityHub _hub;
    readonly DispatcherTimer _probe;   // guessing from disk activity (stops once Strata reports)
    readonly DispatcherTimer _watch;   // while cards from reports are up: is Strata still there?

    public StrataService(ActivityHub hub)
    {
        _hub = hub;
        _probe = new DispatcherTimer(DispatcherPriority.Background) { Interval = ProbeIdle };
        _probe.Tick += (_, _) => Probe();
        _watch = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(2) };
        _watch.Tick += (_, _) => Watch();
    }

    public void Start()
    {
        _current = this;
        AppRegistry.Seen(AppKey, "Strata", "download");
        _probe.Start();
    }

    public void Dispose()
    {
        if (ReferenceEquals(_current, this)) _current = null;
        _probe.Stop();
        _watch.Stop();
        CloseProcess();
        _hub.RemoveWhere(a => a.Id.StartsWith("strata:", StringComparison.Ordinal));
    }

    // ───────────────────────────── 1. Strata's own reports ─────────────────────────────

    sealed class Job
    {
        public int Id;
        public string Kind = "copy", State = "queued", Title = "", Dest = "", Current = "", LastError = "";
        public long TotalBytes, DoneBytes, TotalFiles, DoneFiles, Errors, Skipped;
        public double Speed, Eta = -1;
    }

    sealed class Seen
    {
        public DateTime FirstActive = DateTime.UtcNow;
        public bool Shown;          // its card made it onto the island (long enough to matter)
        public bool Finished;       // its done card was handled
    }

    readonly Dictionary<int, Seen> _seen = new();
    IntPtr _reportHwnd;
    bool _controls;
    bool _reportsSeen;
    DateTime _lastReport;

    /// <summary>From the island window's WM_COPYDATA hook. <paramref name="sender"/> is wParam (Strata's window).</summary>
    public static bool Receive(IntPtr sender, string json)
    {
        var me = _current;
        if (me == null) return false;
        try
        {
            me.OnReport(sender, json);
            return true;
        }
        catch (Exception ex)
        {
            Log.Error("strata report", ex);
            return false;
        }
    }

    static string Str(JsonElement o, string name) =>
        o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    static double Num(JsonElement o, string name, double def = 0) =>
        o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : def;

    static bool Flag(JsonElement o, string name) =>
        o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    void OnReport(IntPtr sender, string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return;

        if (!_reportsSeen)
        {
            _reportsSeen = true;
            Log.Info("strata: reports received; guessing from disk activity is off");
            EndGuess(false);
            _probe.Stop();
            CloseProcess();
        }
        _lastReport = DateTime.UtcNow;

        var hwnd = sender != IntPtr.Zero ? sender : new IntPtr((long)Num(root, "hwnd"));
        if (hwnd != IntPtr.Zero) _reportHwnd = hwnd;
        _controls = Flag(root, "controls");

        var jobs = new List<Job>();
        if (root.TryGetProperty("jobs", out var arr) && arr.ValueKind == JsonValueKind.Array)
            foreach (var j in arr.EnumerateArray())
            {
                if (j.ValueKind != JsonValueKind.Object) continue;
                jobs.Add(new Job
                {
                    Id = (int)Num(j, "id"),
                    Kind = Str(j, "kind").ToLowerInvariant(),
                    State = Str(j, "state").ToLowerInvariant(),
                    Title = Str(j, "title"),
                    Dest = Str(j, "dest"),
                    Current = Str(j, "current"),
                    LastError = Str(j, "lastError"),
                    TotalBytes = (long)Num(j, "totalBytes"),
                    DoneBytes = (long)Num(j, "doneBytes"),
                    TotalFiles = (long)Num(j, "totalFiles"),
                    DoneFiles = (long)Num(j, "doneFiles"),
                    Errors = (long)Num(j, "errors"),
                    Skipped = (long)Num(j, "skipped"),
                    Speed = Num(j, "bytesPerSec"),
                    Eta = Num(j, "etaSec", -1),
                });
            }
        Apply(jobs);
    }

    static bool IsActive(string state) => state is "scanning" or "running" or "paused";

    void Apply(List<Job> jobs)
    {
        int waiting = jobs.Count(j => j.State == "queued");
        var present = new HashSet<int>();
        foreach (var j in jobs)
        {
            present.Add(j.Id);
            var id = "strata:" + j.Id;
            if (IsActive(j.State))
            {
                if (!_seen.TryGetValue(j.Id, out var s)) _seen[j.Id] = s = new Seen();
                // Quick copies come and go without touching the island.
                bool big = j.TotalBytes >= 256L * 1024 * 1024 || j.State == "paused";
                if (!s.Shown && (big || DateTime.UtcNow - s.FirstActive >= TimeSpan.FromSeconds(2)))
                {
                    s.Shown = true;
                    var a = new Activity(id, ActivityKind.Download)
                    {
                        AppKey = AppKey,
                        Source = "Strata",
                        Priority = 65,
                        Accent = Blue,
                    };
                    _hub.Add(a);
                    Render(a, j, waiting);
                    _hub.Peek(a);
                }
                else if (s.Shown && _hub.Get(id) is { } a)
                {
                    Render(a, j, waiting);
                }
            }
            else if (j.State is "done" or "failed" or "cancelled")
            {
                if (_seen.TryGetValue(j.Id, out var s) && !s.Finished)
                {
                    s.Finished = true;
                    _hub.Remove(id);
                    if (s.Shown && j.State != "cancelled") ShowDone(j, DateTime.UtcNow - s.FirstActive);
                }
            }
        }
        // Jobs Strata no longer lists (cleared, or Strata restarted).
        foreach (var gone in _seen.Keys.Where(k => !present.Contains(k)).ToList())
        {
            _hub.Remove("strata:" + gone);
            _seen.Remove(gone);
        }
        if (_hub.All.Any(a => a.Id.StartsWith("strata:", StringComparison.Ordinal) && !a.Id.EndsWith(":done", StringComparison.Ordinal)))
            _watch.Start();
        else
            _watch.Stop();
    }

    void Render(Activity a, Job j, int waiting)
    {
        a.Title = string.IsNullOrWhiteSpace(j.Title) ? "Copying in Strata" : j.Title;
        a.Glyph = j.Kind switch { "move" => MoveGlyph, "zip" or "extract" => ZipGlyph, _ => CopyGlyph };
        var more = waiting > 0 ? $" · {waiting} more waiting" : "";
        string files = j.TotalFiles > 0 ? $"{j.DoneFiles.ToString("N0", CultureInfo.CurrentCulture)} of {j.TotalFiles.ToString("N0", CultureInfo.CurrentCulture)} files" : "";
        double? fraction = j.TotalBytes > 0 ? (double)j.DoneBytes / j.TotalBytes
            : j.TotalFiles > 0 ? (double)j.DoneFiles / j.TotalFiles : null;

        switch (j.State)
        {
            case "scanning":
                a.Subtitle = "Counting files…" + more;
                a.Progress = null;
                a.ProgressLeft = a.ProgressRight = null;
                a.Trailing = null;
                break;
            case "paused":
                a.Subtitle = "Paused" + (files.Length > 0 ? " · " + files : "") + more;
                a.Progress = fraction;
                a.ProgressLeft = BytesOf(j);
                a.ProgressRight = "Paused";
                a.Trailing = "Paused";
                break;
            default:
                var name = string.IsNullOrWhiteSpace(j.Current) ? "" : Path.GetFileName(j.Current.TrimEnd('\\', '/'));
                a.Subtitle = (name.Length > 0 ? name : files.Length > 0 ? files : "Working…") + more;
                a.Progress = fraction;
                a.ProgressLeft = BytesOf(j);
                var speed = j.Speed > 0 ? Fmt.Bytes(j.Speed) + "/s" : "";
                var left = j.Eta >= 0 ? Left(j.Eta) : "";
                a.ProgressRight = speed.Length > 0 && left.Length > 0 ? $"{speed} · {left}" : speed + left;
                a.Trailing = fraction is double f ? $"{Math.Floor(Math.Clamp(f, 0, 1) * 100):0}%" : speed.Length > 0 ? speed : null;
                break;
        }

        var actions = new List<IslandAction>();
        if (_controls && j.State != "scanning")
        {
            int jobId = j.Id;
            actions.Add(j.State == "paused"
                ? new IslandAction(Glyphs.Play, "Resume", () => Control("resume", jobId), primary: true)
                : new IslandAction(Glyphs.Pause, "Pause", () => Control("pause", jobId), primary: true));
            actions.Add(new IslandAction(Glyphs.Close, "Cancel", () => Control("cancel", jobId)));
        }
        if (!string.IsNullOrWhiteSpace(j.Dest))
        {
            var dest = j.Dest;
            actions.Add(new IslandAction(Glyphs.Folder, "Show in Strata", () => OpenInStrata(dest)));
        }
        if (!actions.Select(x => x.Label).SequenceEqual(a.Actions.Select(x => x.Label))) a.Actions = actions;
        var d = j.Dest;
        a.OnOpen = () => OpenInStrata(d);
    }

    static string BytesOf(Job j) =>
        j.TotalBytes > 0 ? $"{Fmt.Bytes(j.DoneBytes)} of {Fmt.Bytes(j.TotalBytes)}" : j.DoneBytes > 0 ? Fmt.Bytes(j.DoneBytes) : "";

    static string Left(double seconds) => seconds < 1 ? "almost done" : Fmt.Human(TimeSpan.FromSeconds(Math.Ceiling(seconds))) + " left";

    /// <summary>"Copying 12 items to Bids" → "Copied 12 items to Bids".</summary>
    public static string PastTense(string title)
    {
        foreach (var (now, done) in new[] { ("Copying ", "Copied "), ("Moving ", "Moved "), ("Zipping ", "Zipped "), ("Extracting ", "Extracted "), ("Undoing ", "Undid ") })
            if (title.StartsWith(now, StringComparison.Ordinal)) return done + title[now.Length..];
        return title;
    }

    void ShowDone(Job j, TimeSpan took)
    {
        bool problem = j.State == "failed" || j.Errors > 0;
        var parts = new List<string>();
        if (j.Errors > 0) parts.Add(j.Errors == 1 ? "1 problem" : $"{j.Errors:N0} problems");
        else if (j.State == "failed" && !string.IsNullOrWhiteSpace(j.LastError)) parts.Add(j.LastError);
        if (j.DoneFiles > 0) parts.Add(j.DoneFiles == 1 ? "1 file" : $"{j.DoneFiles.ToString("N0", CultureInfo.CurrentCulture)} files");
        if (j.DoneBytes > 0) parts.Add(Fmt.Bytes(j.DoneBytes));
        if (took >= TimeSpan.FromSeconds(1)) parts.Add(Fmt.Human(took));
        var title = j.State == "failed"
            ? (j.Kind == "move" ? "Move stopped" : "Copy stopped")
            : PastTense(string.IsNullOrWhiteSpace(j.Title) ? "Copying in Strata" : j.Title);
        AddDone("strata:" + j.Id + ":done", title, string.Join(" · ", parts), problem, j.Dest);
    }

    void AddDone(string id, string title, string subtitle, bool problem, string dest)
    {
        var done = new Activity(id, ActivityKind.Download)
        {
            AppKey = AppKey,
            Source = "Strata",
            Title = title,
            Subtitle = string.IsNullOrWhiteSpace(subtitle) ? null : subtitle,
            Glyph = problem ? WarningGlyph : Glyphs.Check,
            Accent = problem ? Orange : Green,
            Priority = 80,
            Trailing = problem ? "Check" : "Done",
        };
        var actions = new List<IslandAction>();
        if (!string.IsNullOrWhiteSpace(dest))
        {
            actions.Add(new IslandAction(Glyphs.Folder, "Open in Strata", () => { OpenInStrata(dest); _hub.Remove(id); }, primary: true));
            done.OnOpen = () => OpenInStrata(dest);
        }
        else
        {
            actions.Add(new IslandAction(Glyphs.Open, "Show Strata", () => { OpenInStrata(""); _hub.Remove(id); }, primary: true));
            done.OnOpen = () => OpenInStrata("");
        }
        done.Actions = actions;
        done.SetTtl(TimeSpan.FromSeconds(problem ? 20 : 12));
        _hub.Add(done);
        _hub.Peek(done);
    }

    void Watch()
    {
        var hwnd = _reportHwnd != IntPtr.Zero && IsWindow(_reportHwnd) ? _reportHwnd : FindWindow(StrataWindowClass, null);
        if (hwnd != IntPtr.Zero) return;
        // Strata closed mid-transfer: its cards go with it.
        _hub.RemoveWhere(a => a.Id.StartsWith("strata:", StringComparison.Ordinal) && !a.Id.EndsWith(":done", StringComparison.Ordinal));
        _seen.Clear();
        _watch.Stop();
    }

    IntPtr StrataWindow() =>
        _reportHwnd != IntPtr.Zero && IsWindow(_reportHwnd) ? _reportHwnd : FindWindow(StrataWindowClass, null);

    void Control(string verb, int jobId)
    {
        if (!Send(StrataWindow(), StrataControl, $"{verb}:{jobId}"))
            Log.Info($"strata: couldn't send {verb} for job {jobId}");
    }

    /// <summary>Opens a folder in Strata (or just brings Strata forward for an empty path).</summary>
    public static void OpenInStrata(string folder)
    {
        var hwnd = _current?.StrataWindow() ?? FindWindow(StrataWindowClass, null);
        if (hwnd != IntPtr.Zero)
        {
            GetWindowThreadProcessId(hwnd, out var pid);
            AllowSetForegroundWindow((int)pid);
            if (Send(hwnd, StrataOpenPath, folder)) return;
        }
        if (!string.IsNullOrWhiteSpace(folder)) Ui.OpenUrl(folder); // Strata isn't running: the default folder app
    }

    static bool Send(IntPtr hwnd, int id, string text)
    {
        if (hwnd == IntPtr.Zero) return false;
        var ptr = Marshal.StringToHGlobalUni(text);
        try
        {
            var cds = new COPYDATASTRUCT { dwData = new IntPtr(id), cbData = (text.Length + 1) * 2, lpData = ptr };
            return SendMessageTimeout(hwnd, 0x004A, IntPtr.Zero, ref cds, 0x0002 /*SMTO_ABORTIFHUNG*/, 2000, out _) != IntPtr.Zero;
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
    }

    // ───────────────────────────── 2. guessing from disk activity ─────────────────────────────

    static readonly TimeSpan ProbeIdle = TimeSpan.FromSeconds(3), ProbeBusy = TimeSpan.FromSeconds(1);
    const double BusyBytesPerSec = 4 * 1024 * 1024;   // sustained writing that looks like a copy
    const double QuietBytesPerSec = 512 * 1024;
    const string GuessId = "strata:guess";
    static readonly Regex Finished = new(@"Job (\d+) \((.*)\) finished: ok=(\d) cancelled=(\d) errors=(\d+)", RegexOptions.Compiled);

    uint _pid;
    IntPtr _process;
    string? _logPath;
    ulong _lastWrite;
    DateTime _lastSample;
    int _hot, _cold;
    bool _guessing;
    long _logOffset;
    ulong _guessStartWrite;
    DateTime _guessStart;
    double _speed;

    void Probe()
    {
        if (_reportsSeen) { _probe.Stop(); return; }
        var hwnd = FindWindow(StrataWindowClass, null);
        if (hwnd == IntPtr.Zero)
        {
            if (_guessing) EndGuess(true);
            CloseProcess();
            _probe.Interval = ProbeIdle;
            return;
        }
        GetWindowThreadProcessId(hwnd, out var pid);
        if (pid != _pid || _process == IntPtr.Zero)
        {
            if (_guessing) EndGuess(false);
            CloseProcess();
            _pid = pid;
            _process = OpenProcess(0x1000 /*PROCESS_QUERY_LIMITED_INFORMATION*/, false, pid);
            if (_process == IntPtr.Zero) return;
            _logPath = FindLog(_process);
            if (!GetProcessIoCounters(_process, out var first)) { CloseProcess(); return; }
            _lastWrite = first.WriteTransferCount;
            _lastSample = DateTime.UtcNow;
            return;
        }
        if (!GetProcessIoCounters(_process, out var io)) { CloseProcess(); return; }

        var now = DateTime.UtcNow;
        double seconds = Math.Max(0.25, (now - _lastSample).TotalSeconds);
        double rate = io.WriteTransferCount >= _lastWrite ? (io.WriteTransferCount - _lastWrite) / seconds : 0;
        _lastWrite = io.WriteTransferCount;
        _lastSample = now;
        _speed = _speed <= 0 ? rate : _speed * 0.5 + rate * 0.5;

        if (rate >= BusyBytesPerSec)
        {
            _cold = 0;
            if (_hot++ == 0 && !_guessing)
            {
                _probe.Interval = ProbeBusy;
                _logOffset = LogLength(); // a job that finishes from here on belongs to this burst
            }
            if (!_guessing && _hot >= 2) StartGuess(io.WriteTransferCount, rate * seconds);
        }
        else
        {
            _hot = 0;
            _cold++;
            if (_guessing && _cold >= 3) EndGuess(true);
            else if (!_guessing && _cold >= 4) _probe.Interval = ProbeIdle;
        }

        if (_guessing)
        {
            ReadFinishedJobs();
            RenderGuess(io.WriteTransferCount, rate);
        }
    }

    void StartGuess(ulong writeNow, double lastChunk)
    {
        _guessing = true;
        _guessStart = DateTime.UtcNow;
        _guessStartWrite = writeNow - (ulong)Math.Max(0, lastChunk * 2);
        Log.Info("strata: writing steadily, showing a copy card (guessed from disk activity)");
        var a = new Activity(GuessId, ActivityKind.Download)
        {
            AppKey = AppKey,
            Source = "Strata",
            Title = "Strata is copying files",
            Glyph = CopyGlyph,
            Priority = 65,
            Accent = Blue,
            OnOpen = () => OpenInStrata(""),
        };
        a.Actions = new[] { new IslandAction(Glyphs.Open, "Show Strata", () => OpenInStrata(""), primary: true) };
        _hub.Add(a);
        _hub.Peek(a);
    }

    void RenderGuess(ulong writeNow, double rate)
    {
        if (_hub.Get(GuessId) is not { } a) return;
        var written = writeNow > _guessStartWrite ? writeNow - _guessStartWrite : 0;
        var speed = _speed > 0 ? Fmt.Bytes(_speed) + "/s" : "";
        a.Subtitle = speed.Length > 0 ? $"{speed} · {Fmt.Bytes(written)} so far" : $"{Fmt.Bytes(written)} so far";
        a.Trailing = rate >= QuietBytesPerSec && speed.Length > 0 ? speed : null;
    }

    void EndGuess(bool readLog)
    {
        if (!_guessing) return;
        _guessing = false;
        if (readLog) ReadFinishedJobs();
        _hub.Remove(GuessId);
        Log.Info("strata: writing stopped, copy card closed");
        _hot = _cold = 0;
        _speed = 0;
    }

    void ReadFinishedJobs()
    {
        if (_logPath == null) return;
        try
        {
            var fi = new FileInfo(_logPath);
            if (!fi.Exists) return;
            if (fi.Length < _logOffset) _logOffset = 0; // rolled over
            if (fi.Length == _logOffset) return;
            using var fs = new FileStream(_logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            fs.Seek(_logOffset, SeekOrigin.Begin);
            var buf = new byte[Math.Min(64 * 1024, fs.Length - _logOffset)];
            int n = fs.Read(buf, 0, buf.Length);
            int end = Array.LastIndexOf(buf, (byte)'\n', Math.Max(0, n - 1));
            if (end < 0) return; // half a line: wait for the rest
            _logOffset += end + 1;
            foreach (var line in Encoding.UTF8.GetString(buf, 0, end + 1).Split('\n'))
            {
                var m = Finished.Match(line);
                if (!m.Success || m.Groups[4].Value == "1") continue; // cancelled jobs need no card
                long errors = long.Parse(m.Groups[5].Value, CultureInfo.InvariantCulture);
                var took = DateTime.UtcNow - _guessStart;
                var sub = new List<string>();
                if (errors > 0) sub.Add(errors == 1 ? "1 problem" : $"{errors:N0} problems");
                if (took >= TimeSpan.FromSeconds(1)) sub.Add(Fmt.Human(took));
                AddDone("strata:" + m.Groups[1].Value + ":done", PastTense(m.Groups[2].Value.Trim()), string.Join(" · ", sub), errors > 0, "");
                Log.Info("strata: job finished (from Strata's log)");
                // The next job in Strata's queue (if any) starts counting from here.
                _guessStart = DateTime.UtcNow;
                if (GetProcessIoCounters(_process, out var io)) _guessStartWrite = io.WriteTransferCount;
            }
        }
        catch (Exception ex)
        {
            Log.Info("strata log: " + ex.Message);
        }
    }

    long LogLength()
    {
        try { return _logPath != null && File.Exists(_logPath) ? new FileInfo(_logPath).Length : 0; }
        catch { return 0; }
    }

    /// <summary>Strata keeps strata.log in %APPDATA%\Strata, or in "data" beside Strata.exe when it runs portable.</summary>
    static string? FindLog(IntPtr process)
    {
        try
        {
            var sb = new StringBuilder(1024);
            int size = sb.Capacity;
            if (QueryFullProcessImageName(process, 0, sb, ref size))
            {
                var dir = Path.GetDirectoryName(sb.ToString());
                if (dir != null && (File.Exists(Path.Combine(dir, "portable")) || File.Exists(Path.Combine(dir, "portable.txt"))))
                    return Path.Combine(dir, "data", "strata.log");
            }
        }
        catch { }
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Strata", "strata.log");
    }

    void CloseProcess()
    {
        if (_process != IntPtr.Zero) CloseHandle(_process);
        _process = IntPtr.Zero;
        _pid = 0;
        _hot = _cold = 0;
    }

    // ───────────────────────────── Win32 ─────────────────────────────

    [StructLayout(LayoutKind.Sequential)]
    struct IO_COUNTERS
    {
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount;
        public ulong ReadTransferCount, WriteTransferCount, OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct COPYDATASTRUCT
    {
        public IntPtr dwData;
        public int cbData;
        public IntPtr lpData;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindow(string cls, string? title);
    [DllImport("user32.dll")] static extern bool IsWindow(IntPtr hwnd);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll")] static extern bool AllowSetForegroundWindow(int pid);
    [DllImport("user32.dll")]
    static extern IntPtr SendMessageTimeout(IntPtr hwnd, int msg, IntPtr wParam, ref COPYDATASTRUCT lParam, uint flags, uint timeout, out IntPtr result);
    [DllImport("kernel32.dll")] static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32.dll")] static extern bool GetProcessIoCounters(IntPtr process, out IO_COUNTERS counters);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    static extern bool QueryFullProcessImageName(IntPtr process, int flags, StringBuilder name, ref int size);
}
