using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Windows.Devices.Enumeration;
using Windows.Devices.WiFiDirect.Services;
using Windows.Networking;
using Windows.Networking.Sockets;
using Windows.System.Profile;
using Windows.UI.Core;

namespace CX_Drop.Nearby
{
    // Windows Wi-Fi Direct Services (WFDS) performs discovery and group formation.
    // Each service session is limited to one accepted TCP stream and one batch.
    internal sealed class DirectPeer : IDisposable
    {
        private const string ServiceName = "org.cxdrop.nearby.v1";
        private const string InfoKey = "System.Devices.WiFiDirectServices.ServiceInformation";
        private const string Tag = "CX1/";
        private const string FilePort = "45831";
        private readonly CoreDispatcher _dispatcher;
        private readonly CancellationTokenSource _lifetime = new CancellationTokenSource();
        private readonly TaskCompletionSource<EndpointPair> _port = new TaskCompletionSource<EndpointPair>();
        private WiFiDirectServiceAdvertiser _advertiser;
        private WiFiDirectServiceSession _session;
        private StreamSocketListener _listener;
        private string _remote;
        private volatile bool _closed;
        private bool _opening;
        private bool _transferring;
        public NearbyPeer Local { get; }
        public event Action<string> Status;
        public event Action<string> Failed;
        public event Action<StreamSocket> Incoming;

        public DirectPeer(CoreDispatcher dispatcher, string displayName)
        {
            _dispatcher = dispatcher;
            Local = new NearbyPeer("", AnalyticsInfo.VersionInfo.DeviceFamily == "Windows.Desktop", false, name: displayName);
        }

        internal sealed class Target
        {
            public string DeviceId;
            public string Id;
            public string Label;
        }

        internal static string ParseId(byte[] data)
        {
            if (data == null || data.Length != Tag.Length + 32) return null;
            string info = Encoding.ASCII.GetString(data, 0, data.Length);
            Guid id;
            if (!info.StartsWith(Tag, StringComparison.Ordinal) || !Guid.TryParseExact(info.Substring(Tag.Length), "N", out id)) return null;
            return id.ToString("N");
        }

        public async Task<List<Target>> FindAsync()
        {
            var query = WiFiDirectService.GetSelector(ServiceName, Encoding.ASCII.GetBytes(Tag).AsBuffer());
            var devices = await DeviceInformation.FindAllAsync(query, new[] { InfoKey }).AsTask(_lifetime.Token);
            var targets = new List<Target>();
            foreach (var device in devices)
            {
                object info;
                if (!device.Properties.TryGetValue(InfoKey, out info)) continue;
                string id = ParseId(info as byte[]);
                if (id == null || targets.Any(t => t.Id == id)) continue;
                targets.Add(new Target { DeviceId = device.Id, Id = id,
                    Label = (string.IsNullOrWhiteSpace(device.Name) ? "CX Drop" : device.Name) + " · " + id.Substring(0, 4).ToUpperInvariant() });
            }
            return targets;
        }

        public void Listen()
        {
            _advertiser = new WiFiDirectServiceAdvertiser(ServiceName)
            {
                AutoAcceptSession = false,
                PreferGroupOwnerMode = true,
                ServiceInfo = Encoding.ASCII.GetBytes(Tag + Local.Id).AsBuffer()
            };
            _advertiser.PreferredConfigurationMethods.Clear();
            _advertiser.PreferredConfigurationMethods.Add(WiFiDirectServiceConfigurationMethod.Default);
            _advertiser.SessionRequested += Requested;
            _advertiser.AdvertisementStatusChanged += AdChanged;
            _advertiser.Start();
        }

        private void AdChanged(WiFiDirectServiceAdvertiser sender, object args)
        {
            if (_closed) return;
            try { if (sender.AdvertisementStatus != WiFiDirectServiceAdvertisementStatus.Aborted) return; }
            catch (Exception) { /* The adapter became unavailable. */ }
            Fail("本机无法广播直连服务。请打开 Wi-Fi 或使用浏览器直连。");
        }

        private async void Requested(WiFiDirectServiceAdvertiser sender, WiFiDirectServiceSessionRequestedEventArgs args)
        {
            WiFiDirectServiceSessionRequest request = null;
            bool handled = false;
            try
            {
                request = args.GetSessionRequest();
                await _dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
                {
                    if (_closed || _opening || _session != null) return;
                    _opening = handled = true;
                    OpenReceiver(request);
                });
            }
            catch { Fail("接收请求已失效，请重新等待接收。"); }
            finally { if (!handled) TransferCleanup.Try(() => request?.Dispose()); }
        }

