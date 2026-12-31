using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using CX_Drop.Nearby;
using CX_Drop.QuickShare;
using Windows.Networking;
using Windows.Networking.Sockets;

internal static partial class NearbySmoke
{
    private static async Task TestNativePresence(CancellationToken token)
    {
        var response = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        using (var udp = new DatagramSocket())
        using (token.Register(() => response.TrySetCanceled()))
        {
            udp.MessageReceived += (sender, args) =>
            {
                try
                {
                    if (args.RemotePort != "5050" || args.RemoteAddress.CanonicalName != "127.0.0.1") return;
                    using (var reader = args.GetDataReader())
                    {
                        var reply = new byte[reader.UnconsumedBufferLength];
                        reader.ReadBytes(reply);
                        response.TrySetResult(reply);
                    }
                }
                catch (Exception ex) { response.TrySetException(ex); }
            };
            await udp.BindServiceNameAsync("").AsTask(token);
            var output = await udp.GetOutputStreamAsync(new HostName("127.0.0.1"), "5050").AsTask(token);
            await output.WriteAsync(NearShareDiscovery.PresenceQuery().AsBuffer()).AsTask(token);
            var peer = NearShareDiscovery.Presence(await response.Task, "127.0.0.1");
            Check(peer != null && peer.Windows && !peer.ViaBluetooth && peer.Port == 5040, "Native PC presence");
            Console.WriteLine("PASS native Windows UDP presence via ephemeral source port");
        }
    }

