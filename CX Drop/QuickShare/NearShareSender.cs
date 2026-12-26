// Windows Nearby Sharing v1 sender. Interoperability references: QUICKSHARE.md.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CX_Drop.Nearby;
using Windows.Data.Json;
using Windows.Storage;

namespace CX_Drop.QuickShare
{
    internal sealed class NearShareSender
    {
        private const string PlatformId = "0D472C30-80B5-4722-A279-0F3B97F0DCF2";
        private readonly CancellationTokenSource deadline;
        private readonly Action<long, long> progress;
        private readonly Action<string> status;
        private readonly string name;
        private CdpWire wire;
        private IReadOnlyList<StorageFile> files;
        private NearbyOffer offer;
        private CancellationToken Token => deadline.Token;
        internal string Stage { get; private set; } = "准备就近共享文件";

        internal NearShareSender(string name, CancellationTokenSource deadline, Action<long, long> progress, Action<string> status)
        { this.name = name; this.deadline = deadline; this.progress = progress; this.status = status; }

        private void Step(string stage, int seconds = 25)
        {
            Token.ThrowIfCancellationRequested();
            Stage = stage;
            deadline.CancelAfter(TimeSpan.FromSeconds(seconds));
            status(stage + "…");
        }

        internal async Task<NearbyOffer> Prepare(IReadOnlyList<StorageFile> sources)
        {
            files = sources.ToArray();
            return offer = await QuickSession.DescribeFiles(files, Token);
        }

        internal async Task Send(QuickPeer target)
        {
            Step(target.ViaBluetooth ? "连接 Windows 蓝牙服务" : "连接 Windows 电脑 " + target.Address + ":5040");
            using (var socket = await NearShareDiscovery.Connect(target, Token, message => Step(message)))
            // Give a pending read a chance to unwind and send CancelTransfer.
            // Some phone drivers only unblock when the socket is disposed.
            using (var abort = new CancellationTokenSource())
            using (abort.Token.CloseOnCancel(socket))
            using (Token.Register(() => abort.CancelAfter(1000)))
                await Task.Run(() => Transfer(socket.InputStream.AsStreamForRead(), socket.OutputStream.AsStreamForWrite(), target.Name));
        }

        private async Task<CdpReader> ConnectReply(byte expected)
        {
            var frame = await wire.Receive();
            CdpReader.Require(frame.Type == 2 && frame.Body.U16() == 1);
            if (frame.Body.Byte() != expected) throw new IOException("电脑未接受就近共享连接。请将接收范围设为“附近的所有人”。");
            return frame.Body;
        }

        private async Task Authenticate(CdpSecurity security)
        {
            Step("建立 Windows 加密连接");
            var headers = new CdpWriter().Byte(0x81).Byte(4).U32(0x70000003).Byte(0x82).Byte(8).U64(0x1d)
                .Byte(0x83).Byte(8).U64(6).ToArray(); // stay on the selected transport
            await wire.Send(2, security.Hello(false, wire.FragmentSize), extra: headers);
            wire.FragmentSize = security.Agree(await ConnectReply(1));
            wire.Security = security;
            foreach (byte step in new byte[] { 2, 4 })
            {
                await wire.Send(2, security.Authentication(step));
                security.Verify(await ConnectReply((byte)(step + 1)));
            }
            await wire.Send(2, new byte[] { 0, 1, 6 });
            CdpReader.Require((await ConnectReply(7)).Byte() <= 1);
            // No inbound endpoints: this client only sends. Use a session-scoped
            // hint so the account or device ID is never used as a stable identifier.
            var hint = JsonValue.CreateStringValue(Convert.ToBase64String(Guid.NewGuid().ToByteArray()));
            var info = new JsonObject { ["DeduplicationHint"] = hint, ["deviceId"] = hint,
                ["connectionModes"] = JsonValue.CreateNumberValue(1), ["type"] = JsonValue.CreateNumberValue(11),
                ["name"] = JsonValue.CreateStringValue(name), ["endpoints"] = new JsonArray() };
            await wire.Send(2, new CdpWriter().U16(1).Byte(16).Text(info.Stringify()).ToArray());
        }

