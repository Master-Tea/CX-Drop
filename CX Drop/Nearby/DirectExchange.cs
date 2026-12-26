using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Windows.Security.Cryptography;
using Windows.Storage;

namespace CX_Drop.Nearby
{
    // A short-lived, one-peer browser exchange. The public HTTP server's file
    // list, paths, passwords and upload state are deliberately not part of it.
    internal sealed class DirectExchange
    {
        private readonly IReadOnlyList<StorageFile> _files;
        private readonly long _limit;
        private readonly StorageFolder _staging, _destination;
        private readonly string _prefix = "/" + RandomKey() + "/";
        private string _peer;
        private string _ticket, _name;
        private long _length;
        private DateTime _until;
        internal const string Host = "cxdrop.local";
        internal const string Port = "45830";
        internal const string DirectLinkName = Host + ":" + Port;
        internal string Path => _prefix;
        internal IReadOnlyList<StorageFile> Files => _files;

        // The bookmarked name is public. Only a tap on the host may exchange it
        // for this session's random link. Do not advertise any filenames via DNS.
        internal async Task<bool> AdmitAsync(Request request, Stream output, Func<Task<bool>> approve, CancellationToken ct)
        {
            if (!request.IsEntry || (_peer != null && _peer != request.Address) || !await approve())
            {
                await RespondAsync(output, "403 Forbidden", "本机未允许打开传输页。", ct).ConfigureAwait(false);
                return false;
            }
            Interlocked.CompareExchange(ref _peer, request.Address, null);
            if (_peer != request.Address)
            {
                await RespondAsync(output, "403 Forbidden", "已有设备连接。", ct).ConfigureAwait(false);
                return false;
            }
            var redirect = Encoding.ASCII.GetBytes(Headers("303 See Other", "text/plain", 0) + "Location: " + _prefix + "\r\n\r\n");
            await output.WriteAsync(redirect, 0, redirect.Length, ct).ConfigureAwait(false);
            await output.FlushAsync(ct).ConfigureAwait(false);
            return true;
        }
        internal static string RandomKey() => CryptographicBuffer.EncodeToHexString(CryptographicBuffer.GenerateRandom(12));

        private readonly string _displayName;
        internal DirectExchange(IReadOnlyList<StorageFile> files, long limit, StorageFolder staging, StorageFolder destination, string displayName = null)
        {
            _displayName = WebUtility.HtmlEncode(Helpers.TransferName.OrApp(displayName));
            if (files.Count > NearbyProtocol.MaxFiles) throw new InvalidDataException("一次最多分享 100 个文件。");
            _files = files.ToArray();
            _limit = limit;
            _staging = staging;
            _destination = destination;
        }

        internal sealed class Request
        {
            public string Method, Route, Address;
            public bool IsEntry => Method == "GET" && Route == null;
            public bool Sent;
            public long Length;
            public byte[] Prefix;
        }

        // Parse before claiming the UI. A browser may preconnect idle sockets, request
        // a favicon or probe the network while the user is deciding on an upload.
        internal async Task<Request> ReadAsync(Stream input, Stream output, string address, CancellationToken ct)
        {
            var bytes = new byte[16384];
            int used = 0, end = -1;
            while (used < bytes.Length && end < 0)
            {
                int count = await input.ReadAsync(bytes, used, bytes.Length - used, ct).ConfigureAwait(false);
                if (count == 0) return null;
                int start = Math.Max(0, used - 3);
                used += count;
                for (int i = start; i <= used - 4; i++)
                {
                    if (bytes[i] == 13 && bytes[i + 1] == 10 && bytes[i + 2] == 13 && bytes[i + 3] == 10)
                    {
                        end = i;
                        break;
                    }
                }
            }
            if (end < 0) return null;
            var lines = Encoding.ASCII.GetString(bytes, 0, end).Split(new[] { "\r\n" }, StringSplitOptions.None);
            var row = lines[0].Split(' ');
            if (row.Length == 3 && row[0] == "GET" && row[1] == "/" &&
                lines.Any(line => line.Equals("Host: " + DirectLinkName, StringComparison.OrdinalIgnoreCase)))
            {
                return new Request { Method = "GET", Address = address };
            }
            if (row.Length != 3 || !row[1].StartsWith(_prefix, StringComparison.Ordinal) ||
                (row[0] != "POST" && row[0] != "GET"))
            {
                await RespondAsync(output, "404 Not Found", "链接已失效，请重新扫码。", ct).ConfigureAwait(false);
                return null;
            }
            long length = -1;
            foreach (var line in lines.Skip(1))
            {
                int split = line.IndexOf(':');
                if (split < 1) return null;
                string header = line.Substring(0, split).Trim();
                if (header.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase)) return null;
                if (header.Equals("Content-Length", StringComparison.OrdinalIgnoreCase) &&
                    (length >= 0 || !long.TryParse(line.Substring(split + 1).Trim(), NumberStyles.None,
                        CultureInfo.InvariantCulture, out length))) return null;
            }
            string route = row[1].Substring(_prefix.Length);
            if (route.Length == 0 && row[0] == "GET") Interlocked.CompareExchange(ref _peer, address, null);
            if (_peer != address)
            {
                await RespondAsync(output, "403 Forbidden", "请在已连接的设备打开链接。", ct).ConfigureAwait(false);
                return null;
            }
            if (route.Length == 0 && row[0] == "GET")
            {
                await RespondAsync(output, "200 OK", Page(), ct, "text/html; charset=utf-8").ConfigureAwait(false);
                return null;
            }
            return new Request { Method = row[0], Route = route, Length = length, Prefix = bytes.Skip(end + 4).Take(used - end - 4).ToArray() };
        }

