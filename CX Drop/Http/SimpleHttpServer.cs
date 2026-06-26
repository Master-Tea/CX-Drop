using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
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
using Windows.ApplicationModel.Core;
using CX_Drop.Helpers;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.ApplicationModel;
using System.Runtime.InteropServices; // ���Ӵ� using ָ��

namespace CX_Drop.Http
{
    public class SimpleHttpServer
    {
        private StreamSocketListener _listener;
        private bool _useIPv6;
        public int Port { get; private set; }
        public bool IsRunning { get; private set; }
        public ObservableCollection<FileItem> FileList { get; set; }
        public string Password { get; set; }

        // cache packaged icon files
        private static List<StorageFile> _iconFiles;

        public SimpleHttpServer(int port, ObservableCollection<FileItem> fileList, string password = null, bool useIPv6 = false)
        {
            Port = port;
            FileList = fileList;
            Password = password;
            _useIPv6 = useIPv6;
        }

        public async Task<bool> StartAsync()
        {
            if (IsRunning) return true;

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
            catch (COMException comEx)
            {
                // port in use or other socket error
                try { _listener.ConnectionReceived -= Listener_ConnectionReceived; } catch { }
                try { _listener.Dispose(); } catch { }
                _listener = null;
                IsRunning = false;
                // optionally log or show UI message
                return false;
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

                     // Determine if there's a body to read
                     ulong contentLength = 0;
                     if (headers.ContainsKey("Content-Length")) ulong.TryParse(headers["Content-Length"], out contentLength);

                    byte[] bodyBuffer = new byte[0];
                    if (contentLength > 0)
                    {
                        var body = new List<byte>();
                        // If we already read bytes after headers when accumulating, include them
                        if (headerEndIndex >= 0 && headerBytesAll.Length > headerEndIndex + 4)
                        {
                            var prefix = headerBytesAll.Skip(headerEndIndex + 4).ToArray();
                            body.AddRange(prefix);
                        }
                        // remaining bytes to read
                        long remaining = (long)contentLength - body.Count;
                        while (remaining > 0)
                        {
                            var toLoad = (uint)Math.Min(8192, remaining);
                            var load = await reader.LoadAsync(toLoad);
                            if (load == 0) break;
                            var chunk = new byte[load];
                            reader.ReadBytes(chunk);
                            body.AddRange(chunk);
                            remaining -= load;
                        }
                        bodyBuffer = body.ToArray();
                    }

                     // Handle routes
                     if (method == "GET" && (urlPath == "/" || urlPath == "/index.html"))
                    {
                        var html = GetWebPageHtml();
                        await WriteStringResponseAsync(output, html, "200 OK", "text/html; charset=utf-8");
                    }
                    else if (method == "GET" && urlPath.StartsWith("/files/"))
                    {
                        var fileName = Uri.UnescapeDataString(urlPath.Substring(7));
                        var file = FileList?.FirstOrDefault(f => f.FileName == fileName);
                        if (file != null)
                        {
                            try
                            {
                                var storageFile = await StorageFile.GetFileFromPathAsync(file.FilePath);
                                using (var stream = await storageFile.OpenStreamForReadAsync())
                                {
                                    var contentType = "application/octet-stream";
                                    try { contentType = storageFile.ContentType; } catch { }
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
                        if (FileList != null)
                        {
                            for (int i = 0; i < FileList.Count; i++)
                            {
                                var f = FileList[i];
                                var iconName = await DetermineIconNameForFileAsync(f);
                                var iconPath = string.IsNullOrEmpty(iconName) ? string.Empty : "/icons/" + iconName.Replace('\\','/');
                                sbj.Append('{');
                                sbj.AppendFormat("\"FileName\":\"{0}\",", JsonEscape(f.FileName));
                                sbj.AppendFormat("\"FileSize\":{0},", f.FileSize);
                                sbj.AppendFormat("\"UploadTime\":\"{0}\",", f.UploadTime.ToString("o"));
                                sbj.AppendFormat("\"Icon\":\"{0}\"", JsonEscape(iconPath));
                                sbj.Append('}');
                                if (i < FileList.Count - 1) sbj.Append(',');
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
                    else if (method == "POST" && urlPath == "/upload")
                    {
                        if (headers.TryGetValue("Content-Type", out string ct) && ct.Contains("multipart/form-data"))
                        {
                            var boundaryIdx = ct.IndexOf("boundary=");
                            if (boundaryIdx >= 0)
                            {
                                var boundary = "--" + ct.Substring(boundaryIdx + "boundary=".Length).Trim();
                                var files = ParseMultipart(bodyBuffer, boundary);
                                foreach (var mf in files)
                                {
                                    var folder = await FileHelper.GetTempFolderAsync();
                                    var storageFile = await folder.CreateFileAsync(mf.FileName, CreationCollisionOption.GenerateUniqueName);
                                    using (var fs = await storageFile.OpenStreamForWriteAsync())
                                    {
                                        await fs.WriteAsync(mf.Data, 0, mf.Data.Length);
                                    }
                                    var fileItem = new FileItem
                                    {
                                        FileName = storageFile.Name,
                                        FileSize = (long)(await storageFile.GetBasicPropertiesAsync()).Size,
                                        UploadTime = DateTimeOffset.Now,
                                        FilePath = storageFile.Path,
                                        IsImage = storageFile.FileType.ToLower().Contains(".jpg") || storageFile.FileType.ToLower().Contains(".png") || storageFile.FileType.ToLower().Contains(".jpeg") || storageFile.FileType.ToLower().Contains(".gif")
                                    };
                                    var dispatcher = CoreApplication.MainView.CoreWindow.Dispatcher;
                                    await dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
                                    {
                                        FileList?.Add(fileItem);
                                    });
                                }
                                await WriteRedirectAsync(output, "/");
                            }
                            else
                            {
                                await WriteStringResponseAsync(output, "Bad Request", "400 Bad Request", "text/plain");
                            }
                        }
                        else
                        {
                            await WriteStringResponseAsync(output, "Bad Request", "400 Bad Request", "text/plain");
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
            var buffer = new byte[8192];
            int read;
            while ((read = await stream.ReadAsync(buffer, 0, buffer.Length)) > 0)
            {
                await output.WriteAsync(buffer.Take(read).ToArray().AsBuffer());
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

        private List<MultipartFile> ParseMultipart(byte[] body, string boundary)
        {
            var list = new List<MultipartFile>();
            var sep = Encoding.UTF8.GetBytes(boundary);
            int idx = 0;
            while (idx < body.Length)
            {
                var bIndex = IndexOf(body, sep, idx);
                if (bIndex == -1) break;
                idx = bIndex + sep.Length + 2; // skip \r\n
                var headerEnd = IndexOf(body, Encoding.UTF8.GetBytes("\r\n\r\n"), idx);
                if (headerEnd == -1) break;
                var headerBytes = body.Skip(idx).Take(headerEnd - idx).ToArray();
                var headerStr = Encoding.UTF8.GetString(headerBytes);
                string fileName = null;
                foreach (var line in headerStr.Split(new[] { "\r\n" }, StringSplitOptions.RemoveEmptyEntries))
                {
                    if (line.StartsWith("Content-Disposition", StringComparison.OrdinalIgnoreCase))
                    {
                        var fnIndex = line.IndexOf("filename=", StringComparison.OrdinalIgnoreCase);
                        if (fnIndex >= 0)
                        {
                            var part = line.Substring(fnIndex + "filename=".Length).Trim();
                            if (part.StartsWith("\"")) part = part.Trim('"');
                            fileName = part.Trim('"');
                        }
                    }
                }
                var dataStart = headerEnd + 4;
                var nextBoundary = IndexOf(body, sep, dataStart);
                if (nextBoundary == -1) break;
                var data = body.Skip(dataStart).Take(nextBoundary - dataStart - 2).ToArray(); // strip ending \r\n
                if (!string.IsNullOrEmpty(fileName))
                {
                    // sanitize file name
                    foreach (var c in Path.GetInvalidFileNameChars()) fileName = fileName.Replace(c, '_');
                    list.Add(new MultipartFile { FileName = fileName, Data = data });
                }
                idx = nextBoundary;
            }
            return list;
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
            return @"<!doctype html>
<html>
<head>
<meta charset='utf-8'>
<title>CX Drop - ���ļ�����</title>
<meta name='viewport' content='width=device-width,initial-scale=1,user-scalable=no'>
<style>
body{font-family:Segoe UI,Arial,sans-serif;max-width:100vw;margin:0;padding:0;background:#f8f8f8;}
.container{max-width:600px;margin:0 auto;padding:16px;}
h2{font-size:1.5em;margin:16px 0;} 
form{margin-bottom:12px;}
.file{border-bottom:1px solid #ccc;padding:8px 0;display:flex;align-items:center;}
.thumb{width:48px;height:48px;object-fit:cover;margin-right:8px;border-radius:4px;background:#eee}
.meta{color:#777;font-size:12px;margin-top:4px}
.filename{font-weight:600}
a.filename-link{color:#0066cc;text-decoration:underline}
@media (max-width:600px){.container{padding:4vw;}h2{font-size:1.2em;}.file{font-size:0.95em;}}
.progress-bar{width:100%;height:8px;background:#eee;border-radius:4px;overflow:hidden;margin:8px 0;}
.progress-bar-inner{height:100%;background:#4caf50;width:0;transition:width 0.2s;}
</style>
</head>
<body>
<div class='container'>
<h2>CX Drop - ���ļ�����</h2>
<form id='uploadForm' method='post' enctype='multipart/form-data' action='/upload' onsubmit='return false;'>
<input type='file' id='fileInput' name='file' multiple style='width:100%;max-width:100%;'/>
<div class='progress-bar' id='progressBar' style='display:none;'><div class='progress-bar-inner' id='progressBarInner'></div></div>
<button type='button' style='width:100%;margin-top:8px;' onclick='doUpload()'>�ϴ�</button>
</form>
<hr/>
<div id='list'></div>
</div>
<script>
var uploading = false;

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

function doUpload(){
  if(uploading) return;
  var input=document.getElementById('fileInput');
  var files=input.files;
  if(!files || !files.length) return alert('��ѡ���ļ�');

  getList(function(items){
    var exists = {};
    for(var i=0;i<items.length;i++) exists[items[i].FileName]=true;
    var duplicate = false;
    if(window.FormData){
      var form = new FormData();
      var added = 0;
      for(var j=0;j<files.length;j++){
        if(exists[files[j].name]){ duplicate = true; continue; }
        form.append('file', files[j]);
        added++;
      }
      if(duplicate) alert('�����ļ��Ѵ��ڣ��������ظ��ļ�');
      if(added===0) return alert('û��Ҫ�ϴ����ļ�');

      var xhr = new XMLHttpRequest();
      xhr.open('POST', '/upload', true);
      if(xhr.upload && ('onprogress' in xhr.upload)){
        xhr.upload.onprogress = function(e){ if(e.lengthComputable){ var percent = Math.round(e.loaded*100/e.total); document.getElementById('progressBar').style.display='block'; document.getElementById('progressBarInner').style.width = percent + '%'; } };
      }
      xhr.onload = function(){ document.getElementById('progressBar').style.display='none'; document.getElementById('progressBarInner').style.width='0'; uploading = false; if(xhr.status>=200 && xhr.status<300){ loadList(); } else { alert('�ϴ�ʧ��'); } };
      xhr.onerror = function(){ uploading = false; alert('�ϴ�ʧ��'); };
      uploading = true; try{ xhr.send(form); }catch(e){ uploading=false; alert('�ϴ�ʧ��'); }

    } else {
      if(duplicate) alert('�����ļ��Ѵ��ڣ��������ظ��ļ�');
      var iframe = document.createElement('iframe'); iframe.name = 'upload_iframe_' + (new Date()).getTime(); iframe.style.display = 'none'; document.body.appendChild(iframe);
      var formEl = document.createElement('form'); formEl.method = 'post'; formEl.enctype = 'multipart/form-data'; formEl.action = '/upload'; formEl.target = iframe.name;
      var clone = input.cloneNode(); input.parentNode.insertBefore(clone, input);
      formEl.appendChild(input); document.body.appendChild(formEl);
      iframe.onload = function(){ try{ if(formEl.parentNode) formEl.parentNode.removeChild(formEl); if(iframe.parentNode) iframe.parentNode.removeChild(iframe); loadList(); }catch(e){} uploading = false; };
      uploading = true; try{ formEl.submit(); }catch(e){ uploading=false; alert('�ϴ�ʧ��'); }
    }
  });
}

function formatTime(t){ try{ var d = new Date(t); return d.toLocaleString(); }catch(e){ return t; } }

function loadList(){
  getList(function(items){
    var html='';
    for(var i=0;i<items.length;i++){
      var it = items[i];
      var div = document.createElement('div'); div.className='file';
      var img = document.createElement('img'); img.className='thumb';
      // Prefer server-provided Icon; fallback to file thumbnail for images or generated SVG icon
      if(it.Icon && it.Icon.length){
        img.src = it.Icon;
      } else if(it.FileName && it.FileName.match(/\.(jpg|jpeg|png|gif)$/i)){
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
  });
}

function generateIconDataUrl(ext){
  if(!ext) ext = 'file';
  var w = 48, h = 48;
  var bg = '#e0e0e0';
  var fg = '#555';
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
</script>
</body>
</html>";
        }
    }
}