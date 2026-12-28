namespace MoonCam.Core.Media;

/// <summary>A background picture that ships with MoonCam, drawn in code at any size.</summary>
public sealed record BuiltInBackground(string Id, string Name, Func<int, int, VideoFrame> Draw);

/// <summary>Soft, calm backgrounds that keep the attention on the person.</summary>
public static class BuiltInBackgrounds
{
    public static IReadOnlyList<BuiltInBackground> All { get; } =
    [
        new("white", "White", White),
        new("white-studio", "White studio", WhiteStudio),
        new("white-wall", "White wall with window light", WhiteWall),
        new("cream-wall", "Cream wall", CreamWall),
        new("grey", "Light grey", LightGrey),
        new("bright-room", "Bright room, out of focus", BrightRoom),
        new("evening-room", "Evening room, out of focus", EveningRoom),
        new("moonlit", "Moonlit hills", Moonlit),
        new("aurora", "Aurora", Aurora),
        new("sunset", "Sunset", Sunset),
        new("studio", "Studio", Studio),
        new("ocean", "Ocean", Ocean),
        new("lavender", "Lavender", Lavender),
    ];

    // Rooms and walls look real when they are slightly uneven, as light always is, and carry a little camera grain.

    private static VideoFrame White(int w, int h) => Draw(w, h, (x, y) => Grain((248, 248, 247), x, y, 1.5));

    private static VideoFrame WhiteStudio(int w, int h) => Draw(w, h, (x, y) =>
    {
        double fx = (double)x / w - 0.5, fy = (double)y / h;
        var c = Mix((250, 250, 249), (206, 208, 212), Math.Pow(Math.Sqrt(fx * fx * 1.3 + (fy - 0.4) * (fy - 0.4)) / 0.85, 1.7));
        c = Mix(c, (222, 223, 226), Step(fy, 0.86, 0.05) * 0.5); // where the paper curves into the floor
        return Grain(c, x, y, 2);
    });

    private static VideoFrame WhiteWall(int w, int h) => Draw(w, h, (x, y) =>
    {
        double fx = (double)x / w, fy = (double)y / h;
        var c = Mix((236, 233, 228), (204, 202, 200), fx * 0.75 + fy * 0.25);
        // Sunlight through a window with four panes, falling at an angle and soft at the edges.
        double u = fx + fy * 0.32, v = fy - fx * 0.10;
        var light = Step(u, 0.17, 0.012) * (1 - Step(u, 0.62, 0.016)) * Step(v, 0.06, 0.012) * (1 - Step(v, 0.66, 0.018));
        light *= 1 - Bar(u, 0.395, 0.012, 0.006) * 0.8;
        light *= 1 - Bar(v, 0.36, 0.014, 0.007) * 0.8;
        return Grain(Plaster(Mix(c, (255, 248, 232), light * 0.8), x, y, w), x, y, 2);
    });

    private static VideoFrame CreamWall(int w, int h) => Draw(w, h, (x, y) =>
    {
        double fx = (double)x / w, fy = (double)y / h, dx = fx - 0.3, dy = fy - 0.25;
        return Grain(Plaster(Mix((240, 226, 204), (196, 176, 150), Math.Sqrt(dx * dx + dy * dy) / 1.0), x, y, w), x, y, 2);
    });

    private static VideoFrame LightGrey(int w, int h) => Draw(w, h, (x, y) =>
    {
        double dx = (double)x / w - 0.5, dy = (double)y / h - 0.4;
        return Grain(Mix((214, 216, 219), (158, 161, 167), Math.Sqrt(dx * dx + dy * dy) / 0.8), x, y, 2);
    });

