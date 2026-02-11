using Windows.UI.Xaml.Controls;
using Windows.Storage;
using Windows.UI.Xaml;
using Windows.UI.StartScreen;
using Windows.Foundation;
using System;

namespace CX_Drop
{
    public sealed partial class SettingsPage : Page
    {
        // default values
        private const string DefaultPort = "8080";
        private const string DefaultSizeLimitMB = "100";
        private const int DefaultTileSpeed = 2; // 0=slow,1=medium,2=fast (default fast)

        public SettingsPage()
        {
            this.InitializeComponent();
            LoadSettings();
        }
#pragma warning disable CS1998 // 异步方法缺少 "await" 运算符，将以同步方式运行
        private async void LoadSettings()
#pragma warning restore CS1998 // 异步方法缺少 "await" 运算符，将以同步方式运行
        {
            var local = ApplicationData.Current.LocalSettings;
            PortBox.Text = (local.Values["Port"] ?? DefaultPort).ToString();
            SizeLimitBox.Text = (local.Values["SizeLimitMB"] ?? DefaultSizeLimitMB).ToString();
            int speed = DefaultTileSpeed;
            try { if (local.Values.ContainsKey("TileSpeed")) speed = int.Parse(local.Values["TileSpeed"].ToString()); } catch { }
            if (speed < 0 || speed > 2) speed = DefaultTileSpeed;
            TileSpeedSlider.Value = speed;
        }
        private void Save_Click(object sender, RoutedEventArgs e)
        {
            var local = ApplicationData.Current.LocalSettings;
            local.Values["Port"] = PortBox.Text;
            local.Values["SizeLimitMB"] = SizeLimitBox.Text;
            int speed = (int)TileSpeedSlider.Value; // 0/1/2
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

            // apply immediately if MainPage is active
            try
            {
                if (Window.Current.Content is Frame frame && frame.Content is MainPage main)
                {
                    var _ = main.UpdateSecondaryTileAsync();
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

        private void RestoreDefaults_Click(object sender, RoutedEventArgs e)
        {
            // set UI to defaults
            PortBox.Text = DefaultPort;
            SizeLimitBox.Text = DefaultSizeLimitMB;
            TileSpeedSlider.Value = DefaultTileSpeed;

            // persist defaults
            var local = ApplicationData.Current.LocalSettings;
            local.Values["Port"] = DefaultPort;
            local.Values["SizeLimitMB"] = DefaultSizeLimitMB;
            local.Values["TileSpeed"] = DefaultTileSpeed.ToString();
            local.Values["TileFreqPct"] = "120"; // fast

            // apply immediately if MainPage is active
            try
            {
                if (Window.Current.Content is Frame frame && frame.Content is MainPage main)
                {
                    var _ = main.UpdateSecondaryTileAsync();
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
                var dialog = new ContentDialog { Title = "提示", Content = "已存在固定磁贴。", CloseButtonText = "确定" };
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
            var resultDialog = new ContentDialog { Title = "操作结果", Content = isPinned ? "已固定到开始屏幕。" : "未能固定磁贴。", CloseButtonText = "确定" };
            await resultDialog.ShowAsync();
        }
    }
}