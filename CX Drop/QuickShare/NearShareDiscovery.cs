// Public Windows Nearby Sharing beacons and on-link MS-CDP presence responses.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CX_Drop.Nearby;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Advertisement;
using Windows.Devices.Bluetooth.Rfcomm;
using Windows.Foundation.Metadata;
using Windows.Networking;
using Windows.Networking.Sockets;

namespace CX_Drop.QuickShare
{
    internal sealed class NearShareDiscovery : IDisposable
    {
        private static readonly Guid Service = new Guid("c7f94713-891e-496a-a0e7-983a0946126e");
        private readonly Action<QuickPeer> found;
        private readonly Action<string> notice;
        private BluetoothLEAdvertisementWatcher watcher;
        private readonly Dictionary<DatagramSocket, HostName> sockets = new Dictionary<DatagramSocket, HostName>();
        private volatile bool closed;

        internal NearShareDiscovery(Action<QuickPeer> found, Action<string> notice)
        { this.found = found; this.notice = notice; }

        // The default Internet route can be a tunnel or cellular. CDP uses
        // local Wi-Fi/Ethernet, including a LAN with no Internet access.
        internal static HostName[] LanHosts() => MdnsMulticastService.GetLanHosts(true)
            .Where(h => h.IPInformation.NetworkAdapter.IanaInterfaceType == 71 || h.IPInformation.NetworkAdapter.IanaInterfaceType == 6)
            .OrderByDescending(h => h.IPInformation.NetworkAdapter.IanaInterfaceType == 71).ToArray();

        internal static string Broadcast(string local, int prefix)
        {
            if (prefix < 1 || prefix > 30) return null;
            var bytes = IPAddress.Parse(local).GetAddressBytes();
            for (int bit = prefix; bit < 32; bit++) bytes[bit / 8] |= (byte)(128 >> (bit % 8));
            return new IPAddress(bytes).ToString();
        }

        internal static bool IsLanPeer(string local, int prefix, string remote)
        {
            if (!NearbyNetwork.IsNeighbor(local, prefix, remote)) return false;
            if (prefix >= 31) return true;
            if (remote == Broadcast(local, prefix)) return false;
            var bytes = IPAddress.Parse(remote).GetAddressBytes();
            for (int bit = prefix; bit < 32; bit++)
                if ((bytes[bit / 8] & (128 >> (bit % 8))) != 0) return true;
            return false; // subnet address
        }

        internal static QuickPeer Manual(string address)
        {
            var hosts = LanHosts();
            var host = hosts.FirstOrDefault(h => IsLanPeer(h.CanonicalName, h.IPInformation.PrefixLength ?? 0, address));
            if (host == null || hosts.Any(h => h.CanonicalName == address))
                throw new IOException("请输入同一局域网内另一台电脑的 IPv4 地址，不能使用本机、隧道或广播地址。");
            return new QuickPeer { Windows = true, Address = address, LocalAddress = host.CanonicalName, Port = 5040, Id = "tcp:" + address };
        }

        private static bool Pc(int type) => type == 9 || type == 15 || type == 16;
        private static bool SameAccountOnly(byte status) => (status & 0x0c) == 4;

        internal static QuickPeer Beacon(byte[] data)
        {
            // Microsoft public v1; exclude same-account-only advertisements.
            if (data.Length < 11 || data.Length > 27 || data[0] != 1 || !Pc(data[1]) || data[2] != 0x21 ||
                SameAccountOnly(data[3])) return null;
            // The embedded classic address is little endian. The BLE source can be randomized.
            ulong address = 0;
            for (int i = 9; i >= 4; i--) address = address * 256 + data[i];
            string name = Helpers.TransferName.Clean(Encoding.UTF8.GetString(data, 10, data.Length - 10).TrimEnd('\0', '\ufffd'));
            if (address == 0 || address == 0xffffffffffffUL || name.Length == 0) return null;
            return new QuickPeer { Windows = true, ClassicAddress = address, Id = "bt:" + address.ToString("X12"), Name = name };
        }

        internal static byte[] PresenceQuery() => new CdpWriter().Raw(new CdpFrame { Type = 1 }.Header(1)).Byte(0).ToArray();

