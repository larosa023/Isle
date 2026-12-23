using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media;

namespace Isle.Core;

public enum ActivityKind { Media, Timer, Download, Call, Notification, Sports, Update, Custom, System, Shelf }

/// <summary>An entry in a button's drop-down menu.</summary>
public sealed record IslandMenuItem(string Label, bool Checked, Action Invoke);

/// <summary>A button shown in the expanded island. With a <see cref="Menu"/>, clicking opens it.</summary>
public sealed class IslandAction
{
    public IslandAction(string glyph, string? label, Action invoke, bool primary = false)
    {
        Glyph = glyph;
        Label = label;
        Invoke = invoke;
        Primary = primary;
    }

    public IslandAction(string glyph, string? label, IReadOnlyList<IslandMenuItem> menu)
        : this(glyph, label, () => { })
    {
        Menu = menu;
    }

    public IReadOnlyList<IslandMenuItem>? Menu { get; }

    public string Glyph { get; }
    public string? Label { get; }
    public Action Invoke { get; }
    public bool Primary { get; }
    public bool HasGlyph => !string.IsNullOrEmpty(Glyph);
    public bool HasLabel => !string.IsNullOrEmpty(Label);
    public Thickness LabelMargin => HasGlyph ? new Thickness(6, 0, 0, 0) : new Thickness(0);
}

/// <summary>
/// One live thing the island can show. Every module (media, timers, downloads, calls, sports,
/// external apps) describes itself with this same shape, so the UI has a single template.
/// Mutate only on the UI thread.
/// </summary>
public sealed class Activity : INotifyPropertyChanged
{
    public Activity(string id, ActivityKind kind)
    {
        Id = id;
        Kind = kind;
    }

    public string Id { get; }
    public ActivityKind Kind { get; }
    public DateTime CreatedAt { get; } = DateTime.UtcNow;

    /// <summary>Which app this came from, for per-app rules (e.g. "media:spotify"). Null = no app rule.</summary>
    public string? AppKey { get; set; }

    /// <summary>When set, the hub removes the activity after this time (UTC).</summary>
    public DateTime? ExpiresAt { get; set; }

    /// <summary>Clicking the expanded island body runs this.</summary>
    public Action? OnOpen { get; set; }

    /// <summary>When set, clicking the expanded progress bar seeks to that fraction (0–1).</summary>
    public Action<double>? Seek { get; set; }

    /// <summary>When set, scrolling on the open card calls this with +1 / -1 instead of switching cards.</summary>
    public Action<int>? OnScroll { get; set; }

    /// <summary>Short-lived status (volume, caps lock…): never shown in the companion bubble.</summary>
    public bool IsTransient { get; set; }

    public void SetTtl(TimeSpan ttl) => ExpiresAt = DateTime.UtcNow + ttl;

    string? _source;
    public string? Source { get => _source; set { if (Set(ref _source, value)) Raise(nameof(HasSource)); } }
    public bool HasSource => !string.IsNullOrWhiteSpace(_source);

    string _title = "";
    public string Title { get => _title; set { if (Set(ref _title, value ?? "")) Raise(nameof(CompactTitle)); } }

    /// <summary>Replaces the title in the compact pill when set (the current lyric line, who's talking…).</summary>
    string? _compactText;
    public string? CompactText { get => _compactText; set { if (Set(ref _compactText, value)) Raise(nameof(CompactTitle)); } }
    public string CompactTitle => _compactText ?? _title;

    /// <summary>The current lyric line on an open music card; null = no lyrics row.</summary>
    string? _lyric;
    public string? Lyric { get => _lyric; set { if (Set(ref _lyric, value)) Raise(nameof(HasLyric)); } }
    public bool HasLyric => _lyric != null;

    /// <summary>How far through the current lyric line the song is (0–1), the seconds left on it, and whether it's moving.</summary>
    public double LyricFraction { get; private set; } = 1;
    public double LyricRemaining { get; private set; }
    public bool LyricPlaying { get; private set; }

    /// <summary>Updates the lyric line's timing (raises "LyricTiming"), so the line can fill as it's sung.</summary>
    public void SetLyricTiming(double fraction, double remaining, bool playing)
    {
        LyricFraction = Math.Clamp(fraction, 0, 1);
        LyricRemaining = Math.Max(0, remaining);
        LyricPlaying = playing;
        Raise("LyricTiming");
    }

    string? _subtitle;
    public string? Subtitle { get => _subtitle; set { if (Set(ref _subtitle, value)) Raise(nameof(HasSubtitle)); } }
    public bool HasSubtitle => !string.IsNullOrWhiteSpace(_subtitle);

