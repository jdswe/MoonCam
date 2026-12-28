namespace MoonCam.Core.Media;

public enum BackgroundMode
{
    None,
    Blur,
    Image,
    /// <summary>A light blur, like a camera with a wide lens: the room is still recognisable.</summary>
    SoftBlur,
}

/// <summary>
/// Blurs or replaces everything behind the person, using the person mask the phone sends (MASK frames).
///
/// The mask is small (256x144) and a little late, so on its own it cuts through hair and fingers. For every picture
/// a guided filter (He et al.) finds the outline again in the picture itself: it works on a copy four times smaller,
/// and only its two coefficients are scaled up, which keeps full detail for little work. Along the outline the
/// colour of the old room is replaced with the person's own, so no dark or coloured rim gives the effect away.
///
/// Without a recent mask the picture passes through untouched, so a phone that stops sending masks never leaves a
/// frozen background. Buffers are reused: sinks never keep frames.
/// </summary>
public sealed class BackgroundCompositor
{
    private const int SmallWidth = 320;
    private const int GuideRadius = 5;        // in small pixels: how far the outline may move to meet the real edge
    private const float GuideNoise = 0.0008f; // contrast below this (squared) is camera noise, not an edge
    private const int ColourRadius = 5;
    private static readonly TimeSpan MaskTimeout = TimeSpan.FromSeconds(1);
    private static readonly ParallelOptions Rows = new() { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 2, 1, 4) };

    private readonly TimeProvider _time;
    private readonly Lock _lock = new();
    private byte[]? _mask;
    private int _maskWidth;
    private int _maskHeight;
    private long _maskReceived;
    private VideoFrame? _image;          // the chosen background, any size
    private VideoFrame? _imageScaled;    // the same, at the size of the current pictures
    private byte[] _out = [];
    private Small? _small;

    public BackgroundCompositor(TimeProvider? time = null) => _time = time ?? TimeProvider.System;

    public BackgroundMode Mode { get; set; }

    /// <summary>True when a mask arrived recently enough to use.</summary>
    public bool HasMask
    {
        get
        {
            lock (_lock)
                return IsMaskFresh;
        }
    }

    private bool IsMaskFresh => _mask is not null && _time.GetElapsedTime(_maskReceived) < MaskTimeout;

    /// <summary>Stores the latest mask (one byte per pixel, 255 = person).</summary>
    public void SetMask(ReadOnlySpan<byte> pixels, int width, int height)
    {
        if (width <= 0 || height <= 0 || pixels.Length < width * height)
            return;
        var mask = pixels[..(width * height)].ToArray(); // a new array: Apply may still be reading the last one
        PersonMask.Clean(mask, width, height);
        lock (_lock)
        {
            if (IsMaskFresh && (_maskWidth, _maskHeight) == (width, height))
                PersonMask.Smooth(mask, _mask!);
            _mask = mask;
            (_maskWidth, _maskHeight) = (width, height);
            _maskReceived = _time.GetTimestamp();
        }
    }

    /// <summary>Reads a MASK payload: u16 width, u16 height (big-endian), then the pixels.</summary>
    public void SetMaskPayload(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 4)
            return;
        int width = payload[0] << 8 | payload[1], height = payload[2] << 8 | payload[3];
        SetMask(payload[4..], width, height);
    }

    /// <summary>The picture shown behind the person in <see cref="BackgroundMode.Image"/>.</summary>
    public void SetImage(VideoFrame? image)
    {
        lock (_lock)
        {
            _image = image;
            _imageScaled = null;
        }
    }

    /// <param name="view">How <paramref name="frame"/> was zoomed; masks always describe the whole picture.</param>
    public VideoFrame Apply(VideoFrame frame, PictureView? view = null)
    {
        var mode = Mode;
        if (mode == BackgroundMode.None)
            return frame;
        byte[] mask;
        int mw, mh;
        VideoFrame? image = null;
        lock (_lock)
        {
            if (!IsMaskFresh)
                return frame;
            (mask, mw, mh) = (_mask!, _maskWidth, _maskHeight);
            if (mode == BackgroundMode.Image)
            {
                if (_image is null)
                    return frame;
                if (_imageScaled is not { } scaled || (scaled.Width, scaled.Height) != (frame.Width, frame.Height))
                    _imageScaled = Cover(_image, frame.Width, frame.Height);
                image = _imageScaled;
            }
        }

        int w = frame.Width, h = frame.Height, size = VideoFrame.SizeOf(w, h);
        if (_out.Length != size) _out = new byte[size];
        if (_small is not { } small || (small.FullWidth, small.FullHeight) != (w, h))
            _small = small = new Small(w, h);
        small.Read(frame);
        small.ReadMask(mask, mw, mh, view ?? PictureView.Whole);
        small.FindOutline();
        small.FindPersonColour();
        if (image is null)
            small.BlurRoom(mode == BackgroundMode.SoftBlur ? 5 : 12);
        Compose(frame, image, small);
        return new VideoFrame(w, h, _out, frame.TimestampUs);
    }

    private void Compose(VideoFrame frame, VideoFrame? image, Small s)
    {
        int w = frame.Width, h = frame.Height, cw = w / 2, uAt = w * h, vAt = uAt + uAt / 4;
        var (src, bg) = (frame.Data, image?.Data);
        // Two rows at a time: they share one row of colour.
        Parallel.For(0, h / 2, Rows, pair =>
        {
            Span<float> gain = stackalloc float[s.Width], offset = stackalloc float[s.Width];
            Span<float> luma = stackalloc float[s.Width], u = stackalloc float[s.Width], v = stackalloc float[s.Width];
            Span<float> roomY = stackalloc float[s.Width], roomU = stackalloc float[s.Width], roomV = stackalloc float[s.Width];
            for (var y = pair * 2; y < pair * 2 + 2; y++)
            {
                var (top, bottom, fy) = s.Row(y);
                Between(s.Gain, gain); Between(s.Offset, offset);
                Between(s.PersonY, luma); Between(s.PersonU, u); Between(s.PersonV, v);
                if (bg is null)
                {
                    Between(s.RoomY, roomY); Between(s.RoomU, roomU); Between(s.RoomV, roomV);
                }
                for (var x = 0; x < w; x++)
                {
                    var (l, r, fx) = s.Columns[x];
                    var i = y * w + x;
                    float value = src[i];
                    var alpha = Matte((gain[l] + (gain[r] - gain[l]) * fx) * (value / 255f) + offset[l] + (offset[r] - offset[l]) * fx);
                    var colour = (x & 1) == 0 && (y & 1) == 0;
                    var c = pair * cw + x / 2;
                    if (alpha >= 1)
                    {
                        _out[i] = src[i];
                        if (colour) (_out[uAt + c], _out[vAt + c]) = (src[uAt + c], src[vAt + c]);
                        continue;
                    }
                    var back = bg is null ? Mix(roomY, l, r, fx) : bg[i];
                    if (alpha > 0)
                    {
                        // Half-covered pixels still contain the old room: lean on the person's colour from further in.
                        var own = Mix(luma, l, r, fx);
                        value = own + (value - own) * (0.35f + 0.65f * alpha);
                        back += (value - back) * alpha;
                    }
                    _out[i] = (byte)(back + 0.5f);
                    if (!colour) continue;
                    var backU = bg is null ? Mix(roomU, l, r, fx) : bg[uAt + c];
                    var backV = bg is null ? Mix(roomV, l, r, fx) : bg[vAt + c];
                    if (alpha > 0)
                    {
                        float ownU = Mix(u, l, r, fx), ownV = Mix(v, l, r, fx);
                        backU += (ownU + (src[uAt + c] - ownU) * alpha - backU) * alpha;
                        backV += (ownV + (src[vAt + c] - ownV) * alpha - backV) * alpha;
                    }
                    (_out[uAt + c], _out[vAt + c]) = ((byte)(backU + 0.5f), (byte)(backV + 0.5f));
                }

                void Between(float[] plane, Span<float> row)
                {
                    var upper = plane.AsSpan(top * s.Width, s.Width);
                    var lower = plane.AsSpan(bottom * s.Width, s.Width);
                    for (var x = 0; x < row.Length; x++) row[x] = upper[x] + (lower[x] - upper[x]) * fy;
                }
            }
        });

        static float Mix(Span<float> row, int l, int r, float t) => row[l] + (row[r] - row[l]) * t;
    }

    /// <summary>Settles what is nearly person or nearly room, and leaves a soft edge in between.</summary>
    private static float Matte(float value)
    {
        var t = Math.Clamp((value - 0.22f) / 0.56f, 0, 1);
        return t * t * (3 - 2 * t);
    }

    /// <summary>The working copy: about 320 pixels wide, whatever the picture's size.</summary>
    private sealed class Small
    {
        public readonly int FullWidth, FullHeight, Width, Height;
        public readonly float[] Gain, Offset, PersonY, PersonU, PersonV, RoomY, RoomU, RoomV;
        public readonly (int Left, int Right, float Weight)[] Columns;
        private readonly int _factor;
        private readonly float[] _y, _u, _v, _person, _weight, _meanY, _meanP, _t1, _t2;

        public Small(int w, int h)
        {
            (FullWidth, FullHeight) = (w, h);
            _factor = Math.Max(2, (int)Math.Round(w / (double)SmallWidth / 2) * 2); // even: colour has half the pixels
            (Width, Height) = ((w + _factor - 1) / _factor, (h + _factor - 1) / _factor);
            float[] New() => new float[Width * Height];
            (Gain, Offset, PersonY, PersonU, PersonV) = (New(), New(), New(), New(), New());
            (RoomY, RoomU, RoomV) = (New(), New(), New());
            (_y, _u, _v, _person, _weight) = (New(), New(), New(), New(), New());
            (_meanY, _meanP, _t1, _t2) = (New(), New(), New(), New());
            Columns = [.. Enumerable.Range(0, w).Select(x => Between(x, Width))];
        }

        public (int Top, int Bottom, float Weight) Row(int y) => Between(y, Height);

        private (int, int, float) Between(int at, int count)
        {
            var p = Math.Clamp((at + 0.5f) / _factor - 0.5f, 0, count - 1);
            var first = (int)p;
            return (first, Math.Min(first + 1, count - 1), p - first);
        }

        /// <summary>Averages blocks of the picture; averaging also removes most camera noise.</summary>
        public void Read(VideoFrame f)
        {
            int w = f.Width, h = f.Height;
            Shrink(f.Data, 0, w, h, _factor, _y);
            Shrink(f.Data, w * h, w / 2, h / 2, _factor / 2, _u);
            Shrink(f.Data, w * h + w * h / 4, w / 2, h / 2, _factor / 2, _v);
        }

        private void Shrink(byte[] data, int offset, int w, int h, int factor, float[] to) => Parallel.For(0, Height, Rows, y =>
        {
            int y0 = Math.Min(y * factor, h - 1), y1 = Math.Min(y0 + factor, h);
            for (var x = 0; x < Width; x++)
            {
                int x0 = Math.Min(x * factor, w - 1), x1 = Math.Min(x0 + factor, w), sum = 0;
                for (var yy = y0; yy < y1; yy++)
                    for (var xx = x0; xx < x1; xx++)
                        sum += data[offset + yy * w + xx];
                to[y * Width + x] = sum / (float)((x1 - x0) * (y1 - y0));
            }
        });

        /// <summary>The mask, bilinear, through the same zoom as the picture.</summary>
        public void ReadMask(byte[] mask, int mw, int mh, PictureView view)
        {
            var (left, top, size) = view.Window();
            for (var y = 0; y < Height; y++)
            {
                var fy = Math.Clamp((top + (y + 0.5) * _factor / FullHeight * size) * mh - 0.5, 0, mh - 1);
                int y0 = (int)fy, y1 = Math.Min(y0 + 1, mh - 1);
                var ty = (float)(fy - y0);
                for (var x = 0; x < Width; x++)
                {
                    var across = (x + 0.5) * _factor / FullWidth;
                    var fx = Math.Clamp((left + (view.Mirror ? 1 - across : across) * size) * mw - 0.5, 0, mw - 1);
                    int x0 = (int)fx, x1 = Math.Min(x0 + 1, mw - 1);
                    var tx = (float)(fx - x0);
                    var a = mask[y0 * mw + x0] * (1 - tx) + mask[y0 * mw + x1] * tx;
                    var b = mask[y1 * mw + x0] * (1 - tx) + mask[y1 * mw + x1] * tx;
                    _person[y * Width + x] = (a * (1 - ty) + b * ty) / 255f;
                }
            }
        }

        /// <summary>Guided filter: near every point, person = gain x brightness + offset.</summary>
        public void FindOutline()
        {
            for (var i = 0; i < _y.Length; i++)
            {
                var l = _y[i] / 255f;
                (_meanY[i], _meanP[i], _t1[i], _t2[i]) = (l, _person[i], l * l, l * _person[i]);
            }
            Average(GuideRadius, _meanY, _meanP, _t1, _t2);
            for (var i = 0; i < _y.Length; i++)
            {
                var gain = (_t2[i] - _meanY[i] * _meanP[i]) / (_t1[i] - _meanY[i] * _meanY[i] + GuideNoise);
                (Gain[i], Offset[i]) = (gain, _meanP[i] - gain * _meanY[i]);
            }
            Average(GuideRadius, Gain, Offset);
        }

        /// <summary>The person's colour near the outline, from pixels that are surely the person.</summary>
        public void FindPersonColour() => Spread(PersonY, PersonU, PersonV, ColourRadius, 1, p => p > 0.9f ? 1f : 0f);

        /// <summary>The room without the person in it, blurred: otherwise a ghost of the person glows around them.</summary>
        public void BlurRoom(int radius) => Spread(RoomY, RoomU, RoomV, radius, 2, p => p < 0.1f ? 1f : 0f);

        private void Spread(float[] y, float[] u, float[] v, int radius, int passes, Func<float, float> weigh)
        {
            for (var i = 0; i < _person.Length; i++)
            {
                var k = weigh(_person[i]) + 0.0005f; // never zero: far from any sample the picture itself is used
                (_weight[i], y[i], u[i], v[i]) = (k, _y[i] * k, _u[i] * k, _v[i] * k);
            }
            for (var pass = 0; pass < passes; pass++)
                Average(radius, _weight, y, u, v);
            for (var i = 0; i < _person.Length; i++)
            {
                var k = 1 / _weight[i];
                (y[i], u[i], v[i]) = (Math.Clamp(y[i] * k, 0, 255), Math.Clamp(u[i] * k, 0, 255), Math.Clamp(v[i] * k, 0, 255));
            }
        }

        private void Average(int radius, params float[][] planes) =>
            Parallel.ForEach(planes, Rows, plane => BoxAverage(plane, Width, Height, radius));
    }

    /// <summary>Mean over a square, in time that does not depend on its size. Edges average what exists.</summary>
    private static void BoxAverage(float[] data, int w, int h, int radius)
    {
        var line = new float[Math.Max(w, h)];
        for (var y = 0; y < h; y++)
            Line(data.AsSpan(y * w, w), 1, w);
        for (var x = 0; x < w; x++)
            Line(data.AsSpan(x), w, h);

        void Line(Span<float> values, int step, int count)
        {
            double sum = 0; // double: a float drifts over a long line and leaves streaks
            for (var i = 0; i < count; i++) line[i] = values[i * step];
            for (var i = 0; i < Math.Min(radius, count); i++) sum += line[i];
            for (var i = 0; i < count; i++)
            {
                if (i + radius < count) sum += line[i + radius];
                if (i - radius - 1 >= 0) sum -= line[i - radius - 1];
                values[i * step] = (float)(sum / (Math.Min(i + radius, count - 1) - Math.Max(i - radius, 0) + 1));
            }
        }
    }

    /// <summary>Scales an image to fill the picture, cropping what does not fit (like CSS object-fit: cover).</summary>
    public static VideoFrame Cover(VideoFrame image, int width, int height)
    {
        double scale = Math.Max((double)width / image.Width, (double)height / image.Height);
        int sw = Math.Max(2, (int)Math.Round(image.Width * scale)) & ~1, sh = Math.Max(2, (int)Math.Round(image.Height * scale)) & ~1;
        sw = Math.Max(sw, width); sh = Math.Max(sh, height);
        var scaled = I420Scaler.Scale(image, sw, sh);
        if ((sw, sh) == (width, height))
            return scaled;
        var output = new byte[VideoFrame.SizeOf(width, height)];
        int x0 = ((sw - width) / 2) & ~1, y0 = ((sh - height) / 2) & ~1;
        for (var y = 0; y < height; y++)
            Array.Copy(scaled.Data, (y0 + y) * sw + x0, output, y * width, width);
        int su = sw * sh, sv = su + su / 4, du = width * height, dv = du + du / 4;
        for (var y = 0; y < height / 2; y++)
        {
            Array.Copy(scaled.Data, su + (y0 / 2 + y) * (sw / 2) + x0 / 2, output, du + y * (width / 2), width / 2);
            Array.Copy(scaled.Data, sv + (y0 / 2 + y) * (sw / 2) + x0 / 2, output, dv + y * (width / 2), width / 2);
        }
        return new VideoFrame(width, height, output, 0);
    }
}
