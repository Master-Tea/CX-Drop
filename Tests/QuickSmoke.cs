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
    private static async Task QuickPair(bool accept, long limit, bool cancel = false)
    {
        using (var listener = new StreamSocketListener())
        using (var client = new StreamSocket())
        using (var a = new CancellationTokenSource(12000))
        using (var b = new CancellationTokenSource(12000))
        {
            var ready = new TaskCompletionSource<StreamSocket>();
            listener.ConnectionReceived += (_, e) => ready.TrySetResult(e.Socket);
            var host = new HostName("127.0.0.1");
            await listener.BindEndpointAsync(host, "");
            await client.ConnectAsync(host, listener.Information.LocalPort);
            var from = new QuickIdentity(true);
            var to = new QuickIdentity(false);
            var send = new QuickSession(from, new SocketConnection(client), a);
            var recv = new QuickSession(to, new SocketConnection(await ready.Task), b);
            int before = Directory.GetFiles(inbox.Path).Length;
            bool asked = false;
            string seenPin = null;
            if (cancel) recv.Progress = (n, size) => { if (n > 0 && n < size) b.Cancel(); };
            var receiving = recv.ReceiveAsync(staging, inbox, limit, (name, pin, offer) =>
            {
                Check(name == from.Name && offer.Names.SequenceEqual(files.Select(f => f.Name)) && offer.Total == bytes.Length, "bad Quick Share introduction");
                seenPin = pin;
                asked = true;
                return Task.FromResult(accept);
            });
            var sending = send.SendAsync(to.Name, files);
            try { await Task.WhenAll(receiving, sending); }
            catch when (cancel || !accept || limit > 0) { }
            if (cancel) Check(b.IsCancellationRequested && receiving.Status != TaskStatus.RanToCompletion, "mid-stream cancel");
            else if (!accept || limit > 0)
            {
                Check(sending.IsFaulted && sending.Exception.GetBaseException().Message.Contains("拒绝"), "expected sharing rejection");
                Check(asked == (limit == 0), "must check limit before consent");
            }
            else
            {
                var result = (await receiving).Files;
                Check(send.Confirmed && seenPin.Length == 4 && send.Pin == seenPin && recv.Pin == seenPin, "Quick Share PIN / safe close");
                Check(result.Count == 2 && File.ReadAllBytes(result[0].Path).SequenceEqual(bytes) && new FileInfo(result[1].Path).Length == 0, "Quick Share data mismatch");
            }
            Check(Directory.GetFiles(inbox.Path).Length == before + (accept && limit == 0 && !cancel ? 2 : 0), "unexpected file visibility");
            Check(!Directory.EnumerateFileSystemEntries(staging.Path).Any(), "temporary files retained");
            Console.WriteLine("PASS Quick Share " + (cancel ? "cancel halfway" : limit > 0 ? "size limit" : !accept ? "decline" : "PIN, binary + empty, collision, safe disconnect"));
        }
    }

    private static async Task TestQuickAsync()
    {
        var here = new QuickIdentity(true);
        var service = MdnsCodec.QuickShareService;
        var announce = MdnsCodec.BuildAnnouncement(service, here.Instance, "cx.local.", "192.168.45.1", 33456, here.Info);
        var parsed = MdnsCodec.Parse(announce, service).Single();
        Check(QuickIdentity.InstanceId(parsed.InstanceName) == here.Id && parsed.DisplayName == here.Name && parsed.Port == 33456, "Quick Share DNS-SD");
        var macInfo = F.BuildEndpointInfo("MacBook-Air", 3);
        var macAnnounce = MdnsCodec.BuildAnnouncement(service, "IwABAgMErJ9eAAAA", "mac.local.", "192.168.45.2", 33457, macInfo);
        var macRecord = MdnsCodec.Parse(macAnnounce, service).Single();
        var macPeer = new QuickPeer { Name = macRecord.DisplayName, Address = macRecord.Address, Mac = MdnsCodec.EndpointDeviceType(macRecord.EndpointInfo) == 3 };
        Check(macPeer.Mac && macPeer.Route.StartsWith("Mac · AirBridge / Quick Share", StringComparison.Ordinal), "Mac Quick Share device type");
        bool denied = false;
        try { F.RequireControl(F.BuildFileChunk(42, 1, 0, new byte[] { 1 }, true)); } catch (InvalidDataException) { denied = true; }
        Check(denied, "Bluetooth file route was allowed");
        F.RequireControl(F.Upgrade(F.Request));
        Console.WriteLine("PASS Quick Share DNS-SD and Bluetooth file guard");
        await QuickPair(true, 0);
        await QuickPair(false, 0);
        await QuickPair(true, 42);
        await QuickPair(true, 0, true);
        await QuickValidation();
        await AndroidInbound(false);
        await AndroidInbound(true);
        await UpgradePair(true);
        await UpgradePair(false);
        await UpgradePair(false, true);
#if LIVE_INTEROP
        await TestInterop(true);
        await TestInterop(false);
#endif
    }
}