        // Serialized by NearbyView, including the confirmation prompt. A one-use ticket
        // binds the approved name and size to the subsequent request carrying the bytes.
        internal async Task<StorageFile> ServeAsync(Request request, Stream input, Stream output,
            Func<string, long, Task<bool>> confirm, Action<long, long> report, CancellationTokenSource timeout)
        {
            var ct = timeout.Token;
            timeout.CancelAfter(TimeSpan.FromSeconds(60));
            var parts = request.Route.Split('/');
            int index;
            if (request.Method == "GET" && parts.Length == 2 && parts[0] == "get" &&
                int.TryParse(parts[1], out index) && index >= 0 && index < _files.Count)
            {
                var file = _files[index];
                using (var source = await file.OpenStreamForReadAsync())
                {
                    var header = Headers("200 OK", "application/octet-stream", source.Length) +
                        "Content-Disposition: attachment; filename*=UTF-8''" + Uri.EscapeDataString(file.Name) + "\r\n\r\n";
                    var bytes = Encoding.ASCII.GetBytes(header);
                    await output.WriteAsync(bytes, 0, bytes.Length, ct).ConfigureAwait(false);
                    await IncomingFile.CopyAsync(source, output, 0, source.Length, report, timeout).ConfigureAwait(false);
                    request.Sent = true;
                }
                return null;
            }
            long length;
            if (request.Method == "POST" && parts.Length == 3 && parts[0] == "offer" && request.Length <= 0 &&
                long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out length))
            {
                var name = Uri.UnescapeDataString(parts[2]);
                if (!NearbyProtocol.IsSafeName(name) || (_limit > 0 && length > _limit))
                {
                    await RespondAsync(output, "400 Bad Request", "文件名无效或超出接收方设置的单文件大小上限。", ct).ConfigureAwait(false);
                    return null;
                }
                _ticket = null;
                timeout.CancelAfter(TimeSpan.FromSeconds(75));
                if (!await confirm(name, length).ConfigureAwait(false))
                {
                    await RespondAsync(output, "403 Forbidden", "对方已拒绝或确认超时。", ct).ConfigureAwait(false);
                    return null;
                }
                _name = name;
                _length = length;
                _until = DateTime.UtcNow.AddSeconds(60);
                _ticket = "send/" + RandomKey();
                await RespondAsync(output, "200 OK", _ticket, ct).ConfigureAwait(false);
                return null;
            }
            if (request.Method == "POST" && request.Route == _ticket && DateTime.UtcNow < _until && request.Length == _length)
            {
                _ticket = null;
                var file = await IncomingFile.SaveAsync(input, request.Prefix, _length, _name, _staging, _destination,
                    report, timeout).ConfigureAwait(false);
                try { await RespondAsync(output, "200 OK", "对方已保存：" + file.Name, ct).ConfigureAwait(false); }
                catch (Exception ex) when (ex is IOException || ex is ObjectDisposedException || ex is OperationCanceledException) { }
                return file;
            }
            await RespondAsync(output, "404 Not Found", "传输请求已失效，请重新选择文件。", ct).ConfigureAwait(false);
            return null;
        }

        private static string Headers(string code, string type, long length) =>
            "HTTP/1.1 " + code + "\r\nConnection: close\r\nCache-Control: no-store\r\nReferrer-Policy: no-referrer\r\n" +
            "X-Content-Type-Options: nosniff\r\nX-Frame-Options: DENY\r\nContent-Type: " + type +
            "\r\nContent-Length: " + length.ToString(CultureInfo.InvariantCulture) + "\r\n";

        internal static async Task RespondAsync(Stream output, string code, string text, CancellationToken ct,
            string type = "text/plain; charset=utf-8")
        {
            var body = Encoding.UTF8.GetBytes(text);
            var header = Encoding.ASCII.GetBytes(Headers(code, type, body.Length) + "\r\n");
            await output.WriteAsync(header, 0, header.Length, ct).ConfigureAwait(false);
            await output.WriteAsync(body, 0, body.Length, ct).ConfigureAwait(false);
            await output.FlushAsync(ct).ConfigureAwait(false);
        }

        private string Page()
        {
            var list = new StringBuilder();
            for (int i = 0; i < _files.Count; i++)
                list.Append("<a href='get/").Append(i).Append("' download>↓　").Append(WebUtility.HtmlEncode(_files[i].Name)).Append("</a>");
            if (list.Length == 0) list.Append("<p>对方还没有选择文件。</p>");
            return @"<!doctype html><html lang='zh-CN'><meta charset='utf-8'><meta name='viewport' content='width=device-width,initial-scale=1'>
<title>CX Drop · 两机直连</title><style>[hidden]{display:none!important}
body{font:16px/1.55 system-ui,sans-serif;background:#eff4fa;color:#142e48;margin:0}main{max-width:34rem;margin:auto;padding:32px 20px}section{background:white;border-radius:18px;padding:18px 20px;margin:14px 0}h1{font-size:28px;margin:0}h2{font-size:18px;margin:0 0 12px}p{color:#455973}a,button{display:block;text-align:left;padding:13px 12px;border-radius:10px;margin-top:6px;overflow-wrap:anywhere;font:inherit;color:#07589e;text-decoration:none;background:#edf6ff}button{width:100%;border:0;background:#075bae;color:white;text-align:center}button:disabled{opacity:.6}progress{width:100%}#status{overflow-wrap:anywhere}</style>
<main><h1 style='overflow-wrap:anywhere'>" + _displayName + @"</h1><p>两机直连 · 请保持 Wi-Fi 连接</p><section><h2>接收文件</h2>" + list + @"</section>
<section><h2>发送给对方</h2><input type='file' multiple hidden id='input'><button id='pick'>选择文件并发送</button><p aria-live='polite' id='status'>对方确认后才开始传输。</p><progress id='bar' hidden max='100'></progress><button id='stop' hidden style='background:#435569'>取消发送</button></section></main>
<script>
const pick=document.querySelector('#pick'), input=document.querySelector('#input'), info=document.querySelector('#status'), bar=document.querySelector('#bar'), stopBtn=document.querySelector('#stop');
let active;
function request(path, file){return new Promise((resolve,reject)=>{
 const x=active=new XMLHttpRequest(); x.open('POST',path);
 x.onload=()=>x.status===200?resolve(x.responseText):reject(Error(x.responseText||'传输失败'));
 x.onerror=()=>reject(Error('连接中断，请保持设备联网并重新选择。'));x.onabort=()=>reject(Error('已取消'));
 if(file)x.upload.onprogress=e=>{bar.hidden=false;bar.value=100*e.loaded/(file.size||1);info.textContent=bar.value===100?'正在等待保存…':'正在发送 '+file.name};
 x.send(file||null);
})}
pick.onclick=()=>input.click();stopBtn.onclick=()=>{if(active)active.abort()};
input.onchange=async()=>{pick.disabled=true;stopBtn.hidden=false;let done=0;
 try{for(const f of input.files){info.textContent='等待对方接收 '+f.name;bar.hidden=true;
 const path=await request('offer/'+f.size+'/'+encodeURIComponent(f.name));await request(path,f);done++}
 if(done)info.textContent='对方已保存 '+done+' 个文件。';}
 catch(e){info.textContent='已完成 '+done+' 个。'+e.message}
 finally{active=null;input.value='';pick.disabled=false;bar.hidden=true;stopBtn.hidden=true}}
</script></html>";
        }
    }
}
