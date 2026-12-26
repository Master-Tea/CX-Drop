using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Windows.Storage;
using Windows.Storage.FileProperties;
using Windows.UI.Xaml.Media.Imaging;
using CX_Drop.Models;

namespace CX_Drop.Helpers
{
    internal static class FilePreview
    {
        // Use the supplied handle, including files obtained via the Share contract.
        // Never reopen a shared file by its path or decode a full-size photo for a row.
        private static readonly SemaphoreSlim readers = new SemaphoreSlim(2, 2);
        internal static string Size(long size) => size < 1024 ? $"{size} B" : size < 1048576 ? $"{size / 1024.0:0.#} KB" :
            size < 1073741824 ? $"{size / 1048576.0:0.##} MB" : $"{size / 1073741824.0:0.##} GB";

        internal static BitmapImage Icon(string name)
        {
            string icon;
            switch (Path.GetExtension(name)?.ToLowerInvariant())
            {
                case ".jpg": case ".jpeg": case ".bmp": case ".gif": case ".png": case ".webp": case ".heic": case ".tiff": icon = "png"; break;
                case ".mp4": case ".mov": case ".avi": case ".wmv": case ".mkv": case ".webm": icon = "video"; break;
                case ".mp3": case ".aac": case ".wav": case ".ogg": case ".flac": case ".m4a": icon = "MediaPlayerFileExtension"; break;
                case ".zip": case ".7z": case ".gz": icon = "zip"; break;
                case ".rar": icon = "RAR"; break;
                case ".doc": case ".docx": icon = "docx"; break;
                case ".xls": case ".xlsx": icon = "xlsx"; break;
                case ".ppt": case ".pptx": icon = "pptx"; break;
                case ".pdf": icon = "pdf"; break;
                case ".txt": case ".md": case ".log": case ".csv": icon = "txt"; break;
                case ".exe": icon = "exe"; break;
                case ".crf": icon = "CRF%20ICON"; break;
                case ".heif": icon = "png"; break;
                case ".rtf": case ".odt": case ".ods": case ".odp": case ".dotx": case ".potx":
                    icon = Path.GetExtension(name).Substring(1).ToLowerInvariant(); break;
                case ".ttf": case ".otf": icon = "font"; break;
                case ".html": case ".htm": icon = "html"; break;
                default: icon = "other"; break;
            }
            return new BitmapImage { DecodePixelWidth = 96, UriSource = new Uri("ms-appx:///Assets/File%20icon/" + icon + ".png") };
        }

        internal static void Recycle(FileItem item)
        {
            var request = item.Preview;
            item.Preview = null;
            if (request != null) Nearby.TransferCleanup.Try(request.Cancel);
            item.Icon = null;
        }

        internal static async Task LoadAsync(FileItem item, CancellationToken view)
        {
            if (item.Preview != null || item.Icon != null || view.IsCancellationRequested) return;
            var request = item.Preview = CancellationTokenSource.CreateLinkedTokenSource(view);
            var token = request.Token;
            try
            {
                await readers.WaitAsync(token);
                try
                {
                    token.ThrowIfCancellationRequested();
                    if (item.Icon == null) item.Icon = Icon(item.FileName);
                    var file = item.Source ?? await StorageFile.GetFileFromPathAsync(item.FilePath).AsTask(token);
                    if (item.Source != null)
                    {
                        var props = await file.GetBasicPropertiesAsync().AsTask(token);
                        token.ThrowIfCancellationRequested();
                        item.SetMetadata((long)props.Size, props.DateModified);
                    }
                    using (var thumbnail = await file.GetThumbnailAsync(ThumbnailMode.SingleItem, 96, ThumbnailOptions.ResizeThumbnail).AsTask(token))
                    {
                        if (thumbnail == null || thumbnail.Type != ThumbnailType.Image) return;
                        token.ThrowIfCancellationRequested();
                        var bmp = new BitmapImage { DecodePixelWidth = 96 };
                        await bmp.SetSourceAsync(thumbnail).AsTask(token);
                        if (!token.IsCancellationRequested) item.Icon = bmp;
                    }
                }
                finally { readers.Release(); }
            }
            catch (OperationCanceledException) { }
            catch { if (!token.IsCancellationRequested && item.FileSize < 0) item.MarkUnavailable(); }
            finally
            {
                if (item.Preview == request)
                {
                    item.Preview = null;
                    if (token.IsCancellationRequested) item.Icon = null;
                }
                request.Dispose();
            }
        }
    }
}
