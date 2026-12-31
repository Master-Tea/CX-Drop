using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Windows.Storage;
using CX_Drop.Nearby;
using F = CX_Drop.QuickShare.QuickShareFrames;

namespace CX_Drop.QuickShare
{
    internal sealed partial class QuickSession
    {
        private readonly Dictionary<long, int> receivedChunks = new Dictionary<long, int>();

        internal static async Task<NearbyOffer> DescribeFiles(IReadOnlyList<StorageFile> files, CancellationToken token)
        {
            var items = new List<QuickShareFileMetadata>();
            foreach (var file in files)
            {
                token.ThrowIfCancellationRequested();
                items.Add(new QuickShareFileMetadata { Name = file.Name, PayloadId = items.Count + 1,
                    Size = checked((long)(await file.GetBasicPropertiesAsync().AsTask(token)).Size) });
            }
            return CheckList(items, 0);
        }

        internal static NearbyOffer CheckList(IList<QuickShareFileMetadata> items, long limit)
        {
            if (items.Count < 1) throw new InvalidDataException("没有可接收的文件。请在 Android 的相册、文件管理器或 Mac 的 AirBridge 中选择文件。");
            if (items.Count > NearbyProtocol.MaxFiles) throw new InvalidDataException("一次最多传输 100 个文件。");
            var ids = new HashSet<long>();
            long sum = 0;
            foreach (var item in items)
            {
                if (item.IsText) throw new InvalidDataException("本版 Quick Share 只接收文件，请将文字另存为文件后发送。");
                if (!NearbyProtocol.IsSafeName(item.Name) || item.Size < 0 || item.Size > long.MaxValue - sum || !ids.Add(item.PayloadId))
                    throw new InvalidDataException("清单中的名称、大小或文件编号无效。");
                if (limit > 0 && item.Size > limit) throw new InvalidDataException("文件超过接收上限，请在设置中调整单个文件大小限制。");
                sum += item.Size;
            }
            return new NearbyOffer { Names = items.Select(i => i.Name).ToArray(), Sizes = items.Select(i => i.Size).ToArray() };
        }

        private void Report(long count, long total, bool force = false)
        {
            deadline.CancelAfter(60000);
            if (!force && (DateTime.UtcNow - lastProgress).TotalMilliseconds < 180) return;
            lastProgress = count == 0 ? DateTime.MinValue : DateTime.UtcNow;
            Progress(count, total);
        }

        internal Task SendAsync(string name, IReadOnlyList<StorageFile> files)
        {
            peer = name;
            return Exchange(false, async () =>
            {
                if (files.Count > NearbyProtocol.MaxFiles) throw new InvalidDataException("每次最多发送 100 个文件。");
                var items = new List<QuickShareFileMetadata>();
                foreach (var file in files)
                {
                    ct.ThrowIfCancellationRequested();
                    items.Add(new QuickShareFileMetadata { Name = file.Name, Size = checked((long)(await file.GetBasicPropertiesAsync()).Size),
                        MimeType = string.IsNullOrEmpty(file.ContentType) ? "application/octet-stream" : file.ContentType,
                        PayloadId = (BitConverter.ToInt64(RandomBytes(8), 0) & (long.MaxValue - 1)) + 1 });
                }
                var list = CheckList(items, 0);
                Stage = "发送文件清单";
                var intro = F.BuildIntroduction(items, items.Select(i => i.PayloadId).ToList());
                if (intro.Length > 96 * 1024) throw new InvalidDataException("文件清单太长，请分批发送。");
                await SendControl(intro);
                Status("安全码  " + pin + "  ·  等待 " + name + " 确认…");
                bool verified = false;
                if (!channel.IsBluetooth && AllowSend != null)
                {
                    await VerifyDestination(name, list);
                    verified = true;
                }
                if (!F.IsAcceptedSharingResponse(await WaitFor(F.SharingResponse))) throw new InvalidDataException("对方拒绝了文件或空间不足。");
                await RequireWifi();
                if (!verified && AllowSend != null) await VerifyDestination(name, list);
                Stage = "发送文件";
                await SendFiles(files, items, list.Total);
            });
        }

        private async Task VerifyDestination(string name, NearbyOffer list)
        {
            deadline.CancelAfter(75000);
            if (!await AllowSend(name, pin, list))
            {
                await SendControl(F.BuildCancelSharingFrame());
                throw new InvalidDataException("已取消发送。");
            }
            Status("安全码  " + pin + "  ·  等待对方接收…");
        }

