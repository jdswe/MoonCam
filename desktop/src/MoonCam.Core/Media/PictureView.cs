namespace MoonCam.Core.Media;

/// <summary>
/// Which part of the camera's picture is shown. <paramref name="Zoom"/> is 1 to 4; <paramref name="X"/> and
/// <paramref name="Y"/> move the zoomed picture from -1 (left, top) to 1 (right, bottom), as seen on screen.
/// </summary>
public readonly record struct PictureView(double Zoom, double X = 0, double Y = 0, bool Mirror = false)
{
    public const double MaxZoom = 4;

    public static readonly PictureView Whole = new(1);

    public bool IsWhole => Zoom <= 1 && !Mirror;

    /// <summary>The shown part, in fractions of the whole picture.</summary>
    internal (double Left, double Top, double Size) Window()
    {
        var size = 1 / Math.Clamp(Zoom, 1, MaxZoom);
        var x = Math.Clamp(Mirror ? -X : X, -1, 1); // the side the person sees, also when mirrored
        return ((1 - size) * (x + 1) / 2, (1 - size) * (Math.Clamp(Y, -1, 1) + 1) / 2, size);
    }
}

/// <summary>Zooms, moves and mirrors pictures. One output buffer is reused: sinks never keep frames.</summary>
public sealed class FrameZoomer
{
    private const int Bits = 11, One = 1 << Bits;
    private static readonly ParallelOptions Rows = new() { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 2, 1, 4) };
    private byte[] _out = [];

    public VideoFrame Apply(VideoFrame frame, PictureView view)
    {
        if (view.IsWhole)
            return frame;
        int w = frame.Width, h = frame.Height, size = VideoFrame.SizeOf(w, h);
        if (_out.Length != size) _out = new byte[size];
        Plane(frame.Data, 0, w, h, view);
        Plane(frame.Data, w * h, w / 2, h / 2, view);
        Plane(frame.Data, w * h + w * h / 4, w / 2, h / 2, view);
        return new VideoFrame(w, h, _out, frame.TimestampUs);
    }

    private void Plane(byte[] source, int offset, int w, int h, PictureView view)
    {
        var (left, top, size) = view.Window();
        var columns = new (int Left, int Right, int Weight)[w];
        for (var x = 0; x < w; x++)
            columns[view.Mirror ? w - 1 - x : x] = Sample((left + (x + 0.5) / w * size) * w - 0.5, w);
        Parallel.For(0, h, Rows, y =>
        {
            var (y0, y1, fy) = Sample((top + (y + 0.5) / h * size) * h - 0.5, h);
            var upper = source.AsSpan(offset + y0 * w, w);
            var lower = source.AsSpan(offset + y1 * w, w);
            var output = _out.AsSpan(offset + y * w, w);
            for (var x = 0; x < output.Length; x++)
            {
                var (x0, x1, fx) = columns[x];
                var a = upper[x0] * (One - fx) + upper[x1] * fx;
                var b = lower[x0] * (One - fx) + lower[x1] * fx;
                output[x] = (byte)((a * (One - fy) + b * fy + (1 << (2 * Bits - 1))) >> (2 * Bits));
            }
        });
    }

    private static (int, int, int) Sample(double at, int length)
    {
        at = Math.Clamp(at, 0, length - 1);
        var first = (int)at;
        return (first, Math.Min(first + 1, length - 1), (int)((at - first) * One));
    }
}
