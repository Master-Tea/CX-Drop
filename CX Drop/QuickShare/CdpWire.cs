// MS-CDP v3 client framing. Protocol references and attribution: QUICKSHARE.md.
using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace CX_Drop.QuickShare
{
    internal sealed class CdpWriter : MemoryStream
    {
        internal CdpWriter Byte(byte b) { WriteByte(b); return this; }
        internal CdpWriter U16(int n) => Byte((byte)(n >> 8)).Byte((byte)n);
        internal CdpWriter U32(uint n) => U16((int)(n >> 16)).U16((int)n);
        internal CdpWriter U64(ulong n) => U32((uint)(n >> 32)).U32((uint)n);
        internal CdpWriter Raw(byte[] b) { Write(b, 0, b.Length); return this; }
        internal CdpWriter Bytes(byte[] b) => U16(checked((ushort)b.Length)).Raw(b);
        internal CdpWriter Text(string s) => Bytes(Encoding.UTF8.GetBytes(s)).Byte(0);
    }

    internal sealed class CdpReader
    {
        private readonly byte[] data;
        internal int Position { get; private set; }
        internal int Left => data.Length - Position;
        internal CdpReader(byte[] bytes) { data = bytes; }
        internal static void Require(bool ok)
        {
            if (!ok) throw new InvalidDataException("Windows 就近共享消息无效或与本次会话不符。");
        }
        internal byte Byte() { Require(Left > 0); return data[Position++]; }
        internal int U16() => Byte() << 8 | Byte();
        internal uint U32() => (uint)U16() << 16 | (uint)U16();
        internal ulong U64() => (ulong)U32() << 32 | U32();
        internal byte[] Raw(int n)
        {
            Require(n >= 0 && n <= Left);
            var bytes = new byte[n];
            Buffer.BlockCopy(data, Position, bytes, 0, n);
            Position += n;
            return bytes;
        }
        internal byte[] Bytes() => Raw(U16());
        internal string Text()
        {
            var bytes = Bytes();
            Require(Byte() == 0);
            return new UTF8Encoding(false, true).GetString(bytes, 0, bytes.Length);
        }
    }

    internal sealed class CdpFrame
    {
        internal byte Type;
        internal int Flags, Index, Count = 1;
        internal uint Sequence;
        internal ulong Session, Channel, Request;
        internal ulong? Reply;
        internal byte[] Extra = new byte[0];
        internal CdpReader Body;

        internal byte[] Header(int payloadLength) => new CdpWriter().U16(0x3030).U16(checked((ushort)(42 + Extra.Length + payloadLength)))
            .Byte(3).Byte(Type).U16(Flags).U32(Sequence).U64(Request).U16(Index).U16(Count)
            .U64(Session).U64(Channel).Raw(Extra).U16(0).ToArray();

        internal static CdpFrame Parse(byte[] packet, CdpSecurity security)
        {
            var r = new CdpReader(packet);
            CdpReader.Require(r.U16() == 0x3030 && r.U16() == packet.Length && r.Byte() == 3);
            var frame = new CdpFrame { Type = r.Byte(), Flags = r.U16(), Sequence = r.U32(), Request = r.U64(),
                Index = r.U16(), Count = r.U16(), Session = r.U64(), Channel = r.U64() };
            CdpReader.Require(frame.Count > 0 && frame.Count <= 64 && frame.Index < frame.Count);
            while (true)
            {
                int type = r.Byte(), size = r.Byte();
                if (type == 0) { CdpReader.Require(size == 0); break; }
                CdpReader.Require(r.Position <= 4096);
                var value = r.Raw(size);
                if (type == 1)
                {
                    CdpReader.Require(size == 8 && frame.Reply == null);
                    frame.Reply = BitConverter.ToUInt64(value, 0);
                }
            }
            CdpReader.Require((frame.Flags & 6) == (security == null ? 0 : 6));
            frame.Body = new CdpReader(security == null ? r.Raw(r.Left) : security.Unprotect(frame, packet, r.Position));
            return frame;
        }
    }

    internal sealed class CdpWire
    {
        private readonly Stream input, output;
        private readonly CancellationToken token;
        private uint sequence;
        internal int FragmentSize = 16384;
        internal ulong Session = (BitConverter.ToUInt32(Guid.NewGuid().ToByteArray(), 0) & 0x7fffffffU) | 1U;
        internal CdpSecurity Security;

        internal CdpWire(Stream input, Stream output, CancellationToken token)
        { this.input = input; this.output = output; this.token = token; }

        internal Task Send(byte type, byte[] body, ulong channel = 0, ulong request = 0, byte[] extra = null)
            => Write(type, body, channel, request, extra, token);

        // Never append a cancellation record to a partially written message.
        private bool writing;
        internal async Task CancelTransfer(ulong channel)
        {
            if (writing) return;
            var cancel = new NearShareValues { ["ControlMessage"] = NearShareValues.Cancel };
            using (var timeout = new CancellationTokenSource(750))
                await Write(4, cancel.Encode(11), channel, 0, null, timeout.Token);
        }

        private async Task Write(byte type, byte[] body, ulong channel, ulong request, byte[] extra, CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            writing = true;
            var frame = new CdpFrame { Type = type, Channel = channel, Request = request, Session = Session,
                Sequence = type == 2 ? 0 : checked(++sequence), Count = (body.Length + FragmentSize - 1) / FragmentSize };
            if (extra != null) frame.Extra = extra;
            if (type == 4)
            {
                var vector = Convert.ToBase64String(Guid.NewGuid().ToByteArray()).Substring(0, 16) + ".0";
                frame.Extra = new CdpWriter().Byte(2).Byte(18).Raw(Encoding.ASCII.GetBytes(vector)).ToArray();
            }
            for (; frame.Index < frame.Count; frame.Index++)
            {
                cancellation.ThrowIfCancellationRequested();
                int offset = frame.Index * FragmentSize, size = Math.Min(body.Length - offset, FragmentSize);
                byte[] packet = Security == null ? new CdpWriter().Raw(frame.Header(size)).Raw(body).ToArray() :
                    Security.Protect(frame, body, offset, size);
                await output.WriteAsync(packet, 0, packet.Length, cancellation).ConfigureAwait(false);
            }
            await output.FlushAsync(cancellation).ConfigureAwait(false);
            writing = false;
        }

        private async Task Fill(byte[] bytes, int at)
        {
            while (at < bytes.Length)
            {
                int n = await input.ReadAsync(bytes, at, bytes.Length - at, token).ConfigureAwait(false);
                if (n == 0) throw new EndOfStreamException("电脑已断开就近共享连接。");
                at += n;
            }
        }

        private async Task<CdpFrame> ReadFrame()
        {
            var first = new byte[4];
            await Fill(first, 0);
            int size = first[2] * 256 + first[3];
            CdpReader.Require(first[0] == 0x30 && first[1] == 0x30 && size >= 42);
            var data = new byte[size];
            first.CopyTo(data, 0);
            await Fill(data, 4);
            var frame = CdpFrame.Parse(data, Security);
            if (Security == null)
            {
                CdpReader.Require(frame.Type == 2 && (uint)frame.Session == (Session | 0x80000000UL) && (frame.Session >> 32) != 0);
                Session = frame.Session ^ 0x80000000UL;
            }
            CdpReader.Require(frame.Session == (Session | 0x80000000UL));
            return frame;
        }

        internal async Task<CdpFrame> Receive()
        {
            var first = await ReadFrame();
            CdpReader.Require(first.Index == 0);
            if (first.Count == 1) return first;
            CdpReader.Require(Security != null && first.Type == 4);
            var body = new CdpWriter().Raw(first.Body.Raw(first.Body.Left));
            for (int i = 1; i < first.Count; i++)
            {
                var part = await ReadFrame();
                CdpReader.Require(part.Index == i && part.Count == first.Count && part.Sequence == first.Sequence &&
                    part.Channel == first.Channel && part.Type == first.Type && part.Request == first.Request &&
                    part.Reply == first.Reply && body.Length + part.Body.Left <= 262144);
                body.Raw(part.Body.Raw(part.Body.Left));
            }
            first.Body = new CdpReader(body.ToArray());
            return first;
        }
    }
}
