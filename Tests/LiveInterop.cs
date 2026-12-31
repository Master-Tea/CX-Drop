using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Windows.Networking;
using Windows.Networking.Sockets;
using Windows.Storage;
using CX_Drop.QuickShare;
using LiveDrop.Models;
using UpstreamSession = LiveDrop.Protocols.QuickShare.QuickShareSession;

internal static partial class NearbySmoke
{
    private static async Task TestInterop(bool outgoing)
    {
        LiveDrop.AppText.Lookup = key => key;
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
            var other = await ready.Task;
            var dest = await inbox.CreateFolderAsync(outgoing ? "LiveDrop" : "CXDrop");
            var identity = new QuickIdentity(true);
            string remotePin = null;
            var cx = new QuickSession(identity, new SocketConnection(outgoing ? client : other), a);
            if (outgoing)
            {
                var receive = UpstreamSession.ReceiveAsync(other, "LiveDrop", (peer, list) => Task.FromResult(list.Files.Count == 2),
                    _ => { }, _ => { }, b.Token, dest, pin => remotePin = pin);
                await Task.WhenAll(receive, cx.SendAsync("LiveDrop", files));
                Check(remotePin == cx.Pin && cx.Confirmed, "LiveDrop PIN or safe close");
            }
            else
            {
                var offer = new ShareOffer(new [] { new ShareFileDescriptor(files[0], "application/octet-stream", bytes.Length),
                    new ShareFileDescriptor(files[1], "application/octet-stream", 0) }, string.Empty);
                using (var source = new LiveDrop.Transports.SocketConnection(client))
                {
                    var receive = cx.ReceiveAsync(staging, dest, 0, (peer, pin, list) => Task.FromResult(list.Names.Length == 2));
                    var info = LiveDrop.Protocols.QuickShare.QuickShareFrames.BuildEndpointInfo("LiveDrop", 1);
                    await Task.WhenAll(receive, UpstreamSession.SendAsync(source, "LiveDrop", "ABCD", info, offer, null, b.Token));
                }
            }
            Check(File.ReadAllBytes(Path.Combine(dest.Path, files[0].Name)).SequenceEqual(bytes) && new FileInfo(Path.Combine(dest.Path, files[1].Name)).Length == 0, "Interop file mismatch");
            Console.WriteLine("PASS Quick Share " + (outgoing ? "CX Drop -> LiveDrop" : "LiveDrop -> CX Drop") + " Chinese filename, binary and empty file");
        }
    }
}
