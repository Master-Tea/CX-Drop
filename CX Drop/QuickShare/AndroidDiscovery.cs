using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Windows.Devices.WiFi;
using Windows.Storage;
using Windows.UI.Core;

namespace CX_Drop.QuickShare
{
    internal sealed class AndroidOptions
    {
        internal readonly int Protocol, Network;
        internal bool Quick => Protocol != 2;
        internal bool Alliance => Protocol != 1;
        internal string Label => !Quick ? "互传联盟" : !Alliance ? "Quick Share" : "Quick Share 或互传联盟";
        internal string Route => Protocol == 0 ? "自动选择  ·  优先使用当前网络" : Protocol == 2 ? "互传联盟  ·  Wi-Fi 直连" :
            Network == 1 ? "Quick Share  ·  本机创建临时 Wi-Fi" : Network == 2 ? "Quick Share  ·  仅当前网络" : "Quick Share  ·  自动连接";

        internal static int Choice(object value) => value is int n && n >= 0 && n <= 2 ? n : 0;
        internal AndroidOptions(int protocol, int network)
        {
            Protocol = Choice(protocol);
            Network = Protocol == 1 ? Choice(network) : 0;
        }
        internal static AndroidOptions Load()
        {
            var store = ApplicationData.Current.LocalSettings.Values;
            store.TryGetValue("AndroidProtocol", out object protocol);
            store.TryGetValue("AndroidNetwork", out object network);
            return new AndroidOptions(Choice(protocol), Choice(network));
        }
    }

    // The unified picker shares one identity and lets only one route claim a transfer.
    internal sealed class AndroidDiscovery : IDisposable
    {
        private QuickDiscovery quick, alliance, windows, mac;
        private readonly AndroidOptions options;
        private bool claimed;
        internal readonly QuickIdentity Local;
        internal Action<QuickPeer> Found;
        internal Action<QuickDiscovery, IFrameChannel, WifiOffer> Incoming;
        internal Action<string, string> Credentials;
        internal Action<string> Notice, Failed;
        private string quickNote, allianceNote, windowsNote, macNote;

        internal AndroidDiscovery(CoreDispatcher dispatcher, bool mobile, AndroidOptions options, string displayName = null)
        {
            this.options = options;
            Local = new QuickIdentity(mobile, displayName);
            var wifi = new Lazy<Task<WiFiAdapter>>(GetWifi);
            if (options.Quick) quick = new QuickDiscovery(dispatcher, Local, wifi);
            if (options.Alliance) alliance = new QuickDiscovery(dispatcher, Local, wifi);
            windows = new QuickDiscovery(dispatcher, Local, wifi);
            mac = new QuickDiscovery(dispatcher, Local, wifi);
        }

        private static async Task<WiFiAdapter> GetWifi()
        {
            if (await WiFiAdapter.RequestAccessAsync() != WiFiAccessStatus.Allowed) throw new IOException("请允许访问 Wi-Fi。");
            return (await WiFiAdapter.FindAllAdaptersAsync()).FirstOrDefault() ?? throw new IOException("没有找到 Wi-Fi 适配器。");
        }

        internal Task Start(bool receiving)
        {
            if (receiving) { windows.Dispose(); mac.Dispose(); windows = mac = null; }
            return Task.WhenAll(StartOne(windows, receiving, false), StartOne(quick, receiving, false),
                StartOne(alliance, receiving, true), StartOne(mac, receiving, false));
        }

