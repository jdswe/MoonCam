using System.Runtime.Versioning;

namespace MoonCam.Platform.Windows.Setup;

/// <summary>
/// Finds ffmpeg and adb. winget changes the PATH only for programs started later, so MoonCam also looks where
/// winget and Android Studio put them and adds those folders to its own PATH.
/// </summary>
[SupportedOSPlatform("windows")]
public static class WindowsTools
{
    /// <summary>Call at startup, before anything uses ffmpeg or adb, and again after installing them.</summary>
    public static void AddToPath()
    {
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        var missing = new[] { FindFfmpeg(path), FindAdb(path) }.OfType<string>().Distinct().ToList();
        if (missing.Count > 0)
            Environment.SetEnvironmentVariable("PATH", string.Join(Path.PathSeparator, missing.Append(path)));
    }

    public static bool IsOnPath(string file) => IsOnPath(Environment.GetEnvironmentVariable("PATH") ?? "", file);

    /// <summary>The shared build is needed: MoonCam uses FFmpeg's libraries as well as the program.</summary>
    private static string? FindFfmpeg(string path)
        => HasLibraries(path) && IsOnPath(path, "ffmpeg.exe") ? null
            : Candidates("Gyan.FFmpeg.Shared*").FirstOrDefault(d => File.Exists(Path.Combine(d, "ffmpeg.exe")) && HasLibraries(d));

    private static string? FindAdb(string path)
        => IsOnPath(path, "adb.exe") ? null
            : new[]
                {
                    Path.Combine(Environment.GetEnvironmentVariable("ANDROID_HOME") ?? "", "platform-tools"),
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Android", "Sdk", "platform-tools"),
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Android", "Sdk", "platform-tools"),
                }
                .Concat(Candidates("Google.PlatformTools*"))
                .FirstOrDefault(d => Path.IsPathRooted(d) && File.Exists(Path.Combine(d, "adb.exe")));

    private static IEnumerable<string> Candidates(string package)
    {
        yield return Path.Combine(AppContext.BaseDirectory, "tools");
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WinGet", "Packages");
        if (!Directory.Exists(root))
            yield break;
        var options = new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 3, IgnoreInaccessible = true };
        foreach (var folder in Directory.EnumerateDirectories(root, package))
        foreach (var inner in Directory.EnumerateDirectories(folder, "*", options))
            yield return inner;
    }

    private static bool IsOnPath(string path, string file) => Folders(path).Any(d => File.Exists(Path.Combine(d, file)));

    private static bool HasLibraries(string path)
        => Folders(path).Any(d => Directory.Exists(d) && Directory.EnumerateFiles(d, "avcodec-*.dll").Any());

    private static IEnumerable<string> Folders(string path)
        => path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(d => d.Trim('"'));
}
