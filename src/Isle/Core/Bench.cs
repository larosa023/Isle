using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using Isle.Controls;

namespace Isle.Core;

/// <summary>
/// For the build: "--bench &lt;file&gt;" runs Isle as usual (every module on), then measures start-up
/// time, memory, CPU while idle, while a song plays on the pill, while the card is open, and how
/// evenly frames arrive while the island opens and closes. Writes the numbers to the file, then quits.
/// The same steps run on every build, so numbers can be compared from one version to the next.
/// </summary>
public static class Bench
{
    public static bool Active { get; set; }

    /// <summary>Set by the island on its first rendered frame.</summary>
    public static double StartupMs { get; private set; } = -1;

    public static void FirstFrame()
    {
        if (StartupMs >= 0) return;
        try
        {
            using var p = Process.GetCurrentProcess();
            StartupMs = (DateTime.Now - p.StartTime).TotalMilliseconds;
        }
        catch { StartupMs = 0; }
    }

    sealed class Frames
    {
        readonly List<double> _gaps = new();
        TimeSpan _last = TimeSpan.Zero;
        public int Count;

        public void Start() => CompositionTarget.Rendering += OnFrame;
        public void Stop() => CompositionTarget.Rendering -= OnFrame;

        public MainWindow? Island;
        public double MinSpare = double.MaxValue;

        void OnFrame(object? sender, EventArgs e)
        {
            if (e is not RenderingEventArgs r || r.RenderingTime == _last) return;
            if (Island != null) MinSpare = Math.Min(MinSpare, Island.SpareBelowPill());
            if (_last != TimeSpan.Zero) _gaps.Add((r.RenderingTime - _last).TotalMilliseconds);
            _last = r.RenderingTime;
            Count++;
        }

        public void Gap() => _last = TimeSpan.Zero; // pauses between moves don't count as slow frames

        public (double avg, double p95, double max, int slow) Stats()
        {
            if (_gaps.Count == 0) return (0, 0, 0, 0);
            var s = _gaps.OrderBy(x => x).ToArray();
            return (s.Average(), s[(int)Math.Min(s.Length - 1, Math.Floor(s.Length * 0.95))], s[^1], s.Count(x => x > 25));
        }
    }

    static double CpuMs()
    {
        using var p = Process.GetCurrentProcess();
        return p.TotalProcessorTime.TotalMilliseconds;
    }

    /// <summary>CPU (percent of one core) over a stretch of time. Frames aren't counted here: listening
    /// for them would itself keep WPF drawing.</summary>
    static async Task<double> Sample(int ms)
    {
        double c0 = CpuMs();
        var sw = Stopwatch.StartNew();
        await Task.Delay(ms);
        return (CpuMs() - c0) / sw.Elapsed.TotalMilliseconds * 100;
    }

    public static async Task RunAsync(MainWindow island, string file)
    {
        var sb = new StringBuilder();
        void Line(string key, double value) => sb.AppendLine(key + "=" + value.ToString("0.##", CultureInfo.InvariantCulture));

        Line("startup_ms", StartupMs);
        await Task.Delay(10_000); // let start-up work settle

        Line("idle_cpu_pct", await Sample(20_000));

        // A song playing on the pill (the bars bounce on their own; the build machine has no speakers).
        Visualizer.Mode = "animated";
        Visualizer.Refresh();
        var song = new Activity("bench:media", ActivityKind.Media)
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
        App.Instance.Hub.Add(song);
        await Task.Delay(2000);
        Line("playing_pill_cpu_pct", await Sample(15_000));

        // Opening and closing, six times.
        var frames = new Frames { Island = island };
        frames.Start();
        double c0 = CpuMs();
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < 6; i++)
        {
            frames.Gap();
            island.ToggleExpanded();
            await Task.Delay(1200);
            frames.Gap();
            island.ToggleExpanded();
            await Task.Delay(1200);
        }
        double moveCpu = (CpuMs() - c0) / sw.Elapsed.TotalMilliseconds * 100;
        frames.Stop();
        var (avg, p95, max, slow) = frames.Stats();
        Line("motion_cpu_pct", moveCpu);
        Line("motion_frames", frames.Count);
        Line("motion_avg_frame_ms", avg);
        Line("motion_p95_frame_ms", p95);
        Line("motion_max_frame_ms", max);
        Line("motion_slow_frames", slow);
        Line("motion_min_room_below_pill_px", frames.MinSpare);

        // The open card while the song plays.
        island.ToggleExpanded();
        await Task.Delay(1500);
        Line("playing_open_cpu_pct", await Sample(10_000));
        island.ToggleExpanded();
        App.Instance.Hub.Remove("bench:media");
        await Task.Delay(3000);

        using (var p = Process.GetCurrentProcess())
        {
            p.Refresh();
            Line("working_set_mb", p.WorkingSet64 / 1048576.0);
            Line("peak_working_set_mb", p.PeakWorkingSet64 / 1048576.0);
            Line("private_mb", p.PrivateMemorySize64 / 1048576.0);
        }
        Line("managed_heap_mb", GC.GetTotalMemory(false) / 1048576.0);
        Line("gc_collections", GC.CollectionCount(0) + GC.CollectionCount(1) + GC.CollectionCount(2));

        var dir = Path.GetDirectoryName(Path.GetFullPath(file));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        File.WriteAllText(file, sb.ToString());
    }
}
