using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Windows.ApplicationModel;
using Windows.Networking;
using Windows.Networking.Connectivity;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.System.Profile;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Navigation;
using CX_Drop.Helpers;

namespace CX_Drop
{
    public sealed partial class SettingsPage : Page
    {
        private TimeSpan start, end;
        private Dictionary<string, string> addresses;
        private bool active;

        public SettingsPage()
        {
            InitializeComponent();
            LoadSettings(false);
            TileEnabledToggle.Toggled += (s, e) =>
            {
                UpdateFields();
                ApplicationData.Current.LocalSettings.Values["TileEnabled"] = TileEnabledToggle.IsOn.ToString();
                AppShell.Current?.ApplyTile(TileEnabledToggle.IsOn);
            };
            AndroidProtocol.SelectionChanged += (s, e) => UpdateFields();
            AutoScheduleToggle.Toggled += (s, e) => UpdateFields();
            AutoStopToggle.Toggled += (s, e) => UpdateFields();
            IPModeCombo.SelectionChanged += (s, e) => ShowAddress();
            AdapterTypeCombo.SelectionChanged += (s, e) => ShowAddress();
            var id = Package.Current.Id;
            var version = id.Version;
            AppVersionText.Text = $"客户端版本：{version.Major}.{version.Minor}.{version.Build}" + (version.Revision == 0 ? "" : "." + version.Revision);
            var system = AnalyticsInfo.VersionInfo;
            ulong.TryParse(system.DeviceFamilyVersion, out var v);
            SystemInfoText.Text = $"{system.DeviceFamily}  {v >> 48}.{(v >> 32) & 65535}.{(v >> 16) & 65535}.{v & 65535}  ·  {id.Architecture}";
        }

        protected override async void OnNavigatedTo(NavigationEventArgs e)
        {
            base.OnNavigatedTo(e);
            active = true;
            // Do the full adapter enumeration off the UI thread. The controls
            // stay in place: only the selected address label is updated.
            var network = Task.Run<Dictionary<string, string>>(() => ReadAddresses());
            await LoadPathAsync();
            addresses = await network;
            if (active) ShowAddress();
        }

        protected override void OnNavigatedFrom(NavigationEventArgs e)
        {
            active = false;
            base.OnNavigatedFrom(e);
        }

        private static Dictionary<string, string> ReadAddresses()
        {
            var values = new Dictionary<string, string>();
            try
            {
                foreach (var host in NetworkInformation.GetHostNames())
                {
                    if (host.Type != HostNameType.Ipv4 && host.Type != HostNameType.Ipv6) continue;
                    var type = host.IPInformation?.NetworkAdapter?.IanaInterfaceType;
                    string key = type == 71 ? "WiFi" : type == 6 ? "Ethernet" : type == 243 || type == 244 ? "MobileHotspot" : null;
                    if (key == null) continue;
                    key += host.Type == HostNameType.Ipv6 ? "6" : "4";
                    if (!values.ContainsKey(key)) values.Add(key, host.CanonicalName);
                }
            }
            catch { /* The adapter picker also works when offline. */ }
            return values;
        }

        private void ShowAddress()
        {
            string key = (AdapterTypeCombo.SelectedItem as ComboBoxItem)?.Tag as string;
            if (addresses == null || key == null || key == "Auto") { AdapterHint.Visibility = Visibility.Collapsed; return; }
            AdapterHint.Text = addresses.TryGetValue(key + (IPModeCombo.SelectedIndex == 1 ? "6" : "4"), out var ip) ? ip : "当前没有可用地址";
            AdapterHint.Visibility = Visibility.Visible;
        }

        private static TimeSpan Clock(string value, int fallback)
        {
            return TimeSpan.TryParse(value, out var t) && t >= TimeSpan.Zero && t < TimeSpan.FromDays(1)
                ? new TimeSpan(t.Hours, t.Minutes, 0) : TimeSpan.FromHours(fallback);
        }

        private void LoadSettings(bool defaults)
        {
            var store = ApplicationData.Current.LocalSettings.Values;
            string Read(string key, string fallback) => !defaults && store.ContainsKey(key) ? store[key]?.ToString() ?? fallback : fallback;
            bool Enabled(string key, bool fallback = false) => bool.TryParse(Read(key, fallback.ToString()), out var value) && value;
            var android = defaults ? new QuickShare.AndroidOptions(0, 0) : QuickShare.AndroidOptions.Load();
            AndroidProtocol.SelectedIndex = android.Protocol;
            AndroidNetwork.SelectedIndex = android.Network;
            PortBox.Text = Read("Port", "8080");
            SizeLimitBox.Text = Read("SizeLimitMB", "100");
            IPModeCombo.SelectedIndex = Read("IPMode", "IPv4") == "IPv6" ? 1 : 0;
            var keyName = Read("AdapterType", "Auto");
            AdapterTypeCombo.SelectedItem = AdapterTypeCombo.Items.OfType<ComboBoxItem>().FirstOrDefault(c => (string)c.Tag == keyName) ?? AdapterTypeCombo.Items[0];
            TileSpeed.SelectedIndex = int.TryParse(Read("TileSpeed", "2"), out var speed) && speed >= 0 && speed <= 2 ? speed : 2;
            TileEnabledToggle.IsOn = Enabled("TileEnabled", true);
            CloseToBackgroundToggle.IsOn = Enabled("CloseToBackground");
            AutoScheduleToggle.IsOn = Enabled("AutoSchedule");
            AutoStopToggle.IsOn = Enabled("AutoStopEnabled");
            start = Clock(Read("AutoScheduleStart", "08:00"), 8);
            end = Clock(Read("AutoScheduleEnd", "22:00"), 22);
            AutoStopValueBox.Text = Read("AutoStopValue", "2");
            string unit = Read("AutoStopUnit", "小时");
            AutoStopUnitCombo.SelectedIndex = unit == "小时" || unit == "Сʱ" ? 1 : 0;
            UpdateFields();
        }