    /// <summary>A window on the left, a shelf and a plant on the right, all well out of focus.</summary>
    private static VideoFrame BrightRoom(int w, int h) => Draw(w, h, (x, y) =>
    {
        double fx = (double)x / w, fy = (double)y / h;
        var c = Mix((232, 228, 220), (206, 198, 186), fx * 0.6 + fy * 0.4);
        c = Mix(c, (176, 150, 122), Step(fy, 0.83, 0.07));                                   // floor
        var window = Box(fx, fy, 0.05, 0.34, 0.08, 0.66, 0.045);
        c = Mix(c, Mix((255, 255, 252), (222, 236, 226), fy), window);
        c = Mix(c, (226, 222, 214), window * Math.Max(Bar(fx, 0.195, 0.008, 0.022), Bar(fy, 0.36, 0.012, 0.036)) * 0.7);
        c = Mix(c, (255, 250, 238), Math.Exp(-Math.Pow((fx - 0.2) / 0.28, 2) - Math.Pow((fy - 0.4) / 0.4, 2)) * 0.35);
        foreach (var shelf in Shelves) c = Mix(c, (170, 132, 96), Box(fx, fy, 0.68, 0.96, shelf, shelf + 0.026, 0.022));
        foreach (var (left, right, top, bottom, colour) in Things) c = Mix(c, colour, Box(fx, fy, left, right, top, bottom, 0.024) * 0.8);
        foreach (var (px, py, r) in Leaves) c = Mix(c, (104, 142, 98), Disc((fx - px) * w / h, fy - py, r, 0.09) * 0.42);
        c = Mix(c, (222, 214, 204), Box(fx, fy, 0.565, 0.635, 0.76, 0.90, 0.03));            // plant pot
        return Grain(c, x, y, 2);
    });

    private static readonly double[] Shelves = [0.30, 0.54];

    private static readonly (double, double, double, double, (double, double, double))[] Things =
    [
        (0.71, 0.735, 0.17, 0.30, (188, 92, 78)), (0.74, 0.76, 0.19, 0.30, (232, 214, 182)), (0.765, 0.79, 0.16, 0.30, (86, 112, 138)),
        (0.87, 0.93, 0.21, 0.30, (240, 236, 228)), (0.72, 0.80, 0.45, 0.54, (214, 190, 156)), (0.86, 0.885, 0.40, 0.54, (112, 134, 120)),
        (0.89, 0.915, 0.42, 0.54, (206, 158, 104)),
    ];

    private static readonly (double, double, double)[] Leaves =
        [(0.60, 0.62, 0.10), (0.565, 0.52, 0.075), (0.635, 0.50, 0.08), (0.60, 0.42, 0.065), (0.55, 0.66, 0.06), (0.65, 0.64, 0.065)];

    /// <summary>A lamp, a dark wall and small lights far out of focus.</summary>
    private static VideoFrame EveningRoom(int w, int h) => Draw(w, h, (x, y) =>
    {
        double fx = (double)x / w, fy = (double)y / h;
        var c = Mix((74, 62, 60), (38, 32, 38), fy * 0.6 + fx * 0.4);
        double dx = (fx - 0.17) * w / h, dy = fy - 0.36, d = Math.Sqrt(dx * dx + dy * dy);
        c = Mix(c, (255, 178, 96), Math.Exp(-d / 0.24) * 0.62);
        c = Mix(c, (255, 226, 176), Box(fx, fy, 0.115, 0.225, 0.27, 0.43, 0.04) * 0.92);     // lamp shade
        c = Mix(c, (52, 38, 32), Box(fx, fy, 0.163, 0.177, 0.44, 0.74, 0.02) * 0.6);
        c = Mix(c, (64, 44, 34), Step(fy, 0.76, 0.06) * 0.8);                                  // sideboard
        foreach (var (px, py, r, k) in Lights) c = Mix(c, (255, 204, 140), Disc((fx - px) * w / h, fy - py, r, 0.005) * k);
        return Grain(c, x, y, 2.5);
    });

    private static readonly (double, double, double, double)[] Lights =
    [
        (0.60, 0.20, 0.030, 0.34), (0.67, 0.29, 0.036, 0.26), (0.74, 0.17, 0.028, 0.38), (0.81, 0.27, 0.034, 0.28),
        (0.88, 0.19, 0.030, 0.36), (0.94, 0.31, 0.036, 0.24), (0.64, 0.41, 0.026, 0.20), (0.78, 0.42, 0.030, 0.18),
    ];

