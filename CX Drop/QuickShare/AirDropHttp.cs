// AirDrop HTTP/1.1 over TLS 1.2. See QUICKSHARE.md for interoperability notes.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CX_Drop.Nearby;
using Org.BouncyCastle.Crypto.Tls;
using Org.BouncyCastle.Security;
using Windows.Networking;
using Windows.Networking.Sockets;

namespace CX_Drop.QuickShare
{
    // One ephemeral client identity across /Discover and the fresh /Ask socket.
    // No Apple account trust in Everyone mode: pin the observed leaf before
    // allowing any name or file metadata onto the second connection.
    internal sealed class AirDropEndpoint
    {
        private readonly AllianceTls identity;
        internal readonly byte[] Tag;
        private byte[] leaf;
        internal AirDropEndpoint(AllianceTls identity, byte[] tag) { this.identity = identity; Tag = tag; }

        private sealed class Client : DefaultTlsClient, TlsAuthentication
        {
            private readonly AirDropEndpoint peer;
            internal Client(AirDropEndpoint peer) { this.peer = peer; }
            public override ProtocolVersion MinimumVersion => ProtocolVersion.TLSv12;
            public override ProtocolVersion ClientVersion => ProtocolVersion.TLSv12;
            public override int[] GetCipherSuites() => new[] {
                CipherSuite.TLS_ECDHE_ECDSA_WITH_AES_128_GCM_SHA256, CipherSuite.TLS_ECDHE_RSA_WITH_AES_128_GCM_SHA256,
                CipherSuite.TLS_ECDHE_ECDSA_WITH_AES_256_GCM_SHA384, CipherSuite.TLS_ECDHE_RSA_WITH_AES_256_GCM_SHA384 };
            public override TlsAuthentication GetAuthentication() => this;
            public void NotifyServerCertificate(Certificate certificate)
            {
                if (certificate == null || certificate.IsEmpty) throw new IOException("AirDrop 未提供证书。");
                var current = certificate.GetCertificateAt(0).GetEncoded();
                if (peer.leaf != null && !peer.leaf.SequenceEqual(current))
                    throw new IOException("AirDrop 设备证书已变化，请重新查找。");
                peer.leaf = current;
            }
            public TlsCredentials GetClientCredentials(CertificateRequest request) =>
                request.CertificateTypes.Contains(ClientCertificateType.ecdsa_sign) ? peer.identity.Signer(mContext) : null;
        }

        internal async Task Exchange(QuickPeer target, CancellationToken token, Action<AirDropHttp> action)
        {
            var host = MdnsMulticastService.GetLanHosts().FirstOrDefault(h => h.CanonicalName == target.LocalAddress &&
                NearbyNetwork.IsNeighbor(h.CanonicalName, h.IPInformation.PrefixLength ?? 0, target.Address));
            if (host == null) throw new IOException("网络已变化，请重新查找 Mac。");
            using (var socket = new StreamSocket())
            using (token.CloseOnCancel(socket))
            {
                socket.Control.NoDelay = true;
                await socket.ConnectAsync(new HostName(target.Address), target.Port.ToString(CultureInfo.InvariantCulture),
                    SocketProtectionLevel.PlainSocket, host.IPInformation.NetworkAdapter).AsTask(token);
                if (socket.Information.LocalAddress.CanonicalName != host.CanonicalName) throw new IOException("网络已切换。");
                action(Handshake(socket));
            }
        }

        internal AirDropHttp Handshake(StreamSocket socket)
        {
            var tls = new TlsClientProtocol(socket.InputStream.AsStreamForRead(0), socket.OutputStream.AsStreamForWrite(0), new SecureRandom());
            tls.Connect(new Client(this));
            return new AirDropHttp(tls.Stream, socket.Information.RemoteAddress.CanonicalName + ":" + socket.Information.RemotePort);
        }
    }

    internal sealed class AirDropHttp
    {
        private readonly Stream stream;
        private readonly string host;
        private const int ResponseLimit = 256 * 1024;
        internal AirDropHttp(Stream stream, string host) { this.stream = stream; this.host = host; }

        private void Header(string path, string headers)
        {
            var text = Encoding.ASCII.GetBytes("POST /" + path + " HTTP/1.1\r\nHost: " + host +
                "\r\nUser-Agent: AirDrop/1.0\r\nConnection: keep-alive\r\nAccept: */*\r\n" + headers + "\r\n\r\n");
            stream.Write(text, 0, text.Length);
        }

        internal byte[] Post(string path, Dictionary<string, object> values)
        {
            byte[] data = AirDropPlist.Encode(values);
            Header(path, "Content-Type: application/octet-stream\r\nContent-Length: " + data.Length.ToString(CultureInfo.InvariantCulture));
            stream.Write(data, 0, data.Length);
            return Response();
        }

        internal void Upload(string id, long total, Action<Stream> write)
        {
            Header("Upload", "Content-Type: application/x-dvzip\r\nTransfer-Encoding: chunked\r\nTransferID: " + id +
                "\r\nTotalBytes: " + total.ToString(CultureInfo.InvariantCulture));
            write(stream);
            Response(true);
        }

        internal byte[] Response(bool upload = false)
        {
            stream.Flush();
            int budget = 16384;
            string Line()
            {
                var line = new StringBuilder();
                while (--budget >= 0)
                {
                    int ch = stream.ReadByte();
                    if (ch < 0) throw new EndOfStreamException("AirDrop 已断开连接。");
                    if (ch == '\n') return line.ToString().TrimEnd('\r');
                    line.Append((char)ch);
                }
                throw new InvalidDataException("AirDrop 响应头过长。");
            }
            var status = Line().Split(' ');
            if (status.Length < 2 || (status[0] != "HTTP/1.1" && status[0] != "HTTP/1.0") || status[1] != "200")
                throw new IOException(status.Length >= 2 && status[1] == "403" ? "对方拒绝了 AirDrop 请求。" : "对方未确认 AirDrop 请求，请检查接收设置和系统兼容性。");
            int length = -1;
            bool chunked = false;
            for (string line; (line = Line()).Length > 0;)
            {
                int colon = line.IndexOf(':');
                if (colon < 1) throw new InvalidDataException();
                var key = line.Substring(0, colon);
                var value = line.Substring(colon + 1).Trim();
                if (key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                {
                    if (length >= 0 || !int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out length)) throw new InvalidDataException();
                }
                if (key.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase))
                {
                    if (chunked || !value.Equals("chunked", StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException();
                    chunked = true;
                }
            }
            if (chunked && length >= 0) throw new InvalidDataException();
            if (upload && !chunked && length == -1) return new byte[0]; // final response; socket closes here
            var body = new MemoryStream();
            var buffer = new byte[8192];
            do
            {
                if (chunked && !int.TryParse(Line().Split(';')[0], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out length))
                    throw new InvalidDataException();
                if (length < 0 || length > ResponseLimit - body.Length) throw new InvalidDataException("AirDrop 响应长度无效。");
                if (length == 0) { if (chunked) while (Line().Length > 0) { } break; }
                while (length > 0)
                {
                    int n = stream.Read(buffer, 0, Math.Min(length, buffer.Length));
                    if (n == 0) throw new EndOfStreamException();
                    body.Write(buffer, 0, n);
                    length -= n;
                }
                if (chunked && Line().Length != 0) throw new InvalidDataException();
            } while (chunked);
            return body.ToArray();
        }
    }
}
