// Desktop harness for the production WinRT socket, framing, hashing and storage code.
using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CX_Drop.Nearby;
using Windows.Data.Json;
using Windows.Networking;
using Windows.Networking.Sockets;
using Windows.Storage;

internal static partial class NearbySmoke
{
    private static readonly NearbyPeer Pc = new NearbyPeer("192.168.5.12", true, true);
    private static readonly NearbyPeer Mobile = new NearbyPeer("192.168.5.11", false, false);
    private static StorageFolder staging, inbox;
    private static StorageFile[] files;
    private static byte[] bytes;
    private static void Check(bool value, string reason) { if (!value) throw new Exception(reason); }

    private static async Task Pair(Func<Stream, Stream, CancellationTokenSource, Task> send,
        Func<Stream, Stream, CancellationTokenSource, Task> receive)
    {
        using (var listener = new StreamSocketListener())
        using (var client = new StreamSocket())
        using (var a = new CancellationTokenSource(8000))
        using (var b = new CancellationTokenSource(8000))
        {
            var ready = new TaskCompletionSource<StreamSocket>();
            listener.ConnectionReceived += (_, e) => ready.TrySetResult(e.Socket);
            var host = new HostName("127.0.0.1");
            await listener.BindEndpointAsync(host, "");
            await client.ConnectAsync(host, listener.Information.LocalPort);
            using (var server = await ready.Task)
            using (a.Token.CloseOnCancel(client))
            using (b.Token.CloseOnCancel(server))
            {
                var receiving = receive(server.InputStream.AsStreamForRead(), server.OutputStream.AsStreamForWrite(), b);
                var sending = send(client.InputStream.AsStreamForRead(), client.OutputStream.AsStreamForWrite(), a);
                await Task.WhenAll(sending, receiving);
            }
        }
    }

    private static async Task Transfer(NearbyPeer from, NearbyPeer to, bool relay, bool consent, long limit)
    {
        bool success = consent && limit == 0;
        bool asked = false;
        long sent = 0, received = 0;
        int before = Directory.GetFiles(inbox.Path).Length;
        await Pair(async (input, output, op) =>
        {
            try
            {
                await NearbyProtocol.SendAsync(input, output, from, to, files, relay, (n, total) => sent = n, op);
                Check(success, "Unexpected send success");
            }
            catch (InvalidDataException ex)
            {
                Check(!success && ex.Message.Contains(limit > 0 ? "上限" : "拒绝"), ex.ToString());
            }
        }, async (input, output, op) =>
        {
            var batch = await NearbyProtocol.ReceiveAsync(input, output, to, from.Address, limit, (offer, ct) =>
            {
                Check(offer.Sender.Id == from.Id && offer.Sender.Address == from.Address, "Source identity");
                Check(offer.Relay == relay && offer.Total == bytes.Length, "Relay or size");
                Check(offer.Names.SequenceEqual(files.Select(f => f.Name)), "Names");
                Check(Directory.GetFiles(inbox.Path).Length == before && !Directory.EnumerateFileSystemEntries(staging.Path).Any(), "Wrote before approval");
                asked = true;
                return Task.FromResult(consent);
            }, staging, inbox, (n, total) => received = n, op);
            Check((batch != null) == success, "Receive status");
            if (!success) return;
            Check(batch.Files.Count == 2 && batch.Offer.Relay == relay, "Wrong batch for system share");
            Check(File.ReadAllBytes(batch.Files[0].Path).SequenceEqual(bytes), "Data mismatch");
            Check(new FileInfo(batch.Files[1].Path).Length == 0, "Empty file");
        });
        Check(asked == (limit == 0), "Consent or limit order");
        Check(sent == received && sent == (success ? bytes.Length : 0), "Transferred byte count");
        Check(Directory.GetFiles(inbox.Path).Length == before + (success ? 2 : 0), "Overwrite or partial publish");
        Check(!Directory.EnumerateFileSystemEntries(staging.Path).Any(), "Staging cleanup");
        Console.WriteLine("PASS " + (success ? (relay ? "mobile to PC, relay batch" : "PC to mobile") + ", Unicode names, collision, empty file" : limit > 0 ? "file limit" : "declined transfer"));
    }