        internal static QuickPeer Presence(byte[] data, string address)
        {
            var frame = CdpFrame.Parse(data, null);
            var r = frame.Body;
            if (frame.Type != 1 || frame.Count != 1 || r.Byte() != 1 || (r.U16() & 1) == 0 || !Pc(r.U16())) return null;
            var name = Helpers.TransferName.Clean(r.Text());
            // Windows appends a status byte (0x0a for everyone on the tested
            // PC) to the 4-byte salt and 32-byte hash in the v3 example.
            if (name.Length == 0 || (r.Left != 36 && r.Left != 37)) return null;
            if (r.Left == 37 && SameAccountOnly(data[data.Length - 1])) return null;
            return new QuickPeer { Windows = true, Address = address, Port = 5040, Id = "tcp:" + address, Name = name };
        }

        private void Seen(BluetoothLEAdvertisementWatcher sender, BluetoothLEAdvertisementReceivedEventArgs args)
        {
            try
            {
                if (closed || sender != watcher) return;
                foreach (var item in args.Advertisement.ManufacturerData)
                {
                    if (item.CompanyId != 6) continue;
                    var peer = Beacon(item.Data.ToArray());
                    if (peer != null) found(peer);
                }
            }
            catch (Exception) { /* Incomplete or expired beacon. */ }
        }

        private void Received(DatagramSocket sender, DatagramSocketMessageReceivedEventArgs args)
        {
            try
            {
                string address = args.RemoteAddress.CanonicalName;
                HostName local;
                lock (sockets) if (closed || !sockets.TryGetValue(sender, out local)) return;
                if (args.RemotePort != "5050" || !IsLanPeer(local.CanonicalName, local.IPInformation.PrefixLength ?? 0, address)) return;
                using (var reader = args.GetDataReader())
                {
                    if (reader.UnconsumedBufferLength > 2048) return;
                    var data = new byte[reader.UnconsumedBufferLength];
                    reader.ReadBytes(data);
                    var peer = Presence(data, address);
                    if (peer == null) return;
                    peer.LocalAddress = local.CanonicalName;
                    found(peer);
                }
            }
            catch (Exception) { /* Other UDP traffic and malformed discovery packets. */ }
        }

        private void Stopped(BluetoothLEAdvertisementWatcher sender, BluetoothLEAdvertisementWatcherStoppedEventArgs e)
        {
            if (!closed && sender == watcher && e.Error != BluetoothError.Success)
                notice("蓝牙不可用。请选 IP 地址条目，或手动输入电脑 IPv4 地址。");
        }

        internal async Task Start(CancellationToken token)
        {
            try
            {
                if (ApiInformation.IsApiContractPresent("Windows.Foundation.UniversalApiContract", 3))
                {
                    watcher = new BluetoothLEAdvertisementWatcher();
                    watcher.Received += Seen;
                    watcher.Stopped += Stopped;
                    watcher.Start();
                }
            }
            catch (Exception) { StopBluetooth(); }
            try
            {
                var hosts = LanHosts();
                if (hosts.Length == 0)
                {
                    notice("未找到可用的局域网，请连接与电脑相同的 Wi-Fi，或使用蓝牙。");
                    return;
                }
                await Task.WhenAll(hosts.Select(h => DiscoverLan(h, token)));
            }
            catch (Exception) { /* No network profile available. Keep manual TCP and Bluetooth available. */ }
            if (!closed && !token.IsCancellationRequested) notice("局域网自动查找不可用，可手动输入电脑 IPv4 地址。");
        }

        private async Task DiscoverLan(HostName local, CancellationToken token)
        {
            // Native Windows replies to the source port. Prefer 5050 for older
            // peers, but leave the system's own CDP listener alone if in use.
            try { await DiscoverLan(local, "5050", token); }
            catch (Exception) when (!token.IsCancellationRequested && !closed)
            {
                try { await DiscoverLan(local, "", token); }
                catch (Exception) { /* Other adapters remain independent. */ }
            }
        }

        private async Task DiscoverLan(HostName local, string port, CancellationToken token)
        {
            DatagramSocket socket;
            lock (sockets)
            {
                if (closed) return;
                socket = new DatagramSocket();
                sockets.Add(socket, local);
            }
            try
            {
                socket.MessageReceived += Received;
                await socket.BindServiceNameAsync(port, local.IPInformation.NetworkAdapter).AsTask(token);
                string subnet = Broadcast(local.CanonicalName, local.IPInformation.PrefixLength ?? 0);
                var query = PresenceQuery().AsBuffer();
                bool directed = true;
                bool previousFailed = false;
                while (!token.IsCancellationRequested && !closed)
                {
                    string destination = directed && subnet != null ? subnet : "255.255.255.255";
                    try
                    {
                        var output = await socket.GetOutputStreamAsync(new HostName(destination), "5050").AsTask(token);
                        await output.WriteAsync(query).AsTask(token);
                        previousFailed = false;
                    }
                    catch (Exception) when (subnet != null && !previousFailed && !token.IsCancellationRequested && !closed)
                    {
                        // Try the other broadcast form immediately on phone adapters.
                        previousFailed = true;
                        directed = !directed;
                        continue;
                    }
                    directed = !directed;
                    await Task.Delay(3000, token);
                }
            }
            finally
            {
                bool owned;
                lock (sockets) owned = sockets.Remove(socket);
                if (owned) CloseLan(socket);
            }
        }

