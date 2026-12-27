using System.Buffers;
using System.Diagnostics;
using System.Threading.Channels;
using MoonCam.Core.Media;

namespace MoonCam.Infrastructure.Capture;

/// <summary>Where a recording takes its sound from, in ffmpeg's words: ("pulse", "default") or ("dshow", "audio=Microphone").</summary>
public sealed record AudioInput(string Format, string Device);

/// <summary>
/// Records what apps see (shape and background included) to an MP4 with ffmpeg: H.264 video and AAC sound
/// from a PipeWire source (the phone's "MoonCam Microphone", or the computer's microphone). Frames go through a small queue and are dropped when the
/// encoder falls behind, so recording never slows the live picture. If the picture changes size mid-recording
/// (a new shape or resolution) frames are scaled to the size the recording started with.
/// </summary>
public sealed class Recorder : IVideoSink, IAsyncDisposable
{
    private readonly Channel<byte[]> _queue = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(8)
    {
        FullMode = BoundedChannelFullMode.Wait,
        SingleReader = true,
    });
    private readonly Process _ffmpeg;
    private readonly Task _writer;
    private readonly int _width;
    private readonly int _height;
    private long _frames;
    private long _dropped;
    private volatile string? _firstError;

    private const string DirectShow = "dshow";
    private readonly bool _needsInterrupt;

    private Recorder(Process ffmpeg, int width, int height, string path, bool needsInterrupt)
    {
        _needsInterrupt = needsInterrupt;
        _ffmpeg = ffmpeg;
        _width = width;
        _height = height;
        Path = path;
        ffmpeg.ErrorDataReceived += (_, e) =>
        {
            if (!string.IsNullOrWhiteSpace(e.Data))
                _firstError ??= e.Data.Trim(); // the first line names the cause, the rest repeat it
        };
        ffmpeg.BeginErrorReadLine();
        _writer = Task.Run(WriteLoopAsync);
    }

    public string Path { get; }
    public DateTimeOffset Started { get; } = DateTimeOffset.Now;
    public long Frames => Interlocked.Read(ref _frames);
    public long Dropped => Interlocked.Read(ref _dropped);

    /// <summary>FFmpeg 9 refuses -thread_queue_size on inputs, older versions need it for steady sound. Asked once.</summary>
    private static readonly Lazy<bool> QueuesInputs = new(() =>
    {
        var info = new ProcessStartInfo("ffmpeg") { CreateNoWindow = true, RedirectStandardError = true, RedirectStandardInput = true };
        foreach (var arg in new[] { "-hide_banner", "-loglevel", "quiet", "-thread_queue_size", "8", "-f", "lavfi", "-i", "anullsrc",
                     "-t", "0.01", "-f", "null", "-" })
            info.ArgumentList.Add(arg);
        using var probe = Process.Start(info) ?? throw new IOException("Could not start ffmpeg.");
        probe.StandardError.ReadToEnd();
        probe.WaitForExit();
        return probe.ExitCode == 0;
    });

    /// <summary>ffmpeg arguments: raw I420 from stdin, timed by the clock so sound and picture stay together.</summary>
    /// <param name="audioFilter">An ffmpeg audio filter for the sound, e.g. noise reduction for the computer's microphone.</param>
    /// <param name="queueInputs">Whether this ffmpeg takes -thread_queue_size on inputs (before FFmpeg 9).</param>
    public static IReadOnlyList<string> Arguments(int width, int height, string? audioSource, string path, string? audioFilter = null,
        string audioFormat = "pulse", bool queueInputs = true)
    {
        var args = new List<string>
        {
            "-hide_banner", "-loglevel", "error", "-y",
            "-use_wallclock_as_timestamps", "1",
        };
        if (queueInputs)
            args.AddRange(["-thread_queue_size", "64"]);
        args.AddRange(["-f", "rawvideo", "-pix_fmt", "yuv420p", "-s", $"{width}x{height}", "-i", "pipe:0"]);
        if (audioSource is not null)
        {
            if (queueInputs)
                args.AddRange(["-thread_queue_size", "512"]);
            args.AddRange(["-f", audioFormat, "-i", audioSource]);
        }
        args.AddRange(["-map", "0:v"]);
        if (audioSource is not null)
        {
            args.AddRange(["-map", "1:a", "-c:a", "aac", "-b:a", "160k"]);
            if (audioFilter is not null)
                args.AddRange(["-af", audioFilter]);
        }
        if (audioFormat == DirectShow && audioSource is not null)
            args.Add("-shortest"); // Windows has no SIGINT: the recording ends when the pictures end
        args.AddRange(["-c:v", "libx264", "-preset", "veryfast", "-crf", "20", "-pix_fmt", "yuv420p",
            "-fps_mode", "vfr", "-movflags", "+faststart", path]);
        return args;
    }

    public static Recorder Start(int width, int height, string? audioSource, string path, string? audioFilter = null,
        string audioFormat = "pulse")
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        var info = new ProcessStartInfo("ffmpeg") { CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardError = true };
        foreach (var arg in Arguments(width, height, audioSource, path, audioFilter, audioFormat, QueuesInputs.Value))
            info.ArgumentList.Add(arg);
        var process = Process.Start(info) ?? throw new IOException("Could not start ffmpeg.");
        return new Recorder(process, width, height, path, needsInterrupt: audioSource is not null && audioFormat != DirectShow);
    }

    public void Push(VideoFrame frame)
    {
        if ((frame.Width, frame.Height) != (_width, _height))
            frame = I420Scaler.Scale(frame, _width, _height);
        // A 1080p picture is 3 MB: pooled buffers keep long recordings from churning memory 30 times a second.
        var size = VideoFrame.SizeOf(_width, _height);
        var copy = ArrayPool<byte>.Shared.Rent(size);
        frame.Data.AsSpan(0, size).CopyTo(copy);
        if (_queue.Writer.TryWrite(copy))
        {
            Interlocked.Increment(ref _frames);
            return;
        }
        ArrayPool<byte>.Shared.Return(copy);
        Interlocked.Increment(ref _dropped);
    }

    private async Task WriteLoopAsync()
    {
        var stdin = _ffmpeg.StandardInput.BaseStream;
        try
        {
            var size = VideoFrame.SizeOf(_width, _height);
            await foreach (var frame in _queue.Reader.ReadAllAsync())
            {
                await stdin.WriteAsync(frame.AsMemory(0, size));
                ArrayPool<byte>.Shared.Return(frame);
            }
        }
        catch (IOException)
        {
            // ffmpeg exited; StopAsync reports what was saved.
        }
        finally
        {
            try { stdin.Close(); } catch (IOException) { }
        }
    }

    /// <summary>Finishes the file (ffmpeg writes the index when its input closes). Returns the file path.</summary>
    /// <exception cref="IOException">ffmpeg saved nothing; the message says why.</exception>
    public async Task<string> StopAsync()
    {
        _queue.Writer.TryComplete();
        await _writer.ConfigureAwait(false);
        // A microphone never ends, so ffmpeg would wait for sound forever and never write the file's index.
        // SIGINT is ffmpeg's "finish now": it flushes both streams and closes the MP4 properly.
        if (_needsInterrupt && !_ffmpeg.HasExited)
            Interrupt(_ffmpeg.Id);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            await _ffmpeg.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            _ffmpeg.Kill(entireProcessTree: true);
        }
        if (!File.Exists(Path) || new FileInfo(Path).Length == 0)
            throw new IOException($"The recording was not saved: {_firstError ?? "ffmpeg wrote no file"}");
        return Path;
    }

    private static void Interrupt(int pid)
    {
        try
        {
            using var kill = Process.Start(new ProcessStartInfo("kill") { ArgumentList = { "-INT", pid.ToString() } });
            kill?.WaitForExit(2000);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // No kill command: the timeout below still ends ffmpeg.
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (!_ffmpeg.HasExited)
                await StopAsync().ConfigureAwait(false);
        }
        catch (IOException)
        {
            // Nothing was saved; whoever wanted the file has called StopAsync and knows.
        }
        _ffmpeg.Dispose();
    }
}

