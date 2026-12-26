// LAN AirDrop sender. Protocol sources and device limits: QUICKSHARE.md.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CX_Drop.Nearby;
using Windows.Storage;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace CX_Drop.QuickShare
{
    internal sealed class AirDropSender
    {
        private readonly string name;
        private readonly CancellationTokenSource deadline;
        private readonly Action<long, long> progress;
        private readonly Action<string> status;
        private StorageFile[] files;
        private NearbyOffer offer;
        internal string Stage { get; private set; } = "准备 AirDrop 文件";
        internal AirDropSender(string name, CancellationTokenSource deadline, Action<long, long> progress, Action<string> status)
        { this.name = name; this.deadline = deadline; this.progress = progress; this.status = status; }

        internal async Task<NearbyOffer> Prepare(IReadOnlyList<StorageFile> sources)
        {
            files = sources.ToArray();
            offer = await QuickSession.DescribeFiles(files, deadline.Token);
            if (offer.Sizes.Any(n => n > uint.MaxValue)) throw new InvalidDataException("AirDrop 单个文件必须小于 4 GiB。");
            if (offer.Names.Distinct(StringComparer.OrdinalIgnoreCase).Count() != files.Length)
                throw new InvalidDataException("请将同名文件分开发送。");
            if (offer.Names.Any(n => n.StartsWith("._", StringComparison.Ordinal) || Encoding.UTF8.GetByteCount(n) > 255))
                throw new InvalidDataException("Mac 可能忽略以 ._ 开头或过长的文件名，请重命名后发送。");
            return offer;
        }

        private void Step(string stage, int timeout)
        {
            deadline.Token.ThrowIfCancellationRequested();
            Stage = stage;
            deadline.CancelAfter(timeout);
            status(stage + "…");
        }

        internal Task Send(QuickPeer peer, Action stopBeacon) => Task.Run(async () =>
        {
            Step("连接 AirDrop 设备", 25000);
            await peer.AirDrop.Exchange(peer, deadline.Token, http => Transfer(peer, http, stopBeacon));
        });

        internal static string Discover(AirDropHttp http) =>
            AirDropPlist.ReceiverName(http.Post("Discover", new Map { ["DeviceSupportFlags"] = 111611L }));

        private static string FileType(string filename)
        {
            switch (Path.GetExtension(filename).ToLowerInvariant())
            {
                case ".jpg": case ".jpeg": return "public.jpeg";
                case ".png": return "public.png";
                case ".heic": return "public.heic";
                case ".gif": return "com.compuserve.gif";
                case ".mov": return "com.apple.quicktime-movie";
                case ".mp4": return "public.mpeg-4";
                case ".mp3": return "public.mp3";
                case ".txt": return "public.plain-text";
                case ".pdf": return "com.adobe.pdf";
                case ".zip": return "public.zip-archive";
                default: return "public.data";
            }
        }

        internal void Transfer(QuickPeer peer, AirDropHttp http, Action stopBeacon = null)
        {
            Step("等待 Mac 接受 AirDrop", 90000);
            string id = Guid.NewGuid().ToString("D").ToUpperInvariant();
            var ask = new Map {
                ["TransferID"] = new Map { ["id"] = id }, ["TransferType"] = new Map { ["files"] = new Map() },
                ["SenderID"] = Guid.NewGuid().ToString("N").Substring(0, 12), ["BundleID"] = "com.apple.finder",
                ["SenderComputerName"] = name, ["SenderModelName"] = "Windows", ["ConvertMediaFormats"] = false,
                ["Items"] = new object[0], ["Files"] = offer.Names.Select((n, i) => new Map {
                    ["FileName"] = n, ["FileBomPath"] = "./" + n, ["FileType"] = FileType(n),
                    ["FileSize"] = offer.Sizes[i], ["FileIsDirectory"] = false, ["ConvertMediaFormats"] = false
                }).ToArray()
            };
            if (peer.AirDrop.Tag != null) ask["SenderIdentityAuthTag"] = peer.AirDrop.Tag;
            var answer = http.Post("Ask", ask);
            stopBeacon?.Invoke();
            if (answer.Length > 0 && AirDropPlist.ReceiverName(answer) != peer.Name)
                throw new IOException("AirDrop 设备名称已变化，请重新查找。");
            Step("向 Mac 发送文件", 60000);
            long total = offer.Total;
            http.Upload(id, total, stream =>
            {
                var archive = new Archive(stream);
                var buffer = new byte[65536];
                long sent = 0;
                DateTime last = DateTime.MinValue;
                for (int i = 0; i < files.Length; i++)
                {
                    deadline.Token.ThrowIfCancellationRequested();
                    long left = offer.Sizes[i];
                    using (var file = files[i].OpenReadAsync().AsTask(deadline.Token).GetAwaiter().GetResult())
                    using (var input = file.AsStreamForRead())
                    {
                        if (input.Length != left) throw new IOException("文件大小已变化，请重新选择。");
                        archive.Entry(i + 1, "./" + offer.Names[i], left);
                        while (left > 0)
                        {
                            deadline.Token.ThrowIfCancellationRequested();
                            int n = input.ReadAsync(buffer, 0, (int)Math.Min(left, buffer.Length), deadline.Token).GetAwaiter().GetResult();
                            if (n == 0) throw new EndOfStreamException("文件读取不完整。");
                            archive.Write(buffer, n);
                            left -= n;
                            sent += n;
                            deadline.CancelAfter(60000);
                            if ((DateTime.UtcNow - last).TotalMilliseconds >= 180)
                            { progress(sent, total); last = DateTime.UtcNow; }
                        }
                    }
                    archive.Align(4);
                }
                archive.Finish();
                progress(sent, total);
                Step("等待 AirDrop 完成确认", 60000);
            });
            deadline.Token.ThrowIfCancellationRequested();
        }

        // newc CPIO -> DVZip stored blocks -> HTTP chunks. Never stage a
        // second copy on phone storage or buffer a whole file in memory.
        private sealed class Archive
        {
            private readonly Stream output;
            private readonly byte[] block = new byte[65536 + 4];
            private readonly byte[] zeros = new byte[512];
            private int used;
            internal Archive(Stream output) { this.output = output; }
            internal void Align(int boundary) => Write(zeros, (boundary - used % boundary) % boundary);
            internal void Write(byte[] data, int size)
            {
                for (int at = 0; at < size;)
                {
                    int take = Math.Min(65536 - used, size - at);
                    Buffer.BlockCopy(data, at, block, 4 + used, take);
                    used += take;
                    at += take;
                    if (used == 65536) Flush();
                }
            }
            internal void Entry(int index, string path, long size)
            {
                byte[] name = Encoding.UTF8.GetBytes(path + "\0");
                long time = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                var fields = new long[] { index, index == 0 ? 0 : 0x81a4, 0, 0, 1, time, size, 3, 0, 0, 0, name.Length, 0 };
                byte[] header = Encoding.ASCII.GetBytes("070701" + string.Concat(fields.Select(n => n.ToString("x8", CultureInfo.InvariantCulture))));
                Write(header, header.Length);
                Write(name, name.Length);
                Align(4);
            }
            private void Text(string text)
            {
                byte[] bytes = Encoding.ASCII.GetBytes(text);
                output.Write(bytes, 0, bytes.Length);
            }
            private void Flush()
            {
                if (used == 0) return;
                block[0] = 0x80;
                block[1] = (byte)(used >> 16);
                block[2] = (byte)(used >> 8);
                block[3] = (byte)used;
                Text((used + 4).ToString("X", CultureInfo.InvariantCulture) + "\r\n");
                output.Write(block, 0, used + 4);
                Text("\r\n");
                used = 0;
            }
            internal void Finish()
            {
                Entry(0, "TRAILER!!!", 0);
                Align(512);
                Flush();
                Text("0\r\n\r\n");
            }
        }
    }
}
