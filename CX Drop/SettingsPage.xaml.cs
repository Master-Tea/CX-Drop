using Windows.UI.Xaml.Controls;
using Windows.Storage;
using Windows.UI.Xaml;

namespace CX_Drop
{
    public sealed partial class SettingsPage : Page
    {
        // default values
        private const string DefaultPort = "8080";
        private const string DefaultSizeLimitMB = "100";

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
        }
        private void Save_Click(object sender, RoutedEventArgs e)
        {
            var local = ApplicationData.Current.LocalSettings;
            local.Values["Port"] = PortBox.Text;
            local.Values["SizeLimitMB"] = SizeLimitBox.Text;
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

            // persist defaults
            var local = ApplicationData.Current.LocalSettings;
            local.Values["Port"] = DefaultPort;
            local.Values["SizeLimitMB"] = DefaultSizeLimitMB;
        }
    }
}