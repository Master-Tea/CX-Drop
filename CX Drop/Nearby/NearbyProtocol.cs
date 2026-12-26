using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Windows.Data.Json;
using Windows.Security.Cryptography;
using Windows.Security.Cryptography.Core;
using Windows.Storage;

namespace CX_Drop.Nearby
{
    // Match a peer by its temporary identifier, even when display names coincide.
    internal sealed class NearbyPeer
    {
        public string Id { get; private set; }
        public string Address { get; private set; }
        public bool Desktop { get; private set; }
        public bool CanRelay { get; private set; }
        private readonly string displayName;
        public string Name => (displayName.Length > 0 ? displayName : Desktop ? "电脑" : "手机") + " · " + Id.Substring(0, 4).ToUpperInvariant();
        public string Label => Name + "     " + Address;

        public NearbyPeer(string address, bool desktop, bool canRelay, string id = null, string name = null)
        {
            displayName = Helpers.TransferName.Clean(name);
            Id = id ?? Guid.NewGuid().ToString("N");
            Address = address;
            Desktop = desktop;
            CanRelay = desktop && canRelay;
        }

        public JsonObject Describe(bool query = false)
        {
            return new JsonObject
            {
                ["cxDrop"] = JsonValue.CreateStringValue("nearby-1"),
                ["id"] = JsonValue.CreateStringValue(Id),
                ["name"] = JsonValue.CreateStringValue(displayName),
                ["desktop"] = JsonValue.CreateBooleanValue(Desktop),
                ["relay"] = JsonValue.CreateBooleanValue(CanRelay),
                ["query"] = JsonValue.CreateBooleanValue(query)
            };
        }

        public static NearbyPeer Parse(JsonObject data, string sourceAddress)
        {
            Guid id;
            if (data.GetNamedString("cxDrop", "") != "nearby-1" ||
                !Guid.TryParseExact(data.GetNamedString("id", ""), "N", out id))
                throw new InvalidDataException("对方未开启 CX Drop 附近互传。");
            return new NearbyPeer(sourceAddress, data.GetNamedBoolean("desktop"),
                data.GetNamedBoolean("relay"), id.ToString("N"), data.GetNamedString("name", ""));
        }
    }

    internal sealed class NearbyOffer
    {
        public NearbyPeer Sender;
        public bool Relay;
        public string[] Names;
        public long[] Sizes;
        public long Total => Sizes.Sum();
    }

    internal sealed class ReceivedBatch
    {
        public NearbyOffer Offer;
        public IReadOnlyList<StorageFile> Files;
    }

    // One TCP connection per batch. Length-prefixed UTF-8 JSON controls each phase.
    // File bodies use the accepted sizes, each followed by a 32-byte SHA-256 digest.
    internal static class NearbyProtocol
    {
        public const int MaxFiles = 100;
        private const int MaxHeader = 128 * 1024;
        private const int BufferSize = 64 * 1024;
        private static readonly TimeSpan Idle = TimeSpan.FromSeconds(45);
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);

        internal static async Task ReadExactlyAsync(Stream input, byte[] bytes, int count, CancellationToken ct)
        {
            int offset = 0;
            while (offset < count)
            {
                int n = await input.ReadAsync(bytes, offset, count - offset, ct).ConfigureAwait(false);
                if (n == 0) throw new EndOfStreamException("对方已断开，传输未完成。");
                offset += n;
            }
        }

        private static async Task WriteFrameAsync(Stream output, JsonObject data, CancellationToken ct)
        {
            var bytes = Utf8.GetBytes(data.Stringify());
            if (bytes.Length > MaxHeader) throw new InvalidDataException("文件列表过长，请分批发送。");
            var length = BitConverter.GetBytes(bytes.Length);
            await output.WriteAsync(length, 0, length.Length, ct).ConfigureAwait(false);
            await output.WriteAsync(bytes, 0, bytes.Length, ct).ConfigureAwait(false);
            await output.FlushAsync(ct).ConfigureAwait(false);
        }

        private static async Task<JsonObject> ReadFrameAsync(Stream input, CancellationToken ct)
        {
            var length = new byte[4];
            await ReadExactlyAsync(input, length, 4, ct).ConfigureAwait(false);
            int size = BitConverter.ToInt32(length, 0);
            if (size < 2 || size > MaxHeader) throw new InvalidDataException("无法识别对方发送的数据。");
            var bytes = new byte[size];
            await ReadExactlyAsync(input, bytes, size, ct).ConfigureAwait(false);
            return JsonObject.Parse(Utf8.GetString(bytes, 0, size));
        }

