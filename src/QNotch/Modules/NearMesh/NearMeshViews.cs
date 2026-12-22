using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Globalization;
using System.IO;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using QNotch.Modules.Taildrop;
using QNotch.Shell;
using QNotch.Theme;

namespace QNotch.Modules.NearMesh;

internal static class NearMeshUi
{
    public static string DeviceGlyph(NearMeshDevice d) => d.Platform.ToLowerInvariant() switch
    {
        "ios" or "android" => "\uE8EA",
        "macos" => "\uE7F8",
        "windows" => "\uE7F4",
        _ => "\uE977",
    };

    public static string PlatformName(string platform) => platform.ToLowerInvariant() switch
    {
        "ios" => "iOS", "android" => "Android", "macos" => "macOS",
        "windows" => "Windows", "linux" => "Linux", "" => "", _ => platform,
    };

    public static FrameworkElement Avatar(NearMeshDevice d, double size)
    {
        var canvas = new Canvas { Width = size, Height = size, ClipToBounds = true };
        var ring = ParseBrush(d.AvatarColor, "#2E2E32");
        var bg = new System.Windows.Shapes.Ellipse
        {
            Width = size, Height = size, Fill = ParseBrush("#111113", "#111113"),
            Stroke = ring, StrokeThickness = Math.Max(1, size / 32),
        };
        canvas.Children.Add(bg);
        if (d.AvatarKind == "custom" && TryDecodeImage(d.AvatarImage) is { } image)
        {
            var img = new Image { Source = image, Width = size, Height = size, Stretch = Stretch.UniformToFill };
            img.Clip = new EllipseGeometry(new Point(size / 2, size / 2), size / 2, size / 2);
            canvas.Children.Add(img);
            return canvas;
        }
        var accent = ParseBrush(d.AvatarAccent, "#F97316");
        foreach (var shape in d.AvatarShapes ?? [])
        {
            var parts = shape.Split(':');
            if (parts.Length != 2) continue;
            var values = parts[1].Split(',');
            double N(int i) => i < values.Length && double.TryParse(values[i], NumberStyles.Float, CultureInfo.InvariantCulture, out var n) ? n * size / 100 : 0;
            Brush Token(string token) => token switch
            {
                "O" => accent,
                "M" => ParseBrush("#A1A1AA", "#A1A1AA"),
                _ => Brushes.White,
            };
            if (parts[0] == "c" && values.Length >= 4)
            {
                var r = N(2);
                var dot = new System.Windows.Shapes.Ellipse
                {
                    Width = r * 2, Height = r * 2, Fill = Token(values[3]),
                };
                Canvas.SetLeft(dot, N(0) - r);
                Canvas.SetTop(dot, N(1) - r);
                canvas.Children.Add(dot);
            }
            else if (parts[0] == "l" && values.Length >= 6)
            {
                canvas.Children.Add(new System.Windows.Shapes.Line
                {
                    X1 = N(0), Y1 = N(1), X2 = N(2), Y2 = N(3),
                    Stroke = Token(values[5]), StrokeThickness = Math.Max(1, N(4)),
                    StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
                });
            }
        }
        if (canvas.Children.Count == 1)
        {
            var glyph = UiKit.Glyph(DeviceGlyph(d), size * 0.45, "TextSecondaryBrush");
            Canvas.SetLeft(glyph, size * 0.275);
            Canvas.SetTop(glyph, size * 0.275);
            canvas.Children.Add(glyph);
        }
        return canvas;
    }

    static Brush ParseBrush(string value, string fallback)
    {
        try { return new SolidColorBrush((Color)ColorConverter.ConvertFromString(value)); }
        catch { return new SolidColorBrush((Color)ColorConverter.ConvertFromString(fallback)); }
    }