        private string targetName;
        private uint lastSequence;
        internal async Task<CdpFrame> Next(CdpWire connection, byte type)
        {
            for (int i = 0; i < 32; i++)
            {
                var msg = await connection.Receive();
                if (msg.Type == 7) throw new IOException("电脑已结束就近共享。");
                if (msg.Type == 5) continue;
                if (msg.Type == 2)
                {
                    var r = msg.Body;
                    CdpReader.Require(r.U16() == 1);
                    byte step = r.Byte();
                    if (step == 17) continue;
                    CdpReader.Require(step == 16);
                    var info = JsonObject.Parse(r.Text());
                    var remote = Helpers.TransferName.Clean(info.GetNamedString("name", ""));
                    if (targetName == null && remote.Length > 0) targetName = remote;
                    if (remote.Length > 0 && !remote.Equals(targetName, StringComparison.OrdinalIgnoreCase) &&
                        !Helpers.TransferName.Clean(remote, 17).Equals(targetName, StringComparison.OrdinalIgnoreCase))
                        throw new IOException("电脑名称与发现时不符，已停止发送。");
                    await connection.Send(2, new byte[] { 0, 1, 17 });
                    continue;
                }
                CdpReader.Require(msg.Sequence > lastSequence);
                lastSequence = msg.Sequence;
                // Windows sends an authenticated CDP ReliabilityResponse after
                // StartTransfer. It does not indicate acceptance or completion.
                if (msg.Type == 6)
                {
                    CdpReader.Require(msg.Body.Left == 4);
                    continue;
                }
                if (msg.Type == 3 && msg.Body.Left > 0)
                {
                    byte control = msg.Body.Byte();
                    if (control == 2) continue; // closing the initial handshake channel
                    CdpReader.Require(control == 1);
                }
                CdpReader.Require(msg.Type == type);
                return msg;
            }
            throw new IOException("电脑未返回预期的就近共享响应。");
        }

        private async Task<ulong> Channel(string id, ulong request)
        {
            await wire.Send(3, new CdpWriter().Byte(0).Text(id).Text("NearSharePlatform").U16(0).Text("").ToArray(), request: request);
            var response = await Next(wire, 3);
            CdpReader.Require(response.Reply == request);
            if (response.Body.Byte() != 0) throw new IOException("电脑未开放就近共享，请在系统设置中选择“附近的所有人”。");
            ulong channel = response.Body.U64();
            CdpReader.Require(channel != 0);
            return channel;
        }

        private async Task<ulong> Open()
        {
            Step("打开 Windows 就近共享");
            ulong handshake = await Channel(PlatformId, 1);
            var operation = Guid.NewGuid();
            var values = new NearShareValues { ["ControlMessage"] = NearShareValues.Handshake,
                ["MaxPlatformVersion"] = 1u, ["MinPlatformVersion"] = 1u, ["OperationId"] = operation };
            await wire.Send(4, values.Encode(0), handshake);
            var reply = await Next(wire, 4);
            CdpReader.Require(reply.Channel == handshake);
            ValidateHandshake(reply.Body);
            return await Channel(operation.ToString("D").ToUpperInvariant(), 2);
        }

        internal static void ValidateHandshake(CdpReader body)
        {
            // The receiver assigns its own message ID (Windows returned 2,
            // the independent receiver 0). The session and channel bind the reply.
            var result = NearShareValues.Read(body, out _);
            CdpReader.Require(result.Get<uint>("VersionHandShakeResult") == 1 &&
                (!result.ContainsKey("SelectedPlatformVersion") || result.Get<uint>("SelectedPlatformVersion") == 1));
        }

        // Open the Windows NearShare channel without exposing file metadata.
        internal async Task<ulong> OpenSession(Stream input, Stream output, string remote, CdpSecurity security)
        {
            targetName = remote;
            wire = new CdpWire(input, output, Token);
            await Authenticate(security);
            return await Open();
        }