        private static Task ReplyAsync(Stream output, string status, CancellationToken ct)
        {
            return WriteFrameAsync(output, new JsonObject { ["status"] = JsonValue.CreateStringValue(status) }, ct);
        }

        internal static async Task<NearbyPeer> ReadPeerAsync(Stream input, string address, CancellationToken ct)
        {
            return NearbyPeer.Parse(await ReadFrameAsync(input, ct).ConfigureAwait(false), address);
        }

        public static Task EndProbeAsync(Stream output, CancellationToken ct) => ReplyAsync(output, "probe", ct);

        internal static bool IsSafeName(string name)
        {
            return !string.IsNullOrWhiteSpace(name) && name.Length <= 255 &&
                !name.EndsWith(".") && !name.EndsWith(" ") && name.IndexOfAny("\\/:*?\"<>|".ToCharArray()) < 0 &&
                !name.Any(c => char.IsControl(c) || (c >= '\u202a' && c <= '\u202e') || (c >= '\u2066' && c <= '\u2069'));
        }

        private static NearbyOffer ParseOffer(JsonObject data, string address, bool canRelay)
        {
            var items = data.GetNamedArray("files");
            if (items.Count < 1 || items.Count > MaxFiles) throw new InvalidDataException();
            var offer = new NearbyOffer
            {
                Sender = NearbyPeer.Parse(data.GetNamedObject("from"), address),
                Relay = data.GetNamedBoolean("relay") && canRelay,
                Names = new string[items.Count], Sizes = new long[items.Count]
            };
            for (int i = 0; i < items.Count; i++)
            {
                var item = items[i].GetObject();
                string name = item.GetNamedString("name");
                double size = item.GetNamedNumber("size");
                if (!IsSafeName(name) || size < 0 || size > 9007199254740991L || size != Math.Truncate(size))
                    throw new InvalidDataException("文件名或长度无效。");
                offer.Names[i] = name;
                offer.Sizes[i] = (long)size;
            }
            return offer;
        }

        public static async Task SendAsync(Stream input, Stream output, NearbyPeer local, NearbyPeer target,
            IReadOnlyList<StorageFile> files, bool relay, Action<long, long> progress, CancellationTokenSource timeout)
        {
            var ct = timeout.Token;
            var remote = await ReadPeerAsync(input, target.Address, ct).ConfigureAwait(false);
            if (remote.Id != target.Id || (relay && !remote.CanRelay))
                throw new InvalidDataException("设备已变化，请重新选择。");
            if (files.Count == 0 || files.Count > MaxFiles) throw new InvalidDataException("每批可发送 1 至 100 个文件。");
            timeout.CancelAfter(Idle);
            var list = new JsonArray();
            var sizes = new long[files.Count];
            for (int i = 0; i < files.Count; i++)
            {
                if (!IsSafeName(files[i].Name)) throw new InvalidDataException("文件名含有不支持的字符。");
                sizes[i] = checked((long)(await files[i].GetBasicPropertiesAsync()).Size);
                list.Add(new JsonObject
                {
                    ["name"] = JsonValue.CreateStringValue(files[i].Name),
                    ["size"] = JsonValue.CreateNumberValue(sizes[i])
                });
            }
            await WriteFrameAsync(output, new JsonObject
            {
                ["from"] = local.Describe(), ["relay"] = JsonValue.CreateBooleanValue(relay), ["files"] = list
            }, ct).ConfigureAwait(false);
            timeout.CancelAfter(TimeSpan.FromSeconds(75));
            var status = (await ReadFrameAsync(input, ct).ConfigureAwait(false)).GetNamedString("status");
            if (status == "limit") throw new InvalidDataException("文件超过接收方设置的单文件大小上限。");
            if (status != "accept") throw new InvalidDataException("对方拒绝了传输或未及时确认。");
            timeout.CancelAfter(Idle);
            var meter = new Meter(sizes.Sum(), progress);
            for (int i = 0; i < files.Count; i++)
            {
                using (var source = await files[i].OpenStreamForReadAsync())
                {
                    if (source.Length != sizes[i]) throw new IOException("文件大小已变化，请重新发送。");
                    var digest = await CopyAsync(source, output, sizes[i], meter, timeout).ConfigureAwait(false);
                    await output.WriteAsync(digest, 0, digest.Length, ct).ConfigureAwait(false);
                }
            }
            await output.FlushAsync(ct).ConfigureAwait(false);
            var result = await ReadFrameAsync(input, ct).ConfigureAwait(false);
            if (result.GetNamedString("status") != "saved") throw new IOException("接收方未确认保存。");
        }

