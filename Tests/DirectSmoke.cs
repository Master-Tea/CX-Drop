using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CX_Drop.Nearby;
using Windows.Storage;

internal static partial class NearbySmoke
{
    private const string Guest = "192.168.21.10";
    private const string Other = "192.168.21.11";
    private static readonly byte[] Empty = new byte[0];
    private static byte[] Http(string method, string path, int length, string host = "cxdrop.local:45830") =>
        Encoding.ASCII.GetBytes($"{method} {path} HTTP/1.1\r\nHost: {host}\r\nContent-Length: {length}\r\n\r\n");

    private static async Task<string> Request(DirectExchange web, string method, string path, int code,
        bool approve = false, string guest = Guest, byte[] body = null, int? declared = null, string host = "cxdrop.local:45830")
    {
        using (var timeout = new CancellationTokenSource(5000))
        using (var output = new MemoryStream())
        {
            var data = body ?? Empty;
            var input = new MemoryStream(Http(method, path, declared ?? data.Length, host).Concat(data).ToArray());
            var request = await web.ReadAsync(input, output, guest, timeout.Token);
            bool asked = false;
            if (request != null && request.IsEntry)
                await web.AdmitAsync(request, output, () => { asked = true; return Task.FromResult(approve); }, timeout.Token);
            else if (request != null)
                await web.ServeAsync(request, input, output, (name, length) =>
                {
                    Check(!Directory.EnumerateFileSystemEntries(staging.Path).Any(), "Premature upload");
                    asked = true;
                    return Task.FromResult(approve);
                }, (n, total) => { }, timeout);
            var response = Encoding.UTF8.GetString(output.ToArray());
            Check(response.StartsWith("HTTP/1.1 " + code + " "), "Response to " + path + " was " + response.Substring(0, Math.Min(60, response.Length)));
            if (approve) Check(asked, "No consent for " + path);
            if (code == 400 || code == 404) Check(!asked, "Invalid request triggered a prompt");
            return response;
        }
    }

    private static async Task<byte[]> SocketRequest(DirectExchange web, string method, string route, byte[] body)
    {
        byte[] result = null;
        await Pair(async (input, output, op) =>
        {
            var header = Http(method, web.Path + route, body.Length);
            await output.WriteAsync(header, 0, header.Length - 2);
            await output.FlushAsync();
            await Task.Delay(25);
            await output.WriteAsync(header, header.Length - 2, 2);
            await output.WriteAsync(body, 0, body.Length);
            await output.FlushAsync();
            var head = new MemoryStream();
            var next = new byte[1];
            int last = 0;
            while (last != 0x0d0a0d0a)
            {
                await NearbyProtocol.ReadExactlyAsync(input, next, 1, op.Token);
                last = (last << 8) | next[0];
                head.WriteByte(next[0]);
                Check(head.Length < 8192, "Unexpected response header");
            }
            var text = Encoding.ASCII.GetString(head.ToArray());
            Check(text.StartsWith("HTTP/1.1 200 "), "Unexpected HTTP reply " + text);
            var length = text.Split('\n').Single(s => s.StartsWith("Content-Length: ")).Substring(16).Trim();
            if (method == "GET") Check(text.Contains(Uri.EscapeDataString(files[0].Name)), "Incorrect Unicode download name");
            result = new byte[int.Parse(length)];
            await NearbyProtocol.ReadExactlyAsync(input, result, result.Length, op.Token);
        }, async (input,output,op) =>
        {
            var request = await web.ReadAsync(input, output, Guest, op.Token);
            Check(request != null, "Request parse failed");
            long done = 0;
            var saved = await web.ServeAsync(request, input, output, (name, count) => { throw new Exception("Unexpected prompt"); },
                (n, total) => done = n, op);
            Check(done == bytes.Length, "Incomplete HTTP progress");
            if (method == "POST") Check(saved != null && File.ReadAllBytes(saved.Path).SequenceEqual(body), "HTTP upload mismatch");
        });
        return result;
    }

    private static string Body(string http) => http.Substring(http.IndexOf("\r\n\r\n", StringComparison.Ordinal) + 4);

