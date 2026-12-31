using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Windows.Data.Json;
using Windows.Networking;
using Windows.Networking.Connectivity;
using Windows.Networking.Sockets;
using Windows.System.Profile;
using Windows.UI.Core;

namespace CX_Drop.Nearby
{
    // Only bind the selected LAN interface, independently of the browser server and NekoDrop.
    internal sealed class NearbyNetwork : IDisposable
    {
        private const string Port = "45829";
        private const string Group = "239.255.67.88";
        private readonly CoreDispatcher _dispatcher;
        private readonly HostName _address;
        private readonly int _prefix;
        private readonly StreamSocketListener _listener;
        private DatagramSocket _discovery;
        private volatile bool _closed;
        private int _announcing;
        public NearbyPeer Local { get; }
        public event Action<NearbyPeer> Found;
        public event Action<StreamSocket> Incoming;

        internal static int PrefixLength(HostName host) => host?.IPInformation?.PrefixLength ?? 24;

        public NearbyNetwork(CoreDispatcher dispatcher, string displayName)
        {
            _dispatcher = dispatcher;
            var primary = NetworkInformation.GetInternetConnectionProfile()?.NetworkAdapter?.NetworkAdapterId;
            _address = NetworkInformation.GetHostNames()
                .Where(h => h.Type == HostNameType.Ipv4 && h.IPInformation?.NetworkAdapter != null &&
                    !h.CanonicalName.StartsWith("169.254.") && !h.CanonicalName.StartsWith("127."))
                .Where(h => h.IPInformation.NetworkAdapter.IanaInterfaceType == 71 ||
                            h.IPInformation.NetworkAdapter.IanaInterfaceType == 6)
                .OrderByDescending(h => h.IPInformation.NetworkAdapter.IanaInterfaceType == 71)
                .ThenByDescending(h => h.IPInformation.NetworkAdapter.NetworkAdapterId == primary)
                .FirstOrDefault();
            if (_address == null) throw new InvalidOperationException("请连接 Wi-Fi 或有线局域网后重试。");
            _prefix = PrefixLength(_address);
            var version = AnalyticsInfo.VersionInfo;
            ulong number;
            bool desktop = version.DeviceFamily == "Windows.Desktop";
            bool relay = desktop && ulong.TryParse(version.DeviceFamilyVersion, out number) &&
                ((number >> 16) & 0xffff) >= 19041;
            Local = new NearbyPeer(_address.CanonicalName, desktop, relay, name: displayName);
            _listener = new StreamSocketListener();
        }

        internal static bool IsNeighbor(string local, int prefix, string remote)
        {
            IPAddress ip;
            if (prefix < 1 || prefix > 32 || !IPAddress.TryParse(remote, out ip) ||
                ip.ToString() != remote || remote == local) return false;
            var a = IPAddress.Parse(local).GetAddressBytes();
            var b = ip.GetAddressBytes();
            if (b.Length != 4 || b[0] == 0 || b[0] == 127 || b[0] >= 224) return false;
            for (int i = 0; i < prefix; i++)
                if (((a[i / 8] ^ b[i / 8]) & (128 >> (i % 8))) != 0) return false;
            return true;
        }

        private bool IsNeighbor(string address) => IsNeighbor(Local.Address, _prefix, address);

        public async Task<bool> StartAsync()
        {
            _listener.ConnectionReceived += ConnectionReceived;
            await _listener.BindEndpointAsync(_address, Port);
            if (_closed) return false;
            try
            {
                _discovery = new DatagramSocket();
                _discovery.MessageReceived += MessageReceived;
                await _discovery.BindServiceNameAsync(Port, _address.IPInformation.NetworkAdapter);
                if (_closed) return false;
                _discovery.JoinMulticastGroup(new HostName(Group));
                return await AnnounceAsync(true);
            }
            catch
            {
                // TCP remains available on access points that don't support multicast.
                StopDiscovery();
                return false;
            }
        }

        public async Task<bool> AnnounceAsync(bool query)
        {
            var udp = _discovery;
            if (udp == null || _closed || Interlocked.Exchange(ref _announcing, 1) != 0) return false;
            try
            {
                var output = await udp.GetOutputStreamAsync(new HostName(Group), Port);
                var bytes = Encoding.UTF8.GetBytes(Local.Describe(query).Stringify());
                await output.WriteAsync(bytes.AsBuffer());
                return true;
            }
            catch { return false; }
            finally { Interlocked.Exchange(ref _announcing, 0); }
        }

        private async void MessageReceived(DatagramSocket sender, DatagramSocketMessageReceivedEventArgs args)
        {
            try
            {
                string address = args.RemoteAddress.CanonicalName;
                if (_closed || !IsNeighbor(address)) return;
                JsonObject packet;
                using (var reader = args.GetDataReader())
                {
                    if (reader.UnconsumedBufferLength > 1024) return;
                    packet = JsonObject.Parse(reader.ReadString(reader.UnconsumedBufferLength));
                }
                var peer = NearbyPeer.Parse(packet, address);
                if (peer.Id == Local.Id) return;
                await _dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
                {
                    if (!_closed) Found?.Invoke(peer);
                });
                if (packet.GetNamedBoolean("query", false)) await AnnounceAsync(false);
            }
            catch { /* Unrelated or malformed datagrams do not affect discovery. */ }
        }

        private async void ConnectionReceived(StreamSocketListener sender, StreamSocketListenerConnectionReceivedEventArgs args)
        {
            var socket = TransferCleanup.AcceptedSocket(args);
            if (socket == null) return;
            bool handedOff = false;
            try
            {
                if (_closed || !IsNeighbor(socket.Information.RemoteAddress.CanonicalName)) return;
                await _dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
                {
                    if (_closed || Incoming == null) return;
                    Incoming(socket);
                    handedOff = true;
                });
            }
            catch { /* The view may have closed while dispatching. */ }
            finally { if (!handedOff) TransferCleanup.Try(socket.Dispose); }
        }

        public async Task ConnectAsync(StreamSocket socket, string address, CancellationToken ct)
        {
            if (!IsNeighbor(address)) throw new InvalidDataException("请输入同一子网内另一台设备的 IPv4 地址。");
            await socket.ConnectAsync(new HostName(address), Port, SocketProtectionLevel.PlainSocket,
                _address.IPInformation.NetworkAdapter).AsTask(ct);
        }

        public void Dispose()
        {
            if (_closed) return;
            _closed = true;
            TransferCleanup.Try(() => _listener.ConnectionReceived -= ConnectionReceived);
            TransferCleanup.Try(_listener.Dispose);
            StopDiscovery();
        }

        private void StopDiscovery()
        {
            if (_discovery != null)
            {
                TransferCleanup.Try(() => _discovery.MessageReceived -= MessageReceived);
                TransferCleanup.Try(_discovery.Dispose);
                _discovery = null;
            }
        }
    }
}