        public static async Task<ReceivedBatch> ReceiveAsync(Stream input, Stream output, NearbyPeer local,
            string remoteAddress, long sizeLimit, Func<NearbyOffer, CancellationToken, Task<bool>> confirm,
            StorageFolder staging, StorageFolder destination, Action<long, long> progress, CancellationTokenSource timeout)
        {
            var ct = timeout.Token;
            await WriteFrameAsync(output, local.Describe(), ct).ConfigureAwait(false);
            var request = await ReadFrameAsync(input, ct).ConfigureAwait(false);
            if (request.GetNamedString("status", "") == "probe") return null;
            var offer = ParseOffer(request, remoteAddress, local.CanRelay);
            if (sizeLimit > 0 && offer.Sizes.Any(s => s > sizeLimit))
            {
                await ReplyAsync(output, "limit", ct).ConfigureAwait(false);
                return null;
            }
            timeout.CancelAfter(TimeSpan.FromSeconds(70));
            if (!await confirm(offer, ct).ConfigureAwait(false))
            {
                await ReplyAsync(output, "decline", ct).ConfigureAwait(false);
                return null;
            }
            timeout.CancelAfter(Idle);
            var pending = await staging.CreateFolderAsync("cx-nearby-" + Guid.NewGuid().ToString("N"));
            try
            {
                await ReplyAsync(output, "accept", ct).ConfigureAwait(false);
                var meter = new Meter(offer.Total, progress);
                var files = new List<StorageFile>();
                for (int i = 0; i < offer.Names.Length; i++)
                {
                    var file = await pending.CreateFileAsync(i + ".part");
                    byte[] digest;
                    using (var dest = await file.OpenStreamForWriteAsync())
                    {
                        digest = await CopyAsync(input, dest, offer.Sizes[i], meter, timeout).ConfigureAwait(false);
                        await dest.FlushAsync(ct).ConfigureAwait(false);
                    }
                    var expected = new byte[digest.Length];
                    await ReadExactlyAsync(input, expected, expected.Length, ct).ConfigureAwait(false);
                    if (!expected.SequenceEqual(digest)) throw new InvalidDataException("文件校验失败，请重新发送。");
                    files.Add(file);
                }
                // Only publish the verified batch. Never overwrite an existing file.
                ct.ThrowIfCancellationRequested();
                for (int i = 0; i < files.Count; i++)
                {
                    timeout.CancelAfter(Idle);
                    await files[i].MoveAsync(destination, offer.Names[i], NameCollisionOption.GenerateUniqueName);
                }
                // A disconnected sender cannot undo a completed local save.
                try { await ReplyAsync(output, "saved", ct).ConfigureAwait(false); }
                catch (Exception ex) when (ex is IOException || ex is ObjectDisposedException || ex is OperationCanceledException) { }
                return new ReceivedBatch { Offer = offer, Files = files };
            }
            finally
            {
                try { await pending.DeleteAsync(StorageDeleteOption.PermanentDelete); } catch { }
            }
        }

        private sealed class Meter
        {
            private readonly long _total;
            private readonly Action<long, long> _report;
            private long _current;
            private DateTime _last;

            public Meter(long total, Action<long, long> report) { _total = total; _report = report; }
            public void Add(int count)
            {
                _current += count;
                var now = DateTime.UtcNow;
                if (_current == _total || (now - _last).TotalMilliseconds > 180)
                {
                    _last = now;
                    _report(_current, _total);
                }
            }
        }

        private static async Task<byte[]> CopyAsync(Stream source, Stream dest, long remaining, Meter meter,
            CancellationTokenSource timeout)
        {
            var hash = HashAlgorithmProvider.OpenAlgorithm(HashAlgorithmNames.Sha256).CreateHash();
            var buffer = new byte[BufferSize];
            while (remaining > 0)
            {
                int count = (int)Math.Min(remaining, buffer.Length);
                await ReadExactlyAsync(source, buffer, count, timeout.Token).ConfigureAwait(false);
                hash.Append(buffer.AsBuffer(0, count));
                await dest.WriteAsync(buffer, 0, count, timeout.Token).ConfigureAwait(false);
                remaining -= count;
                timeout.CancelAfter(Idle);
                meter.Add(count);
            }
            byte[] digest;
            CryptographicBuffer.CopyToByteArray(hash.GetValueAndReset(), out digest);
            return digest;
        }
    }
}