    static BitmapImage? TryDecodeImage(string dataUrl)
    {
        try
        {
            var comma = dataUrl.IndexOf(',');
            if (comma < 0) return null;
            var bytes = Convert.FromBase64String(dataUrl[(comma + 1)..]);
            var image = new BitmapImage();
            using var stream = new MemoryStream(bytes);
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.StreamSource = stream;
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch { return null; }
    }

    public static void PickFiles(NearMeshModule module, IShell shell, NearMeshDevice device)
    {
        var dlg = new OpenFileDialog { Multiselect = true, Title = $"Send files to {device.Name}" };
        bool ok;
        using (shell.HoldOpen()) ok = dlg.ShowDialog() == true;
        if (ok) module.Send(device, dlg.FileNames);
    }

    public static void PickFolder(NearMeshModule module, IShell shell, NearMeshDevice device)
    {
        var dlg = new OpenFolderDialog { Title = $"Send a folder to {device.Name}" };
        bool ok;
        using (shell.HoldOpen()) ok = dlg.ShowDialog() == true;
        if (ok) module.Send(device, [dlg.FolderName]);
    }
}

internal static class NearMeshEmpty
{
    public static (string Title, string Message)? For(NearMeshState st) => st.Availability switch
    {
        NearMeshAvailability.Loading => null,
        NearMeshAvailability.NotRunning => (
            "NearMesh is not running",
            "Start NearMesh and turn on Settings, QNotch local API. Then refresh here."),
        NearMeshAvailability.Unauthorized => (
            "NearMesh refused QNotch",
            "Turn Settings, QNotch local API off and on in NearMesh, then refresh here."),
        _ when st.Devices.Count == 0 && st.Error.Length > 0 => ("NearMesh unavailable", st.Error),
        _ when st.Devices.Count == 0 => (
            "No paired NearMesh devices",
            "Pair a device in NearMesh first. Paired devices you can send files to will appear here."),
        _ => null,
    };
}

internal sealed class NearMeshTab : Grid
{
    readonly NearMeshModule _module;
    readonly NearMeshState _st;
    readonly IShell _shell;
    readonly WrapPanel _tiles = new() { Margin = new Thickness(0, 0, 0, 8) };
    readonly ScrollViewer _scroll;
    readonly ContentControl _empty = new() { Focusable = false };
    readonly TextBlock _line = new() { FontSize = 12, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
    readonly Grid _bar;
    readonly Action<double> _setBar;
    readonly Button _cancel;
    readonly FrameworkElement _footer;

    public NearMeshTab(NearMeshModule module, NearMeshState st, IShell shell)
    {
        _module = module;
        _st = st;
        _shell = shell;
        Margin = new Thickness(19, 0, 19, 12);
        RowDefinitions.Add(new RowDefinition { Height = new GridLength(46) });
        RowDefinitions.Add(new RowDefinition());
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var refresh = TaildropUi.IconButton(Glyphs.Refresh, "Refresh devices", module.Refresh);
        refresh.HorizontalAlignment = HorizontalAlignment.Right;
        refresh.VerticalAlignment = VerticalAlignment.Center;
        Children.Add(refresh);

        _scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Focusable = false, Content = _tiles };
        SetRow(_scroll, 1);
        SetRow(_empty, 1);
        Children.Add(_scroll);
        Children.Add(_empty);

        (_bar, _setBar) = TaildropUi.Bar();
        _bar.Margin = new Thickness(0, 0, 0, 6);
        _cancel = TaildropUi.TextButton("Cancel", module.Cancel, "Stop sending");
        DockPanel.SetDock(_cancel, Dock.Right);
        var lineRow = new DockPanel { MinHeight = 26 };
        lineRow.Children.Add(_cancel);
        lineRow.Children.Add(_line);
        var footer = new StackPanel();
        footer.Children.Add(_bar);
        footer.Children.Add(lineRow);
        _footer = footer;
        SetRow(footer, 2);
        Children.Add(footer);

        st.Changed += Render;
        st.TransferChanged += RenderTransfer;
        Render();
        RenderTransfer();
    }

    void Render()
    {
        var empty = NearMeshEmpty.For(_st);
        _empty.Content = empty is { } e ? EmptyView(e.Title, e.Message) : null;
        _empty.Visibility = empty is null ? Visibility.Collapsed : Visibility.Visible;
        _scroll.Visibility = empty is null ? Visibility.Visible : Visibility.Collapsed;
        _tiles.Children.Clear();
        if (empty is not null) return;
        if (_st.Error.Length > 0)
        {
            var err = UiKit.Text(_st.Error, "Muted");
            err.SetResourceReference(TextBlock.ForegroundProperty, "DangerBrush");
            err.Width = 660;
            err.Margin = new Thickness(0, 0, 0, 8);
            _tiles.Children.Add(err);
        }
        foreach (var d in _st.Devices) _tiles.Children.Add(Tile(d));
    }

