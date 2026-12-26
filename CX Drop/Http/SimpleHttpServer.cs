using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Windows.Foundation;
using Windows.Networking;
using Windows.Networking.Sockets;
using Windows.Storage;
using Windows.Storage.Streams;
using CX_Drop.Models;
using Windows.UI.Core;
using CX_Drop.Helpers;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.ApplicationModel;

namespace CX_Drop.Http
{
    public class SimpleHttpServer
    {
        private StreamSocketListener _listener;
        private readonly CoreDispatcher _dispatcher;
        private string _displayName;
        private bool _useIPv6;
        public int Port { get; private set; }
        public bool IsRunning { get; private set; }
        public ObservableCollection<FileItem> FileList { get; set; }
        public string Password { get; set; }

        // cache packaged icon files
        private static List<StorageFile> _iconFiles;

        public SimpleHttpServer(int port, ObservableCollection<FileItem> fileList, string password = null, bool useIPv6 = false)
        {
            _dispatcher = Windows.UI.Xaml.Window.Current.Dispatcher;
            Port = port;
            FileList = fileList;
            Password = password;
            _useIPv6 = useIPv6;
        }

        public async Task<bool> StartAsync()
        {
            if (IsRunning) return true;
            _displayName = System.Net.WebUtility.HtmlEncode(await TransferName.LoadAsync());

            // Dispose previous listener if any
            try
            {
                if (_listener != null)
                {
                    try { _listener.ConnectionReceived -= Listener_ConnectionReceived; } catch { }
                    try { _listener.Dispose(); } catch { }
                    _listener = null;
                    await Task.Delay(150); // allow OS to release
                }
            }
            catch { }

            _listener = new StreamSocketListener();
            _listener.ConnectionReceived += Listener_ConnectionReceived;

            try
            {
                if (_useIPv6)
                {
                    var anyIpv6 = new HostName("::");
                    await _listener.BindEndpointAsync(anyIpv6, Port.ToString());
                }
                else
                {
                    await _listener.BindServiceNameAsync(Port.ToString());
                }
                IsRunning = true;
                return true;
            }
            catch
            {
                try { _listener.ConnectionReceived -= Listener_ConnectionReceived; } catch { }
                try { _listener.Dispose(); } catch { }
                _listener = null;
                IsRunning = false;
                return false;
            }
        }

        public async Task StopAsync()
        {
            if (!IsRunning && _listener == null) return;

            try
            {
                if (_listener != null)
                {
                    try { _listener.ConnectionReceived -= Listener_ConnectionReceived; } catch { }
                    try { _listener.Dispose(); } catch { }
                    _listener = null;
                }
            }
            catch { }

            // allow OS to release socket
            await Task.Delay(150);

            IsRunning = false;
        }

        private async void Listener_ConnectionReceived(StreamSocketListener sender, StreamSocketListenerConnectionReceivedEventArgs args)
        {
            try
            {
                using (var input = args.Socket.InputStream)
                using (var output = args.Socket.OutputStream)
                {
                    var reader = new DataReader(input) { InputStreamOptions = InputStreamOptions.Partial };
                    // Read request headers (basic) by reading bytes and searching for CRLFCRLF in the byte stream.
                    var accum = new List<byte>();
                    bool headersEnded = false;
                    while (!headersEnded)
                    {
                        uint loaded = await reader.LoadAsync(1024);
                        if (loaded == 0) break;
                        var chunk = new byte[loaded];
                        reader.ReadBytes(chunk);
                        accum.AddRange(chunk);
                        var sep = Encoding.UTF8.GetBytes("\r\n\r\n");
                        var hdrEnd = IndexOf(accum.ToArray(), sep, 0);
                        if (hdrEnd >= 0)
                        {
                            headersEnded = true;
                            break;
                        }
                        if (accum.Count > 64 * 1024) break;
                    }
                    var headerBytesAll = accum.ToArray();
                    var headerEndIndex = IndexOf(headerBytesAll, Encoding.UTF8.GetBytes("\r\n\r\n"), 0);
                    string headersOnly = string.Empty;
                    if (headerEndIndex >= 0)
                    {
                        headersOnly = Encoding.UTF8.GetString(headerBytesAll, 0, headerEndIndex);
                    }
                    var lines = headersOnly.Split(new[] { "\r\n" }, StringSplitOptions.None);
                     if (lines.Length == 0) return;
                     var requestLine = lines[0].Split(' ');
                     var method = requestLine[0];
                     var url = requestLine.Length > 1 ? requestLine[1] : "/";
                    // strip query string if present
                    var urlPath = url.Split(new[] { '?', '#' })[0];
                    var query = string.Empty;
                    var queryIndex = url.IndexOf('?');
                    if (queryIndex >= 0)
                    {
                        query = url.Substring(queryIndex + 1);
                        var fragmentIndex = query.IndexOf('#');
                        if (fragmentIndex >= 0) query = query.Substring(0, fragmentIndex);
                    }
                    var qs = ParseQueryString(query);
                     var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                     for (int i = 1; i < lines.Length; i++)
                     {
                         var idx = lines[i].IndexOf(':');
                         if (idx > 0)
                         {
                             var name = lines[i].Substring(0, idx).Trim();
                             var val = lines[i].Substring(idx + 1).Trim();
                             headers[name] = val;
                         }
                     }

                     // Determine the request body length. The body itself is streamed by the
                     // route handlers so large uploads never have to be buffered in memory.
                     ulong contentLength = 0;
                     if (headers.ContainsKey("Content-Length")) ulong.TryParse(headers["Content-Length"], out contentLength);

                     // Bytes that were already read past the header terminator while looking for CRLFCRLF.
                     byte[] bodyPrefix = new byte[0];
                     if (headerEndIndex >= 0 && headerBytesAll.Length > headerEndIndex + 4)
                     {
                         bodyPrefix = headerBytesAll.Skip(headerEndIndex + 4).ToArray();
                     }

                     // Handle routes
                     if (method == "GET" && (urlPath == "/" || urlPath == "/index.html"))
                    {
                        var html = GetWebPageHtml();
                        var noCache = new Dictionary<string, string>
                        {
                            { "Cache-Control", "no-cache, no-store, must-revalidate" },
                            { "Pragma", "no-cache" },
                            { "Expires", "0" }
                        };
                        await WriteStringResponseAsync(output, html, "200 OK", "text/html; charset=utf-8", noCache);
                    }
                    else if (method == "GET" && urlPath.StartsWith("/files/"))
                    {
                        var fileName = Uri.UnescapeDataString(urlPath.Substring(7));
                        var file = (await SnapshotAsync()).FirstOrDefault(f => f.FileName == fileName);
                        if (file != null)
                        {
                            try
                            {
                                var storageFile = await StorageFile.GetFileFromPathAsync(file.FilePath);
                                using (var stream = await storageFile.OpenStreamForReadAsync())
                                {
                                    var contentType = GetContentType(storageFile.Name);
                                    try { contentType = storageFile.ContentType; } catch { }
                                    var ext = Path.GetExtension(storageFile.Name).ToLowerInvariant();
                                    if (ext == ".webp") contentType = "image/webp";
                                    else if (ext == ".heic") contentType = "image/heic";
                                    else if (ext == ".heif") contentType = "image/heif";
                                    var isImage = (contentType ?? "").StartsWith("image/");
                                    await WriteBinaryResponseAsync(output, stream, contentType ?? "application/octet-stream", storageFile.Name, inline: isImage);
                                }
                            }
                            catch
                            {
                                await WriteStringResponseAsync(output, "Not Found", "404 Not Found", "text/plain");
                            }
                        }
                        else
                        {
                            await WriteStringResponseAsync(output, "Not Found", "404 Not Found", "text/plain");
                        }
                    }
                    else if (method == "GET" && urlPath.StartsWith("/icons/"))
                    {
                        var iconName = Uri.UnescapeDataString(urlPath.Substring(7));
                        try
                        {
                            var pkg = Package.Current;
                            var installed = pkg.InstalledLocation;
                            var assets = await installed.GetFolderAsync("Assets");
                            var iconsFolder = await assets.GetFolderAsync("File icon");
                            var iconFile = await iconsFolder.GetFileAsync(iconName);
                            using (var stream = await iconFile.OpenStreamForReadAsync())
                            {
                                var ct = "image/png";
                                if (iconFile.FileType.Equals(".svg", StringComparison.OrdinalIgnoreCase)) ct = "image/svg+xml";
                                else if (iconFile.FileType.Equals(".ico", StringComparison.OrdinalIgnoreCase)) ct = "image/x-icon";
                                await WriteBinaryResponseAsync(output, stream, ct, iconFile.Name, inline: true);
                            }
                        }
                        catch
                        {
                            await WriteStringResponseAsync(output, "Not Found", "404 Not Found", "text/plain");
                        }
                    }
                    else if (method == "GET" && urlPath == "/list")
                    {
                        // return JSON list manually
                        await EnsureIconFilesLoadedAsync();
                        var sbj = new StringBuilder();
                        sbj.Append("[");
                        var files = await SnapshotAsync();
                        if (files.Count > 0)
                        {
                            for (int i = 0; i < files.Count; i++)
                            {
                                var f = files[i];
                                var iconName = await DetermineIconNameForFileAsync(f);
                                var iconPath = string.IsNullOrEmpty(iconName) ? string.Empty : "/icons/" + Uri.EscapeDataString(iconName.Replace('\\','/'));
                                sbj.Append('{');
                                sbj.AppendFormat("\"FileName\":\"{0}\",", JsonEscape(f.FileName));
                                sbj.AppendFormat("\"FileSize\":{0},", f.FileSize);
                                sbj.AppendFormat("\"UploadTime\":\"{0}\",", f.UploadTime.ToString("o"));
                                sbj.AppendFormat("\"Icon\":\"{0}\"", JsonEscape(iconPath));
                                sbj.Append('}');
                                if (i < files.Count - 1) sbj.Append(',');
                            }
                        }
                        sbj.Append("]");
                        var extra = new Dictionary<string, string>
                        {
                            { "Cache-Control", "no-cache, no-store, must-revalidate" },
                            { "Pragma", "no-cache" },
                            { "Expires", "0" }
                        };
                        await WriteStringResponseAsync(output, sbj.ToString(), "200 OK", "application/json; charset=utf-8", extra);
                    }
                    else if (method == "GET" && urlPath == "/zip")
                    {
                        await HandleZipDownloadAsync(output, qs);
                    }
                    else if (method == "GET" && urlPath == "/upload/status")
                    {
                        await HandleUploadStatusAsync(output, qs);
                    }
                    else if (method == "POST" && urlPath == "/upload/reset")
                    {
                        await HandleUploadResetAsync(output, qs);
                    }
                    else if (method == "POST" && urlPath == "/upload")
                    {
                        var uploadContentType = headers.ContainsKey("Content-Type") ? headers["Content-Type"] : string.Empty;
                        if (uploadContentType.StartsWith("multipart/", StringComparison.OrdinalIgnoreCase))
                        {
                            // The web page streams raw files now; stale multipart clients are rejected
                            // instead of buffering the whole request body in memory.
                            await WriteStringResponseAsync(output, "{\"ok\":false,\"error\":\"multipart_not_supported\"}", "400 Bad Request", "application/json; charset=utf-8");
                        }
                        else if (GetUploadId(qs) != null)
                        {
                            await HandleUploadChunkAsync(output, reader, bodyPrefix, contentLength, qs);
                        }
                        else
                        {
                            await HandleUploadStreamAsync(output, reader, bodyPrefix, contentLength, qs);
                        }
                    }
                    else
                    {
                        await WriteStringResponseAsync(output, "Not Found", "404 Not Found", "text/plain");
                    }
                }
            }
            catch
            {
                // ignore
            }
        }

