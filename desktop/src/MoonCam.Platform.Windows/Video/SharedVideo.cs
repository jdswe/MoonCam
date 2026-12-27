using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using MoonCam.Core.Media;

namespace MoonCam.Platform.Windows.Video;

/// <summary>
/// The shared memory where MoonCam leaves pictures for the "MoonCam" camera that apps load. Three slots: the
/// newest complete one is announced in the header, so a reader never waits for the writer or sees half a picture.
/// The layout is mirrored in desktop/native/windows-camera/mooncam_camera.cpp: change both together.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed unsafe class SharedVideo : IDisposable
{
    public const string DefaultName = @"Local\MoonCamVideo.v1";
    public const int MaxPictureBytes = 3112960;
    private const uint Magic = 0x4D41434D;
    private const uint Version = 1;
    private const int Slots = 3;
    private const int HeaderBytes = 4096;

    [StructLayout(LayoutKind.Sequential)]
    private struct Slot
    {
        public int Sequence;
        public int Width;
        public int Height;
        public int Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Header
    {
        public uint Magic;
        public uint Version;
        public int Latest;
        public int Reserved;
        public long ReaderBeat;
        public long WriterBeat;
        public Slot Slot0;
        public Slot Slot1;
        public Slot Slot2;
    }

    private readonly MemoryMappedFile _file;
    private readonly MemoryMappedViewAccessor _view;
    private readonly byte* _base;
    private Header* _header;

    public SharedVideo(string name = DefaultName)
    {
        const long size = HeaderBytes + (long)Slots * MaxPictureBytes;
        _file = MemoryMappedFile.CreateOrOpen(name, size);
        _view = _file.CreateViewAccessor(0, size);
        byte* pointer = null;
        _view.SafeMemoryMappedViewHandle.AcquirePointer(ref pointer);
        _base = pointer + _view.PointerOffset;
        _header = (Header*)_base;
        _header->Version = Version;
        if (_header->Magic != Magic)
            _header->Latest = -1;
        Volatile.Write(ref _header->Magic, Magic); // last: from here on readers accept the memory
    }

    /// <summary>Milliseconds since an app last took a picture; null when none ever did.</summary>
    public long? SinceLastRead
        => Volatile.Read(ref _header->ReaderBeat) is > 0 and var beat ? Environment.TickCount64 - beat : null;

    public void Write(VideoFrame frame)
    {
        if (frame.Data.Length > MaxPictureBytes)
            throw new ArgumentException("The picture does not fit.", nameof(frame));
        var index = (Volatile.Read(ref _header->Latest) + 1) % Slots;
        var slot = &_header->Slot0 + index;
        Interlocked.Increment(ref slot->Sequence); // odd: being written
        slot->Width = frame.Width;
        slot->Height = frame.Height;
        frame.Data.CopyTo(new Span<byte>(_base + HeaderBytes + (long)index * MaxPictureBytes, frame.Data.Length));
        Interlocked.Increment(ref slot->Sequence); // even: complete
        Volatile.Write(ref _header->WriterBeat, Environment.TickCount64);
        Interlocked.Exchange(ref _header->Latest, index);
    }

    public void Dispose()
    {
        if (_header is null)
            return;
        Volatile.Write(ref _header->WriterBeat, 0); // apps show the placeholder at once
        _header = null;
        _view.SafeMemoryMappedViewHandle.ReleasePointer();
        _view.Dispose();
        _file.Dispose();
    }
}
