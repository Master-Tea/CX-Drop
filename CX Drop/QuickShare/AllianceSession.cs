using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Windows.Data.Json;
using Windows.Networking;
using Windows.Networking.Sockets;
using Windows.Storage;
using CX_Drop.Nearby;

namespace CX_Drop.QuickShare
{
    internal sealed class AllianceSession
    {
        private readonly CancellationTokenSource deadline;
        private readonly Action<long, long> progress;
        private readonly QuickIdentity local;
        private DateTime last;
        private IReadOnlyList<StorageFile> sources;
        private AllianceTls tls;
        private NearbyOffer list;
        internal CancellationToken Token => deadline.Token;
        private string stage = "连接互传设备";
        internal Action<string> StageChanged { get; set; }
        internal string Stage
        {
            get { return stage; }
            set
            {
                if (stage == value) return;
                stage = value;
                StageChanged?.Invoke(value);
            }
        }

        internal AllianceSession(QuickIdentity local, CancellationTokenSource deadline, Action<long, long> progress)
        {
            this.local = local;
            this.deadline = deadline;
            this.progress = progress;
        }

        private void Report(long n, long total)
        {
            Token.ThrowIfCancellationRequested();
            deadline.CancelAfter(60000);
            if ((DateTime.UtcNow - last).TotalMilliseconds < 180 && n != total) return;
            last = DateTime.UtcNow;
            progress(n, total);
        }

        internal async Task<NearbyOffer> Prepare(IReadOnlyList<StorageFile> files)
        {
            Stage = "准备互传文件";
            var items = new List<QuickShareFileMetadata>();
            foreach (var file in files)
            {
                Token.ThrowIfCancellationRequested();
                items.Add(new QuickShareFileMetadata { Name = file.Name, PayloadId = items.Count + 1,
                    Size = checked((long)(await file.GetBasicPropertiesAsync()).Size) });
            }
            list = QuickSession.CheckList(items, 0);
            sources = files;
            tls = new AllianceTls();
            Stage = "创建 Wi-Fi 直连";
            return list;
        }

        private JsonObject Request(string task)
        {
            var mime = sources.Select(f => f.ContentType).Distinct().ToArray();
            return new JsonObject
            {
                ["taskId"] = JsonValue.CreateStringValue(task), ["id"] = JsonValue.CreateStringValue(task),
                ["senderId"] = JsonValue.CreateStringValue(local.Id.ToLowerInvariant()), ["senderName"] = JsonValue.CreateStringValue(local.Name),
                ["fileName"] = JsonValue.CreateStringValue(list.Names[0]), ["fileCount"] = JsonValue.CreateNumberValue(sources.Count),
                ["totalSize"] = JsonValue.CreateNumberValue(list.Total),
                ["mimeType"] = JsonValue.CreateStringValue(mime.Length == 1 && !string.IsNullOrEmpty(mime[0]) ? mime[0] : "*/*")
            };
        }

        internal async Task<bool> Serve(StreamSocketListener listener, StreamSocket socket)
        {
            Stage = "互传握手";
            deadline.CancelAfter(25000);
            string localAddress = socket.Information.LocalAddress.CanonicalName;
            string remote = socket.Information.RemoteAddress.CanonicalName;
            var download = new TaskCompletionSource<StreamSocket>(TaskCreationOptions.RunContinuationsAsynchronously);
            void Incoming(StreamSocketListener sender, StreamSocketListenerConnectionReceivedEventArgs args)
            {
                var candidate = TransferCleanup.AcceptedSocket(args);
                if (candidate == null) return;
                try
                {
                    if (candidate.Information.LocalAddress?.CanonicalName == localAddress &&
                        candidate.Information.RemoteAddress?.CanonicalName == remote && download.TrySetResult(candidate)) return;
                }
                catch (Exception) { /* The peer disconnected before the download began. */ }
                TransferCleanup.Try(candidate.Dispose);
            }
            using (Token.CloseOnCancel(socket))
            using (Token.Register(() => download.TrySetCanceled()))
            {
                Task<JsonObject> status = null;
                try
                {
                    listener.ConnectionReceived += Incoming;
                    var stream = tls.Accept(socket);
                    var wire = new AllianceWire(stream, stream, false);
                    wire.Upgrade(null);
                    wire.Action("0", "versionNegotiation", JsonObject.Parse("{\"version\":1,\"versions\":[1]}"));
                    wire.Wait("versionNegotiation", "0");
                    var task = Guid.NewGuid().ToString("N");
                    wire.Action("1", "sendRequest", Request(task));
                    Stage = "等待对方接收";
                    deadline.CancelAfter(65000);
                    status = Task.Run(() => wire.Wait("status"));
                    if (await Task.WhenAny(download.Task, status) == status)
                    {
                        await status;
                        throw new IOException("对方拒绝或取消了接收。");
                    }
                    Stage = "发送文件";
                    var data = await download.Task;
                    using (Token.CloseOnCancel(data))
                    using (var output = tls.Accept(data))
                    {
                        new AllianceWire(output, output, false).BeginZip(task);
                        WriteZip(output, status);
                    }
                    Stage = "等待保存回执";
                    if (await Task.WhenAny(status, Task.Delay(10000, Token)) != status)
                    {
                        Token.ThrowIfCancellationRequested();
                        return false;
                    }
                    var reply = await status;
                    if (TaskId(reply) != task || reply.GetNamedNumber("type") != 1) throw new IOException("对方没有确认保存成功。");
                    return true;
                }
                finally
                {
                    TransferCleanup.Try(() => listener.ConnectionReceived -= Incoming);
                    download.TrySetCanceled();
                    if (download.Task.Status == TaskStatus.RanToCompletion) TransferCleanup.Try(download.Task.Result.Dispose);
                    TransferCleanup.Try(socket.Dispose);
                    if (status != null) { try { await status; } catch { } }
                }
            }
        }