        private async Task WriteStringResponseAsync(IOutputStream output, string content, string status = "200 OK", string contentType = "text/plain")
        {
            await WriteStringResponseAsync(output, content, status, contentType, null);
        }

        private async Task WriteStringResponseAsync(IOutputStream output, string content, string status = "200 OK", string contentType = "text/plain", IDictionary<string, string> extraHeaders = null)
        {
            var resp = new StringBuilder();
            resp.AppendFormat("HTTP/1.1 {0}\r\n", status);
            resp.AppendFormat("Content-Type: {0}\r\n", contentType);
            if (extraHeaders != null)
            {
                foreach (var kv in extraHeaders)
                {
                    resp.AppendFormat("{0}: {1}\r\n", kv.Key, kv.Value);
                }
            }
            var bytes = Encoding.UTF8.GetBytes(content);
            resp.AppendFormat("Content-Length: {0}\r\n", bytes.Length);
            resp.Append("Connection: close\r\n");
            resp.Append("\r\n");
            var headerBytes = Encoding.UTF8.GetBytes(resp.ToString());
            await output.WriteAsync(headerBytes.AsBuffer());
            await output.WriteAsync(bytes.AsBuffer());
            await output.FlushAsync();
        }

        private async Task WriteBinaryResponseAsync(IOutputStream output, Stream stream, string contentType, string fileName, bool inline = false)
        {
            var resp = new StringBuilder();
            resp.AppendFormat("HTTP/1.1 200 OK\r\n");
            resp.AppendFormat("Content-Type: {0}\r\n", contentType);
            resp.AppendFormat("Content-Disposition: {0}; filename=\"{1}\"\r\n", inline ? "inline" : "attachment", fileName);
            resp.AppendFormat("Content-Length: {0}\r\n", stream.Length);
            resp.Append("Connection: close\r\n");
            resp.Append("\r\n");
            var headerBytes = Encoding.UTF8.GetBytes(resp.ToString());
            await output.WriteAsync(headerBytes.AsBuffer());
            stream.Position = 0;
            var buffer = new byte[64 * 1024];
            int read;
            while ((read = await stream.ReadAsync(buffer, 0, buffer.Length)) > 0)
            {
                await output.WriteAsync(buffer.AsBuffer(0, read));
            }
            await output.FlushAsync();
        }

        private async Task WriteRedirectAsync(IOutputStream output, string location)
        {
            var resp = new StringBuilder();
            resp.AppendFormat("HTTP/1.1 302 Found\r\n");
            resp.AppendFormat("Location: {0}\r\n", location);
            resp.Append("Connection: close\r\n");
            resp.Append("\r\n");
            var headerBytes = Encoding.UTF8.GetBytes(resp.ToString());
            await output.WriteAsync(headerBytes.AsBuffer());
            await output.FlushAsync();
        }

