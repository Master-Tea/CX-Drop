// Adapted for CX Drop on 2026-12-19 from RetiredLake/LiveDrop (ce641ccca3060d188fcf342f5b3ee9b78ed82f21).
// GPL-3.0. See QUICKSHARE.md for source, attribution and changes.
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Windows.Networking;
using Windows.Networking.Sockets;
using Windows.Storage.Streams;

namespace CX_Drop.QuickShare
{
    internal sealed class SocketConnection : IFrameChannel
    {
        private readonly StreamSocket _socket;
        private readonly DataReader _reader;
        private readonly DataWriter _writer;
        private readonly SemaphoreSlim _writeLock = new SemaphoreSlim(1, 1);
        private int _aborted;
        private int _disposed;

        public bool IsBluetooth { get; private set; }

        internal SocketConnection(StreamSocket socket, bool isBluetooth = false)
        {
            IsBluetooth = isBluetooth;
            _socket = socket;
            _reader = new DataReader(socket.InputStream) { ByteOrder = ByteOrder.BigEndian, InputStreamOptions = InputStreamOptions.Partial };
            _writer = new DataWriter(socket.OutputStream) { ByteOrder = ByteOrder.BigEndian };
        }

        internal static async Task<SocketConnection> ConnectAsync(string address, int port, CancellationToken cancellationToken = default(CancellationToken))
        {
            if (ProtocolUtilities.IsLoopbackAddress(address))
                throw new InvalidOperationException("不能连接本机。");
            var socket = new StreamSocket();
            // StreamSocketControl properties must be configured before the
            // socket enters the connected state. Setting NoDelay after
            // ConnectAsync raises E_ILLEGAL_METHOD_CALL on UWP.
            socket.Control.NoDelay = true;
            try
            {
                using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                {
                    timeout.CancelAfter(TimeSpan.FromSeconds(15));
                    using (timeout.Token.Register(() => { try { socket.Dispose(); } catch { } }))
                    await socket.ConnectAsync(new HostName(address), port.ToString(), SocketProtectionLevel.PlainSocket).AsTask(timeout.Token);
                }
                return new SocketConnection(socket);
            }
            catch (Exception ex)
            {
                socket.Dispose();
                if (cancellationToken.IsCancellationRequested) throw new OperationCanceledException("已取消。", ex, cancellationToken);
                if (ex is OperationCanceledException) throw new TimeoutException("连接对方超时。", ex);
                throw;
            }
        }

        public async Task WriteFrameAsync(byte[] frame, CancellationToken cancellationToken)
        {
            if (frame == null || frame.Length > ProtocolUtilities.MaxFrameLength) throw new InvalidOperationException("单帧长度超过限制。");
            using (cancellationToken.Register(Abort))
            {
                await _writeLock.WaitAsync(cancellationToken);
                try
                {
                    _writer.WriteUInt32((uint)frame.Length);
                    _writer.WriteBytes(frame);
                    await _writer.StoreAsync().AsTask(cancellationToken);
                    await _writer.FlushAsync().AsTask(cancellationToken);
                }
                finally { _writeLock.Release(); }
            }
        }

        private byte[] request;

        // A short TCP discovery probe must not claim a receive session.
        internal async Task<bool> HasRequestAsync(CancellationToken token)
        {
            var first = await ReadSocketFrame(16384, token);
            if (QuickShareFrames.ReadOfflineFrameType(first) != QuickShareFrames.NearbyConnectionRequest) return false;
            var parsed = QuickShareFrames.ParseConnectionRequest(first);
            if (string.IsNullOrEmpty(parsed.EndpointId)) return false;
            request = first;
            return true;
        }

        public Task<byte[]> ReadFrameAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var first = Interlocked.Exchange(ref request, null);
            if (first != null) return Task.FromResult(first);
            return ReadSocketFrame(IsBluetooth ? 128 * 1024 : ProtocolUtilities.MaxFrameLength, cancellationToken);
        }

        private async Task<byte[]> ReadSocketFrame(int maximum, CancellationToken cancellationToken)
        {
            await LoadExactlyAsync(4, cancellationToken);
            var length = _reader.ReadUInt32();
            if (length == 0 || length > maximum)
                throw new InvalidDataException("Quick Share 帧长度无效。");
            await LoadExactlyAsync(length, cancellationToken);
            var data = new byte[length];
            _reader.ReadBytes(data);
            return data;
        }

        private async Task LoadExactlyAsync(uint length, CancellationToken cancellationToken)
        {
            using (cancellationToken.Register(Abort))
            {
                try
                {
                    var loaded = 0u;
                    while (loaded < length)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var count = await _reader.LoadAsync(length - loaded).AsTask(cancellationToken);
                        if (count == 0) throw new EndOfStreamException("对方已断开连接。");
                        loaded += count;
                    }
                }
                catch (Exception ex) when (cancellationToken.IsCancellationRequested)
                {
                    throw new OperationCanceledException("已取消。", ex, cancellationToken);
                }
            }
        }

        private void Abort()
        {
            if (Interlocked.Exchange(ref _aborted, 1) != 0) return;
            try { _socket.Dispose(); } catch { }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            Abort();
            try { _reader.Dispose(); } catch { }
            try { _writer.Dispose(); } catch { }
            _writeLock.Dispose();
        }
    }
}
