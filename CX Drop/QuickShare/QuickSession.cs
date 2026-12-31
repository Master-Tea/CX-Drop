// Quick Share / Nearby Connections v1. Adapted from LiveDrop's QuickShareSession
// for CX Drop on 2026-12-19 (GPL-3.0). See QUICKSHARE.md for attribution.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Windows.Storage;
using CX_Drop.Nearby;
using F = CX_Drop.QuickShare.QuickShareFrames;

namespace CX_Drop.QuickShare
{
    internal sealed partial class QuickSession
    {
        private IFrameChannel channel;
        private readonly QuickIdentity local;
        private readonly CancellationTokenSource deadline;
        private readonly CancellationToken ct;
        private readonly Queue<byte[]> pending = new Queue<byte[]>();
        private readonly SemaphoreSlim sendGate = new SemaphoreSlim(1, 1);
        private readonly Dictionary<long, MemoryStream> controls = new Dictionary<long, MemoryStream>();
        private readonly Dictionary<long, long> controlSizes = new Dictionary<long, long>();
        private QuickShareCrypto crypto;
        private bool safeDisconnect, switching, requestedDirect;
        private long nextControl = DateTime.UtcNow.Ticks;
        private string pin, peer;
        private DateTime lastProgress;

        internal Action<string> Status = _ => { };
        internal Action<long, long> Progress = (_, __) => { };
        internal Func<WifiOffer, string, string, CancellationToken, Task<IFrameChannel>> Join;
        internal Func<string, string, Func<WifiOffer, Task>, CancellationToken, Task<IFrameChannel>> Host;
        internal Func<string, string, NearbyOffer, Task<bool>> AllowSend;
        internal string PeerId;
        internal bool FiveGhz;
        internal string Pin => pin;
        internal string Stage { get; private set; } = "连接设备";
        internal bool Confirmed { get; private set; }

        internal QuickSession(QuickIdentity identity, IFrameChannel initial, CancellationTokenSource timeout)
        {
            local = identity;
            channel = initial;
            deadline = timeout;
            ct = timeout.Token;
        }

        private static byte[] RandomBytes(int count)
        {
            var data = new byte[count];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(data);
            return data;
        }

        private static byte[] Commitment(byte[] finish)
        {
            using (var sha = SHA512.Create()) return sha.ComputeHash(finish);
        }

        private async Task<byte[]> ReadHandshake()
        {
            var data = await channel.ReadFrameAsync(ct);
            if (data.Length == 0 || data.Length > 16384) throw new InvalidDataException("握手消息无效。");
            return data;
        }

        private async Task Handshake(bool receiver)
        {
            byte[] client, server, shared, auth;
            Stage = "建立加密连接";
            Status("正在建立加密连接…");
            if (receiver)
            {
                var first = await ReadHandshake();
                if (F.ReadOfflineFrameType(first) != F.NearbyConnectionRequest) throw new InvalidDataException("不是 Quick Share 请求。");
                var request = F.ParseConnectionRequest(first);
                peer = QuickIdentity.CleanName(request.EndpointName);
                PeerId = request.EndpointId;
                client = await ReadHandshake();
                var init = F.ParseUkey(client);
                if (init.Type != F.UkeyClientInit) throw new InvalidDataException("发送方握手消息无效。");
                var key = P256KeyAgreement.Create();
                server = F.BuildServerInit(RandomBytes(32), key.ExportGenericPublicKey());
                await channel.WriteFrameAsync(server, ct);
                var finish = await ReadHandshake();
                var message = F.ParseUkey(finish);
                if (message.Type != F.UkeyClientFinish || !Commitment(finish).SequenceEqual(F.ParseClientCommitment(init.Data)))
                    throw new InvalidDataException("握手验证失败。");
                shared = key.ComputeSharedSecretHash(F.ParseClientFinishedPublicKey(message.Data));
            }
            else
            {
                var key = P256KeyAgreement.Create();
                var finish = F.BuildClientFinish(key.ExportGenericPublicKey());
                client = F.BuildClientInit(RandomBytes(32), Commitment(finish));
                await channel.WriteFrameAsync(F.BuildConnectionRequest(local.Id, local.Name, local.Info, channel.IsBluetooth, FiveGhz), ct);
                await channel.WriteFrameAsync(client, ct);
                server = await ReadHandshake();
                var init = F.ParseUkey(server);
                if (init.Type != F.UkeyServerInit) throw new InvalidDataException("接收方握手消息无效。");
                shared = key.ComputeSharedSecretHash(F.ServerKey(init.Data));
                await channel.WriteFrameAsync(finish, ct);
            }
            crypto = QuickShareCrypto.Create(shared, client, server, receiver, out auth);
            pin = crypto.PinCode(auth);
            await channel.WriteFrameAsync(F.BuildConnectionAccept(), ct);
            var response = F.ParseConnectionResponse(await ReadHandshake());
            if (!response.Accepted) throw new InvalidDataException("对方拒绝了连接。");
            safeDisconnect = response.SafeToDisconnectVersion > 0;
            Status("请在两端核对安全码  " + pin);
        }

