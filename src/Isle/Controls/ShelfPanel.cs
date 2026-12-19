using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using Isle.Core;

namespace Isle.Controls;

/// <summary>
/// The file shelf on the island: files you dropped, as tiles. Drag a tile (or "Drag all") out to
/// drop it anywhere; double-click opens it; right-click for Show in folder, Copy and Remove.
/// </summary>
public sealed class ShelfPanel : Grid
{
    const string CloseGlyph = "\uE711", DragGlyph = "\uE7C2", ClearGlyph = "\uE74D";
    const double TileW = 78, TileH = 92;

    public event Action<ContextMenu, UIElement>? MenuRequested;
    public event Action? CloseRequested;
    /// <summary>Tiles came or went; the island re-measures.</summary>
    public event Action? LayoutChanged;

    /// <summary>A tile is being dragged out (so the island doesn't take it back in).</summary>
    public bool DraggingOut { get; private set; }

    readonly TextBlock _count = new() { FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 1, 0, 0) };
    readonly WrapPanel _tiles = new();
    readonly ScrollViewer _scroll;
    readonly FrameworkElement _empty;
    readonly Rectangle _dropRing;
    readonly Button _dragAll, _clear;
    string _shownKey = "";

    static AppSettings S => AppSettings.Current;

    public ShelfPanel()
    {
        var body = new StackPanel();
        Children.Add(body);

        // Header: title · count, then Drag all, Clear, close.
        var header = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        header.ColumnDefinitions.Add(new ColumnDefinition());
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var title = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        title.Children.Add(new TextBlock { Text = "Shelf", FontSize = 15, FontWeight = FontWeights.SemiBold });
        _count.SetResourceReference(TextBlock.ForegroundProperty, "Island.Secondary");
        title.Children.Add(_count);
        header.Children.Add(title);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        _dragAll = TextButton(DragGlyph, "Drag all", "Drag every file out at once");
        _dragAll.PreviewMouseLeftButtonDown += (_, e) => { _press = e.GetPosition(this); _pressed = null; _pressedAll = true; };
        _dragAll.PreviewMouseMove += (_, e) => DragMaybe(e, Shelf.Items.ToArray(), _dragAll);
        _clear = TextButton(ClearGlyph, null, "Clear the shelf (the files stay where they are)");
        _clear.Click += (_, e) => { e.Handled = true; Shelf.Clear(); };
        var close = TextButton(CloseGlyph, null, "Close");
        close.Click += (_, e) => { e.Handled = true; CloseRequested?.Invoke(); };
        buttons.Children.Add(_dragAll);
        buttons.Children.Add(_clear);
        buttons.Children.Add(close);
        Grid.SetColumn(buttons, 1);
        header.Children.Add(buttons);
        body.Children.Add(header);

        _scroll = new ScrollViewer
        {
            Content = _tiles,
            VerticalScrollBarVisibility = ScrollBarVisibility.Hidden,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            MaxHeight = TileH * 2 + 12,
            Focusable = false,
        };
        body.Children.Add(_scroll);

        var hint = new TextBlock
        {
            Text = "Drop files here to keep them handy, then drag them out wherever you need them.",
            FontSize = 12.5,
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            MaxWidth = 300,
        };
        hint.SetResourceReference(TextBlock.ForegroundProperty, "Island.Secondary");
        _empty = new Grid { Height = 84, Children = { hint } };
        body.Children.Add(_empty);

        // Dashed outline while files are dragged over the island.
        _dropRing = new Rectangle
        {
            RadiusX = 14,
            RadiusY = 14,
            StrokeThickness = 1.5,
            StrokeDashArray = new DoubleCollection { 4, 3 },
            Margin = new Thickness(-8, -6, -8, -6),
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed,
        };
        _dropRing.SetResourceReference(Shape.StrokeProperty, "Island.Accent");
        Children.Add(_dropRing);
    }

    /// <summary>Files are being dragged over the island.</summary>
    public bool DropHint
    {
        set => _dropRing.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Rebuilds the tiles if the shelf changed.</summary>
    public void Sync()
    {
        Shelf.Prune();
        var items = Shelf.Items;
        var key = string.Join("\n", items);
        _count.Text = items.Count == 0 ? "" : items.Count == 1 ? "1 file" : $"{items.Count} files";
        _dragAll.Visibility = items.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        _clear.Visibility = items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        _empty.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        _scroll.Visibility = items.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (key == _shownKey) return;
        _shownKey = key;
        _tiles.Children.Clear();
        foreach (var p in items) _tiles.Children.Add(Tile(p));
        LayoutChanged?.Invoke();
    }

    // ───────────────────────────── tiles ─────────────────────────────

    Point _press;
    string? _pressed;
    bool _pressedAll;

    FrameworkElement Tile(string path)
    {
        var icon = new Border
        {
            Width = 48,
            Height = 48,
            CornerRadius = new CornerRadius(6),
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 6, 0, 4),
        };
        if (Shelf.Icon(path) is ImageSource img)
        {
            icon.Background = new ImageBrush(img) { Stretch = Stretch.Uniform };
            RenderOptions.SetBitmapScalingMode(icon, BitmapScalingMode.HighQuality);
        }
        else
        {
            var g = new TextBlock { Text = "\uE8A5", FontSize = 26, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            g.SetResourceReference(TextBlock.FontFamilyProperty, "Icons");
            icon.Child = g;
        }

        var name = new TextBlock
        {
            Text = Shelf.DisplayName(path),
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextAlignment = TextAlignment.Center,
            MaxHeight = 30,
            Margin = new Thickness(4, 0, 4, 0),
        };
        var stack = new StackPanel();
        stack.Children.Add(icon);
        stack.Children.Add(name);

        var tile = new Border
        {
            Width = TileW,
            Height = TileH,
            CornerRadius = new CornerRadius(10),
            Background = Brushes.Transparent,
            Margin = new Thickness(0, 0, 4, 4),
            Child = stack,
            ToolTip = path,
            Cursor = Cursors.Hand,
        };
        tile.MouseEnter += (_, _) => tile.SetResourceReference(Border.BackgroundProperty, "Island.Track");
        tile.MouseLeave += (_, _) => tile.Background = Brushes.Transparent;
        tile.MouseLeftButtonDown += (_, e) =>
        {
            e.Handled = true; // not a drag of the island itself
            if (e.ClickCount == 2)
            {
                Open(path);
                return;
            }
            _press = e.GetPosition(this);
            _pressed = path;
            _pressedAll = false;
        };
        tile.MouseMove += (_, e) => DragMaybe(e, new[] { path }, tile);
        tile.MouseLeftButtonUp += (_, e) => { e.Handled = true; _pressed = null; };
        tile.MouseRightButtonUp += (_, e) =>
        {
            e.Handled = true;
            MenuRequested?.Invoke(Menu(path), tile);
        };
        return tile;
    }

    void DragMaybe(MouseEventArgs e, string[] paths, FrameworkElement source)
    {
        if (e.LeftButton != MouseButtonState.Pressed || paths.Length == 0) return;
        if (_pressed == null && !_pressedAll) return;
        var d = e.GetPosition(this) - _press;
        if (Math.Abs(d.X) < SystemParameters.MinimumHorizontalDragDistance && Math.Abs(d.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        _pressed = null;
        _pressedAll = false;
        e.Handled = true;

        var data = new DataObject(DataFormats.FileDrop, paths);
        DragDropEffects result;
        DraggingOut = true;
        try
        {
            result = DragDrop.DoDragDrop(source, data, DragDropEffects.Copy | DragDropEffects.Move | DragDropEffects.Link);
        }
        catch (Exception ex)
        {
            Log.Error("shelf drag", ex);
            result = DragDropEffects.None;
        }
        finally
        {
            DraggingOut = false;
        }
        // Dropped somewhere (or moved away by Explorer): off the shelf, if that's the setting.
        if (result != DragDropEffects.None && S.ShelfRemoveAfterDrag) Shelf.Remove(paths);
        else Shelf.Prune();
    }

    ContextMenu Menu(string path)
    {
        var m = new ContextMenu();
        void Add(string header, Action act)
        {
            var mi = new MenuItem { Header = header };
            mi.Click += (_, _) => act();
            m.Items.Add(mi);
        }
        Add("Open", () => Open(path));
        Add("Show in folder", () => Reveal(path));
        Add("Copy", () => Copy(new[] { path }));
        m.Items.Add(new Separator());
        Add("Remove from the shelf", () => Shelf.Remove(new[] { path }));
        if (Shelf.Items.Count > 1)
        {
            Add("Copy all", () => Copy(Shelf.Items.ToArray()));
            Add("Clear the shelf", Shelf.Clear);
        }
        return m;
    }

    static void Open(string path)
    {
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
        catch (Exception ex) { Log.Error("shelf open", ex); }
    }

    static void Reveal(string path)
    {
        try { Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true }); }
        catch (Exception ex) { Log.Error("shelf reveal", ex); }
    }

    static void Copy(string[] paths)
    {
        try
        {
            var list = new StringCollection();
            list.AddRange(paths);
            Clipboard.SetFileDropList(list);
        }
        catch (Exception ex)
        {
            Log.Error("shelf copy", ex);
        }
    }

    static Button TextButton(string glyph, string? text, string tip)
    {
        var sp = new StackPanel { Orientation = Orientation.Horizontal };
        var g = new TextBlock { Text = glyph, FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
        g.SetResourceReference(TextBlock.FontFamilyProperty, "Icons");
        sp.Children.Add(g);
        if (text != null) sp.Children.Add(new TextBlock { Text = text, FontSize = 12, Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center });
        var b = new Button { Content = sp, ToolTip = tip, Margin = new Thickness(0) };
        b.SetResourceReference(StyleProperty, "IslandButton");
        return b;
    }
}
