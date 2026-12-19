using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace CX_Drop.QuickShare
{
    // Four-byte, big-endian length framing is handled by the channel. A control
    // channel is never a candidate for file data, including zero-length files.
    internal interface IFrameChannel : IDisposable
    {
        bool IsBluetooth { get; }
        Task<byte[]> ReadFrameAsync(CancellationToken token);
        Task WriteFrameAsync(byte[] data, CancellationToken token);
    }

    internal sealed class QuickIdentity
    {
        internal readonly string Id = Guid.NewGuid().ToString("N").Substring(0, 4).ToUpperInvariant();
        internal readonly string Name;
        internal readonly byte[] Info;
        internal readonly string Instance;

        internal QuickIdentity(bool phone)
        {
            Name = "CX Drop " + Id;
            Info = QuickShareFrames.BuildEndpointInfo(Name, phone ? 1 : 3);
            Instance = ProtocolUtilities.Base64Url(new byte[] { 0x23, (byte)Id[0], (byte)Id[1], (byte)Id[2], (byte)Id[3], 0xfc, 0x9f, 0x5e, 0, 0 });
        }

        internal static string InstanceId(string instance)
        {
            string label = (instance ?? "").Split('.')[0].Replace('-', '+').Replace('_', '/');
            if (label.Length < 11 || label.Length > 63) return null;
            byte[] raw;
            try { raw = Convert.FromBase64String(label.PadRight((label.Length + 3) / 4 * 4, '=')); }
            catch (FormatException) { return null; }
            if (raw.Length < 8 || raw[0] != 0x23 || raw[5] != 0xfc || raw[6] != 0x9f || raw[7] != 0x5e) return null;
            return Encoding.UTF8.GetString(raw, 1, 4);
        }

        internal static string CleanName(string value)
        {
            var safe = new string((value ?? "").Where(c => !char.IsControl(c) && (c < '\u202a' || c > '\u202e') &&
                (c < '\u2066' || c > '\u2069')).Take(48).ToArray()).Trim();
            return safe.Length == 0 ? "Android" : safe;
        }
    }

    internal sealed class WifiOffer
    {
        internal int Medium, Port, Frequency;
        internal string Ssid, Password, Gateway;
        internal bool Ack;

        internal void Validate()
        {
            IPAddress ip;
            if ((Medium != 3 && Medium != 8) || string.IsNullOrWhiteSpace(Ssid) || Ssid.Any(char.IsControl) ||
                Encoding.UTF8.GetByteCount(Ssid) > 32 || Password == null || Password.Length < 8 || Password.Length > 63 ||
                Password.Any(char.IsControl) || Port < 1 || Port > 65535 || !IPAddress.TryParse(Gateway, out ip) ||
                ip.GetAddressBytes().Length != 4 || ip.ToString() != Gateway || IPAddress.IsLoopback(ip) ||
                ip.GetAddressBytes()[0] == 0 || ip.GetAddressBytes()[0] >= 224)
                throw new InvalidDataException("对方没有提供可用的 WPA 临时网络。请改用同一 Wi-Fi 或本机临时网络。");
        }
    }

    // Field numbers follow google/nearby connections/implementation/proto/offline_wire_formats.proto.
    internal static partial class QuickShareFrames
    {
        internal const int Offer = 1, LastWrite = 2, SafeToClose = 3, Introduce = 4, Failed = 5, Introduced = 6, Request = 7;

        internal static void RequireControl(byte[] frame)
        {
            int type = ReadOfflineFrameType(frame);
            if (type == NearbyKeepAlive || type == NearbyBandwidthUpgradeNegotiation || type == NearbyBandwidthUpgradeRetry || type == NearbyDisconnection) return;
            if (type == NearbyPayloadTransfer)
            {
                var chunk = ParsePayloadChunk(frame);
                if (chunk != null && chunk.PayloadType == 1 && chunk.TotalSize >= 0 && chunk.TotalSize <= 96 * 1024) return;
            }
            throw new InvalidDataException("未建立 Wi-Fi 连接。蓝牙仅用于握手，已停止传输。");
        }

        private static byte[] WifiCapabilities(bool fiveGhz)
        {
            var roles = new ProtoWriter();
            roles.WriteBool(1, false);
            roles.WriteBool(2, true);
            roles.WriteBool(3, false);
            roles.WriteBool(4, true);
            var meta = new ProtoWriter();
            meta.WriteBool(1, fiveGhz);
            meta.WriteBool(4, false);
            meta.WriteInt32(6, -1);
            meta.WriteMessage(12, roles.ToArray());
            meta.WriteBytes(13, new byte[] { 1 }); // WIFI_DIRECT_WITH_PASSWORD
            return meta.ToArray();
        }

        internal static byte[] Upgrade(int action, string endpoint = null, int medium = 3, bool fiveGhz = false)
        {
            var message = new ProtoWriter();
            message.WriteEnum(1, action);
            if (action == Request || action == Failed)
            {
                var path = new ProtoWriter();
                path.WriteEnum(1, medium);
                if (action == Request)
                {
                    var request = new ProtoWriter();
                    request.WriteBytes(1, new[] { (byte)medium });
                    request.WriteMessage(2, WifiCapabilities(fiveGhz));
                    path.WriteMessage(10, request.ToArray());
                }
                message.WriteMessage(2, path.ToArray());
            }
            else if (action == Introduce)
            {
                var intro = new ProtoWriter();
                intro.WriteString(1, endpoint);
                intro.WriteBool(2, false);
                message.WriteMessage(3, intro.ToArray());
            }
            else if (action == Introduced) message.WriteMessage(4, new byte[0]);
            else if (action == SafeToClose)
            {
                var closed = new ProtoWriter();
                closed.WriteInt32(1, -1);
                message.WriteMessage(5, closed.ToArray());
            }
            return BuildOfflineFrame(NearbyBandwidthUpgradeNegotiation, 5, message.ToArray());
        }

        internal static byte[] AdvertisePath(WifiOffer wifi)
        {
            wifi.Validate();
            var data = new ProtoWriter();
            data.WriteString(1, wifi.Ssid);
            data.WriteString(2, wifi.Password);
            data.WriteInt32(3, wifi.Port);
            data.WriteString(wifi.Medium == 3 ? 4 : 5, wifi.Gateway);
            data.WriteInt32(wifi.Medium == 3 ? 5 : 4, wifi.Frequency);
            var path = new ProtoWriter();
            path.WriteEnum(1, wifi.Medium);
            path.WriteMessage(wifi.Medium == 3 ? 2 : 6, data.ToArray());
            path.WriteBool(9, wifi.Ack);
            var frame = new ProtoWriter();
            frame.WriteEnum(1, Offer);
            frame.WriteMessage(2, path.ToArray());
            return BuildOfflineFrame(NearbyBandwidthUpgradeNegotiation, 5, frame.ToArray());
        }

        internal static string IntroductionId(byte[] frame)
        {
            var message = new ProtoReader(Sub(ReadV1(frame), 5));
            var id = Sub(new ProtoReader(Sub(message, 3)), 1);
            return id.Length == 4 ? Encoding.UTF8.GetString(id, 0, id.Length) : null;
        }

        private static byte[] Sub(ProtoReader reader, int field)
        {
            while (!reader.End)
            {
                int tag = reader.ReadTag();
                if (tag == (field << 3 | 2)) return reader.ReadBytes();
                reader.Skip(tag & 7);
            }
            return new byte[0];
        }

        internal static byte[] ServerKey(byte[] message) => Sub(new ProtoReader(message), 4);

        // A sender may ask for the next chunk index even when a proposed
        // bandwidth upgrade stayed on TCP. Only acknowledge the current session.
        internal static byte[] ResumeReply(byte[] frame, Func<long, int> nextChunk)
        {
            var request = new ProtoReader(Sub(ReadV1(frame), 11));
            int kind = 0;
            long? id = null;
            int? version = null;
            while (!request.End)
            {
                int field = request.ReadTag();
                if (field == 8) kind = (int)request.ReadVarint();
                else if (field == 16) id = unchecked((long)request.ReadVarint());
                else if (field == 32) version = (int)request.ReadVarint();
                else request.Skip(field & 7);
            }
            if (kind != 1 || !id.HasValue) return null;
            var ack = new ProtoWriter();
            ack.WriteEnum(1, 2);
            ack.WriteInt64(2, id.Value);
            ack.WriteInt32(3, nextChunk(id.Value));
            if (version.HasValue) ack.WriteInt32(4, version.Value);
            return BuildOfflineFrame(NearbyAutoResume, 11, ack.ToArray());
        }

        internal static int ReadUpgrade(byte[] data, out WifiOffer offer)
        {
            offer = null;
            if (ReadOfflineFrameType(data) != NearbyBandwidthUpgradeNegotiation) return 0;
            var msg = new ProtoReader(Sub(ReadV1(data), 5));
            byte[] path = null;
            int action = 0;
            while (!msg.End)
            {
                int tag = msg.ReadTag();
                if (tag == 8) action = (int)msg.ReadVarint();
                else if (tag == 18) path = msg.ReadBytes();
                else msg.Skip(tag & 7);
            }
            if (action != Offer) return action;
            offer = new WifiOffer();
            var info = new ProtoReader(path);
            byte[] hotspot = null, direct = null;
            while (!info.End)
            {
                int tag = info.ReadTag();
                if (tag == 8) offer.Medium = (int)info.ReadVarint();
                else if (tag == 18) hotspot = info.ReadBytes();
                else if (tag == 50) direct = info.ReadBytes();
                else if (tag == 72) offer.Ack = info.ReadVarint() != 0;
                else info.Skip(tag & 7);
            }
            if (offer.Medium != 3 && offer.Medium != 8) return action;
            var credentials = new ProtoReader(offer.Medium == 3 ? hotspot : direct);
            while (!credentials.End)
            {
                int tag = credentials.ReadTag();
                if (tag == 10) offer.Ssid = credentials.ReadString();
                else if (tag == 18) offer.Password = credentials.ReadString();
                else if (tag == 24) offer.Port = checked((int)credentials.ReadVarint());
                else if (tag == (offer.Medium == 3 ? 34 : 42)) offer.Gateway = credentials.ReadString();
                else if (tag == (offer.Medium == 3 ? 40 : 32)) offer.Frequency = (int)credentials.ReadVarint();
                else credentials.Skip(tag & 7);
            }
            if (offer.Medium == 8 && (string.IsNullOrEmpty(offer.Gateway) || offer.Gateway == "0.0.0.0")) offer.Gateway = "192.168.49.1";
            return action;
        }
    }
}