    private static async Task Incomplete(string name, bool corrupt)
    {
        int before = Directory.GetFiles(inbox.Path).Length;
        bool invalidName = name.StartsWith("..");
        await Pair(async (input, output, op) =>
        {
            await NearbyProtocol.ReadPeerAsync(input, Pc.Address, op.Token);
            var offer = new JsonObject
            {
                ["from"] = Mobile.Describe(), ["relay"] = JsonValue.CreateBooleanValue(true),
                ["files"] = new JsonArray { new JsonObject { ["name"] = JsonValue.CreateStringValue(name), ["size"] = JsonValue.CreateNumberValue(5) } }
            };
            var data = Encoding.UTF8.GetBytes(offer.Stringify());
            await output.WriteAsync(BitConverter.GetBytes(data.Length), 0, 4);
            await output.WriteAsync(data, 0, data.Length);
            if (!invalidName) await output.WriteAsync(new byte[37], 0, corrupt ? 37 : 2);
            await output.FlushAsync();
            if (!invalidName && !corrupt) op.Cancel();
        }, async (input, output, op) =>
        {
            try
            {
                await NearbyProtocol.ReceiveAsync(input, output, Pc, Mobile.Address, 0, (offer, ct) =>
                {
                    Check(!invalidName, "An unsafe name reached the user");
                    return Task.FromResult(true);
                }, staging, inbox, (n, total) => { }, op);
                throw new Exception("Unexpected successful transfer");
            }
            catch (InvalidDataException ex) { Check(ex.Message.Contains(invalidName ? "文件名" : "校验"), ex.Message); }
            catch (Exception ex) when (!invalidName && !corrupt && (ex is IOException || ex is System.Runtime.InteropServices.COMException)) { }
        });
        Check(Directory.GetFiles(inbox.Path).Length == before && !Directory.EnumerateFileSystemEntries(staging.Path).Any(), "Left partial files");
        Console.WriteLine("PASS " + (invalidName ? "invalid name" : corrupt ? "corrupted data" : "disconnect") + " and cleanup");
    }

    private static async Task Discovery()
    {
        using (var rx = new DatagramSocket())
        using (var tx = new DatagramSocket())
        {
            var packet = new TaskCompletionSource<NearbyPeer>();
            rx.MessageReceived += (_, e) =>
            {
                try
                {
                    using (var reader = e.GetDataReader())
                    {
                        var json = JsonObject.Parse(reader.ReadString(reader.UnconsumedBufferLength));
                        Check(json.GetNamedBoolean("query"), "Missing discovery request flag");
                        packet.TrySetResult(NearbyPeer.Parse(json, e.RemoteAddress.CanonicalName));
                    }
                }
                catch (Exception ex) { packet.TrySetException(ex); }
            };
            var host = new HostName("127.0.0.1");
            await rx.BindEndpointAsync(host, "");
            var output = await tx.GetOutputStreamAsync(host, rx.Information.LocalPort);
            var json = Pc.Describe(true);
            json["address"] = JsonValue.CreateStringValue("192.168.1.88");
            var data = Encoding.UTF8.GetBytes(json.Stringify());
            await output.WriteAsync(System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.AsBuffer(data));
            Check(await Task.WhenAny(packet.Task, Task.Delay(3000)) == packet.Task, "UDP loopback timeout");
            var peer = await packet.Task;
            Check(peer.Id == Pc.Id && peer.Address == "127.0.0.1" && peer.CanRelay, "Discovery must use datagram source");
        }
        Console.WriteLine("PASS UDP discovery packet, relay flag, source address");
    }

    private sealed class ClosedSocket : IDisposable
    {
        internal int Attempts;
        public void Dispose() { Attempts++; throw new ObjectDisposedException("Radio disconnected"); }
    }

    private static void TestCancellation()
    {
        var socket = new ClosedSocket();
        using (var stop = new CancellationTokenSource())
        {
            bool notified = false;
            using (stop.Token.Register(() => notified = true))
            using (stop.Token.CloseOnCancel(socket)) stop.Cancel();
            Check(notified && socket.Attempts == 1, "A closed socket interrupted cancellation");
            using (stop.Token.CloseOnCancel(socket)) Check(socket.Attempts == 2, "Missed late registration");
        }
        Console.WriteLine("PASS transfer cleanup after radio disconnect and late cancellation registration");
    }