        private async void OpenReceiver(WiFiDirectServiceSessionRequest request)
        {
            try
            {
                // Opening a transport does not grant permission to store files.
                // The user sees the sender, names and sizes before any payload.
                Status?.Invoke("正在建立 Wi-Fi 直连…");
                using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token))
                {
                    deadline.CancelAfter(TimeSpan.FromSeconds(45));
                    var session = await _advertiser.ConnectAsync(request.DeviceInformation).AsTask(deadline.Token);
                    if (_closed) { session?.Dispose(); return; }
                    _session = session;
                    session.SessionStatusChanged += SessionChanged;
                    var pair = session.GetConnectionEndpointPairs().First(p => p.LocalHostName != null && p.RemoteHostName != null);
                    _remote = pair.RemoteHostName.CanonicalName;
                    _listener = new StreamSocketListener();
                    _listener.ConnectionReceived += Connected;
                    await _listener.BindEndpointAsync(pair.LocalHostName, FilePort).AsTask(deadline.Token);
                    if (_closed) return;
                    await session.AddStreamSocketListenerAsync(_listener).AsTask(deadline.Token);
                    await Task.Delay(TimeSpan.FromSeconds(25), _lifetime.Token);
                    if (!_transferring) Fail("对方未开始传输，请重试。");
                }
            }
            catch { Fail("无法与发送方建立直连。请重新等待接收，或切换到浏览器直连。"); }
            finally { TransferCleanup.Try(() => request?.Dispose()); }
        }

        private async void Connected(StreamSocketListener sender, StreamSocketListenerConnectionReceivedEventArgs args)
        {
            var socket = TransferCleanup.AcceptedSocket(args);
            if (socket == null) return;
            bool handled = false;
            try
            {
                if (_closed || socket.Information.RemoteAddress.CanonicalName != _remote) return;
                await _dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
                {
                    if (_closed || _transferring || Incoming == null) return;
                    _transferring = true;
                    Incoming(socket);
                    handled = true;
                });
            }
            catch { Fail("发送方已断开。"); }
            finally { if (!handled) TransferCleanup.Try(socket.Dispose); }
        }

        public async Task<NearbyPeer> ConnectAsync(Target target, StreamSocket socket, CancellationToken ct)
        {
            var service = await WiFiDirectService.FromIdAsync(target.DeviceId).AsTask(ct);
            if (service == null) throw new InvalidDataException("对方已离开，请重新查找。");
            var session = await service.ConnectAsync().AsTask(ct);
            if (_closed || ct.IsCancellationRequested)
            {
                session?.Dispose();
                throw new OperationCanceledException();
            }
            _session = session;
            session.RemotePortAdded += RemotePort;
            session.SessionStatusChanged += SessionChanged;
            using (ct.Register(() => _port.TrySetCanceled()))
            {
                // A fast receiver can advertise its port before ConnectAsync returns.
                // In that case use the same session endpoints and the agreed service port.
                EndpointPair pair;
                if (await Task.WhenAny(_port.Task, Task.Delay(5000, ct)) == _port.Task)
                    pair = await _port.Task;
                else
                {
                    ct.ThrowIfCancellationRequested();
                    var addresses = session.GetConnectionEndpointPairs().First(p => p.RemoteHostName != null && p.LocalHostName != null);
                    pair = new EndpointPair(addresses.LocalHostName, "", addresses.RemoteHostName, FilePort);
                }
                await socket.ConnectAsync(pair).AsTask(ct);
                _transferring = true;
                return new NearbyPeer(pair.RemoteHostName.CanonicalName, false, false, target.Id);
            }
        }

        private void RemotePort(WiFiDirectServiceSession sender, WiFiDirectServiceRemotePortAddedEventArgs args)
        {
            try
            {
                if (_closed || args.Protocol != WiFiDirectServiceIPProtocol.Tcp) return;
                var pair = args.EndpointPairs.FirstOrDefault(p => p.RemoteHostName != null && p.RemoteServiceName == FilePort);
                if (pair != null) _port.TrySetResult(pair);
            }
            catch (Exception) { Fail("无法获取直连端口，请重新连接。"); }
        }

        private void SessionChanged(WiFiDirectServiceSession sender, object e)
        {
            if (_closed || _transferring) return;
            try { if (sender.Status != WiFiDirectServiceSessionStatus.Closed) return; }
            catch (Exception) { /* The session has already closed. */ }
            Fail("连接已结束，请重新查找对方。");
        }

        private async void Fail(string message)
        {
            if (_closed) return;
            try { await _dispatcher.RunAsync(CoreDispatcherPriority.Normal, () => { if (!_closed) Failed?.Invoke(message); }); }
            catch { /* The view has closed. */ }
        }

        public void Dispose()
        {
            if (_closed) return;
            _closed = true;
            TransferCleanup.Try(_lifetime.Cancel);
            _lifetime.Dispose();
            _port.TrySetCanceled();
            if (_listener != null)
            {
                TransferCleanup.Try(() => _listener.ConnectionReceived -= Connected);
                TransferCleanup.Try(_listener.Dispose);
            }
            if (_session != null)
            {
                TransferCleanup.Try(() => _session.SessionStatusChanged -= SessionChanged);
                TransferCleanup.Try(() => _session.RemotePortAdded -= RemotePort);
                TransferCleanup.Try(_session.Dispose);
            }
            if (_advertiser != null)
            {
                TransferCleanup.Try(() => _advertiser.SessionRequested -= Requested);
                TransferCleanup.Try(() => _advertiser.AdvertisementStatusChanged -= AdChanged);
                try { _advertiser.Stop(); } catch { }
            }
        }
    }
}
