// NearSharePlatform uses a WinRT ValueSet encoded with Bond Compact Binary v1.
// Only the types used by the v1 file sender are supported. See QUICKSHARE.md.
using System;
using System.Collections.Generic;
using System.Text;

namespace CX_Drop.QuickShare
{
    internal sealed class NearShareValues : Dictionary<string, object>
    {
        internal const uint Start = 1, Complete = 2, Fetch = 3, Data = 4, Cancel = 5, Handshake = 6;
        internal T Get<T>(string key)
        {
            CdpReader.Require(TryGetValue(key, out var item) && item is T);
            return (T)item;
        }

        private static void Var(CdpWriter w, ulong value)
        {
            while (value >= 128) { w.Byte((byte)(value | 128)); value >>= 7; }
            w.Byte((byte)value);
        }

        private static ulong Var(CdpReader r)
        {
            ulong value = 0;
            for (int shift = 0; ; shift += 7)
            {
                byte b = r.Byte();
                CdpReader.Require(shift < 63 || b < 2);
                value |= (ulong)(b & 127) << shift;
                if (b < 128) return value;
            }
        }

        private static void List(CdpWriter w, byte id, byte type, int count)
        {
            w.Byte(0xcb).Byte(id).Byte(type);
            Var(w, (uint)count);
        }

        internal byte[] Encode(uint messageId)
        {
            var w = new CdpWriter().U32(1).U32(0).U32(messageId).Byte(0x2d).Byte(18).Byte(10);
            Var(w, (uint)Count);
            foreach (var item in this)
            {
                Var(w, (uint)item.Key.Length);
                w.Raw(Encoding.Unicode.GetBytes(item.Key)).Byte(16); // property type (zig-zag int32)
                switch (item.Value)
                {
                    case uint number:
                        w.Byte(10).Byte(0xc5).Byte(104); Var(w, number); break;
                    case ulong size:
                        w.Byte(14).Byte(0xc6).Byte(106); Var(w, size); break;
                    case Guid guid:
                        List(w.Byte(30), 114, 10, 1);
                        var id = guid.ToByteArray();
                        Var(w.Byte(5), BitConverter.ToUInt32(id, 0));
                        Var(w.Byte(0x24), BitConverter.ToUInt16(id, 4));
                        Var(w.Byte(0x44), BitConverter.ToUInt16(id, 6));
                        Var(w.Byte(0x66), BitConverter.ToUInt64(id, 8));
                        w.Byte(0);
                        break;
                    case uint[] ids:
                        List(w.Byte(48), 204, 5, ids.Length);
                        foreach (uint n in ids) Var(w, n);
                        break;
                    case ulong[] sizes:
                        List(w.Byte(52), 206, 6, sizes.Length);
                        foreach (ulong n in sizes) Var(w, n);
                        break;
                    case string[] names:
                        List(w.Byte(80), 219, 9, names.Length);
                        foreach (string name in names)
                        {
                            var text = Encoding.UTF8.GetBytes(name);
                            Var(w, (uint)text.Length);
                            w.Raw(text);
                        }
                        break;
                    case byte[] blob:
                        List(w.Byte(40), 200, 3, blob.Length);
                        w.Raw(blob);
                        break;
                    default: throw new InvalidOperationException();
                }
                w.Byte(0);
            }
            return w.Byte(0).ToArray();
        }

        // The receiver sends scalar requests. Zero-valued optional fields can
        // be omitted (notably the first content ID and the first blob offset).
        internal static NearShareValues Read(CdpReader r, out uint messageId)
        {
            CdpReader.Require(r.U32() == 1 && r.U32() == 0);
            messageId = r.U32();
            CdpReader.Require(r.Byte() == 0x2d && r.Byte() == 18 && r.Byte() == 10);
            var result = new NearShareValues();
            ulong count = Var(r);
            CdpReader.Require(count <= 32);
            for (ulong i = 0; i < count; i++)
            {
                ulong length = Var(r);
                CdpReader.Require(length > 0 && length <= 128);
                var key = Encoding.Unicode.GetString(r.Raw((int)length * 2), 0, (int)length * 2);
                CdpReader.Require(!result.ContainsKey(key) && r.Byte() == 16);
                ulong type = Var(r);
                byte field = r.Byte();
                if (type == 10 || type == 14)
                {
                    ulong value = 0;
                    if (field != 0)
                    {
                        CdpReader.Require(type == 10 ? field == 0xc5 && r.Byte() == 104 : field == 0xc6 && r.Byte() == 106);
                        value = Var(r);
                        CdpReader.Require(r.Byte() == 0);
                    }
                    if (type == 10) result.Add(key, checked((uint)value)); else result.Add(key, value);
                }
                else if (type == 24 || type == 78)
                {
                    if (field == 0) continue;
                    CdpReader.Require(type == 24 ? field == 0xd2 && r.Byte() == 111 : field == 0xc9 && r.Byte() == 119);
                    ulong chars = Var(r);
                    CdpReader.Require(chars <= 1024);
                    r.Raw((int)chars * (type == 24 ? 2 : 1));
                    CdpReader.Require(r.Byte() == 0);
                }
                else throw new System.IO.InvalidDataException("不支持的就近共享参数类型。");
            }
            CdpReader.Require(r.Byte() == 0 && r.Left == 0);
            return result;
        }
    }
}