    private static async Task TestNearShare()
    {
        var beacon = new byte[] { 1, 9, 0x21, 10, 6, 5, 4, 3, 2, 1, 80, 67 };
        var pc = NearShareDiscovery.Beacon(beacon);
        Check(pc.Windows && pc.Name == "PC" && pc.ClassicAddress == 0x010203040506, "CDP Bluetooth address");
        beacon[3] = 6;
        Check(NearShareDiscovery.Beacon(beacon) == null, "Same account only");
        beacon[3] = 10;
        beacon[2] = 0x20;
        Check(NearShareDiscovery.Beacon(beacon) == null, "Private Windows beacon");
        var body = new CdpWriter().Byte(1).U16(1).U16(15).Text("电脑").Raw(new byte[36]).ToArray();
        var packet = new CdpWriter().Raw(new CdpFrame { Type = 1 }.Header(body.Length)).Raw(body).ToArray();
        var lan = NearShareDiscovery.Presence(packet, "192.168.1.2");
        Check(lan.Windows && lan.Name == "电脑" && lan.Port == 5040, "CDP presence");
        byte[] WithTail(params byte[] tail) => new CdpWriter().Raw(new CdpFrame { Type = 1 }.Header(body.Length + tail.Length))
            .Raw(body).Raw(tail).ToArray();
        Check(NearShareDiscovery.Presence(WithTail(10), lan.Address)?.Name == lan.Name &&
            NearShareDiscovery.Presence(WithTail(6), lan.Address) == null &&
            NearShareDiscovery.Presence(WithTail(10, 0), lan.Address) == null, "Windows UDP status and trailing bytes");
        Console.WriteLine("PASS Windows public BLE, private beacon filter and LAN presence");
        Check(NearShareDiscovery.Broadcast("10.16.2.5", 23) == "10.16.3.255" &&
            NearShareDiscovery.Broadcast("192.168.4.99", 26) == "192.168.4.127" &&
            NearShareDiscovery.IsLanPeer("10.16.2.5", 23, "10.16.3.5"), "CDP directed broadcast");
        foreach (var address in new[] { "10.16.3.255", "10.16.2.5", "10.16.2.0", "10.16.4.1", "127.0.0.1", "10.16.2.9:1", "::1" })
            Check(!NearShareDiscovery.IsLanPeer("10.16.2.5", 23, address), "Manual CDP accepted " + address);
        Check(NearShareDiscovery.Unreachable(new IOException("wrapper", new IOException("network", unchecked((int)0x80072743)))) &&
            !NearShareDiscovery.Unreachable(new IOException("refused", unchecked((int)0x8007274D))), "Windows connection retry scope");
        Console.WriteLine("PASS Windows subnet broadcast, manual destination checks and route errors");
        var handshake = new NearShareValues { ["SelectedPlatformVersion"] = 1u, ["VersionHandShakeResult"] = 1u };
        foreach (var id in new uint[] { 0, 2 }) NearShareSender.ValidateHandshake(new CdpReader(handshake.Encode(id)));
        foreach (var invalid in new[] { "VersionHandShakeResult", "SelectedPlatformVersion" })
        {
            handshake[invalid] = 0u;
            try { NearShareSender.ValidateHandshake(new CdpReader(handshake.Encode(2))); throw new Exception("Invalid handshake passed"); }
            catch (InvalidDataException) { }
            handshake[invalid] = 1u;
        }
        Console.WriteLine("PASS NearShare Windows reply ID 2, independent ID 0 and version/result checks");
        var peers = new System.Collections.Generic.List<QuickPeer>();
        var android = new QuickPeer { Id = lan.Id, Name = lan.Name, Address = lan.Address };
        AndroidDiscovery.Observe(peers, android);
        AndroidDiscovery.Observe(peers, lan);
        AndroidDiscovery.Observe(peers, NearShareDiscovery.Presence(packet, lan.Address));
        AndroidDiscovery.Observe(peers, NearShareDiscovery.Presence(packet, "192.168.1.3"));
        Check(peers.Count == 3 && peers.Contains(android) && peers.Contains(lan), "Same name across protocols or computers");
        foreach (var setting in new[] { 0, 1, 2 })
        using (var picker = new AndroidDiscovery(null, true, new AndroidOptions(setting, 0), "测试手机"))
        {
            Check(picker.Available(pc), "Android option suppressed Windows discovery");
            var chosen = picker.Choose(pc);
            Check(picker.Owns(chosen) && chosen.Local.Name == "测试手机" && !picker.Available(android) && !picker.Available(true) &&
                picker.Choose(lan) == null, "Only one Windows or Android route may claim the selection");
        }
        Console.WriteLine("PASS Windows same-name routing, repeated advertisements and Android protocol settings");
        var sizes = new long[] { 0, 2000000 };
        var offsets = new long[] { -1, 1800000 };
        NearShareSender.ValidateRange(sizes, offsets, 1, 1800000, 200000);
        foreach (var range in new[] { new[] { 0, 0, 0 }, new[] { 1, 1800000, 200001 }, new[] { 2, 0, 1 },
            new[] { 1, 0, 1 }, new[] { 1, 1800000, 0 }, new[] { 1, 1800001, 1 } })
        {
            try { NearShareSender.ValidateRange(sizes, offsets, range[0], range[1], range[2]); throw new Exception("Invalid file range accepted"); }
            catch (InvalidDataException) { }
        }
        Console.WriteLine("PASS NearShare file range, duplicate and empty file request limits");
        using (var a = new CdpSecurity())
        using (var b = new CdpSecurity())
        {
            a.Agree(new CdpReader(b.Hello(true, 16384).Skip(3).ToArray()));
            b.Agree(new CdpReader(a.Hello(false, 16384).Skip(3).ToArray()), true);
            b.Verify(new CdpReader(a.Authentication(2).Skip(3).ToArray()));
            var signature = a.Authentication(2).Skip(3).ToArray();
            signature[signature.Length - 1] ^= 1;
            try { b.Verify(new CdpReader(signature)); throw new Exception("Bad signature accepted"); } catch (InvalidDataException) { }
            var record = a.Protect(new CdpFrame { Type = 4, Session = 123, Sequence = 1 }, bytes, 0, 16384);
            var plain = CdpFrame.Parse(record.ToArray(), b).Body;
            Check(plain.Raw(plain.Left).SequenceEqual(bytes.Take(16384)), "CDP encrypted payload");
            record[56] ^= 1;
            try { CdpFrame.Parse(record, b); throw new Exception("Bad MAC accepted"); } catch (InvalidDataException) { }
            // Native Windows sends a transport status before requesting the first blob.
            using (var timeout = new CancellationTokenSource(5000))
            using (var stream = new MemoryStream())
            {
                var sender = new NearShareSender("Test", timeout, (n, total) => { }, s => { });
                var input = new CdpWire(stream, Stream.Null, timeout.Token) { Security = b };
                void Frame(byte type, uint seq, byte[] data)
                {
                    var frame = new CdpFrame { Type = type, Sequence = seq, Session = input.Session | 0x80000000UL, Channel = 24 };
                    var packetBytes = a.Protect(frame, data, 0, data.Length);
                    stream.Write(packetBytes, 0, packetBytes.Length);
                }
                Frame(6, 5, new byte[4]);
                Frame(4, 6, new NearShareValues { ["ControlMessage"] = NearShareValues.Fetch, ["ContentId"] = 0u,
                    ["BlobPosition"] = 0UL, ["BlobSize"] = 102400u }.Encode(12));
                Frame(6, 7, new byte[3]);
                stream.Position = 0;
                var next = await sender.Next(input, 4);
                var fetch = NearShareValues.Read(next.Body, out var requestId);
                Check(next.Channel == 24 && next.Sequence == 6 && requestId == 12 && fetch.Get<uint>("ControlMessage") == NearShareValues.Fetch,
                    "Reliability response interrupted Windows file request");
                try { await sender.Next(input, 4); throw new Exception("Malformed reliability response accepted"); }
                catch (InvalidDataException) { }
                Console.WriteLine("PASS native Windows reliability response before first file request and invalid status length");
            }
            using (var stream = new MemoryStream())
            {
                var wire = new CdpWire(Stream.Null, stream, new CancellationToken(true)) { Security = a };
                await wire.CancelTransfer(23);
                var cancel = CdpFrame.Parse(stream.ToArray(), b);
                Check(cancel.Channel == 23 && NearShareValues.Read(cancel.Body, out var messageId).Get<uint>("ControlMessage") == NearShareValues.Cancel &&
                    messageId == 11, "Missing cancellation on active transfer");
            }
        }
        Console.WriteLine("PASS MS-CDP encrypted fragment, invalid signature and MAC rejection, local cancellation");
        if (Environment.GetEnvironmentVariable("CX_NEARSHARE_NATIVE") == "send-test-file")
        using (var timeout = new CancellationTokenSource(15000))
        using (var socket = new StreamSocket())
        using (timeout.Token.CloseOnCancel(socket))
        {
            var file = await staging.CreateFileAsync("CX-Drop-Test-" + Guid.NewGuid().ToString("N").Substring(0, 8) + ".bin");
            File.WriteAllBytes(file.Path, bytes);
            Console.WriteLine("Native test offer: " + file.Name);
            using (var hash = System.Security.Cryptography.SHA256.Create())
                Console.WriteLine("SHA256: " + BitConverter.ToString(hash.ComputeHash(bytes)).Replace("-", ""));
            await socket.ConnectAsync(new HostName("127.0.0.1"), "5040").AsTask(timeout.Token);
            long sent = 0;
            var sender = new NearShareSender("CX Drop Test", timeout, (n, total) => sent = n, Console.WriteLine);
            await sender.Prepare(new[] { file });
            await sender.Transfer(socket.InputStream.AsStreamForRead(), socket.OutputStream.AsStreamForWrite(), null);
            Check(sent == bytes.Length, "Native transfer length");
            Console.WriteLine("PASS native Windows file transfer with completion receipt");
        }
        if (Environment.GetEnvironmentVariable("CX_NEARSHARE_NATIVE") == "1")
        using (var timeout = new CancellationTokenSource(10000))
        using (var socket = new StreamSocket())
        using (timeout.Token.CloseOnCancel(socket))
        using (var security = new CdpSecurity())
        {
            // Optional Windows interoperability check: no StartTransfer, file list or upload.
            await TestNativePresence(timeout.Token);
            await socket.ConnectAsync(new HostName("127.0.0.1"), "5040").AsTask(timeout.Token);
            var sender = new NearShareSender("CX Drop Test", timeout, (n, total) => { }, Console.WriteLine);
            var channel = await sender.OpenSession(socket.InputStream.AsStreamForRead(), socket.OutputStream.AsStreamForWrite(), null, security);
            Check(channel != 0, "Native NearShare channel");
            Console.WriteLine("PASS native Windows NearShare loopback channel (no file offer)");
        }
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CX_NEARSHARE_ROOT"))) return;
        var extra = await staging.CreateFileAsync("second.bin");
        File.WriteAllBytes(extra.Path, new byte[] { 0, 1, 2, 254, 255 });
        foreach (var mode in new[] { "single", "multi", "decline" })
        using (var peer = Process.Start(new ProcessStartInfo(@"NearSharePeer\bin\Debug\net9.0\NearSharePeer.exe", mode) { UseShellExecute = false, RedirectStandardOutput = true }))
        using (var timeout = new CancellationTokenSource(20000))
        using (var socket = new StreamSocket())
        using (timeout.Token.CloseOnCancel(socket))
        {
            try
            {
                var port = await peer.StandardOutput.ReadLineAsync();
                Check(ushort.TryParse(port, out var number) && number != 0, "Independent NearShare receiver failed to start");
                await socket.ConnectAsync(new HostName("127.0.0.1"), port);
                long sent = 0;
                var sender = new NearShareSender("测试手机", timeout, (n, total) => sent = n, s => { });
                await sender.Prepare(mode == "single" ? files.Take(1).ToArray() : files.Concat(new[] { extra }).ToArray());
                try
                {
                    await sender.Transfer(socket.InputStream.AsStreamForRead(), socket.OutputStream.AsStreamForWrite(), mode == "single" ? null : "Windows Test");
                    Check(mode != "decline", "Declined transfer was reported as successful");
                }
                catch (IOException ex) when (mode == "decline" && ex.Message.Contains("拒绝")) { }
                catch { Console.Error.WriteLine("Windows sender stage: " + sender.Stage); throw; }
                Check(sent == (mode == "decline" ? 0 : bytes.Length + (mode == "multi" ? 5 : 0)) &&
                    peer.WaitForExit(5000) && peer.ExitCode == 0, "Independent NearShare receiver");
                Console.WriteLine("PASS NearShare independent receiver (nearby-sharing/android v1.9.5): " + mode);
            }
            finally { if (!peer.HasExited) peer.Kill(); }
        }
    }
}
