using System.Collections.Generic;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Navigation;
using CX_Drop.Models;

namespace CX_Drop.Pages
{
    public sealed partial class QuickPage : Page
    {
        internal bool Transferring => Transfer.Transferring;
        internal void ShowSettings(FrameworkElement anchor) => Transfer.ShowSettings(anchor);
        internal string ModeName => Transfer.ModeName;
        internal bool CanConfigure => Transfer.CanConfigure;

        public QuickPage()
        {
            InitializeComponent();
            Transfer.BrowserRunning = () => AppShell.Current?.ServerRunning == true;
            Transfer.HeaderChanged += () => AppShell.Current?.UpdateHeader();
            Transfer.ViewFilesRequested += () => AppShell.Current?.ShowHttp();
        }

        protected override async void OnNavigatedTo(NavigationEventArgs e)
        {
            base.OnNavigatedTo(e);
            // Going back from Settings replays the original navigation parameter.
            // Import it only once, so removed or cleared files stay removed.
            var incoming = e.NavigationMode == NavigationMode.New ? e.Parameter as IReadOnlyList<FileItem> : null;
            try { await Transfer.OpenAsync(incoming ?? new FileItem[0], pending: AppShell.Current?.PendingFiles); }
            catch (System.Exception ex)
            {
                if (Frame?.Content != this) return;
                Transfer.Close();
                await new Helpers.LegacyDialog { Title = "无法打开快速分享", Content = $"请检查所选文件是否仍可用。（{ex.HResult:X8}）" }.ShowAsync();
                if (Frame?.Content == this) AppShell.Current?.ShowHttp();
            }
        }

        protected override void OnNavigatedFrom(NavigationEventArgs e)
        {
            Transfer.Close();
            base.OnNavigatedFrom(e);
        }
    }
}