        private async Task SendFiles(IReadOnlyList<StorageFile> sources, List<QuickShareFileMetadata> items, long total)
        {
            if (channel.IsBluetooth) throw new InvalidDataException("禁止通过蓝牙传文件。");
            using (var monitor = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                long done = 0;
                Report(0, total, true);
                var response = Finish(monitor.Token, false);
                try
                {
                    for (int i = 0; i < items.Count; i++)
                    {
                        var item = items[i];
                        using (var source = await sources[i].OpenStreamForReadAsync())
                        {
                            if (source.Length != item.Size) throw new InvalidDataException("文件大小发生了变化，请重新选择。");
                            long offset = 0;
                            while (offset < item.Size)
                            {
                                if (response.IsCompleted) { await response; throw new EndOfStreamException("对方提前断开连接。"); }
                                var buffer = new byte[(int)Math.Min(65536L, item.Size - offset)];
                                await NearbyProtocol.ReadExactlyAsync(source, buffer, buffer.Length, ct);
                                await Write(F.BuildFileChunk(item.PayloadId, item.Size, offset, buffer, false, item.Name));
                                offset += buffer.Length;
                                done += buffer.Length;
                                Report(done, total);
                            }
                            await Write(F.BuildFileChunk(item.PayloadId, item.Size, offset, new byte[0], true, item.Name));
                        }
                    }
                    Report(done, total, true);
                    if (safeDisconnect) await Write(F.BuildDisconnection(true, false));
                    monitor.CancelAfter(safeDisconnect ? 8000 : 1500);
                    try { Confirmed = await response; }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
                    catch (EndOfStreamException) when (!safeDisconnect) { }
                }
                finally
                {
                    monitor.Cancel();
                    try { await response; } catch { /* The active transfer reports the first error. */ }
                }
            }
        }

        private async Task<bool> Finish(CancellationToken token, bool receiving)
        {
            while (true)
            {
                byte[] frame = await NextFrame(token);
                if (F.IsDisconnection(frame))
                {
                    if (F.IsSafeDisconnectRequest(frame)) await Write(F.BuildDisconnection(false, true));
                    return F.IsSafeDisconnectAcknowledgement(frame) || receiving;
                }
                var chunk = Payload(frame);
                if (chunk.PacketType == 1) ReadControl(chunk);
            }
        }

        internal async Task<ReceivedBatch> ReceiveAsync(StorageFolder staging, StorageFolder inbox, long limit,
            Func<string, string, NearbyOffer, Task<bool>> consent)
        {
            ReceivedBatch result = null;
            await Exchange(true, async () =>
            {
                Stage = "读取文件清单";
                var metadata = F.ParseIntroduction(await WaitFor(F.SharingIntroduction));
                NearbyOffer list;
                try { list = CheckList(metadata, limit); }
                catch (InvalidDataException)
                {
                    await SendControl(F.BuildRejectTransfer());
                    throw;
                }
                Stage = "确认收件";
                deadline.CancelAfter(75000);
                var decision = consent(peer, pin, list);
                // Keep servicing Android's keep-alive and cancellation requests
                // during the prompt. A pending read is handed to the file loop;
                // cancelling a WinRT read would close the socket.
                Task<byte[]> next = null;
                try
                {
                    while (!channel.IsBluetooth && !decision.IsCompleted)
                    {
                        next = NextFrame(ct);
                        if (await Task.WhenAny(next, decision) == decision) break;
                        var part = Payload(await next);
                        next = null;
                        if (part.PacketType != 3) ReadControl(part);
                    }
                    if (!await decision)
                    {
                        await SendControl(F.BuildRejectTransfer());
                        return;
                    }
                    Stage = "准备 Wi-Fi";
                    await RequireWifi();
                    ct.ThrowIfCancellationRequested();
                    Stage = "回复接收请求";
                    await SendControl(F.BuildAcceptTransfer(metadata));
                    Stage = "接收文件";
                    var files = await ReceiveFiles(metadata, list.Total, staging, inbox, next);
                    result = new ReceivedBatch { Offer = list, Files = files };
                }
                finally
                {
                    if (next != null && !next.IsCompleted)
                    {
                        channel.Dispose();
                        try { await next; } catch { }
                    }
                }
                // Storage is complete. Some Android versions close instead of
                // requesting safe disconnection. Never undo a committed batch.
                using (var end = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    end.CancelAfter(4500);
                    try { await Finish(end.Token, true); } catch { }
                }
            });
            return result;
        }

        private sealed class Incoming
        {
            internal QuickShareFileMetadata Item;
            internal StorageFile File;
            internal Stream Output;
            internal long Offset;
            internal long? WireId;
            internal bool Complete;
        }