        internal async Task Transfer(Stream input, Stream output, string remote)
        {
            using (var security = new CdpSecurity())
            {
                ulong channel = await OpenSession(input, output, remote, security);
                Step("发送文件清单");
                var values = new NearShareValues { ["ControlMessage"] = NearShareValues.Start, ["DataKind"] = 2u,
                    ["BytesToSend"] = (ulong)offer.Total, ["FileCount"] = (uint)files.Count,
                    ["ContentIds"] = Enumerable.Range(0, files.Count).Select(i => (uint)i).ToArray(),
                    ["ContentSizes"] = offer.Sizes.Select(n => (ulong)n).ToArray(), ["FileNames"] = offer.Names };
                await wire.Send(4, values.Encode(10), channel);
                Step("等待电脑确认接收", 90);
                try { await Serve(channel); }
                catch (Exception) when (Token.IsCancellationRequested)
                {
                    try { await wire.CancelTransfer(channel); }
                    catch (Exception) { /* The transport may already be closed. */ }
                    throw new OperationCanceledException(Token);
                }
            }
        }

        private async Task Serve(ulong channel)
        {
            var offsets = new long[files.Count];
            long sent = 0, total = offer.Total;
            var last = DateTime.MinValue;
            Stream source = null;
            int current = -1;
            try
            {
                while (true)
                {
                    var request = await Next(wire, 4);
                    CdpReader.Require(request.Channel == channel);
                    var values = NearShareValues.Read(request.Body, out var id);
                    uint action = values.Get<uint>("ControlMessage");
                    if (action == NearShareValues.Cancel) throw new IOException("电脑已拒绝或取消接收。");
                    if (action == NearShareValues.Complete)
                    {
                        CdpReader.Require(sent == total);
                        return;
                    }
                    CdpReader.Require(action == NearShareValues.Fetch);
                    int index = checked((int)values.Get<uint>("ContentId"));
                    long position = checked((long)values.Get<ulong>("BlobPosition"));
                    int length = checked((int)values.Get<uint>("BlobSize"));
                    ValidateRange(offer.Sizes, offsets, index, position, length);
                    if (sent == 0) Step("发送到 Windows 电脑", 60);
                    deadline.CancelAfter(60000);
                    if (index != current)
                    {
                        source?.Dispose();
                        source = (await files[index].OpenReadAsync().AsTask(Token)).AsStreamForRead();
                        if (source.Length != offer.Sizes[index]) throw new IOException("文件大小已变化，请重新选择。");
                        if (position > 0) source.Position = position;
                        current = index;
                    }
                    var blob = new byte[length];
                    for (int at = 0; at < length;)
                    {
                        int n = await source.ReadAsync(blob, at, length - at, Token);
                        if (n == 0) throw new EndOfStreamException("文件读取不完整。");
                        at += n;
                    }
                    var data = new NearShareValues { ["ControlMessage"] = NearShareValues.Data, ["ContentId"] = (uint)index,
                        ["BlobPosition"] = (ulong)position, ["DataBlob"] = blob };
                    await wire.Send(4, data.Encode(id), channel);
                    offsets[index] = length == 0 ? -1 : position + length;
                    sent += length;
                    if (sent == total || (DateTime.UtcNow - last).TotalMilliseconds > 180)
                    { progress(sent, total); last = DateTime.UtcNow; }
                    if (sent == total) Step("等待电脑保存回执", 60);
                }
            }
            finally { source?.Dispose(); }
        }

        internal static void ValidateRange(long[] sizes, long[] offsets, int index, long position, int length)
        {
            // Requests may alternate files. Each file advances independently,
            // with at most one zero-byte request for an empty file.
            CdpReader.Require(index >= 0 && index < sizes.Length && position >= 0 && position == offsets[index] &&
                length >= 0 && length <= 1048576 && length <= sizes[index] - position && (length > 0 || sizes[index] == 0));
        }
    }
}
