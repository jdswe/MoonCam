using MoonCam.Core.Media;
using Microsoft.Extensions.Time.Testing;

namespace MoonCam.Core.Tests.Media;

public class EffectsTests
{
    private static VideoFrame Solid(int w, int h, byte y, byte u = 128, byte v = 128)
    {
        var data = new byte[VideoFrame.SizeOf(w, h)];
        data.AsSpan(0, w * h).Fill(y);
        data.AsSpan(w * h, w * h / 4).Fill(u);
        data.AsSpan(w * h * 5 / 4).Fill(v);
        return new VideoFrame(w, h, data, 0);
    }

    [Fact]
    public void Mono_removes_all_colour_and_keeps_brightness()
    {
        var output = new FrameFilter().Apply(Solid(8, 8, 150, 90, 200), FilterKind.Mono);

        Assert.Equal(150, output.Data[0]);
        Assert.All(output.Data.AsSpan(64).ToArray(), b => Assert.Equal(128, b));
    }

    [Fact]
    public void Warm_moves_colour_towards_red_and_away_from_blue()
    {
        var output = new FrameFilter().Apply(Solid(8, 8, 120), FilterKind.Warm);

        Assert.True(output.Data[64] < 128);        // U: less blue
        Assert.True(output.Data[64 + 16] > 128);   // V: more red
    }

    [Fact]
    public void Without_a_mask_the_background_is_left_alone()
    {
        var compositor = new BackgroundCompositor { Mode = BackgroundMode.Blur };
        var frame = Solid(32, 18, 100);

        Assert.Same(frame, compositor.Apply(frame));
    }

    [Fact]
    public void The_person_stays_and_the_background_is_replaced()
    {
        var time = new FakeTimeProvider();
        var compositor = new BackgroundCompositor(time) { Mode = BackgroundMode.Image };
        compositor.SetImage(Solid(64, 36, 30));
        // Mask: left half background (0), right half person (255).
        var mask = new byte[16 * 9];
        for (var y = 0; y < 9; y++)
        for (var x = 8; x < 16; x++)
            mask[y * 16 + x] = 255;
        compositor.SetMask(mask, 16, 9);

        var output = compositor.Apply(Solid(64, 36, 200));

        Assert.Equal(30, output.Data[18 * 64 + 2]);    // far left: background image
        Assert.Equal(200, output.Data[18 * 64 + 61]);  // far right: the person
    }

    [Fact]
    public void An_old_mask_is_ignored_so_a_silent_phone_never_freezes_the_effect()
    {
        var time = new FakeTimeProvider();
        var compositor = new BackgroundCompositor(time) { Mode = BackgroundMode.Blur };
        compositor.SetMask(new byte[16 * 9], 16, 9);
        time.Advance(TimeSpan.FromSeconds(2));
        var frame = Solid(32, 18, 100);

        Assert.Same(frame, compositor.Apply(frame));
    }

    [Fact]
    public void Mask_payload_carries_its_size()
    {
        var compositor = new BackgroundCompositor { Mode = BackgroundMode.Blur };
        var payload = new byte[4 + 4 * 2];
        payload[1] = 4; payload[3] = 2;
        compositor.SetMaskPayload(payload);

        Assert.True(compositor.HasMask);
    }