        private static string JsonEscape(string s)
        {
            if (string.IsNullOrEmpty(s)) return string.Empty;
            return s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", "\\r").Replace("\n", "\\n");
        }

        private static bool IsImageFile(string fileName)
        {
            var ext = Path.GetExtension(fileName ?? string.Empty);
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                ".jpg", ".jpeg", ".png", ".gif", ".bmp", ".webp", ".heic", ".heif"
            }.Contains(ext);
        }

        private static string GetContentType(string fileName)
        {
            switch (Path.GetExtension(fileName ?? string.Empty).ToLowerInvariant())
            {
                case ".jpg":
                case ".jpeg": return "image/jpeg";
                case ".png": return "image/png";
                case ".gif": return "image/gif";
                case ".bmp": return "image/bmp";
                case ".webp": return "image/webp";
                case ".heic": return "image/heic";
                case ".heif": return "image/heif";
                default: return "application/octet-stream";
            }
        }

        private async Task EnsureIconFilesLoadedAsync()
        {
            if (_iconFiles != null) return;
            try
            {
                var pkg = Package.Current;
                var installed = pkg.InstalledLocation;
                var assets = await installed.GetFolderAsync("Assets");
                var iconsFolder = await assets.GetFolderAsync("File icon");
                var files = await iconsFolder.GetFilesAsync();
                _iconFiles = files.ToList();
            }
            catch
            {
                _iconFiles = new List<StorageFile>();
            }
        }

        private async Task<string> DetermineIconNameForFileAsync(FileItem f)
        {
            // If the file is an image, prefer serving the image thumbnail directly from /files/; do not return a package icon
            if (f != null && f.IsImage)
            {
                return null;
            }

            await EnsureIconFilesLoadedAsync();
            if (_iconFiles == null || !_iconFiles.Any()) return null;
            var ext = Path.GetExtension(f.FileName ?? "").ToLowerInvariant();
            // audio prefer MediaPlayerFileExtension.png
            var audioExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".mp3", ".wav", ".ogg", ".m4a", ".aac", ".flac" };
            if (!string.IsNullOrEmpty(ext) && audioExts.Contains(ext))
            {
                var media = _iconFiles.FirstOrDefault(x => string.Equals(x.Name, "MediaPlayerFileExtension.png", StringComparison.OrdinalIgnoreCase)
                                                          || x.Name.IndexOf("MediaPlayerFileExtension", StringComparison.OrdinalIgnoreCase) >= 0
                                                          || x.Name.IndexOf("media", StringComparison.OrdinalIgnoreCase) >= 0);
                if (media != null) return media.Name;
            }

            var map = new Dictionary<string, string[]>
            {
                { ".jpg", new[]{"image","jpg","photo","picture"} },
                { ".jpeg", new[]{"image","jpeg","jpg","photo","picture"} },
                { ".png", new[]{"image","png","photo","picture"} },
                { ".gif", new[]{"image","gif","photo","picture"} },
                { ".bmp", new[]{"image","bmp","photo","picture"} },
                { ".webp", new[]{"image","webp","photo","picture"} },
                { ".heic", new[]{"image","heic","photo","picture"} },
                { ".heif", new[]{"image","heif","photo","picture"} },
                { ".crf", new[]{"CRF ICON","crf"} },
                { ".mp4", new[]{"video","mp4","movie"} },
                { ".mkv", new[]{"video","mkv","movie"} },
                { ".avi", new[]{"video","avi","movie"} },
                { ".pdf", new[]{"pdf","acrobat"} },
                { ".doc", new[]{"word","doc"} },
                { ".docx", new[]{"word","docx","doc"} },
                { ".xls", new[]{"excel","xls"} },
                { ".xlsx", new[]{"excel","xlsx"} },
                { ".ppt", new[]{"ppt","powerpoint","pptx"} },
                { ".pptx", new[]{"ppt","powerpoint","pptx"} },
                { ".zip", new[]{"zip","archive","compress"} },
                { ".rar", new[]{"rar","archive"} },
                { ".7z", new[]{"7z","archive"} },
                { ".txt", new[]{"text","txt"} }
            };

            var keywords = new List<string>();
            if (!string.IsNullOrEmpty(ext) && map.ContainsKey(ext)) keywords.AddRange(map[ext]);
            keywords.AddRange(new[] { ext?.TrimStart('.') ?? "", "file", "document" });

            foreach (var kw in keywords.Where(k => !string.IsNullOrWhiteSpace(k)))
            {
                var found = _iconFiles.FirstOrDefault(x => x.Name.IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0
                                                           && x.Name.IndexOf("MediaPlayerFileExtension", StringComparison.OrdinalIgnoreCase) < 0);
                if (found != null) return found.Name;
            }

            var other = _iconFiles.FirstOrDefault(x => x.Name.IndexOf("other", StringComparison.OrdinalIgnoreCase) >= 0 || x.Name.Equals("other.png", StringComparison.OrdinalIgnoreCase));
            if (other != null) return other.Name;

