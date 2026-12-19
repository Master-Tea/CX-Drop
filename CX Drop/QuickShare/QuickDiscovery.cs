using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Windows.Devices.WiFi;
using Windows.Foundation.Metadata;
using Windows.Networking;
using Windows.Networking.Connectivity;
using Windows.Networking.Sockets;
using Windows.Security.Credentials;
using Windows.UI.Core;
using CX_Drop.Nearby;

namespace CX_Drop.QuickShare
{
    // One foreground discovery window, one local interface, one in-flight transfer.
    internal sealed class QuickDiscovery : IDisposable
    {
        internal readonly QuickIdentity Local;
        private readonly CoreDispatcher dispatcher;
        private readonly CancellationTokenSource life = new CancellationTokenSource();
        private bool closed, busy, isReceiver;
        private HostName localHost;
        private string onlyGuest;
        private StreamSocketListener listener;
        private QuickShareDnssdPublisher dns;
        private MdnsMulticastService multicast;
        private DirectLink group;
        private QuickShareBleBeacon beacon;
        private QuickRadio radio;
        private QuickClassic classic;
        private WiFiAdapter adapter;
        private string joined;
        private int port;
        private bool fiveGhz;
        internal Action<string> Notice;
        internal Action<string, string> Credentials;
        internal Action<QuickPeer> Found;
        internal Action<IFrameChannel> Incoming;
        internal Action<string> Failed;

        private readonly Lazy<Task<WiFiAdapter>> wifi;
        internal QuickDiscovery(CoreDispatcher dispatcher, QuickIdentity local, Lazy<Task<WiFiAdapter>> wifi)
        {
            Local = local;
            this.wifi = wifi;
            this.dispatcher = dispatcher;
        }

        private async void Post(Action action)
        {
            try { await dispatcher.RunAsync(CoreDispatcherPriority.Normal, () => { if (!closed && !busy) action(); }); }
            catch { /* View has gone away. */ }
        }

        private AllianceRadio alliance;
        internal async Task StartAlliance(bool receiver, Action<WifiOffer> incoming)
        {
            if (!ApiInformation.IsApiContractPresent("Windows.Foundation.UniversalApiContract", 4))
                throw new IOException("互传联盟需要 Windows 10 版本 1703 或更高版本。");
            if (receiver) adapter = await wifi.Value;
            if (closed) return;
            Expire(life.Token);
            alliance = new AllianceRadio(Local)
            {
                Found = peer => Post(() => Found?.Invoke(peer)),
                Failed = message => Post(() => Failed?.Invoke(message)),
                Incoming = network => Post(() => { busy = true; alliance.Dispose(); incoming(network); })
            };
            await alliance.Start(receiver);
            if (closed || busy) return;
            Notice(receiver ? (ApiInformation.IsApiContractPresent("Windows.Foundation.UniversalApiContract", 8) ?
                "正在等待接收…" : "接收需要带 CX Drop 补丁的 CatShare。") : "正在查找设备…");
        }

        internal Task<bool> SendAlliance(QuickPeer target, AllianceSession session)
        {
            busy = true;
            alliance.StopScan();
            return HostAsync((offer, ip) => alliance.Invite(target, offer, AllianceAdapter.Mac(ip.IPInformation.NetworkAdapter.NetworkAdapterId), session.Token),
                (listener, socket) => Task.Run(() => session.Serve(listener, socket)), session.Token);
        }

        internal Task<HostName> JoinAlliance(WifiOffer network, CancellationToken token) => JoinNetwork(network, token, true);