        // Android can put the attachment id in the FILE header instead of
        // payload_id. Resolve a unique alternate only on the first chunk and
        // keep the mapping fixed for every later chunk (including the marker).
        private static Incoming MatchFile(QuickSharePayloadChunk part, Dictionary<long, Incoming> map, List<Incoming> states)
        {
            if (!part.HasId || part.PacketType != 1 || part.PayloadType != 2)
                throw new InvalidDataException("对方没有发送有效的文件分段。");
            if (!map.TryGetValue(part.PayloadId, out var state))
            {
                if (part.Offset != 0) throw new InvalidDataException("未知的文件分段。");
                var matches = states.Where(s => s.Item.AttachmentId != 0 && s.Item.AttachmentId == part.PayloadId).ToArray();
                if (matches.Length == 0 && part.HasTotalSize && !string.IsNullOrEmpty(part.FileName))
                    matches = states.Where(s => s.Item.Size == part.TotalSize && string.Equals(s.Item.Name, part.FileName, StringComparison.Ordinal)).ToArray();
                if (matches.Length != 1 || matches[0].File != null) throw new InvalidDataException("无法将收到的文件编号与清单一一对应。");
                map.Add(part.PayloadId, state = matches[0]);
            }
            if (state.Complete || (state.WireId.HasValue && state.WireId != part.PayloadId))
                throw new InvalidDataException("文件编号重复或中途更改。");
            state.WireId = part.PayloadId;
            if (part.Offset != state.Offset || part.Body.Length > state.Item.Size - state.Offset ||
                (part.HasTotalSize && part.TotalSize != -1 && part.TotalSize != state.Item.Size && !(part.Last && part.TotalSize == 0 && part.Body.Length == 0)) ||
                (!part.Last && part.Body.Length == 0)) throw new InvalidDataException("收到的文件长度或位置与清单不符。");
            return state;
        }

        private async Task<List<StorageFile>> ReceiveFiles(IList<QuickShareFileMetadata> metadata, long total, StorageFolder staging, StorageFolder inbox, Task<byte[]> first)
        {
            if (channel.IsBluetooth) throw new InvalidDataException("禁止通过蓝牙传文件。");
            var states = metadata.Select(m => new Incoming { Item = m }).ToList();
            var map = states.ToDictionary(s => s.Item.PayloadId);
            var temporary = await staging.CreateFolderAsync("quick-" + Guid.NewGuid().ToString("N"));
            var saved = new List<StorageFile>();
            long done = 0;
            int remaining = states.Count;
            try
            {
                Report(0, total, true);
                while (remaining != 0)
                {
                    var chunk = Payload(await (first ?? NextFrame(ct)));
                    first = null;
                    if (chunk.PacketType == 3) continue;
                    if (chunk.PayloadType == 1) { ReadControl(chunk); continue; }
                    var state = MatchFile(chunk, map, states);
                    if (state.File == null)
                    {
                        state.File = await temporary.CreateFileAsync(Guid.NewGuid().ToString("N") + ".part");
                        state.Output = await state.File.OpenStreamForWriteAsync();
                    }
                    await state.Output.WriteAsync(chunk.Body, 0, chunk.Body.Length, ct);
                    done += chunk.Body.Length;
                    state.Offset += chunk.Body.Length;
                    receivedChunks.TryGetValue(chunk.PayloadId, out int previous);
                    receivedChunks[chunk.PayloadId] = checked(previous + 1);
                    Report(done, total);
                    if (!chunk.Last) continue;
                    if (state.Offset != state.Item.Size) throw new InvalidDataException("文件未接收完整。");
                    await state.Output.FlushAsync(ct);
                    state.Output.Dispose();
                    state.Output = null;
                    state.Complete = true;
                    remaining--;
                }
                Stage = "保存文件";
                Status("正在保存文件…");
                foreach (var state in states)
                {
                    ct.ThrowIfCancellationRequested();
                    await state.File.MoveAsync(inbox, state.Item.Name, NameCollisionOption.GenerateUniqueName);
                    saved.Add(state.File);
                }
                Report(done, total, true);
                return saved;
            }
            catch
            {
                foreach (var file in saved) { try { await file.DeleteAsync(StorageDeleteOption.PermanentDelete); } catch { } }
                throw;
            }
            finally
            {
                foreach (var state in states) { try { state.Output?.Dispose(); } catch { } }
                try { await temporary.DeleteAsync(StorageDeleteOption.PermanentDelete); } catch { }
            }
        }
    }
}
