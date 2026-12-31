using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Rfcomm;
using Windows.Devices.Enumeration;
using Windows.Networking.Sockets;
using CX_Drop.Nearby;

namespace CX_Drop.QuickShare
{
    // Windows 10 1607 can query RFCOMM even when the newer GATT APIs are
    // missing. Only display explicitly visible NearbySharing endpoints.
    internal sealed class QuickClassic : IDisposable
    {
        private const string AddressKey = "System.Devices.Aep.DeviceAddress";
        private readonly DeviceWatcher watcher;
        private readonly Dictionary<string, DeviceInformation> candidates = new Dictionary<string, DeviceInformation>();
        private readonly Action<QuickPeer> report;
        private bool closed;

        internal QuickClassic(Action<QuickPeer> report)
        {
            this.report = report;
            watcher = DeviceInformation.CreateWatcher(BluetoothDevice.GetDeviceSelectorFromPairingState(false),
                new[] { AddressKey }, DeviceInformationKind.AssociationEndpoint);
            try
            {
                watcher.Added += Added;
                watcher.Updated += Updated;
                watcher.Removed += Removed;
                watcher.Start();
            }
            catch { Dispose(); throw; }
        }

        internal static QuickPeer Decode(string value, string address)
        {
            if (string.IsNullOrEmpty(value) || value.Length > 196 || address == null) return null;
            ulong mac;
            string hex = address.Replace(":", "").Replace("-", "");
            if (hex.Length != 12 || !ulong.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out mac) || mac == 0) return null;
            byte[] data;
            try { data = Convert.FromBase64String(value.Replace('-', '+').Replace('_', '/').PadRight((value.Length + 3) / 4 * 4, '=')); }
            catch (FormatException) { return null; }
            if (data.Length < 34 || data[0] != 0x23 || !BleWire.ServiceHash.SequenceEqual(data.Skip(5).Take(3)) ||
                data[15] > 131 || data.Length != 16 + data[15]) return null;
            var endpointInfo = data.Skip(16).Take(data[15]).ToArray();
            var name = MdnsCodec.ReadEndpointName(endpointInfo);
            if (string.IsNullOrWhiteSpace(name)) return null;
            return new QuickPeer { Id = Encoding.UTF8.GetString(data, 1, 4), Name = QuickIdentity.CleanName(name), ClassicAddress = mac,
                Mac = MdnsCodec.EndpointDeviceType(endpointInfo) == 3 };
        }

        private void Inspect(DeviceInformation device)
        {
            object value;
            if (!device.Properties.TryGetValue(AddressKey, out value)) return;
            var peer = Decode(device.Name, value as string);
            if (peer != null) report(peer);
        }

        private void Added(DeviceWatcher source, DeviceInformation device)
        {
            lock (candidates)
            {
                if (closed || candidates.Count >= 128) return;
                try { candidates[device.Id] = device; Inspect(device); }
                catch (Exception) { /* The device may already have disappeared. */ }
            }
        }

        private void Updated(DeviceWatcher source, DeviceInformationUpdate change)
        {
            lock (candidates)
            {
                try
                {
                    if (closed || !candidates.TryGetValue(change.Id, out var device)) return;
                    device.Update(change);
                    Inspect(device);
                }
                catch { /* Device disappeared. */ }
            }
        }

        private void Removed(DeviceWatcher source, DeviceInformationUpdate change)
        {
            lock (candidates)
            {
                try { if (!closed) candidates.Remove(change.Id); }
                catch (Exception) { /* The watcher has stopped. */ }
            }
        }

        internal static async Task<IFrameChannel> Connect(ulong address, CancellationToken token)
        {
            using (var device = await BluetoothDevice.FromBluetoothAddressAsync(address).AsTask(token))
            {
                if (device == null) throw new IOException("对方已离开蓝牙范围。");
                var result = await device.GetRfcommServicesForIdAsync(RfcommServiceId.FromUuid(BleWire.Classic), BluetoothCacheMode.Uncached).AsTask(token);
                foreach (var extra in result.Services.Skip(1)) extra.Dispose();
                using (var service = result.Services.FirstOrDefault())
                {
                    if (service == null) throw new IOException("对方没有开放快速分享握手服务。请在 Android 打开接收页面。");
                    var socket = new StreamSocket();
                    try
                    {
                        await socket.ConnectAsync(service.ConnectionHostName, service.ConnectionServiceName,
                            SocketProtectionLevel.BluetoothEncryptionAllowNullAuthentication).AsTask(token);
                        return new SocketConnection(socket, true);
                    }
                    catch { socket.Dispose(); throw; }
                }
            }
        }

        public void Dispose()
        {
            lock (candidates) { if (closed) return; closed = true; candidates.Clear(); }
            TransferCleanup.Try(() => watcher.Added -= Added);
            TransferCleanup.Try(() => watcher.Updated -= Updated);
            TransferCleanup.Try(() => watcher.Removed -= Removed);
            try { watcher.Stop(); } catch { }
        }
    }
}
