// Nearby BLE v2 advertisements and Weave frames. Protocol references and
// cross-platform test vectors are listed in QUICKSHARE.md.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace CX_Drop.QuickShare
{
    internal sealed class QuickPeer
    {
        public string Name { get; internal set; }
        internal bool ViaBluetooth => BleAddress != 0 || ClassicAddress != 0;
        internal bool Alliance, Windows, Mac;
        internal AirDropEndpoint AirDrop;
        internal string LocalAddress;
        public string Glyph => Windows || Mac || AirDrop != null ? "\uE7F8" : "\uE8EA";
        public string Route => AirDrop != null ? "AirDrop（实验性） · " + Address :
            Windows ? "Windows 就近共享 · " + (ViaBluetooth ? "蓝牙尾号 " + (ClassicAddress & 0xffff).ToString("X4") : Address) :
            Mac ? "Mac · AirBridge / Quick Share · " + (string.IsNullOrEmpty(Address) ? "当前网络" : Address) :
            Alliance ? "互传联盟 · Wi-Fi 直连" : !ViaBluetooth ? "Quick Share · 当前网络" : "Quick Share · 蓝牙握手 → Wi-Fi";
        internal string Id, Address;
        internal int Port;
        internal ulong BleAddress, ClassicAddress;
        internal bool? RandomAddress;
        internal DateTime Seen = DateTime.UtcNow;
    }

    internal static class BleWire
    {
        internal static readonly Guid Service = new Guid("0000fef3-0000-1000-8000-00805f9b34fb");
        internal static Guid Slot(int index) => new Guid("00000000-0000-3000-8000-" + index.ToString("x12"));
        internal static readonly Guid Input = new Guid("00000100-0004-1000-8000-001a11000101");
        internal static readonly Guid Output = new Guid("00000100-0004-1000-8000-001a11000102");
        internal static readonly Guid Classic = new Guid("a82efa21-ae5c-3dde-9bbc-f16da7b16c5a");
        internal static readonly byte[] ServiceHash = { 0xfc, 0x9f, 0x5e };
        private static readonly byte[] Bloom = { 0x20, 0, 0, 0x10, 2, 0, 0, 3, 0, 0 };

        internal static byte[] Header()
        {
            // A fresh four-byte advertisement hash avoids stale slot cache hits.
            var raw = new byte[] { 0x41 }.Concat(Bloom).Concat(Guid.NewGuid().ToByteArray().Take(4)).ToArray();
            return new byte[] { 0xf3, 0xfe }.Concat(Encoding.UTF8.GetBytes(ProtocolUtilities.Base64Url(raw))).ToArray();
        }

        internal static int Slots(byte[] data)
        {
            if (data.Length == 20 || data.Length == 23 || data.Length == 24)
            {
                var text = Encoding.UTF8.GetString(data, 0, data.Length).Replace('-', '+').Replace('_', '/');
                try { data = Convert.FromBase64String(text.PadRight((text.Length + 3) / 4 * 4, '=')); }
                catch (FormatException) { return 0; }
            }
            if ((data.Length != 15 && data.Length != 17) || (data[0] >> 5) != 2) return 0;
            for (int i = 0; i < Bloom.Length; i++) if ((data[1 + i] & Bloom[i]) != Bloom[i]) return 0;
            return data[0] & 15;
        }

        internal static byte[] Announcement(QuickIdentity here)
        {
            var body = new List<byte> { 0x23, 0xfc, 0x9f, 0x5e };
            body.AddRange(Encoding.UTF8.GetBytes(here.Id));
            body.Add((byte)here.Info.Length);
            body.AddRange(here.Info);
            body.AddRange(new byte[8]);
            return new byte[] { 0x48, 0xfc, 0x9f, 0x5e, 0, 0, 0, (byte)body.Count }.Concat(body)
                .Concat(Guid.NewGuid().ToByteArray().Take(2)).ToArray();
        }

        internal static QuickPeer Parse(byte[] data, ulong address)
        {
            if (data == null || data.Length < 8 || data[0] < 0x48 || data[0] > 0x4b) return null;
            bool fast = (data[0] & 2) != 0;
            if (!fast && (!ServiceHash.SequenceEqual(data.Skip(1).Take(3)) || data[4] != 0 || data[5] != 0)) return null;
            int start = fast ? 2 : 8, length = fast ? data[1] : data[6] * 256 + data[7];
            int id = start + (fast ? 1 : 4);
            if (length + start > data.Length || length + start < id + 5 || (data[start] >> 5) != 1 ||
                (!fast && !ServiceHash.SequenceEqual(data.Skip(start + 1).Take(3)))) return null;
            int size = data[id + 4], end = id + 5 + size;
            if (size < 18 || end > start + length) return null;
            var endpointInfo = data.Skip(id + 5).Take(size).ToArray();
            var name = MdnsCodec.ReadEndpointName(endpointInfo);
            if (string.IsNullOrWhiteSpace(name)) return null;
            ulong mac = 0;
            if (!fast && end + 6 <= start + length)
                for (int i = end; i < end + 6; i++) mac = mac * 256 + data[i];
            return new QuickPeer { Name = QuickIdentity.CleanName(name), Id = Encoding.UTF8.GetString(data, id, 4),
                ClassicAddress = mac, BleAddress = address, Mac = MdnsCodec.EndpointDeviceType(endpointInfo) == 3 };
        }
    }

    // Bounded, ordered Weave stream over GATT. This carries negotiation only.
    internal sealed class WeaveChannel : IFrameChannel
    {
        public bool IsBluetooth => true;
        private readonly Func<byte[], CancellationToken, Task> write;
        private readonly Action release;
        private readonly SemaphoreSlim writer = new SemaphoreSlim(1, 1), ready = new SemaphoreSlim(0);
        private readonly Queue<byte[]> incoming = new Queue<byte[]>();
        private readonly List<byte> partial = new List<byte>(), stream = new List<byte>();
        private readonly CancellationTokenSource stop = new CancellationTokenSource();
        private int counter = 1, max = 20, expected = -1, queuedBytes;
        private const int Limit = 128 * 1024;
        private int disposed;

        internal WeaveChannel(Func<byte[], CancellationToken, Task> send, Action close)
        { write = send; release = close; }

        internal void Feed(byte[] packet)
        {
            if (disposed != 0) return;
            lock (incoming)
            {
                if (packet.Length == 0 || packet.Length > 509 || queuedBytes + packet.Length > Limit * 2 || incoming.Count >= 2048)
                { stop.Cancel(); return; }
                incoming.Enqueue(packet);
                queuedBytes += packet.Length;
            }
            ready.Release();
        }

        private async Task<byte[]> Pop(CancellationToken token)
        {
            using (var op = CancellationTokenSource.CreateLinkedTokenSource(token, stop.Token)) await ready.WaitAsync(op.Token);
            lock (incoming)
            {
                byte[] data = incoming.Dequeue();
                queuedBytes -= data.Length;
                return data;
            }
        }

        private static byte[] Control(int type, int number)
        {
            var detail = new ProtoWriter();
            detail.WriteBytes(1, BleWire.ServiceHash);
            detail.WriteInt32(2, number);
            var msg = new ProtoWriter();
            msg.WriteEnum(1, type);
            msg.WriteMessage(type + 1, detail.ToArray());
            return new byte[3].Concat(msg.ToArray()).ToArray();
        }

        internal async Task Open(bool receiver, int mtu, CancellationToken token)
        {
            max = Math.Max(20, Math.Min(509, mtu));
            if (receiver)
            {
                byte[] initial = await Pop(token);
                if (initial.Length < 7 || (initial[0] & 0x8f) != 0x80 || initial[1] * 256 + initial[2] > 1 || initial[3] * 256 + initial[4] < 1)
                    throw new InvalidDataException("不支持此蓝牙握手版本。");
                int requested = initial[5] * 256 + initial[6];
                if (requested >= 20) max = Math.Min(requested, max);
                await write(new byte[] { 0x81, 0, 1, (byte)(max >> 8), (byte)max }, token);
            }
            else
            {
                await write(new byte[] { 0x80, 0, 1, 0, 1, (byte)(max >> 8), (byte)max }, token);
                byte[] answer = await Pop(token);
                if (answer.Length < 5 || (answer[0] & 0x8f) != 0x81 || answer[1] != 0 || answer[2] != 1)
                    throw new InvalidDataException("对方没有确认蓝牙连接。");
                max = Math.Max(20, Math.Min(answer[3] * 256 + answer[4], max));
            }
            await Message(Control(1, 2), token);
        }

        private async Task Message(byte[] data, CancellationToken token)
        {
            await writer.WaitAsync(token);
            try
            {
                for (int i = 0; i < data.Length; i += max - 1)
                {
                    int count = Math.Min(max - 1, data.Length - i);
                    var fragment = new byte[1 + count];
                    fragment[0] = (byte)(((counter++ & 7) << 4) | (i == 0 ? 8 : 0) | (i + count == data.Length ? 4 : 0));
                    Buffer.BlockCopy(data, i, fragment, 1, count);
                    await write(fragment, token);
                }
            }
            finally { writer.Release(); }
        }

        public Task WriteFrameAsync(byte[] data, CancellationToken token)
        {
            int n = data.Length;
            if (n == 0 || n > Limit) throw new InvalidDataException("蓝牙协商消息过长。");
            return Message(new byte[] { 0xfc, 0x9f, 0x5e, 0, (byte)(n >> 16), (byte)(n >> 8), (byte)n }.Concat(data).ToArray(), token);
        }

        public async Task<byte[]> ReadFrameAsync(CancellationToken token)
        {
            while (true)
            {
                if (stream.Count >= 4)
                {
                    int n = stream[1] * 65536 + stream[2] * 256 + stream[3];
                    if (stream[0] != 0 || n < 1 || n > Limit) throw new InvalidDataException("蓝牙帧长度无效。");
                    if (stream.Count >= n + 4)
                    {
                        var result = stream.GetRange(4, n).ToArray();
                        stream.RemoveRange(0, n + 4);
                        return result;
                    }
                }
                byte[] piece = await Pop(token);
                int flags = piece[0], sequence = flags >> 4 & 7;
                if ((flags & 0x80) != 0) throw new EndOfStreamException("蓝牙握手被中断。");
                if ((expected >= 0 && expected != sequence) || piece.Length <= 1 || ((flags & 8) != 0) != (partial.Count == 0) || partial.Count + piece.Length > Limit + 8)
                    throw new InvalidDataException("蓝牙协商消息不完整，请重试。");
                expected = (sequence + 1) & 7;
                partial.AddRange(piece.Skip(1));
                if ((flags & 4) == 0) continue;
                byte[] msg = partial.ToArray();
                partial.Clear();
                if (msg.Length >= 5 && msg[0] == 0 && msg[1] == 0 && msg[2] == 0)
                {
                    if (msg[3] == 8 && msg[4] == 2) throw new EndOfStreamException("对方已断开蓝牙连接。");
                    continue;
                }
                if (msg.Length < 4 || !BleWire.ServiceHash.SequenceEqual(msg.Take(3))) throw new InvalidDataException("不匹配的蓝牙服务。");
                stream.AddRange(msg.Skip(3));
                await Message(Control(3, msg.Length - 3), token);
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            stop.Cancel();
            release();
        }
    }
}
