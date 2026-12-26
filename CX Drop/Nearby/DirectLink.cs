using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Windows.Devices.WiFiDirect;
using Windows.Networking;
using Windows.Networking.Connectivity;
using Windows.Networking.Sockets;
using Windows.Networking.ServiceDiscovery.Dnssd;
using Windows.Security.Credentials;
using Windows.UI.Core;

namespace CX_Drop.Nearby
{
    // Autonomous group owner, with legacy clients enabled so the second device
    // can use its system Wi-Fi settings. No Internet sharing or router is needed.
    internal sealed class DirectLink : IDisposable
    {
        private readonly CoreDispatcher _dispatcher;
        private readonly CancellationTokenSource _lifetime = new CancellationTokenSource();
        private readonly DirectExchange _exchange;
        private readonly StreamSocketListener _listener = new StreamSocketListener();
        private WiFiDirectAdvertisementPublisher _publisher;
        private WiFiDirectConnectionListener _requests;
        private WiFiDirectDevice _device;
        private DnssdServiceInstance _dns;
        public event Action<string> ShortNameReady;
        // Optional owner of the Wi-Fi group. No web server runs in this mode.
        internal event Action<string, string> GuestReady;
        private bool _connecting;
        private volatile bool _closed;
        private string _local, _remote;
        private int _prefix;

        public event Action<string, string> NetworkReady;
        public event Action<string> LinkReady;
        public event Action<string> Failed;
        public event Action<StreamSocket, DirectExchange.Request, Stream, Stream> Incoming;

        public DirectLink(CoreDispatcher dispatcher, DirectExchange exchange)
        {
            _dispatcher = dispatcher;
            _exchange = exchange;
        }

        // A 247-byte ATT MTU leaves 244 bytes for the entire encrypted invitation.
        // Use a 72-bit random passphrase in 12 printable characters for this route.
        internal static string AllianceSsid() => "DIRECT-" + DirectExchange.RandomKey().Substring(0, 5);
        internal static string AlliancePassword() => Windows.Security.Cryptography.CryptographicBuffer.EncodeToBase64String(
            Windows.Security.Cryptography.CryptographicBuffer.GenerateRandom(9)).Replace('+', '-').Replace('/', '_');

        public void Advertise(bool alliance = false)
        {
            _publisher = new WiFiDirectAdvertisementPublisher();
            _requests = new WiFiDirectConnectionListener();
            _requests.ConnectionRequested += Requested;
            _publisher.StatusChanged += StatusChanged;
            var ad = _publisher.Advertisement;
            ad.IsAutonomousGroupOwnerEnabled = true;
            ad.LegacySettings.IsEnabled = true;
            ad.LegacySettings.Ssid = alliance ? AllianceSsid() : "DIRECT-" + DirectExchange.RandomKey().Substring(0, 2) + "-CXDrop";
            ad.LegacySettings.Passphrase = new PasswordCredential { Password = alliance ? AlliancePassword() : DirectExchange.RandomKey().Substring(0, 16) };
            _publisher.Start();
        }

        public async Task UseHotspotAsync()
        {
            // Explicit fallback: the other device hosts a personal hotspot. A wired,
            // Bluetooth PAN, VPN or cellular adapter is never selected as the data path.
            var ip = NetworkInformation.GetHostNames().FirstOrDefault(h => h.Type == HostNameType.Ipv4 &&
                h.IPInformation?.NetworkAdapter?.IanaInterfaceType == 71 && !h.CanonicalName.StartsWith("169.254."));
            if (ip == null) throw new InvalidOperationException("请先让本机的 Wi-Fi 连上对方的个人热点。");
            _prefix = ip.IPInformation.PrefixLength ?? 24;
            await BindAsync(ip);
        }

        private async void StatusChanged(WiFiDirectAdvertisementPublisher sender, WiFiDirectAdvertisementPublisherStatusChangedEventArgs args)
        {
            try
            {
                await _dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
                {
                    if (_closed) return;
                    if (args.Status == WiFiDirectAdvertisementPublisherStatus.Started)
                    {
                        if (_local != null) return;
                        var settings = sender.Advertisement.LegacySettings;
                        NetworkReady?.Invoke(settings.Ssid, settings.Passphrase.Password);
                    }
                    else if (args.Status == WiFiDirectAdvertisementPublisherStatus.Aborted ||
                        args.Status == WiFiDirectAdvertisementPublisherStatus.Stopped)
                        Failed?.Invoke("无法保持 Wi-Fi 直连。请打开 Wi-Fi、关闭本机移动热点，或改用对方的热点。");
                });
            }
            catch { NotifyFailure(); }
        }

