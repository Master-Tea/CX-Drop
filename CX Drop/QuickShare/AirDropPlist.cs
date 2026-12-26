// Binary property list subset for AirDrop's Discover and Ask. See QUICKSHARE.md.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace CX_Drop.QuickShare
{
    internal sealed class AirDropPlist
    {
        private readonly List<byte[]> objects = new List<byte[]>();

        private static void Number(Stream stream, long value, int width)
        {
            for (int i = width - 1; i >= 0; i--) stream.WriteByte((byte)(value >> (8 * i)));
        }

        private static void Header(Stream stream, int kind, int length)
        {
            stream.WriteByte((byte)(kind | Math.Min(length, 15)));
            if (length < 15) return;
            stream.WriteByte(0x12);
            Number(stream, length, 4);
        }

        private int Add(object value)
        {
            var item = new MemoryStream();
            if (value is string text)
            {
                bool ascii = text.All(c => c < 128);
                Header(item, ascii ? 0x50 : 0x60, text.Length);
                var bytes = (ascii ? Encoding.ASCII : Encoding.BigEndianUnicode).GetBytes(text);
                item.Write(bytes, 0, bytes.Length);
            }
            else if (value is bool flag) item.WriteByte(flag ? (byte)9 : (byte)8);
            else if (value is long number) { item.WriteByte(0x13); Number(item, number, 8); }
            else if (value is byte[] data)
            {
                Header(item, 0x40, data.Length);
                item.Write(data, 0, data.Length);
            }
            else if (value is Dictionary<string, object> map)
            {
                Header(item, 0xd0, map.Count);
                foreach (var pair in map) Number(item, Add(pair.Key), 2);
                foreach (var pair in map) Number(item, Add(pair.Value), 2);
            }
            else if (value is object[] list)
            {
                Header(item, 0xa0, list.Length);
                foreach (var child in list) Number(item, Add(child), 2);
            }
            else throw new InvalidDataException();
            objects.Add(item.ToArray());
            return objects.Count - 1;
        }

        internal static byte[] Encode(Dictionary<string, object> values)
        {
            var writer = new AirDropPlist();
            int root = writer.Add(values);
            var result = new MemoryStream();
            result.Write(Encoding.ASCII.GetBytes("bplist00"), 0, 8);
            var offsets = new MemoryStream();
            foreach (var data in writer.objects)
            {
                Number(offsets, result.Position, 4);
                result.Write(data, 0, data.Length);
            }
            long table = result.Position;
            offsets.WriteTo(result);
            Number(result, 0x0402, 8); // four-byte offsets, two-byte object references
            Number(result, writer.objects.Count, 8);
            Number(result, root, 8);
            Number(result, table, 8);
            return result.ToArray();
        }

        // Only inspect top-level string properties. Do not recursively materialize
        // an untrusted object graph, media capabilities or contact records.
        internal static string ReceiverName(byte[] data)
        {
            void Require(bool ok) { if (!ok) throw new InvalidDataException("AirDrop 设备信息无效。"); }
            int Read(int offset, int size)
            {
                Require(offset >= 0 && offset <= data.Length - size);
                int n = 0;
                for (int i = 0; i < size; i++) n = checked(n * 256 + data[offset + i]);
                return n;
            }
            int end = data.Length - 32;
            Require(end > 8 && Encoding.ASCII.GetString(data, 0, 8) == "bplist00");
            int width = data[end + 6], reference = data[end + 7];
            int count = Read(end + 8, 8), root = Read(end + 16, 8), table = Read(end + 24, 8);
            Require(width >= 1 && width <= 8 && reference >= 1 && reference <= 8 && count > 0 && count <= 8192 &&
                table > 8 && table == end - count * width);
            int Position(int id)
            {
                Require(id < count);
                int at = Read(table + id * width, width);
                Require(at >= 8 && at < table);
                return at;
            }
            int Length(ref int at)
            {
                int n = data[at++] & 15;
                if (n < 15) return n;
                Require(at < table && data[at] >= 0x10 && data[at] <= 0x13);
                int size = 1 << (data[at++] & 15);
                Require(at <= table - size);
                n = Read(at, size);
                at += size;
                return n;
            }
            string Text(int id)
            {
                int at = Position(id), type = data[at] >> 4;
                Require(type == 5 || type == 6 || type == 7);
                int n = Length(ref at);
                Require(n <= 1024);
                if (type == 6) n *= 2;
                Require(at <= table - n);
                return (type == 6 ? Encoding.BigEndianUnicode : Encoding.UTF8).GetString(data, at, n);
            }
            int pos = Position(root);
            Require((data[pos] >> 4) == 13);
            int pairs = Length(ref pos);
            Require(pairs <= 128 && pos <= table - 2 * pairs * reference);
            for (int i = 0; i < pairs; i++)
                if (Text(Read(pos + i * reference, reference)) == "ReceiverComputerName")
                    return Helpers.TransferName.Clean(Text(Read(pos + (pairs + i) * reference, reference)));
            return "";
        }
    }
}
