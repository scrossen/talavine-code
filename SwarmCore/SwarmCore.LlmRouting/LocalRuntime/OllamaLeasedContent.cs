using System.Net;

namespace SwarmCore.LlmRouting.LocalRuntime;

/// <summary>Transfers a model's dispatch lease from the header reader to the consumer of its response body.</summary>
internal sealed class OllamaLeasedContent : HttpContent
{
    private readonly HttpContent _body;
    private IDisposable? _lease;

    public OllamaLeasedContent(HttpContent body, IDisposable lease)
    {
        _body = body;
        _lease = lease;
        foreach (var header in body.Headers) Headers.TryAddWithoutValidation(header.Key, header.Value);
    }

    private void Release() => Interlocked.Exchange(ref _lease, null)?.Dispose();

    protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken ct)
    {
        try { await _body.CopyToAsync(stream, context, ct).ConfigureAwait(false); }
        catch { _body.Dispose(); throw; }
        finally { Release(); }
    }

    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
        SerializeToStreamAsync(stream, context, CancellationToken.None);

    protected override Task<Stream> CreateContentReadStreamAsync() => CreateContentReadStreamAsync(CancellationToken.None);
    protected override async Task<Stream> CreateContentReadStreamAsync(CancellationToken ct)
    {
        try { return new LeasedStream(await _body.ReadAsStreamAsync(ct).ConfigureAwait(false), Release); }
        catch { Dispose(); throw; }
    }

    protected override bool TryComputeLength(out long length)
    {
        length = _body.Headers.ContentLength ?? -1;
        return length >= 0;
    }

    protected override void Dispose(bool disposing)
    {
        try { if (disposing) _body.Dispose(); }
        finally { if (disposing) Release(); base.Dispose(disposing); }
    }

    private sealed class LeasedStream(Stream body, Action release) : Stream
    {
        public override bool CanRead => body.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer)
        {
            try
            {
                var n = body.Read(buffer);
                if (n == 0 && !buffer.IsEmpty) release();
                return n;
            }
            catch { Dispose(); throw; }
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
            ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            try
            {
                var n = await body.ReadAsync(buffer, ct).ConfigureAwait(false);
                if (n == 0 && !buffer.IsEmpty) release();
                return n;
            }
            catch { Dispose(); throw; }
        }

        protected override void Dispose(bool disposing)
        {
            try { if (disposing) body.Dispose(); }
            finally { if (disposing) release(); base.Dispose(disposing); }
        }
        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