        private void UpdateFields()
        {
            AndroidNetwork.Visibility = AndroidProtocol.SelectedIndex == 1 ? Visibility.Visible : Visibility.Collapsed;
            TileSpeed.Visibility = TileEnabledToggle.IsOn ? Visibility.Visible : Visibility.Collapsed;
            DurationFields.Visibility = AutoStopToggle.IsOn ? Visibility.Visible : Visibility.Collapsed;
            ScheduleFields.Visibility = AutoScheduleToggle.IsOn ? Visibility.Visible : Visibility.Collapsed;
            StartTime.Content = $"{start.Hours:D2}:{start.Minutes:D2}";
            EndTime.Content = $"{end.Hours:D2}:{end.Minutes:D2}";
        }

        private async void Time_Click(object sender, RoutedEventArgs e)
        {
            bool first = sender == StartTime;
            var picker = new TimePickerFlyout { ClockIdentifier = "24HourClock", Time = first ? start : end };
            var result = await picker.ShowAtAsync((FrameworkElement)sender);
            if (!result.HasValue || !active) return;
            if (first) start = result.Value; else end = result.Value;
            UpdateFields();
        }

        private async Task LoadPathAsync()
        {
            try { TempFolderPathBox.Text = (await FileHelper.GetTempFolderAsync()).Path; }
            catch { TempFolderPathBox.Text = "无法访问当前临时文件夹"; }
        }

        private async void SelectTempFolder_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var picker = new FolderPicker();
                picker.FileTypeFilter.Add("*");
                var folder = await picker.PickSingleFolderAsync();
                if (folder == null || !active) return;
                await FileHelper.SetTempFolderAsync(folder);
                await LoadPathAsync();
            }
            catch (Exception ex) { await FolderError(ex); }
        }

        private async Task FolderError(Exception ex)
        {
            await new LegacyDialog { Title = "无法更改临时文件夹", Content = ex.Message, CloseButtonText = "确定" }.ShowAsync();
        }

        private async void RestoreDefaultTempFolder_Click(object sender, RoutedEventArgs e)
        {
            try { await FileHelper.RestoreDefaultTempFolderAsync(); await LoadPathAsync(); }
            catch (Exception ex) { await FolderError(ex); }
        }

        private void Save_Click(object sender, RoutedEventArgs e)
        {
            if (!int.TryParse(PortBox.Text, out var port) || port < 1 || port > 65535) { Invalid(PortBox, "端口应为 1–65535"); return; }
            if (!int.TryParse(SizeLimitBox.Text, out var mb) || mb < 0) { Invalid(SizeLimitBox, "请输入非负整数"); return; }
            if ((!int.TryParse(AutoStopValueBox.Text, out var duration) || duration <= 0) && AutoStopToggle.IsOn)
            { Invalid(AutoStopValueBox, "请输入正整数时长"); return; }
            var store = ApplicationData.Current.LocalSettings.Values;
            store["AndroidProtocol"] = AndroidProtocol.SelectedIndex;
            store["AndroidNetwork"] = AndroidNetwork.SelectedIndex;
            store["Port"] = port.ToString();
            store["SizeLimitMB"] = mb.ToString();
            store["IPMode"] = IPModeCombo.SelectedIndex == 1 ? "IPv6" : "IPv4";
            store["AdapterType"] = (AdapterTypeCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "Auto";
            store["TileSpeed"] = TileSpeed.SelectedIndex.ToString();
            store["TileFreqPct"] = TileSpeed.SelectedIndex == 0 ? "30" : TileSpeed.SelectedIndex == 1 ? "60" : "120";
            store["TileEnabled"] = TileEnabledToggle.IsOn.ToString();
            store["CloseToBackground"] = CloseToBackgroundToggle.IsOn.ToString();
            store["AutoSchedule"] = AutoScheduleToggle.IsOn.ToString();
            store["AutoScheduleStart"] = start.ToString();
            store["AutoScheduleEnd"] = end.ToString();
            store["AutoStopEnabled"] = AutoStopToggle.IsOn.ToString();
            store["AutoStopValue"] = duration > 0 ? duration.ToString() : "2";
            store["AutoStopUnit"] = AutoStopUnitCombo.SelectedIndex == 1 ? "小时" : "分钟";
            SaveHint.Text = "已保存";
        }

        private void Invalid(TextBox box, string message)
        {
            SaveHint.Text = message;
            box.Focus(FocusState.Programmatic);
            box.SelectAll();
        }

        private void Back_Click(object sender, RoutedEventArgs e)
        {
            if (Frame.CanGoBack) Frame.GoBack();
            else AppShell.Current?.ShowHttp();
        }

        private async void RestoreDefaults_Click(object sender, RoutedEventArgs e)
        {
            var confirm = new LegacyDialog { Title = "恢复默认设置？", Content = "此操作将覆盖当前设置并恢复默认临时文件夹。", PrimaryButtonText = "恢复", CloseButtonText = "取消" };
            if (await confirm.ShowAsync() != LegacyDialogResult.Primary || !active) return;
            try
            {
                await FileHelper.RestoreDefaultTempFolderAsync();
                await LoadPathAsync();
                LoadSettings(true);
                Save_Click(sender, e);
            }
            catch (Exception ex) { await FolderError(ex); }
        }
    }
}
