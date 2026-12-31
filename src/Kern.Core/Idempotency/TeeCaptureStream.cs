namespace Kern.Core.Idempotency;

/// <summary>
/// Pass-through stream that writes immediately to the underlying HTTP response stream while
/// capturing at most <c>maxBytes</c> for idempotency replay. Drops the internal buffer on overflow
/// so large responses never cause unbounded memory growth.
/// </summary>
internal sealed class TeeCaptureStream : Stream
{
#pragma warning disable CA2213 // TeeCaptureStream does not own the underlying HttpResponse.Body stream.
    private readonly Stream _inner;
#pragma warning restore CA2213
    private readonly int _maxBytes;
    private MemoryStream? _capture;
    private bool _overflowed;

    public TeeCaptureStream(Stream inner, int maxBytes)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxBytes, 1);

        _inner = inner;
        _maxBytes = maxBytes;
        _capture = new MemoryStream(Math.Min(maxBytes, 4096));
    }

    public bool Overflowed => _overflowed;

    public override bool CanRead => false;

    public override bool CanSeek => false;

    public override bool CanWrite => _inner.CanWrite;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public byte[] GetCapturedBytes() =>
        _overflowed || _capture is null || _capture.Length == 0
            ? []
            : _capture.ToArray();

    public override void Flush() => _inner.Flush();

    public override Task FlushAsync(CancellationToken cancellationToken) =>
        _inner.FlushAsync(cancellationToken);

    public override int Read(byte[] buffer, int offset, int count) =>
        throw new NotSupportedException();

    public override long Seek(long offset, SeekOrigin origin) =>
        throw new NotSupportedException();

    public override void SetLength(long value) =>
        throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count)
    {
        Capture(buffer.AsSpan(offset, count));
        _inner.Write(buffer, offset, count);
    }

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        Capture(buffer);
        _inner.Write(buffer);
    }

    public override async Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        Capture(buffer.AsSpan(offset, count));
        await _inner.WriteAsync(buffer.AsMemory(offset, count), cancellationToken);
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        Capture(buffer.Span);
        await _inner.WriteAsync(buffer, cancellationToken);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _capture?.Dispose();
            _capture = null;
        }

        base.Dispose(disposing);
    }

    private void Capture(ReadOnlySpan<byte> data)
    {
        if (_overflowed || _capture is null || data.IsEmpty)
        {
            return;
        }

        if (_capture.Length + data.Length > _maxBytes)
        {
            _overflowed = true;
            _capture.Dispose();
            _capture = null;
            return;
        }

        _capture.Write(data);
    }
}
