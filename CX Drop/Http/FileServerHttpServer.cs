using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Windows.Networking;
using Windows.Networking.Sockets;
using Windows.Storage;
using Windows.Storage.Streams;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Foundation;
using System.IO.Compression;
using System.Net;

namespace CX_Drop.Http
{
    // lightweight HTTP server for serving a file system rooted at a StorageFolder
    public class FileServerHttpServer
    {
        private StreamSocketListener _listener;
        private int _port;
        private bool _useIPv6;
        private StorageFolder _root;
        public bool IsRunning { get; private set; }

        public FileServerHttpServer(StorageFolder root, int port = 8081, bool useIPv6 = false)
        {
            _root = root;
            _port = port;
            _useIPv6 = useIPv6;
        }

        public async Task<bool> StartAsync()
        {
            if (IsRunning) return true;
            _listener = new StreamSocketListener();
            _listener.ConnectionReceived += Listener_ConnectionReceived;
            try
            {
                if (_useIPv6)
                {
                    var anyIpv6 = new HostName("::");
                    await _listener.BindEndpointAsync(anyIpv6, _port.ToString());
                }
                else
                {
                    await _listener.BindServiceNameAsync(_port.ToString());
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
            if (!IsRunning) return;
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
            await Task.Delay(100);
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
                    var sb = new StringBuilder();
                    bool headersEnded = false;
                    while (!headersEnded)
                    {
                        uint loaded = await reader.LoadAsync(1024);
                        if (loaded == 0) break;
                        var chunk = new byte[loaded];
                        reader.ReadBytes(chunk);
                        sb.Append(Encoding.UTF8.GetString(chunk));
                        if (sb.ToString().Contains("\r\n\r\n")) headersEnded = true;
                        if (sb.Length > 128 * 1024) break;
                    }

                    var headerStr = sb.ToString();
                    var headerEndIndex = headerStr.IndexOf("\r\n\r\n");
                    string headersOnly = headerEndIndex >= 0 ? headerStr.Substring(0, headerEndIndex) : headerStr;
                    var lines = headersOnly.Split(new[] { "\r\n" }, StringSplitOptions.None);
                    if (lines.Length == 0) return;
                    var requestLine = lines[0].Split(' ');
                    if (requestLine.Length < 2) return;
                    var method = requestLine[0].ToUpperInvariant();
                    var rawUrl = requestLine[1];
                    var url = rawUrl.Split('?')[0];
                    var query = string.Empty;
                    if (rawUrl.Contains('?')) query = rawUrl.Substring(rawUrl.IndexOf('?') + 1);

                    var qs = ParseQueryString(query);

                    // route handling
                    if (url.StartsWith("/api/"))
                    {
                        await HandleApiRequest(method, url, qs, input, output);
                    }
                    else
                    {
                        // return basic web UI
                        var html = GetWebUiHtml();
                        await WriteStringResponseAsync(output, html, "200 OK", "text/html; charset=utf-8");
                    }
                }
            }
            catch { }
        }

        private Dictionary<string, List<string>> ParseQueryString(string q)
        {
            var dict = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrEmpty(q)) return dict;
            var parts = q.Split('&');
            foreach (var p in parts)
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

