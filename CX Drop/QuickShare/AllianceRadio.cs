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
using CX_Drop.Nearby;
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
        private static readonly TimeSpan MergeWindow = TimeSpan.FromSeconds(3);
        private static Guid Uuid(int id) => new Guid(id, 0, 0x1000, 0x80, 0, 0, 0x80, 0x5f, 0x9b, 0x34, 0xfb);
        private readonly QuickIdentity local;
        private readonly Org.BouncyCastle.Crypto.AsymmetricCipherKeyPair keys = AllianceTls.NewKey();
        private readonly List<GattServiceProvider> services = new List<GattServiceProvider>();
        private BluetoothLEAdvertisementWatcher scanner;
        private GattLocalCharacteristic setup;
        private volatile bool closed;
        private int taken;
        private readonly object fragmentGate = new object();
        private readonly Dictionary<ulong, AdvertisementParts> fragments = new Dictionary<ulong, AdvertisementParts>();

        private sealed class AdvertisementParts
        {
            internal bool HasMarker;
            internal DateTime MarkerAt;
            internal byte[] Prefix, Suffix;
            internal DateTime PrefixAt, SuffixAt;
            internal string Name;
            internal bool? RandomAddress;
        }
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
            Encoding.UTF8.GetBytes(Helpers.TransferName.Clean(identity.Name, 16)).CopyTo(bytes, 10);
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

        // Windows can deliver the alliance UUID, the six-byte device-id prefix,
        // and the 27-byte name/id suffix in separate advertisement callbacks.
        // Keep only short-lived fragments for each BLE address and publish after
        // one coherent record has arrived.
        internal QuickPeer ObserveAdvertisement(ulong address, bool marked, IEnumerable<byte[]> sections,
            DateTime seen, bool? randomAddress = null)
        {
            lock (fragmentGate)
            {
                foreach (var key in fragments.Where(pair => (seen - pair.Value.MarkerAt).TotalSeconds > 10 &&
                    (pair.Value.MarkerAt != default(DateTime) || (seen - pair.Value.PrefixAt).TotalSeconds > 10)).Select(pair => pair.Key).ToArray())
                    fragments.Remove(key);
                if (fragments.Count >= 128 && !fragments.ContainsKey(address)) fragments.Clear();
                if (!fragments.TryGetValue(address, out var parts)) fragments[address] = parts = new AdvertisementParts();
                if (marked) { parts.HasMarker = true; parts.MarkerAt = seen; }
                if (randomAddress.HasValue) parts.RandomAddress = randomAddress;

                foreach (var section in sections ?? Enumerable.Empty<byte[]>())
                {
                    if (section == null || section.Length < 2) continue;
                    int length = section.Length - 2;
                    if (length == 6 && section[0] != 0xff && section[1] <= 0x0f &&
                        (marked || parts.HasMarker) && PrintableId(section, 2, 6))
                    {
                        parts.Prefix = section.Skip(2).Take(6).ToArray();
                        parts.PrefixAt = seen;
                    }
                    else if (length == 27 && (marked || parts.HasMarker) && PrintableId(section, 2, 10))
                    {
                        parts.Suffix = section.Skip(2).Take(10).ToArray();
                        parts.SuffixAt = seen;
                        parts.Name = Encoding.UTF8.GetString(section.Skip(12).Take(16).ToArray()).Trim('\0', ' ', '\t');
                    }
                }

                if (!parts.HasMarker || parts.Prefix == null || parts.Suffix == null || string.IsNullOrWhiteSpace(parts.Name)) return null;
                var oldest = new[] { parts.MarkerAt, parts.PrefixAt, parts.SuffixAt }.Min();
                var newest = new[] { parts.MarkerAt, parts.PrefixAt, parts.SuffixAt }.Max();
                if (oldest == default(DateTime) || newest - oldest > MergeWindow) return null;
                return new QuickPeer
                {
                    Name = QuickIdentity.CleanName(parts.Name),
                    Id = Encoding.ASCII.GetString(parts.Prefix.Concat(parts.Suffix).ToArray()),
                    BleAddress = address,
                    Alliance = true,
                    RandomAddress = parts.RandomAddress
                };
            }
        }

        private static bool PrintableId(byte[] bytes, int offset, int count)
        {
            for (int i = offset; i < offset + count; i++)
                if (bytes[i] < 0x21 || bytes[i] > 0x7e) return false;
            return true;
        }

        internal async Task Start(bool receiving)
        {
            if (closed) return;
            if (!receiving)
            {
                var adapter = await BluetoothAdapter.GetDefaultAsync();
                if (closed) return;
                if (adapter == null) throw new IOException("请开启蓝牙。");
                if (!adapter.IsCentralRoleSupported) throw new IOException("此设备不支持低功耗蓝牙扫描。");
                scanner = new BluetoothLEAdvertisementWatcher { ScanningMode = BluetoothLEScanningMode.Active };
                scanner.Received += Seen;
                scanner.Stopped += Stopped;
                scanner.Start();
                return;
            }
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
            if (SupportsServiceData)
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

        internal static bool SupportsServiceData => ApiInformation.IsPropertyPresent(
            "Windows.Devices.Bluetooth.GenericAttributeProfile.GattServiceProviderAdvertisingParameters", "ServiceData");

        private static GattServiceProviderAdvertisingParameters Visible() =>
            new GattServiceProviderAdvertisingParameters { IsConnectable = true, IsDiscoverable = true };

        private async Task<GattServiceProvider> Provider(Guid id)
        {
            var result = await GattServiceProvider.CreateAsync(id);
            if (closed) throw new OperationCanceledException();
            if (result.Error != BluetoothError.Success) throw new IOException("无法启动互传蓝牙服务。");
            var provider = result.ServiceProvider;
            services.Add(provider);
            provider.AdvertisementStatusChanged += AdvertisementChanged;
            return provider;
        }

        private void AdvertisementChanged(GattServiceProvider sender, GattServiceProviderAdvertisementStatusChangedEventArgs e)
        {
            if (!closed && (e.Status == GattServiceProviderAdvertisementStatus.Aborted ||
                e.Status == GattServiceProviderAdvertisementStatus.StartedWithoutAllAdvertisementData))
                Failed?.Invoke("蓝牙无法发布完整的互传广播，请关闭其他蓝牙广播后重试。");
        }

        private void Stopped(BluetoothLEAdvertisementWatcher sender, BluetoothLEAdvertisementWatcherStoppedEventArgs e)
        {
            if (!closed && scanner == sender && e.Error != BluetoothError.Success) Failed?.Invoke("蓝牙扫描已中断。");
        }

        private void Seen(BluetoothLEAdvertisementWatcher sender, BluetoothLEAdvertisementReceivedEventArgs args)
        {
            if (closed || scanner != sender) return;
            try
            {
                var ad = args.Advertisement;
                var sections = ad.GetSectionsByType(0x16).Select(section => section.Data.ToArray()).ToArray();
                bool marked = ad.ServiceUuids.Contains(Marker);
                bool? randomAddress = null;
                if (ApiInformation.IsPropertyPresent("Windows.Devices.Bluetooth.Advertisement.BluetoothLEAdvertisementReceivedEventArgs", "BluetoothAddressType"))
                {
                    var type = args.BluetoothAddressType;
                    if (type == BluetoothAddressType.Random || type == BluetoothAddressType.Public)
                        randomAddress = type == BluetoothAddressType.Random;
                }
                foreach (var section in sections)
                {
                    // A stock alliance suffix also uses a 27-byte service-data
                    // payload, but begins with the ten-character second half of
                    // its device ID instead of CatShare's eight reserved bytes.
                    var stockSuffix = section.Length == 29 && PrintableId(section, 2, 10);
                    var legacy = stockSuffix ? null : Parse(section, args.BluetoothAddress);
                    if (legacy != null && !closed) Found?.Invoke(legacy);
                }
                var peer = ObserveAdvertisement(args.BluetoothAddress, marked, sections, DateTime.UtcNow, randomAddress);
                if (peer != null && !closed) Found?.Invoke(peer);
            }
            catch (Exception) { /* A scan response may expire as the scanner stops. */ }
        }

        private async void Written(GattLocalCharacteristic sender, GattWriteRequestedEventArgs args)
        {
            Windows.Foundation.Deferral deferral = null;
            try
            {
                if (closed) return;
                deferral = args.GetDeferral();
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
                if (!closed) Incoming?.Invoke(network);
            }
            catch { if (!closed) Failed?.Invoke("互传蓝牙连接中断。"); }
            finally { if (deferral != null) TransferCleanup.Try(deferral.Complete); }
        }

        private static async Task<BluetoothLEDevice> Open(QuickPeer peer, CancellationToken token)
        {
            if (peer.RandomAddress.HasValue)
            {
                var type = peer.RandomAddress.Value ? BluetoothAddressType.Random : BluetoothAddressType.Public;
                try
                {
                    var device = await BluetoothLEDevice.FromBluetoothAddressAsync(peer.BleAddress, type).AsTask(token);
                    if (device != null) return device;
                }
                catch (Exception) when (!token.IsCancellationRequested)
                {
                    // Some Mobile builds expose the address-type property but do
                    // not implement the typed open overload consistently.
                }
            }
            return await BluetoothLEDevice.FromBluetoothAddressAsync(peer.BleAddress).AsTask(token);
        }

        private static async Task<string> ReadKey(GattCharacteristic status, CancellationToken token)
        {
            for (int i = 0; ; i++)
            {
                var read = await status.ReadValueAsync(BluetoothCacheMode.Uncached).AsTask(token);
                if (read.Status != GattCommunicationStatus.Success) throw new IOException($"读取互传设备状态失败（{read.Status}）。");
                var data = read.Value.ToArray();
                if (!JsonObject.TryParse(Encoding.UTF8.GetString(data, 0, data.Length), out var info))
                    throw new IOException("对方返回的互传设备状态不完整。请重新开启对方的互传功能。");
                if (info.GetNamedNumber("state", 0) == 0)
                    return info.TryGetValue("key", out var key) && key.ValueType == JsonValueType.String ? key.GetString() : null;
                if (i >= 4) throw new IOException("对方正在传输，请稍后再试。");
                await Task.Delay(500, token);
            }
        }

        internal async Task Invite(QuickPeer peer, WifiOffer offer, string mac, CancellationToken token,
            Action<string> stage = null)
        {
            using (var wait = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                wait.CancelAfter(TimeSpan.FromSeconds(20));
                try { await InviteCore(peer, offer, mac, wait.Token, stage); }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    throw new IOException("连接互传蓝牙服务超时。请让对方保持接收页面打开，再重新查找设备。");
                }
            }
        }

        private async Task InviteCore(QuickPeer peer, WifiOffer offer, string mac, CancellationToken token,
            Action<string> stage)
        {
            stage?.Invoke("连接 Android 蓝牙设备");
            using (var device = await Open(peer, token))
            {
                if (device == null) throw new IOException("无法连接对方的蓝牙设备。");
                stage?.Invoke("查找互传 GATT 服务");
                var result = await device.GetGattServicesForUuidAsync(Service, BluetoothCacheMode.Uncached).AsTask(token);
                try
                {
                    if (result.Status != GattCommunicationStatus.Success)
                        throw new IOException($"无法连接互传蓝牙服务（{result.Status}），请让对方保持接收页面打开。");
                    foreach (var service in result.Services)
                    {
                        var all = await service.GetCharacteristicsAsync(BluetoothCacheMode.Uncached).AsTask(token);
                        if (all.Status != GattCommunicationStatus.Success) continue;
                        var status = all.Characteristics.FirstOrDefault(c => c.Uuid == Status);
                        var invite = all.Characteristics.FirstOrDefault(c => c.Uuid == Setup);
                        if (status == null || invite == null) continue;
                        stage?.Invoke("读取设备加密状态");
                        var bytes = Encode(offer, mac, await ReadKey(status, token));
                        var properties = invite.CharacteristicProperties;
                        var option = (properties & GattCharacteristicProperties.Write) != 0 ? GattWriteOption.WriteWithResponse : GattWriteOption.WriteWithoutResponse;
                        if (option == GattWriteOption.WriteWithoutResponse && (properties & GattCharacteristicProperties.WriteWithoutResponse) == 0)
                            throw new IOException("对方未开放互传蓝牙写入。");
                        stage?.Invoke("发送 Wi-Fi 直连参数");
                        var written = await invite.WriteValueAsync(bytes.AsBuffer(), option).AsTask(token);
                        if (written != GattCommunicationStatus.Success)
                            throw new IOException($"对方未能接收 Wi-Fi 直连参数（{written}，{bytes.Length} 字节）。");
                        return;
                    }
                    throw new IOException("没有找到互传联盟蓝牙服务，请确认对方已开启互传。");
                }
                finally { foreach (var service in result.Services) service.Dispose(); }
            }
        }

        internal void StopScan()
        {
            var watcher = Interlocked.Exchange(ref scanner, null);
            if (watcher == null) return;
            TransferCleanup.Try(() => watcher.Received -= Seen);
            TransferCleanup.Try(() => watcher.Stopped -= Stopped);
            TransferCleanup.Try(watcher.Stop);
        }

        public void Dispose()
        {
            if (closed) return;
            closed = true;
            StopScan();
            if (setup != null) TransferCleanup.Try(() => setup.WriteRequested -= Written);
            foreach (var service in services)
            {
                TransferCleanup.Try(() => service.AdvertisementStatusChanged -= AdvertisementChanged);
                TransferCleanup.Try(service.StopAdvertising);
            }
            services.Clear();
        }
    }
}
