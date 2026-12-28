using System.Diagnostics;
using MoonCam.Core.Media;

namespace MoonCam.Infrastructure.Capture;

/// <summary>
/// Reads one of the computer's own cameras with ffmpeg (V4L2 on Linux, DirectShow on Windows) as raw I420 at 1280x720, 30 fps, so MoonCam can
/// take photos and record videos — with shapes, filters and blur — when no phone is connected.
/// </summary>
public sealed class LocalCameraSource : IAsyncDisposable
{
    public const int Width = 1280;
    public const int Height = 720;
    private readonly Process _ffmpeg;
    private readonly Task _reader;
    private readonly CancellationTokenSource _stop = new();
    private readonly TaskCompletionSource<string?> _started = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private LocalCameraSource(Process ffmpeg, Action<VideoFrame> onFrame, Action<string>? onEnded)
    {
        _ffmpeg = ffmpeg;
        _reader = Task.Run(() => ReadLoopAsync(onFrame, onEnded));
    }

    public static IReadOnlyList<string> Arguments(string device) => Arguments(device, OperatingSystem.IsWindows());

    /// <param name="anyFormat">Takes the camera's own size and rate, for cameras that cannot do 720p at 30 fps.</param>
    internal static IReadOnlyList<string> Arguments(string device, bool directShow, bool anyFormat = false) =>
    [
        "-hide_banner", "-loglevel", "error",
        // MJPEG: uncompressed 720p over USB 2 only reaches about 10 pictures a second.
        .. directShow
            ? (string[])["-f", "dshow", "-rtbufsize", "64M", .. anyFormat ? (string[])[] : ["-framerate", "30", "-video_size", $"{Width}x{Height}"], "-i", $"video={device}"]
            : ["-f", "v4l2", .. anyFormat ? (string[])[] : ["-input_format", "mjpeg", "-framerate", "30", "-video_size", $"{Width}x{Height}"], "-i", device],
        "-vf", $"scale={Width}:{Height}:force_original_aspect_ratio=increase,crop={Width}:{Height}",
        "-pix_fmt", "yuv420p", "-f", "rawvideo", "pipe:1",
    ];

    /// <summary>
    /// Opens the camera and waits for its first picture, so a camera that opens but never delivers (another app
    /// has it) is an error here and not a frozen preview. <paramref name="onEnded"/> is called only if it stops later.
    /// </summary>
    /// <exception cref="IOException">The camera gave no picture; the message says what to do.</exception>
    public static async Task<LocalCameraSource> OpenAsync(string device, Action<VideoFrame> onFrame, Action<string>? onEnded = null)
    {
        var error = "";
        foreach (var anyFormat in new[] { false, true })
        {
            var camera = Start(device, onFrame, onEnded, anyFormat);
            string? failure;
            try
            {
                failure = await camera._started.Task.WaitAsync(FirstPictureTimeout).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                failure = "The camera sent no picture.";
            }
            if (failure is null)
                return camera;
            await camera.DisposeAsync().ConfigureAwait(false);
            error = failure;
            if (IsBusy(error))
                break;
        }
        throw new IOException(Explain(error));
    }

    private static readonly TimeSpan FirstPictureTimeout = TimeSpan.FromSeconds(8);

    /// <summary>
    /// How ffmpeg reports a camera that another app holds: DirectShow opens it and then fails while reading.
    /// </summary>
    internal static bool IsBusy(string error) =>
        error.Contains("Error during demuxing", StringComparison.OrdinalIgnoreCase)
        || error.Contains("already in use", StringComparison.OrdinalIgnoreCase)
        || error.Contains("resource busy", StringComparison.OrdinalIgnoreCase);

    internal static string Explain(string error) => IsBusy(error)
        ? "Another app is using the computer's camera (OBS, Zoom, Teams…). Close it there and choose the camera again."
        : $"The computer's camera could not start: {error.Split('\n')[^1].Trim()}";

    private static LocalCameraSource Start(string device, Action<VideoFrame> onFrame, Action<string>? onEnded, bool anyFormat)
    {
        var info = new ProcessStartInfo("ffmpeg") { CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in Arguments(device, OperatingSystem.IsWindows(), anyFormat))
            info.ArgumentList.Add(arg);
        var process = Process.Start(info) ?? throw new IOException("Could not start ffmpeg.");
        return new LocalCameraSource(process, onFrame, onEnded);
    }

    private async Task ReadLoopAsync(Action<VideoFrame> onFrame, Action<string>? onEnded)
    {
        var size = VideoFrame.SizeOf(Width, Height);
        var buffer = new byte[size];
        var stdout = _ffmpeg.StandardOutput.BaseStream;
        var errors = _ffmpeg.StandardError.ReadToEndAsync();
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                var filled = 0;
                while (filled < size)
                {
                    var read = await stdout.ReadAsync(buffer.AsMemory(filled), _stop.Token).ConfigureAwait(false);
                    if (read == 0)
                    {
                        var message = (await errors.ConfigureAwait(false)).Trim() is { Length: > 0 } text ? text : "The camera stopped.";
                        if (!_started.TrySetResult(message) && !_stop.IsCancellationRequested)
                            onEnded?.Invoke(message);
                        return;
                    }
                    filled += read;
                }
                onFrame(new VideoFrame(Width, Height, buffer, Environment.TickCount64 * 1000));
                _started.TrySetResult(null);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (IOException)
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        if (!_ffmpeg.HasExited)
        {
            try { _ffmpeg.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            await _ffmpeg.WaitForExitAsync().ConfigureAwait(false);
        }
        await _reader.ConfigureAwait(false);
        _ffmpeg.Dispose();
        _stop.Dispose();
    }
}
