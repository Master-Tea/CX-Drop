using System;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Windows.Networking;
using Windows.Networking.Connectivity;
using Windows.Security.ExchangeActiveSyncProvisioning;
using Windows.Storage;
using Windows.System;

namespace CX_Drop.Helpers
{
    internal static class TransferName
    {
        internal const string App = "CX Drop";
        internal const int Device = 0, Account = 1, Application = 2, Custom = 3;
        internal const string ModeKey = "TransferNameMode", CustomKey = "TransferCustomName";

        internal static int Mode(object value) => value is int i && i >= Device && i <= Custom ? i : Device;

        // Limits on the wire are in UTF-8 bytes. Never split a surrogate pair
        // or allow controls from a device name to reorder the confirmation UI.
        internal static string Clean(string value, int maxBytes = 144)
        {
            if (string.IsNullOrWhiteSpace(value)) return "";
            var text = new StringBuilder();
            int bytes = 0;
            for (int i = 0; i < value.Length && text.Length < 48; i++)
            {
                char c = value[i];
                if (char.IsControl(c) || (c >= '\u2028' && c <= '\u202e') || (c >= '\u2066' && c <= '\u2069') ||
                    c == '\u200e' || c == '\u200f' || c == '\u061c' || c == '\ufeff' || (text.Length == 0 && char.IsWhiteSpace(c))) continue;
                int chars = char.IsSurrogatePair(value, i) ? 2 : 1;
                if (chars == 1 && char.IsSurrogate(c)) continue;
                bytes += chars == 2 ? 4 : c < 0x80 ? 1 : c < 0x800 ? 2 : 3;
                if (bytes > maxBytes || text.Length + chars > 48) break;
                text.Append(value, i, chars);
                i += chars - 1;
            }
            return text.ToString().TrimEnd();
        }

        internal static string OrApp(string value)
        {
            var name = Clean(value);
            return name.Length == 0 ? App : name;
        }

        private static string DeviceName()
        {
            try
            {
                var name = Clean(new EasClientDeviceInformation().FriendlyName);
                if (name.Length > 0) return name;
            }
            catch (Exception) { /* Some Mobile builds expose only the host name. */ }
            var host = NetworkInformation.GetHostNames().FirstOrDefault(h => h.Type == HostNameType.DomainName);
            return host?.RawName?.Split('.')[0];
        }

        internal static async Task<string> ResolveAsync(int mode, string custom)
        {
            try
            {
                if (mode == Custom) return Clean(custom);
                if (mode == Application) return App;
                if (mode != Account) return Clean(DeviceName());
                // Access account information only on explicit selection. Avoid
                // substituting another user's name or a sign-in email address.
                var users = await User.FindAllAsync(UserType.LocalUser, UserAuthenticationStatus.LocallyAuthenticated);
                if (users.Count != 1) return "";
                foreach (var key in new[] { KnownUserProperties.DisplayName, KnownUserProperties.AccountName })
                {
                    var name = Clean(await users[0].GetPropertyAsync(key) as string);
                    if (name.Length > 0 && !name.Contains("@")) return name;
                }
            }
            catch (Exception) { /* The user may have denied access to account info. */ }
            return "";
        }

        internal static async Task<string> LoadAsync()
        {
            try
            {
                var values = ApplicationData.Current.LocalSettings.Values;
                values.TryGetValue(ModeKey, out var mode);
                values.TryGetValue(CustomKey, out var custom);
                return OrApp(await ResolveAsync(Mode(mode), custom as string));
            }
            catch (Exception) { return App; }
        }
    }
}