    /// <summary>0 before <paramref name="at"/>, 1 after it, with a soft change in between.</summary>
    private static double Step(double value, double at, double soft)
    {
        var t = Math.Clamp((value - at) / soft / 2 + 0.5, 0, 1);
        return t * t * (3 - 2 * t);
    }

    private static double Bar(double value, double at, double half, double soft) => Step(value, at - half, soft) * (1 - Step(value, at + half, soft));

    private static double Box(double x, double y, double left, double right, double top, double bottom, double soft) =>
        x < left - soft || x > right + soft || y < top - soft * 1.8 || y > bottom + soft * 1.8 ? 0
        : Step(x, left, soft) * (1 - Step(x, right, soft)) * Step(y, top, soft * 1.8) * (1 - Step(y, bottom, soft * 1.8));

    private static double Disc(double dx, double dy, double radius, double soft) => 1 - Step(Math.Sqrt(dx * dx + dy * dy), radius, soft);

    private static (double R, double G, double B) Grain((double R, double G, double B) c, int x, int y, double amount)
    {
        var n = (Hash(x, y) - 0.5) * 2 * amount;
        return (c.R + n, c.G + n, c.B + n);
    }

    /// <summary>The faint, broad unevenness of a painted wall.</summary>
    private static (double R, double G, double B) Plaster((double R, double G, double B) c, int x, int y, int w)
    {
        double cell = w / 90.0, gx = x / cell, gy = y / cell, tx = gx - Math.Floor(gx), ty = gy - Math.Floor(gy);
        int ix = (int)gx, iy = (int)gy;
        (tx, ty) = (tx * tx * (3 - 2 * tx), ty * ty * (3 - 2 * ty));
        double a = Hash(ix, iy) + (Hash(ix + 1, iy) - Hash(ix, iy)) * tx, b = Hash(ix, iy + 1) + (Hash(ix + 1, iy + 1) - Hash(ix, iy + 1)) * tx;
        var n = (a + (b - a) * ty - 0.5) * 5;
        return (c.R + n, c.G + n, c.B + n);
    }

    private static VideoFrame Moonlit(int w, int h) => Draw(w, h, (x, y) =>
    {
        double fx = (double)x / w, fy = (double)y / h;
        var c = fy < 0.55 ? Mix((14, 16, 52), (78, 52, 140), fy / 0.55) : Mix((78, 52, 140), (236, 140, 120), Math.Min(1, (fy - 0.55) / 0.25));
        double dx = fx - 0.72, dy = (fy - 0.28) * h / w, d = Math.Sqrt(dx * dx + dy * dy);
        c = d < 0.055 ? (246, 242, 228) : Mix(c, (220, 212, 255), Math.Exp(-(d - 0.055) / 0.09) * 0.5);
        if (Hash(x, y) > 0.9988 && fy < 0.6) c = Mix(c, (255, 255, 255), 0.8);
        if (fy > 0.66 + 0.06 * Math.Sin(fx * 7) + 0.03 * Math.Sin(fx * 19)) c = Mix((60, 44, 104), (34, 26, 70), fy);
        if (fy > 0.80 + 0.06 * Math.Sin(fx * 4.2 + 1.3)) c = (18, 15, 40);
        return c;
    });

    private static VideoFrame Aurora(int w, int h) => Draw(w, h, (x, y) =>
    {
        double fx = (double)x / w, fy = (double)y / h;
        var c = Mix((8, 14, 34), (14, 30, 60), fy);
        var band1 = Math.Exp(-Math.Pow((fy - 0.35 - 0.12 * Math.Sin(fx * 5 + 0.5)) / 0.09, 2));
        var band2 = Math.Exp(-Math.Pow((fy - 0.5 - 0.08 * Math.Sin(fx * 7 + 2)) / 0.07, 2));
        c = Mix(c, (60, 230, 170), band1 * 0.7);
        c = Mix(c, (150, 90, 255), band2 * 0.55);
        if (Hash(x, y) > 0.999) c = Mix(c, (255, 255, 255), 0.7);
        return c;
    });