    void RenderTransfer()
    {
        _line.Text = _st.Line;
        _line.ToolTip = _line.Text.Length > 0 ? _line.Text : null;
        _line.SetResourceReference(TextBlock.ForegroundProperty, _st.LineBrush);
        _bar.Visibility = _st.Progress >= 0 && _st.Busy ? Visibility.Visible : Visibility.Collapsed;
        _setBar(Math.Max(0, _st.Progress));
        _cancel.Visibility = _st.Busy ? Visibility.Visible : Visibility.Collapsed;
        _footer.Visibility = _st.Line.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        foreach (var tile in _tiles.Children.OfType<FrameworkElement>()) if (tile.Tag is Action refresh) refresh();
    }

    FrameworkElement Tile(NearMeshDevice d)
    {
        var glyph = NearMeshUi.Avatar(d, 36);
        glyph.HorizontalAlignment = HorizontalAlignment.Left;
        var name = new TextBlock
        {
            Text = d.Name, FontSize = 12, FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 8, 0, 0),
        };
        name.SetResourceReference(TextBlock.ForegroundProperty, d.Online ? "TextPrimaryBrush" : "TextSecondaryBrush");
        var sub = new TextBlock { FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 2, 0, 0) };
        var content = new StackPanel { Width = 133 };
        content.Children.Add(glyph);
        content.Children.Add(name);
        content.Children.Add(sub);

        var button = new Button
        {
            Content = content, Padding = new Thickness(12, 10, 12, 10),
            ToolTip = d.Blocked ? $"{d.Name} is blocked in NearMesh"
                : d.Online ? $"Send files to {d.Name}. Right-click to send a folder."
                : $"{d.Name} is offline. Files will queue in NearMesh. Right-click to send a folder.",
        };
        AutomationProperties.SetName(button, $"{d.Name}, {NearMeshModule.StatusText(d)}");
        button.Click += (_, _) => NearMeshUi.PickFiles(_module, _shell, d);
        var menu = new ContextMenu();
        var files = new MenuItem { Header = "Send files..." };
        files.Click += (_, _) => NearMeshUi.PickFiles(_module, _shell, d);
        var folder = new MenuItem { Header = "Send folder..." };
        folder.Click += (_, _) => NearMeshUi.PickFolder(_module, _shell, d);
        menu.Items.Add(files);
        menu.Items.Add(folder);
        button.ContextMenu = menu;
        var frame = new Border
        {
            Child = button, Width = 160, CornerRadius = new CornerRadius(9), BorderThickness = new Thickness(1.5),
            Margin = new Thickness(0, 0, 8, 8), BorderBrush = System.Windows.Media.Brushes.Transparent,
        };

        void Refresh()
        {
            var sending = _st.Busy && _st.BusyDevice == d.Id;
            sub.Text = sending
                ? _st.Progress >= 0 ? $"Sending · {_st.Progress:P0}" : "Sending"
                : NearMeshModule.StatusText(d);
            sub.SetResourceReference(TextBlock.ForegroundProperty,
                sending ? "AccentBrush" : d.Blocked ? "DangerBrush" : d.Online ? "TextSecondaryBrush" : "TextTertiaryBrush");
            button.IsEnabled = !d.Blocked && !_st.Busy;
        }
        frame.Tag = (Action)Refresh;
        Refresh();
        return frame;
    }

    FrameworkElement EmptyView(string title, string message)
    {
        var p = (StackPanel)Placeholder.Create(NearMeshModule.Icon, title, message);
        p.Margin = new Thickness(0, 0, 0, 30);
        var b = TaildropUi.TextButton("Refresh", _module.Refresh);
        b.HorizontalAlignment = HorizontalAlignment.Center;
        b.Margin = new Thickness(0, 12, 0, 0);
        p.Children.Add(b);
        return p;
    }
}

internal sealed class NearMeshCard : Grid
{
    readonly NearMeshModule _module;
    readonly NearMeshState _st;
    readonly IShell _shell;
    readonly StackPanel _rows = new() { VerticalAlignment = VerticalAlignment.Top };
    readonly ContentControl _empty = new() { Focusable = false };
    readonly TextBlock _line = new() { FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Bottom };
    readonly Grid _bar;
    readonly Action<double> _setBar;