        // The classic ZipArchive writer queries Position even on non-seekable
        // streams. Count plaintext ZIP bytes, not TLS record lengths.
        private sealed class ZipOutput : Stream
        {
            private readonly Stream output;
            private long written;
            internal ZipOutput(Stream output) { this.output = output; }
            public override bool CanRead => false;
            public override bool CanSeek => false;
            public override bool CanWrite => true;
            public override long Position { get => written; set => throw new NotSupportedException(); }
            public override long Length => written;
            private readonly byte[] pending = new byte[16384];
            private int used;
            public override void Write(byte[] buffer, int offset, int count)
            {
                written += count;
                while (count > 0)
                {
                    int n = Math.Min(count, pending.Length - used);
                    Buffer.BlockCopy(buffer, offset, pending, used, n);
                    used += n;
                    offset += n;
                    count -= n;
                    if (used == pending.Length) Flush();
                }
            }
            public override void Flush()
            {
                if (used != 0) output.Write(pending, 0, used);
                used = 0;
                output.Flush();
            }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long length) => throw new NotSupportedException();
            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }

        private void WriteZip(Stream output, Task status)
        {
            var buffer = new byte[65536];
            long done = 0, total = list.Total;
            var sinkStream = new ZipOutput(output);
            using (var zip = new ZipArchive(sinkStream, ZipArchiveMode.Create, true, Encoding.UTF8))
            {
                for (int i = 0; i < sources.Count; i++)
                {
                    Token.ThrowIfCancellationRequested();
                    var entry = zip.CreateEntry(i + "/" + list.Names[i], CompressionLevel.Fastest);
                    using (var source = sources[i].OpenStreamForReadAsync().GetAwaiter().GetResult())
                    using (var sink = entry.Open())
                    {
                        long left = list.Sizes[i];
                        if (source.Length != left) throw new IOException("文件大小已变化，请重新选择。");
                        while (left > 0)
                        {
                            if (status.IsCompleted) throw new IOException("对方提前结束了传输。");
                            int n = source.Read(buffer, 0, (int)Math.Min(buffer.Length, left));
                            if (n == 0) throw new EndOfStreamException();
                            sink.Write(buffer, 0, n);
                            left -= n;
                            Report(done += n, total);
                        }
                    }
                }
            }
            sinkStream.Flush();
        }

        private static string TaskId(JsonObject message)
        {
            var value = message.GetNamedValue(message.ContainsKey("taskId") ? "taskId" : "id");
            string id = value.ValueType == JsonValueType.String ? value.GetString() : value.Stringify();
            if (id.Length == 0 || id.Length > 128 || id.Any(c => !char.IsLetterOrDigit(c) && c != '-' && c != '_'))
                throw new InvalidDataException("无效的互传任务编号。");
            return id;
        }

        private static AllianceWire Client(StreamSocket socket) =>
            new AllianceWire(socket.InputStream.AsStreamForRead(), socket.OutputStream.AsStreamForWrite(), true);