        internal async Task Start(bool receiver, int mode)
        {
            isReceiver = receiver;
            var token = life.Token;
            Expire(token);
            if (mode == 1)
            {
                group = new DirectLink(dispatcher, null);
                group.NetworkReady += (ssid, password) => { if (!closed) Credentials?.Invoke(ssid, password); };
                group.Failed += error => { if (!closed) Failed?.Invoke(error); };
                group.GuestReady += async (address, remote) =>
                {
                    try
                    {
                        onlyGuest = remote;
                        await StartWifi(address, token);
                        if (!closed && !busy) Notice?.Invoke("对方已加入。请在 Android 上打开 Quick Share。");
                    }
                    catch { if (!closed) Failed?.Invoke("临时 Wi-Fi 无法发现设备，请换用对方的热点。"); }
                };
                group.Advertise();
                return;
            }

            bool network = false, bluetooth = false;
            string reason = "此系统不支持自动蓝牙握手。";
            var hosts = MdnsMulticastService.GetLanHosts();
            var host = hosts.FirstOrDefault(h => h.IPInformation.NetworkAdapter.IanaInterfaceType == 71);
            if (host == null) host = hosts.FirstOrDefault(h => h.IPInformation.NetworkAdapter.IanaInterfaceType == 6);
            if (!receiver && mode == 0)
            {
                beacon = new QuickShareBleBeacon();
                try { await beacon.StartAsync(); } catch { }
                if (closed) return;
            }
            if (host != null)
            {
                try { await StartWifi(host.CanonicalName, token); network = true; }
                catch { StopWifi(); }
            }
            if (closed || busy) return;
            bool gatt = ApiInformation.IsApiContractPresent("Windows.Foundation.UniversalApiContract", 4);
            if (mode == 0 && (gatt || (!receiver && ApiInformation.IsApiContractPresent("Windows.Foundation.UniversalApiContract", 3))))
            {
                try
                {
                    adapter = await wifi.Value;
                    if (closed || busy) return;
                    try { fiveGhz = adapter.NetworkReport.AvailableNetworks.Any(n => n.ChannelCenterFrequencyInKilohertz >= 5000000 && n.ChannelCenterFrequencyInKilohertz < 5900000); } catch { }
                    Action<QuickPeer> found = peer => Post(() => { if (!receiver && peer.Id != Local.Id) Found?.Invoke(peer); });
                    if (!receiver)
                    {
                        try { classic = new QuickClassic(found); bluetooth = true; }
                        catch when (gatt) { /* BLE service discovery can still work. */ }
                    }
                    if (gatt)
                    {
                        var current = radio = new QuickRadio();
                        current.Found = found;
                        current.Notice = message => Post(() => Notice?.Invoke(message));
                        current.Incoming = Accept;
                        if (receiver) await current.Advertise(Local); else await current.Scan();
                        bluetooth = true;
                    }
                }
                catch (Exception e)
                {
                    radio?.Dispose();
                    radio = null;
                    reason = e is InvalidOperationException || e is IOException ? e.Message : "自动蓝牙握手不可用，请检查蓝牙和 Wi-Fi 权限。";
                }
            }
            if (closed || busy) return;
            if (!network && !bluetooth)
                throw new IOException((mode == 0 ? reason : "本机尚未连接可用网络。") + " 请选「本机创建临时 Wi-Fi」，或加入对方热点后重试。");
            if (mode == 0 && !bluetooth) Notice?.Invoke(reason + " 已改用当前网络。");
            else Notice?.Invoke(receiver ? "正在等待接收…" : "正在查找设备…");
        }

        private async void Expire(CancellationToken token)
        {
            try { await Task.Delay(TimeSpan.FromMinutes(3), token); if (!closed && !busy) Failed?.Invoke("查找已超时，已关闭可见性。"); }
            catch (OperationCanceledException) { }
        }

        private bool AcceptAddress(string ip)
        {
            if (onlyGuest != null) return ip == onlyGuest;
            return localHost != null && NearbyNetwork.IsNeighbor(localHost.CanonicalName, localHost.IPInformation.PrefixLength ?? 0, ip);
        }

        private async Task StartWifi(string address, CancellationToken token)
        {
            for (int i = 0; i < 12 && localHost == null; i++)
            {
                token.ThrowIfCancellationRequested();
                localHost = NetworkInformation.GetHostNames().FirstOrDefault(h => h.CanonicalName == address && h.IPInformation?.NetworkAdapter != null);
                if (localHost == null) await Task.Delay(250, token);
            }
            if (localHost == null) throw new IOException("尚未分配 Wi-Fi 地址。");
            if (isReceiver)
            {
                listener = new StreamSocketListener();
                listener.ConnectionReceived += Connected;
                await listener.BindEndpointAsync(localHost, "").AsTask(token);
                port = int.Parse(listener.Information.LocalPort);
                // Publish a single SRV target per instance. A second publisher
                // with a different host can replace the address Android cached.
            }
            if (closed || busy) return;
            string hostname = "cxdrop-" + Local.Id + ".local.";
            var service = multicast = new MdnsMulticastService(MdnsCodec.QuickShareService);
            service.ServicesReceived += Services;
            try
            {
                await service.StartAsync(localHost, token);
                if (isReceiver && !closed && !busy)
                    await service.AnnounceAsync(Local.Instance, hostname, address, port, Local.Info, token);
            }
            catch when (!closed && !busy && isReceiver)
            {
                service.Dispose();
                multicast = null;
                dns = new QuickShareDnssdPublisher(Local.Instance + "." + MdnsCodec.QuickShareService, Local.Info);
                if (!await dns.RegisterAsync(listener, address)) throw;
                return;
            }
            if (closed || busy) return;
            Advertise(service, hostname, token);
        }

