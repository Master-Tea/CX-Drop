// Adapted for CX Drop on 2026-12-19 from RetiredLake/LiveDrop (ce641ccca3060d188fcf342f5b3ee9b78ed82f21).
// GPL-3.0. See QUICKSHARE.md for source, attribution and changes.
using System;
using System.Net;

namespace CX_Drop.QuickShare
{
    internal static class ProtocolUtilities
    {
        internal const int MaxFrameLength = 5 * 1024 * 1024;

        internal static string Base64Url(byte[] value)
        {
            return Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        }

        internal static bool IsLoopbackAddress(string address)
        {
            if (string.IsNullOrWhiteSpace(address)) return false;
            var value = address.Trim();
            if (string.Equals(value, "localhost", StringComparison.OrdinalIgnoreCase)) return true;
            if (value.Length > 2 && value[0] == '[' && value[value.Length - 1] == ']')
                value = value.Substring(1, value.Length - 2);
            IPAddress parsed;
            if (!IPAddress.TryParse(value, out parsed)) return false;
            if (IPAddress.IsLoopback(parsed)) return true;
            return parsed.IsIPv4MappedToIPv6 && IPAddress.IsLoopback(parsed.MapToIPv4());
        }
    }
}
