using Windows.UI.Xaml.Controls;
using Windows.Storage;
using Windows.UI.Xaml;
using Windows.UI.StartScreen;
using Windows.Foundation;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Windows.Networking;
using Windows.Networking.Connectivity;
using Windows.UI.Core;
using Windows.UI.Xaml.Navigation;

namespace CX_Drop
{
    public sealed partial class SettingsPage : Page
    {
        // default values
        private const string DefaultPort = "8080";
        private const string DefaultIPMode = "IPv4";
        private const string DefaultAdapterType = "Auto";
        private const string DefaultSizeLimitMB = "100";
        private const int DefaultTileSpeed = 2; // 0=slow,1=medium,2=fast (default fast)

        // defaults for scheduling
        private static readonly TimeSpan DefaultStartTime = TimeSpan.FromHours(8); // 08:00
        private static readonly TimeSpan DefaultEndTime = TimeSpan.FromHours(22); // 22:00
        private const bool DefaultAutoSchedule = false;
        private const bool DefaultAutoStop = false;
        private const int DefaultAutoStopValue = 2;
        private const string DefaultAutoStopUnit = "Сʱ"; // either "����" or "Сʱ"

        public SettingsPage()
        {
            this.InitializeComponent();
            LoadSettings();
        }

        protected override void OnNavigatedTo(NavigationEventArgs e)
        {
            SystemNavigationManager.GetForCurrentView().BackRequested += OnBackRequested;
            base.OnNavigatedTo(e);
        }

        protected override void OnNavigatedFrom(NavigationEventArgs e)
        {
            SystemNavigationManager.GetForCurrentView().BackRequested -= OnBackRequested;
            base.OnNavigatedFrom(e);
        }