    private static async Task TestDirectAsync(StorageFolder folder)
    {
        var id = DirectPeer.ParseId(Encoding.ASCII.GetBytes("CX1/" + Pc.Id));
        Check(id == Pc.Id && DirectPeer.ParseId(Encoding.ASCII.GetBytes("CX0/" + Pc.Id)) == null &&
            DirectPeer.ParseId(Encoding.ASCII.GetBytes("CX1/bad")) == null, "Invalid discovery metadata");
        Console.WriteLine("PASS WFDS discovery metadata and session ID");
        var web = new DirectExchange(new[] { files[0] }, bytes.Length, staging, inbox, "A&B <phone>");
        string root = web.Path;
        var denied = await Request(web, "GET", "/", 403);
        Check(!denied.Contains(root) && !denied.Contains(files[0].Name), "Rejected bookmark exposed files");
        await Request(web, "GET", "/", 404, host: "other.local:45830");
        await Request(web, "GET", "/old/", 404);
        await Request(web, "GET", root + "get/0", 403);
        var approved = await Request(web, "GET", "/", 303, true);
        Check(approved.Contains("Location: " + root + "\r\n"), "Bookmark did not direct to the session");
        Console.WriteLine("PASS bookmark access requires explicit approval before redirect");
        var page = await Request(web, "GET", root, 200);
        Check(page.Contains("A&amp;B &lt;phone&gt;") && !page.Contains("<phone>"), "Browser transfer name encoding");
        Check(page.Contains(files[0].Name) && !page.Contains(files[1].Name) && !page.Contains(folder.Path), "File scope leak");
        await Request(web, "GET", root, 403, guest: Other);
        await Request(web, "GET", root + "get/0", 403, guest: Other);
        await Request(web, "GET", root + "get/1", 404);
        await Request(web, "GET", root + "get/-1", 404);
        Console.WriteLine("PASS browser selected files only and one peer per link");
        var download = await SocketRequest(web, "GET", "get/0", Empty);
        Check(download.SequenceEqual(bytes), "HTTP download data");
        Console.WriteLine("PASS browser download across split HTTP headers and WinRT sockets");
        var offer = root + "offer/" + bytes.Length + "/" + Uri.EscapeDataString(files[0].Name);
        await Request(web, "POST", root + "offer/1/..%2Ftest", 400);
        await Request(web, "POST", root + "offer/" + (bytes.Length + 1) + "/x", 400);
        await Request(web, "POST", offer, 403);
        int before = Directory.GetFiles(inbox.Path).Length;
        string ticket = Body(await Request(web, "POST", offer, 200, true));
        Check(ticket.StartsWith("send/") && !Directory.EnumerateFileSystemEntries(staging.Path).Any(), "Upload started at offer");
        await Request(web, "POST", root + ticket, 404, declared: 0);
        await Request(web, "POST", root + ticket, 403, guest: Other, declared: bytes.Length);
        var ack = await SocketRequest(web, "POST", ticket, bytes);
        Check(Encoding.UTF8.GetString(ack).Contains("已保存"), "Missing save receipt");
        await Request(web, "POST", root + ticket, 404, declared: bytes.Length);
        Check(Directory.GetFiles(inbox.Path).Length == before + 1, "Duplicate or overwritten upload");
        Console.WriteLine("PASS multi-megabyte browser upload, consent, size, collision and single-use ticket");
        ticket = Body(await Request(web, "POST", root + "offer/0/empty.txt", 200, true));
        await Request(web, "POST", root + ticket, 200);
        ticket = Body(await Request(web, "POST", offer, 200, true));
        try
        {
            await Request(web, "POST", root + ticket, 200, declared: bytes.Length, body: bytes.Take(160000).ToArray());
            throw new Exception("Truncated HTTP upload succeeded");
        }
        catch (EndOfStreamException) { }
        using (var timeout = new CancellationTokenSource(8000))
        {
            try
            {
                await IncomingFile.SaveAsync(new MemoryStream(bytes), Empty, bytes.Length, "canceled.bin", staging, inbox,
                    (n,total) => timeout.Cancel(), timeout);
                throw new Exception("Cancelled upload succeeded");
            }
            catch (OperationCanceledException) { }
        }
        Check(Directory.GetFiles(inbox.Path).Length == before + 2 && !Directory.EnumerateFileSystemEntries(staging.Path).Any(), "Partial HTTP upload left files");
        var next = new DirectExchange(new StorageFile[0], 0, staging, inbox);
        await Request(next, "GET", web.Path, 404);
        Check(!(await Request(next, "GET", next.Path, 200)).Contains(files[0].Name), "Previous selection carried over");
        Console.WriteLine("PASS empty uploads, cancelled stream, disconnect cleanup and rotated link");
    }
}
