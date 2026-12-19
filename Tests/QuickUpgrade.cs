using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Windows.Networking;
using Windows.Networking.Sockets;
using CX_Drop.QuickShare;
using F = CX_Drop.QuickShare.QuickShareFrames;

internal static partial class NearbySmoke
{
    // Two independent Weave endpoints with 20-byte attributes and a real TCP
    // socket for the new transport. No radio, network change or device required.
    private static async Task UpgradePair(bool hostSends, bool deny = false)
    {
        using (var listener = new StreamSocketListener())
        using (var a = new CancellationTokenSource(15000))
        using (var b = new CancellationTokenSource(15000))
        {
            int controlBytes = 0, closed = 0;
            bool bothOnWifi = false, joined = false, approved = false;
            WeaveChannel left = null, right = null;
            left = new WeaveChannel((p, t) => { controlBytes += p.Length; right.Feed(p); return Task.CompletedTask; }, () => Interlocked.Increment(ref closed));
            right = new WeaveChannel((p, t) => { controlBytes += p.Length; left.Feed(p); return Task.CompletedTask; }, () => Interlocked.Increment(ref closed));
            await Task.WhenAll(left.Open(false, 60, a.Token), right.Open(true, 20, b.Token));
            var incoming = new TaskCompletionSource<StreamSocket>();
            listener.ConnectionReceived += (_, args) => incoming.TrySetResult(args.Socket);
            var loop = new HostName("127.0.0.1");
            await listener.BindEndpointAsync(loop, "");
            var alice = new QuickIdentity(true);
            var bob = new QuickIdentity(true);
            var send = new QuickSession(alice, left, a) { PeerId = bob.Id };
            var recv = new QuickSession(bob, right, b);
            var owner = hostSends ? send : recv;
            var guest = hostSends ? recv : send;
            var testPath = new WifiOffer { Ssid = "DIRECT-test", Password = "session-only", Gateway = "192.168.46.1", Frequency = 2412,
                Port = int.Parse(listener.Information.LocalPort), Medium = hostSends ? 8 : 3, Ack = true };
            owner.Host = async (name, pin, advertise, token) =>
            {
                await advertise(testPath);
                using (token.Register(() => incoming.TrySetCanceled())) return new SocketConnection(await incoming.Task);
            };
            guest.Join = async (offer, name, pin, token) =>
            {
                Check(offer.Ssid == testPath.Ssid && offer.Password == testPath.Password && offer.Gateway == testPath.Gateway &&
                    offer.Port == testPath.Port && offer.Frequency == 2412 && offer.Ack && pin == owner.Pin, "Wrong upgrade credentials");
                var socket = new StreamSocket();
                await socket.ConnectAsync(loop, offer.Port.ToString()).AsTask(token);
                joined = true;
                return new SocketConnection(socket);
            };
            if (!hostSends)
            {
                // The actual Windows receiver has both capabilities. An
                // Android initiator is allowed to wait for our offer first.
                recv.Join = (offer, name, pin, token) => throw new Exception("receiver should advertise its own path");
                send.Host = (name, pin, advertise, token) => throw new Exception("unexpected reverse upgrade request");
            }
            send.AllowSend = (name, pin, list) => { approved = name == bob.Name && pin == recv.Pin; return Task.FromResult(!deny && approved); };
            send.Progress = (n, size) => { if (n > 0) bothOnWifi = closed == 2 && joined && approved; };
            var folder = await inbox.CreateFolderAsync(deny ? "cancelledSend" : hostSends ? "directUpgrade" : "hotspotUpgrade");
            var receipt = recv.ReceiveAsync(staging, folder, 0, (name, pin, list) => Task.FromResult(pin == send.Pin));
            var sent = send.SendAsync(bob.Name, files);
            try { await Task.WhenAll(receipt, sent); }
            catch when (deny && sent.IsFaulted && sent.Exception.GetBaseException().Message.Contains("取消发送")) { }
            Check(closed == 2 && controlBytes < 16384 && joined && approved, "Incorrect Bluetooth data path");
            if (deny) Check(!bothOnWifi && !Directory.EnumerateFileSystemEntries(folder.Path).Any(), "Refused send wrote a file");
            else Check(bothOnWifi && send.Confirmed && File.ReadAllBytes(receipt.Result.Files[0].Path).SequenceEqual(bytes), "Wi-Fi transfer mismatch");
            Console.WriteLine("PASS Quick Share " + (deny ? "sender declines PIN" : hostSends ? "Weave to TCP (sender hosts)" : "Weave to TCP (receiver hosts)"));
        }
    }

