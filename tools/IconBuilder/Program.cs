using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace IconBuilder;

/// <summary>Draws a command prompt inside a speech bubble: telling the computer what to do by talking.</summary>
internal static class Program
{
    private sealed record Layout(
        double Size, double Radius, Rect Bubble, double BubbleRadius, Point[] Tail, Point[] Prompt, double Stroke, Rect Cursor);

    // Small sizes have their own pixel-aligned drawing, because scaling the large one down blurs the prompt.
    private static readonly Layout[] Layouts =
    [
        new(16, 3.5, new(2, 3, 12, 8), 2, [new(4, 10), new(4, 14), new(8, 10)],
            [new(4.5, 5), new(6.5, 7), new(4.5, 9)], 1.5, new(8, 8, 4, 1)),
        new(20, 4.5, new(2, 4, 16, 10), 2.5, [new(5, 13), new(5, 17), new(9, 13)],
            [new(5.5, 6.5), new(8, 9), new(5.5, 11.5)], 1.8, new(10, 10, 5, 2)),
        new(24, 5.5, new(3, 4, 18, 13), 3.5, [new(6, 16), new(6, 21), new(11, 16)],
            [new(6.5, 7.5), new(9.5, 10.5), new(6.5, 13.5)], 2.2, new(12, 12, 6, 2)),
        new(32, 7, new(4, 6, 24, 16), 4.5, [new(8, 21), new(8, 27), new(15, 21)],
            [new(9, 10), new(13, 14), new(9, 18)], 2.8, new(16, 16, 8, 3)),
        new(256, 56, new(38, 50, 180, 130), 32, [new(78, 178), new(78, 218), new(126, 178)],
            [new(80, 87), new(110, 115), new(80, 143)], 21, new(124, 133, 60, 21)),
    ];
    private static readonly int[] Sizes = [16, 20, 24, 32, 40, 48, 64, 256];

    [STAThread]
    private static void Main(string[] args)
    {
        foreach (var (name, tile) in new[] { ("app", "#17325E"), ("recording", "#C62828"), ("processing", "#5F6E88") })
            WriteIcon(Path.Combine(args[0], $"{name}.ico"), [.. Sizes.Select(size => Draw(size, tile))]);
    }

    private static byte[] Draw(int size, string tile)
    {
        var layout = Layouts.FirstOrDefault(candidate => candidate.Size == size) ?? Layouts[^1];
        var visual = new DrawingVisual();
        using (var canvas = visual.RenderOpen())
        {
            canvas.PushTransform(new ScaleTransform(size / layout.Size, size / layout.Size));
            canvas.DrawRoundedRectangle(Fill(tile), null, new Rect(0, 0, layout.Size, layout.Size), layout.Radius, layout.Radius);
            canvas.DrawRoundedRectangle(Brushes.White, null, layout.Bubble, layout.BubbleRadius, layout.BubbleRadius);
            canvas.DrawGeometry(Brushes.White, null, Line(layout.Tail, closed: true));
            canvas.DrawGeometry(null, new Pen(Fill(tile), layout.Stroke)
            {
                StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round,
            }, Line(layout.Prompt, closed: false));
            var round = layout.Size < 256 ? 0 : layout.Cursor.Height / 2;
            canvas.DrawRoundedRectangle(Fill("#E08A00"), null, layout.Cursor, round, round);
        }        var bitmap = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var png = new MemoryStream();
        encoder.Save(png);
        return png.ToArray();
    }

    private static PathGeometry Line(Point[] points, bool closed) =>
        new([new PathFigure(points[0], [new PolyLineSegment(points[1..], true)], closed)]);

    private static SolidColorBrush Fill(string color) => new((Color)ColorConverter.ConvertFromString(color));

    private static void WriteIcon(string path, byte[][] images)
    {
        using var writer = new BinaryWriter(File.Create(path));
        writer.Write((short)0);
        writer.Write((short)1);
        writer.Write((short)images.Length);
        var offset = 6 + 16 * images.Length;
        for (var i = 0; i < images.Length; i++)
        {
            var side = (byte)(Sizes[i] % 256);
            writer.Write(side);
            writer.Write(side);
            writer.Write((short)0);
            writer.Write((short)1);
            writer.Write((short)32);
            writer.Write(images[i].Length);
            writer.Write(offset);
            offset += images[i].Length;
        }
        foreach (var image in images) writer.Write(image);
    }
}