    public NearMeshCard(NearMeshModule module, NearMeshState st, IShell shell)
    {
        _module = module;
        _st = st;
        _shell = shell;
        Background = System.Windows.Media.Brushes.Transparent;
        RowDefinitions.Add(new RowDefinition());
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Children.Add(_rows);
        Children.Add(_empty);
        (_bar, _setBar) = TaildropUi.Bar();
        _bar.Margin = new Thickness(0, 4, 0, 0);
        var foot = new StackPanel { VerticalAlignment = VerticalAlignment.Bottom };
        foot.Children.Add(_line);
        foot.Children.Add(_bar);
        SetRow(foot, 1);
        Children.Add(foot);
        st.Changed += Render;
        st.TransferChanged += Render;
        Render();
    }

    void Render()
    {
        var empty = NearMeshEmpty.For(_st);
        var usable = _st.Devices.Where(d => !d.Blocked).ToList();
        if (empty is null && usable.Count == 0) empty = ("", "No devices can receive files.");
        _empty.Content = empty is { } e ? Compact(e.Title.Length > 0 ? e.Title : e.Message) : null;
        _empty.Visibility = empty is null ? Visibility.Collapsed : Visibility.Visible;

        _line.Text = _st.Busy && _st.Progress >= 0 ? $"{_st.Progress:P0} · {_st.Line}" : _st.Line;
        _line.SetResourceReference(TextBlock.ForegroundProperty, _st.LineBrush);
        _line.ToolTip = _line.Text.Length > 0 ? _line.Text : null;
        _line.Visibility = _line.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        _bar.Visibility = _st.Progress >= 0 && _st.Busy ? Visibility.Visible : Visibility.Collapsed;
        _setBar(Math.Max(0, _st.Progress));

        _rows.Children.Clear();
        if (empty is not null) return;
        foreach (var d in usable.Take(_line.Visibility == Visibility.Visible ? 2 : 3)) _rows.Children.Add(Row(d));
    }

    FrameworkElement Row(NearMeshDevice d)
    {
        var glyph = NearMeshUi.Avatar(d, 22);
        glyph.VerticalAlignment = VerticalAlignment.Center;
        var dot = new System.Windows.Shapes.Ellipse { Width = 6, Height = 6, VerticalAlignment = VerticalAlignment.Center };
        dot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty,
            _st.Busy && _st.BusyDevice == d.Id ? "AccentBrush" : d.Online ? "SuccessBrush" : "TextTertiaryBrush");
        DockPanel.SetDock(glyph, Dock.Left);
        DockPanel.SetDock(dot, Dock.Right);
        var name = new TextBlock
        {
            Text = d.Name, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(8, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center,
        };
        var line = new DockPanel();
        line.Children.Add(glyph);
        line.Children.Add(dot);
        line.Children.Add(name);
        var b = new Button
        {
            Content = line, Padding = new Thickness(6, 4, 6, 4), IsEnabled = !_st.Busy,
            ToolTip = d.Online ? $"Send files to {d.Name}" : $"Queue files for {d.Name}",
            Style = (Style)Application.Current.FindResource("LinkButton"),
        };
        b.SetResourceReference(Control.ForegroundProperty, "TextPrimaryBrush");
        AutomationProperties.SetName(b, $"Send files to {d.Name}");
        b.Click += (_, _) => NearMeshUi.PickFiles(_module, _shell, d);
        var frame = new Border
        {
            Child = b, CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(1),
            BorderBrush = System.Windows.Media.Brushes.Transparent,
            Background = System.Windows.Media.Brushes.Transparent, Margin = new Thickness(-6, 0, -6, 2),
        };
        b.MouseEnter += (_, _) => frame.SetResourceReference(Border.BackgroundProperty, "ControlBrush");
        b.MouseLeave += (_, _) => frame.Background = System.Windows.Media.Brushes.Transparent;
        return frame;
    }

    FrameworkElement Compact(string message)
    {
        var sp = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, Cursor = Cursors.Hand };
        var g = UiKit.Glyph(NearMeshModule.Icon, 18, "TextTertiaryBrush");
        g.HorizontalAlignment = HorizontalAlignment.Center;
        var t = UiKit.Text(message, "Muted");
        t.TextAlignment = TextAlignment.Center;
        t.Margin = new Thickness(0, 6, 0, 0);
        sp.Children.Add(g);
        sp.Children.Add(t);
        sp.MouseLeftButtonUp += (_, _) => _shell.SelectTab(NearMeshModule.TabId);
        return sp;
    }
}
