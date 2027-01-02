using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Isle.Core;
using Isle.Services;
using Forms = System.Windows.Forms;

namespace Isle;

/// <summary>
/// Settings, built in code from small building blocks (cards with a title, description and a
/// control). Every change applies live after a short debounce; there is no Save button.
/// </summary>
public partial class SettingsWindow : Window
{
    sealed record PageDef(string Glyph, string Title, Action Build, string Group = "", string Subtitle = "");

    readonly AppSettings _s;
    readonly DispatcherTimer _apply;
    readonly List<PageDef> _pages;
    PageDef? _current;
    TextBlock? _ampliteStatus;
    readonly List<Action> _afterApply = new();
    static string? _lastPage;

    // Windows 11 Settings colors; set by Palette() for light or dark.
    Brush CardFill = Brushes.Transparent, CardStroke = Brushes.Transparent, Divider = Brushes.Transparent, SubFill = Brushes.Transparent, Ink = Brushes.Black;
    bool? _forceDark;
    bool _dark;

    static bool SystemIsDark()
    {
        try
        {
            using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return k?.GetValue("AppsUseLightTheme") is int v && v == 0;
        }
        catch
        {
            return false;
        }
    }

    void Palette()
    {
        _dark = _forceDark ?? SystemIsDark();
        Background = Frozen(_dark ? Color.FromRgb(0x20, 0x20, 0x20) : Color.FromRgb(0xF3, 0xF3, 0xF3));
        Sidebar.Background = Brushes.Transparent;
        CardFill = Frozen(_dark ? Color.FromRgb(0x2B, 0x2B, 0x2B) : Color.FromRgb(0xFB, 0xFB, 0xFB));
        CardStroke = Frozen(_dark ? Color.FromRgb(0x1D, 0x1D, 0x1D) : Color.FromRgb(0xE5, 0xE5, 0xE5));
        Divider = Frozen(_dark ? Color.FromRgb(0x1D, 0x1D, 0x1D) : Color.FromRgb(0xEA, 0xEA, 0xEA));
        SubFill = Frozen(_dark ? Color.FromRgb(0x27, 0x27, 0x27) : Color.FromRgb(0xF6, 0xF6, 0xF6));
        Ink = Frozen(_dark ? Color.FromRgb(0xE8, 0xE8, 0xE8) : Color.FromRgb(0x1B, 0x1B, 0x1B));
    }

    void OnThemeChanged(object? sender, Microsoft.Win32.UserPreferenceChangedEventArgs e)
    {
        if (e.Category != Microsoft.Win32.UserPreferenceCategory.General || _forceDark != null) return;
        Dispatcher.InvokeAsync(() =>
        {
            bool was = _dark;
            Palette();
            if (was != _dark) Rebuild();
        });
    }

    public SettingsWindow(AppSettings current, string? page = null)
    {
        InitializeComponent();
        ThemeMode = ThemeMode.System; // Fluent styling, follows Windows light/dark
        _s = current.Clone();
        VersionText.Text = $"Version {AppInfo.VersionString}";

        _apply = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _apply.Tick += (_, _) =>
        {
            _apply.Stop();
            App.Instance.ApplySettings(_s.Clone());
            foreach (var a in _afterApply) a();
        };

        _pages = new List<PageDef>
        {
            new("\uE713", "General", BuildGeneral, "", "Startup, quiet hours and keyboard shortcuts"),
            new("\uE7F4", "Island", BuildIsland, "", "Where it sits, its size and shape, and what it shows"),
            new("\uE790", "Appearance", BuildAppearance, "", "Theme, colors and finishing touches"),
            new("\uE945", "Behavior & motion", BuildBehavior, "", "Opening, peeking, hiding and animation"),
            new("\uE81C", "Activities", BuildActivities, "What shows", "Which kinds of activity reach the island"),
            new("\uE71D", "Apps", BuildApps, "What shows", "Every app Isle has noticed"),
            new("\uE7F8", "System", BuildSystem, "What shows", "Volume, lock keys, battery, screenshots, clipboard"),
            new("\uE916", "Timers & focus", BuildTimers, "What shows", "Alarms, quick timers and focus sessions"),
            new("\uE823", "Clock & weather", BuildClock, "What shows", "The time and weather on the idle island"),
            new("\uE7B8", "File shelf", BuildShelf, "What shows", "Files you drop on the island"),
            new("\uE8D6", "Amplite", BuildAmplite, "Connections", "Your music app, on the island"),
            new("\uE7F6", "Discord", BuildDiscord, "Connections", "Voice channels and who's talking"),
            new("\uE7FC", "Live sports", BuildSports, "Connections", "Scores for your teams, and Fullcourt"),
            new("\uE71B", "Integrations", BuildIntegrations, "Connections", "The local API your apps use"),
            new("\uE946", "About & updates", BuildAbout, "Isle", "Version, updates, backups and diagnostics"),
        };

        string? group = null;
        foreach (var p in _pages)
        {
            if (p.Group != group)
            {
                group = p.Group;
                if (group.Length > 0)
                    Nav.Items.Add(new ListBoxItem
                    {
                        Style = (Style)FindResource("NavHeader"),
                        Content = new TextBlock { Text = group, FontSize = 12, FontWeight = FontWeights.SemiBold, Opacity = 0.55 },
                    });
            }
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(new TextBlock { Text = p.Glyph, FontFamily = Icons, FontSize = 15, Width = 30, VerticalAlignment = VerticalAlignment.Center });
            row.Children.Add(new TextBlock { Text = p.Title, FontSize = 14, VerticalAlignment = VerticalAlignment.Center });
            Nav.Items.Add(new ListBoxItem { Content = row, Tag = p });
        }

        Palette();
        Microsoft.Win32.SystemEvents.UserPreferenceChanged += OnThemeChanged;
        Closed += (_, _) => Microsoft.Win32.SystemEvents.UserPreferenceChanged -= OnThemeChanged;

        AppRegistry.Detected += OnAppsDetected;
        AmpliteService.StateChanged += OnAmpliteChanged;
        FullcourtLink.Changed += OnFullcourtChanged;
        DiscordService.StatusChanged += OnDiscordChanged;
        Closed += (_, _) =>
        {
            AppRegistry.Detected -= OnAppsDetected;
            AmpliteService.StateChanged -= OnAmpliteChanged;
            FullcourtLink.Changed -= OnFullcourtChanged;
            DiscordService.StatusChanged -= OnDiscordChanged;
            if (_apply.IsEnabled) { _apply.Stop(); App.Instance.ApplySettings(_s.Clone()); }
        };

        PreviewButton.Content = Row(new TextBlock { Text = "", FontFamily = Icons, VerticalAlignment = VerticalAlignment.Center },
                                    new TextBlock { Text = "Preview on the island", VerticalAlignment = VerticalAlignment.Center });
        SetPlaceholder(SearchBox, "Search settings");
        InputBindings.Add(new KeyBinding(new RelayCommand(() => { SearchBox.Focus(); SearchBox.SelectAll(); }), Key.F, ModifierKeys.Control));

        _search = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(180) };
        _search.Tick += (_, _) => { _search.Stop(); RunSearch(); };

