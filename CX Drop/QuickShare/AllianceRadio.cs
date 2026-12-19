using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Windows.Data.Json;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Advertisement;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Foundation.Metadata;
using Org.BouncyCastle.Crypto.Agreement;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Security;
using Org.BouncyCastle.Utilities;
using Org.BouncyCastle.X509;

namespace CX_Drop.QuickShare
{
    // CatShare BleUtils / BleSecurity. A new key pair is scoped to one discovery window.
    internal sealed class AllianceRadio : IDisposable
    {
        private static readonly Guid Marker = new Guid("00003331-0000-1000-8000-008123456789");
        private static readonly Guid Service = Uuid(0x9955), Status = Uuid(0x9954), Setup = Uuid(0x9953);
        private static Guid Uuid(int id) => new Guid(id, 0, 0x1000, 0x80, 0, 0, 0x80, 0x5f, 0x9b, 0x34, 0xfb);
        private readonly QuickIdentity local;
        private readonly Org.BouncyCastle.Crypto.AsymmetricCipherKeyPair keys = AllianceTls.NewKey();
        private readonly List<GattServiceProvider> services = new List<GattServiceProvider>();
        private BluetoothLEAdvertisementWatcher scanner;
        private GattLocalCharacteristic setup;
        private volatile bool closed;
        private int taken;
        internal Action<QuickPeer> Found;
        internal Action<WifiOffer> Incoming;
        internal Action<string> Failed;
        internal AllianceRadio(QuickIdentity local) { this.local = local; }

        internal string PublicKey => Convert.ToBase64String(SubjectPublicKeyInfoFactory.CreateSubjectPublicKeyInfo(keys.Public).GetEncoded());

        private Func<string, string> Cipher(string peer, bool encrypt)
        {
            var key = PublicKeyFactory.CreateKey(Convert.FromBase64String(peer)) as ECPublicKeyParameters;
            if (key == null || !key.Parameters.Equals(((ECPrivateKeyParameters)keys.Private).Parameters))
                throw new InvalidDataException("互传设备的公钥无效。");
            var agreement = new ECDHBasicAgreement();
            agreement.Init(keys.Private);
            var secret = BigIntegers.AsUnsignedByteArray(32, agreement.CalculateAgreement(key));
            // Each field is independently encoded by the Android v1 protocol.
            return value =>
            {
                var cipher = CipherUtilities.GetCipher("AES/CTR/NoPadding");
                cipher.Init(encrypt, new ParametersWithIV(new KeyParameter(secret), Encoding.ASCII.GetBytes("0102030405060708")));
                var bytes = cipher.DoFinal(encrypt ? Encoding.UTF8.GetBytes(value) : Convert.FromBase64String(value));
                return encrypt ? Convert.ToBase64String(bytes) : new UTF8Encoding(false, true).GetString(bytes, 0, bytes.Length);
            };
        }

        internal byte[] Encode(WifiOffer network, string mac, string key)
        {
            if (string.IsNullOrEmpty(key)) throw new InvalidDataException("对方不支持加密交换 Wi-Fi 信息。");
            var encrypt = Cipher(key, true);
            return Encoding.UTF8.GetBytes(new JsonObject
            {
                ["id"] = JsonValue.CreateStringValue(local.Id.ToLowerInvariant()),
                ["ssid"] = JsonValue.CreateStringValue(encrypt(network.Ssid)),
                ["psk"] = JsonValue.CreateStringValue(encrypt(network.Password)),
                ["mac"] = JsonValue.CreateStringValue(encrypt(mac)),
                ["port"] = JsonValue.CreateNumberValue(network.Port),
                ["key"] = JsonValue.CreateStringValue(PublicKey)
            }.Stringify());
        }

        internal WifiOffer Decode(byte[] data)
        {
            if (data.Length > 512) throw new InvalidDataException();
            var json = JsonObject.Parse(Encoding.UTF8.GetString(data, 0, data.Length));
            var decrypt = Cipher(json.GetNamedString("key"), false);
            var result = new WifiOffer { Medium = 8, Ssid = decrypt(json.GetNamedString("ssid")),
                Password = decrypt(json.GetNamedString("psk")), Port = checked((int)json.GetNamedNumber("port")), Gateway = "192.168.49.1" };
            result.Validate();
            if (!result.Ssid.StartsWith("DIRECT-", StringComparison.Ordinal)) throw new InvalidDataException();
            return result;
        }

