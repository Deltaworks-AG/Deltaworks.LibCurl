using System.Runtime.InteropServices;
using System.Threading.Channels;

namespace Deltaworks.LibCurl.Http
{
    // One producer and one consumer. Neither native callback waits for user code or I/O.
    internal sealed class TransferStream(bool upload, Action wake) : Stream
    {
        private const int Capacity = 8;
        private const int BlockSize = 64 * 1024;
        private readonly Channel<byte[]> blocks = Channel.CreateBounded<byte[]>(Capacity);
        private ReadOnlyMemory<byte> current;
        private volatile bool closed;

        internal bool Closed => this.closed;
        internal bool CanReceive => this.blocks.Reader.Count < Capacity;
        internal bool CanSend => this.blocks.Reader.TryPeek(out _) || this.blocks.Reader.Completion.IsCompleted;

        public override bool CanRead => !upload;
        public override bool CanWrite => upload;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Flush() { }

        internal void Complete(Exception? error = null)
        {
            this.blocks.Writer.TryComplete(error);
            wake();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && !this.closed)
            {
                this.closed = true;
                this.Complete();
            }
            base.Dispose(disposing);
        }

        // Managed producer. Split even a single large ByteArrayContent.WriteAsync into bounded blocks.
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!upload) throw new NotSupportedException();
            while (!buffer.IsEmpty)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int length = Math.Min(BlockSize, buffer.Length);
                await this.blocks.Writer.WriteAsync(buffer[..length].ToArray(), cancellationToken).ConfigureAwait(false);
                buffer = buffer[length..];
                wake();
            }
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken token) =>
            this.WriteAsync(buffer.AsMemory(offset, count), token).AsTask();

        public override void Write(byte[] buffer, int offset, int count) =>
            this.WriteAsync(buffer, offset, count, default).GetAwaiter().GetResult();

        // Native upload callback. A negative count asks the pump to pause this direction.
        internal int TrySend(IntPtr destination, int capacity)
        {
            if (this.current.IsEmpty)
            {
                if (!this.blocks.Reader.TryRead(out var bytes))
                {
                    var completion = this.blocks.Reader.Completion;
                    if (!completion.IsCompleted || this.blocks.Reader.TryPeek(out _)) return -1;
                    completion.GetAwaiter().GetResult();
                    return 0;
                }
                this.current = bytes;
            }
            int length = Math.Min(capacity, this.current.Length);
            MemoryMarshal.TryGetArray(this.current, out var segment);
            Marshal.Copy(segment.Array!, segment.Offset, destination, length);
            this.current = this.current[length..];
            return length;
        }

        // Native download callback. libcurl keeps the unconsumed block until resumed.
        internal bool TryReceive(IntPtr data, int length)
        {
            if (!this.CanReceive) return false;
            var bytes = new byte[length];
            Marshal.Copy(data, bytes, 0, length);
            return this.blocks.Writer.TryWrite(bytes);
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (upload) throw new NotSupportedException();
            ObjectDisposedException.ThrowIf(this.closed, this);
            cancellationToken.ThrowIfCancellationRequested();
            if (buffer.IsEmpty) return 0;
            if (this.current.IsEmpty)
            {
                if (!await this.blocks.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false)) return 0;
                if (!this.blocks.Reader.TryRead(out var bytes)) throw new IOException("Concurrent reads are unsupported.");
                this.current = bytes;
                wake();
            }
            int length = Math.Min(this.current.Length, buffer.Length);
            this.current[..length].CopyTo(buffer);
            this.current = this.current[length..];
            return length;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken token) =>
            this.ReadAsync(buffer.AsMemory(offset, count), token).AsTask();

        public override int Read(byte[] buffer, int offset, int count) =>
            this.ReadAsync(buffer, offset, count, default).GetAwaiter().GetResult();
    }
}