        private async Task HandleApiRequest(string method, string url, Dictionary<string, List<string>> qs, IInputStream input, IOutputStream output)
        {
            try
            {
                if (url.Equals("/api/list", StringComparison.OrdinalIgnoreCase) && method == "GET")
                {
                    var path = qs.ContainsKey("path") ? qs["path"].FirstOrDefault() : string.Empty;
                    var json = await ApiListAsync(path);
                    await WriteStringResponseAsync(output, json, "200 OK", "application/json; charset=utf-8");
                    return;
                }
                else if (url.Equals("/api/download", StringComparison.OrdinalIgnoreCase) && method == "GET")
                {
                    var path = qs.ContainsKey("path") ? qs["path"].FirstOrDefault() : string.Empty;
                    await ApiDownloadAsync(path, output);
                    return;
                }
                else if (url.Equals("/api/download-selected", StringComparison.OrdinalIgnoreCase) && method == "GET")
                {
                    var paths = qs.ContainsKey("paths") ? qs["paths"] : new List<string>();
                    await ApiDownloadSelectedAsync(paths, output);
                    return;
                }
                else if (url.Equals("/api/upload", StringComparison.OrdinalIgnoreCase) && method == "POST")
                {
                    await ApiUploadAsync(qs.ContainsKey("path") ? qs["path"].FirstOrDefault() : string.Empty, input, output, qs);
                    return;
                }
                else if (url.Equals("/api/mkdir", StringComparison.OrdinalIgnoreCase) && method == "POST")
                {
                    var path = qs.ContainsKey("path") ? qs["path"].FirstOrDefault() : string.Empty;
                    var res = await ApiMakeDirAsync(path);
                    await WriteStringResponseAsync(output, res ? "{\"ok\":true}" : "{\"ok\":false}", "200 OK", "application/json; charset=utf-8");
                    return;
                }
                else if (url.Equals("/api/delete", StringComparison.OrdinalIgnoreCase) && method == "DELETE")
                {
                    var path = qs.ContainsKey("path") ? qs["path"].FirstOrDefault() : string.Empty;
                    var res = await ApiDeleteAsync(path);
                    await WriteStringResponseAsync(output, res ? "{\"ok\":true}" : "{\"ok\":false}", "200 OK", "application/json; charset=utf-8");
                    return;
                }
                else if (url.Equals("/api/rename", StringComparison.OrdinalIgnoreCase) && method == "POST")
                {
                    var oldp = qs.ContainsKey("old") ? qs["old"].FirstOrDefault() : string.Empty;
                    var newp = qs.ContainsKey("new") ? qs["new"].FirstOrDefault() : string.Empty;
                    var res = await ApiRenameAsync(oldp, newp);
                    await WriteStringResponseAsync(output, res ? "{\"ok\":true}" : "{\"ok\":false}", "200 OK", "application/json; charset=utf-8");
                    return;
                }
            }
            catch { }

            await WriteStringResponseAsync(output, "{\"error\":\"not_found\"}", "404 Not Found", "application/json; charset=utf-8");
        }

        private async Task<string> ApiListAsync(string relativePath)
        {
            try
            {
                var root = _root;
                StorageFolder target = root;
                if (!string.IsNullOrEmpty(relativePath))
                {
                    try { target = await _root.GetFolderAsync(relativePath.Replace('/', '\\')); } catch { target = root; }
                }
                var folders = await target.GetFoldersAsync();
                var files = await target.GetFilesAsync();
                var parts = new List<string>();
                foreach (var f in folders) parts.Add($"{EscapeJson(f.Name)}|folder|{f.DateCreated.ToString("o")}");
                foreach (var fi in files) parts.Add($"{EscapeJson(fi.Name)}|file|{fi.DateCreated.ToString("o")}|{(await fi.GetBasicPropertiesAsync()).Size}");
                // build simple json array
                var sb = new StringBuilder();
                sb.Append("[");
                for (int i=0;i<parts.Count;i++)
                {
                    var p = parts[i];
                    var seg = p.Split('|');
                    if (seg[1]=="folder") sb.AppendFormat("{{\"name\":\"{0}\",\"type\":\"folder\",\"modified\":\"{1}\"}}", seg[0], seg[2]);
                    else sb.AppendFormat("{{\"name\":\"{0}\",\"type\":\"file\",\"modified\":\"{1}\",\"size\":{2}}}", seg[0], seg[2], seg[3]);
                    if (i<parts.Count-1) sb.Append(",");
                }
                sb.Append("]");
                return sb.ToString();
            }
            catch { return "[]"; }
        }

        private string EscapeJson(string s)
        {
            if (s==null) return string.Empty;
            return s.Replace("\\","\\\\").Replace("\"","\\\"").Replace("\n","\\n").Replace("\r","\\r");
        }

