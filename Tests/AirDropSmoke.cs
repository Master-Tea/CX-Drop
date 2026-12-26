using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CX_Drop.Nearby;
using CX_Drop.QuickShare;
using Windows.Networking;
using Windows.Networking.Sockets;

internal static partial class NearbySmoke
{
    private static async Task TestAirDrop()
    {
        var data = MdnsCodec.BuildAnnouncement(MdnsCodec.AirDropService, "0123456789ab", "mac.local.", "192.168.1.3", 8771, null);
        var record = MdnsCodec.Parse(data, MdnsCodec.AirDropService).Single();
        Check(record.Port == 8771 && record.EndpointInfo == null && MdnsCodec.IsUsablePeerAnnouncement(record, "192.168.1.3") &&
            !MdnsCodec.IsUsablePeerAnnouncement(record, "192.168.1.4") && !MdnsCodec.Parse(data, MdnsCodec.QuickShareService).Any(), "AirDrop mDNS");
        var peer = new QuickPeer { Id = record.Address, Address = record.Address, Port = record.Port, Name = "Mac", AirDrop = new AirDropEndpoint(null, null) };
        var android = new QuickPeer { Id = peer.Id, Name = peer.Name, Address = peer.Address, Port = peer.Port };
        var peers = new List<QuickPeer>();
        AndroidDiscovery.Observe(peers, android);
        AndroidDiscovery.Observe(peers, peer);
        AndroidDiscovery.Observe(peers, peer);
        Check(peers.Count == 2 && peer.Route.Contains("AirDrop"), "AirDrop picker collision");
        foreach (var mode in new[] { 0, 1, 2 })
        using (var picker = new AndroidDiscovery(null, true, new AndroidOptions(mode, 0)))
        {
            Check(picker.Available(peer) && picker.Owns(picker.Choose(peer)) && !picker.Available(android) &&
                !picker.Available(new QuickPeer { Windows = true }) && picker.Choose(peer) == null, "AirDrop selection");
        }
        Console.WriteLine("PASS AirDrop mDNS without Quick Share TXT, source check, same-name routing and single selection");
        var plist = AirDropPlist.Encode(new Dictionary<string, object> { ["ReceiverComputerName"] = "测试\u202e Mac", ["Files"] = new object[] { false, 0L } });
        Check(AirDropPlist.ReceiverName(plist) == "测试 Mac", "AirDrop Unicode device name");
        plist[plist.Length - 9] = 255;
        try { AirDropPlist.ReceiverName(plist); throw new Exception("Invalid plist root accepted"); } catch (InvalidDataException) { }
        byte[] Read(string response) => new AirDropHttp(new MemoryStream(Encoding.ASCII.GetBytes("HTTP/1.1 " + response)), "test").Response();
        Check(Encoding.ASCII.GetString(Read("200 OK\r\nTransfer-Encoding: chunked\r\n\r\n2\r\nab\r\n1\r\nc\r\n0\r\n\r\n")) == "abc", "AirDrop HTTP chunking");
        foreach (string response in new[] { "200 OK\r\nContent-Length: 999999\r\n\r\n", "200 OK\r\nContent-Length: 0\r\nTransfer-Encoding: chunked\r\n\r\n" })
            try { Read(response); throw new Exception("Invalid AirDrop response accepted"); } catch (InvalidDataException) { }
        try { Read("200 OK\r\nContent-Length: 2\r\n\r\nX"); throw new Exception("Missing AirDrop response bytes"); } catch (EndOfStreamException) { }
        Console.WriteLine("PASS AirDrop binary plist, bounded HTTP responses, chunked and interrupted reads");
        using (var op = new CancellationTokenSource())
        {
            var sender = new AirDropSender("Test", op, (n, total) => { }, s => { });
            try { await sender.Prepare(new[] { files[0], files[0] }); throw new Exception("Duplicate archive path"); } catch (InvalidDataException) { }
            op.Cancel();
            try { await sender.Prepare(files); throw new Exception("Cancelled AirDrop preparation succeeded"); } catch (OperationCanceledException) { }
        }
        Console.WriteLine("PASS AirDrop duplicate path guard and cancellation");
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CX_AIRDROP_ROOT"))) return;
        foreach (var mode in new[] { "single", "multi", "decline", "changed" }) await AirDropInterop(mode);
    }

    private static async Task AirDropInterop(string mode)
    {
        var dest = await staging.CreateFolderAsync("air-" + mode);
        string python = Environment.GetEnvironmentVariable("CX_PYTHON") ?? "python";
        using (var receiver = Process.Start(new ProcessStartInfo(python, "-B AirDropPeer.py " + mode + " \"" + dest.Path + "\"")
            { UseShellExecute = false, RedirectStandardOutput = true }))
        using (var timeout = new CancellationTokenSource(15000))
        {
            try
            {
                string port = await receiver.StandardOutput.ReadLineAsync();
                Check(ushort.TryParse(port, out var number) && number > 0, "AirDrop peer startup");
                var peer = new QuickPeer { AirDrop = new AirDropEndpoint(new AllianceTls(), null) };
                async Task Connect(Action<AirDropHttp> action)
                {
                    using (var socket = new StreamSocket())
                    using (timeout.Token.CloseOnCancel(socket))
                    {
                        await socket.ConnectAsync(new HostName("127.0.0.1"), port).AsTask(timeout.Token);
                        action(peer.AirDrop.Handshake(socket));
                    }
                }
                await Connect(http => peer.Name = AirDropSender.Discover(http));
                Check(peer.Name == "测试 Mac", "AirDrop Discover");
                long sent = 0;
                var sender = new AirDropSender("测试手机", timeout, (n, total) => sent = n, s => { });
                await sender.Prepare(mode == "multi" ? files : files.Take(1).ToArray());
                bool accept = mode == "multi" || mode == "single";
                try { await Connect(http => sender.Transfer(peer, http)); Check(accept, "AirDrop false success"); }
                catch (IOException ex) when (mode == "decline" && ex.Message.Contains("拒绝") || mode == "changed" && ex.Message.Contains("证书")) { }
                Check(receiver.WaitForExit(5000) && receiver.ExitCode == 0, "Independent receiver verification");
                Check(sent == (accept ? bytes.Length : 0), "AirDrop progress");
                if (accept) Check(File.ReadAllBytes(Path.Combine(dest.Path, files[0].Name)).SequenceEqual(bytes), "AirDrop data");
                if (mode == "multi") Check(new FileInfo(Path.Combine(dest.Path, files[1].Name)).Length == 0, "AirDrop empty file");
                Console.WriteLine("PASS independent AirDrop TLS, Discover, Ask, DVZip / CPIO: " + mode);
            }
            finally { if (!receiver.HasExited) receiver.Kill(); }
        }
    }
}
