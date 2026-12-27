namespace MoonCam.Core.Media;

/// <summary>
/// Resizes I420 pictures with bilinear filtering (fixed-point, no allocations besides the output).
/// Used when a consumer has locked the virtual camera to a different resolution than the phone sends.
/// </summary>
public static class I420Scaler
{
    private const int Shift = 16;
    private const int One = 1 << Shift;

    public static VideoFrame Scale(VideoFrame source, int width, int height)
    {
        if (width <= 0 || height <= 0 || width % 2 != 0 || height % 2 != 0)
            throw new ArgumentException($"Invalid target size {width}x{height}.");
        if (source.Width == width && source.Height == height)
            return source;

        var data = new byte[VideoFrame.SizeOf(width, height)];
        int lumaSize = width * height, chromaSize = lumaSize / 4;
        ScalePlane(source.Y, source.Width, source.Height, data.AsSpan(0, lumaSize), width, height);
        ScalePlane(source.U, source.Width / 2, source.Height / 2, data.AsSpan(lumaSize, chromaSize), width / 2, height / 2);
        ScalePlane(source.V, source.Width / 2, source.Height / 2, data.AsSpan(lumaSize + chromaSize, chromaSize), width / 2, height / 2);
        return new VideoFrame(width, height, data, source.TimestampUs);
    }

    private static unsafe void ScalePlane(ReadOnlySpan<byte> source, int srcWidth, int srcHeight, Span<byte> target, int dstWidth, int dstHeight)
    {
        // Sample at pixel centres so the picture does not drift by half a pixel. Columns repeat on every row.
        long stepX = ((long)srcWidth << Shift) / dstWidth, stepY = ((long)srcHeight << Shift) / dstHeight;
        var columns = new (int Left, int Right, int Weight)[dstWidth];
        for (var x = 0; x < dstWidth; x++)
        {
            var sx = Math.Max(0, (x * stepX) + (stepX >> 1) - (One >> 1));
            var x0 = Math.Min((int)(sx >> Shift), srcWidth - 1);
            columns[x] = (x0, Math.Min(x0 + 1, srcWidth - 1), (int)(sx & (One - 1)) >> (Shift - WeightBits));
        }

        fixed (byte* src = source, dst = target)
        {
            byte* from = src, to = dst; // lambdas cannot capture fixed locals; the planes stay pinned until the loop ends
            Parallel.For(0, dstHeight, Rows, y =>
            {
                var sy = Math.Max(0, (y * stepY) + (stepY >> 1) - (One >> 1));
                var y0 = Math.Min((int)(sy >> Shift), srcHeight - 1);
                var fy = (int)(sy & (One - 1)) >> (Shift - WeightBits);
                byte* row0 = from + (long)y0 * srcWidth, row1 = from + (long)Math.Min(y0 + 1, srcHeight - 1) * srcWidth;
                var output = to + (long)y * dstWidth;
                for (var x = 0; x < columns.Length; x++)
                {
                    var (left, right, fx) = columns[x];
                    var top = (row0[left] * (WeightOne - fx)) + (row0[right] * fx);
                    var bottom = (row1[left] * (WeightOne - fx)) + (row1[right] * fx);
                    output[x] = (byte)(((top * (WeightOne - fy)) + (bottom * fy) + (1 << (2 * WeightBits - 1))) >> (2 * WeightBits));
                }
            });
        }
    }

    private const int WeightBits = 11; // 8-bit samples times two 11-bit weights still fit in 32 bits
    private const int WeightOne = 1 << WeightBits;
    private static readonly ParallelOptions Rows = new() { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 2, 1, 4) };
}
