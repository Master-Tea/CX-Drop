using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Windows.Data.Json;

namespace CX_Drop.QuickShare
{
    // CatShare v1: one WSS control channel and a separate HTTPS download.
    // Blocking reads run on workers; the session cancels by closing the sockets.
    internal sealed class AllianceWire
    {
        private readonly Stream input, output;
        private readonly bool client;
        private static readonly Encoding Utf8 = new UTF8Encoding(false, true);
        private const int MaxFrame = 65535;
        internal AllianceWire(Stream input, Stream output, bool client)
        {
            this.input = input;
            this.output = output;
            this.client = client;
        }

        private byte[] Read(int length)
        {
            var data = new byte[length];
            for (int at = 0; at < length;)
            {
                int n = input.Read(data, at, length - at);
                if (n == 0) throw new EndOfStreamException("对方已断开连接。");
                at += n;
            }
            return data;
        }

        private string Line(int limit)
        {
            var text = new StringBuilder();
            while (text.Length < limit)
            {
                int b = input.ReadByte();
                if (b < 0) throw new EndOfStreamException();
                if (b == '\n') return text.ToString().TrimEnd('\r');
                text.Append((char)b);
            }
            throw new InvalidDataException("互传响应头过长。");
        }

        private Dictionary<string, string> Headers(string start)
        {
            if (!Line(4096).StartsWith(start, StringComparison.Ordinal)) throw new InvalidDataException("互传请求或响应不匹配。");
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (int remaining = 16384; remaining > 0;)
            {
                var line = Line(remaining);
                if (line.Length == 0) return headers;
                remaining -= line.Length + 2;
                int colon = line.IndexOf(':');
                if (colon <= 0) throw new InvalidDataException();
                headers[line.Substring(0, colon)] = line.Substring(colon + 1).Trim();
            }
            throw new InvalidDataException();
        }

        private void Http(string text)
        {
            var data = Encoding.ASCII.GetBytes(text + "\r\n\r\n");
            output.Write(data, 0, data.Length);
            output.Flush();
        }