        internal async Task<ReceivedBatch> Receive(HostName host, WifiOffer network, StorageFolder staging, StorageFolder inbox, long limit,
            Func<string, string, int, long, Task<bool>> consent)
        {
            Stage = "接收互传请求";
            string endpoint = network.Gateway + ":" + network.Port;
            using (var socket = new StreamSocket())
            using (Token.CloseOnCancel(socket))
            {
                var pin = await AllianceTls.Connect(socket, host, network, null, Token);
                var wire = Client(socket);
                // Leave the WinRT connect completion callback before doing blocking I/O.
                var request = await Task.Run(() => { wire.Upgrade(endpoint); return wire.Wait("sendRequest"); });
                string task = TaskId(request);
                async Task Finish(bool accepted)
                {
                    // Give the peer time to acknowledge the last frame before closing.
                    using (var wait = new CancellationTokenSource(2500))
                    using (wait.Token.CloseOnCancel(socket))
                    {
                        try { await Task.Run(() => wire.Status(task, accepted)); } catch { }
                    }
                }
                string first = request.GetNamedString("fileName");
                double count = request.GetNamedNumber("fileCount"), size = request.GetNamedNumber("totalSize");
                if (!NearbyProtocol.IsSafeName(first) || count < 1 || count > NearbyProtocol.MaxFiles || (int)count != count ||
                    size < 0 || size > 9007199254740991L || (long)size != size || (limit > 0 && size > limit * count))
                {
                    await Finish(false);
                    throw new InvalidDataException("互传文件名、数量或大小超出接收限制。");
                }
                Stage = "确认收件";
                deadline.CancelAfter(65000);
                if (!await consent(QuickIdentity.CleanName(request.GetNamedString("senderName")), first, (int)count, (long)size))
                {
                    await Finish(false);
                    return null;
                }
                Stage = "接收文件";
                var temp = await staging.CreateFolderAsync("alliance-" + Guid.NewGuid().ToString("N"));
                try
                {
                    var archive = await temp.CreateFileAsync("transfer.zip");
                    long total = (long)size;
                    using (var data = new StreamSocket())
                    using (Token.CloseOnCancel(data))
                    {
                        await AllianceTls.Connect(data, host, network, pin, Token);
                        using (var output = await archive.OpenStreamForWriteAsync())
                            await Task.Run(() => Client(data).Download(endpoint, task, output, total + total / 50 + 1048576,
                                n => Report(Math.Min(n, total), total)));
                    }
                    Stage = "保存文件";
                    var batch = await Extract(archive, temp, inbox, first, (int)count, total, limit);
                    // A lost final receipt must not undo successfully saved files.
                    await Finish(true);
                    return batch;
                }
                finally { try { await temp.DeleteAsync(StorageDeleteOption.PermanentDelete); } catch { } }
            }
        }

        internal async Task<ReceivedBatch> Extract(StorageFile archive, StorageFolder temp, StorageFolder inbox, string first, int count, long total, long limit)
        {
            var offer = new NearbyOffer { Names = new string[count], Sizes = new long[count] };
            var parts = new List<StorageFile>();
            long done = 0;
            var buffer = new byte[65536];
            using (var input = await archive.OpenStreamForReadAsync())
            using (var zip = new ZipArchive(input, ZipArchiveMode.Read, false, Encoding.UTF8))
            {
                if (zip.Entries.Count != count) throw new InvalidDataException("文件数量与请求不符。");
                foreach (var entry in zip.Entries)
                {
                    int i = parts.Count;
                    var path = entry.FullName.Split('/');
                    var name = path.Last();
                    if (path.Length > 2 || (path.Length == 2 && !uint.TryParse(path[0], NumberStyles.None, CultureInfo.InvariantCulture, out _)) ||
                        !NearbyProtocol.IsSafeName(name) || (i == 0 && name != first) || entry.Length < 0 || entry.Length > total - done ||
                        (limit > 0 && entry.Length > limit)) throw new InvalidDataException("文件名、路径或大小与请求不符，或超过接收上限。");
                    offer.Names[i] = name;
                    offer.Sizes[i] = entry.Length;
                    var file = await temp.CreateFileAsync(i + ".part");
                    parts.Add(file);
                    using (var source = entry.Open())
                    using (var output = await file.OpenStreamForWriteAsync())
                    {
                        long remaining = entry.Length;
                        int n;
                        while ((n = source.Read(buffer, 0, buffer.Length)) > 0)
                        {
                            if (n > remaining) throw new InvalidDataException("文件超过申报大小。");
                            await output.WriteAsync(buffer, 0, n, Token);
                            remaining -= n;
                            deadline.CancelAfter(60000);
                        }
                        if (remaining != 0) throw new InvalidDataException("文件不完整。");
                    }
                    done += entry.Length;
                }
            }
            if (done != total) throw new InvalidDataException("接收的文件总大小不符。");
            int saved = 0;
            try
            {
                for (; saved < count; saved++)
                {
                    Token.ThrowIfCancellationRequested();
                    await parts[saved].MoveAsync(inbox, offer.Names[saved], NameCollisionOption.GenerateUniqueName);
                }
                Report(total, total);
                return new ReceivedBatch { Offer = offer, Files = parts };
            }
            catch
            {
                foreach (var file in parts.Take(saved)) { try { await file.DeleteAsync(StorageDeleteOption.PermanentDelete); } catch { } }
                throw;
            }
        }
    }
}
