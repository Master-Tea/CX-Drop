using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Windows.Storage;

namespace CX_Drop.Nearby
{
    // Only called for a previously approved upload. Do not expose a partial file
    // to the main list or to the optional browser server while bytes are arriving.
    internal static class IncomingFile
    {
        public static async Task<StorageFile> SaveAsync(Stream source, byte[] prefix, long length, string name,
            StorageFolder staging, StorageFolder destination, Action<long, long> report, CancellationTokenSource timeout)
        {
            if (!NearbyProtocol.IsSafeName(name) || prefix.Length > length)
                throw new InvalidDataException("文件名或长度无效。");
            var ct = timeout.Token;
            ct.ThrowIfCancellationRequested();
            var file = await staging.CreateFileAsync("direct-" + Guid.NewGuid().ToString("N") + ".part");
            bool saved = false;
            try
            {
                using (var target = await file.OpenStreamForWriteAsync())
                {
                    if (prefix.Length > 0) await target.WriteAsync(prefix, 0, prefix.Length, ct).ConfigureAwait(false);
                    await CopyAsync(source, target, prefix.Length, length, report, timeout).ConfigureAwait(false);
                }
                ct.ThrowIfCancellationRequested();
                await file.MoveAsync(destination, name, NameCollisionOption.GenerateUniqueName);
                saved = true;
                return file;
            }
            finally
            {
                if (!saved)
                {
                    try { await file.DeleteAsync(StorageDeleteOption.PermanentDelete); } catch { }
                }
            }
        }

        internal static async Task CopyAsync(Stream source, Stream target, long done, long total,
            Action<long, long> report, CancellationTokenSource timeout)
        {
            var ct = timeout.Token;
            var buffer = new byte[128 * 1024];
            DateTime last = DateTime.MinValue;
            while (done < total)
            {
                int count = (int)Math.Min(total - done, buffer.Length);
                await NearbyProtocol.ReadExactlyAsync(source, buffer, count, ct).ConfigureAwait(false);
                await target.WriteAsync(buffer, 0, count, ct).ConfigureAwait(false);
                timeout.CancelAfter(TimeSpan.FromSeconds(60));
                done += count;
                var now = DateTime.UtcNow;
                if (done < total && (now - last).TotalMilliseconds >= 200)
                {
                    last = now;
                    report(done, total);
                }
            }
            await target.FlushAsync(ct).ConfigureAwait(false);
            report(total, total);
        }
    }
}