        private async Task StartOne(QuickDiscovery source, bool receiving, bool isAlliance)
        {
            if (source == null) return;
            bool isWindows = source == windows;
            bool isMac = source == mac;
            void Update(string message, bool failed)
            {
                if (claimed || !Owns(source)) return;
                if (failed)
                {
                    if (isMac) mac = null; else if (isWindows) windows = null; else if (isAlliance) alliance = null; else quick = null;
                    source.Dispose();
                }
                if (isMac) macNote = message; else if (isWindows) windowsNote = message; else if (isAlliance) allianceNote = message; else quickNote = message;
                string summary = receiving && options.Protocol != 0 ? message : string.Join("\n", new[] {
                    windowsNote == null ? null : "Windows：" + windowsNote,
                    macNote == null ? null : "AirDrop：" + macNote,
                    quickNote == null ? null : "Quick Share：" + quickNote,
                    allianceNote == null ? null : "互传联盟：" + allianceNote }.Where(s => s != null));
                if (quick == null && alliance == null && windows == null && mac == null) Failed?.Invoke(summary); else Notice?.Invoke(summary);
            }
            source.Notice = text => Update(text, false);
            source.Failed = text => Update(text, true);
            source.Credentials = (ssid, password) => { if (!claimed && Owns(source)) Credentials?.Invoke(ssid, password); };
            source.Found = peer =>
            {
                if (claimed || !Owns(source)) return;
                peer.Alliance = isAlliance;
                Found?.Invoke(peer);
            };
            source.Incoming = channel =>
            {
                if (Incoming != null && Claim(source)) Incoming(source, channel, null);
                else Nearby.TransferCleanup.Try(channel.Dispose);
            };
            try
            {
                if (isMac) source.StartAirDrop();
                else if (isWindows) source.StartWindows();
                else if (isAlliance) await source.StartAlliance(receiving, wifi => { if (Incoming != null && Claim(source)) Incoming(source, null, wifi); });
                else await source.Start(receiving, options.Network);
            }
            catch (Exception ex)
            {
                Update(ex is IOException || ex is InvalidOperationException ? ex.Message : $"启动失败，请检查蓝牙和 Wi-Fi。（{ex.HResult:X8}）", true);
            }
        }

        internal bool Owns(QuickDiscovery source) => source != null && (source == quick || source == alliance || source == windows || source == mac);
        private QuickDiscovery Source(QuickPeer peer) => peer.AirDrop != null ? mac : peer.Windows ? windows : peer.Alliance ? alliance : quick;
        internal bool Available(QuickPeer peer) => Source(peer) != null;
        internal bool Available(bool isAlliance) => (isAlliance ? alliance : quick) != null;
        internal QuickDiscovery Choose(QuickPeer peer)
        {
            var source = Source(peer);
            return Claim(source) ? source : null;
        }

        private bool Claim(QuickDiscovery source)
        {
            if (claimed || !Owns(source)) return false;
            claimed = true;
            if (source != quick) { quick?.Dispose(); quick = null; }
            if (source != alliance) { alliance?.Dispose(); alliance = null; }
            if (source != windows) { windows?.Dispose(); windows = null; }
            if (source != mac) { mac?.Dispose(); mac = null; }
            if (source == mac || source == windows) source.StopSenderDiscovery();
            return true;
        }

        // Only merge identifiers belonging to the same protocol. Display names
        // and the short IDs advertised by different protocols are not unique.
        internal static void Observe(IList<QuickPeer> peers, QuickPeer peer)
        {
            var old = peers.FirstOrDefault(p => (p.AirDrop != null) == (peer.AirDrop != null) && p.Windows == peer.Windows && p.Mac == peer.Mac && p.Alliance == peer.Alliance && p.Id == peer.Id && p.Name == peer.Name &&
                (!peer.Alliance || p.BleAddress == peer.BleAddress));
            if (old != null)
            {
                if (!old.ViaBluetooth && peer.ViaBluetooth && (DateTime.UtcNow - old.Seen).TotalSeconds < 15) return;
                if (old.ViaBluetooth && peer.ViaBluetooth)
                {
                    if (peer.ClassicAddress == 0) peer.ClassicAddress = old.ClassicAddress;
                    if (peer.BleAddress == 0) peer.BleAddress = old.BleAddress;
                }
                if (old.Address == peer.Address && old.Port == peer.Port && old.BleAddress == peer.BleAddress && old.ClassicAddress == peer.ClassicAddress)
                { old.Seen = DateTime.UtcNow; old.RandomAddress = peer.RandomAddress ?? old.RandomAddress; return; }
                peers.Remove(old);
            }
            // An on-link endpoint needs no radio negotiation. Keep it ahead of
            // Bluetooth alternatives, even when the scan list is already full.
            if (peers.Count >= 40)
            {
                if (peer.ViaBluetooth || !peers[peers.Count - 1].ViaBluetooth) return;
                peers.RemoveAt(peers.Count - 1);
            }
            if (peer.ViaBluetooth) peers.Add(peer); else peers.Insert(0, peer);
        }

        public void Dispose()
        {
            claimed = true;
            quick?.Dispose();
            alliance?.Dispose();
            windows?.Dispose();
            mac?.Dispose();
            quick = alliance = windows = mac = null;
        }
    }
}
