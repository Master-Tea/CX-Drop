using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Windows.UI.Core;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Automation;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Navigation;
using CX_Drop.Helpers;
using CX_Drop.Models;
using CX_Drop.Pages;

namespace CX_Drop
{
    public sealed partial class AppShell : Page
    {
        internal static AppShell Current => (Window.Current.Content as Frame)?.Content as AppShell;
        internal Nearby.PendingFileQueue PendingFiles { get; } = new Nearby.PendingFileQueue();
        private MainPage http;
        private bool changing;

        public AppShell()
        {
            InitializeComponent();
            ContentFrame.Navigated += (s, e) =>
            {
                if (e.Content is MainPage home) http = home;
                if (e.SourcePageType != typeof(SettingsPage))
                {
                    ContentFrame.BackStack.Clear();
                    ContentFrame.ForwardStack.Clear();
                }
                var selected = e.Content is QuickPage ? QuickItem : e.Content is SettingsPage ? SettingsItem : HttpItem;
                foreach (var button in new[] { HttpItem, QuickItem, SettingsItem })
                    button.Style = (Style)Resources[button == selected ? "SelectedRailItem" : "RailItem"];
                UpdateHeader();
            };
            Loaded += (s, e) => SystemNavigationManager.GetForCurrentView().BackRequested += BackRequested;
            Unloaded += (s, e) => SystemNavigationManager.GetForCurrentView().BackRequested -= BackRequested;
        }

        protected override void OnNavigatedTo(NavigationEventArgs e)
        {
            base.OnNavigatedTo(e);
            if (ContentFrame.Content == null) ContentFrame.Navigate(typeof(MainPage));
        }

        internal void UpdateHeader()
        {
            var quick = ContentFrame.Content as QuickPage;
            bool settings = ContentFrame.Content is SettingsPage;
            PageTitle.Text = settings ? "设置" : quick == null ? "HTTP 网页传输" : "快速分享";
            ActionText.Text = quick?.ModeName ?? "";
            ActionIcon.Glyph = settings ? "\uE72B" : quick == null ? "\uE72C" : "\uE70D";
            ActionIcon.Margin = new Thickness(quick == null ? 0 : 8, 0, 0, 0);
            HeaderAction.IsEnabled = quick == null || quick.CanConfigure;
            var hint = settings ? "返回" : quick == null ? "刷新文件列表" : "选择 Android 设备或其他设备";
            ToolTipService.SetToolTip(HeaderAction, hint);
            AutomationProperties.SetName(HeaderAction, hint);
        }

        internal void RevealIncomingShare()
        {
            if (ContentFrame.Content is QuickPage quick && quick.Transferring)
                Navigation.IsPaneOpen = false;
        }

        private void Toggle_Click(object sender, RoutedEventArgs e) => Navigation.IsPaneOpen = !Navigation.IsPaneOpen;

        private async void Header_Click(object sender, RoutedEventArgs e)
        {
            if (ContentFrame.Content is QuickPage quick) quick.ShowSettings(HeaderAction);
            else if (ContentFrame.Content is SettingsPage && ContentFrame.CanGoBack) ContentFrame.GoBack();
            else await RefreshHttpAsync();
        }

        private void BackRequested(object sender, BackRequestedEventArgs e)
        {
            if (e.Handled) return;
            if (Navigation.IsPaneOpen) { e.Handled = true; Navigation.IsPaneOpen = false; }
            else if (changing) e.Handled = true;
            else if (ContentFrame.Content is QuickPage) { e.Handled = true; ShowHttp(); }
            else if (ContentFrame.CanGoBack) { e.Handled = true; ContentFrame.GoBack(); }
        }

        private void Http_Click(object sender, RoutedEventArgs e) => ShowHttp();
        private async void Quick_Click(object sender, RoutedEventArgs e) => await SwitchAsync(typeof(QuickPage));
        private async void Settings_Click(object sender, RoutedEventArgs e) => await SwitchAsync(typeof(SettingsPage));
        internal async void ShowHttp() => await SwitchAsync(typeof(MainPage));
        internal async Task ServeSharedFilesAsync()
        {
            await SwitchAsync(typeof(MainPage));
            if (!(ContentFrame.Content is MainPage page)) return;
            await page.RefreshFileListAsync();
            if (ContentFrame.Content == page && !page.ServerRunning && !page.ServerBusy) await page.StartServerAsync();
        }
        internal Task SendSelectionAsync(IReadOnlyList<FileItem> items) => SwitchAsync(typeof(QuickPage), items);
        internal bool ServerRunning => http?.ServerRunning == true;
        internal void ApplyTile(bool enabled)
        {
            if (enabled) http?.ScheduleTileUpdate();
            else http?.ClearTileContent();
        }
        internal Task RefreshHttpAsync() => ContentFrame.Content is MainPage page ? page.RefreshFileListAsync() : Task.CompletedTask;

        private async Task SwitchAsync(Type target, IReadOnlyList<FileItem> items = null)
        {
            Navigation.IsPaneOpen = false;
            if (changing || ContentFrame.CurrentSourcePageType == target) return;
            changing = true;
            try
            {
                if (ContentFrame.Content is MainPage && http.ServerBusy) return;
                if (ServerRunning || (ContentFrame.Content as QuickPage)?.Transferring == true)
                {
                    var prompt = new LegacyDialog
                    {
                        Title = ServerRunning ? "停止 HTTP 网页传输？" : "取消当前传输？",
                        Content = ServerRunning ? "切换页面会关闭网页服务器，浏览器中的传输将中断。" : "离开快速分享将断开连接，未传完的文件需要重新发送。",
                        PrimaryButtonText = "停止并切换", CloseButtonText = "留在此页"
                    };
                    if (await prompt.ShowAsync() != LegacyDialogResult.Primary) return;
                    if (ServerRunning) await http.StopServerAsync();
                    if (ServerRunning) return;
                }
                ContentFrame.Navigate(target, items);
            }
            finally { changing = false; }
        }
    }
}