        internal static bool Unreachable(Exception error)
        {
            for (var ex = error; ex != null; ex = ex.InnerException)
                if (ex.HResult == unchecked((int)0x80072743) || ex.HResult == unchecked((int)0x80072751)) return true;
            return false;
        }

        internal static async Task<StreamSocket> Connect(QuickPeer peer, CancellationToken token, Action<string> retry)
        {
            try { return await ConnectOnce(peer, token, false); }
            catch (Exception ex) when (Unreachable(ex) && !token.IsCancellationRequested)
            {
                retry(peer.ViaBluetooth ? "重新连接 Windows 蓝牙服务" : "通过系统路由重连 " + peer.Address);
                await Task.Delay(500, token);
                return await ConnectOnce(peer, token, true);
            }
        }

        private static async Task<StreamSocket> ConnectOnce(QuickPeer peer, CancellationToken token, bool retry)
        {
            token.ThrowIfCancellationRequested();
            var socket = new StreamSocket();
            try
            {
                if (peer.ViaBluetooth)
                {
                    using (var device = await BluetoothDevice.FromBluetoothAddressAsync(peer.ClassicAddress).AsTask(token))
                    {
                        if (device == null) throw new IOException("无法打开电脑的蓝牙连接，请先在系统中配对或连接同一专用网络。");
                        var result = await device.GetRfcommServicesForIdAsync(RfcommServiceId.FromUuid(Service),
                            retry ? BluetoothCacheMode.Cached : BluetoothCacheMode.Uncached).AsTask(token);
                        try
                        {
                            var service = result.Services.FirstOrDefault();
                            if (service == null) throw new IOException("电脑未开放就近共享蓝牙服务，请检查接收范围和蓝牙配对。");
                            await socket.ConnectAsync(service.ConnectionHostName, service.ConnectionServiceName,
                                SocketProtectionLevel.BluetoothEncryptionAllowNullAuthentication).AsTask(token);
                        }
                        finally { foreach (var service in result.Services) TransferCleanup.Try(service.Dispose); }
                    }
                }
                else
                {
                    var host = LanHosts().FirstOrDefault(h => h.CanonicalName == peer.LocalAddress &&
                        IsLanPeer(h.CanonicalName, h.IPInformation.PrefixLength ?? 0, peer.Address));
                    if (host == null) throw new IOException("网络已变化，请重新查找电脑。");
                    socket.Control.NoDelay = true;
                    if (retry) await socket.ConnectAsync(new HostName(peer.Address), "5040").AsTask(token);
                    else await socket.ConnectAsync(new HostName(peer.Address), "5040", SocketProtectionLevel.PlainSocket,
                        host.IPInformation.NetworkAdapter).AsTask(token);
                    if (socket.Information.LocalAddress.CanonicalName != host.CanonicalName || socket.Information.RemoteAddress.CanonicalName != peer.Address)
                        throw new IOException("实际连接与所选局域网不符，请检查 VPN 路由并重新查找。");
                }
                token.ThrowIfCancellationRequested();
                return socket;
            }
            catch { TransferCleanup.Try(socket.Dispose); throw; }
        }

        private void StopBluetooth()
        {
            var scan = Interlocked.Exchange(ref watcher, null);
            if (scan == null) return;
            TransferCleanup.Try(() => scan.Received -= Seen);
            TransferCleanup.Try(() => scan.Stopped -= Stopped);
            TransferCleanup.Try(scan.Stop);
        }

        private void CloseLan(DatagramSocket socket)
        {
            TransferCleanup.Try(() => socket.MessageReceived -= Received);
            TransferCleanup.Try(socket.Dispose);
        }

        public void Dispose()
        {
            closed = true;
            StopBluetooth();
            DatagramSocket[] active;
            lock (sockets) { active = sockets.Keys.ToArray(); sockets.Clear(); }
            foreach (var socket in active) CloseLan(socket);
        }
    }
}
