// MS-CDP v3 proximal sessions. See QUICKSHARE.md for references.
using System;
using System.IO;
using System.Security.Cryptography;
using Org.BouncyCastle.Asn1.X509;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Crypto.Agreement;
using Org.BouncyCastle.Crypto.Operators;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.Math;
using Org.BouncyCastle.Security;
using Org.BouncyCastle.Utilities;
using Org.BouncyCastle.X509;

namespace CX_Drop.QuickShare
{
    internal sealed class CdpSecurity : IDisposable
    {
        private readonly AsymmetricCipherKeyPair exchange = AllianceTls.NewKey();
        private readonly AsymmetricCipherKeyPair signing = AllianceTls.NewKey();
        internal readonly ulong Nonce = BitConverter.ToUInt64(new SecureRandom().GenerateSeed(8), 0);
        private readonly Aes aes = Aes.Create(), iv = Aes.Create();
        private HMACSHA256 mac;
        private byte[] nonces;
        internal byte[] Certificate { get; }

        internal CdpSecurity()
        {
            var builder = new X509V3CertificateGenerator();
            var name = new X509Name("CN=Ms-Cdp");
            builder.SetIssuerDN(name);
            builder.SetSubjectDN(name);
            builder.SetSerialNumber(BigInteger.One);
            builder.SetNotBefore(DateTime.UtcNow.AddDays(-1));
            builder.SetNotAfter(DateTime.UtcNow.AddDays(1));
            builder.SetPublicKey(signing.Public);
            Certificate = builder.Generate(new Asn1SignatureFactory("SHA256WITHECDSA", signing.Private)).GetEncoded();
        }

        internal byte[] Hello(bool host, int fragmentSize)
        {
            var point = ((ECPublicKeyParameters)exchange.Public).Q.Normalize();
            return new CdpWriter().U16(1).Byte(host ? (byte)1 : (byte)0).Byte(host ? (byte)1 : (byte)0)
                .U16(32).U64(Nonce).U32((uint)fragmentSize).Bytes(point.AffineXCoord.GetEncoded()).Bytes(point.AffineYCoord.GetEncoded()).ToArray();
        }

        internal int Agree(CdpReader peer, bool host = false)
        {
            CdpReader.Require(peer.Byte() <= 1 && peer.U16() == 32);
            ulong remote = peer.U64();
            uint size = peer.U32();
            var x = peer.Bytes();
            var y = peer.Bytes();
            CdpReader.Require(x.Length == 32 && y.Length == 32 && size >= 512);
            var domain = ((ECPrivateKeyParameters)exchange.Private).Parameters;
            var point = domain.Curve.DecodePoint(new CdpWriter().Byte(4).Raw(x).Raw(y).ToArray());
            var agreement = new ECDHBasicAgreement();
            agreement.Init(exchange.Private);
            var secret = BigIntegers.AsUnsignedByteArray(32, agreement.CalculateAgreement(new ECPublicKeyParameters(point, domain)));
            var material = new CdpWriter().U64(0xd637f1aae2f0418cUL).Raw(secret).U64(0xa8f81a574e228ab7UL).ToArray();
            using (var sha = SHA512.Create())
            {
                var hash = sha.ComputeHash(material);
                aes.Key = Arrays.CopyOfRange(hash, 0, 16);
                iv.Key = Arrays.CopyOfRange(hash, 16, 32);
                mac = new HMACSHA256(Arrays.CopyOfRange(hash, 32, 64));
                Array.Clear(hash, 0, hash.Length);
            }
            Array.Clear(material, 0, material.Length);
            Array.Clear(secret, 0, secret.Length);
            iv.IV = new byte[16];
            aes.Padding = iv.Padding = PaddingMode.None;
            nonces = new CdpWriter().Raw(BitConverter.GetBytes(host ? Nonce : remote)).Raw(BitConverter.GetBytes(host ? remote : Nonce)).ToArray();
            return (int)Math.Min(size, 16384u);
        }

        private byte[] Thumbprint(byte[] certificate)
        {
            using (var sha = SHA256.Create()) return sha.ComputeHash(new CdpWriter().Raw(nonces).Raw(certificate).ToArray());
        }

        internal byte[] Authentication(byte step)
        {
            var signer = new ECDsaSigner();
            signer.Init(true, signing.Private);
            var rs = signer.GenerateSignature(Thumbprint(Certificate));
            return new CdpWriter().U16(1).Byte(step).Bytes(Certificate).U16(64)
                .Raw(BigIntegers.AsUnsignedByteArray(32, rs[0])).Raw(BigIntegers.AsUnsignedByteArray(32, rs[1])).ToArray();
        }

        internal void Verify(CdpReader body)
        {
            var cert = body.Bytes();
            var signature = body.Bytes();
            var key = new X509CertificateParser().ReadCertificate(cert)?.GetPublicKey() as ECPublicKeyParameters;
            CdpReader.Require(key != null && signature.Length == 64 && key.Parameters.Equals(((ECPublicKeyParameters)signing.Public).Parameters));
            var signer = new ECDsaSigner();
            signer.Init(false, key);
            if (!signer.VerifySignature(Thumbprint(cert), new BigInteger(1, signature, 0, 32), new BigInteger(1, signature, 32, 32)))
                throw new InvalidDataException("电脑的就近共享签名验证失败。");
        }

        private void SetIV(CdpFrame frame)
        {
            var data = new CdpWriter().U64(frame.Session).U32(frame.Sequence).U16(frame.Index).U16(frame.Count).ToArray();
            using (var cipher = iv.CreateEncryptor()) aes.IV = cipher.TransformFinalBlock(data, 0, 16);
        }

        // The authenticated length excludes the MAC; the transmitted length includes it.
        private static void Length(byte[] packet, int size)
        { packet[2] = (byte)(size >> 8); packet[3] = (byte)size; }

        internal byte[] Protect(CdpFrame frame, byte[] body, int offset, int size)
        {
            frame.Flags = 6;
            int n = (size + 19) & ~15;
            var plain = new byte[n];
            new CdpWriter().U32((uint)size).ToArray().CopyTo(plain, 0);
            Buffer.BlockCopy(body, offset, plain, 4, size);
            for (int i = size + 4; i < n; i++) plain[i] = (byte)(n - size - 4);
            SetIV(frame);
            var header = frame.Header(n);
            var packet = new byte[header.Length + n + 32];
            header.CopyTo(packet, 0);
            using (var cipher = aes.CreateEncryptor()) cipher.TransformFinalBlock(plain, 0, n).CopyTo(packet, header.Length);
            mac.ComputeHash(packet, 0, packet.Length - 32).CopyTo(packet, packet.Length - 32);
            Length(packet, packet.Length);
            return packet;
        }

        internal byte[] Unprotect(CdpFrame frame, byte[] packet, int offset)
        {
            int end = packet.Length - 32, n = end - offset;
            CdpReader.Require(n >= 16 && n % 16 == 0);
            Length(packet, end);
            var expected = mac.ComputeHash(packet, 0, end);
            if (!Arrays.ConstantTimeAreEqual(expected, Arrays.CopyOfRange(packet, end, packet.Length)))
                throw new InvalidDataException("就近共享消息校验失败。");
            SetIV(frame);
            using (var cipher = aes.CreateDecryptor())
            {
                var plain = new CdpReader(cipher.TransformFinalBlock(packet, offset, n));
                var size = plain.U32();
                CdpReader.Require(size <= plain.Left && plain.Left - size <= 16);
                return plain.Raw((int)size);
            }
        }

        public void Dispose() { aes.Dispose(); iv.Dispose(); mac?.Dispose(); }
    }
}