        private void OnBackRequested(object sender, BackRequestedEventArgs e)
        {
            e.Handled = true;
            Back_Click(null, null);
        }
#pragma warning disable CS1998 // async method lacks await
        private async void LoadSettings()
#pragma warning restore CS1998
        {
            var local = ApplicationData.Current.LocalSettings;
            // controls may not be strongly-typed here at compile time in generated partial class for some targets;
            // use FindName to access them dynamically to avoid compiler errors when generated fields aren't present.
            var portBox = this.FindName("PortBox") as TextBox;
            var sizeBox = this.FindName("SizeLimitBox") as TextBox;
            var tileSlider = this.FindName("TileSpeedSlider") as Slider;

            if (portBox != null) portBox.Text = (local.Values["Port"] ?? DefaultPort).ToString();
            if (sizeBox != null) sizeBox.Text = (local.Values["SizeLimitMB"] ?? DefaultSizeLimitMB).ToString();

            var ipModeCombo = this.FindName("IPModeCombo") as ComboBox;
            if (ipModeCombo != null)
            {
                var mode = (local.Values["IPMode"] ?? DefaultIPMode).ToString();
                ipModeCombo.SelectedIndex = (mode == "IPv6") ? 1 : 0;
            }

            // Populate adapter type combo with detected adapters
            try
            {
                var adapterCombo = this.FindName("AdapterTypeCombo") as ComboBox;
                if (adapterCombo != null)
                {
                    string savedKey = (local.Values["AdapterType"] ?? DefaultAdapterType).ToString();

                    // Build list of detected adapter types
                    var items = new List<ComboBoxItem>();
                    items.Add(new ComboBoxItem { Content = "自动", Tag = "Auto" });

                    bool displayIPv6 = (local.Values["IPMode"] ?? DefaultIPMode).ToString() == "IPv6";
                    var hostnames = await Task.Run(() => NetworkInformation.GetHostNames());
                    var seenTypes = new HashSet<uint>();

                    // Scan both IPv4 and IPv6 hostnames so all adapters appear regardless of current IP mode
                    foreach (var h in hostnames)
                    {
                        if (h.Type != HostNameType.Ipv4 && h.Type != HostNameType.Ipv6) continue;
                        var na = h.IPInformation?.NetworkAdapter;
                        if (na == null) continue;
                        uint iana = na.IanaInterfaceType;
                        if (seenTypes.Contains(iana)) continue;
                        seenTypes.Add(iana);

                        string typeName;
                        string key;
                        if (iana == 71) { typeName = "Wi-Fi"; key = "WiFi"; }
                        else if (iana == 243 || iana == 244) { typeName = "移动热点"; key = "MobileHotspot"; }
                        else if (iana == 6) { typeName = "以太网"; key = "Ethernet"; }
                        else continue;

                        // Use the first non-loopback IP of the current IP mode for display
                        var displayIp = hostnames.FirstOrDefault(x =>
                            x.Type == (displayIPv6 ? HostNameType.Ipv6 : HostNameType.Ipv4) &&
                            x.IPInformation?.NetworkAdapter?.IanaInterfaceType == iana &&
                            x.CanonicalName != (displayIPv6 ? "::1" : "127.0.0.1"))?.CanonicalName ?? string.Empty;

                        var item = new ComboBoxItem
                        {
                            Content = string.IsNullOrEmpty(displayIp) ? typeName : $"{typeName} - {displayIp}",
                            Tag = key
                        };
                        items.Add(item);
                    }

                    adapterCombo.Items.Clear();
                    foreach (var item in items) adapterCombo.Items.Add(item);

                    // Restore saved selection
                    for (int i = 0; i < adapterCombo.Items.Count; i++)
                    {
                        if ((adapterCombo.Items[i] as ComboBoxItem)?.Tag?.ToString() == savedKey)
                        { adapterCombo.SelectedIndex = i; break; }
                    }
                    if (adapterCombo.SelectedIndex < 0) adapterCombo.SelectedIndex = 0;
                }
            }
            catch { }

            int speed = DefaultTileSpeed;
            try { if (local.Values.ContainsKey("TileSpeed")) speed = int.Parse(local.Values["TileSpeed"].ToString()); } catch { }
            if (speed < 0 || speed > 2) speed = DefaultTileSpeed;
            if (tileSlider != null) tileSlider.Value = speed;

            // load scheduling settings
            try
            {
                bool autoSched = DefaultAutoSchedule;
                if (local.Values.ContainsKey("AutoSchedule")) bool.TryParse(local.Values["AutoSchedule"]?.ToString(), out autoSched);
                var autoSchedToggle = this.FindName("AutoScheduleToggle") as ToggleSwitch;
                if (autoSchedToggle != null) autoSchedToggle.IsOn = autoSched;

                TimeSpan st = DefaultStartTime;
                TimeSpan et = DefaultEndTime;
                if (local.Values.ContainsKey("AutoScheduleStart")) TimeSpan.TryParse(local.Values["AutoScheduleStart"].ToString(), out st);
                if (local.Values.ContainsKey("AutoScheduleEnd")) TimeSpan.TryParse(local.Values["AutoScheduleEnd"].ToString(), out et);
                var startPicker = this.FindName("StartTimePicker") as TimePicker;
                var endPicker = this.FindName("EndTimePicker") as TimePicker;
                if (startPicker != null) startPicker.Time = new TimeSpan(st.Hours, st.Minutes, 0);
                if (endPicker != null) endPicker.Time = new TimeSpan(et.Hours, et.Minutes, 0);

                bool autoStop = DefaultAutoStop;
                if (local.Values.ContainsKey("AutoStopEnabled")) bool.TryParse(local.Values["AutoStopEnabled"]?.ToString(), out autoStop);
                var autoStopToggle = this.FindName("AutoStopToggle") as ToggleSwitch;
                if (autoStopToggle != null) autoStopToggle.IsOn = autoStop;

                int autoStopVal = DefaultAutoStopValue;
                if (local.Values.ContainsKey("AutoStopValue")) int.TryParse(local.Values["AutoStopValue"]?.ToString(), out autoStopVal);
                var autoStopBox = this.FindName("AutoStopValueBox") as TextBox;
                if (autoStopBox != null) autoStopBox.Text = autoStopVal.ToString();

                string unit = DefaultAutoStopUnit;
                if (local.Values.ContainsKey("AutoStopUnit")) unit = local.Values["AutoStopUnit"]?.ToString() ?? unit;
                var unitCombo = this.FindName("AutoStopUnitCombo") as ComboBox;
                if (unitCombo != null) unitCombo.SelectedIndex = (unit == "Сʱ") ? 1 : 0;
            }
            catch { }
        }
        private void Save_Click(object sender, RoutedEventArgs e)
        {
            var local = ApplicationData.Current.LocalSettings;
            var portBox = this.FindName("PortBox") as TextBox;
            var sizeBox = this.FindName("SizeLimitBox") as TextBox;
            var tileSlider = this.FindName("TileSpeedSlider") as Slider;

            if (portBox != null) local.Values["Port"] = portBox.Text;
            if (sizeBox != null) local.Values["SizeLimitMB"] = sizeBox.Text;

            var ipModeCombo = this.FindName("IPModeCombo") as ComboBox;
            if (ipModeCombo != null)
            {
                var item = ipModeCombo.SelectedItem as ComboBoxItem;
                local.Values["IPMode"] = item?.Content?.ToString() ?? DefaultIPMode;
            }

            var adapterCombo = this.FindName("AdapterTypeCombo") as ComboBox;
            if (adapterCombo != null)
            {
                var item = adapterCombo.SelectedItem as ComboBoxItem;
                local.Values["AdapterType"] = item?.Tag?.ToString() ?? DefaultAdapterType;
            }

            int speed = tileSlider != null ? (int)tileSlider.Value : DefaultTileSpeed; // 0/1/2
            local.Values["TileSpeed"] = speed.ToString();
            // map speed to pct used by MainPage: slow=30, medium=60, fast=120
            int pct = 60;
            switch (speed)
            {
                case 0: pct = 30; break; // slow
                case 1: pct = 60; break; // medium
                case 2: pct = 120; break; // fast
            }
            local.Values["TileFreqPct"] = pct.ToString();

            // save scheduling settings
            try
            {
                var autoSchedToggle = this.FindName("AutoScheduleToggle") as ToggleSwitch;
                var startPicker = this.FindName("StartTimePicker") as TimePicker;
                var endPicker = this.FindName("EndTimePicker") as TimePicker;
                var autoStopToggle = this.FindName("AutoStopToggle") as ToggleSwitch;
                var autoStopBox = this.FindName("AutoStopValueBox") as TextBox;
                var unitCombo = this.FindName("AutoStopUnitCombo") as ComboBox;

                if (autoSchedToggle != null) local.Values["AutoSchedule"] = autoSchedToggle.IsOn.ToString();
                if (startPicker != null) local.Values["AutoScheduleStart"] = startPicker.Time.ToString();
                if (endPicker != null) local.Values["AutoScheduleEnd"] = endPicker.Time.ToString();
                if (autoStopToggle != null) local.Values["AutoStopEnabled"] = autoStopToggle.IsOn.ToString();
                int val = 0; if (autoStopBox != null) int.TryParse(autoStopBox.Text, out val);
                local.Values["AutoStopValue"] = val.ToString();
                var unit = "����";
                if (unitCombo != null) unit = (unitCombo.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? unit;
                local.Values["AutoStopUnit"] = unit;
            }
            catch { }

            // apply immediately if MainPage is active via reflection to avoid direct compile-time dependency
            try
            {
                if (Window.Current.Content is Frame frame && frame.Content != null)
                {
                    var target = frame.Content;
                    var method = target.GetType().GetMethod("ApplyScheduleSettingsFromStorage", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                    if (method != null)
                    {
                        var taskObj = method.Invoke(target, null) as Task;
                        // fire-and-forget
                    }
                }
            }
            catch { }
        }

        private void Back_Click(object sender, RoutedEventArgs e)
        {
            if (this.Frame != null && this.Frame.CanGoBack)
            {
                this.Frame.GoBack();
            }
            else
            {
                this.Frame.Navigate(typeof(MainPage));
            }
        }

        private async void RestoreDefaults_Click(object sender, RoutedEventArgs e)
        {
            var confirmDialog = new ContentDialog
            {
                Title = "确认恢复默认值",
                Content = "确定要恢复所有设置为默认值吗？此操作将覆盖当前设置。",
                PrimaryButtonText = "确定",
                CloseButtonText = "取消"
            };
            var result = await confirmDialog.ShowAsync();
            if (result != ContentDialogResult.Primary)
                return;

            // set UI to defaults
            var portBox = this.FindName("PortBox") as TextBox;
            var sizeBox = this.FindName("SizeLimitBox") as TextBox;
            var tileSlider = this.FindName("TileSpeedSlider") as Slider;
            var autoSchedToggle = this.FindName("AutoScheduleToggle") as ToggleSwitch;
            var startPicker = this.FindName("StartTimePicker") as TimePicker;
            var endPicker = this.FindName("EndTimePicker") as TimePicker;
            var autoStopToggle = this.FindName("AutoStopToggle") as ToggleSwitch;
            var autoStopBox = this.FindName("AutoStopValueBox") as TextBox;
            var unitCombo = this.FindName("AutoStopUnitCombo") as ComboBox;

            if (portBox != null) portBox.Text = DefaultPort;
            if (sizeBox != null) sizeBox.Text = DefaultSizeLimitMB;
            var ipModeCombo = this.FindName("IPModeCombo") as ComboBox;
            if (ipModeCombo != null) ipModeCombo.SelectedIndex = 0;
            var adapterCombo = this.FindName("AdapterTypeCombo") as ComboBox;
            if (adapterCombo != null && adapterCombo.Items.Count > 0) adapterCombo.SelectedIndex = 0;
            if (tileSlider != null) tileSlider.Value = DefaultTileSpeed;

            if (autoSchedToggle != null) autoSchedToggle.IsOn = DefaultAutoSchedule;
            if (startPicker != null) startPicker.Time = new TimeSpan(DefaultStartTime.Hours, DefaultStartTime.Minutes, 0);
            if (endPicker != null) endPicker.Time = new TimeSpan(DefaultEndTime.Hours, DefaultEndTime.Minutes, 0);
            if (autoStopToggle != null) autoStopToggle.IsOn = DefaultAutoStop;
            if (autoStopBox != null) autoStopBox.Text = DefaultAutoStopValue.ToString();
            if (unitCombo != null) unitCombo.SelectedIndex = (DefaultAutoStopUnit == "Сʱ") ? 1 : 0;

            // persist defaults
            var local = ApplicationData.Current.LocalSettings;
            local.Values["Port"] = DefaultPort;
            local.Values["SizeLimitMB"] = DefaultSizeLimitMB;
            local.Values["IPMode"] = DefaultIPMode;
            local.Values["AdapterType"] = DefaultAdapterType;
            local.Values["TileSpeed"] = DefaultTileSpeed.ToString();
            local.Values["TileFreqPct"] = "120"; // fast

            local.Values["AutoSchedule"] = DefaultAutoSchedule.ToString();
            local.Values["AutoScheduleStart"] = DefaultStartTime.ToString();
            local.Values["AutoScheduleEnd"] = DefaultEndTime.ToString();
            local.Values["AutoStopEnabled"] = DefaultAutoStop.ToString();
            local.Values["AutoStopValue"] = DefaultAutoStopValue.ToString();
            local.Values["AutoStopUnit"] = DefaultAutoStopUnit;

            // apply immediately if MainPage is active via reflection
            try
            {
                if (Window.Current.Content is Frame frame && frame.Content != null)
                {
                    var target = frame.Content;
                    var method = target.GetType().GetMethod("ApplyScheduleSettingsFromStorage", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                    if (method != null)
                    {
                        var taskObj = method.Invoke(target, null) as Task;
                    }
                }
            }
            catch { }
        }

        private async void PinTile_Click(object sender, RoutedEventArgs e)
        {
            // create a simple secondary tile which launches the app with argument to auto-start server
            var tileId = "CXDropSecondaryTile";
            if (SecondaryTile.Exists(tileId))
            {
                var dialog = new ContentDialog { Title = "��ʾ", Content = "�Ѵ��ڴ˶�̬����", CloseButtonText = "ȷ��" };
                await dialog.ShowAsync();
                return;
            }

            // arguments passed to app when tile is invoked; use a custom flag we handle in App.OnLaunched
            var arguments = "action=launchAndStartServer";

            // display name and visual assets
            var displayName = "CX Drop";
            var square150x150Logo = new Uri("ms-appx:///Assets/Square150x150Logo.png");
            var tile = new SecondaryTile(tileId, displayName, arguments, square150x150Logo, TileSize.Square150x150);

            // set additional logos for wide/large
            try { tile.VisualElements.Wide310x150Logo = new Uri("ms-appx:///Assets/Wide310x150Logo.png"); } catch { }
            try { tile.VisualElements.Square310x310Logo = new Uri("ms-appx:///Assets/LargeTile.png"); } catch { }
            try { tile.VisualElements.Square71x71Logo = new Uri("ms-appx:///Assets/SmallTile.png"); } catch { }
            tile.VisualElements.ShowNameOnSquare150x150Logo = true;

            bool isPinned = await tile.RequestCreateAsync();
            var resultDialog = new ContentDialog { Title = "�������", Content = isPinned ? "�ѽ���̬�����̶�����ʼ��Ļ" : "δ�̶ܹ���̬����", CloseButtonText = "ȷ��" };
            await resultDialog.ShowAsync();
        }
    }
}