    private static VideoFrame Sunset(int w, int h) => Draw(w, h, (x, y) =>
    {
        double fx = (double)x / w, fy = (double)y / h;
        var c = fy < 0.6 ? Mix((255, 120, 90), (255, 196, 120), fy / 0.6) : Mix((255, 196, 120), (120, 70, 110), (fy - 0.6) / 0.4);
        double dx = fx - 0.3, dy = (fy - 0.62) * h / w, d = Math.Sqrt(dx * dx + dy * dy);
        return d < 0.09 ? Mix((255, 236, 180), c, Math.Clamp((d - 0.08) / 0.01, 0, 1)) : Mix(c, (255, 220, 160), Math.Exp(-d / 0.12) * 0.35);
    });

    private static VideoFrame Studio(int w, int h) => Draw(w, h, (x, y) =>
    {
        double dx = (double)x / w - 0.5, dy = (double)y / h - 0.45, d = Math.Sqrt(dx * dx + dy * dy);
        return Mix((120, 124, 134), (40, 42, 50), Math.Clamp(d / 0.75, 0, 1));
    });

    private static VideoFrame Ocean(int w, int h) => Draw(w, h, (x, y) =>
    {
        double fx = (double)x / w, fy = (double)y / h;
        var c = Mix((18, 120, 160), (8, 40, 80), fy);
        var light = Math.Max(0, Math.Sin(fx * 30 + Math.Sin(fy * 12) * 2) * Math.Sin(fy * 20 + fx * 6)) * (1 - fy) * 0.25;
        return Mix(c, (180, 240, 255), light);
    });

    private static VideoFrame Lavender(int w, int h) => Draw(w, h, (x, y) =>
    {
        double fx = (double)x / w, fy = (double)y / h;
        var c = Mix((190, 170, 240), (120, 140, 230), (fx + fy) / 2);
        double dx = fx - 0.8, dy = fy - 0.2;
        return Mix(c, (255, 210, 235), Math.Exp(-(dx * dx + dy * dy) / 0.08) * 0.6);
    });

    private static (double R, double G, double B) Mix((double R, double G, double B) a, (double R, double G, double B) b, double k)
    {
        k = Math.Clamp(k, 0, 1);
        return (a.R + (b.R - a.R) * k, a.G + (b.G - a.G) * k, a.B + (b.B - a.B) * k);
    }

    private static double Hash(int x, int y)
    {
        var n = (uint)(x * 374761393 + y * 668265263);
        n = (n ^ (n >> 13)) * 1274126177;
        return (n ^ (n >> 16)) / (double)uint.MaxValue;
    }

    /// <summary>Paints an RGB function into a BT.601 (video range) I420 frame.</summary>
    public static VideoFrame Draw(int width, int height, Func<int, int, (double R, double G, double B)> pixel)
    {
        width &= ~1; height &= ~1;
        var data = new byte[VideoFrame.SizeOf(width, height)];
        int yPlane = width * height, cw = width / 2;
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        {
            var (r, g, b) = pixel(x, y);
            data[y * width + x] = Clamp(16 + 0.257 * r + 0.504 * g + 0.098 * b);
            if ((x & 1) == 0 && (y & 1) == 0)
            {
                var i = (y / 2) * cw + x / 2;
                data[yPlane + i] = Clamp(128 - 0.148 * r - 0.291 * g + 0.439 * b);
                data[yPlane + yPlane / 4 + i] = Clamp(128 + 0.439 * r - 0.368 * g - 0.071 * b);
            }
        }
        return new VideoFrame(width, height, data, 0);
    }

    private static byte Clamp(double v) => (byte)Math.Clamp(Math.Round(v), 0, 255);
}