        Select(_pages.FirstOrDefault(p => string.Equals(p.Title, page ?? _lastPage, StringComparison.OrdinalIgnoreCase)) ?? _pages[0]);
    }

    void Select(PageDef p) =>
        Nav.SelectedItem = Nav.Items.OfType<ListBoxItem>().FirstOrDefault(i => ReferenceEquals(i.Tag, p));

    readonly DispatcherTimer _search;
    string _query = "";

    /// <summary>Open a page by name (from "Isle.exe --settings System", the tray, etc.).</summary>
    public void GoTo(string page)
    {
        var p = _pages.FirstOrDefault(x => x.Title.StartsWith(page, StringComparison.OrdinalIgnoreCase));
        if (p == null) return;
        SearchBox.Text = "";
        Select(p);
    }

    void Preview_Click(object sender, RoutedEventArgs e) => App.Instance.ShowDemo("media");

    /// <summary>
    /// For the build: opens Settings in light and in dark, and saves each page as a PNG — the
    /// whole page (as if the window were tall enough) next to the sidebar.
    /// </summary>
    public static async System.Threading.Tasks.Task SnapAllAsync(AppSettings settings, string dir)
    {
        Directory.CreateDirectory(dir);
        foreach (var mode in new[] { ThemeMode.Dark, ThemeMode.Light })
        {
            var w = new SettingsWindow(settings) { ShowActivated = false, Left = 0, Top = 0 };
            w.ThemeMode = mode;
            w._forceDark = mode == ThemeMode.Dark;
            w.Palette();
            w.Show();
            w.Rebuild();
            for (int i = 0; i < w._pages.Count; i++)
            {
                w.Select(w._pages[i]);
                await w.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                await System.Threading.Tasks.Task.Delay(400);
                var name = $"{(mode == ThemeMode.Dark ? "dark" : "light")}-{i + 1:00}-{w._pages[i].Title.Replace(" & ", "-").Replace(' ', '-').ToLowerInvariant()}";
                var bg = w.Background ?? Brushes.Black;
                // The window as you'd see it, then scrolled a screen at a time for long pages.
                for (int shot = 0; shot < 4; shot++)
                {
                    SnapElement((FrameworkElement)w.Content, bg, Path.Combine(dir, $"{name}-{shot + 1}.png"));
                    if (w.Scroller.VerticalOffset >= w.Scroller.ScrollableHeight - 1) break;
                    w.Scroller.ScrollToVerticalOffset(w.Scroller.VerticalOffset + w.Scroller.ViewportHeight * 0.85);
                    await w.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                    await System.Threading.Tasks.Task.Delay(150);
                }
            }
            // Search results too.
            w.SearchBox.Text = "volume";
            await System.Threading.Tasks.Task.Delay(600);
            await w.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            SnapElement((FrameworkElement)w.Content, w.Background ?? Brushes.Black, Path.Combine(dir, $"{(mode == ThemeMode.Dark ? "dark" : "light")}-99-search.png"));
            w.Close();
        }
    }

    static void SnapElement(FrameworkElement el, Brush background, string file, double pad = 0)
    {
        double dpi = 1.5; // like a 150% display
        var inner = new Size(el.ActualWidth, Math.Min(el.ActualHeight, 5000));
        var size = new Size(inner.Width + pad * 2, inner.Height + pad * 2);
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            dc.DrawRectangle(background, null, new Rect(size));
            dc.DrawRectangle(new VisualBrush(el) { Stretch = Stretch.None, AlignmentX = AlignmentX.Left, AlignmentY = AlignmentY.Top, ViewboxUnits = BrushMappingMode.Absolute, Viewbox = new Rect(inner) },
                null, new Rect(new Point(pad, pad), inner));
        }
        var bmp = new System.Windows.Media.Imaging.RenderTargetBitmap((int)(size.Width * dpi), (int)(size.Height * dpi), 96 * dpi, 96 * dpi, PixelFormats.Pbgra32);
        bmp.Render(dv);
        var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
        enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
        using var f = File.Create(file);
        enc.Save(f);
    }

    sealed class RelayCommand : ICommand
    {
        readonly Action _run;
        public RelayCommand(Action run) => _run = run;
        public event EventHandler? CanExecuteChanged { add { } remove { } }
        public bool CanExecute(object? parameter) => true;
        public void Execute(object? parameter) => _run();
    }

    static void SetPlaceholder(TextBox box, string text)
    {
        // A light hint drawn behind the text while the box is empty.
        var hint = new VisualBrush
        {
            Stretch = Stretch.None,
            AlignmentX = AlignmentX.Left,
            Visual = new Border { Background = Brushes.Transparent, Padding = new Thickness(10, 0, 0, 0), Child = new TextBlock { Text = text, Opacity = 0.55, FontSize = box.FontSize > 0 ? box.FontSize : 13 } },
        };
        void Paint() => box.Background = box.Text.Length == 0 ? hint : null;
        box.TextChanged += (_, _) => Paint();
        box.Loaded += (_, _) => Paint();
    }

    // ───────────────────────────── search ─────────────────────────────

    void Search_TextChanged(object sender, TextChangedEventArgs e)
    {
        _search.Stop();
        _search.Start();
    }

    /// <summary>
    /// Builds every page, then keeps only the settings whose title or description match, grouped
    /// under their page and section. Everything stays fully interactive.
    /// </summary>
    void RunSearch()
    {
        _query = SearchBox.Text.Trim();
        if (_query.Length == 0)
        {
            if (Nav.SelectedItem is ListBoxItem { Tag: PageDef cur }) Show(cur);
            else Nav.SelectedIndex = 0;
            return;
        }

        _ampliteStatus = null;
        _discordStatus = null;
        _afterApply.Clear();
        Page.Children.Clear();
        Page.Children.Add(new TextBlock { Text = $"Results for \u201C{_query}\u201D", FontSize = 24, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 8) });
        var words = _query.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        int hits = 0;

        foreach (var p in _pages)
        {
            int start = Page.Children.Count;
            _group = null;
            p.Build();
            var built = Page.Children.Cast<UIElement>().Skip(start).ToList();
            for (int i = Page.Children.Count - 1; i >= start; i--) Page.Children.RemoveAt(i);

            // Matching rows, grouped under their section.
            var keep = new List<(TextBlock? section, List<Border> rows)>();
            TextBlock? section = null;
            List<Border>? current = null;
            foreach (var el in built)
            {
                var tag = (el as FrameworkElement)?.Tag as string;
                if (tag == "section") { section = (TextBlock)el; current = null; continue; }
                if (tag != "group" || el is not Border { Child: StackPanel rows }) continue;
                foreach (var row in rows.Children.OfType<Border>().ToList())
                {
                    if ((row.Tag as string)?.StartsWith("card:") != true) continue;
                    var text = ((string)row.Tag)[5..].ToLowerInvariant() + " " + p.Title.ToLowerInvariant() + " " + (section?.Text.ToLowerInvariant() ?? "");
                    if (!words.All(text.Contains)) continue;
                    if (current == null) { current = new List<Border>(); keep.Add((section, current)); }
                    current.Add(row);
                    hits++;
                }
            }
            if (keep.Count == 0) continue;

            var page = p;
            var header = new Button
            {
                Content = Row(new TextBlock { Text = page.Glyph, FontFamily = Icons, VerticalAlignment = VerticalAlignment.Center },
                              new TextBlock { Text = page.Title + "  \u203A", FontSize = 13, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center }),
                HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(0, 22, 0, 4),
                Padding = new Thickness(10, 4, 10, 5),
                ToolTip = "Open this page",
            };
            header.Click += (_, _) => GoTo(page.Title);
            Page.Children.Add(header);
            foreach (var (sec, rows) in keep)
            {
                _group = null;
                if (sec != null)
                {
                    sec.Margin = new Thickness(2, 12, 0, 6);
                    sec.FontSize = 12.5;
                    sec.Opacity = 0.75;
                    Page.Children.Add(sec);
                }
                foreach (var r in rows)
                {
                    (r.Parent as Panel)?.Children.Remove(r);
                    AddRow(r);
                }
            }
            _group = null;
        }

        if (hits == 0) Page.Children.Add(Hint("No settings match. Try a different word.", new Thickness(0, 12, 0, 0)));
        Scroller.ScrollToTop();
    }

    FontFamily Icons => (FontFamily)FindResource("Icons");

    void Changed()
    {
        _apply.Stop();
        _apply.Start();
    }

    void Nav_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if ((Nav.SelectedItem as ListBoxItem)?.Tag is PageDef p) Show(p);
    }

    void Show(PageDef p)
    {
        if (_query.Length > 0)
        {
            _query = "";
            SearchBox.Text = "";
            _search.Stop();
        }
        _current = p;
        _lastPage = p.Title;
        _ampliteStatus = null;
        _discordStatus = null;
        _afterApply.Clear();
        Page.Children.Clear();
        _group = null;
        var head = new StackPanel { Margin = new Thickness(0, 0, 0, 4) };
        head.Children.Add(new TextBlock { Text = p.Title, FontSize = 28, FontWeight = FontWeights.SemiBold });
        if (p.Subtitle.Length > 0) head.Children.Add(new TextBlock { Text = p.Subtitle, FontSize = 13.5, Opacity = 0.62, Margin = new Thickness(1, 2, 0, 0) });
        Page.Children.Add(head);
        p.Build();
        Scroller.ScrollToTop();
    }

    void Rebuild()
    {
        if (_query.Length > 0) { RunSearch(); return; }
        if (_current == null) return;
        var offset = Scroller.VerticalOffset;
        Show(_current);
        Scroller.ScrollToVerticalOffset(offset);
    }

    void OnAppsDetected() => Dispatcher.InvokeAsync(() => { if (_current?.Title == "Apps") Rebuild(); });
    void OnFullcourtChanged() => Dispatcher.InvokeAsync(() => { if (_current?.Title == "Live sports") Rebuild(); });
    void OnAmpliteChanged() => Dispatcher.InvokeAsync(UpdateAmpliteStatus);

    // ───────────────────────────── building blocks ─────────────────────────────

    // Rows of one section share a single rounded card, split by thin lines (like Windows 11 Settings).
    StackPanel? _group;
    Border? _groupBox;

    void Section(string title, string? hint = null)
    {
        _group = null;
        Page.Children.Add(new TextBlock { Text = title, FontSize = 14, FontWeight = FontWeights.SemiBold, Margin = new Thickness(2, 24, 0, 8), Tag = "section" });
        if (hint != null)
        {
            var h = Hint(hint, new Thickness(2, -2, 0, 10));
            h.Tag = "hint";
            Page.Children.Add(h);
        }
    }

    static TextBlock Hint(string text, Thickness? margin = null) => new()
    {
        Text = text,
        FontSize = 12.5,
        Opacity = 0.65,
        TextWrapping = TextWrapping.Wrap,
        LineHeight = 18,
        Margin = margin ?? new Thickness(0, 2, 0, 0),
    };

    /// <summary>A short explanation under the page title.</summary>
    void Intro(string text)
    {
        _group = null;
        var h = Hint(text, new Thickness(1, 12, 0, 4));
        h.FontSize = 13;
        h.MaxWidth = 720;
        h.HorizontalAlignment = HorizontalAlignment.Left;
        Page.Children.Add(h);
        Page.Children.Add(new Border { Height = 12 });
    }

    /// <summary>The card the next row goes into: the current one, or a new one if something else came in between.</summary>
    StackPanel CurrentGroup()
    {
        if (_group != null && _groupBox != null && Page.Children.Count > 0 && ReferenceEquals(Page.Children[^1], _groupBox)) return _group;
        var group = new StackPanel();
        // Keep tinted rows inside the rounded corners.
        group.SizeChanged += (_, e) => group.Clip = new RectangleGeometry(new Rect(e.NewSize), 7, 7);
        _group = group;
        _groupBox = new Border
        {
            Background = CardFill,
            BorderBrush = CardStroke,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Child = group,
            Margin = new Thickness(0, 0, 0, 6),
            Tag = "group",
        };
        Page.Children.Add(_groupBox);
        return group;
    }

    void AddRow(Border row)
    {
        var g = CurrentGroup();
        if (g.Children.Count > 0) g.Children.Add(new Border { Height = 1, Background = Divider, Tag = "divider" });
        g.Children.Add(row);
    }

    /// <summary>
    /// A settings row: title + description on the left, a control on the right. Indented rows
    /// (options that belong to the row above) sit a step in, on a slightly different shade.
    /// </summary>
    Border Card(string title, string? description, UIElement? control, UIElement? below = null, double indent = 0)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 24, 0) };
        text.Children.Add(new TextBlock { Text = title, FontSize = 14, TextWrapping = TextWrapping.Wrap });
        if (!string.IsNullOrEmpty(description)) text.Children.Add(Hint(description));
        grid.Children.Add(text);

        if (control != null)
        {
            if (control is FrameworkElement fe) fe.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(control, 1);
            grid.Children.Add(control);
        }

        UIElement content = grid;
        if (below != null)
        {
            var stack = new StackPanel();
            stack.Children.Add(grid);
            if (below is FrameworkElement b) b.Margin = new Thickness(0, 12, 0, 0);
            stack.Children.Add(below);
            content = stack;
        }

        var row = new Border
        {
            Background = indent > 0 ? SubFill : Brushes.Transparent,
            Padding = new Thickness(indent > 0 ? 20 + indent * 1.4 : 20, 14, 20, 14),
            MinHeight = 64,
            Child = content,
            Tag = "card:" + title + " " + description,
        };
        AddRow(row);
        return row;
    }

    CheckBox Switch(Func<bool> get, Action<bool> set, Action? after = null)
    {
        var cb = new CheckBox { Style = (Style)FindResource("Switch"), IsChecked = get(), Foreground = Ink };
        cb.Click += (_, _) =>
        {
            set(cb.IsChecked == true);
            Changed();
            after?.Invoke();
        };
        return cb;
    }

    void Toggle(string title, string? description, Func<bool> get, Action<bool> set, double indent = 0, Action? after = null) =>
        Card(title, description, Switch(get, set, after), indent: indent);

    FrameworkElement Slider(double min, double max, double step, Func<double> get, Action<double> set, Func<double, string> format, double width = 220)
    {
        var value = new TextBlock { Width = 72, TextAlignment = TextAlignment.Right, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0), Opacity = 0.8 };
        var slider = new Slider
        {
            Minimum = min,
            Maximum = max,
            TickFrequency = step,
            IsSnapToTickEnabled = true,
            Width = width,
            Value = Math.Clamp(get(), min, max),
            VerticalAlignment = VerticalAlignment.Center,
        };
        value.Text = format(slider.Value);
        slider.ValueChanged += (_, e) =>
        {
            value.Text = format(e.NewValue);
            set(e.NewValue);
            Changed();
        };
        var panel = new StackPanel { Orientation = Orientation.Horizontal };
        panel.Children.Add(slider);
        panel.Children.Add(value);
        return panel;
    }

    void SliderCard(string title, string? description, double min, double max, double step,
        Func<double> get, Action<double> set, Func<double, string> format, double indent = 0) =>
        Card(title, description, Slider(min, max, step, get, set, format), indent: indent);

    ComboBox Combo(IEnumerable<(string label, string value)> options, Func<string> get, Action<string> set, Action? after = null, double width = 260)
    {
        var box = new ComboBox { Width = width };
        foreach (var (label, value) in options) box.Items.Add(new ComboBoxItem { Content = label, Tag = value });
        var current = get();
        box.SelectedItem = box.Items.OfType<ComboBoxItem>().FirstOrDefault(i => string.Equals(i.Tag as string, current, StringComparison.OrdinalIgnoreCase))
                           ?? box.Items.OfType<ComboBoxItem>().FirstOrDefault();
        box.SelectionChanged += (_, _) =>
        {
            if (box.SelectedItem is ComboBoxItem { Tag: string v })
            {
                set(v);
                Changed();
                after?.Invoke();
            }
        };
        return box;
    }

    TextBox Text(Func<string> get, Action<string> set, double width = 260, string? tooltip = null)
    {
        var box = new TextBox { Text = get(), Width = width, ToolTip = tooltip };
        box.TextChanged += (_, _) =>
        {
            set(box.Text);
            Changed();
        };
        return box;
    }

    /// <summary>A color text box with a live swatch; only valid colors are applied.</summary>
    FrameworkElement ColorField(Func<string> get, Action<string> set)
    {
        var swatch = new Border { Width = 26, Height = 26, CornerRadius = new CornerRadius(13), BorderThickness = new Thickness(1), BorderBrush = CardStroke, Margin = new Thickness(0, 0, 10, 0) };
        var box = new TextBox { Text = get(), Width = 120 };
        void Paint()
        {
            bool ok = ThemeManager.TryParseColor(box.Text, out var col);
            swatch.Background = ok ? Frozen(col) : Brushes.Transparent;
            box.ToolTip = ok ? null : "Not a color yet — try #1C1C1E";
        }
        Paint();
        box.TextChanged += (_, _) =>
        {
            Paint();
            if (ThemeManager.TryParseColor(box.Text, out _)) { set(box.Text.Trim()); Changed(); }
        };
        var sp = new StackPanel { Orientation = Orientation.Horizontal };
        sp.Children.Add(swatch);
        sp.Children.Add(box);
        return sp;
    }

    /// <summary>Click, press the keys, done. Shows whether the shortcut actually works.</summary>
    FrameworkElement HotkeyRecorder(Func<string> get, Action<string> set, Func<bool> active)
    {
        var box = new TextBox { Width = 180, IsReadOnly = true, Cursor = Cursors.Hand, IsUndoEnabled = false, ToolTip = "Click, then press the keys" };
        var status = new TextBlock { FontSize = 12, Opacity = 0.7, Margin = new Thickness(0, 4, 0, 0), HorizontalAlignment = HorizontalAlignment.Right };
        bool recording = false;

        string Shown() => string.IsNullOrWhiteSpace(get()) ? "Off" : get().Replace("+", " + ");
        void UpdateStatus()
        {
            if (recording) return;
            status.Text = string.IsNullOrWhiteSpace(get()) ? "" : active() ? "Working" : "Not available — another app is using it";
        }
        void Stop()
        {
            recording = false;
            App.Instance.SuspendHotkeys(false);
            box.Text = Shown();
            UpdateStatus();
        }

        box.Text = Shown();
        UpdateStatus();
        _afterApply.Add(UpdateStatus);

        box.GotKeyboardFocus += (_, _) =>
        {
            recording = true;
            App.Instance.SuspendHotkeys(true);
            box.Text = "Press the keys…";
            status.Text = "Recording";
        };
        box.LostKeyboardFocus += (_, _) => { if (recording) Stop(); };
        box.PreviewKeyDown += (_, e) =>
        {
            e.Handled = true;
            var key = e.Key == Key.System ? e.SystemKey : e.Key;
            if (key == Key.Escape) { Keyboard.ClearFocus(); return; }
            if (key is Key.Back or Key.Delete && Keyboard.Modifiers == ModifierKeys.None)
            {
                set("");
                Changed();
                Keyboard.ClearFocus();
                return;
            }

            var mods = Keyboard.Modifiers;
            var parts = new List<string>();
            if (mods.HasFlag(ModifierKeys.Control)) parts.Add("Ctrl");
            if (mods.HasFlag(ModifierKeys.Alt)) parts.Add("Alt");
            if (mods.HasFlag(ModifierKeys.Shift)) parts.Add("Shift");
            if (mods.HasFlag(ModifierKeys.Windows)) parts.Add("Win");

            if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin)
            {
                box.Text = parts.Count > 0 ? string.Join(" + ", parts) + " + …" : "Press the keys…";
                return;
            }
            if (parts.Count == 0)
            {
                box.Text = "Add Ctrl, Alt, Shift or Win";
                return;
            }

            parts.Add(key is >= Key.D0 and <= Key.D9 ? ((int)(key - Key.D0)).ToString() : key.ToString());
            var text = string.Join("+", parts);
            if (!MainWindow.TryParseHotkey(text, out uint _, out uint _))
            {
                box.Text = "That key can't be used";
                return;
            }
            set(text);
            Changed();
            Keyboard.ClearFocus();
        };

        var sp = new StackPanel();
        sp.Children.Add(box);
        sp.Children.Add(status);
        return sp;
    }

    static Button Btn(string label, Action click, string? glyph = null)
    {
        object content = label;
        if (glyph != null)
        {
            var sp = new StackPanel { Orientation = Orientation.Horizontal };
            sp.Children.Add(new TextBlock { Text = glyph, FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center });
            sp.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center });
            content = sp;
        }
        var b = new Button { Content = content, MinWidth = 96, Padding = new Thickness(12, 5, 12, 6) };
        b.Click += (_, _) => click();
        return b;
    }

    static StackPanel Row(params UIElement[] items)
    {
        var sp = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var i in items)
        {
            if (i is FrameworkElement fe && sp.Children.Count > 0) fe.Margin = new Thickness(8, 0, 0, 0);
            sp.Children.Add(i);
        }
        return sp;
    }

    static string Px(double v) => $"{v:0} px";
    static string Ms(double v) => $"{v:0} ms";
    static string Pct(double v) => $"{v * 100:0}%";
    static string Times(double v) => $"{v:0.00}×";
    static string Secs(double v) => $"{v:0.0} s";

    static List<string> SplitList(string text) =>
        text.Split(new[] { ',', ';', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    static Brush Frozen(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    // ───────────────────────────── pages ─────────────────────────────

    void BuildGeneral()
    {
        Section("Startup");
        Toggle("Start Isle when I sign in", "Adds Isle to your Windows startup apps.", () => _s.StartWithWindows, v => _s.StartWithWindows = v);

        Section("Do not disturb", "Quiet mode keeps the island from popping open. Cards still appear in the pill.");
        Toggle("Do not disturb", "Also in the island's right-click menu.", () => _s.DoNotDisturb, v => _s.DoNotDisturb = v);
        Toggle("Quiet hours", "Do not disturb automatically between these times.", () => _s.QuietHoursEnabled, v => _s.QuietHoursEnabled = v, after: Rebuild);
        if (_s.QuietHoursEnabled)
            Card("Between", "24-hour time, e.g. 22:00 and 07:00", Row(
                Text(() => _s.QuietFrom, v => _s.QuietFrom = v.Trim(), 80),
                new TextBlock { Text = "and", VerticalAlignment = VerticalAlignment.Center, Opacity = 0.7 },
                Text(() => _s.QuietTo, v => _s.QuietTo = v.Trim(), 80)), indent: 24);
        Toggle("Still alert me for calls and finished timers", null, () => _s.AlertUrgentWhenQuiet, v => _s.AlertUrgentWhenQuiet = v);

        Section("Keyboard shortcuts", "Click a shortcut, then press the new keys. Backspace turns it off, Esc cancels.");
        Card("Open or close the island", null, HotkeyRecorder(() => _s.Hotkey, v => _s.Hotkey = v, () => App.Instance.HotkeysActive.open));
        Card("Hide or show the island", "Hides Isle completely; press again to bring it back.", HotkeyRecorder(() => _s.HideHotkey, v => _s.HideHotkey = v, () => App.Instance.HotkeysActive.hide));
        Card("Sound mixer", "Every app's volume and your microphone, on the island — works in the middle of a game.", HotkeyRecorder(() => _s.MixerHotkey, v => _s.MixerHotkey = v, () => App.Instance.MixerHotkeyActive));

        Section("Try it", "Put sample cards on the island to see your settings in action.");
        Card("Preview", null, Row(
            Btn("Now playing", () => App.Instance.ShowDemo("media"), Glyphs.Music),
            Btn("Timer", () => App.Instance.ShowDemo("timer"), Glyphs.Timer),
            Btn("Notification", () => App.Instance.ShowDemo("notification"), Glyphs.Bell)));
    }

    void BuildIsland()
    {
        Section("Placement", "Or just drag the pill where you want it.");
        var monitors = Forms.Screen.AllScreens
            .Select((sc, i) => ($"Display {i + 1} — {sc.Bounds.Width}×{sc.Bounds.Height}{(sc.Primary ? " (main)" : "")}", sc.DeviceName))
            .Prepend(("Follow the active window", "follow"))
            .Prepend(("Main display", ""));
        Card("Display", "Which screen the island sits on. \u201CFollow\u201D moves it to whichever screen you're working on.", Combo(monitors, () => _s.Monitor, v => _s.Monitor = v));
        Card("Position", null, Combo(new[] { ("Top left", "left"), ("Top center", "center"), ("Top right", "right") }, () => _s.Align, v => _s.Align = v));
        SliderCard("Horizontal offset", "Nudge it left or right (negative moves it left when centered).", -400, 400, 2, () => _s.OffsetX, v => _s.OffsetX = v, Px);
        Toggle("Drag the island to move it", "Grab the pill and slide it along the top of the screen, or onto another screen. It snaps to the middle.", () => _s.DragToMove, v => _s.DragToMove = v);
        Card("Back to the middle", "Main display, top center.", Btn("Reset", () =>
        {
            _s.Monitor = "";
            _s.Align = "center";
            _s.OffsetX = 0;
            Changed();
            Rebuild();
        }));
        SliderCard("Distance from top", null, 0, 80, 1, () => _s.TopOffset, v => _s.TopOffset = v, Px);

        Section("Size and shape");
        SliderCard("Overall size", "Scales everything, text included.", 0.7, 1.6, 0.05, () => _s.Scale, v => _s.Scale = v, Times);
        SliderCard("Idle pill width", "When nothing is happening.", 40, 300, 2, () => _s.IdleWidth, v => _s.IdleWidth = v, Px);
        SliderCard("Idle pill height", null, 8, 48, 1, () => _s.IdleHeight, v => _s.IdleHeight = v, Px);
        Toggle("Fit the compact pill to its content", "Short things like a timer get a shorter pill.", () => _s.CompactAutoWidth, v => _s.CompactAutoWidth = v);
        SliderCard(_s.CompactAutoWidth ? "Compact width (maximum)" : "Compact width", "When something is live but you're not hovering.", 160, 560, 2, () => _s.CompactWidth, v => _s.CompactWidth = v, Px);
        SliderCard("Compact height", null, 24, 56, 1, () => _s.CompactHeight, v => _s.CompactHeight = v, Px);
        SliderCard("Expanded width", null, 320, 620, 2, () => _s.ExpandedWidth, v => _s.ExpandedWidth = v, Px);
        SliderCard("Corner roundness", "100% is a full pill.", 0, 1, 0.05, () => _s.Roundness, v => _s.Roundness = v, Pct);

        Section("The pill shows", "When something is live and you're not hovering.");
        Toggle("Artwork or icon", null, () => _s.CompactShowArt, v => _s.CompactShowArt = v);
        Toggle("Title", null, () => _s.CompactShowTitle, v => _s.CompactShowTitle = v);
        Toggle("Visualizer, countdown or score", null, () => _s.CompactShowTrailing, v => _s.CompactShowTrailing = v);
        Toggle("Thin progress line", null, () => _s.CompactShowProgress, v => _s.CompactShowProgress = v);
        Toggle("Live dot", "For calls, live games and other live activities.", () => _s.CompactShowLiveDot, v => _s.CompactShowLiveDot = v);

        Section("The open island shows");
        Toggle("App name", null, () => _s.ExpandedShowSource, v => _s.ExpandedShowSource = v);
        Toggle("Progress bar and times", null, () => _s.ExpandedShowProgress, v => _s.ExpandedShowProgress = v);
        Toggle("Buttons", "Play/pause, skip, open, dismiss…", () => _s.ExpandedShowActions, v => _s.ExpandedShowActions = v);
        Toggle("\"2 of 3\" when several things are live", null, () => _s.ExpandedShowCount, v => _s.ExpandedShowCount = v);

        Section("When nothing is happening");
        Toggle("Hide the pill when nothing is happening", null, () => _s.HideWhenIdle, v => _s.HideWhenIdle = v);
        Card("When a window is maximized", "Browser tabs live up there. Stepping aside keeps the empty pill out of their way.",
            Combo(new[] { ("Stay put", "stay"), ("Hide the idle pill", "hideidle") }, () => _s.MaximizedBehavior, v => _s.MaximizedBehavior = v));


        Section("Second activity");
        Toggle("Show a second live activity as a bubble", "When two things are live (say music and a timer), the other one sits in a small bubble beside the pill. Click it to switch.",
            () => _s.CompanionBubble, v => _s.CompanionBubble = v);
    }

    void BuildClock()
    {
        Section("Clock");
        Toggle("Show the time in the idle pill", "Widen the idle pill a bit if the time doesn't fit.", () => _s.IdleShowClock, v => _s.IdleShowClock = v);

        Section("Weather", "Shown on the open idle island (and next to the time in the idle pill). From Open-Meteo — free, no account.");
        Toggle("Show the weather", null, () => _s.IdleShowWeather, v => _s.IdleShowWeather = v);
        var place = new TextBlock { FontSize = 12.5, Opacity = 0.7, Margin = new Thickness(0, 4, 0, 0), TextWrapping = TextWrapping.Wrap };
        void ShowPlace() => place.Text = _s.WeatherPlace.Length > 0
            ? $"Using {_s.WeatherPlace}" + (WeatherService.Current is { } w ? $" \u2014 {Math.Round(w.Temp)}{w.Unit}, {w.Text}" : "")
            : "Type a city or ZIP and press Find.";
        ShowPlace();
        var loc = new TextBox { Text = _s.WeatherLocation, Width = 200 };
        var find = Btn("Find", () => { }, "\uE721");
        async void Find()
        {
            var q = loc.Text.Trim();
            if (q.Length == 0)
            {
                _s.WeatherLocation = _s.WeatherPlace = "";
                _s.WeatherLat = _s.WeatherLon = 0;
                Changed();
                ShowPlace();
                return;
            }
            find.IsEnabled = false;
            place.Text = "Looking it up\u2026";
            try
            {
                var r = await WeatherService.FindAsync(q);
                if (r == null) { place.Text = $"Couldn't find \u201C{q}\u201D. Try \u201CCity, State\u201D."; return; }
                _s.WeatherLocation = q;
                (_s.WeatherPlace, _s.WeatherLat, _s.WeatherLon) = r.Value;
                Changed();
                place.Text = $"Using {_s.WeatherPlace}";
            }
            catch (Exception ex)
            {
                place.Text = "Couldn't reach the weather service: " + ex.Message;
            }
            finally
            {
                find.IsEnabled = true;
            }
        }
        find.Click += (_, _) => Find();
        loc.KeyDown += (_, e) => { if (e.Key == Key.Enter) Find(); };
        var locRow = new StackPanel();
        locRow.Children.Add(Row(loc, find));
        locRow.Children.Add(place);
        Card("Location", "e.g. Holmdel, NJ \u2014 or a ZIP code. Clear it to turn weather off.", locRow);
        Card("Units", null, Combo(new[] { ("Automatic", "auto"), ("Fahrenheit", "f"), ("Celsius", "c") }, () => _s.WeatherUnits, v => _s.WeatherUnits = v));
    }

    void BuildShelf()
    {
        Toggle("Drop files on the island", "Drag files onto the island to keep them handy, then drag them out wherever you need them. The shelf keeps the files' locations, not copies.",
            () => _s.ShelfEnabled, v => _s.ShelfEnabled = v, after: Rebuild);
        if (!_s.ShelfEnabled) return;

        Section("Options");
        Toggle("Show the shelf in the pill", "A small \u201CShelf \u00B7 3 files\u201D card while it holds files. Off: open it from the right-click menu or the open island.", () => _s.ShelfInPill, v => _s.ShelfInPill = v);
        Toggle("Take files off the shelf once dropped somewhere", "Off: they stay until you remove them.", () => _s.ShelfRemoveAfterDrag, v => _s.ShelfRemoveAfterDrag = v);

        Section("On the shelf now");
        Card(Shelf.Items.Count == 0 ? "Empty" : Shelf.Items.Count == 1 ? "1 file" : $"{Shelf.Items.Count} files",
            Shelf.Items.Count == 0 ? "Drag files onto the island to add some." : string.Join(", ", Shelf.Items.Take(4).Select(Shelf.DisplayName)) + (Shelf.Items.Count > 4 ? "\u2026" : ""),
            Row(Btn("Open the shelf", () => App.Instance.OpenShelf(), Glyphs.Open), Btn("Clear", () => { Shelf.Clear(); Rebuild(); })));
    }

    void BuildAppearance()
    {
        Section("Theme");
        var tiles = new WrapPanel();
        foreach (var (label, key) in new[] { ("Midnight", "midnight"), ("Graphite", "graphite"), ("Glass", "glass"), ("Frost", "frost"), ("Custom", "custom") })
            tiles.Children.Add(ThemeTile(label, key));
        Card("Island theme", "How the island looks. Midnight is true black, like the real thing.", null, tiles);

        if (_s.Theme == "custom")
        {
            var c = _s.CustomTheme;
            Card("Background", "#RRGGBB, or #AARRGGBB for see-through", ColorField(() => c.Background, v => c.Background = v), indent: 24);
            Card("Text", null, ColorField(() => c.Foreground, v => c.Foreground = v), indent: 24);
            Card("Secondary text", null, ColorField(() => c.Secondary, v => c.Secondary = v), indent: 24);
            Card("Border", null, ColorField(() => c.Border, v => c.Border = v), indent: 24);
            Card("Buttons", null, ColorField(() => c.Button, v => c.Button = v), indent: 24);
            Card("Buttons on hover", null, ColorField(() => c.ButtonHover, v => c.ButtonHover = v), indent: 24);
        }

        Section("Accent");
        bool auto = !ThemeManager.TryParseColor(_s.Accent, out _);
        Toggle("Match the content", "Accent comes from album art, team colors and app colors.", () => auto, v => _s.Accent = v ? "auto" : "#0A84FF", after: Rebuild);
        if (!auto)
        {
            var swatches = new WrapPanel();
            foreach (var hex in new[] { "#0A84FF", "#30D158", "#FF9F0A", "#FF375F", "#BF5AF2", "#64D2FF", "#FFD60A", "#FFFFFF" })
            {
                var color = (Color)ColorConverter.ConvertFromString(hex);
                var sw = new Button
                {
                    Width = 30, Height = 30, Margin = new Thickness(0, 0, 8, 0), Padding = new Thickness(0),
                    Background = Frozen(color), ToolTip = hex,
                    BorderThickness = new Thickness(string.Equals(_s.Accent, hex, StringComparison.OrdinalIgnoreCase) ? 3 : 1),
                };
                sw.Click += (_, _) => { _s.Accent = hex; Changed(); Rebuild(); };
                swatches.Children.Add(sw);
            }
            Card("Accent color", "Pick one, or type any color.", ColorField(() => _s.Accent, v => _s.Accent = v), swatches, indent: 24);
        }

        Section("Look");
        SliderCard("Opacity", null, 0.4, 1, 0.05, () => _s.Opacity, v => _s.Opacity = v, Pct);
        SliderCard("Border", "Outline thickness (the color comes from the theme).", 0, 3, 0.5, () => _s.BorderThickness, v => _s.BorderThickness = v, v => $"{v:0.#} px");
        var fonts = Fonts.SystemFontFamilies.Select(f => f.Source).OrderBy(n => n).Select(n => (n, n)).Prepend(("Segoe UI Variable (default)", ""));
        Card("Font", null, Combo(fonts, () => _s.FontFamily, v => _s.FontFamily = v));
        Card("Music visualizer", "\u201CFollows the sound\u201D reads your speakers' level 30 times a second while music is on screen.",
            Combo(new[] { ("Follows the sound", "real"), ("Animated", "animated"), ("Still bars", "off") }, () => _s.VisualizerMode, v => _s.VisualizerMode = v));
        Toggle("Artwork glow", "Album-art colors softly fill the open music card.", () => _s.ArtworkGlow, v => _s.ArtworkGlow = v, after: Rebuild);
        if (_s.ArtworkGlow)
            SliderCard("Glow strength", null, 0.1, 0.7, 0.05, () => _s.GlowStrength, v => _s.GlowStrength = v, Pct, 24);
        Toggle("Tint the outline with the activity's color", "A thin colored ring around the pill.", () => _s.AccentBorder, v => _s.AccentBorder = v);
    }

    /// <summary>A small picture of the island in a theme, on a wallpaper-ish backdrop. Click to use it.</summary>
    FrameworkElement ThemeTile(string label, string key)
    {
        var (bg, fg, sec, border) = ThemeManager.PreviewColors(_s, key);
        bool selected = string.Equals(_s.Theme, key, StringComparison.OrdinalIgnoreCase) || (key == "midnight" && string.IsNullOrEmpty(_s.Theme));

        var pill = new Border
        {
            Width = 84, Height = 24, CornerRadius = new CornerRadius(12),
            Background = Frozen(bg), BorderBrush = Frozen(border), BorderThickness = new Thickness(border.A > 0 ? 1 : 0),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 10, 0, 0),
        };
        var inside = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
        inside.Children.Add(new Border { Width = 12, Height = 12, CornerRadius = new CornerRadius(3), Background = Frozen(Color.FromRgb(0xFF, 0x45, 0x8A)) });
        inside.Children.Add(new Border { Width = 34, Height = 4, CornerRadius = new CornerRadius(2), Background = Frozen(fg), Margin = new Thickness(6, 0, 0, 0) });
        inside.Children.Add(new Border { Width = 14, Height = 4, CornerRadius = new CornerRadius(2), Background = Frozen(sec), Margin = new Thickness(5, 0, 0, 0) });
        pill.Child = inside;

        var backdrop = new Border
        {
            Height = 62,
            CornerRadius = new CornerRadius(6, 6, 0, 0),
            Background = new LinearGradientBrush(Color.FromRgb(0x6B, 0x7F, 0xA8), Color.FromRgb(0x2E, 0x36, 0x4C), 60),
            Child = pill,
        };
        var name = new TextBlock { Text = label, FontSize = 13, Margin = new Thickness(10, 7, 10, 8) };
        var stack = new StackPanel();
        stack.Children.Add(backdrop);
        stack.Children.Add(name);

        var tile = new Border
        {
            Width = 114,
            Margin = new Thickness(0, 0, 8, 8),
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(selected ? 2 : 1),
            Background = SubFill,
            Child = stack,
            Cursor = Cursors.Hand,
            ToolTip = label,
        };
        if (selected) tile.SetResourceReference(Border.BorderBrushProperty, SystemColors.AccentColorBrushKey);
        else tile.BorderBrush = CardStroke;
        tile.MouseLeftButtonUp += (_, _) =>
        {
            if (selected) return;
            _s.Theme = key;
            Changed();
            Rebuild();
        };
        return tile;
    }

    /// <summary>The island was dragged somewhere while this window is open: keep the copy in step.</summary>
    public void SyncPlacement(string monitor, string align, double offsetX)
    {
        _s.Monitor = monitor;
        _s.Align = align;
        _s.OffsetX = offsetX;
        if (_current?.Title == "Island") Rebuild();
    }

    void BuildBehavior()
    {
        Section("Opening and closing");
        Toggle("Open on hover", "Off: click the pill to open it.", () => _s.HoverToExpand, v => _s.HoverToExpand = v);
        SliderCard("Hover delay", "How long to hover before it opens.", 0, 1000, 10, () => _s.HoverDelayMs, v => _s.HoverDelayMs = (int)v, Ms, 24);
        SliderCard("Close delay", "How long it stays open after the mouse leaves.", 0, 2000, 20, () => _s.CollapseDelayMs, v => _s.CollapseDelayMs = (int)v, Ms);
        Toggle("Clicking the open island opens the activity", "The game page, the downloaded file, the notification's link…", () => _s.ClickOpensActivity, v => _s.ClickOpensActivity = v);
        Toggle("Scroll on the island to switch activities", null, () => _s.ScrollToSwitch, v => _s.ScrollToSwitch = v);
        Toggle("Scroll on an open music or volume card to change the volume", null, () => _s.ScrollAdjustsVolume, v => _s.ScrollAdjustsVolume = v);
        Toggle("Click the progress bar to jump", "Seek in a song, or set the volume.", () => _s.ClickToSeek, v => _s.ClickToSeek = v);

        Section("Peek", "A peek is when the island opens by itself for a moment because something happened.");
        Toggle("Peek when something new happens", "Fine-tune per activity type and per app on the Activities and Apps pages.", () => _s.PeekOnNewActivity, v => _s.PeekOnNewActivity = v);
        Card("Peek style", "Bump shows the new thing in the pill with a little pulse, without opening.",
            Combo(new[] { ("Open the island", "expand"), ("Bump", "bump") }, () => _s.PeekStyle, v => _s.PeekStyle = v), indent: 24);
        SliderCard("Peek length", null, 1.5, 12, 0.5, () => _s.PeekSeconds, v => _s.PeekSeconds = v, Secs, 24);

        Section("Hiding");
        Toggle("Hide while a game or video is fullscreen", null, () => _s.HideInFullscreen, v => _s.HideInFullscreen = v);
        Card("Hide while these apps are in front", "Program names, comma-separated \u2014 e.g. obs64, Photoshop, VALORANT. Find them in Task Manager \u203A Details.",
            Text(() => string.Join(", ", _s.HideForApps), v => _s.HideForApps = SplitList(v), 260));


        Section("Motion");
        SliderCard("Animation speed", null, 0.5, 2.5, 0.05, () => _s.AnimationSpeed, v => _s.AnimationSpeed = v, Times);
        SliderCard("Springiness", "How much it overshoots when opening. 0 = no bounce.", 0, 0.8, 0.02, () => _s.Springiness, v => _s.Springiness = v, Pct);
        Toggle("Reduce motion", "Quick fades instead of springs.", () => _s.ReduceMotion, v => _s.ReduceMotion = v);

        Section("Performance");
        int hz = Native.RefreshRate(null);
        Card("Animation frame rate", $"Match your display ({hz} Hz) for the smoothest motion, or cap it to save power.",
            Combo(new[] { ($"Match the display ({hz} Hz)", "0"), ("120 fps", "120"), ("60 fps", "60"), ("30 fps (battery saver)", "30") },
                () => _s.FrameRate.ToString(), v => _s.FrameRate = int.TryParse(v, out var f) ? f : 0));
        Toggle("Give unused memory back to Windows", "After 30 quiet seconds. Keeps Isle's footprint small; costs nothing noticeable.", () => _s.TrimMemory, v => _s.TrimMemory = v);
    }

    void BuildActivities()
    {
        Intro("Turn whole types of activity on or off, choose which may peek, and set priority — when several things are live, the highest priority gets the pill.");

        KindBlock("media", "Now playing", "Album art and controls for Spotify, browsers, Media Player, Amplite and any app that uses Windows media controls.", () =>
        {
            Toggle("Peek when the track changes", null, () => _s.MediaPeekOnTrackChange, v => _s.MediaPeekOnTrackChange = v, 24);
            SliderCard("Hide paused music after", "0 keeps it until the app closes.", 0, 120, 1, () => _s.MediaHidePausedAfterMinutes, v => _s.MediaHidePausedAfterMinutes = (int)v, v => v == 0 ? "Never" : $"{v:0} min", 24);
            Toggle("Synced lyrics", "The current line on the open music card, in time with the song. Lyrics come from LRCLIB (free, no account); Isle sends it only the song's title, artist, album and length.",
                () => _s.Lyrics, v => _s.Lyrics = v, 24, Rebuild);
            if (_s.Lyrics)
            {
                Toggle("Lyrics in the pill too", "The line replaces the song title in the small pill.", () => _s.LyricsInCompact, v => _s.LyricsInCompact = v, 48);
                SliderCard("Lyrics timing", "Nudge it if lines show too late (+) or too early (−).", -2000, 2000, 100,
                    () => _s.LyricsOffsetMs, v => _s.LyricsOffsetMs = (int)v, v => v == 0 ? "In sync" : $"{(v > 0 ? "+" : "")}{v / 1000:0.0} s", 48);
            }
        });
        KindBlock("timer", "Timers", "Countdowns from the island, tray menu or your apps.");
        KindBlock("download", "Downloads & copies", "Live progress for browser downloads and for copies and moves in Strata.", () =>
        {
            Card("Folder", "Leave empty for your Windows Downloads folder.", Text(() => _s.DownloadsFolder, v => _s.DownloadsFolder = v.Trim(), 280), indent: 24);
            Toggle("Strata copies and moves", "Progress, speed and time left while Strata copies, with a card that opens the folder when it's done. Nothing to set up in Strata.",
                () => _s.StrataEnabled, v => _s.StrataEnabled = v, 24);
        });
        KindBlock("call", "Calls & microphone", "Teams, Discord, Zoom, Phone Link, WhatsApp… detected from microphone use, with a call timer.", () =>
        {
            Toggle("Also show other apps using the microphone", "A privacy indicator for anything that isn't a calling app.", () => _s.ShowAnyMicUse, v => _s.ShowAnyMicUse = v, 24);
        });
        KindBlock("notification", "Windows notifications", "Experimental. Windows may refuse access to apps that aren't from the Store; your own apps can always notify through the local API.");
        KindBlock("sports", "Live sports", "Scores for your teams. Set leagues and teams on the Live sports page.");
        KindBlock("custom", "From your apps", "Activities that Amplite-style integrations, Savor, Fullcourt or scripts post through the local API.");
        KindBlock("system", "System", "Volume, battery, Caps Lock, screenshots and clipboard. Pick which on the System page.");
        KindBlock("update", "Isle updates", "The card that offers a new version of Isle.");
    }

    void KindBlock(string key, string title, string description, Action? extras = null)
    {
        var rule = _s.Kind(key);
        Section(title, description);
        Toggle("Show", null, () => rule.Enabled, v => rule.Enabled = v, after: Rebuild);
        if (!rule.Enabled) return;
        Toggle("Allow peeking", null, () => rule.Peek, v => rule.Peek = v);
        SliderCard("Priority", "Raise it to win the pill over other activities.", -50, 50, 5, () => rule.Boost, v => rule.Boost = (int)v, v => v == 0 ? "Normal" : v > 0 ? $"+{v:0}" : $"{v:0}");
        extras?.Invoke();
    }

    void BuildApps()
    {
        Intro("Every app Isle has noticed, so you can choose exactly what reaches the island. Apps appear here the first time they play, call, notify or connect.");
        Page.Children.Add(Row(
            Btn("Show all again", () => { AppRegistry.ResetAll(); Rebuild(); }, "")));

        var all = AppRegistry.All.ToList();
        if (all.Count == 0)
        {
            Card("Nothing detected yet", "Play some music or start a call and come back.", null);
            return;
        }

        foreach (var group in all.GroupBy(r => r.Category).OrderBy(g => Array.IndexOf(AppRegistry.Categories.Keys.ToArray(), g.Key)))
        {
            Section(AppRegistry.Categories.TryGetValue(group.Key, out var label) ? label : group.Key);
            foreach (var rule in group.OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase))
                AppCard(rule);
        }
    }

    void AppCard(AppRule rule)
    {
        var r = rule;
        var controls = new StackPanel { Orientation = Orientation.Horizontal };

        var peek = new CheckBox { Content = "Peek", IsChecked = r.Peek, IsEnabled = r.Enabled, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 14, 0) };
        peek.Click += (_, _) => { r.Peek = peek.IsChecked == true; AppRegistry.Update(r); };

        var priority = new ComboBox { Width = 110, IsEnabled = r.Enabled, Margin = new Thickness(0, 0, 14, 0), ToolTip = "Priority" };
        foreach (var (lbl, val) in new[] { ("Low", -30), ("Normal", 0), ("High", 30), ("Highest", 60) })
            priority.Items.Add(new ComboBoxItem { Content = lbl, Tag = val });
        priority.SelectedItem = priority.Items.OfType<ComboBoxItem>().OrderBy(i => Math.Abs((int)i.Tag - r.Boost)).First();
        priority.SelectionChanged += (_, _) => { if (priority.SelectedItem is ComboBoxItem { Tag: int v }) { r.Boost = v; AppRegistry.Update(r); } };

        var show = new CheckBox { Style = (Style)FindResource("Switch"), IsChecked = r.Enabled, Foreground = Ink };
        show.Click += (_, _) =>
        {
            r.Enabled = show.IsChecked == true;
            peek.IsEnabled = priority.IsEnabled = r.Enabled;
            AppRegistry.Update(r);
        };

        var forget = new Button
        {
            Content = new TextBlock { Text = "", FontFamily = Icons },
            ToolTip = "Forget this app",
            Margin = new Thickness(14, 0, 0, 0),
            Padding = new Thickness(8, 4, 8, 4),
        };
        forget.Click += (_, _) => { AppRegistry.Forget(r.Key); Rebuild(); };

        controls.Children.Add(peek);
        controls.Children.Add(priority);
        controls.Children.Add(show);
        controls.Children.Add(forget);

        var seen = r.LastSeen == default ? "" : $"Last seen {Ago(r.LastSeen)}";
        Card(r.Name, seen, controls);
    }

    static string Ago(DateTime t)
    {
        var d = DateTime.Now - t;
        if (d < TimeSpan.FromMinutes(2)) return "just now";
        if (d < TimeSpan.FromHours(1)) return $"{(int)d.TotalMinutes} min ago";
        if (d < TimeSpan.FromDays(1)) return $"{(int)d.TotalHours} hr ago";
        return t.ToString("MMM d", CultureInfo.CurrentCulture);
    }

    void BuildAmplite()
    {
        Intro("Isle talks to Amplite on this PC through Amplite's local API — the same one Mantel and the Stream Deck plugin use. Nothing to set up in Amplite.");

        _ampliteStatus = new TextBlock { FontSize = 13, TextWrapping = TextWrapping.Wrap };
        Card("Status", null, _ampliteStatus);
        UpdateAmpliteStatus();

        Section("Integration");
        Toggle("Show Amplite on the island", "Cover, song, live progress and controls.", () => _s.AmpliteEnabled, v => _s.AmpliteEnabled = v);
        Toggle("Prefer Amplite over Spotify", "While Amplite has a song, hide the Spotify app's media card (Amplite sometimes plays through it in the background).", () => _s.AmplitePreferOverSpotify, v => _s.AmplitePreferOverSpotify = v);

        Section("Controls on the card");
        Toggle("Like button", "Adds or removes the song from your Liked Songs.", () => _s.AmpliteShowLike, v => _s.AmpliteShowLike = v);
        Toggle("EQ preset picker", "Switch Amplite's equalizer presets right from the island (when Amplite's engine is playing).", () => _s.AmpliteShowEq, v => _s.AmpliteShowEq = v);
        Toggle("Show the EQ preset next to \"Amplite\"", null, () => _s.AmpliteShowEqInTitle, v => _s.AmpliteShowEqInTitle = v);

        Section("Quick controls");
        Card("Send to Amplite", null, Row(
            Btn("Play / pause", () => AmpliteService.Command("toggle"), Glyphs.Play),
            Btn("Next", () => AmpliteService.Command("next"), Glyphs.Next),
            Btn("Vol −", () => AmpliteService.Command("vol:-10")),
            Btn("Vol +", () => AmpliteService.Command("vol:+10"))));
    }

    TextBlock? _discordStatus;

    void BuildDiscord()
    {
        Intro("While you're in a voice channel, the island shows the channel, who's talking right now (their picture and name in the pill) and Mute / Deafen buttons that work on Discord itself. It talks to the Discord app on this PC.");

        Toggle("Show Discord voice on the island", "Replaces the plain \"On a call\" card for Discord. Needs Calls turned on (Activities page).", () => _s.DiscordVoice, v => _s.DiscordVoice = v, after: Rebuild);
        if (!_s.DiscordVoice) return;

        _discordStatus = new TextBlock { FontSize = 13, TextWrapping = TextWrapping.Wrap, MaxWidth = 300, VerticalAlignment = VerticalAlignment.Center, Tag = DiscordService.SignedIn };
        Card("Status", null, Row(_discordStatus,
            Btn(DiscordService.SignedIn ? "Sign out" : "Connect", () =>
            {
                if (DiscordService.SignedIn) DiscordService.SignOut();
                else DiscordService.RequestSignIn();
            })));
        UpdateDiscordStatus();

        Section("Show");
        Toggle("Who's talking in the pill", "Their picture and name replace the channel while they talk.", () => _s.DiscordShowSpeaker, v => _s.DiscordShowSpeaker = v);
        Toggle("Peek when you join a channel", null, () => _s.DiscordPeekOnJoin, v => _s.DiscordPeekOnJoin = v);

        Section("Your Discord application", "Discord only lets voice apps work for the people who made them, so Isle signs in with an app you own. One-time setup, about two minutes:");
        Page.Children.Add(Hint(
            "1. Open the Discord Developer Portal and click New Application (any name, e.g. \"Isle\").\n" +
            "2. Go to OAuth2. Copy the Client ID and paste it below. Click Reset Secret, copy it and paste it below.\n" +
            "3. Still on OAuth2, under Redirects add http://localhost and save.\n" +
            "4. Press Connect above, then click Authorize in the Discord window that pops up.",
            new Thickness(0, 0, 0, 8)));
        Card("Developer Portal", null, Btn("Open", () => Ui.OpenUrl("https://discord.com/developers/applications"), Glyphs.Open));
        Card("Application (client) ID", "A long number.", Text(() => _s.DiscordClientId, v => _s.DiscordClientId = new string(v.Where(char.IsDigit).ToArray()), 240));

        var secret = new PasswordBox { Width = 240 };
        bool hasSecret = DiscordTokens.Load().ClientSecret.Length > 0;
        var secretNote = Hint(hasSecret ? "Saved (encrypted for your Windows account)." : "Not set.");
        secret.PasswordChanged += (_, _) =>
        {
            if (secret.Password.Trim().Length == 0) return;
            DiscordTokens.SetSecret(secret.Password);
            secretNote.Text = "Saved (encrypted for your Windows account). Press Connect.";
        };
        var secretBox = new StackPanel();
        secretBox.Children.Add(secret);
        secretBox.Children.Add(secretNote);
        Card("Client secret", "Stays on this PC and is never included when you export settings.", secretBox);
    }

    void UpdateDiscordStatus()
    {
        if (_discordStatus == null) return;
        _discordStatus.Text = !_s.Kind("call").Enabled ? "Calls are turned off on the Activities page."
            : DiscordService.Status == "Off" ? "Starting…" : DiscordService.Status;
    }

    void OnDiscordChanged() => Dispatcher.InvokeAsync(() =>
    {
        if (_current?.Title != "Discord" || _discordStatus == null) return;
        // Signing in or out flips the button between Connect and Sign out.
        if (_discordStatus.Tag is bool was && was != DiscordService.SignedIn) { Rebuild(); return; }
        UpdateDiscordStatus();
    });

    void UpdateAmpliteStatus()
    {
        if (_ampliteStatus == null) return;
        _ampliteStatus.Text = !AmpliteService.IsConnected
            ? (_s.AmpliteEnabled ? "Amplite isn't running." : "Integration is off.")
            : $"Connected to Amplite {AmpliteService.Version}{(AmpliteService.IsPlaying ? " — playing" : AmpliteService.HasTrack ? " — paused" : " — nothing playing")}";
    }

    void BuildSports()
    {
        Intro("Live scores from ESPN — the same data Fullcourt uses. Turn the whole type on or off on the Activities page.");

        Section("Fullcourt");
        var app = FullcourtLink.AppPath;
        Card(app != null ? "Fullcourt for Windows is installed" : "Fullcourt for Windows isn't installed",
            app ?? "Games open on the Fullcourt website instead. Get the app from Fullcourt's GitHub Releases.",
            Row(Btn("Open Fullcourt", () => FullcourtLink.OpenInFullcourt(), Glyphs.Open),
                app == null ? Btn("Get the app", () => Ui.OpenUrl("https://github.com/larosa023/fullcourt/releases/latest"), Glyphs.Download) : new TextBlock()));
        Card("Open games in", "Auto uses the app when it's installed, otherwise the site. Leagues Fullcourt doesn't cover open on ESPN.",
            Combo(new[]
            {
                ("Auto (app, else site)", "auto"), ("Fullcourt app", "app"), ("Fullcourt website", "site"), ("ESPN", "espn"), ("A custom link", "custom"),
            }, () => _s.SportsOpenIn, v => _s.SportsOpenIn = v, Rebuild));
        if (_s.SportsOpenIn == "custom")
            Card("Custom link", null, Text(() => _s.SportsOpenUrl, v => _s.SportsOpenUrl = v.Trim(), 280), indent: 24);
        Card("Fullcourt website", "The GitHub Pages copy by default.", Text(() => _s.FullcourtSiteUrl, v => _s.FullcourtSiteUrl = v.Trim(), 280));

        Toggle("Follow Fullcourt", "Use the favorite teams you pick in Fullcourt, and track games you send with \"Show on Isle\".", () => _s.SportsUseFullcourt, v => _s.SportsUseFullcourt = v);

        var synced = FullcourtLink.Favorites.Count == 0
            ? "Nothing yet. In Fullcourt, make a team your team (turn on Settings → Isle on the website)."
            : string.Join(", ", FullcourtLink.Favorites.Select(f => $"{f.Name} ({f.League.ToUpperInvariant()})"));
        var trackedText = FullcourtLink.Tracked.Count == 0 ? "No games" : $"{FullcourtLink.Tracked.Count} game{(FullcourtLink.Tracked.Count == 1 ? "" : "s")}";
        Card("From Fullcourt", $"Your teams: {synced}\nTracking: {trackedText}" +
            (FullcourtLink.LastSync == default ? "" : $"\nLast synced {Ago(FullcourtLink.LastSync)}"),
            Btn("Clear", () => { FullcourtLink.ClearSynced(); Rebuild(); }), indent: 24);

        Section("Your teams in Isle");
        Card("Leagues", "nba, wnba, ncaam, ncaaw, nfl, ncaaf, mlb, nhl, mls, epl, laliga, ucl",
            Text(() => string.Join(", ", _s.SportsLeagues), v => _s.SportsLeagues = SplitList(v).Select(x => x.ToLowerInvariant()).ToList(), 280));
        Card("Favorite teams", "ESPN abbreviations like NY, BKN, NYG. Prefix a league if one is shared: nfl:NYJ. Added to the ones Fullcourt syncs.",
            Text(() => string.Join(", ", _s.FavoriteTeams), v => _s.FavoriteTeams = SplitList(v), 280));
        Toggle("Show every live game in those leagues", "Not just your favorites.", () => _s.SportsShowAllLive, v => _s.SportsShowAllLive = v);
        Toggle("Peek on score changes", "Never for basketball — it scores too often.", () => _s.SportsPeekOnScore, v => _s.SportsPeekOnScore = v);
    }

    void BuildIntegrations()
    {
        Intro("A small API on this PC lets your apps (Savor, Fullcourt, scripts) put live activities on the island. Which apps may show is on the Apps page.");
        Section("Local API");
        Toggle("Enable the local API", "Listens on 127.0.0.1 only — never on your network.", () => _s.ApiEnabled, v => _s.ApiEnabled = v);
        Card("Port", null, Text(() => _s.ApiPort.ToString(), v => { if (int.TryParse(v, out var p) && p is > 1024 and < 65536) _s.ApiPort = p; }, 90));
        Card("Websites allowed to call it", "Desktop apps are always allowed. Sites need listing, e.g. https://fullcourt.netlify.app (localhost always works).",
            Text(() => string.Join(", ", _s.AllowedOrigins), v => _s.AllowedOrigins = SplitList(v).Select(o => o.TrimEnd('/')).ToList(), 280));

        Section("Try it");
        var sample = new TextBox
        {
            IsReadOnly = true,
            TextWrapping = TextWrapping.Wrap,
            FontFamily = new FontFamily("Cascadia Mono, Consolas"),
            FontSize = 12,
            Text = $"curl -X POST http://127.0.0.1:{_s.ApiPort}/v1/activities -H \"Content-Type: application/json\" " +
                   "-d \"{\\\"app\\\":\\\"Savor\\\",\\\"id\\\":\\\"dinner\\\",\\\"title\\\":\\\"Pasta is ready\\\",\\\"glyph\\\":\\\"check\\\",\\\"ttl\\\":30}\"",
        };
        Card("Example", "Full reference: docs/integration.md in the Isle repo.", null, sample);
        Card("Documentation", null, Btn("Open API docs", () => Ui.OpenUrl($"https://github.com/{UpdateService.Repo}/blob/main/docs/integration.md"), Glyphs.Open));
    }

    void BuildSystem()
    {
        Intro("Little system moments, shown the way the island does everything else. Turn the whole type off on the Activities page.");

        Section("Volume");
        Toggle("Show volume changes", "A slim volume pill when you change the volume or mute. Scroll on it, or click the bar, to adjust.", () => _s.VolumeHud, v => _s.VolumeHud = v);

        Section("Keyboard");
        Toggle("Caps Lock and Num Lock", "Shows when either one turns on or off.", () => _s.LockKeys, v => _s.LockKeys = v);

        Section("Battery", "Only on PCs with a battery.");
        Toggle("Charging and low-battery alerts", null, () => _s.BatteryAlerts, v => _s.BatteryAlerts = v);
        SliderCard("Warn me at", null, 5, 50, 5, () => _s.BatteryLowPercent, v => _s.BatteryLowPercent = (int)v, v => $"{v:0}%", 24);

        Section("Screenshots");
        Toggle("Show new screenshots", "Print Screen and Snipping Tool save to Pictures \u203A Screenshots. Open, copy or find them from the island.", () => _s.Screenshots, v => _s.Screenshots = v);

        Section("Clipboard");
        Toggle("Flash when something is copied", null, () => _s.ClipboardFlash, v => _s.ClipboardFlash = v, after: Rebuild);
        if (_s.ClipboardFlash)
            Toggle("Show what was copied", "Off: just the length. Careful with passwords.", () => _s.ClipboardShowText, v => _s.ClipboardShowText = v, 24);
    }

    void BuildTimers()
    {
        Section("Alarm");
        var sounds = new List<(string, string)> { ("Windows default", "system") };
        sounds.AddRange(TimerService.WindowsSounds().Select(n => (n, n)));
        sounds.Add(("No sound", "none"));
        if (File.Exists(_s.TimerSound)) sounds.Add((Path.GetFileName(_s.TimerSound), _s.TimerSound));
        Card("Sound", "When a timer or focus round ends.", Row(
            Combo(sounds, () => _s.TimerSound, v => _s.TimerSound = v, Rebuild, 200),
            Btn("Test", () => App.Instance.Timers.PlaySound(_s.TimerSound), Glyphs.Play),
            Btn("Choose file\u2026", () =>
            {
                var dlg = new Microsoft.Win32.OpenFileDialog { Filter = "Sounds (*.wav)|*.wav", Title = "Pick a sound" };
                if (dlg.ShowDialog(this) == true) { _s.TimerSound = dlg.FileName; Changed(); Rebuild(); }
            })));
        SliderCard("Play it", null, 1, 10, 1, () => _s.TimerSoundRepeats, v => _s.TimerSoundRepeats = (int)v, v => v == 1 ? "once" : $"{v:0} times");

        Section("On the island", "Shown when you open the island while nothing is happening.");
        Card("Quick timers", "Minutes, comma-separated (up to 5). Shown when you hover the idle island.",
            Text(() => string.Join(", ", _s.QuickTimers), v => _s.QuickTimers = SplitList(v).Select(x => int.TryParse(x, out var n) ? n : 0).Where(n => n > 0).Take(5).ToList(), 160));
        Toggle("Stopwatch and focus buttons", "Next to the quick timers on the open idle island.", () => _s.IdleShowQuickActions, v => _s.IdleShowQuickActions = v);

        Section("Focus sessions", "Work in focused rounds with breaks in between. Start one from the open idle island, the tray or right-click menu.");
        SliderCard("Focus", null, 5, 120, 5, () => _s.FocusMinutes, v => _s.FocusMinutes = (int)v, v => $"{v:0} min");
        SliderCard("Short break", null, 1, 30, 1, () => _s.BreakMinutes, v => _s.BreakMinutes = (int)v, v => $"{v:0} min");
        SliderCard("Long break", null, 5, 60, 5, () => _s.LongBreakMinutes, v => _s.LongBreakMinutes = (int)v, v => $"{v:0} min");
        SliderCard("Long break after", null, 2, 8, 1, () => _s.FocusRounds, v => _s.FocusRounds = (int)v, v => $"{v:0} rounds");
        Toggle("Start the next round automatically", "Off: the island asks before each break and round.", () => _s.FocusAutoStartBreaks, v => _s.FocusAutoStartBreaks = v);
        Toggle("Do not disturb while focusing", "Nothing peeks during focus rounds (calls still can, if allowed on the General page).", () => _s.FocusDndDuringFocus, v => _s.FocusDndDuringFocus = v);
        Card("Start now", null, Row(
            Btn("Focus session", () => App.Instance.Timers.StartFocus(), Glyphs.Play),
            Btn("Stopwatch", () => App.Instance.Timers.ToggleStopwatch(), Glyphs.Timer)));

        Section("From anywhere", "Run Isle.exe with a command \u2014 handy for shortcuts, Stream Deck or a keyboard knob.");
        var cmds = new TextBox
        {
            IsReadOnly = true,
            TextWrapping = TextWrapping.Wrap,
            FontFamily = new FontFamily("Cascadia Mono, Consolas"),
            FontSize = 12,
            Text = "Isle.exe --timer 10m --label \"Tea\"\nIsle.exe --stopwatch\nIsle.exe --focus\nIsle.exe --toggle-hide\nIsle.exe --dnd toggle\nIsle.exe --settings System",
        };
        Card("Commands", "Running Isle.exe again with no command opens Settings.", null, cmds);
    }

    static readonly System.Text.Json.JsonSerializerOptions ExportJson = new() { WriteIndented = true, PropertyNameCaseInsensitive = true };

    sealed class Backup
    {
        public string App { get; set; } = "Isle";
        public string Version { get; set; } = AppInfo.VersionString;
        public AppSettings? Settings { get; set; }
        public List<AppRule>? Apps { get; set; }
    }

    void ExportSettings()
    {
        var dlg = new Microsoft.Win32.SaveFileDialog { FileName = "Isle settings.json", Filter = "Isle settings (*.json)|*.json" };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            var b = new Backup { Settings = _s.Clone(), Apps = AppRegistry.All.ToList() };
            File.WriteAllText(dlg.FileName, System.Text.Json.JsonSerializer.Serialize(b, ExportJson));
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "Couldn't save: " + ex.Message, "Isle");
        }
    }

    void ImportSettings()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog { Filter = "Isle settings (*.json)|*.json" };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            var b = System.Text.Json.JsonSerializer.Deserialize<Backup>(File.ReadAllText(dlg.FileName), ExportJson);
            if (b?.Settings == null) throw new InvalidDataException("That file doesn't have Isle settings in it.");
            foreach (var r in b.Apps ?? new()) if (r.Key.Length > 0) AppRegistry.Update(r);
            _apply.Stop();
            App.Instance.ApplySettings(b.Settings);
            Close();
            App.Instance.ShowSettings();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "Couldn't import: " + ex.Message, "Isle");
        }
    }

    void BuildAbout()
    {
        Section("Updates");
        Toggle("Check for updates automatically", "Every 6 hours. Updates install with one click from the island.", () => _s.AutoCheckUpdates, v => _s.AutoCheckUpdates = v);
        Card($"Isle {AppInfo.VersionString}", UpdateService.AssetName == "Isle.exe" ? "Uses the .NET Desktop Runtime" : "Standalone build",
            Row(Btn("Check now", () => _ = App.Instance.Updates.CheckAsync(manual: true), Glyphs.Refresh),
                Btn("Release notes", () => Ui.OpenUrl($"https://github.com/{UpdateService.Repo}/releases"), Glyphs.Open)));

        Section("Files");
        Card("Settings and log", Paths.DataDir, Row(
            Btn("Open folder", () => Ui.OpenUrl(Paths.DataDir), Glyphs.Folder),
            Btn("Open log", () => Ui.OpenUrl(File.Exists(Paths.LogFile) ? Paths.LogFile : Paths.DataDir))));

        Card("Back up or move your setup", "Saves settings and your app choices to one file.", Row(
            Btn("Export\u2026", ExportSettings, "\uEDE1"),
            Btn("Import\u2026", ImportSettings, "\uE8B5")));

        Section("Diagnostics");
        var stats = new TextBlock { FontFamily = new FontFamily("Cascadia Mono, Consolas"), FontSize = 12, TextWrapping = TextWrapping.Wrap };
        void Stats()
        {
            using var p = System.Diagnostics.Process.GetCurrentProcess();
            var up = DateTime.Now - p.StartTime;
            stats.Text =
                $"Memory in use   {Fmt.Bytes(p.WorkingSet64)}  (private {Fmt.Bytes(p.PrivateMemorySize64)})\n" +
                $"CPU time        {p.TotalProcessorTime.TotalSeconds:0.0} s over {Fmt.Human(up)}\n" +
                $"Activities      {App.Instance.Hub.Items.Count} showing, {App.Instance.Hub.All.Count} live\n" +
                $"Frame rate      {(_s.FrameRate > 0 ? _s.FrameRate + " fps" : $"display ({Native.RefreshRate(null)} Hz)")}\n" +
                $"Local API       {(_s.ApiEnabled ? $"127.0.0.1:{_s.ApiPort}" : "off")}\n" +
                $"Amplite         {(AmpliteService.IsConnected ? "connected " + AmpliteService.Version : "not running")}\n" +
                $"Fullcourt app   {(FullcourtLink.AppPath != null ? "installed" : "not installed")}";
        }
        Stats();
        Card("Right now", null, Btn("Refresh", Stats, Glyphs.Refresh), stats);

        Section("Reset");
        Card("Restore default settings", "Keeps your app list; resets everything else.", Btn("Restore defaults", () =>
        {
            if (MessageBox.Show(this, "Reset all Isle settings to their defaults?", "Isle", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            _apply.Stop();
            App.Instance.ApplySettings(new AppSettings());
            Close();
            App.Instance.ShowSettings();
        }));
    }
}
