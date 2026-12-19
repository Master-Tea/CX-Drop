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

    // All discovery callbacks are marshalled to the view dispatcher. Both radios
    // share an identity and one Wi-Fi permission request, but own their lifetimes.
    internal sealed class AndroidDiscovery : IDisposable
    {
        private QuickDiscovery quick, alliance;
        private readonly AndroidOptions options;
        private bool claimed;
        internal readonly QuickIdentity Local;
        internal Action<QuickPeer> Found;
        internal Action<QuickDiscovery, IFrameChannel, WifiOffer> Incoming;
        internal Action<string, string> Credentials;
        internal Action<string> Notice, Failed;
        private string quickNote, allianceNote;

        internal AndroidDiscovery(CoreDispatcher dispatcher, bool mobile, AndroidOptions options)
        {
            this.options = options;
            Local = new QuickIdentity(mobile);
            var wifi = new Lazy<Task<WiFiAdapter>>(GetWifi);
            if (options.Quick) quick = new QuickDiscovery(dispatcher, Local, wifi);
            if (options.Alliance) alliance = new QuickDiscovery(dispatcher, Local, wifi);
        }

        private static async Task<WiFiAdapter> GetWifi()
        {
            if (await WiFiAdapter.RequestAccessAsync() != WiFiAccessStatus.Allowed) throw new IOException("请允许访问 Wi-Fi。");
            return (await WiFiAdapter.FindAllAdaptersAsync()).FirstOrDefault() ?? throw new IOException("没有找到 Wi-Fi 适配器。");
        }

        internal Task Start(bool receiving) => Task.WhenAll(StartOne(quick, receiving, false), StartOne(alliance, receiving, true));

        private async Task StartOne(QuickDiscovery source, bool receiving, bool isAlliance)
        {
            if (source == null) return;
            void Update(string message, bool failed)
            {
                if (claimed || !Owns(source)) return;
                if (failed)
                {
                    if (isAlliance) alliance = null; else quick = null;
                    source.Dispose();
                }
                if (isAlliance) allianceNote = message; else quickNote = message;
                string summary = options.Protocol != 0 ? message : string.Join("\n", new[] {
                    quickNote == null ? null : "Quick Share：" + quickNote,
                    allianceNote == null ? null : "互传联盟：" + allianceNote }.Where(s => s != null));
                if (quick == null && alliance == null) Failed(summary); else Notice(summary);
            }
            source.Notice = text => Update(text, false);
            source.Failed = text => Update(text, true);
            source.Credentials = (ssid, password) => { if (!claimed && Owns(source)) Credentials(ssid, password); };
            source.Found = peer =>
            {
                if (claimed || !Owns(source)) return;
                peer.Alliance = isAlliance;
                Found(peer);
            };
            source.Incoming = channel =>
            {
                if (Claim(source)) Incoming(source, channel, null);
                else channel.Dispose();
            };
            try
            {
                if (isAlliance) await source.StartAlliance(receiving, wifi => { if (Claim(source)) Incoming(source, null, wifi); });
                else await source.Start(receiving, options.Network);
            }
            catch (Exception ex)
            {
                Update(ex is IOException || ex is InvalidOperationException ? ex.Message : $"启动失败，请检查蓝牙和 Wi-Fi。（{ex.HResult:X8}）", true);
            }
        }

        internal bool Owns(QuickDiscovery source) => source != null && (source == quick || source == alliance);
        internal bool Available(bool isAlliance) => (isAlliance ? alliance : quick) != null;
        internal QuickDiscovery Choose(QuickPeer peer)
        {
            var source = peer.Alliance ? alliance : quick;
            return Claim(source) ? source : null;
        }

        private bool Claim(QuickDiscovery source)
        {
            if (claimed || !Owns(source)) return false;
            claimed = true;
            if (source == quick) { alliance?.Dispose(); alliance = null; }
            else { quick?.Dispose(); quick = null; }
            return true;
        }

        // Only merge identifiers belonging to the same protocol. Display names
        // and the short IDs advertised by different protocols are not unique.
        internal static void Observe(IList<QuickPeer> peers, QuickPeer peer)
        {
            var old = peers.FirstOrDefault(p => p.Alliance == peer.Alliance && p.Id == peer.Id && p.Name == peer.Name &&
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
                { old.Seen = DateTime.UtcNow; return; }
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
            quick = alliance = null;
        }
    }
}