            var any = _iconFiles.FirstOrDefault(x => x.FileType.Equals(".png", StringComparison.OrdinalIgnoreCase) || x.FileType.Equals(".svg", StringComparison.OrdinalIgnoreCase) || x.FileType.Equals(".ico", StringComparison.OrdinalIgnoreCase));
            return any?.Name;
        }

        // Streams the raw request body directly to a file on disk. Memory usage stays
        // constant regardless of file size, so multi-GB uploads no longer exhaust RAM.
        private async Task HandleUploadStreamAsync(IOutputStream output, DataReader reader, byte[] bodyPrefix, ulong contentLength, Dictionary<string, List<string>> qs)
        {
            StorageFile storageFile = null;
            try
            {
                if (contentLength == 0)
                {
                    await WriteStringResponseAsync(output, "{\"ok\":false,\"error\":\"empty_body\"}", "400 Bad Request", "application/json; charset=utf-8");
                    return;
                }
                var sizeLimit = GetSizeLimitBytes();
                if (sizeLimit > 0 && contentLength > (ulong)sizeLimit)
                {
                    await WriteStringResponseAsync(output, "{\"ok\":false,\"error\":\"too_large\",\"limit\":" + sizeLimit + "}", "413 Payload Too Large", "application/json; charset=utf-8");
                    return;
                }

                var requestedName = qs.ContainsKey("name") ? qs["name"].FirstOrDefault() : null;
                var fileName = SanitizeFileName(requestedName);
                var folder = await FileHelper.GetTempFolderAsync();
                storageFile = await folder.CreateFileAsync(fileName, CreationCollisionOption.GenerateUniqueName);

                ulong remaining = contentLength;
                using (var fs = await storageFile.OpenStreamForWriteAsync())
                {
                    if (bodyPrefix != null && bodyPrefix.Length > 0)
                    {
                        var take = (int)Math.Min((ulong)bodyPrefix.Length, remaining);
                        await fs.WriteAsync(bodyPrefix, 0, take);
                        remaining -= (ulong)take;
                    }

                    while (remaining > 0)
                    {
                        var toLoad = (uint)Math.Min(64UL * 1024, remaining);
                        var loaded = await reader.LoadAsync(toLoad);
                        if (loaded == 0) break;
                        // ReadBytes requires the buffer to match the unconsumed byte count exactly.
                        var chunk = new byte[loaded];
                        reader.ReadBytes(chunk);
                        await fs.WriteAsync(chunk, 0, (int)loaded);
                        remaining -= loaded;
                    }
                    await fs.FlushAsync();
                }

                if (remaining > 0)
                {
                    // Client disconnected before sending the whole body.
                    try { await storageFile.DeleteAsync(); } catch { }
                    await WriteStringResponseAsync(output, "{\"ok\":false,\"error\":\"incomplete\"}", "400 Bad Request", "application/json; charset=utf-8");
                    return;
                }

                var fileItem = new FileItem
                {
                    FileName = storageFile.Name,
                    FileSize = (long)(await storageFile.GetBasicPropertiesAsync()).Size,
                    UploadTime = DateTimeOffset.Now,
                    FilePath = storageFile.Path,
                    IsImage = IsImageFile(storageFile.Name)
                };
                await AddFileItemSafeAsync(fileItem);
                await WriteStringResponseAsync(output, "{\"ok\":true}", "200 OK", "application/json; charset=utf-8");
            }
            catch
            {
                try { if (storageFile != null) await storageFile.DeleteAsync(); } catch { }
                try { await WriteStringResponseAsync(output, "{\"ok\":false}", "500 Internal Server Error", "application/json; charset=utf-8"); } catch { }
            }
        }

        private static string SanitizeFileName(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return "uploaded.bin";
            var trimmed = name.Trim();
            try { trimmed = Path.GetFileName(trimmed); } catch { }
            foreach (var c in Path.GetInvalidFileNameChars()) trimmed = trimmed.Replace(c, '_');
            return string.IsNullOrWhiteSpace(trimmed) ? "uploaded.bin" : trimmed;
        }

        private Dictionary<string, List<string>> ParseQueryString(string q)
        {
            var dict = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrEmpty(q)) return dict;
            foreach (var p in q.Split('&'))
            {
                var idx = p.IndexOf('=');
                if (idx < 0) continue;
                var k = Uri.UnescapeDataString(p.Substring(0, idx));
                var v = Uri.UnescapeDataString(p.Substring(idx + 1));
                if (!dict.ContainsKey(k)) dict[k] = new List<string>();
                dict[k].Add(v);
            }
            return dict;
        }

        private static string GetUploadId(Dictionary<string, List<string>> qs)
        {
            var id = qs.ContainsKey("id") ? qs["id"].FirstOrDefault() : null;
            if (string.IsNullOrEmpty(id) || id.Length > 80) return null;
            foreach (var c in id)
            {
                var isHex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
                if (!isHex && c != '-') return null;
            }
            return id.ToLowerInvariant();
        }

        private static async Task<StorageFolder> GetUploadsFolderAsync()
        {
            var temp = await FileHelper.GetTempFolderAsync();
            return await temp.CreateFolderAsync(".cxdrop-uploads", CreationCollisionOption.OpenIfExists);
        }

        private static async Task WriteUploadMetaAsync(StorageFolder uploadsFolder, string id, string fileName, ulong totalSize)
        {
            try
            {
                var meta = await uploadsFolder.CreateFileAsync(id + ".cxmeta", CreationCollisionOption.ReplaceExisting);
                await FileIO.WriteTextAsync(meta, totalSize.ToString() + "\n" + SanitizeFileName(fileName));
            }
            catch { }
        }

        private static async Task<Tuple<string, ulong>> ReadUploadMetaAsync(StorageFolder uploadsFolder, string id)
        {
            try
            {
                var meta = await uploadsFolder.GetFileAsync(id + ".cxmeta");
                var text = await FileIO.ReadTextAsync(meta);
                var lines = text.Split('\n');
                if (lines.Length >= 2)
                {
                    ulong size = 0;
                    ulong.TryParse(lines[0].Trim(), out size);
                    var name = lines[1].Trim();
                    return Tuple.Create(name, size);
                }
            }
            catch { }
            return Tuple.Create<string, ulong>(null, 0);
        }

        // A share activation can own the main view. Always use the dispatcher
        // that owns the HTTP list and never enumerate it across an await.
        private async Task<List<FileItem>> SnapshotAsync()
        {
            List<FileItem> files = null;
            await _dispatcher.RunAsync(CoreDispatcherPriority.Normal, () => files = FileList?.ToList());
            return files ?? new List<FileItem>();
        }

        private async Task AddFileItemSafeAsync(FileItem fileItem)
        {
            try
            {
                await _dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
                {
                    if (FileList == null) return;
                    if (FileList.Any(x => string.Equals(x.FilePath, fileItem.FilePath, StringComparison.OrdinalIgnoreCase))) return;
                    FileList.Add(fileItem);
                });
            }
            catch { }
        }

        // Streams a ZIP archive of the selected files (or all files when no name is given)
        // directly to the client so memory usage stays flat regardless of the total size.
        private async Task HandleZipDownloadAsync(IOutputStream output, Dictionary<string, List<string>> qs)
        {
            try
            {
                var files = await SnapshotAsync();
                List<FileItem> items;
                if (qs.ContainsKey("name") && qs["name"].Count > 0)
                {
                    items = new List<FileItem>();
                    foreach (var n in qs["name"])
                    {
                        var match = files.FirstOrDefault(f => string.Equals(f.FileName, n, StringComparison.OrdinalIgnoreCase));
                        if (match != null) items.Add(match);
                    }
                }
                else
                {
                    items = files;
                }

                if (items.Count == 0)
                {
                    await WriteStringResponseAsync(output, "{\"error\":\"no_files\"}", "404 Not Found", "application/json; charset=utf-8");
                    return;
                }

                var zipName = "CXDrop_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".zip";
                var header = new StringBuilder();
                header.Append("HTTP/1.1 200 OK\r\n");
                header.Append("Content-Type: application/zip\r\n");
                header.AppendFormat("Content-Disposition: attachment; filename=\"{0}\"\r\n", zipName);
                header.Append("Connection: close\r\n");
                header.Append("\r\n");
                await output.WriteAsync(Encoding.UTF8.GetBytes(header.ToString()).AsBuffer());

                var outputStream = output.AsStreamForWrite();
                using (var zip = new ZipArchive(outputStream, ZipArchiveMode.Create, true))
                {
                    foreach (var item in items)
                    {
                        try
                        {
                            var sf = await StorageFile.GetFileFromPathAsync(item.FilePath);
                            var entry = zip.CreateEntry(item.FileName, CompressionLevel.Fastest);
                            using (var entryStream = entry.Open())
                            using (var fileStream = await sf.OpenStreamForReadAsync())
                            {
                                await fileStream.CopyToAsync(entryStream);
                            }
                        }
                        catch { }
                    }
                }
                try { await outputStream.FlushAsync(); } catch { }
            }
            catch { }
        }

        // Reports how many bytes of a resumable upload the server already holds.
        private async Task HandleUploadStatusAsync(IOutputStream output, Dictionary<string, List<string>> qs)
        {
            try
            {
                var id = GetUploadId(qs);
                if (id == null)
                {
                    await WriteStringResponseAsync(output, "{\"ok\":false,\"error\":\"bad_id\"}", "400 Bad Request", "application/json; charset=utf-8");
                    return;
                }
                var uploadsFolder = await GetUploadsFolderAsync();
                ulong offset = 0;
                try
                {
                    var part = await uploadsFolder.GetFileAsync(id + ".cxpart");
                    offset = (ulong)(await part.GetBasicPropertiesAsync()).Size;
                }
                catch { }
                var meta = await ReadUploadMetaAsync(uploadsFolder, id);
                var name = meta.Item1 ?? string.Empty;
                var size = meta.Item2;
                var json = "{\"offset\":" + offset + ",\"size\":" + size + ",\"name\":\"" + JsonEscape(name) + "\"}";
                await WriteStringResponseAsync(output, json, "200 OK", "application/json; charset=utf-8");
            }
            catch { try { await WriteStringResponseAsync(output, "{\"ok\":false}", "500 Internal Server Error", "application/json; charset=utf-8"); } catch { } }
        }

        // Discards the partial data of an upload (used when the local file changed).
        private async Task HandleUploadResetAsync(IOutputStream output, Dictionary<string, List<string>> qs)
        {
            try
            {
                var id = GetUploadId(qs);
                if (id != null)
                {
                    var uploadsFolder = await GetUploadsFolderAsync();
                    try { var part = await uploadsFolder.GetFileAsync(id + ".cxpart"); await part.DeleteAsync(); } catch { }
                    try { var meta = await uploadsFolder.GetFileAsync(id + ".cxmeta"); await meta.DeleteAsync(); } catch { }
                }
                await WriteStringResponseAsync(output, "{\"ok\":true}", "200 OK", "application/json; charset=utf-8");
            }
            catch { try { await WriteStringResponseAsync(output, "{\"ok\":false}", "500 Internal Server Error", "application/json; charset=utf-8"); } catch { } }
        }

        // Appends one chunk to the partial file. Chunks are atomic: a truncated request is
        // rolled back so the client can retry from the last confirmed offset.
        private async Task HandleUploadChunkAsync(IOutputStream output, DataReader reader, byte[] bodyPrefix, ulong contentLength, Dictionary<string, List<string>> qs)
        {
            try
            {
                var id = GetUploadId(qs);
                ulong offset = 0, totalSize = 0;
                if (qs.ContainsKey("offset")) ulong.TryParse(qs["offset"].FirstOrDefault(), out offset);
                if (qs.ContainsKey("size")) ulong.TryParse(qs["size"].FirstOrDefault(), out totalSize);
                var requestedName = qs.ContainsKey("name") ? qs["name"].FirstOrDefault() : null;

                var uploadsFolder = await GetUploadsFolderAsync();
                StorageFile part = null;
                try { part = await uploadsFolder.GetFileAsync(id + ".cxpart"); } catch { part = null; }
                ulong current = 0;
                if (part != null)
                {
                    current = (ulong)(await part.GetBasicPropertiesAsync()).Size;
                }

                if (offset != current)
                {
                    await WriteStringResponseAsync(output, "{\"ok\":false,\"offset\":" + current + "}", "409 Conflict", "application/json; charset=utf-8");
                    return;
                }
                if (totalSize > 0 && offset + contentLength > totalSize)
                {
                    await WriteStringResponseAsync(output, "{\"ok\":false,\"error\":\"too_large\",\"offset\":" + current + "}", "400 Bad Request", "application/json; charset=utf-8");
                    return;
                }
                var sizeLimit = GetSizeLimitBytes();
                if (sizeLimit > 0 && (totalSize > (ulong)sizeLimit || current + contentLength > (ulong)sizeLimit))
                {
                    await WriteStringResponseAsync(output, "{\"ok\":false,\"error\":\"too_large\",\"limit\":" + sizeLimit + "}", "413 Payload Too Large", "application/json; charset=utf-8");
                    return;
                }

                if (part == null)
                {
                    part = await uploadsFolder.CreateFileAsync(id + ".cxpart", CreationCollisionOption.OpenIfExists);
                    await WriteUploadMetaAsync(uploadsFolder, id, requestedName, totalSize);
                }

                ulong remaining = contentLength; // bodyPrefix counts toward contentLength
                try
                {
                    using (var fs = await part.OpenStreamForWriteAsync())
                    {
                        fs.Seek(0, SeekOrigin.End);
                        if (bodyPrefix != null && bodyPrefix.Length > 0 && remaining > 0)
                        {
                            var take = (int)Math.Min((ulong)bodyPrefix.Length, remaining);
                            await fs.WriteAsync(bodyPrefix, 0, take);
                            remaining -= (ulong)take;
                        }
                        while (remaining > 0)
                        {
                            var toLoad = (uint)Math.Min(64UL * 1024, remaining);
                            var loaded = await reader.LoadAsync(toLoad);
                            if (loaded == 0) break;
                            // ReadBytes requires the buffer to match the unconsumed byte count exactly.
                            var chunk = new byte[loaded];
                            reader.ReadBytes(chunk);
                            await fs.WriteAsync(chunk, 0, (int)loaded);
                            remaining -= loaded;
                        }
                        if (remaining > 0)
                        {
                            fs.SetLength((long)current);
                        }
                        await fs.FlushAsync();
                    }
                }
                catch
                {
                    try
                    {
                        using (var fs = await part.OpenStreamForWriteAsync())
                        {
                            fs.SetLength((long)current);
                            await fs.FlushAsync();
                        }
                    }
                    catch { }
                    await WriteStringResponseAsync(output, "{\"ok\":false,\"offset\":" + current + "}", "500 Internal Server Error", "application/json; charset=utf-8");
                    return;
                }

                if (remaining > 0)
                {
                    await WriteStringResponseAsync(output, "{\"ok\":false,\"offset\":" + current + "}", "400 Bad Request", "application/json; charset=utf-8");
                    return;
                }

                var newLength = current + contentLength;
                var done = (totalSize > 0 && newLength >= totalSize) || (totalSize == 0 && newLength == 0);
                if (done)
                {
                    var meta = await ReadUploadMetaAsync(uploadsFolder, id);
                    var fileItem = await FinalizeUploadAsync(uploadsFolder, id, meta.Item1 ?? requestedName);
                    if (fileItem != null) await AddFileItemSafeAsync(fileItem);
                    await WriteStringResponseAsync(output, "{\"ok\":true,\"offset\":" + newLength + ",\"done\":true}", "200 OK", "application/json; charset=utf-8");
                }
                else
                {
                    await WriteStringResponseAsync(output, "{\"ok\":true,\"offset\":" + newLength + ",\"done\":false}", "200 OK", "application/json; charset=utf-8");
                }
            }
            catch { try { await WriteStringResponseAsync(output, "{\"ok\":false}", "500 Internal Server Error", "application/json; charset=utf-8"); } catch { } }
        }

        // Moves the completed partial file into the temp folder under its final name.
        private async Task<FileItem> FinalizeUploadAsync(StorageFolder uploadsFolder, string id, string fallbackName)
        {
            try
            {
                StorageFile part = null;
                try { part = await uploadsFolder.GetFileAsync(id + ".cxpart"); } catch { part = null; }
                if (part == null) return null;

                var finalName = SanitizeFileName(fallbackName);
                var tempFolder = await FileHelper.GetTempFolderAsync();
                StorageFile finalFile = null;
                try
                {
                    // MoveAsync updates this StorageFile instance to the moved item.
                    await part.MoveAsync(tempFolder, finalName, NameCollisionOption.GenerateUniqueName);
                    finalFile = part;
                }
                catch
                {
                    try
                    {
                        finalFile = await part.CopyAsync(tempFolder, finalName, NameCollisionOption.GenerateUniqueName);
                        try { await part.DeleteAsync(); } catch { }
                    }
                    catch { finalFile = null; }
                }
                try { var meta = await uploadsFolder.GetFileAsync(id + ".cxmeta"); await meta.DeleteAsync(); } catch { }
                if (finalFile == null) return null;

                return new FileItem
                {
                    FileName = finalFile.Name,
                    FileSize = (long)(await finalFile.GetBasicPropertiesAsync()).Size,
                    UploadTime = DateTimeOffset.Now,
                    FilePath = finalFile.Path,
                    IsImage = IsImageFile(finalFile.Name)
                };
            }
            catch { return null; }
        }

        private int IndexOf(byte[] array, byte[] pattern, int start)
        {
            for (int i = start; i <= array.Length - pattern.Length; i++)
            {
                bool ok = true;
                for (int j = 0; j < pattern.Length; j++)
                {
                    if (array[i + j] != pattern[j]) { ok = false; break; }
                }
                if (ok) return i;
            }
            return -1;
        }

        private string GetWebPageHtml()
        {
            long sizeLimit = GetSizeLimitBytes();
            string sizeLimitText = sizeLimit > 0 ? (sizeLimit / (1024 * 1024)) + " MB" : "不限";
            var html = @"<!doctype html>
<html>
<head>
<meta charset='utf-8'>
<title>CX Drop - 简单文件接收</title>
<meta name='viewport' content='width=device-width,initial-scale=1,user-scalable=no'>
<meta name='color-scheme' content='light dark'>
<style>
:root{
  color-scheme:light dark;
  --bg:#f8f8f8; --fg:#222222; --card:#ffffff; --border:#dddddd; --border-soft:#cccccc;
  --muted:#777777; --muted-soft:#888888; --thumb-bg:#eeeeee; --link:#0066cc; --danger:#c62828;
  --button-bg:#ffffff; --button-fg:#222222;
}
@media (prefers-color-scheme: dark){
  :root{
    --bg:#1b1b1b; --fg:#e8e8e8; --card:#262626; --border:#3a3a3a; --border-soft:#3a3a3a;
    --muted:#9a9a9a; --muted-soft:#9a9a9a; --thumb-bg:#333333; --link:#4ea1ff; --danger:#ff6b6b;
    --button-bg:#333333; --button-fg:#e8e8e8;
  }
}
body{font-family:'Microsoft YaHei','Segoe UI',Arial,sans-serif;max-width:100vw;margin:0;padding:0;background:var(--bg);color:var(--fg);}
.container{max-width:600px;margin:0 auto;padding:16px;}
h2{font-size:1.5em;margin:16px 0;} 
form{margin-bottom:12px;}
button{background:var(--button-bg);color:var(--button-fg);border:1px solid var(--border);border-radius:6px;padding:8px 12px;font-size:14px;}
.file{border-bottom:1px solid var(--border-soft);padding:8px 0;display:flex;align-items:center;}
.thumb{width:48px;height:48px;object-fit:cover;margin-right:8px;border-radius:4px;background:var(--thumb-bg)}
.meta{color:var(--muted);font-size:12px;margin-top:4px}
.filename{font-weight:600}
a.filename-link{color:var(--link);text-decoration:underline}
@media (max-width:600px){.container{padding:4vw;}h2{font-size:1.2em;}.file{font-size:0.95em;}}
.progress-bar{width:100%;height:8px;background:var(--thumb-bg);border-radius:4px;overflow:hidden;margin:8px 0;}
.progress-bar-inner{height:100%;background:#4caf50;width:0;transition:width 0.2s;}
.hint{color:var(--muted-soft);font-size:12px;margin-top:6px;}
.queue{margin-top:8px;}
.queue-item{display:flex;align-items:center;background:var(--card);border:1px solid var(--border);border-radius:6px;padding:6px 8px;margin-top:6px;font-size:13px;}
.queue-name{flex:1;overflow:hidden;text-overflow:ellipsis;white-space:nowrap;}
.queue-size{color:var(--muted-soft);margin-left:8px;flex:none;}
.queue-remove{color:var(--danger);margin-left:10px;cursor:pointer;flex:none;text-decoration:none;}
.zipSel{margin-right:8px;flex:none;width:16px;height:16px;}
.listbar{display:flex;align-items:center;justify-content:space-between;margin:8px 0;}
.listbar label{display:flex;align-items:center;font-size:14px;color:var(--fg);}
</style>
</head>
<body>
<div class='container'>
<h2 style='overflow-wrap:anywhere'>__TRANSFER_NAME__ - 简单文件接收</h2>
<form id='uploadForm' method='post' enctype='multipart/form-data' action='/upload' onsubmit='return false;'>
<input type='file' id='fileInput' name='file' multiple style='width:100%;max-width:100%;'/>
<div class='hint'>可一次选择多个文件，也可分多次添加后一起上传；电脑上还支持拖拽文件到此处。上传中断后可再次点击“上传”从断点继续。<span id='limitInfo'></span></div>
<div class='queue' id='queue'></div>
<div class='progress-bar' id='progressBar' style='display:none;'><div class='progress-bar-inner' id='progressBarInner'></div></div>
<button type='button' id='uploadBtn' style='width:100%;margin-top:8px;' onclick='doUpload()'>上传</button>
</form>
<div class='listbar'>
<label><input type='checkbox' id='selectAll' style='margin-right:6px;' onchange='toggleSelectAll()'/>全选</label>
<button type='button' id='zipBtn' onclick='downloadZip()' style='padding:6px 12px;'>打包下载</button>
</div>
<hr/>
<div id='list'></div>
</div>
<script>
var uploading = false;
var queue = [];
var MAX_UPLOAD_BYTES = __MAX_UPLOAD_BYTES__;
var MAX_UPLOAD_TEXT = '__MAX_UPLOAD_TEXT__';

function getList(callback){
  var url = '/list?_=' + (new Date()).getTime();
  if(window.fetch){
    try{ fetch(url).then(function(r){ return r.json(); }).then(function(items){ callback(items); }).catch(function(){ fallbackXHRList(callback); }); }catch(e){ fallbackXHRList(callback); }
  }else{ fallbackXHRList(callback); }
}
function fallbackXHRList(callback){
  try{
    var xhr = new XMLHttpRequest();
    xhr.open('GET','/list?_=' + (new Date()).getTime(),true);
    xhr.onreadystatechange = function(){ if(xhr.readyState===4){ if(xhr.status>=200 && xhr.status<400){ try{ var it = JSON.parse(xhr.responseText); callback(it); }catch(e){ callback([]); } } else { callback([]); } } };
    xhr.send();
  }catch(e){ callback([]); }
}

function formatSize(n){
  if(n < 1024) return n + ' B';
  if(n < 1024*1024) return (n/1024).toFixed(1) + ' KB';
  if(n < 1024*1024*1024) return (n/1024/1024).toFixed(2) + ' MB';
  return (n/1024/1024/1024).toFixed(2) + ' GB';
}
function addFiles(fileList){
  if(!fileList || !fileList.length) return;
  for(var i=0;i<fileList.length;i++){
    var f = fileList[i];
    var dup = false;
    for(var j=0;j<queue.length;j++){
      if(queue[j].name === f.name && queue[j].size === f.size){ dup = true; break; }
    }
    if(!dup) queue.push(f);
  }
  renderQueue();
}
function removeFromQueue(i){
  queue.splice(i,1);
  renderQueue();
}
function renderQueue(){
  var el = document.getElementById('queue');
  var btn = document.getElementById('uploadBtn');
  while(el.firstChild) el.removeChild(el.firstChild);
  if(!queue.length){ btn.textContent = '上传'; return; }
  for(var i=0;i<queue.length;i++){
    (function(idx){
      var f = queue[idx];
      var row = document.createElement('div'); row.className = 'queue-item';
      var nm = document.createElement('span'); nm.className = 'queue-name'; nm.textContent = f.name;
      var sz = document.createElement('span'); sz.className = 'queue-size'; sz.textContent = formatSize(f.size);
      var rm = document.createElement('a'); rm.className = 'queue-remove'; rm.href = 'javascript:void(0)'; rm.textContent = '移除';
      rm.onclick = function(){ removeFromQueue(idx); };
      row.appendChild(nm); row.appendChild(sz); row.appendChild(rm);
      el.appendChild(row);
    })(i);
  }
  btn.textContent = '上传（' + queue.length + ' 个文件）';
}
function showProgress(pct){
  document.getElementById('progressBar').style.display = 'block';
  document.getElementById('progressBarInner').style.width = pct + '%';
}
function hideProgress(){
  document.getElementById('progressBar').style.display = 'none';
  document.getElementById('progressBarInner').style.width = '0';
}
function doUpload(){
  if(uploading) return;
  if(!queue.length) return alert('请先选择文件');

  if(MAX_UPLOAD_BYTES > 0){
    var oversize = [];
    for(var k=0;k<queue.length;k++){ if(queue[k].size > MAX_UPLOAD_BYTES) oversize.push(queue[k]); }
    if(oversize.length){
      var names = oversize.map(function(f){ return f.name; }).join('、');
      alert('以下文件超过大小上限（' + MAX_UPLOAD_TEXT + '），已跳过：\n' + names);
      queue = queue.filter(function(f){ return oversize.indexOf(f) < 0; });
      renderQueue();
    }
    if(!queue.length) return alert('没有要上传的文件');
  }

  getList(function(items){
    var exists = {};
    for(var i=0;i<items.length;i++) exists[items[i].FileName]=true;
    var pending = [], skipped = 0;
    for(var j=0;j<queue.length;j++){
      if(exists[queue[j].name]) skipped++;
      else pending.push(queue[j]);
    }
    if(skipped){
      queue = queue.filter(function(f){ return pending.indexOf(f) >= 0; });
      renderQueue();
      alert('部分文件已存在，已跳过 ' + skipped + ' 个重复文件');
    }
    if(!pending.length) return alert('没有要上传的文件');
    uploading = true; showProgress(0);
    uploadNext(pending, 0);
  });
}
var CHUNK_SIZE = 8 * 1024 * 1024;

function fileId(f){
  var s = f.name + '|' + f.size + '|' + (f.lastModified || 0);
  var h = 2166136261 >>> 0;
  for(var i=0;i<s.length;i++){ h ^= s.charCodeAt(i); h = Math.imul(h, 16777619) >>> 0; }
  return ('00000000' + h.toString(16)).slice(-8) + '-' + f.size.toString(16);
}
function getJSON(url, onOk, onErr){
  var xhr = new XMLHttpRequest();
  xhr.open('GET', url, true);
  xhr.onload = function(){
    if(xhr.status >= 200 && xhr.status < 300){
      var data = null; try{ data = JSON.parse(xhr.responseText); }catch(e){ data = null; }
      if(onOk) onOk(data);
    } else if(onErr) onErr();
  };
  xhr.onerror = function(){ if(onErr) onErr(); };
  try{ xhr.send(); }catch(e){ if(onErr) onErr(); }
}
function postJSON(url, onDone){
  var xhr = new XMLHttpRequest();
  xhr.open('POST', url, true);
  xhr.onload = function(){ if(onDone) onDone(); };
  xhr.onerror = function(){ if(onDone) onDone(); };
  try{ xhr.send(); }catch(e){ if(onDone) onDone(); }
}
function uploadNext(files, idx){
  if(idx >= files.length){
    uploading = false; showProgress(100);
    setTimeout(hideProgress, 400);
    loadList();
    return;
  }
  var f = files[idx];
  var id = fileId(f);
  // Ask the server how much of this file it already has (resume support).
  getJSON('/upload/status?id=' + id, function(status){
    if(status && status.size && status.size !== f.size){
      // Stale partial for a different revision of the file: discard and restart.
      postJSON('/upload/reset?id=' + id, function(){ sendChunk(f, id, files, idx, 0, 0); });
      return;
    }
    var offset = (status && typeof status.offset === 'number') ? status.offset : 0;
    if(offset > f.size) offset = 0;
    sendChunk(f, id, files, idx, offset, 0);
  }, function(){ sendChunk(f, id, files, idx, 0, 0); });
}
function sendChunk(f, id, files, idx, offset, retries){
  if(f.size > 0 && offset >= f.size){ finishFile(f, files, idx); return; }
  var end = Math.min(offset + CHUNK_SIZE, f.size);
  var blob = f.slice(offset, end);
  var xhr = new XMLHttpRequest();
  xhr.open('POST', '/upload?name=' + encodeURIComponent(f.name) + '&id=' + id + '&size=' + f.size + '&offset=' + offset, true);
  xhr.setRequestHeader('Content-Type', 'application/octet-stream');
  if(xhr.upload && ('onprogress' in xhr.upload)){
    xhr.upload.onprogress = function(e){
      if(e.lengthComputable && f.size > 0){
        var doneBytes = offset + (e.loaded / e.total) * (end - offset);
        showProgress(Math.round(((idx + Math.min(doneBytes / f.size, 1)) / files.length) * 100));
      }
    };
  }
  var fail = function(){
    uploading = false; hideProgress(); loadList();
    alert('上传中断：' + f.name + '\n已上传部分已保存在服务器，再次点击“上传”将从断点继续。');
  };
  xhr.onload = function(){
    if(xhr.status >= 200 && xhr.status < 300){
      var res = null; try{ res = JSON.parse(xhr.responseText); }catch(e){ res = null; }
      if(res && res.done){ finishFile(f, files, idx); return; }
      var next = (res && typeof res.offset === 'number') ? res.offset : end;
      if(next <= offset){ fail(); return; }
      sendChunk(f, id, files, idx, next, retries);
    } else if(xhr.status === 413){
      var qi = queue.indexOf(f);
      if(qi >= 0){ queue.splice(qi, 1); renderQueue(); }
      alert('文件超过大小上限（' + MAX_UPLOAD_TEXT + '），无法上传：' + f.name);
      uploadNext(files, idx + 1);
    } else if(xhr.status === 409 || xhr.status === 400 || xhr.status === 500){
      var res = null; try{ res = JSON.parse(xhr.responseText); }catch(e){ res = null; }
      if(res && typeof res.offset === 'number' && retries < 5){ sendChunk(f, id, files, idx, res.offset, retries + 1); }
      else { fail(); }
    } else { fail(); }
  };
  xhr.onerror = function(){ fail(); };
  try{ xhr.send(blob); }catch(e){ fail(); }
}
function finishFile(f, files, idx){
  var qi = queue.indexOf(f);
  if(qi >= 0){ queue.splice(qi, 1); renderQueue(); }
  uploadNext(files, idx + 1);
}
function initUpload(){
  var li = document.getElementById('limitInfo');
  if(li) li.textContent = ' 单个文件上限：' + MAX_UPLOAD_TEXT + '（可在应用设置中调整）。';
  // Re-render the list when the system switches between light and dark mode so that
  // generated icons pick up the new palette too.
  try{
    var mq = window.matchMedia('(prefers-color-scheme: dark)');
    var onSchemeChange = function(){ try{ loadList(); }catch(e){} };
    if(mq.addEventListener) mq.addEventListener('change', onSchemeChange);
    else if(mq.addListener) mq.addListener(onSchemeChange);
  }catch(e){}
  var input = document.getElementById('fileInput');
  input.addEventListener('change', function(){ addFiles(this.files); this.value = ''; });
  var zone = document.getElementById('uploadForm');
  zone.addEventListener('dragover', function(e){ e.preventDefault(); });
  zone.addEventListener('drop', function(e){ e.preventDefault(); if(e.dataTransfer && e.dataTransfer.files) addFiles(e.dataTransfer.files); });
}

function getCheckedNames(){
  var boxes = document.querySelectorAll('#list .zipSel');
  var names = [];
  for(var i=0;i<boxes.length;i++){ if(boxes[i].checked){ names.push(boxes[i].getAttribute('data-name')); } }
  return names;
}
function updateZipButton(){
  try{
    var n = getCheckedNames().length;
    var btn = document.getElementById('zipBtn');
    if(btn) btn.textContent = n > 0 ? ('打包下载（' + n + '）') : '打包下载';
    var total = document.querySelectorAll('#list .zipSel').length;
    var sa = document.getElementById('selectAll');
    if(sa){ sa.checked = (total > 0 && n === total); sa.indeterminate = (n > 0 && n < total); }
  }catch(e){}
}
function toggleSelectAll(){
  var sa = document.getElementById('selectAll');
  var on = sa ? sa.checked : false;
  var boxes = document.querySelectorAll('#list .zipSel');
  for(var i=0;i<boxes.length;i++){ boxes[i].checked = on; }
  updateZipButton();
}
function downloadZip(){
  var names = getCheckedNames();
  if(!names.length){
    if(!confirm('未选择任何文件，是否打包下载全部文件？')) return;
  }
  var url = '/zip';
  if(names.length){
    var parts = [];
    for(var i=0;i<names.length;i++){ parts.push('name=' + encodeURIComponent(names[i])); }
    url += '?' + parts.join('&');
  }
  window.location.href = url;
}

function formatTime(t){ try{ var d = new Date(t); return d.toLocaleString(); }catch(e){ return t; } }

function loadList(){
  getList(function(items){
    var html='';
    for(var i=0;i<items.length;i++){
      var it = items[i];
      var div = document.createElement('div'); div.className='file';
      var cb = document.createElement('input'); cb.type='checkbox'; cb.className='zipSel'; cb.setAttribute('data-name', it.FileName); cb.setAttribute('onchange', 'updateZipButton()');
      div.appendChild(cb);
      var img = document.createElement('img'); img.className='thumb';
      // Prefer server-provided Icon; fallback to file thumbnail for images or generated SVG icon
      if(it.Icon && it.Icon.length){
        img.src = it.Icon;
       } else if(it.FileName && it.FileName.match(/\.(jpg|jpeg|png|gif|bmp|webp)$/i)){
        img.src = '/files/' + encodeURIComponent(it.FileName);
      } else {
        // generate icon based on extension
        var ext = '';
        var m = (it.FileName || '').match(/\.([^.]+)$/);
        if(m) ext = m[1].toLowerCase();
        img.src = generateIconDataUrl(ext);
      }
      div.appendChild(img);
      var meta = document.createElement('div'); meta.style.display='flex'; meta.style.flexDirection='column'; meta.style.justifyContent='center';
      // filename as blue download link
      var name = document.createElement('a'); name.className='filename-link'; name.href = '/files/' + encodeURIComponent(it.FileName); name.textContent = it.FileName; name.setAttribute('download', it.FileName); meta.appendChild(name);
      var sub = document.createElement('div'); sub.className='meta'; sub.textContent = (it.FileSize/1024/1024).toFixed(2) + ' MB    ' + formatTime(it.UploadTime); meta.appendChild(sub);
      div.appendChild(meta);
      html += div.outerHTML;
    }
    document.getElementById('list').innerHTML = html;
    updateZipButton();
  });
}

function isDarkMode(){
  try{ return !!(window.matchMedia && window.matchMedia('(prefers-color-scheme: dark)').matches); }catch(e){ return false; }
}
function generateIconDataUrl(ext){
  if(!ext) ext = 'file';
  var w = 48, h = 48;
  var dark = isDarkMode();
  var bg = dark ? '#3a3a3a' : '#e0e0e0';
  var fg = dark ? '#c8c8c8' : '#555';
  // audio special
  var audioExts = {'mp3':1,'wav':1,'ogg':1,'m4a':1,'aac':1,'flac':1};
  if(audioExts[ext]){
    var svg = '<svg xmlns=\'http://www.w3.org/2000/svg\' width=\'' + w + '\' height=\'' + h + '\' viewBox=\'0 0 ' + w + ' ' + h + '\'>'
      + '<rect width=\'100%\' height=\'100%\' fill=\'' + bg + '\' rx=\'6\' />'
      + '<polygon points=\'18,12 36,24 18,36\' fill=\'' + fg + '\' />'
      + '</svg>';
    return 'data:image/svg+xml;utf8,' + encodeURIComponent(svg);
  }
  // generic: show extension letters
  var label = ext.length>4 ? ext.substr(0,4) : ext;
  var svg2 = '<svg xmlns=\'http://www.w3.org/2000/svg\' width=\'' + w + '\' height=\'' + h + '\' viewBox=\'0 0 ' + w + ' ' + h + '\'>'
      + '<rect width=\'100%\' height=\'100%\' fill=\'' + bg + '\' rx=\'6\' />'
      + '<text x=\'50%\' y=\'60%\' font-family=\'Segoe UI, Arial, sans-serif\' font-size=\'12\' fill=\'' + fg + '\' text-anchor=\'middle\' font-weight=\'700\'>' + label.toUpperCase() + '</text>'
      + '</svg>';
  return 'data:image/svg+xml;utf8,' + encodeURIComponent(svg2);
}

loadList();
initUpload();
</script>
</body>
</html>";
            html = html.Replace("__MAX_UPLOAD_BYTES__", sizeLimit.ToString());
            html = html.Replace("__MAX_UPLOAD_TEXT__", sizeLimitText);
            return html.Replace("__TRANSFER_NAME__", _displayName);
        }

        // Size limit (in bytes) for incoming uploads; 0 means unlimited.
        private static long GetSizeLimitBytes()
        {
            try
            {
                var raw = ApplicationData.Current.LocalSettings.Values["SizeLimitMB"];
                long mb = 100; // matches the settings page default
                if (raw != null && long.TryParse(raw.ToString(), out var parsed)) mb = parsed;
                if (mb <= 0) return 0;
                return mb * 1024 * 1024;
            }
            catch { }
            return 100L * 1024 * 1024;
        }
    }
}