    private static async Task Run(string root)
    {
        TestCancellation();
        await Discovery();
        Check(NearbyNetwork.IsNeighbor("10.16.3.8", 23, "10.16.2.10"), "Local address rejected");
        foreach (var other in new[] { "10.16.4.9", "10.16.3.8", "127.0.0.1", "::1", "invalid", "10.16.3.1:2" })
            Check(!NearbyNetwork.IsNeighbor("10.16.3.8", 23, other), "Invalid neighbor " + other);
        Console.WriteLine("PASS on-link IPv4 filter");
        var folder = await StorageFolder.GetFolderFromPathAsync(root);
        staging = await folder.CreateFolderAsync("staging");
        inbox = await folder.CreateFolderAsync("inbox");
        bytes = new byte[3 * 1024 * 1024 + 19];
        new Random(44).NextBytes(bytes);
        files = new[] { await folder.CreateFileAsync("照片 你好.bin"), await folder.CreateFileAsync("empty.txt") };
        File.WriteAllBytes(files[0].Path, bytes);
        File.WriteAllText(Path.Combine(inbox.Path, files[0].Name), "original");
        await Pair(async (input, output, op) =>
        {
            var peer = await NearbyProtocol.ReadPeerAsync(input, Pc.Address, op.Token);
            Check(peer.Id == Pc.Id && peer.CanRelay, "Manual peer discovery");
            await NearbyProtocol.EndProbeAsync(output, op.Token);
        }, async (input, output, op) =>
        {
            var batch = await NearbyProtocol.ReceiveAsync(input, output, Pc, Mobile.Address, 0,
                (offer, ct) => { throw new Exception("Probe triggered a prompt"); }, staging, inbox, (n, total) => { }, op);
            Check(batch == null, "Probe created files");
        });
        Console.WriteLine("PASS manual connection");
        await Pair(async (input, output, op) =>
        {
            var stale = new NearbyPeer(Pc.Address, true, true);
            try
            {
                await NearbyProtocol.SendAsync(input, output, Mobile, stale, files, true, (n, total) => { }, op);
                throw new Exception("Unexpected stale destination acceptance");
            }
            catch (InvalidDataException ex) { Check(ex.Message.Contains("设备已变化"), ex.Message); }
            await NearbyProtocol.EndProbeAsync(output, op.Token);
        }, async (input, output, op) =>
        {
            await NearbyProtocol.ReceiveAsync(input, output, Pc, Mobile.Address, 0,
                (offer, ct) => { throw new Exception("Stale destination received file metadata"); }, staging, inbox, (n, total) => { }, op);
        });
        Console.WriteLine("PASS stale device rejected before file metadata");
        await Transfer(Mobile, Pc, true, true, 0);
        await Transfer(Pc, Mobile, false, true, 0);
        await Transfer(Mobile, Pc, false, false, 0);
        await Transfer(Mobile, Pc, false, true, 1024);
        await Incomplete("../outside.txt", false);
        await Incomplete("corrupt.bin", true);
        await Incomplete("interrupted.bin", false);
        await TestDirectAsync(folder);
        await TestShareTarget(folder);
        await TestQuickAsync();
        await TestAllianceAsync();
        await TestNearShare();
        await TestAirDrop();
        Check(File.ReadAllText(Path.Combine(inbox.Path, files[0].Name)) == "original", "Existing content overwritten");
    }

    public static int Main()
    {
        string id = "CXDropTest-" + Guid.NewGuid().ToString("N");
        string path = Path.GetFullPath(Path.Combine(Path.GetTempPath(), id));
        if (Directory.Exists(path)) return 1;
        Directory.CreateDirectory(path);
        try
        {
            var work = Run(path);
            if (!work.Wait(TimeSpan.FromSeconds(75))) throw new TimeoutException("Loopback tests timed out");
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex.GetBaseException()); return 1; }
        finally
        {
            if (Path.GetFileName(path) == id && Directory.GetParent(path).FullName == new DirectoryInfo(Path.GetTempPath()).FullName.TrimEnd('\\'))
                Directory.Delete(path, true);
        }
    }
}