        private async void Advertise(MdnsMulticastService service, string hostname, CancellationToken token)
        {
            int attempts = 0;
            while (!closed && !busy && multicast == service)
            {
                try
                {
                    if (isReceiver) await service.AnnounceAsync(Local.Instance, hostname, localHost.CanonicalName, port, Local.Info, token);
                    else await service.QueryAsync(token);
                }
                catch { if (closed || busy) return; }
                try { await Task.Delay(attempts++ < 2 ? 1300 : 4200, token); } catch (OperationCanceledException) { return; }
            }
        }

        private void Services(object sender, IList<MdnsServiceRecord> records)
        {
            if (isReceiver) return;
            foreach (var r in records)
            {
                string id = QuickIdentity.InstanceId(r.InstanceName);
                if (id == null || id == Local.Id || r.Port <= 0 || r.Port > 65535 || string.IsNullOrWhiteSpace(r.DisplayName) ||
                    !AcceptAddress(r.Address)) continue;
                var peer = new QuickPeer { Name = QuickIdentity.CleanName(r.DisplayName), Address = r.Address, Port = r.Port, Id = id };
                Post(() => Found?.Invoke(peer));
            }
        }

        private readonly SemaphoreSlim probes = new SemaphoreSlim(4, 4);

        private async void Connected(StreamSocketListener sender, StreamSocketListenerConnectionReceivedEventArgs e)
        {
            var socket = e.Socket;
            if (!probes.Wait(0)) { socket.Dispose(); return; }
            SocketConnection candidate = null;
            bool taken = false;
            try
            {
                if (!AcceptAddress(socket.Information.RemoteAddress.CanonicalName)) return;
                candidate = new SocketConnection(socket);
                using (var wait = CancellationTokenSource.CreateLinkedTokenSource(life.Token))
                {
                    wait.CancelAfter(6000);
                    if (!await candidate.HasRequestAsync(wait.Token)) return;
                }
                Accept(candidate);
                taken = true;
            }
            catch { /* A probe may close before sending any data. Keep listening. */ }
            finally
            {
                probes.Release();
                if (!taken) { if (candidate != null) candidate.Dispose(); else socket.Dispose(); }
            }
        }

        private async void Accept(IFrameChannel channel)
        {
            bool taken = false;
            try
            {
                await dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
                {
                    if (closed || busy || !isReceiver || Incoming == null) return;
                    Pause();
                    Incoming(channel);
                    taken = true;
                });
            }
            catch { }
            finally { if (!taken) channel.Dispose(); }
        }

        private void Pause()
        {
            busy = true;
            classic?.Dispose();
            radio?.Pause();
            StopWifi();
        }

        private static async Task<IFrameChannel> ConnectTcp(HostName local, string remote, int port, CancellationToken token)
        {
            var socket = new StreamSocket();
            try
            {
                socket.Control.NoDelay = true;
                socket.Control.OutboundBufferSizeInBytes = 256 * 1024;
                await socket.ConnectAsync(new HostName(remote), port.ToString(), SocketProtectionLevel.PlainSocket, local.IPInformation.NetworkAdapter).AsTask(token);
                if (socket.Information.LocalAddress.CanonicalName != local.CanonicalName) throw new IOException("网络已切换，请重新连接。");
                return new SocketConnection(socket);
            }
            catch { socket.Dispose(); throw; }
        }

        internal Task<IFrameChannel> Connect(QuickPeer peer, CancellationToken token)
        {
            if (busy || closed || isReceiver) throw new InvalidOperationException();
            Pause();
            if (peer.BleAddress != 0) return QuickRadio.Connect(peer, token);
            if (peer.ClassicAddress != 0) return QuickClassic.Connect(peer.ClassicAddress, token);
            if (!AcceptAddress(peer.Address)) throw new IOException("设备已离开当前网络。");
            return ConnectTcp(localHost, peer.Address, peer.Port, token);
        }

