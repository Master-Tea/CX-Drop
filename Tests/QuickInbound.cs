using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Windows.Networking;
using Windows.Networking.Sockets;
using CX_Drop.QuickShare;
using F = CX_Drop.QuickShare.QuickShareFrames;

internal static partial class NearbySmoke
{
    // Play the sender independently of QuickSession.SendAsync. Protocol fixtures
    // below use Google's wire_format.proto and offline_wire_formats.proto.
    private static async Task AndroidInbound(bool wrongId)
    {
        using (var listener = new StreamSocketListener())
        using (var timeout = new CancellationTokenSource(9000))
        using (var android = new StreamSocket())
        {
            var ct = timeout.Token;
            var accepted = new TaskCompletionSource<StreamSocket>();
            listener.ConnectionReceived += (_, args) => accepted.TrySetResult(args.Socket);
            var loop = new HostName("127.0.0.1");
            await listener.BindEndpointAsync(loop, "");
            if (!wrongId)
            {
                using (var probe = new StreamSocket()) await probe.ConnectAsync(loop, listener.Information.LocalPort);
                using (var socket = new SocketConnection(await accepted.Task))
                {
                    try { await socket.HasRequestAsync(ct); throw new Exception("empty probe consumed receiver"); }
                    catch (EndOfStreamException) { }
                }
                accepted = new TaskCompletionSource<StreamSocket>();
            }
            await android.ConnectAsync(loop, listener.Information.LocalPort);
            using (var source = new SocketConnection(android))
            using (var destination = new SocketConnection(await accepted.Task))
            {
                var server = new QuickSession(new QuickIdentity(true), destination, timeout);
                var prompt = new TaskCompletionSource<bool>();
                var decision = new TaskCompletionSource<bool>();
                var folder = await inbox.CreateFolderAsync(wrongId ? "wrongId" : "phone");
                await source.WriteFrameAsync(F.BuildConnectionRequest("TEST", "", F.BuildEndpointInfo("Android", 1)), ct);
                Check(await destination.HasRequestAsync(ct), "first frame was lost");
                var transfer = server.ReceiveAsync(staging, folder, 1024, (name, code, offer) =>
                {
                    prompt.TrySetResult(name == "Android" && offer.Names.Single() == "a.jpg" && offer.Total == 3);
                    return decision.Task;
                });
                var key = P256KeyAgreement.Create();
                var finish = F.BuildClientFinish(key.ExportGenericPublicKey());
                byte[] init;
                using (var hash = SHA512.Create()) init = F.BuildClientInit(Guid.NewGuid().ToByteArray().Concat(Guid.NewGuid().ToByteArray()).ToArray(), hash.ComputeHash(finish));
                await source.WriteFrameAsync(init, ct);
                var response = await source.ReadFrameAsync(ct);
                byte[] auth;
                var session = QuickShareCrypto.Create(key.ComputeSharedSecretHash(F.ServerKey(F.ParseUkey(response).Data)), init, response, false, out auth);
                await source.WriteFrameAsync(finish, ct);
                await source.WriteFrameAsync(F.BuildConnectionAccept(), ct);
                Check(F.IsAcceptedConnection(await source.ReadFrameAsync(ct)), "connection rejected");
                Task Send(byte[] frame) => session.SendOfflineAsync(source, frame, ct);
                async Task<byte[]> Read() => session.DecryptOffline(await source.ReadFrameAsync(ct));
                async Task Control(int id, byte[] body)
                {
                    await Send(F.BuildPayloadChunk(id, 1, body.Length, 0, body, false));
                    await Send(F.BuildPayloadChunk(id, 1, body.Length, body.Length, new byte[0], true));
                }
                async Task<byte[]> Reply()
                {
                    var head = F.ParsePayloadChunk(await Read());
                    var tail = F.ParsePayloadChunk(await Read());
                    Check(tail.Last && head.PayloadId == tail.PayloadId && head.Body.Length == tail.Offset, "bad control reply");
                    return head.Body;
                }
                Check(F.ReadOfflineFrameType(await Reply()) == 3, "expected paired key");
                await Control(10, F.BuildPairedKeyEncryption());
                Check(F.ReadOfflineFrameType(await Reply()) == 4, "expected paired key result");
                await Control(11, F.BuildPairedKeyResult());
                // Legacy payload ACK, then deprecated CERTIFICATE_INFO, then
                // file "a.jpg", payload=42, size=3, attachment=77, hash=85.
                await Send(new byte[] {8,1,18,10,8,3,34,6,8,2,34,2,8,3});
                await Control(12, new byte[] {8,1,18,4,8,5,50,0});
                await Control(13, new byte[] {8,1,18,21,8,1,18,17,10,15,10,5,97,46,106,112,103,24,42,32,3,48,77,64,85});
                Check(await Task.WhenAny(prompt.Task, transfer) == prompt.Task && await prompt.Task, "introduction failed: " + transfer.Exception);
                await Send(F.BuildKeepAlive(false, 21));
                var alive = await Read();
                Check(F.IsKeepAliveAcknowledgement(alive) && F.ReadKeepAliveSequence(alive) == 21, "consent blocked keepalive");
                Check(!Directory.EnumerateFileSystemEntries(folder.Path).Any(), "file existed before acceptance");
                decision.SetResult(true);
                var reply = await Reply();
                // ACCEPT with attachment_details[85] = FILE, existing size zero,
                // attachment_hash_payloads[85] = [{id: 42, size: 3}].
                byte[] expected = {8,1,18,30,8,2,26,26,8,1,18,22,8,85,18,18,8,1,18,14,8,0,18,10,8,85,18,6,10,4,8,42,24,3};
                Check(reply.SequenceEqual(expected), "Unexpected ACCEPT " + BitConverter.ToString(reply));
                // File chunks can omit the optional total_size. A known alias
                // must stay bound to the same approved file throughout.
                await Send(new byte[] {8,1,18,17,8,3,34,13,8,1,18,4,8,77,16,2,26,3,26,1,65});
                await Send(new byte[] {8,1,18,10,8,10,90,6,8,1,16,77,32,1});
                Check((await Read()).SequenceEqual(new byte[] {8,1,18,12,8,10,90,8,8,2,16,77,24,1,32,1}), "resume index");
                await Send(F.BuildFileChunk(wrongId ? 42 : 77, -1, 1, new byte[] {66,67}, false));
                if (wrongId)
                {
                    try { await transfer; throw new Exception("accepted changed id"); } catch (InvalidDataException) { }
                    Check(!Directory.EnumerateFileSystemEntries(folder.Path).Any() && !Directory.EnumerateFileSystemEntries(staging.Path).Any(), "partial files retained");
                    Console.WriteLine("PASS Android inbound: reject identity change after first chunk, remove partial file");
                    return;
                }
                await Send(F.BuildFileChunk(77, 0, 3, new byte[0], true));
                await Send(F.BuildDisconnection(true, false));
                Check(F.IsSafeDisconnectAcknowledgement(await Read()), "missing safe disconnect ACK");
                var batch = await transfer;
                Check(File.ReadAllText(batch.Files.Single().Path) == "ABC", "wrong data");
                Console.WriteLine("PASS Android inbound: empty probe, legacy ACK, prompt keepalive, attachment details, alias, resume, safe close");
            }
        }
    }
}