        internal static byte[] NameData(QuickIdentity identity)
        {
            var bytes = new byte[27];
            bytes[8] = Convert.ToByte(identity.Id.Substring(0, 2), 16);
            bytes[9] = Convert.ToByte(identity.Id.Substring(2), 16);
            Encoding.UTF8.GetBytes(identity.Name).CopyTo(bytes, 10);
            bytes[26] = 1;
            return bytes;
        }

        internal static QuickPeer Parse(byte[] section, ulong address, bool marked = false)
        {
            // Active scans may deliver the FFFF scan response separately from the 3331 UUID.
            if (section.Length != 29 || (!marked && (section[0] != 255 || section[1] != 255)) || section[12] == 0) return null;
            int end = 12;
            while (end < 28 && section[end] != 0) end++;
            return new QuickPeer { BleAddress = address, Id = section[10].ToString("x2") + section[11].ToString("x2"),
                Name = QuickIdentity.CleanName(Encoding.UTF8.GetString(section, 12, end - 12)) };
        }

        internal async Task Start(bool receiving)
        {
            var adapter = await BluetoothAdapter.GetDefaultAsync();
            if (closed) return;
            if (adapter == null) throw new IOException("请开启蓝牙。");
            if (!receiving)
            {
                if (!adapter.IsCentralRoleSupported) throw new IOException("此设备不支持低功耗蓝牙扫描。");
                scanner = new BluetoothLEAdvertisementWatcher { ScanningMode = BluetoothLEScanningMode.Active };
                scanner.Received += Seen;
                scanner.Stopped += (s, e) => { if (!closed && e.Error != BluetoothError.Success) Failed("蓝牙扫描已中断。"); };
                scanner.Start();
                return;
            }
            if (!adapter.IsPeripheralRoleSupported) throw new IOException("本机蓝牙不支持外设模式，不能作为互传联盟接收端。");
            var server = await Provider(Service);
            var status = new JsonObject { ["state"] = JsonValue.CreateNumberValue(0), ["key"] = JsonValue.CreateStringValue(PublicKey),
                ["mac"] = JsonValue.CreateStringValue("02:00:00:00:00:00") };
            var read = await server.Service.CreateCharacteristicAsync(Status, new GattLocalCharacteristicParameters
            {
                CharacteristicProperties = GattCharacteristicProperties.Read, ReadProtectionLevel = GattProtectionLevel.Plain,
                StaticValue = Encoding.UTF8.GetBytes(status.Stringify()).AsBuffer()
            });
            var write = await server.Service.CreateCharacteristicAsync(Setup, new GattLocalCharacteristicParameters
            {
                CharacteristicProperties = GattCharacteristicProperties.Write | GattCharacteristicProperties.WriteWithoutResponse,
                WriteProtectionLevel = GattProtectionLevel.Plain
            });
            if (closed) return;
            if (read.Error != BluetoothError.Success || write.Error != BluetoothError.Success) throw new IOException("创建互传蓝牙特征失败。");
            setup = write.Characteristic;
            setup.WriteRequested += Written;
            server.StartAdvertising(new GattServiceProviderAdvertisingParameters { IsConnectable = true });
            // Windows owns the UUID and service-data AD types. Use GATT providers,
            // not a raw advertisement publisher (which rejects 0x07 and 0x16).
            if (ApiInformation.IsApiContractPresent("Windows.Foundation.UniversalApiContract", 8))
            {
                var marker = await Provider(Marker);
                var name = await Provider(Uuid(0xffff));
                marker.StartAdvertising(Visible());
                var parameters = Visible();
                parameters.ServiceData = NameData(local).AsBuffer();
                name.StartAdvertising(parameters);
            }
            else
            {
                // Mobile has no ServiceData property. The CatShare mobile patch
                // discovers the same GATT endpoint by its instance UUID instead.
                var mobile = await Provider(new Guid(local.Id + "0000-0000-4000-8000-435844726f70"));
                mobile.StartAdvertising(Visible());
            }
        }

        private static GattServiceProviderAdvertisingParameters Visible() =>
            new GattServiceProviderAdvertisingParameters { IsConnectable = true, IsDiscoverable = true };

