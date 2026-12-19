using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CX_Drop.QuickShare;
using Windows.Networking;
using Windows.Networking.Sockets;
using Windows.Storage;

internal static partial class NearbySmoke
{
    private static async Task TestAllianceAsync()
    {
        var automatic = new AndroidOptions(0, 1);
        var manual = new AndroidOptions(1, 2);
        var onlyAlliance = new AndroidOptions(2, 1);
        Check(automatic.Quick && automatic.Alliance && automatic.Network == 0, "Auto must ignore stale hotspot settings");
        Check(manual.Quick && !manual.Alliance && manual.Network == 2 && !onlyAlliance.Quick && onlyAlliance.Alliance, "Protocol override");
        var peers = new System.Collections.Generic.List<QuickPeer>();
        var ble = new QuickPeer { Id = "abcd", Name = "Dual", BleAddress = 12 };
        var alliance = new QuickPeer { Id = "abcd", Name = "Dual", BleAddress = 12, Alliance = true };
        var lan = new QuickPeer { Id = "abcd", Name = "Dual", Address = "192.168.1.20", Port = 1234 };
        AndroidDiscovery.Observe(peers, ble);
        AndroidDiscovery.Observe(peers, alliance);
        AndroidDiscovery.Observe(peers, lan);
        AndroidDiscovery.Observe(peers, ble);
        Check(peers.SequenceEqual(new[] { lan, alliance }), "Distinct protocols, LAN preferred to BLE");
        using (var both = new AndroidDiscovery(null, true, automatic))
        {
            Check(both.Available(true) && both.Available(false), "Missing automatic route");
            var selected = both.Choose(alliance);
            Check(both.Owns(selected) && selected.Local == both.Local && !both.Available(false) && both.Choose(lan) == null,
                "Double claim or wrong protocol");
        }
        Console.WriteLine("PASS Android simultaneous discovery, route priority, protocol override and single-session ownership");
        var phone = new QuickIdentity(true);
        var section = new byte[] { 255, 255 }.Concat(AllianceRadio.NameData(phone)).ToArray();
        var peer = AllianceRadio.Parse(section, 25);
        Check(peer.Name == phone.Name && peer.Id == phone.Id.ToLowerInvariant() && peer.BleAddress == 25, "Alliance discovery");
        Check(AllianceRadio.Parse(new byte[29], 25) == null, "Unrelated service");
        using (var a = new AllianceRadio(phone))
        using (var b = new AllianceRadio(new QuickIdentity(false)))
        {
            var offer = new WifiOffer { Ssid = "DIRECT-CX-1234", Password = Guid.NewGuid().ToString("N"), Port = 34567 };
            var data = a.Encode(offer, "02:00:00:00:00:00", b.PublicKey);
            Check(!Encoding.UTF8.GetString(data).Contains(offer.Password), "Cleartext credential");
            var decoded = b.Decode(data);
            Check(decoded.Ssid == offer.Ssid && decoded.Password == offer.Password && decoded.Port == offer.Port, "GATT key agreement");
        }
        Console.WriteLine("PASS Alliance BLE discovery and encrypted GATT Wi-Fi handoff");
        var body = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n3\r\nabc\r\n2;test=a\r\nde\r\n0\r\n\r\n");
        var output = new MemoryStream();
        new AllianceWire(new MemoryStream(body), Stream.Null, true).Download("test", "123", output, 5, n => { });
        Check(Encoding.ASCII.GetString(output.ToArray()) == "abcde", "Android chunked body");
        int before = Directory.GetFiles(inbox.Path).Length;
        using (var op = new CancellationTokenSource(10000))
        {
            var session = new AllianceSession(phone, op, (n, total) => { });
            var archive = await staging.CreateFileAsync("test.zip");
            foreach (var bad in new[] { "../a.jpg", "1/a.jpg" })
            {
                using (var zip = new ZipArchive(File.Create(archive.Path), ZipArchiveMode.Create))
                {
                    zip.CreateEntry("0/empty");
                    using (var entry = zip.CreateEntry(bad).Open()) entry.Write(new byte[10], 0, 10);
                }
                var temp = await staging.CreateFolderAsync("test");
                try { await session.Extract(archive, temp, inbox, "empty", 2, 10, bad.StartsWith("..") ? 0 : 8); throw new Exception("Unsafe ZIP accepted"); }
                catch (InvalidDataException) { }
                finally { await temp.DeleteAsync(); }
                Check(Directory.GetFiles(inbox.Path).Length == before, "Partial publish");
            }
            await archive.DeleteAsync();
        }
        Console.WriteLine("PASS Alliance chunked download, unsafe ZIP paths and per-file limits");
        var photo = await (await files[0].GetParentAsync()).CreateFileAsync("相册.png");
        var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");
        File.WriteAllBytes(photo.Path, png);
        foreach (bool allow in new[] { true, false })
        {
            using (var listener = new StreamSocketListener())
            using (var op = new CancellationTokenSource(12000))
            {
                var host = new HostName("127.0.0.1");
                var incoming = new TaskCompletionSource<StreamSocket>(TaskCreationOptions.RunContinuationsAsynchronously);
                void First(StreamSocketListener s, StreamSocketListenerConnectionReceivedEventArgs e) { incoming.TrySetResult(e.Socket); }
                listener.ConnectionReceived += First;
                await listener.BindEndpointAsync(host, "");
                var network = new WifiOffer { Gateway = host.CanonicalName, Port = int.Parse(listener.Information.LocalPort) };
                var sender = new AllianceSession(phone, op, (n, total) => { });
                var receiver = new AllianceSession(new QuickIdentity(false), op, (n, total) => { });
                await sender.Prepare(new[] { photo, files[0], files[1] });
                var send = Task.Run(async () =>
                {
                    var socket = await incoming.Task;
                    listener.ConnectionReceived -= First;
                    try { Check(await sender.Serve(listener, socket) && allow, "Alliance receipt"); }
                    catch (IOException e) when (!allow && e.Message.Contains("拒绝")) { }
                });
                var receive = Task.Run(() => receiver.Receive(host, network, staging, inbox, 0, (name, first, count, total) =>
                {
                    Check(name == phone.Name && first == photo.Name && count == 3 && total == bytes.Length + png.Length, "Alliance offer");
                    Check(!Directory.EnumerateFileSystemEntries(staging.Path).Any(), "Download before consent");
                    return Task.FromResult(allow);
                }));
                try { await Task.WhenAll(receive, send); }
                catch { Console.Error.WriteLine(send.Exception); Console.Error.WriteLine(receive.Exception); throw; }
                var batch = await receive;
                if (allow)
                {
                    Check(batch.Files.Count == 3 && File.ReadAllBytes(batch.Files[0].Path).SequenceEqual(png) &&
                        File.ReadAllBytes(batch.Files[1].Path).SequenceEqual(bytes) && new FileInfo(batch.Files[2].Path).Length == 0, "Alliance ZIP mismatch");
                    before += 3;
                }
                else Check(batch == null, "Alliance decline");
                Check(Directory.GetFiles(inbox.Path).Length == before && !Directory.EnumerateFileSystemEntries(staging.Path).Any(), "Alliance cleanup");
                Console.WriteLine("PASS Alliance WSS + HTTPS ZIP " + (allow ? "multi-file, Unicode, collision, empty file and receipt" : "decline"));
            }
        }
    }
}