        private async Task ApiDownloadAsync(string relativePath, IOutputStream output)
        {
            try
            {
                if (string.IsNullOrEmpty(relativePath))
                {
                    await WriteStringResponseAsync(output, "Not specified", "400 Bad Request", "text/plain");
                    return;
                }
                var rel = relativePath.Replace('/', Path.DirectorySeparatorChar);
                var abs = Path.Combine(_root.Path, rel);
                if (File.Exists(abs))
                {
                    var file = await StorageFile.GetFileFromPathAsync(abs);
                    using (var fs = await file.OpenStreamForReadAsync())
                    {
                        await WriteBinaryResponseAsync(output, fs, "application/octet-stream", file.Name);
                        return;
                    }
                }
                try
                {
                    var folder = await _root.GetFolderAsync(rel);
                    await WriteZipFromFolderAsync(folder, output, "download.zip");
                    return;
                }
                catch { }
            }
            catch { }
            await WriteStringResponseAsync(output, "Not found", "404 Not Found", "text/plain");
        }

        private async Task ApiDownloadSelectedAsync(List<string> paths, IOutputStream output)
        {
            try
            {
                var ms = new MemoryStream();
                using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, true))
                {
                    foreach (var p in paths)
                    {
                        var rel = p.Replace('/', Path.DirectorySeparatorChar);
                        var abs = Path.Combine(_root.Path, rel);
                        if (File.Exists(abs))
                        {
                            var fileEntryName = rel.Replace(Path.DirectorySeparatorChar, '/');
                            var entry = zip.CreateEntry(fileEntryName);
                            using (var es = entry.Open())
                            using (var fs = File.OpenRead(abs))
                            {
                                await fs.CopyToAsync(es);
                            }
                        }
                        else
                        {
                            try
                            {
                                var folder = await _root.GetFolderAsync(rel);
                                await AddFolderFilesToZipAsync(folder, zip, rel.Replace(Path.DirectorySeparatorChar, '/'));
                            }
                            catch { }
                        }
                    }
                }
                ms.Seek(0, SeekOrigin.Begin);
                await WriteBinaryResponseAsync(output, ms, "application/zip", "selected_files.zip");
                return;
            }
            catch { }
            await WriteStringResponseAsync(output, "Error", "500 Internal Server Error", "text/plain");
        }

        private async Task AddFolderFilesToZipAsync(StorageFolder folder, ZipArchive zip, string prefix)
        {
            var files = await folder.GetFilesAsync();
            foreach (var f in files)
            {
                var relPath = (prefix + "/" + f.Name).Replace('\\','/');
                var entry = zip.CreateEntry(relPath);
                using (var es = entry.Open())
                using (var fs = await f.OpenStreamForReadAsync())
                {
                    await fs.CopyToAsync(es);
                }
            }
            var subfolders = await folder.GetFoldersAsync();
            foreach (var sf in subfolders)
            {
                await AddFolderFilesToZipAsync(sf, zip, prefix + "/" + sf.Name);
            }
        }

        private async Task ApiUploadAsync(string relativePath, IInputStream input, IOutputStream output, Dictionary<string, List<string>> qs)
        {
            try
            {
                var dr = new DataReader(input) { InputStreamOptions = InputStreamOptions.Partial };
                var buf = new List<byte>();
                while (true)
                {
                    uint loaded = await dr.LoadAsync(1024);
                    if (loaded == 0) break;
                    var chunk = new byte[loaded];
                    dr.ReadBytes(chunk);
                    buf.AddRange(chunk);
                }
                var destFolder = _root;
                if (!string.IsNullOrEmpty(relativePath))
                {
                    try { destFolder = await _root.GetFolderAsync(relativePath.Replace('/', Path.DirectorySeparatorChar)); } catch { destFolder = _root; }
                }
                var f = await destFolder.CreateFileAsync("uploaded.bin", CreationCollisionOption.GenerateUniqueName);
                await FileIO.WriteBytesAsync(f, buf.ToArray());
                await WriteStringResponseAsync(output, "{\"ok\":true}", "200 OK", "application/json; charset=utf-8");
                return;
            }
            catch { }
            await WriteStringResponseAsync(output, "{\"ok\":false}", "500 Internal Server Error", "application/json; charset=utf-8");
        }

        private async Task<bool> ApiMakeDirAsync(string relativePath)
        {
            try
            {
                var rel = relativePath.Replace('/', Path.DirectorySeparatorChar);
                await _root.CreateFolderAsync(rel, CreationCollisionOption.OpenIfExists);
                return true;
            }
            catch { return false; }
        }

        private async Task<bool> ApiDeleteAsync(string relativePath)
        {
            try
            {
                var rel = relativePath.Replace('/', Path.DirectorySeparatorChar);
                var abs = Path.Combine(_root.Path, rel);
                if (File.Exists(abs))
                {
                    File.Delete(abs);
                    return true;
                }
                else
                {
                    var folder = await _root.GetFolderAsync(rel);
                    await folder.DeleteAsync();
                    return true;
                }
            }
            catch { return false; }
        }

        private async Task<bool> ApiRenameAsync(string oldRel, string newRel)
        {
            try
            {
                var oldPath = oldRel.Replace('/', Path.DirectorySeparatorChar);
                var newName = newRel; // only name
                var abs = Path.Combine(_root.Path, oldPath);
                if (File.Exists(abs))
                {
                    var file = await StorageFile.GetFileFromPathAsync(abs);
                    await file.RenameAsync(newName);
                    return true;
                }
                else
                {
                    var folder = await _root.GetFolderAsync(oldPath);
                    await folder.RenameAsync(newName);
                    return true;
                }
            }
            catch { return false; }
        }

        private async Task WriteZipFromFolderAsync(StorageFolder folder, IOutputStream output, string fileName)
        {
            try
            {
                var ms = new MemoryStream();
                using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, true))
                {
                    await AddFolderFilesToZipAsync(folder, zip, folder.Name);
                }
                ms.Seek(0, SeekOrigin.Begin);
                await WriteBinaryResponseAsync(output, ms, "application/zip", fileName);
            }
            catch { await WriteStringResponseAsync(output, "Error", "500 Internal Server Error", "text/plain"); }
        }

        private async Task WriteStringResponseAsync(IOutputStream output, string content, string status = "200 OK", string contentType = "text/plain")
        {
            try
            {
                var sb = new StringBuilder();
                sb.AppendFormat("HTTP/1.1 {0}\r\n", status);
                sb.AppendFormat("Content-Type: {0}\r\n", contentType);
                var bytes = Encoding.UTF8.GetBytes(content);
                sb.AppendFormat("Content-Length: {0}\r\n", bytes.Length);
                sb.Append("Connection: close\r\n");
                sb.Append("\r\n");
                var header = Encoding.UTF8.GetBytes(sb.ToString());
                await output.WriteAsync(header.AsBuffer());
                await output.WriteAsync(bytes.AsBuffer());
                await output.FlushAsync();
            }
            catch { }
        }

        private async Task WriteBinaryResponseAsync(IOutputStream output, Stream stream, string contentType, string fileName)
        {
            try
            {
                var sb = new StringBuilder();
                sb.Append("HTTP/1.1 200 OK\r\n");
                sb.AppendFormat("Content-Type: {0}\r\n", contentType);
                sb.AppendFormat("Content-Disposition: attachment; filename=\"{0}\"\r\n", WebUtility.UrlEncode(fileName));
                sb.AppendFormat("Content-Length: {0}\r\n", stream.Length);
                sb.Append("Connection: close\r\n");
                sb.Append("\r\n");
                var header = Encoding.UTF8.GetBytes(sb.ToString());
                await output.WriteAsync(header.AsBuffer());
                stream.Seek(0, SeekOrigin.Begin);
                var buf = new byte[8192];
                int r = 0;
                while ((r = await stream.ReadAsync(buf, 0, buf.Length)) > 0)
                {
                    await output.WriteAsync(buf.AsBuffer(0, r));
                }
                await output.FlushAsync();
            }
            catch { }
        }

        // simple web UI
        private string GetWebUiHtml()
        {
            return "<html><head><meta charset=\"utf-8\"></head><body><h3>CX Drop �ļ�������</h3><p>��ʹ��Ӧ����ҳ����й�����</p></body></html>";
        }
    }
}
