using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace MoonCam.Platform.Windows.Devices;

/// <summary>The computer's own cameras and microphones, by the names ffmpeg's DirectShow input understands.</summary>
public sealed partial record DirectShowDevices(IReadOnlyList<string> Cameras, IReadOnlyList<string> Microphones)
{
    public static readonly DirectShowDevices None = new([], []);

    [GeneratedRegex("\"(?<name>[^\"]+)\" \\((?<kinds>[a-z, ]+)\\)")]
    private static partial Regex DeviceLine();

    /// <summary>Asks ffmpeg, which takes about half a second: do not call it from the UI thread.</summary>
    public static async Task<DirectShowDevices> FindAsync()
    {
        var info = new ProcessStartInfo("ffmpeg") { RedirectStandardError = true, CreateNoWindow = true, StandardErrorEncoding = Encoding.UTF8 };
        foreach (var argument in new[] { "-hide_banner", "-list_devices", "true", "-f", "dshow", "-i", "dummy" })
            info.ArgumentList.Add(argument);
        try
        {
            using var process = Process.Start(info);
            if (process is null)
                return None;
            var output = await process.StandardError.ReadToEndAsync().ConfigureAwait(false);
            await process.WaitForExitAsync().ConfigureAwait(false);
            return Parse(output);
        }
        catch (Win32Exception)
        {
            return None; // ffmpeg is not installed yet
        }
    }

    /// <summary>Reads ffmpeg's list, leaving out MoonCam's own camera: showing it to itself would be a loop.</summary>
    internal static DirectShowDevices Parse(string output)
    {
        var cameras = new List<string>();
        var microphones = new List<string>();
        foreach (Match match in DeviceLine().Matches(output))
        {
            var name = match.Groups["name"].Value;
            var kinds = match.Groups["kinds"].Value;
            if (kinds.Contains("video", StringComparison.Ordinal) && name != Video.WindowsVirtualCameras.CameraName)
                cameras.Add(name);
            if (kinds.Contains("audio", StringComparison.Ordinal))
                microphones.Add(name);
        }
        return new DirectShowDevices(cameras, microphones);
    }
}
