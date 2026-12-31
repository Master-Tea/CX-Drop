using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CX_Drop.QuickShare;
using CX_Drop.Helpers;
using CX_Drop.Nearby;
using Windows.Networking;
using Windows.Networking.Sockets;
using Windows.Storage;

internal static partial class NearbySmoke
{
    // Android client frames are masked. Build them independently of AllianceWire
    // so a change to our own sender cannot silently change both sides of a test.
    private static byte[] AndroidText(string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        Check(bytes.Length < 126, "Fixture must use short WebSocket framing");
        var mask = new byte[] { 13, 17, 7, 3 };
        return new byte[] { 0x81, (byte)(0x80 | bytes.Length) }.Concat(mask)
            .Concat(bytes.Select((b, i) => (byte)(b ^ mask[i % 4]))).ToArray();
    }

    private static async Task TestAllianceAsync()
    {
        Check(TransferName.Mode(null) == TransferName.Device && TransferName.Mode(4) == TransferName.Device &&
            TransferName.Mode(1) == TransferName.Account && TransferName.Mode(3) == TransferName.Custom, "Transfer name defaults");
        Check(await TransferName.ResolveAsync(TransferName.Application, "ignored") == "CX Drop" &&
            await TransferName.ResolveAsync(TransferName.Custom, "  \r测试\u202e \n") == "测试" &&
            TransferName.Clean(" \n\u202d ") == "" && TransferName.OrApp(null) == "CX Drop", "Transfer name validation");
        var longName = new string('茶', 48);
        var mobile = new QuickIdentity(true, longName);
        Check(BleWire.Parse(BleWire.Announcement(mobile), 10).Name == longName && MdnsCodec.ReadEndpointName(mobile.Info) == longName,
            "Quick Share endpoint name");
        var randomQuickPeer = QuickRadio.ParseAdvertisement(BleWire.Announcement(mobile), 0x1234, true);
        Check(randomQuickPeer != null && randomQuickPeer.RandomAddress == true &&
            QuickRadio.AddressType(randomQuickPeer.RandomAddress) == Windows.Devices.Bluetooth.BluetoothAddressType.Random &&
            QuickRadio.AddressType(null) == null, "Quick Share random BLE address type");
        foreach (var example in new[] { new[] { longName, new string('茶', 5) }, new[] { "123456789012😀Z", "123456789012😀" }, new[] { "1234567890123😀Z", "1234567890123" } })
        {
            var packet = AllianceRadio.NameData(new QuickIdentity(true, example[0]));
            var parsed = AllianceRadio.Parse(new byte[] { 255, 255 }.Concat(packet).ToArray(), 10);
            Check(packet.Length == 27 && packet[26] == 1 && parsed.Name == example[1],
                "Alliance name split or overwrote BLE flags");
        }
        var local = new NearbyPeer("", true, true, name: "我的电脑");
        var packetLan = local.Describe();
        Check(NearbyPeer.Parse(packetLan, "").Name == local.Name, "LAN name");
        packetLan.Remove("name");
        Check(NearbyPeer.Parse(packetLan, "").Id == local.Id, "Legacy LAN name");
        Console.WriteLine("PASS transfer name modes, fallback, Unicode, BLE limits and legacy LAN identities");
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
        var phone = new QuickIdentity(true, "我的手机");
        var section = new byte[] { 255, 255 }.Concat(AllianceRadio.NameData(phone)).ToArray();
        var peer = AllianceRadio.Parse(section, 25);
        Check(peer.Name == phone.Name && peer.Id == phone.Id.ToLowerInvariant() && peer.BleAddress == 25, "Alliance discovery");
        Check(AllianceRadio.Parse(new byte[29], 25) == null, "Unrelated service");
        using (var scanner = new AllianceRadio(phone))
        {
            var now = DateTime.UtcNow;
            var prefix = new byte[] { 0x0a, 0x01 }.Concat(Encoding.ASCII.GetBytes("A1B2C3")).ToArray();
            var suffix = new byte[29];
            suffix[0] = 0x34;
            suffix[1] = 0x12;
            Encoding.ASCII.GetBytes("D4E5F6A7B8").CopyTo(suffix, 2);
            Encoding.UTF8.GetBytes("OPPO Reno 10").CopyTo(suffix, 12);
            suffix[28] = 1;
            Check(scanner.ObserveAdvertisement(0x1234, true, new[] { prefix }, now) == null,
                "Alliance primary advertisement must wait for its scan response");
            var stock = scanner.ObserveAdvertisement(0x1234, false, new[] { suffix }, now.AddMilliseconds(150), true);
            Check(stock != null && stock.Alliance && stock.Name == "OPPO Reno 10" &&
                stock.Id == "A1B2C3D4E5F6A7B8" && stock.BleAddress == 0x1234 && stock.RandomAddress == true,
                "Split stock OPPO/vivo/OnePlus alliance advertisement");
            Check(scanner.ObserveAdvertisement(0x5678, true, new[] { prefix }, now) == null &&
                scanner.ObserveAdvertisement(0x5678, false, new[] { suffix }, now.AddSeconds(4)) == null,
                "Alliance fragments from different advertising windows must not be combined");
            Console.WriteLine("PASS Alliance split primary/scan-response BLE discovery and stale-fragment rejection");
        }
        using (var a = new AllianceRadio(phone))
        using (var b = new AllianceRadio(new QuickIdentity(false)))
        {
            var offer = new WifiOffer { Ssid = "DIRECT-CX-1234", Password = Guid.NewGuid().ToString("N"), Port = 34567 };
            var data = a.Encode(offer, "02:00:00:00:00:00", b.PublicKey);
            Check(!Encoding.UTF8.GetString(data).Contains(offer.Password), "Cleartext credential");
            var decoded = b.Decode(data);
            Check(decoded.Ssid == offer.Ssid && decoded.Password == offer.Password && decoded.Port == offer.Port, "GATT key agreement");
            var original = new WifiOffer { Ssid = "DIRECT-ab-CXDrop", Password = new string('a', 16), Port = 65535 };
            var previousLength = a.Encode(original, AllianceAdapter.GroupMac(null), b.PublicKey).Length;
            var compact = new WifiOffer { Ssid = DirectLink.AllianceSsid(), Password = DirectLink.AlliancePassword(), Port = 65535 };
            var payload = a.Encode(compact, AllianceAdapter.GroupMac(null), b.PublicKey);
            var actual = b.Decode(payload);
            Check(previousLength > 244 && payload.Length <= 244 && compact.Ssid.Length == 12 && compact.Password.Length == 12 && actual.Ssid == compact.Ssid &&
                actual.Password == compact.Password && actual.Port == compact.Port, "GATT single write: " + payload.Length);
            Console.WriteLine($"PASS Alliance encrypted invitation fits ATT MTU 247: {previousLength} -> {payload.Length} bytes");
        }
        Console.WriteLine("PASS Alliance BLE discovery and encrypted GATT Wi-Fi handoff");
        foreach (int mismatch in new[] { 1, 2, 0 })
        {
            var guest = new QuickDiscovery.GuestConnection();
            using (var listener = new StreamSocketListener())
            using (var client = new StreamSocket())
            using (var timeout = new CancellationTokenSource(5000))
            using (timeout.Token.Register(guest.Cancel))
            using (timeout.Token.CloseOnCancel(client))
            {
                var arrived = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                listener.ConnectionReceived += (s, e) => { guest.Connected(s, e); arrived.TrySetResult(true); };
                await listener.BindServiceNameAsync("");
                await client.ConnectAsync(new HostName("127.0.0.1"), listener.Information.LocalPort);
                Check(await Task.WhenAny(arrived.Task, guest.Socket) == arrived.Task && !guest.Socket.IsCompleted, "TCP before Wi-Fi lease");
                guest.Joined(mismatch == 1 ? "192.168.0.1" : "127.0.0.1", mismatch == 2 ? "192.168.0.7" : "127.0.0.1");
                if (mismatch == 0) (await guest.Socket).Dispose();
                else
                {
                    using (var input = client.InputStream.AsStreamForRead())
                        Check(await input.ReadAsync(new byte[1], 0, 1) == 0 && !guest.Socket.IsCompleted, "Incorrect Wi-Fi Direct endpoint accepted");
                }
                guest.Cancel();
            }
        }
        Console.WriteLine("PASS Alliance TCP before Wi-Fi lease and mismatched local/remote endpoints");
        var android = AndroidText("ack:0:versionNegotiation?{\"version\":1,\"threadLimit\":5}")
            .Concat(AndroidText("ack:1:sendRequest"))
            .Concat(AndroidText("action:99:status?{\"taskId\":\"123456\",\"type\":1,\"reason\":\"ok\",\"id\":\"123456\"}")).ToArray();
        var ack = new MemoryStream();
        var control = new AllianceWire(new MemoryStream(android), ack, false);
        Check(control.Wait("versionNegotiation", "0").GetNamedNumber("threadLimit") == 5 &&
            control.Wait("status").GetNamedNumber("type") == 1 && Encoding.UTF8.GetString(ack.ToArray().Skip(2).ToArray()) == "ack:99:status",
            "CatShare v1 control frames");
        Console.WriteLine("PASS Alliance Android-format version negotiation, empty ACK and save receipt");
        var body = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n3\r\nabc\r\n2;test=a\r\nde\r\n0\r\n\r\n");
        var output = new MemoryStream();
        new AllianceWire(new MemoryStream(body), Stream.Null, true).Download("test", "123", output, 5, n => { });
        Check(Encoding.ASCII.GetString(output.ToArray()) == "abcde", "Android chunked body");
        int before = Directory.GetFiles(inbox.Path).Length;
        using (var op = new CancellationTokenSource(10000))
        {
            var session = new AllianceSession(phone, op, (n, total) => { });
            string reportedStage = null;
            session.StageChanged = value => reportedStage = value;
            session.Stage = "连接测试阶段";
            Check(reportedStage == "连接测试阶段", "Alliance connection stage reporting");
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
                if (allow) await listener.BindServiceNameAsync("");
                else await listener.BindEndpointAsync(host, "");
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
