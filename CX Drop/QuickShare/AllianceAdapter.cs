using System;
using System.IO;
using System.Runtime.InteropServices;

namespace CX_Drop.QuickShare
{
    internal static class AllianceAdapter
    {
        // WinRT exposes the group adapter GUID but not its link address. Match
        // only that interface in the IP_ADAPTER_ADDRESSES list (iptypes.h).
        [DllImport("iphlpapi.dll")]
        private static extern uint GetAdaptersAddresses(uint family, uint flags, IntPtr reserved, IntPtr buffer, ref uint size);

        internal static string Mac(Guid group)
        {
            uint size = 0;
            if (GetAdaptersAddresses(2, 15, IntPtr.Zero, IntPtr.Zero, ref size) == 111)
            {
                var buffer = Marshal.AllocCoTaskMem(checked((int)size));
                try
                {
                    if (GetAdaptersAddresses(2, 15, IntPtr.Zero, buffer, ref size) == 0)
                    {
                        for (var row = buffer; row != IntPtr.Zero; row = Marshal.ReadIntPtr(row, 8))
                        {
                            var name = Marshal.PtrToStringAnsi(Marshal.ReadIntPtr(row, 8 + IntPtr.Size));
                            if (!Guid.TryParse(name, out Guid id) || id != group) continue;
                            int physical = 8 + 9 * IntPtr.Size;
                            if (Marshal.ReadInt32(row, physical + 8) != 6) break;
                            var bytes = new byte[6];
                            Marshal.Copy(IntPtr.Add(row, physical), bytes, 0, bytes.Length);
                            return BitConverter.ToString(bytes).Replace('-', ':').ToLowerInvariant();
                        }
                    }
                }
                finally { Marshal.FreeCoTaskMem(buffer); }
            }
            throw new IOException("无法读取 Wi-Fi Direct 接口地址，请重新创建临时网络。");
        }
    }
}
