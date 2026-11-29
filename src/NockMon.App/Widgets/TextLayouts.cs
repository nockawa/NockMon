using System.Numerics;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Text;
using Windows.Foundation;
using Windows.UI;

namespace NockMon.Widgets;

/// <summary>
/// Text layouts reused across frames. Drawing a string builds a DirectWrite layout (dozens of native allocations, measured
/// at about 140k layouts in 5 minutes for a board): labels and most values are the same from one frame to the next.
/// Per UI thread; a layout unused for a few seconds is disposed, all of them when the device changes.
/// </summary>
public static class TextLayouts
{
    private readonly record struct Key(string Text, CanvasTextFormat Format, float Width, float Height);

    private sealed class Entry(CanvasTextLayout layout)
    {
        public readonly CanvasTextLayout Layout = layout;
        public long LastUsed;
    }

    private const long MaxIdleMs = 3000, SweepEveryMs = 1000;

    /// <summary>A bound in case of text that never repeats (a counter drawn many times a frame): cleared beyond.</summary>
    private const int MaxEntries = 4096;

    [ThreadStatic] private static Dictionary<Key, Entry>? _entries;
    [ThreadStatic] private static CanvasDevice? _device;
    [ThreadStatic] private static long _lastSweep;

    /// <summary>
    /// The layout of <paramref name="text"/> in a box of <paramref name="width"/> × <paramref name="height"/>; owned by the
    /// cache: don't dispose it, and don't keep it past the frame.
    /// </summary>
    public static CanvasTextLayout Get(CanvasDrawingSession ds, string text, CanvasTextFormat format, float width, float height)
    {
        var entries = _entries ??= [];
        if (!ReferenceEquals(_device, ds.Device))
        {
            Clear(entries);
            _device = ds.Device;
        }
        var now = Environment.TickCount64;
        if (now - _lastSweep >= SweepEveryMs)
        {
            _lastSweep = now;
            Sweep(entries, now);
        }
        var key = new Key(text, format, width, height);
        if (!entries.TryGetValue(key, out var entry))
        {
            if (entries.Count >= MaxEntries)
                Clear(entries);
            entry = new Entry(new CanvasTextLayout(ds, text, format, width, height));
            entries.Add(key, entry);
        }
        entry.LastUsed = now;
        return entry.Layout;
    }

    /// <summary>Same as <see cref="CanvasDrawingSession.DrawText(string, Rect, Color, CanvasTextFormat)"/>.</summary>
    public static void Draw(CanvasDrawingSession ds, string text, Rect box, Color color, CanvasTextFormat format) =>
        ds.DrawTextLayout(Get(ds, text, format, (float)box.Width, (float)box.Height), new Vector2((float)box.X, (float)box.Y), color);

    /// <summary>Left-aligned text from (<paramref name="x"/>, <paramref name="y"/>), unbounded: a format without wrapping.</summary>
    public static void Draw(CanvasDrawingSession ds, string text, float x, float y, Color color, CanvasTextFormat format) =>
        ds.DrawTextLayout(Get(ds, text, format, 10_000, 100), new Vector2(x, y), color);

    private static void Sweep(Dictionary<Key, Entry> entries, long now)
    {
        foreach (var (key, entry) in entries)
        {
            if (now - entry.LastUsed > MaxIdleMs)
            {
                entries.Remove(key); // Allowed while enumerating since .NET Core 3.0.
                entry.Layout.Dispose();
            }
        }
    }

    private static void Clear(Dictionary<Key, Entry> entries)
    {
        foreach (var entry in entries.Values)
            entry.Layout.Dispose();
        entries.Clear();
    }
}