/// <summary>Takes the next picture that passes through and saves it as a JPEG.</summary>
public sealed class PhotoTaker : IVideoSink
{
    private TaskCompletionSource<VideoFrame>? _next;

    public Task<VideoFrame> NextFrameAsync()
    {
        var next = new TaskCompletionSource<VideoFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
        Volatile.Write(ref _next, next);
        return next.Task;
    }

    public void Push(VideoFrame frame)
    {
        var next = Interlocked.Exchange(ref _next, null);
        next?.TrySetResult(new VideoFrame(frame.Width, frame.Height,
            frame.Data.AsSpan(0, VideoFrame.SizeOf(frame.Width, frame.Height)).ToArray(), frame.TimestampUs));
    }

    public static async Task SaveJpegAsync(VideoFrame frame, string path)
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        var info = new ProcessStartInfo("ffmpeg") { CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardError = true };
        foreach (var arg in new[] { "-hide_banner", "-loglevel", "error", "-y", "-f", "rawvideo", "-pix_fmt", "yuv420p",
                     "-s", $"{frame.Width}x{frame.Height}", "-i", "pipe:0", "-frames:v", "1", "-q:v", "2", path })
            info.ArgumentList.Add(arg);
        using var process = Process.Start(info) ?? throw new IOException("Could not start ffmpeg.");
        var errors = process.StandardError.ReadToEndAsync();
        await process.StandardInput.BaseStream.WriteAsync(frame.Data.AsMemory(0, VideoFrame.SizeOf(frame.Width, frame.Height)));
        process.StandardInput.Close();
        await process.WaitForExitAsync();
        if (process.ExitCode != 0 || !File.Exists(path))
            throw new IOException($"Could not save the photo: {(await errors).Trim()}");
    }
}