        internal QuickSession Session(IFrameChannel channel, CancellationTokenSource deadline,
            Func<string, string, WifiOffer, Task<bool>> confirm)
        {
            return new QuickSession(Local, channel, deadline)
            {
                FiveGhz = fiveGhz,
                Host = async (name, pin, publish, token) =>
                {
                    if (!await confirm(name, pin, null)) throw new InvalidDataException("已取消创建临时 Wi-Fi。");
                    token.ThrowIfCancellationRequested();
                    return await HostAsync(publish, token);
                },
                Join = async (offer, name, pin, token) =>
                {
                    if (!await confirm(name, pin, offer)) throw new InvalidDataException("未允许接入临时 Wi-Fi，传输已结束。");
                    token.ThrowIfCancellationRequested();
                    return await Join(offer, token);
                }
            };
        }

        // Some Android devices ask the sender to own the group. Never publish
        // an address from an existing LAN or accept a different group's guest.
        private Task<IFrameChannel> HostAsync(Func<WifiOffer, Task> publish, CancellationToken token) =>
            HostAsync((offer, ip) => publish(offer), (tcp, socket) => Task.FromResult<IFrameChannel>(new SocketConnection(socket)), token);

        private async Task<T> HostAsync<T>(Func<WifiOffer, HostName, Task> publish,
            Func<StreamSocketListener, StreamSocket, Task<T>> transfer, CancellationToken token)
        {
            var before = NetworkInformation.GetHostNames().Select(h => h.CanonicalName).ToArray();
            var ready = new TaskCompletionSource<WifiOffer>();
            var guest = new TaskCompletionSource<string>();
            var incoming = new TaskCompletionSource<StreamSocket>();
            var failure = new IOException("本机无法建立临时 Wi-Fi，请选择本机创建临时 Wi-Fi 后手动加入。");
            using (var wait = CancellationTokenSource.CreateLinkedTokenSource(token))
            using (var tcp = new StreamSocketListener())
            using (wait.Token.Register(() => { ready.TrySetCanceled(); guest.TrySetCanceled(); incoming.TrySetCanceled(); }))
            {
                wait.CancelAfter(36000);
                bool handedOff = false;
                try
                {
                    await dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
                    {
                        if (closed || group != null || wait.IsCancellationRequested) { ready.TrySetException(failure); return; }
                        group = new DirectLink(dispatcher, null);
                        group.NetworkReady += (ssid, password) => ready.TrySetResult(new WifiOffer { Ssid = ssid, Password = password, Medium = 3, Frequency = -1, Ack = true });
                        group.GuestReady += (local, remote) => guest.TrySetResult(local + "/" + remote);
                        group.Failed += message =>
                        {
                            if (closed) return;
                            ready.TrySetException(failure);
                            try { wait.Cancel(); } catch (ObjectDisposedException) { }
                        };
                        try { group.Advertise(); } catch { ready.TrySetException(failure); }
                    });
                    var offer = await ready.Task.ConfigureAwait(false);
                    HostName ip = null;
                    for (int i = 0; i < 24 && ip == null; i++)
                    {
                        var fresh = NetworkInformation.GetHostNames().Where(h => h.Type == HostNameType.Ipv4 &&
                            h.IPInformation?.NetworkAdapter != null && !before.Contains(h.CanonicalName) &&
                            h.CanonicalName.StartsWith("192.168.", StringComparison.Ordinal) && h.CanonicalName.EndsWith(".1", StringComparison.Ordinal)).ToArray();
                        if (fresh.Length > 1) throw failure;
                        ip = fresh.FirstOrDefault();
                        if (ip == null) await Task.Delay(250, wait.Token);
                    }
                    if (ip == null) throw failure;
                    void ConnectedFirst(StreamSocketListener sender, StreamSocketListenerConnectionReceivedEventArgs args)
                    {
                        if (!incoming.TrySetResult(args.Socket)) args.Socket.Dispose();
                    }
                    tcp.ConnectionReceived += ConnectedFirst;
                    await tcp.BindEndpointAsync(ip, "").AsTask(wait.Token);
                    offer.Gateway = ip.CanonicalName;
                    offer.Port = int.Parse(tcp.Information.LocalPort);
                    await publish(offer, ip);
                    var pair = await guest.Task;
                    var socket = await incoming.Task;
                    if (pair != offer.Gateway + "/" + socket.Information.RemoteAddress.CanonicalName) throw failure;
                    wait.CancelAfter(Timeout.Infinite);
                    tcp.ConnectionReceived -= ConnectedFirst;
                    var result = await transfer(tcp, socket);
                    handedOff = true;
                    return result;
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested) { throw failure; }
                finally
                {
                    if (!handedOff)
                    {
                        incoming.TrySetCanceled();
                        if (incoming.Task.Status == TaskStatus.RanToCompletion) incoming.Task.Result.Dispose();
                    }
                }
            }
        }

        private async Task<IFrameChannel> Join(WifiOffer offer, CancellationToken token)
        {
            var host = await JoinNetwork(offer, token);
            return await ConnectTcp(host, offer.Gateway, offer.Port, token);
        }

        private async Task<HostName> JoinNetwork(WifiOffer offer, CancellationToken token, bool findGateway = false)
        {
            if (adapter == null) throw new IOException("Wi-Fi 适配器不可用。");
            WiFiAvailableNetwork target = null;
            for (int i = 0; i < 3 && target == null; i++)
            {
                await adapter.ScanAsync().AsTask(token);
                target = adapter.NetworkReport.AvailableNetworks.FirstOrDefault(n => n.Ssid == offer.Ssid &&
                    n.SecuritySettings.NetworkAuthenticationType == NetworkAuthenticationType.RsnaPsk);
                if (target == null) await Task.Delay(700, token);
            }
            if (target == null) throw new IOException("未找到对方提供的 WPA2 热点，请检查两台设备支持的 Wi-Fi 频段。");
            var result = await adapter.ConnectAsync(target, WiFiReconnectionKind.Manual, new PasswordCredential { Password = offer.Password }).AsTask(token);
            if (result.ConnectionStatus != WiFiConnectionStatus.Success) throw new IOException("系统未能加入临时 Wi-Fi，请改用本机创建临时 Wi-Fi。");
            joined = target.Ssid;
            if (closed) { Disconnect(); throw new OperationCanceledException(); }
            for (int i = 0; i < 24; i++)
            {
                token.ThrowIfCancellationRequested();
                var host = NetworkInformation.GetHostNames().FirstOrDefault(h => h.Type == HostNameType.Ipv4 &&
                    h.IPInformation?.NetworkAdapter?.NetworkAdapterId == adapter.NetworkAdapter.NetworkAdapterId &&
                    (findGateway ? h.CanonicalName.StartsWith("192.168.", StringComparison.Ordinal) :
                        NearbyNetwork.IsNeighbor(h.CanonicalName, h.IPInformation.PrefixLength ?? 0, offer.Gateway)));
                if (host != null)
                {
                    if (findGateway)
                    {
                        var address = host.CanonicalName;
                        offer.Gateway = address.Substring(0, address.LastIndexOf('.') + 1) + "1";
                        if (!NearbyNetwork.IsNeighbor(address, host.IPInformation.PrefixLength ?? 0, offer.Gateway))
                            throw new IOException("无法确定互传网络的组主地址。");
                    }
                    return host;
                }
                await Task.Delay(350, token);
            }
            throw new IOException("临时 Wi-Fi 未分配可用的本地地址。");
        }

        private async void Disconnect()
        {
            if (joined == null) return;
            try
            {
                var profile = await adapter.NetworkAdapter.GetConnectedProfileAsync();
                if (profile != null && profile.IsWlanConnectionProfile && profile.WlanConnectionProfileDetails.GetConnectedSsid() == joined) adapter.Disconnect();
            }
            catch { }
        }

        private void StopWifi()
        {
            if (listener != null) { listener.ConnectionReceived -= Connected; listener.Dispose(); listener = null; }
            multicast?.Dispose();
            multicast = null;
            dns?.Dispose();
            dns = null;
            beacon?.Dispose();
            beacon = null;
        }

        public void Dispose()
        {
            if (closed) return;
            closed = true;
            life.Cancel();
            alliance?.Dispose();
            StopWifi();
            radio?.Dispose();
            classic?.Dispose();
            group?.Dispose();
            Disconnect();
        }
    }
}
