using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using Microsoft.Win32;
using MoonCam.Core.Media;

namespace MoonCam.Platform.Windows.Video;

/// <summary>
/// Registers and opens the "MoonCam" camera. Registration is for the current user only (HKCU), so it needs no
/// administrator rights. The DLL is copied to a folder named after its content: an app that has the old version
/// loaded never blocks an update, and moving or deleting MoonCam's own folder does not break the camera.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsVirtualCameras(string? library = null) : IVirtualCameraProvider
{
    public const string CameraName = "MoonCam";
    public const string LibraryName = "mooncam-camera.dll";
    internal const string ClassId = "{6E0B7C52-3C0F-4B53-9C1E-4D6F6F6E4341}";
    private const string VideoInputCategory = "{860BB310-5D01-11D0-BD3B-00A0C911CE86}";
    private const string Classes = @"Software\Classes\CLSID\";

    private readonly string _library = library ?? Path.Combine(AppContext.BaseDirectory, LibraryName);

    public IReadOnlyList<VirtualCameraDevice> Find() => IsRegistered() ? [new(CameraName, CameraName)] : [];

    public IVirtualCamera Open(VirtualCameraDevice device) => new WindowsVirtualCamera(device.Path);

    public static bool IsRegistered()
    {
        using var server = Registry.CurrentUser.OpenSubKey($@"{Classes}{ClassId}\InprocServer32");
        using var instance = Registry.CurrentUser.OpenSubKey($@"{Classes}{VideoInputCategory}\Instance\{ClassId}");
        return instance is not null && server?.GetValue(null) is string path && File.Exists(path);
    }

    /// <summary>Installs or updates the camera. Cheap when nothing changed, so it runs at every start.</summary>
    public void Register()
    {
        if (RuntimeInformation.OSArchitecture != Architecture.X64)
            throw new IOException("The MoonCam camera needs 64-bit Windows (x64).");
        if (!File.Exists(_library))
            throw new IOException($"{LibraryName} is missing. Download MoonCam again.");
        var bytes = File.ReadAllBytes(_library);
        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "MoonCam", "camera", Convert.ToHexStringLower(SHA256.HashData(bytes))[..16]);
        var installed = Path.Combine(folder, LibraryName);
        if (!File.Exists(installed) || !File.ReadAllBytes(installed).AsSpan().SequenceEqual(bytes))
        {
            Directory.CreateDirectory(folder);
            var temporary = installed + ".tmp";
            File.WriteAllBytes(temporary, bytes);
            File.Move(temporary, installed, overwrite: true);
        }

        using (var type = Registry.CurrentUser.CreateSubKey(Classes + ClassId))
            type.SetValue(null, CameraName);
        using (var server = Registry.CurrentUser.CreateSubKey($@"{Classes}{ClassId}\InprocServer32"))
        {
            server.SetValue(null, installed);
            server.SetValue("ThreadingModel", "Both");
        }
        using (var instance = Registry.CurrentUser.CreateSubKey($@"{Classes}{VideoInputCategory}\Instance\{ClassId}"))
        {
            instance.SetValue("FriendlyName", CameraName);
            instance.SetValue("CLSID", ClassId);
        }
        RemoveOldVersions(Path.GetDirectoryName(folder)!, folder);
    }

    /// <summary>Removes the camera from every app's list.</summary>
    public static void Unregister()
    {
        Registry.CurrentUser.DeleteSubKeyTree($@"{Classes}{VideoInputCategory}\Instance\{ClassId}", throwOnMissingSubKey: false);
        Registry.CurrentUser.DeleteSubKeyTree(Classes + ClassId, throwOnMissingSubKey: false);
    }

    private static void RemoveOldVersions(string root, string keep)
    {
        foreach (var old in Directory.EnumerateDirectories(root).Where(d => d != keep))
        {
            try
            {
                Directory.Delete(old, recursive: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // An app still has it loaded; the next start tries again.
            }
        }
    }
}
