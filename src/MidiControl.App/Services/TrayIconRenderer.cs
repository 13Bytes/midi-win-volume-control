using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace MidiControl.App.Services;

public enum TrayIconState
{
    /// <summary>Normal: blue tile with three faders.</summary>
    Normal,

    /// <summary>MIDI device selected but not connected: grey tile with faders.</summary>
    Disconnected,

    /// <summary>Microphone muted: red tile with a crossed-out microphone.</summary>
    MicMuted,
}

/// <summary>Draws the tray icons at runtime (no binary assets needed).</summary>
public static class TrayIconRenderer
{
    private const int IconSize = 32;
    private static readonly Dictionary<(TrayIconState, int), BitmapSource> Cache = [];
    /// <summary>
    /// The icon as a new Win32 icon. (H.NotifyIcon's IconSource can't convert a RenderTargetBitmap, so we build
    /// a PNG-compressed .ico in memory ourselves.) Returns a new instance every time: TaskbarIcon disposes the
    /// previous Icon when a new one is assigned.
    /// </summary>
    public static System.Drawing.Icon RenderIcon(TrayIconState state) =>
        new(new MemoryStream(CreateIcoFile(state, IconSize)));

    /// <summary>
    /// A .ico file with one PNG-compressed image per size (all sizes are drawn from the same 32 px design).
    /// Used for the tray icon and, through tools/make-icon.cs, for the committed AppIcon.ico.
    /// </summary>
    public static byte[] CreateIcoFile(TrayIconState state, params int[] sizes)
    {
        var images = sizes.Select(size =>
        {
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(Render(state, size)));
            using var png = new MemoryStream();
            encoder.Save(png);
            return (Size: size, Png: png.ToArray());
        }).ToList();

        using var ico = new MemoryStream();
        using (var w = new BinaryWriter(ico))
        {
            // ICONDIR
            w.Write((short)0);
            w.Write((short)1); // type: icon
            w.Write((short)images.Count);
            var offset = 6 + (16 * images.Count);
            foreach (var (size, png) in images)
            {
                // ICONDIRENTRY
                w.Write((byte)(size >= 256 ? 0 : size)); // 0 means 256
                w.Write((byte)(size >= 256 ? 0 : size));
                w.Write((byte)0); // no palette
                w.Write((byte)0);
                w.Write((short)1); // planes
                w.Write((short)32); // bpp
                w.Write(png.Length);
                w.Write(offset);
                offset += png.Length;
            }

            foreach (var (_, png) in images)
            {
                w.Write(png);
            }
        }

        return ico.ToArray();
    }

    public static BitmapSource Render(TrayIconState state, int size = IconSize)
    {
        if (Cache.TryGetValue((state, size), out var cached))
        {
            return cached;
        }

        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.PushTransform(new ScaleTransform(size / (double)IconSize, size / (double)IconSize));
            var background = state switch
            {
                TrayIconState.MicMuted => Color.FromRgb(0xD1, 0x34, 0x38),
                TrayIconState.Disconnected => Color.FromRgb(0x6E, 0x6E, 0x6E),
                _ => Color.FromRgb(0x1F, 0x6F, 0xEB),
            };
            var bgBrush = Frozen(new SolidColorBrush(background));
            dc.DrawRoundedRectangle(bgBrush, null, new Rect(0, 0, IconSize, IconSize), 7, 7);

            if (state == TrayIconState.MicMuted)
            {
                DrawMutedMic(dc, bgBrush);
            }
            else
            {
                DrawFaders(dc);
            }

            dc.Pop();
        }

        var bitmap = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();
        Cache[(state, size)] = bitmap;
        return bitmap;
    }

    private static void DrawFaders(DrawingContext dc)
    {
        var track = Frozen(new Pen(Frozen(new SolidColorBrush(Color.FromArgb(0x99, 0xFF, 0xFF, 0xFF))), 2) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round });
        var knob = Frozen(new SolidColorBrush(Colors.White));
        (double X, double KnobY)[] faders = [(9, 18), (16, 9), (23, 14)];
        foreach (var (x, y) in faders)
        {
            dc.DrawLine(track, new Point(x, 6), new Point(x, 26));
            dc.DrawRoundedRectangle(knob, null, new Rect(x - 3.5, y, 7, 5), 1.5, 1.5);
        }
    }

    private static void DrawMutedMic(DrawingContext dc, Brush background)
    {
        var white = Frozen(new SolidColorBrush(Colors.White));
        var line = Frozen(new Pen(white, 2.2) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round });

        // Capsule.
        dc.DrawRoundedRectangle(white, null, new Rect(12, 5, 8, 14), 4, 4);

        // Cradle (U shape), stem and base.
        var cradle = new StreamGeometry();
        using (var g = cradle.Open())
        {
            g.BeginFigure(new Point(8.5, 14), false, false);
            g.ArcTo(new Point(23.5, 14), new Size(7.5, 7.5), 0, false, SweepDirection.Counterclockwise, true, true);
        }

        cradle.Freeze();
        dc.DrawGeometry(null, line, cradle);
        dc.DrawLine(line, new Point(16, 21.5), new Point(16, 26));
        dc.DrawLine(line, new Point(11.5, 26.5), new Point(20.5, 26.5));

        // Slash, with a background-colored outline so it reads at 16 px.
        dc.DrawLine(Frozen(new Pen(background, 6) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round }), new Point(6, 5), new Point(26, 27));
        dc.DrawLine(Frozen(new Pen(white, 2.6) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round }), new Point(6, 5), new Point(26, 27));
    }

    private static T Frozen<T>(T freezable)
        where T : Freezable
    {
        freezable.Freeze();
        return freezable;
    }
}
