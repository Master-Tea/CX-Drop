using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Advertisement;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Foundation.Metadata;
using CX_Drop.Nearby;

namespace CX_Drop.QuickShare
{
    // Only instantiated with UniversalApiContract v4 present. Old phones retain
    // DNS-SD and the password-protected Wi-Fi group with no BLE dependency.
    internal sealed class QuickRadio : IDisposable
    {
        private readonly CancellationTokenSource stop = new CancellationTokenSource();
        private readonly Dictionary<ulong, DateTime> seen = new Dictionary<ulong, DateTime>();
        private readonly SemaphoreSlim inspecting = new SemaphoreSlim(2, 2);
        private readonly SemaphoreSlim receiving = new SemaphoreSlim(1, 1);
        private readonly object sync = new object();
        private BluetoothLEAdvertisementWatcher scanner;
        private BluetoothLEAdvertisementPublisher publisher;
        private GattServiceProvider provider;
        private GattLocalCharacteristic input, output;
        private WeaveChannel server;
        private string senderId;
        private volatile bool paused, closed;
        internal Action<QuickPeer> Found;
        internal Action<IFrameChannel> Incoming;
        internal Action<string> Notice;

        internal async Task Scan()
        {
            var adapter = await BluetoothAdapter.GetDefaultAsync();
            if (closed) return;
            if (adapter == null || !adapter.IsCentralRoleSupported) throw new InvalidOperationException("本机不支持低功耗蓝牙扫描。");
            scanner = new BluetoothLEAdvertisementWatcher { ScanningMode = BluetoothLEScanningMode.Active };
            scanner.Received += Advertisement;
            scanner.Stopped += Stopped;
            scanner.Start();
        }

        private void Stopped(BluetoothLEAdvertisementWatcher sender, BluetoothLEAdvertisementWatcherStoppedEventArgs args)
        {
            if (!closed && !paused && args.Error != BluetoothError.Success) Notice?.Invoke("蓝牙扫描中断，请打开蓝牙或使用临时 Wi-Fi。");
        }

        internal void Pause()
        {
            paused = true;
            try { scanner?.Stop(); } catch { }
            try { publisher?.Stop(); } catch { }
        }

