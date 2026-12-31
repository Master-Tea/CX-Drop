using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Windows.Networking;
using Windows.Networking.Sockets;
using Windows.Security.Cryptography.Certificates;
using Org.BouncyCastle.Asn1.Sec;
using Org.BouncyCastle.Asn1.X509;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Operators;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Tls;
using Org.BouncyCastle.Math;
using Org.BouncyCastle.Security;
using Org.BouncyCastle.X509;
using Certificate = Org.BouncyCastle.Crypto.Tls.Certificate;

namespace CX_Drop.QuickShare
{
    // StreamSocket can initiate TLS but cannot accept TLS on a UWP listener.
    // Generate a single-use server identity for both connections of this task.
    internal sealed class AllianceTls
    {
        private readonly AsymmetricCipherKeyPair keys = NewKey();
        private readonly Certificate chain;

        internal static AsymmetricCipherKeyPair NewKey()
        {
            var generator = new ECKeyPairGenerator();
            generator.Init(new ECKeyGenerationParameters(SecObjectIdentifiers.SecP256r1, new SecureRandom()));
            return generator.GenerateKeyPair();
        }

        internal AllianceTls()
        {
            var generator = new X509V3CertificateGenerator();
            var name = new X509Name("CN=CX Drop");
            generator.SetSerialNumber(BigInteger.One);
            generator.SetIssuerDN(name);
            generator.SetSubjectDN(name);
            generator.SetNotBefore(DateTime.UtcNow.AddDays(-1));
            generator.SetNotAfter(DateTime.UtcNow.AddDays(1));
            generator.SetPublicKey(keys.Public);
            var cert = generator.Generate(new Asn1SignatureFactory("SHA256WITHECDSA", keys.Private));
            chain = new Certificate(new[] { cert.CertificateStructure });
        }

        // Also used for an ephemeral AirDrop client certificate if requested.
        internal TlsSignerCredentials Signer(TlsContext context) =>
            new DefaultTlsSignerCredentials(context, chain, keys.Private,
                new SignatureAndHashAlgorithm(HashAlgorithm.sha256, SignatureAlgorithm.ecdsa));

        private sealed class Server : DefaultTlsServer
        {
            private readonly AllianceTls identity;
            internal Server(AllianceTls identity) { this.identity = identity; }
            protected override ProtocolVersion MinimumVersion => ProtocolVersion.TLSv12;
            protected override ProtocolVersion MaximumVersion => ProtocolVersion.TLSv12;
            protected override int[] GetCipherSuites() => new[] { CipherSuite.TLS_ECDHE_ECDSA_WITH_AES_128_GCM_SHA256 };
            protected override TlsSignerCredentials GetECDsaSignerCredentials() => identity.Signer(mContext);
        }

        internal Stream Accept(StreamSocket socket)
        {
            var tls = new TlsServerProtocol(socket.InputStream.AsStreamForRead(0), socket.OutputStream.AsStreamForWrite(0), new SecureRandom());
            tls.Accept(new Server(this));
            return tls.Stream;
        }

        // Android uses a self-signed certificate. Exceptions are confined to this
        // socket on the joined interface; require the same leaf for the ZIP.
        internal static async Task<byte[]> Connect(StreamSocket socket, HostName local, WifiOffer network, byte[] pin, CancellationToken ct)
        {
            var errors = socket.Control.IgnorableServerCertificateErrors;
            errors.Add(ChainValidationResult.Untrusted);
            errors.Add(ChainValidationResult.InvalidName);
            var remote = new HostName(network.Gateway);
            if (local.IPInformation?.NetworkAdapter != null)
                await socket.ConnectAsync(remote, network.Port.ToString(), SocketProtectionLevel.Tls12, local.IPInformation.NetworkAdapter).AsTask(ct);
            else if (local.CanonicalName == "127.0.0.1" && network.Gateway == local.CanonicalName)
                await socket.ConnectAsync(remote, network.Port.ToString(), SocketProtectionLevel.Tls12).AsTask(ct);
            else throw new IOException("临时 Wi-Fi 不可用。");
            var hash = socket.Information.ServerCertificate?.GetHashValue("SHA256");
            if (socket.Information.LocalAddress.CanonicalName != local.CanonicalName || hash == null || (pin != null && !pin.SequenceEqual(hash)))
                throw new IOException("对方设备或网络已变化，传输已停止。");
            return hash;
        }
    }
}