    ImageSource? _image;
    ImageSource? _glow;
    public ImageSource? Image
    {
        get => _image;
        set
        {
            if (!Set(ref _image, value)) return;
            _glow = null;
            Raise(nameof(HasImage));
            Raise(nameof(ShowGlyph));
            Raise(nameof(GlowSource));
        }
    }

    /// <summary>A tiny blurred copy of the artwork, stretched as a soft background behind the open card.</summary>
    public ImageSource? GlowSource => _glow ??= _image is System.Windows.Media.Imaging.BitmapSource b ? Images.Glow(b) : null;
    public bool HasImage => _image != null;

    /// <summary>Several small round pictures instead of one (e.g. everyone talking on Discord). Shown when 2+.</summary>
    IReadOnlyList<ImageSource> _faces = Array.Empty<ImageSource>();
    public IReadOnlyList<ImageSource> Faces
    {
        get => _faces;
        set
        {
            value ??= Array.Empty<ImageSource>();
            if (value.Count == _faces.Count && System.Linq.Enumerable.SequenceEqual(value, _faces)) return;
            bool had = HasFaces;
            _faces = value;
            Raise(nameof(Faces));
            if (had != HasFaces) { Raise(nameof(HasFaces)); Raise(nameof(ShowSingleArt)); }
        }
    }
    public bool HasFaces => _faces.Count > 1;

    /// <summary>The faces are people talking: each gets a pulsing ring.</summary>
    bool _facesRing;
    public bool FacesRing { get => _facesRing; set => Set(ref _facesRing, value); }
    public bool ShowSingleArt => !HasFaces;

    string _glyph = "";
    public string Glyph { get => _glyph; set { if (Set(ref _glyph, value ?? "")) Raise(nameof(ShowGlyph)); } }
    public bool ShowGlyph => _image == null && !string.IsNullOrEmpty(_glyph);

    Color? _accent;
    public Color? Accent { get => _accent; set { if (Set(ref _accent, value)) Raise(nameof(AccentBrush)); } }
    public Brush AccentBrush => ThemeManager.BrushFor(_accent);

    double? _progress;
    public double? Progress
    {
        get => _progress;
        set { if (Set(ref _progress, value)) { Raise(nameof(HasProgress)); Raise(nameof(ProgressValue)); } }
    }
    public bool HasProgress => _progress.HasValue;
    public double ProgressValue => Math.Clamp(_progress ?? 0, 0, 1);

    string? _progressLeft;
    public string? ProgressLeft { get => _progressLeft; set => Set(ref _progressLeft, value); }

    string? _progressRight;
    public string? ProgressRight { get => _progressRight; set => Set(ref _progressRight, value); }

    /// <summary>Short text on the right of the compact pill (e.g. "4:59", "98–95").</summary>
    string? _trailing;
    public string? Trailing { get => _trailing; set { if (Set(ref _trailing, value)) Raise(nameof(HasTrailing)); } }
    public bool HasTrailing => !string.IsNullOrEmpty(_trailing) && !ShowVisualizer;

    /// <summary>Large text on the right of the expanded island (e.g. a countdown).</summary>
    string? _badge;
    public string? Badge { get => _badge; set { if (Set(ref _badge, value)) Raise(nameof(HasBadge)); } }
    public bool HasBadge => !string.IsNullOrEmpty(_badge);

    bool _isPlaying;
    public bool IsPlaying
    {
        get => _isPlaying;
        set { if (Set(ref _isPlaying, value)) { Raise(nameof(ShowVisualizer)); Raise(nameof(HasTrailing)); } }
    }
    public bool ShowVisualizer => Kind == ActivityKind.Media && _isPlaying;

    bool _isLive;
    public bool IsLive { get => _isLive; set => Set(ref _isLive, value); }

    int _priority;
    public int Priority { get => _priority; set => Set(ref _priority, value); }

    IReadOnlyList<IslandAction> _actions = Array.Empty<IslandAction>();
    public IReadOnlyList<IslandAction> Actions
    {
        get => _actions;
        set { if (Set(ref _actions, value ?? Array.Empty<IslandAction>())) Raise(nameof(HasActions)); }
    }
    public bool HasActions => _actions.Count > 0;

    public void RefreshTheme() => Raise(nameof(AccentBrush));

    public event PropertyChangedEventHandler? PropertyChanged;

    bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        Raise(name);
        return true;
    }

    void Raise(string? name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
