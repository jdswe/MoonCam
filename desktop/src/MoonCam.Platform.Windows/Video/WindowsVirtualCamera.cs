using System.Runtime.Versioning;
using MoonCam.Core.Media;

namespace MoonCam.Platform.Windows.Video;

/// <summary>
/// Feeds the "MoonCam" DirectShow camera (mooncam-camera.dll), which OBS, Zoom, Discord and browsers list as a
/// webcam. The camera fits any picture size to what each app asked for, so sizes may change at any time; while no
/// video arrives it shows a calm placeholder by itself.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsVirtualCamera : IVirtualCamera
{
    private const int MaxWidth = 1920;
    private const int MaxHeight = 1080;
    private const long ReaderTimeoutMs = 2000;
    private static readonly TimeSpan CheckEvery = TimeSpan.FromMilliseconds(400);

    private readonly Lock _lock = new();
    private readonly SharedVideo _video;
    private readonly Timer _check;
    private bool _disposed;
    private volatile bool _hasReaders;

    public WindowsVirtualCamera(string name) : this(name, SharedVideo.DefaultName)
    {
    }

    internal WindowsVirtualCamera(string name, string memoryName)
    {
        DevicePath = name;
        _video = new SharedVideo(memoryName);
        _check = new Timer(_ => CheckReaders(), null, CheckEvery, CheckEvery);
    }

    public string DevicePath { get; }

    public bool HasReaders => _hasReaders;

    public event Action? ReadersChanged;

    public void Push(VideoFrame frame)
    {
        lock (_lock)
        {
            if (_disposed)
                return;
            _video.Write(FitLimits(frame));
        }
    }

    /// <summary>Pictures larger than 1080p are shrunk, keeping their shape.</summary>
    internal static VideoFrame FitLimits(VideoFrame frame)
    {
        if (frame.Width <= MaxWidth && frame.Height <= MaxHeight)
            return frame;
        var scale = Math.Min((double)MaxWidth / frame.Width, (double)MaxHeight / frame.Height);
        return I420Scaler.Scale(frame, Math.Max(2, (int)(frame.Width * scale) & ~1), Math.Max(2, (int)(frame.Height * scale) & ~1));
    }

    private void CheckReaders()
    {
        lock (_lock)
        {
            if (_disposed)
                return;
            var now = _video.SinceLastRead < ReaderTimeoutMs;
            if (now == _hasReaders)
                return;
            _hasReaders = now;
        }
        ReadersChanged?.Invoke();
    }

    public void Dispose()
    {
        _check.Dispose();
        lock (_lock)
        {
            if (_disposed)
                return;
            _disposed = true;
            _hasReaders = false;
            _video.Dispose();
        }
    }
}
