using MoonCam.Core.Media;
using MoonCam.Core.Network;
using MoonCam.Platform.Windows.Devices;
using MoonCam.Platform.Windows.Network;
using MoonCam.Platform.Windows.Video;

namespace MoonCam.Platform.Windows.Tests;

public class WindowsPlatformTests
{
    [Fact]
    public void Devices_are_read_from_ffmpeg_without_MoonCams_own_camera()
    {
        const string output = """
            [in#0 @ 000001] "HD Webcam C270" (video)
            [in#0 @ 000001]   Alternative name "@device_pnp_\\?\usb#vid_046d"
            [in#0 @ 000001] "MoonCam" (video)
            [in#0 @ 000001] "OBS Virtual Camera" (none)
            [in#0 @ 000001] "Capture Card" (video, audio)
            [in#0 @ 000001] "Micrófono (Realtek(R) Audio)" (audio)
            """;

        var devices = DirectShowDevices.Parse(output);

        Assert.Equal(["HD Webcam C270", "Capture Card"], devices.Cameras);
        Assert.Equal(["Capture Card", "Micrófono (Realtek(R) Audio)"], devices.Microphones);
    }

    [Fact]
    public void Virtual_switches_do_not_count_when_a_network_has_internet()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var home = new NetworkConnection("a", "Home");
        var wsl = new NetworkConnection("b", "WSL");

        Assert.Equal([home], WindowsNetworkMonitor.Choose([(wsl, false), (home, true)]));
        Assert.Equal([home, wsl], WindowsNetworkMonitor.Choose([(wsl, false), (home, false)]));
        Assert.Empty(WindowsNetworkMonitor.Choose([]));
    }

    /// <summary>Asks the real Windows: a mistake in the COM declarations would silently leave Wi-Fi off.</summary>
    [Fact]
    public void Windows_says_which_networks_this_computer_is_on()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var networks = WindowsNetworkMonitor.Read(); // may be empty, must not throw

        Assert.All(networks, n =>
        {
            Assert.True(Guid.Parse(n.Item1.Id) != Guid.Empty);
            Assert.NotEmpty(n.Item1.Name);
        });
    }

    [Fact]
    public void Pictures_larger_than_1080p_are_shrunk_keeping_their_shape()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var fitted = WindowsVirtualCamera.FitLimits(new VideoFrame(3840, 2160, new byte[VideoFrame.SizeOf(3840, 2160)], 0));

        Assert.Equal((1920, 1080), (fitted.Width, fitted.Height));
    }

    [Fact]
    public void A_picture_written_twice_moves_to_another_slot_and_nobody_reads_yet()
    {
        if (!OperatingSystem.IsWindows())
            return;
        using var camera = new WindowsVirtualCamera("MoonCam", $@"Local\MoonCamTest.{Guid.NewGuid():N}");
        var frame = new VideoFrame(1920, 1080, new byte[VideoFrame.SizeOf(1920, 1080)], 0);

        for (var i = 0; i < 10; i++)
            camera.Push(frame);

        Assert.False(camera.HasReaders);
    }
}