        private async void Requested(WiFiDirectConnectionListener sender, WiFiDirectConnectionRequestedEventArgs e)
        {
            WiFiDirectConnectionRequest request = null;
            try
            {
                request = e.GetConnectionRequest();
                bool accepted = false;
                await _dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
                {
                    if (_closed || _connecting || _device != null) return;
                    // Joining with the WPA passphrase alone never authorizes a transfer.
                    _connecting = accepted = true;
                    ConnectGuest(request);
                });
                if (!accepted) TransferCleanup.Try(request.Dispose);
            }
            catch { TransferCleanup.Try(() => request?.Dispose()); NotifyFailure(); }
        }

        private async void ConnectGuest(WiFiDirectConnectionRequest request)
        {
            try
            {
                var device = await WiFiDirectDevice.FromIdAsync(request.DeviceInformation.Id);
                if (_closed) { device?.Dispose(); return; }
                if (device == null) throw new InvalidOperationException();
                _device = device;
                device.ConnectionStatusChanged += GuestStatus;
                // A joining phone can need a few seconds to obtain its IPv4 lease.
                for (int i = 0; i < 20 && !_closed; i++)
                {
                    var pair = device.GetConnectionEndpointPairs().FirstOrDefault(p =>
                        p.LocalHostName?.Type == HostNameType.Ipv4 && p.RemoteHostName?.Type == HostNameType.Ipv4 &&
                        p.RemoteHostName.CanonicalName != "0.0.0.0");
                    if (pair != null)
                    {
                        _remote = pair.RemoteHostName.CanonicalName;
                        await BindAsync(pair.LocalHostName);
                        return;
                    }
                    await Task.Delay(400, _lifetime.Token);
                }
                NotifyFailure();
            }
            catch { NotifyFailure(); }
            finally
            {
                _connecting = false;
                TransferCleanup.Try(() => request?.Dispose());
            }
        }

        private async Task BindAsync(HostName host)
        {
            _local = host.CanonicalName;
            if (_exchange == null)
            {
                GuestReady?.Invoke(_local, _remote);
                return;
            }
            _listener.ConnectionReceived += Connected;
            await _listener.BindEndpointAsync(host, DirectExchange.Port);
            if (_closed) return;
            LinkReady?.Invoke("http://" + _local + ":" + _listener.Information.LocalPort + _exchange.Path);
            // A LAN-capable browser can bookmark a stable .local address. This is
            // best effort on Mobile. The QR link works even without DNS-SD support.
            try
            {
                var adapter = NetworkInformation.GetHostNames().FirstOrDefault(h => h.CanonicalName == _local)?.IPInformation?.NetworkAdapter;
                if (adapter == null) return;
                _dns = new DnssdServiceInstance("CX Drop._http._tcp.local.", new HostName(DirectExchange.Host), ushort.Parse(DirectExchange.Port));
                var result = await _dns.RegisterStreamSocketListenerAsync(_listener, adapter);
                if (!_closed && result.Status == DnssdRegistrationStatus.Success && !result.HasInstanceNameChanged &&
                    _dns.HostName?.CanonicalName.TrimEnd('.') == DirectExchange.Host)
                    ShortNameReady?.Invoke("http://" + DirectExchange.DirectLinkName + "/");
            }
            catch { /* Some drivers do not register a DNS-SD host on the P2P adapter. */ }
        }

        private void GuestStatus(WiFiDirectDevice sender, object args)
        {
            if (_closed) return;
            try { if (sender.ConnectionStatus != WiFiDirectConnectionStatus.Disconnected) return; }
            catch (Exception) { /* Disposed by the driver. */ }
            NotifyFailure("对方已断开。请重新创建直连。");
        }

        private async void NotifyFailure(string message = "设备未能建立 Wi-Fi 直连，请重试或改用对方的个人热点。")
        {
            if (_closed) return;
            try { await _dispatcher.RunAsync(CoreDispatcherPriority.Normal, () => { if (!_closed) Failed?.Invoke(message); }); }
            catch { /* The view has closed. */ }
        }

        private async void Connected(StreamSocketListener sender, StreamSocketListenerConnectionReceivedEventArgs args)
        {
            var socket = TransferCleanup.AcceptedSocket(args);
            if (socket == null) return;
            bool handedOff = false;
            try
            {
                if (_closed) return;
                var address = socket.Information.RemoteAddress.CanonicalName;
                if (_remote != null ? address != _remote : !NearbyNetwork.IsNeighbor(_local, _prefix, address)) return;
                var input = socket.InputStream.AsStreamForRead(128 * 1024);
                var output = socket.OutputStream.AsStreamForWrite(128 * 1024);
                DirectExchange.Request request;
                using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token))
                using (deadline.Token.CloseOnCancel(socket))
                {
                    deadline.CancelAfter(TimeSpan.FromSeconds(15));
                    request = await _exchange.ReadAsync(input, output, address, deadline.Token).ConfigureAwait(false);
                }
                if (request == null || _closed) return;
                await _dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
                {
                    if (_closed || Incoming == null) return;
                    Incoming(socket, request, input, output);
                    handedOff = true;
                });
            }
            catch { /* Preconnect, browser cancellation and idle timeouts are normal. */ }
            finally { if (!handedOff) TransferCleanup.Try(socket.Dispose); }
        }

        public void Dispose()
        {
            if (_closed) return;
            _closed = true;
            TransferCleanup.Try(_lifetime.Cancel);
            _lifetime.Dispose();
            TransferCleanup.Try(() => _listener.ConnectionReceived -= Connected);
            TransferCleanup.Try(_listener.Dispose);
            if (_requests != null) TransferCleanup.Try(() => _requests.ConnectionRequested -= Requested);
            if (_device != null)
            {
                TransferCleanup.Try(() => _device.ConnectionStatusChanged -= GuestStatus);
                TransferCleanup.Try(_device.Dispose);
            }
            if (_publisher != null)
            {
                TransferCleanup.Try(() => _publisher.StatusChanged -= StatusChanged);
                try { _publisher.Stop(); } catch { }
            }
        }
    }
}
