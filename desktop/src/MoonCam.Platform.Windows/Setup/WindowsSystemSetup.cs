using Component = MoonCam.Core.Setup.Component;
using Win32Exception = System.ComponentModel.Win32Exception;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using MoonCam.Core.Setup;
using MoonCam.Platform.Windows.Video;

namespace MoonCam.Platform.Windows.Setup;

/// <summary>
/// Checks for and installs what MoonCam needs on Windows: its own camera (registered for this user only) and, with
/// winget, FFmpeg and Google's platform tools (adb). Nothing here needs administrator rights.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed partial class WindowsSystemSetup(WindowsVirtualCameras cameras, Func<bool> isVideoDecoderAvailable) : ISystemSetup
{
    private const string FfmpegPackage = "Gyan.FFmpeg.Shared";
    private const string AdbPackage = "Google.PlatformTools";

    public string InstallHint => "Downloads FFmpeg and adb with winget, Windows' own package manager.";

    public string InstallingNotice => "Installing… this can take a few minutes.";

    public IReadOnlyList<Component> Check() =>
    [
        new("USB connection (adb)", "Talks to your phone over the cable.", WindowsTools.IsOnPath("adb.exe")),
        new("Virtual camera", "Lets every app use your phone as a webcam.", WindowsVirtualCameras.IsRegistered()),
        new("Video decoder (FFmpeg)", "Turns the phone's video into pictures.", WindowsTools.IsOnPath("ffmpeg.exe") && isVideoDecoderAvailable()),
    ];

    /// <summary>The names Windows gives its recording devices (cut at 31 characters by this old, instant API).</summary>
    public IReadOnlyList<string> Microphones()
    {
        var names = new List<string>();
        for (nuint i = 0; i < waveInGetNumDevs(); i++)
        {
            if (waveInGetDevCaps(i, out var caps, Marshal.SizeOf<WaveInCaps>()) == 0)
                names.Add(caps.Name);
        }
        return names;
    }

    public async Task<SetupResult> InstallAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            cameras.Register();
            if (!WindowsTools.IsOnPath("ffmpeg.exe") || !isVideoDecoderAvailable())
                await InstallPackageAsync(FfmpegPackage, cancellationToken).ConfigureAwait(false);
            if (!WindowsTools.IsOnPath("adb.exe"))
                await InstallPackageAsync(AdbPackage, cancellationToken).ConfigureAwait(false);
        }
        catch (Win32Exception)
        {
            return new SetupResult(SetupOutcome.Failed, "winget is not available. Install \"App Installer\" from the Microsoft Store.");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return new SetupResult(SetupOutcome.Failed, e.Message);
        }
        WindowsTools.AddToPath();
        var missing = Check().Where(c => !c.IsReady).Select(c => c.Name).ToList();
        return missing.Count == 0
            ? new SetupResult(SetupOutcome.Ready, "Everything is installed.")
            : new SetupResult(SetupOutcome.Failed, $"Still missing: {string.Join(", ", missing)}. Restart MoonCam and try again.");
    }

    private static async Task InstallPackageAsync(string package, CancellationToken cancellationToken)
    {
        var info = new ProcessStartInfo("winget") { CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in new[] { "install", "--id", package, "--exact", "--source", "winget", "--silent",
                     "--accept-source-agreements", "--accept-package-agreements", "--disable-interactivity" })
            info.ArgumentList.Add(argument);
        using var process = Process.Start(info) ?? throw new IOException("Could not start winget.");
        var output = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var errors = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        await Task.WhenAll(output, errors).ConfigureAwait(false); // the check after installing decides whether it worked
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WaveInCaps
    {
        public ushort Manufacturer;
        public ushort Product;
        public uint DriverVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Name;
        public uint Formats;
        public ushort Channels;
        public ushort Reserved;
    }

    [LibraryImport("winmm.dll")]
    private static partial uint waveInGetNumDevs();

#pragma warning disable SYSLIB1054 // the struct holds an inline string, which only the classic marshaller supports
    [DllImport("winmm.dll", EntryPoint = "waveInGetDevCapsW", CharSet = CharSet.Unicode)]
    private static extern uint waveInGetDevCaps(nuint device, out WaveInCaps caps, int size);
#pragma warning restore SYSLIB1054
}