        private async void Advertisement(BluetoothLEAdvertisementWatcher sender, BluetoothLEAdvertisementReceivedEventArgs args)
        {
            if (closed || paused) return;
            try
            {
                foreach (var section in args.Advertisement.GetSectionsByType(0x16))
                {
                    byte[] raw = section.Data.ToArray();
                    if (raw.Length < 3 || raw[0] != 0xf3 || raw[1] != 0xfe) continue;
                    var address = args.BluetoothAddress;
                    bool? randomAddress = null;
                    if (ApiInformation.IsPropertyPresent("Windows.Devices.Bluetooth.Advertisement.BluetoothLEAdvertisementReceivedEventArgs", "BluetoothAddressType"))
                    {
                        var type = args.BluetoothAddressType;
                        if (type == BluetoothAddressType.Random || type == BluetoothAddressType.Public)
                            randomAddress = type == BluetoothAddressType.Random;
                    }
                    var data = raw.Skip(2).ToArray();
                    var peer = ParseAdvertisement(data, address, randomAddress);
                    if (peer != null) { Found?.Invoke(peer); break; }
                    int slots = BleWire.Slots(data);
                    if (slots == 0) continue;
                    lock (seen)
                    {
                        DateTime when;
                        if (seen.TryGetValue(address, out when) && (DateTime.UtcNow - when).TotalSeconds < 9) continue;
                        if (!inspecting.Wait(0)) continue;
                        if (seen.Count >= 128) seen.Clear();
                        seen[address] = DateTime.UtcNow;
                    }
                    try
                    {
                        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop.Token))
                        {
                            timeout.CancelAfter(7000);
                            var token = timeout.Token;
                            using (var device = await Open(new QuickPeer { BleAddress = address, RandomAddress = randomAddress }, token))
                            {
                                var services = await FindServices(device, token);
                                try
                                {
                                    var slotIds = new HashSet<Guid>(Enumerable.Range(0, slots).Select(BleWire.Slot));
                                    foreach (var service in services)
                                    {
                                        var chars = await service.GetCharacteristicsAsync(BluetoothCacheMode.Uncached).AsTask(token);
                                        if (chars.Status != GattCommunicationStatus.Success) continue;
                                        foreach (var slot in chars.Characteristics.Where(c => slotIds.Contains(c.Uuid)))
                                        {
                                            var result = await slot.ReadValueAsync(BluetoothCacheMode.Uncached).AsTask(token);
                                            if (result.Status != GattCommunicationStatus.Success) continue;
                                            peer = ParseAdvertisement(result.Value.ToArray(), address, randomAddress);
                                            if (peer == null) continue;
                                            if (!closed && !paused) Found?.Invoke(peer);
                                            return;
                                        }
                                    }
                                }
                                finally { foreach (var service in services) service.Dispose(); }
                            }
                        }
                    }
                    finally { inspecting.Release(); }
                    break;
                }
            }
            catch { /* A short advertisement may disappear before GATT replies. */ }
        }

        private static async Task<IReadOnlyList<GattDeviceService>> FindServices(BluetoothLEDevice device, CancellationToken ct)
        {
            if (device != null)
            {
                var services = await device.GetGattServicesForUuidAsync(BleWire.Service, BluetoothCacheMode.Uncached).AsTask(ct);
                if (services.Status == GattCommunicationStatus.Success && services.Services.Count > 0) return services.Services;
            }
            throw new IOException("未找到对方的 Quick Share 蓝牙服务，请打开 Android 的接收页面。");
        }

        internal static QuickPeer ParseAdvertisement(byte[] data, ulong address, bool? randomAddress)
        {
            var peer = BleWire.Parse(data, address);
            if (peer != null) peer.RandomAddress = randomAddress;
            return peer;
        }

        internal static BluetoothAddressType? AddressType(bool? randomAddress) => !randomAddress.HasValue ?
            (BluetoothAddressType?)null : randomAddress.Value ? BluetoothAddressType.Random : BluetoothAddressType.Public;

        private static async Task<BluetoothLEDevice> Open(QuickPeer peer, CancellationToken token)
        {
            var type = AddressType(peer.RandomAddress);
            if (type.HasValue)
            {
                try
                {
                    var device = await BluetoothLEDevice.FromBluetoothAddressAsync(peer.BleAddress, type.Value).AsTask(token);
                    if (device != null) return device;
                }
                catch (Exception) when (!token.IsCancellationRequested)
                {
                    // Older Mobile builds may ignore the address-type overload.
                }
            }
            return await BluetoothLEDevice.FromBluetoothAddressAsync(peer.BleAddress).AsTask(token);
        }

        internal static async Task<IFrameChannel> Connect(QuickPeer peer, CancellationToken ct)
        {
            if (peer.ClassicAddress != 0)
            {
                try
                {
                    using (var wait = CancellationTokenSource.CreateLinkedTokenSource(ct))
                    {
                        wait.CancelAfter(7000);
                        return await QuickClassic.Connect(peer.ClassicAddress, wait.Token);
                    }
                }
                catch when (!ct.IsCancellationRequested) { /* Some phones only expose the GATT service. */ }
            }
            using (var wait = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                wait.CancelAfter(TimeSpan.FromSeconds(18));
                try { return await ConnectBle(peer, wait.Token); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    throw new IOException("连接 Quick Share 蓝牙服务超时。请让 Android 接收页面保持打开，再重新查找设备。");
                }
            }
        }

        private static async Task<IFrameChannel> ConnectBle(QuickPeer peer, CancellationToken ct)
        {
            var ble = await Open(peer, ct);
            GattDeviceService svc = null;
            GattCharacteristic tx = null, rx = null;
            WeaveChannel channel = null;
            void Changed(GattCharacteristic s, GattValueChangedEventArgs e) { try { channel?.Feed(e.CharacteristicValue.ToArray()); } catch { } }
            void Release()
            {
                if (rx != null) TransferCleanup.Try(() => rx.ValueChanged -= Changed);
                if (svc != null) TransferCleanup.Try(svc.Dispose);
                if (ble != null) TransferCleanup.Try(ble.Dispose);
            }
            try
            {
                // Android may split the advertisement and Weave characteristics
                // between different service instances with the same UUID.
                var services = await FindServices(ble, ct);
                try
                {
                    foreach (var service in services)
                    {
                        var chars = await service.GetCharacteristicsAsync(BluetoothCacheMode.Uncached).AsTask(ct);
                        if (chars.Status != GattCommunicationStatus.Success) continue;
                        tx = chars.Characteristics.FirstOrDefault(c => c.Uuid == BleWire.Input);
                        rx = chars.Characteristics.FirstOrDefault(c => c.Uuid == BleWire.Output);
                        if (tx != null && rx != null) { svc = service; break; }
                    }
                }
                finally { foreach (var service in services) if (service != svc) service.Dispose(); }
                if (svc == null) throw new IOException("对方不支持此蓝牙握手方式，请用临时 Wi-Fi。");
                var mode = (tx.CharacteristicProperties & GattCharacteristicProperties.Write) != 0 ? GattWriteOption.WriteWithResponse : GattWriteOption.WriteWithoutResponse;
                channel = new WeaveChannel(async (bytes, token) =>
                {
                    var status = await tx.WriteValueAsync(bytes.AsBuffer(), mode).AsTask(token);
                    if (status != GattCommunicationStatus.Success) throw new IOException("蓝牙握手写入失败。");
                }, Release);
                rx.ValueChanged += Changed;
                var config = (rx.CharacteristicProperties & GattCharacteristicProperties.Notify) != 0 ?
                    GattClientCharacteristicConfigurationDescriptorValue.Notify : GattClientCharacteristicConfigurationDescriptorValue.Indicate;
                if (await rx.WriteClientCharacteristicConfigurationDescriptorAsync(config).AsTask(ct) != GattCommunicationStatus.Success)
                    throw new IOException("对方未允许蓝牙握手。");
                await channel.Open(false, svc.Session.MaxPduSize - 3, ct);
                return channel;
            }
            catch { if (channel != null) channel.Dispose(); else Release(); throw; }
        }

        internal async Task Advertise(QuickIdentity here)
        {
            if (closed) return;
            var result = await GattServiceProvider.CreateAsync(BleWire.Service);
            if (result.Error != BluetoothError.Success) throw new IOException("未能启动 Quick Share 蓝牙服务。");
            if (closed) return;
            provider = result.ServiceProvider;
            await Add(BleWire.Slot(0), GattCharacteristicProperties.Read, BleWire.Announcement(here));
            input = await Add(BleWire.Input, GattCharacteristicProperties.Write | GattCharacteristicProperties.WriteWithoutResponse, null);
            output = await Add(BleWire.Output, GattCharacteristicProperties.Notify | GattCharacteristicProperties.Indicate, null);
            if (closed) return;
            input.WriteRequested += Written;
            provider.AdvertisementStatusChanged += ServerStatus;
            provider.StartAdvertising(new GattServiceProviderAdvertisingParameters { IsConnectable = true, IsDiscoverable = true });
            var adv = new BluetoothLEAdvertisement();
            adv.DataSections.Add(new BluetoothLEAdvertisementDataSection(0x16, BleWire.Header().AsBuffer()));
            publisher = new BluetoothLEAdvertisementPublisher(adv);
            publisher.StatusChanged += PublisherStatus;
            publisher.Start();
        }

        private void ServerStatus(GattServiceProvider sender, GattServiceProviderAdvertisementStatusChangedEventArgs e)
        {
            if (!closed && e.Status == GattServiceProviderAdvertisementStatus.Aborted) Notice?.Invoke("本机 GATT 广播不可用，请使用临时 Wi-Fi。");
        }

        private void PublisherStatus(BluetoothLEAdvertisementPublisher sender, BluetoothLEAdvertisementPublisherStatusChangedEventArgs e)
        {
            if (!closed && !paused && e.Status == BluetoothLEAdvertisementPublisherStatus.Aborted) Notice?.Invoke("本机无法广播 Quick Share 服务，请使用临时 Wi-Fi。");
        }

        private async Task<GattLocalCharacteristic> Add(Guid id, GattCharacteristicProperties flags, byte[] data)
        {
            var p = new GattLocalCharacteristicParameters { CharacteristicProperties = flags, ReadProtectionLevel = GattProtectionLevel.Plain, WriteProtectionLevel = GattProtectionLevel.Plain };
            if (data != null) p.StaticValue = data.AsBuffer();
            var result = await provider.Service.CreateCharacteristicAsync(id, p);
            if (result.Error != BluetoothError.Success) throw new IOException("无法配置蓝牙握手服务。");
            return result.Characteristic;
        }

        private async void Written(GattLocalCharacteristic sender, GattWriteRequestedEventArgs args)
        {
            Windows.Foundation.Deferral deferral = null;
            WeaveChannel fresh = null;
            int mtu = 20;
            try
            {
                if (closed) return;
                deferral = args.GetDeferral();
                await receiving.WaitAsync(stop.Token);
                try
                {
                    var request = await args.GetRequestAsync();
                    if (request == null) return;
                    string id = args.Session.DeviceId.Id;
                    byte[] bytes = request.Value.ToArray();
                    lock (sync)
                    {
                        if (closed || (senderId != null && senderId != id) || (server == null && (paused || bytes.Length < 7 || (bytes[0] & 0x8f) != 0x80)))
                        {
                            if (request.Option == GattWriteOption.WriteWithResponse) request.RespondWithProtocolError(0x0e);
                            return;
                        }
                        if (server == null)
                        {
                            senderId = id;
                            fresh = server = new WeaveChannel(Notify, () => { });
                            mtu = args.Session.MaxPduSize - 3;
                        }
                        server.Feed(bytes);
                    }
                    if (request.Option == GattWriteOption.WriteWithResponse) request.Respond();
                }
                finally { receiving.Release(); }
            }
            catch { if (fresh != null) Reset(fresh); return; }
            finally { if (deferral != null) TransferCleanup.Try(deferral.Complete); }
            if (fresh == null) return;
            try
            {
                using (var wait = CancellationTokenSource.CreateLinkedTokenSource(stop.Token))
                {
                    wait.CancelAfter(12000);
                    await fresh.Open(true, mtu, wait.Token);
                    if (closed || paused || Incoming == null) { Reset(fresh); return; }
                    Incoming(fresh);
                }
            }
            catch { Reset(fresh); }
        }

        private void Reset(WeaveChannel instance)
        {
            lock (sync) { if (server == instance) { senderId = null; server = null; } }
            instance.Dispose();
        }

        private async Task Notify(byte[] bytes, CancellationToken ct)
        {
            var client = output.SubscribedClients.FirstOrDefault(c => c.Session.DeviceId.Id == senderId);
            for (int i = 0; client == null && i < 15; i++)
            {
                await Task.Delay(100, ct);
                client = output.SubscribedClients.FirstOrDefault(c => c.Session.DeviceId.Id == senderId);
            }
            if (client == null || (await output.NotifyValueAsync(bytes.AsBuffer(), client).AsTask(ct)).Status != GattCommunicationStatus.Success)
                throw new IOException("对方已断开蓝牙。");
        }

        public void Dispose()
        {
            if (closed) return;
            closed = true;
            TransferCleanup.Try(stop.Cancel);
            Pause();
            if (scanner != null)
            {
                TransferCleanup.Try(() => scanner.Received -= Advertisement);
                TransferCleanup.Try(() => scanner.Stopped -= Stopped);
            }
            if (publisher != null) TransferCleanup.Try(() => publisher.StatusChanged -= PublisherStatus);
            if (input != null) TransferCleanup.Try(() => input.WriteRequested -= Written);
            if (provider != null)
            {
                TransferCleanup.Try(() => provider.AdvertisementStatusChanged -= ServerStatus);
                try { provider.StopAdvertising(); } catch { }
            }
            lock (sync) server?.Dispose();
        }
    }
}