        private async Task<GattServiceProvider> Provider(Guid id)
        {
            var result = await GattServiceProvider.CreateAsync(id);
            if (closed) throw new OperationCanceledException();
            if (result.Error != BluetoothError.Success) throw new IOException("无法启动互传蓝牙服务。");
            var provider = result.ServiceProvider;
            services.Add(provider);
            provider.AdvertisementStatusChanged += (s, e) =>
            {
                if (!closed && (e.Status == GattServiceProviderAdvertisementStatus.Aborted ||
                    e.Status == GattServiceProviderAdvertisementStatus.StartedWithoutAllAdvertisementData))
                    Failed("蓝牙无法发布完整的互传广播，请关闭其他蓝牙广播后重试。");
            };
            return provider;
        }

        private void Seen(BluetoothLEAdvertisementWatcher sender, BluetoothLEAdvertisementReceivedEventArgs args)
        {
            if (closed) return;
            foreach (var section in args.Advertisement.GetSectionsByType(0x16))
            {
                var peer = Parse(section.Data.ToArray(), args.BluetoothAddress, args.Advertisement.ServiceUuids.Contains(Marker));
                if (peer != null) Found(peer);
            }
        }

        private async void Written(GattLocalCharacteristic sender, GattWriteRequestedEventArgs args)
        {
            var deferral = args.GetDeferral();
            try
            {
                var request = await args.GetRequestAsync();
                if (request == null || closed) return;
                WifiOffer network;
                try
                {
                    network = Decode(request.Value.ToArray());
                    if (Interlocked.Exchange(ref taken, 1) != 0) throw new InvalidDataException();
                }
                catch
                {
                    if (request.Option == GattWriteOption.WriteWithResponse) request.RespondWithProtocolError(0x0e);
                    return;
                }
                if (request.Option == GattWriteOption.WriteWithResponse) request.Respond();
                Incoming(network);
            }
            catch { if (!closed) Failed("互传蓝牙连接中断。"); }
            finally { deferral.Complete(); }
        }

        internal async Task Invite(QuickPeer peer, WifiOffer offer, string mac, CancellationToken token)
        {
            using (var device = await BluetoothLEDevice.FromBluetoothAddressAsync(peer.BleAddress).AsTask(token))
            {
                if (device == null) throw new IOException("无法连接对方的蓝牙设备。");
                var result = await device.GetGattServicesForUuidAsync(Service, BluetoothCacheMode.Uncached).AsTask(token);
                try
                {
                    foreach (var service in result.Services)
                    {
                        var all = await service.GetCharacteristicsAsync(BluetoothCacheMode.Uncached).AsTask(token);
                        var status = all.Characteristics.FirstOrDefault(c => c.Uuid == Status);
                        var invite = all.Characteristics.FirstOrDefault(c => c.Uuid == Setup);
                        if (status == null || invite == null) continue;
                        var read = await status.ReadValueAsync(BluetoothCacheMode.Uncached).AsTask(token);
                        if (read.Status != GattCommunicationStatus.Success) throw new IOException("读取互传设备状态失败。");
                        var data = read.Value.ToArray();
                        var info = JsonObject.Parse(Encoding.UTF8.GetString(data, 0, data.Length));
                        if (info.GetNamedNumber("state", 0) != 0) throw new IOException("对方正在传输，请稍后再试。");
                        var bytes = Encode(offer, mac, info.GetNamedString("key", ""));
                        if (await invite.WriteValueAsync(bytes.AsBuffer(), GattWriteOption.WriteWithResponse).AsTask(token) != GattCommunicationStatus.Success)
                            throw new IOException("对方未能接收 Wi-Fi 直连参数。");
                        return;
                    }
                    throw new IOException("没有找到互传联盟蓝牙服务，请确认对方已开启互传。");
                }
                finally { foreach (var service in result.Services) service.Dispose(); }
            }
        }

        internal void StopScan()
        {
            if (scanner == null) return;
            scanner.Received -= Seen;
            try { scanner.Stop(); } catch { }
            scanner = null;
        }

        public void Dispose()
        {
            if (closed) return;
            closed = true;
            StopScan();
            if (setup != null) setup.WriteRequested -= Written;
            foreach (var service in services) { try { service.StopAdvertising(); } catch { } }
        }
    }
}