        private static string AcceptKey(string key)
        {
            using (var sha = SHA1.Create())
                return Convert.ToBase64String(sha.ComputeHash(Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
        }

        private static byte[] RandomBytes(int length)
        {
            var bytes = new byte[length];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(bytes);
            return bytes;
        }

        internal void Upgrade(string host)
        {
            const string upgrade = "\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n";
            if (client)
            {
                var key = Convert.ToBase64String(RandomBytes(16));
                Http("GET /websocket HTTP/1.1\r\nHost: " + host + upgrade + "Sec-WebSocket-Version: 13\r\nSec-WebSocket-Key: " + key);
                var reply = Headers("HTTP/1.1 101 ");
                if (reply["Sec-WebSocket-Accept"] != AcceptKey(key)) throw new InvalidDataException("互传握手失败。");
            }
            else
            {
                var request = Headers("GET /websocket HTTP/1.1");
                if (!string.Equals(request["Upgrade"], "websocket", StringComparison.OrdinalIgnoreCase) || request["Sec-WebSocket-Version"] != "13")
                    throw new InvalidDataException("无效的互传握手。");
                Http("HTTP/1.1 101 Switching Protocols" + upgrade + "Sec-WebSocket-Accept: " + AcceptKey(request["Sec-WebSocket-Key"]));
            }
        }

        private void Frame(int opcode, byte[] data)
        {
            if (data.Length > MaxFrame) throw new InvalidDataException();
            output.WriteByte((byte)(128 | opcode));
            output.WriteByte((byte)((client ? 128 : 0) | Math.Min(126, data.Length)));
            if (data.Length >= 126) { output.WriteByte((byte)(data.Length >> 8)); output.WriteByte((byte)data.Length); }
            if (client)
            {
                var mask = RandomBytes(4);
                output.Write(mask, 0, 4);
                for (int i = 0; i < data.Length; i++) data[i] ^= mask[i % 4];
            }
            output.Write(data, 0, data.Length);
            output.Flush();
        }

        private string Next()
        {
            using (var message = new MemoryStream())
            {
                bool first = true;
                while (true)
                {
                    var head = Read(2);
                    int opcode = head[0] & 15, size = head[1] & 127;
                    bool last = (head[0] & 128) != 0;
                    if ((head[0] & 112) != 0 || ((head[1] & 128) != 0) == client || size == 127 || (opcode >= 8 && (!last || size > 125)))
                        throw new InvalidDataException("互传控制帧无效。");
                    if (size == 126) { var length = Read(2); size = length[0] * 256 + length[1]; }
                    var mask = client ? null : Read(4);
                    var bytes = Read(size);
                    if (mask != null) for (int i = 0; i < size; i++) bytes[i] ^= mask[i % 4];
                    if (opcode == 8) throw new EndOfStreamException("对方已结束互传。");
                    if (opcode == 9) { Frame(10, bytes); continue; }
                    if (opcode == 10) continue;
                    if (opcode != (first ? 1 : 0) || message.Length + size > MaxFrame) throw new InvalidDataException();
                    message.Write(bytes, 0, size);
                    if (last) return Utf8.GetString(message.ToArray(), 0, (int)message.Length);
                    first = false;
                }
            }
        }

        internal void Action(string id, string name, JsonObject body) => Frame(1, Utf8.GetBytes("action:" + id + ":" + name + "?" + body.Stringify()));

        internal JsonObject Wait(string name, string ackId = null)
        {
            while (true)
            {
                var parts = Next().Split(new[] { '?' }, 2);
                var fields = parts[0].Split(':');
                if (fields.Length != 3 || !int.TryParse(fields[1], out _)) throw new InvalidDataException();
                var body = parts.Length == 2 ? JsonObject.Parse(parts[1]) : new JsonObject();
                bool match = string.Equals(fields[2], name, StringComparison.OrdinalIgnoreCase);
                if (fields[0] == "ack")
                {
                    if (match && fields[1] == ackId) return body;
                    continue;
                }
                if (fields[0] != "action") throw new InvalidDataException();
                string reply = fields[2].Equals("versionNegotiation", StringComparison.OrdinalIgnoreCase) ? "?{\"version\":1,\"threadLimit\":1}" : "";
                Frame(1, Utf8.GetBytes("ack:" + fields[1] + ":" + fields[2] + reply));
                if (match && ackId == null) return body;
                if (fields[2].Equals("status", StringComparison.OrdinalIgnoreCase)) throw new IOException("对方已取消互传。");
            }
        }

        internal void Status(string task, bool accepted)
        {
            Action("99", "status", new JsonObject { ["taskId"] = JsonValue.CreateStringValue(task), ["id"] = JsonValue.CreateStringValue(task),
                ["type"] = JsonValue.CreateNumberValue(accepted ? 1 : 3), ["reason"] = JsonValue.CreateStringValue(accepted ? "ok" : "user refuse") });
            Wait("status", "99");
        }

        internal void BeginZip(string task)
        {
            Headers("GET /download?taskId=" + task + " HTTP/1.1");
            Http("HTTP/1.1 200 OK\r\nContent-Type: application/zip\r\nConnection: close");
        }

        internal void Download(string host, string task, Stream zip, long max, Action<long> progress)
        {
            Http("GET /download?taskId=" + Uri.EscapeDataString(task) + " HTTP/1.1\r\nHost: " + host + "\r\nConnection: close");
            var headers = Headers("HTTP/1.1 200 ");
            bool chunked = headers.TryGetValue("Transfer-Encoding", out string encoding) && encoding.Equals("chunked", StringComparison.OrdinalIgnoreCase);
            long remaining = -1, received = 0;
            if (!chunked && headers.TryGetValue("Content-Length", out string length) && (!long.TryParse(length, out remaining) || remaining < 0 || remaining > max))
                throw new InvalidDataException("压缩包长度异常。");
            var buffer = new byte[65536];
            do
            {
                if (chunked)
                {
                    if (!long.TryParse(Line(256).Split(';')[0], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out remaining) || remaining < 0 || remaining > max - received)
                        throw new InvalidDataException("压缩包分段异常。");
                    if (remaining == 0) return;
                }
                while (remaining != 0)
                {
                    int n = input.Read(buffer, 0, remaining < 0 ? buffer.Length : (int)Math.Min(buffer.Length, remaining));
                    if (n == 0 && remaining < 0) return;
                    if (n == 0) throw new EndOfStreamException();
                    if (n > max - received) throw new InvalidDataException("压缩包超过申报大小。");
                    zip.Write(buffer, 0, n);
                    received += n;
                    if (remaining > 0) remaining -= n;
                    progress(received);
                }
                if (chunked && Line(2) != "") throw new InvalidDataException();
            } while (chunked);
        }
    }
}