    private static async Task QuickValidation()
    {
        // Format of an Android extended advertisement, with synthetic identity.
        byte[] ad = { 0x48, 0xfc, 0x9f, 0x5e, 0, 0, 0, 39, 0x23, 0xfc, 0x9f, 0x5e, 65, 66, 67, 68, 22,
            0x22, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 4, 84, 101, 115, 116, 1, 2, 3, 4, 5, 6, 0, 0, 0, 0 };
        var adv = BleWire.Parse(ad, 1);
        Check(adv.Name == "Test" && adv.Id == "ABCD" && adv.ClassicAddress == 0x010203040506, "extended advertisement");
        var me = new QuickIdentity(true);
        Check(BleWire.Parse(BleWire.Announcement(me), 9).Name == me.Name && BleWire.Slots(BleWire.Header().Skip(2).ToArray()) == 1, "FEF3 slot");
        // Interoperability fixture from Bada's BleAdvertisementHeaderTest (GPL-3.0-or-later).
        string header = "VSAUARACAAADAAo8Vu4sAAA";
        Check(BleWire.Slots(System.Text.Encoding.UTF8.GetBytes(header)) == 5 && BleWire.Slots(Convert.FromBase64String(header + "=")) == 5 &&
            BleWire.Slot(4).ToString() == "00000000-0000-3000-8000-000000000004", "stock GATT service discovery");
        Console.WriteLine("PASS Quick Share Android header in Base64URL and raw formats, five GATT slots");
        var encoded = new byte[] { 0x23, 65, 66, 67, 68, 0xfc, 0x9f, 0x5e, 0, 0, 0, 0, 0, 0, 0, 22 }.Concat(ad.Skip(17).Take(22)).ToArray();
        var classic = QuickClassic.Decode(ProtocolUtilities.Base64Url(encoded), "01:02:03:04:05:06");
        Check(classic.Name == "Test" && classic.Id == "ABCD" && classic.ClassicAddress == adv.ClassicAddress && classic.ViaBluetooth, "Classic discovery");
        encoded[16] |= 0x10;
        Check(QuickClassic.Decode(ProtocolUtilities.Base64Url(encoded), "01:02:03:04:05:06") == null, "hidden Classic endpoint");
        Console.WriteLine("PASS Quick Share Classic discovery and hidden-device filter");
        for (int i = 0; i < 47; i++) Check(BleWire.Parse(ad.Take(i).ToArray(), 3) == null, "Accepted incomplete advertisement");
        Action<Action> reject = f => { try { f(); } catch (InvalidDataException) { return; } throw new Exception("Invalid input accepted"); };
        var item = new QuickShareFileMetadata { Name = "a.bin", Size = 2, PayloadId = 101 };
        reject(() => QuickSession.CheckList(new[] { item, item }, 0));
        reject(() => QuickSession.CheckList(new[] { new QuickShareFileMetadata { Name = "../escape", Size = 15 } }, 0));
        reject(() => QuickSession.CheckList(new[] { new QuickShareFileMetadata { Name = "url", IsText = true } }, 0));
        reject(() => F.RequireControl(F.BuildFileChunk(1, 0, 0, new byte[0], true)));
        reject(() => new WifiOffer { Ssid = "WiFi", Password = "temporary", Medium = 3, Gateway = "127.0.0.1", Port = 1234 }.Validate());
        using (var bad = new WeaveChannel((p, ct) => Task.CompletedTask, () => { }))
        using (var deadline = new CancellationTokenSource(1000))
        {
            bad.Feed(new byte[] { 0x18, 0xfc, 0x9f, 0x5e });
            bad.Feed(new byte[] { 0x34, 0x00 });
            try { await bad.ReadFrameAsync(deadline.Token); throw new Exception("out-of-order fragment"); } catch (InvalidDataException) { }
        }
        Console.WriteLine("PASS Quick Share BLE advertisements, bad sequence, duplicate IDs, paths, links, zero-length FILE guard");
    }
}