        private async Task Write(byte[] frame)
        {
            await sendGate.WaitAsync(ct);
            try { await crypto.SendOfflineAsync(channel, frame, ct); }
            finally { sendGate.Release(); }
        }

        private async Task KeepAlive(CancellationToken stop)
        {
            try
            {
                while (true)
                {
                    await Task.Delay(5000, stop);
                    await sendGate.WaitAsync(stop);
                    try
                    {
                        if (!switching && !stop.IsCancellationRequested)
                            await crypto.SendOfflineAsync(channel, F.BuildKeepAlive(), ct);
                    }
                    finally { sendGate.Release(); }
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested || ct.IsCancellationRequested) { }
            catch { if (!stop.IsCancellationRequested) deadline.Cancel(); }
        }

        private async Task SendControl(byte[] body)
        {
            long id = ++nextControl;
            await Write(F.BuildPayloadChunk(id, 1, body.Length, 0, body, false));
            await Write(F.BuildPayloadChunk(id, 1, body.Length, body.Length, new byte[0], true));
        }

        private async Task<byte[]> ReadEncrypted(CancellationToken token)
        {
            byte[] frame = crypto.DecryptOffline(await channel.ReadFrameAsync(token));
            if (channel.IsBluetooth) F.RequireControl(frame);
            return frame;
        }

        private async Task RequestWifi(bool direct)
        {
            if (Join == null) throw new InvalidDataException("没有可用的 Wi-Fi 适配器，文件不会通过蓝牙发送。");
            requestedDirect = direct;
            Status("安全码  " + pin + "  ·  正在请求对方创建临时 Wi-Fi…");
            await Write(F.Upgrade(F.Request, null, direct ? 8 : 3, FiveGhz));
        }

        // Only the authenticated old channel supplies credentials. Preserve the
        // same keys and sequence counters across the switch. No cleartext mode.
        private async Task ChangeChannel(WifiOffer offer)
        {
            string previousStage = Stage;
            Stage = "切换 Wi-Fi";
            deadline.CancelAfter(TimeSpan.FromSeconds(100));
            IFrameChannel next = null;
            try
            {
                WifiOffer unused;
                if (offer == null)
                {
                    if (Host == null || string.IsNullOrEmpty(PeerId)) throw new InvalidDataException("无法建立临时 Wi-Fi。");
                    next = await Host(peer, pin, path => Write(F.AdvertisePath(path)), ct);
                    if (next == null || next.IsBluetooth) throw new InvalidDataException("临时网络尚未就绪。");
                    var intro = await next.ReadFrameAsync(ct);
                    if (F.ReadUpgrade(intro, out unused) != F.Introduce || F.IntroductionId(intro) != PeerId)
                        throw new InvalidDataException("加入临时网络的设备不匹配。");
                    await next.WriteFrameAsync(F.Upgrade(F.Introduced), ct);
                }
                else
                {
                    offer.Validate();
                    if (Join == null) throw new InvalidDataException("无法加入对方提供的 Wi-Fi。");
                    next = await Join(offer, peer, pin, ct);
                    if (next == null || next.IsBluetooth) throw new InvalidDataException("Wi-Fi 未连接，已停止传输。");
                    await next.WriteFrameAsync(F.Upgrade(F.Introduce, local.Id), ct);
                    if (offer.Ack && F.ReadUpgrade(await next.ReadFrameAsync(ct), out unused) != F.Introduced)
                        throw new InvalidDataException("对方未确认新的 Wi-Fi 连接。");
                }
                switching = true;
                await Write(F.Upgrade(F.LastWrite));
                bool last = false, safe = false;
                using (var drain = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    drain.CancelAfter(12000);
                    while (!last || !safe)
                    {
                        var frame = await ReadEncrypted(drain.Token);
                        int type = F.ReadOfflineFrameType(frame);
                        if (type == F.NearbyPayloadTransfer)
                        {
                            if (pending.Count >= 16) throw new InvalidDataException("切换时收到过多控制消息。");
                            pending.Enqueue(frame);
                        }
                        if (type == F.NearbyDisconnection) throw new EndOfStreamException("对方已取消直连。");
                        int action = F.ReadUpgrade(frame, out unused);
                        if (action == F.LastWrite && !last) { last = true; await Write(F.Upgrade(F.SafeToClose)); }
                        if (action == F.SafeToClose) safe = true;
                        if (action == F.Failed) throw new InvalidDataException("对方未能切换到 Wi-Fi。");
                    }
                }
                // After both SAFE_TO_CLOSE messages, Android drains a final
                // unencrypted DISCONNECTION on the *old* channel. Do not advance
                // the encrypted sequence shared by the two TCP endpoints.
                using (var finish = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    finish.CancelAfter(1200);
                    try { await channel.WriteFrameAsync(F.BuildDisconnection(), finish.Token); }
                    catch when (!ct.IsCancellationRequested) { /* Peer closed the old link first. */ }
                }
                var previous = channel;
                channel = next;
                next = null;
                previous.Dispose();
                switching = false;
                Stage = previousStage;
                Status("已切换到 Wi-Fi，请核对安全码  " + pin);
            }
            finally { next?.Dispose(); }
        }

        private async Task HandleUpgrade(byte[] frame)
        {
            if (!channel.IsBluetooth) return;
            WifiOffer offer;
            int action = F.ReadUpgrade(frame, out offer);
            if (action == F.Offer && (offer.Medium == 3 || offer.Medium == 8))
            {
                await ChangeChannel(offer);
                return;
            }
            if (Host != null && (action == F.Request || (action == F.Failed && requestedDirect)))
            {
                await ChangeChannel(null);
                return;
            }
            if (action == F.Offer) await Write(F.Upgrade(F.Failed, null, offer.Medium));
            if (action == F.Failed || action == F.Offer || action == F.Request)
            {
                if (!requestedDirect) await RequestWifi(true);
                else throw new InvalidDataException("对方不支持建立临时 Wi-Fi。请用本机临时网络或同一 Wi-Fi 重试。");
            }
        }

        // A single reader owns the incoming sequence. Interleaved keep-alives
        // and path offers may arrive even while waiting for a sharing response.
        private async Task<byte[]> NextFrame(CancellationToken token, bool untilWifi = false)
        {
            while (!untilWifi || channel.IsBluetooth)
            {
                var frame = !untilWifi && pending.Count > 0 ? pending.Dequeue() : await ReadEncrypted(token);
                switch (F.ReadOfflineFrameType(frame))
                {
                    case F.NearbyKeepAlive:
                        if (!F.IsKeepAliveAcknowledgement(frame)) await Write(F.BuildKeepAlive(true, F.ReadKeepAliveSequence(frame)));
                        break;
                    case F.NearbyBandwidthUpgradeNegotiation: await HandleUpgrade(frame); break;
                    case F.NearbyBandwidthUpgradeRetry: break;
                    case F.NearbyAutoResume:
                        var ack = F.ResumeReply(frame, id => receivedChunks.TryGetValue(id, out var count) ? count : 0);
                        if (ack != null) await Write(ack);
                        break;
                    case F.NearbyDisconnection:
                    case F.NearbyPayloadTransfer: return frame;
                    default: throw new InvalidDataException("无法识别 Quick Share 消息。");
                }
            }
            return null;
        }

        private byte[] ReadControl(QuickSharePayloadChunk part)
        {
            if (part.PacketType != 1 || part.PayloadType != 1 || part.TotalSize < 0 || part.TotalSize > 128 * 1024)
                throw new InvalidDataException("收到无效的协商消息。");
            MemoryStream buffer;
            if (!controls.TryGetValue(part.PayloadId, out buffer))
            {
                if (controls.Count >= 8) throw new InvalidDataException("未完成的控制消息过多。");
                controls.Add(part.PayloadId, buffer = new MemoryStream());
                controlSizes.Add(part.PayloadId, part.TotalSize);
            }
            long expected = controlSizes[part.PayloadId];
            if (expected == 0) controlSizes[part.PayloadId] = expected = part.TotalSize;
            if (buffer.Length != part.Offset || part.Body.Length > 128 * 1024 - buffer.Length ||
                (part.TotalSize > 0 && expected != part.TotalSize) || (expected > 0 && buffer.Length + part.Body.Length > expected))
                throw new InvalidDataException("分段控制消息无效。");
            buffer.Write(part.Body, 0, part.Body.Length);
            if (!part.Last) return null;
            if (expected > 0 && expected != buffer.Length) throw new InvalidDataException("控制消息长度不一致。");
            controls.Remove(part.PayloadId);
            controlSizes.Remove(part.PayloadId);
            byte[] data = buffer.ToArray();
            buffer.Dispose();
            if (F.IsCancelSharingFrame(data)) throw new InvalidDataException("对方已取消传输。");
            return data;
        }

        private static QuickSharePayloadChunk Payload(byte[] frame)
        {
            if (F.IsDisconnection(frame)) throw new EndOfStreamException("对方已断开连接。");
            var chunk = F.ParsePayloadChunk(frame);
            if (chunk == null || chunk.PacketType == 2) throw new InvalidDataException("对方取消了文件或未能完成传输。");
            return chunk;
        }

        private async Task<byte[]> WaitFor(int expected)
        {
            while (true)
            {
                var chunk = Payload(await NextFrame(ct));
                if (chunk.PacketType == 3) continue;
                byte[] data = ReadControl(chunk);
                if (data == null) continue;
                int type = F.ReadOfflineFrameType(data);
                if (type == expected) return data;
                if (type == F.SharingProgressUpdate || type == F.SharingCertificateInfo) continue;
                throw new InvalidDataException($"共享消息不匹配（收到 {type}，等待 {expected}）。");
            }
        }

        private async Task RequireWifi()
        {
            if (!channel.IsBluetooth) return;
            Status("安全码  " + pin + "  ·  等待切换 Wi-Fi，文件不会通过蓝牙传输。");
            using (var wait = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                wait.CancelAfter(16000);
                try
                {
                    while (channel.IsBluetooth)
                    {
                        var frame = await NextFrame(wait.Token, true);
                        if (frame == null) break;
                        var part = Payload(frame);
                        if (part.PacketType == 1) ReadControl(part);
                    }
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                { throw new InvalidDataException("对方没有建立 Wi-Fi 连接。可改用临时网络或同一 Wi-Fi。"); }
            }
            if (channel.IsBluetooth) throw new InvalidDataException("Wi-Fi 直连尚未就绪。");
        }

        private async Task Exchange(bool receiver, Func<Task> transfer)
        {
            using (var stop = new CancellationTokenSource())
            {
                Task keep = null;
                try
                {
                    deadline.CancelAfter(30000);
                    await Handshake(receiver);
                    deadline.CancelAfter(90000);
                    Stage = "交换设备信息";
                    keep = KeepAlive(stop.Token);
                    // When Android initiated the connection it expects the
                    // receiver to offer the fast path. Asking the sender to
                    // create a network instead can leave both sides waiting.
                    if (channel.IsBluetooth && receiver && Host != null) await ChangeChannel(null);
                    else if (channel.IsBluetooth && Join != null) await RequestWifi(false);
                    if (receiver) await SendControl(F.BuildPairedKeyEncryption());
                    await WaitFor(F.SharingPairedKeyEncryption);
                    if (!receiver) await SendControl(F.BuildPairedKeyEncryption());
                    if (receiver) await SendControl(F.BuildPairedKeyResult());
                    await WaitFor(F.SharingPairedKeyResult);
                    if (!receiver) await SendControl(F.BuildPairedKeyResult());
                    await transfer();
                }
                finally
                {
                    stop.Cancel();
                    if (keep != null) await keep;
                    channel.Dispose();
                    foreach (var item in controls.Values) item.Dispose();
                }
            }
        }
    }
}
