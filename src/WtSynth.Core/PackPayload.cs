using System.Buffers;

namespace WtSynth.Core;

// A worker owns the buffer or spill file until the ordered writer consumes it.
internal sealed class PackPayload(string directory) : Stream
{
    internal const int MemoryLimit = 2 * 1024 * 1024;
    private byte[]? _buffer;
    private int _buffered;
    private FileStream? _file;

    public override long Length => _file?.Length ?? _buffered;
    public override long Position { get => Length; set => throw new NotSupportedException(); }
    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;

    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

    public override void Write(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty) return;
        if (_file == null && data.Length <= MemoryLimit - _buffered)
        {
            int needed = _buffered + data.Length;
            if (_buffer == null || _buffer.Length < needed)
            {
                byte[] expanded = ArrayPool<byte>.Shared.Rent(Math.Max(64 * 1024, needed));
                _buffer.AsSpan(0, _buffered).CopyTo(expanded);
                ReleaseBuffer();
                _buffer = expanded;
            }
            data.CopyTo(_buffer.AsSpan(_buffered));
            _buffered = needed;
            return;
        }

        if (_file == null)
        {
            string path = Path.Combine(directory, $".wtsynth-{Guid.NewGuid():N}.tmp");
            _file = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 256 * 1024,
                FileOptions.DeleteOnClose | FileOptions.SequentialScan);
            _file.Write(_buffer.AsSpan(0, _buffered));
            ReleaseBuffer();
        }
        _file.Write(data);
    }

    internal void WriteTo(Stream destination, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (_file == null)
        {
            destination.Write(_buffer.AsSpan(0, _buffered));
            return;
        }

        _file.Position = 0;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(1024 * 1024);
        try
        {
            int read;
            while ((read = _file.Read(buffer)) > 0)
            {
                ct.ThrowIfCancellationRequested();
                destination.Write(buffer, 0, read);
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private void ReleaseBuffer()
    {
        if (_buffer == null) return;
        ArrayPool<byte>.Shared.Return(_buffer);
        _buffer = null;
    }

    protected override void Dispose(bool disposing)
    {
        if (!disposing) return;
        try { _file?.Dispose(); }
        finally { ReleaseBuffer(); }
        base.Dispose(disposing);
    }

    public override void Flush() => _file?.Flush();
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}
