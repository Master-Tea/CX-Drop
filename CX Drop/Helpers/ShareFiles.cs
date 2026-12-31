using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;

namespace CX_Drop.Helpers
{
    // The system owns these file handles until the ShareOperation finishes.
    // Device transfers read them in place. Only the HTTP choice publishes copies.
    internal static class ShareFiles
    {
        internal static async Task<IReadOnlyList<StorageFile>> ReadAsync(DataPackageView data)
        {
            if (!data.Contains(StandardDataFormats.StorageItems))
                throw new InvalidDataException("请选择文件或照片。暂不支持直接分享文字、链接或剪贴板图像。");
            return FromStorageItems(await data.GetStorageItemsAsync());
        }

        internal static IReadOnlyList<StorageFile> FromStorageItems(IReadOnlyList<IStorageItem> items)
        {
            int count = items?.Count ?? 0;
            if (count == 0) throw new InvalidDataException("没有收到文件，请在来源应用中重新选择。");
            var files = new StorageFile[count];
            for (int i = 0; i < count; i++)
            {
                if (!(items[i] is StorageFile file)) throw new InvalidDataException("不能直接分享文件夹。请打开文件夹，选择其中的文件。");
                files[i] = file;
            }
            return files;
        }

        // Only a completed, explicit HTTP share can authorize starting the server.
        // LocalSettings also works when Windows activates the main view cold.
        internal static Uri RequestServer()
        {
            var uri = new Uri("cxdrop-web:share-" + Guid.NewGuid().ToString("N"));
            var store = ApplicationData.Current.LocalSettings.Values;
            store["HttpShareExpiry"] = DateTime.UtcNow.AddMinutes(1).Ticks;
            store["HttpShareUri"] = uri.OriginalString;
            return uri;
        }

        internal static bool TakeServerRequest(Uri uri)
        {
            if (uri == null || !uri.IsAbsoluteUri) return false;
            try
            {
                var store = ApplicationData.Current.LocalSettings.Values;
                if (!store.TryGetValue("HttpShareUri", out object value) || value as string != uri.OriginalString) return false;
                store.Remove("HttpShareUri");
                return store.TryGetValue("HttpShareExpiry", out object stamp) && stamp is long expiry && expiry >= DateTime.UtcNow.Ticks;
            }
            catch (Exception) { return false; } // Never start if the request cannot be verified.
        }

        private static async Task CheckSize(StorageFile file, long limit)
        {
            if (limit > 0 && (await file.GetBasicPropertiesAsync()).Size > (ulong)limit)
                throw new InvalidDataException($"“{file.Name}”超过 HTTP 单文件上限。请调整设置或改用快速分享。");
        }

        internal static async Task<IReadOnlyList<StorageFile>> ImportHttpAsync(IReadOnlyList<StorageFile> files,
            StorageFolder temporary, StorageFolder destination, long limit, Action<int> progress, CancellationToken token)
        {
            foreach (var file in files)
            {
                token.ThrowIfCancellationRequested();
                await CheckSize(file, limit);
            }
            var work = await temporary.CreateFolderAsync("share-" + Guid.NewGuid().ToString("N"));
            var prepared = new List<StorageFile>();
            var published = new List<StorageFile>();
            try
            {
                foreach (var file in files)
                {
                    token.ThrowIfCancellationRequested();
                    progress(prepared.Count + 1);
                    var copy = await file.CopyAsync(work, file.Name, NameCollisionOption.GenerateUniqueName).AsTask(token);
                    await CheckSize(copy, limit);
                    prepared.Add(copy);
                }
                for (int i = 0; i < prepared.Count; i++)
                {
                    token.ThrowIfCancellationRequested();
                    await prepared[i].MoveAsync(destination, files[i].Name, NameCollisionOption.GenerateUniqueName);
                    published.Add(prepared[i]);
                }
                token.ThrowIfCancellationRequested();
                return published;
            }
            catch
            {
                foreach (var item in published)
                    try { await item.DeleteAsync(StorageDeleteOption.PermanentDelete); } catch { }
                throw;
            }
            finally
            {
                try { await work.DeleteAsync(StorageDeleteOption.PermanentDelete); } catch { }
            }
        }
    }
}
