using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Geometry;
using Microsoft.Graphics.Canvas.Text;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using NockMon.Core.Layout;
using NockMon.Core.Metrics;
using NockMon.Core.Sampling;
using NockMon.Monitoring;
using Windows.UI;

namespace NockMon.Widgets;

/// <summary>
/// A volume's space: a ring filled with the used part (blue, then yellow, orange and red as it fills up), the free space written inside
/// when the ring is large enough. The tooltip gives capacity, used and free. Double-click opens the drive.
/// </summary>
public sealed partial class DriveSpaceWidget : UserControl, IMonitorWidget
{
    /// <summary>Inner diameter (DIPs) from which the free space is written, and from which "free" is added under it.</summary>
    private const float TextMinDiameter = 44, CaptionMinDiameter = 72;

    private static readonly Color Normal = Palette.Series[0];
    private static readonly Color[] Levels = [Normal, Palette.Series[3], Palette.Series[5], Palette.Series[1]]; // Blue, yellow, orange, red.
    private static readonly CanvasStrokeStyle RoundCaps = new() { StartCap = CanvasCapStyle.Round, EndCap = CanvasCapStyle.Round };

    private readonly MonitorService _monitor;
    private readonly DriveSpaceWidgetConfig _config;
    private readonly SeriesData _free, _used, _total;
    private readonly SeriesData[] _all;
    private readonly CanvasControl _canvas = new();
    private readonly TextBlock _tip = new() { TextWrapping = TextWrapping.Wrap, MaxWidth = 360 };
    private string _drive = "";

    public DriveSpaceWidget(DriveSpaceWidgetConfig config, MonitorService monitor)
    {
        _config = config;
        _monitor = monitor;
        _free = new SeriesData(config.Free, "Free", Normal);
        _used = new SeriesData(config.Used, "Used", Normal);
        _total = new SeriesData(config.Total, "Capacity", Normal);
        _all = [_free, _used, _total];
        _drive = DriveSpaceSource.NormalizeDrive(config.Drive) ?? config.Drive;

        Content = new Grid { Padding = new Thickness(6, 0, 6, 6), Children = { _canvas } };
        Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent); // Hover and double-click anywhere.
        ToolTipService.SetToolTip(this, _tip);
        _canvas.Draw += OnDraw;
        DoubleTapped += (_, e) =>
        {
            e.Handled = true; // The board would toggle compact mode too.
            OpenDrive();
        };
        Unloaded += (_, _) => _canvas.RemoveFromVisualTree();
        ActualThemeChanged += (_, _) => _canvas.Invalidate();
    }

    public event Action? ConfigChanged
    {
        add { }
        remove { }
    }

    private bool HasData => _total.Count > 0 && _free.Count > 0 && _used.Count > 0 && _total.Latest > 0;

    public void Refresh()
    {
        SeriesData.ReadAll(_monitor, _all, TimeSpan.Zero); // Latest values: the window's minimum.
        var group = ExternalMetricCatalog.Find(DriveSpaceSource.PluginId, DriveSpaceSource.SourceId, DriveSpaceSource.FreeId(_drive))?.Group ?? _drive;
        if (!HasData)
            _tip.Text = $"{group}\nNot found: no local volume with this drive letter, or no media in it.";
        else
        {
            var (free, used, total) = (_free.Latest, _used.Latest, _total.Latest);
            var c = CultureInfo.CurrentCulture;
            _tip.Text = $"{group}\nCapacity: {DriveSpaceSource.FormatBinary(total)}\n" +
                        $"Used: {DriveSpaceSource.FormatBinary(used)} ({(used / total * 100).ToString("0.0", c)} %)\n" +
                        $"Free: {DriveSpaceSource.FormatBinary(free)}";
        }
        _canvas.Invalidate();
    }

    private void OnDraw(CanvasControl sender, CanvasDrawEventArgs args)
    {
        var ds = args.DrawingSession;
        var (width, height) = ((float)sender.ActualWidth, (float)sender.ActualHeight);
        var outer = Math.Min(width, height);
        if (outer < 8)
            return;
        var thickness = Math.Clamp(outer * 0.12f, 3, 18);
        var radius = (outer - thickness) / 2;
        var center = new Vector2(width / 2, height / 2);
        var theme = ActualTheme;
        ds.DrawCircle(center, radius, Palette.Grid(theme), thickness);

        var hasData = HasData;
        var ratio = hasData ? Math.Clamp(_used.Latest / _total.Latest, 0, 1) : 0;
        if (ratio > 0)
        {
            var color = Levels[_config.Level(ratio)];
            if (ratio >= 0.999)
                ds.DrawCircle(center, radius, color, thickness);
            else
            {
                // Clockwise from the top.
                var end = -MathF.PI / 2 + 2 * MathF.PI * ratio;
                using var builder = new CanvasPathBuilder(ds);
                builder.BeginFigure(center + new Vector2(0, -radius));
                builder.AddArc(center + radius * new Vector2(MathF.Cos(end), MathF.Sin(end)), radius, radius, 0,
                    CanvasSweepDirection.Clockwise, ratio > 0.5 ? CanvasArcSize.Large : CanvasArcSize.Small);
                builder.EndFigure(CanvasFigureLoop.Open);
                using var arc = CanvasGeometry.CreatePath(builder);
                ds.DrawGeometry(arc, color, thickness, RoundCaps);
            }
        }

        var inner = outer - 2 * thickness;
        if (inner < TextMinDiameter)
            return;
        var text = hasData ? DriveSpaceSource.FormatBinary(_free.Latest) : "–";
        var caption = inner >= CaptionMinDiameter;
        // Fits the inner circle: ~0.55 em per character over 80 % of its width, a quarter of its height at most.
        var size = Math.Min(inner * 0.24f, inner * 0.8f / (0.55f * Math.Max(text.Length, 4)));
        using var format = new CanvasTextFormat
        {
            FontFamily = "Segoe UI", FontSize = size, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            HorizontalAlignment = CanvasHorizontalAlignment.Center, VerticalAlignment = CanvasVerticalAlignment.Center,
            WordWrapping = CanvasWordWrapping.NoWrap,
        };
        var line = new Windows.Foundation.Rect(center.X - inner / 2, center.Y - size * 0.75f - (caption ? size * 0.3f : 0), inner, size * 1.5f);
        ds.DrawText(text, line, Palette.Text(theme), format);
        if (!caption || !hasData)
            return;
        using var small = new CanvasTextFormat
        {
            FontFamily = "Segoe UI", FontSize = Math.Max(10, size * 0.5f),
            HorizontalAlignment = CanvasHorizontalAlignment.Center, VerticalAlignment = CanvasVerticalAlignment.Top,
            WordWrapping = CanvasWordWrapping.NoWrap,
        };
        ds.DrawText("free", new Windows.Foundation.Rect(line.X, line.Bottom - size * 0.2f, inner, size), Palette.SubtleText(theme), small);
    }

    private void OpenDrive()
    {
        var root = _drive + "\\";
        // Off the UI thread: a removable drive may take a moment to answer.
        _ = Task.Run(() =>
        {
            if (!Directory.Exists(root))
                return;
            try
            {
                // Explorer hands the window to the running (non-elevated) shell.
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{root}\"") { UseShellExecute = true })?.Dispose();
            }
            catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                // Nothing to report on the board: the drive simply doesn't open.
            }
        });
    }
}
