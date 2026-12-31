using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CX_Drop.Nearby;
using Windows.Devices.Bluetooth.Advertisement;
using Windows.Networking;
using Windows.Storage.Streams;

namespace CX_Drop.QuickShare
{
    internal sealed class AirDropDiscovery : IDisposable
    {
        private readonly MdnsMulticastService browser = new MdnsMulticastService(MdnsCodec.AirDropService);
        private readonly Lazy<AllianceTls> identity = new Lazy<AllianceTls>(() => new AllianceTls());
        private readonly Dictionary<string, DateTime> attempts = new Dictionary<string, DateTime>();
        private readonly SemaphoreSlim slots = new SemaphoreSlim(2, 2);
        private readonly CancellationToken token;
        private readonly Action<QuickPeer> found;
        private readonly Action<string> notice, failed;
        private HostName host;
        private BluetoothLEAdvertisementPublisher beacon;
        private byte[] tag;

        internal AirDropDiscovery(CancellationToken token, Action<QuickPeer> found, Action<string> notice, Action<string> failed)
        { this.token = token; this.found = found; this.notice = notice; this.failed = failed; }

        private void Advertise(bool legacy)
        {
            // Continuity AirDrop hint, fresh tag per search, no contact hashes.
            StopBeacon();
            tag = null;
            try
            {
                var payload = new byte[20];
                payload[0] = 5; payload[1] = 18; payload[10] = 1;
                if (!legacy)
                {
                    payload[2] = 0x40; payload[10] = 3;
                    tag = Guid.NewGuid().ToByteArray().Take(3).ToArray();
                    Array.Copy(tag, 0, payload, 3, tag.Length);
                }
                var advertisement = new BluetoothLEAdvertisement();
                using (var writer = new DataWriter())
                {
                    writer.WriteBytes(payload);
                    advertisement.ManufacturerData.Add(new BluetoothLEManufacturerData(0x004c, writer.DetachBuffer()));
                }
                beacon = new BluetoothLEAdvertisementPublisher(advertisement);
                beacon.Start();
            }
            catch { StopBeacon(); tag = null; } // Optional: already visible LAN services still work.
        }

        internal async Task Start()
        {
            try
            {
                host = MdnsMulticastService.GetLanHosts().FirstOrDefault(h => h.IPInformation.NetworkAdapter.IanaInterfaceType == 71 ||
                    h.IPInformation.NetworkAdapter.IanaInterfaceType == 6);
                if (host == null) host = MdnsMulticastService.GetLanHosts().FirstOrDefault();
                if (host == null) throw new IOException();
                await browser.StartAsync(host, token);
                token.ThrowIfCancellationRequested();
                browser.ServicesReceived += Services;
                Advertise(false);
                notice("正在查找同一网络上的设备…");
                for (int i = 0; ; i++)
                {
                    // Older Macs use the original v1 hint. Only switch while
                    // nothing has answered, so a selected peer keeps its tag.
                    if (i == 5 && !answered) Advertise(true);
                    await browser.QueryAsync(token);
                    await Task.Delay(i < 2 ? 1400 : 4500, token);
                }
            }
            catch (Exception) { if (!token.IsCancellationRequested) failed("局域网发现不可用，请检查网络和组播设置。"); }
        }

        private void Services(object sender, IList<MdnsServiceRecord> records)
        {
            foreach (var record in records)
            {
                var address = record.Address;
                if (token.IsCancellationRequested || !NearbyNetwork.IsNeighbor(host.CanonicalName, NearbyNetwork.PrefixLength(host), address)) continue;
                lock (attempts)
                {
                    if (attempts.TryGetValue(address, out var last) ? (DateTime.UtcNow - last).TotalSeconds < 14 : attempts.Count >= 40) continue;
                    if (!slots.Wait(0)) continue;
                    attempts[address] = DateTime.UtcNow;
                }
                var peer = new QuickPeer { Id = address, Address = address, LocalAddress = host.CanonicalName, Port = record.Port };
                _ = Task.Run(() => Discover(peer));
            }
        }

        private volatile bool answered;
        private async Task Discover(QuickPeer peer)
        {
            try
            {
                using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(token))
                {
                    timeout.CancelAfter(9000);
                    timeout.Token.ThrowIfCancellationRequested();
                    var publisher = beacon;
                    byte[] activeTag = null;
                    try { if (publisher?.Status == BluetoothLEAdvertisementPublisherStatus.Started) activeTag = tag; } catch { }
                    peer.AirDrop = new AirDropEndpoint(identity.Value, activeTag);
                    await peer.AirDrop.Exchange(peer, timeout.Token, http => peer.Name = AirDropSender.Discover(http));
                    if (timeout.IsCancellationRequested) return;
                    if (string.IsNullOrEmpty(peer.Name)) throw new InvalidDataException();
                    answered = true;
                    peer.Seen = DateTime.UtcNow;
                    found(peer);
                }
            }
            catch (Exception) { if (!token.IsCancellationRequested) notice("发现 AirDrop 服务，未能确认设备。请检查“所有人”设置及系统兼容性。"); }
            finally { slots.Release(); }
        }

        internal void StopBrowsing()
        {
            browser.ServicesReceived -= Services;
            browser.Dispose();
        }

        internal void StopBeacon()
        {
            var old = Interlocked.Exchange(ref beacon, null);
            if (old != null) TransferCleanup.Try(old.Stop);
        }

        public void Dispose() { StopBrowsing(); StopBeacon(); }
    }
}