    /// <summary>
    /// A person-like shape in front of a brighter wall, with the kind of mask a phone sends: small, blurred, a
    /// little late and with a hole in the face. The result is compared with the exact answer.
    /// </summary>
    [Fact]
    public void The_outline_follows_the_picture_and_not_the_coarse_mask()
    {
        const int w = 640, h = 360, mw = 256, mh = 144, person = 70, wall = 170, studio = 235;
        static bool IsPerson(double x, double y)
        {
            double hx = (x - 320) / 62, hy = (y - 130) / 80, bx = (x - 320) / 170, by = (y - 370) / 165;
            return hx * hx + hy * hy < 1 || bx * bx + by * by < 1;
        }
        var random = new Random(5);
        var frame = Solid(w, h, 0);
        for (var y = 0; y < h; y++)
        for (var x = 0; x < w; x++)
            frame.Data[y * w + x] = (byte)((IsPerson(x, y) ? person : wall) + random.Next(-4, 5));
        var mask = new byte[mw * mh];
        for (var y = 0; y < mh; y++)
        for (var x = 0; x < mw; x++)
        {
            var sum = 0;
            for (var dy = -3; dy <= 3; dy++)
            for (var dx = -3; dx <= 3; dx++)
                sum += IsPerson((x + dx) * 2.5 + 6, (y + dy) * 2.5) ? 255 : 0; // 6 pixels late
            mask[y * mw + x] = (byte)(sum / 49);
        }
        for (var y = 50; y < 57; y++)
        for (var x = 124; x < 131; x++)
            mask[y * mw + x] = 40; // the face, seen badly
        var compositor = new BackgroundCompositor(new FakeTimeProvider()) { Mode = BackgroundMode.Image };
        compositor.SetImage(Solid(w, h, studio));
        compositor.SetMask(mask, mw, mh);

        var output = compositor.Apply(frame);

        int oldWall = 0, lostPerson = 0;
        for (var y = 0; y < h; y++)
        for (var x = 0; x < w; x++)
        {
            var value = output.Data[y * w + x];
            if (IsPerson(x, y)) lostPerson += Math.Abs(value - person) > 40 ? 1 : 0;
            else oldWall += Math.Abs(value - studio) > 40 ? 1 : 0;
        }
        // Just stretching the mask over the picture, as MoonCam 0.6 did, gets 1 to 2 % of such pictures wrong.
        Assert.InRange((lostPerson + oldWall) / (double)(w * h), 0, 0.008);
        Assert.InRange(output.Data[132 * w + 318], person - 10, person + 10); // the hole in the face is gone
    }

    [Fact]
    public void A_poster_on_the_wall_is_not_kept_with_the_person()
    {
        var mask = new byte[64 * 36];
        for (var y = 10; y < 36; y++) mask.AsSpan(y * 64 + 24, 20).Fill(255);
        for (var y = 6; y < 12; y++) mask.AsSpan(y * 64 + 6, 5).Fill(230);

        PersonMask.Clean(mask, 64, 36);

        Assert.Equal(0, mask[8 * 64 + 8]);
        Assert.Equal(255, mask[20 * 64 + 30]);
    }

    [Fact]
    public void Zoom_shows_the_chosen_side_and_the_background_stays_still()
    {
        var frame = Solid(64, 36, 50);
        for (var y = 0; y < 36; y++) frame.Data.AsSpan(y * 64 + 32, 32).Fill(200); // dark left half, bright right half
        var zoomer = new FrameZoomer();

        Assert.Same(frame, zoomer.Apply(frame, PictureView.Whole));
        Assert.Equal(50, zoomer.Apply(frame, new PictureView(2, X: -1)).Data[18 * 64 + 50]);
        Assert.Equal(200, zoomer.Apply(frame, new PictureView(2, X: 1)).Data[18 * 64 + 10]);
        Assert.Equal(200, zoomer.Apply(frame, new PictureView(1, Mirror: true)).Data[18 * 64 + 5]);
        // "Right" is the right side of what is on screen, also in a mirror.
        Assert.Equal(50, zoomer.Apply(frame, new PictureView(2, X: 1, Mirror: true)).Data[18 * 64 + 10]);

        // The mask describes the whole picture, so it must be zoomed and mirrored with it.
        var mask = new byte[64 * 36];
        for (var y = 0; y < 36; y++) mask.AsSpan(y * 64 + 32, 32).Fill(255); // the person is the bright half
        var compositor = new BackgroundCompositor(new FakeTimeProvider()) { Mode = BackgroundMode.Image };
        compositor.SetImage(Solid(64, 36, 120));
        compositor.SetMask(mask, 64, 36);
        var view = new PictureView(1, Mirror: true);
        var output = compositor.Apply(zoomer.Apply(frame, view), view);
        Assert.Equal(200, output.Data[18 * 64 + 5]);
        Assert.Equal(120, output.Data[18 * 64 + 58]);
    }

    [Theory]
    [InlineData("white")]
    [InlineData("white-studio")]
    [InlineData("white-wall")]
    [InlineData("cream-wall")]
    [InlineData("grey")]
    [InlineData("bright-room")]
    [InlineData("evening-room")]
    [InlineData("moonlit")]
    [InlineData("aurora")]
    [InlineData("sunset")]
    [InlineData("studio")]
    [InlineData("ocean")]
    [InlineData("lavender")]
    public void Every_built_in_background_draws_at_the_requested_size(string id)
    {
        var background = BuiltInBackgrounds.All.Single(b => b.Id == id);
        var frame = background.Draw(320, 180);

        Assert.Equal((320, 180), (frame.Width, frame.Height));
        Assert.Contains(frame.Data.AsSpan(0, 320 * 180).ToArray(), b => b > 40); // not a black picture
    }
}
