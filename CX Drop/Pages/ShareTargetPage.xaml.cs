using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Windows.ApplicationModel;
using Windows.ApplicationModel.DataTransfer;
using Windows.ApplicationModel.DataTransfer.ShareTarget;
using Windows.Storage;
using Windows.System;
using Windows.UI.Core;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using CX_Drop.Helpers;
using CX_Drop.Nearby;

namespace CX_Drop.Pages
{
    public sealed partial class ShareTargetPage : Page
    {
        private readonly ShareOperation operation;
        private IReadOnlyList<StorageFile> files;
        private CancellationTokenSource importing;
        private bool finished, imported;

        internal ShareTargetPage(ShareOperation operation)
        {
            InitializeComponent();
            this.operation = operation;
            Quick.MenuRequested += ReturnToChoice;
            Quick.SharedFilesSent += () => Finish(true);
            Loaded += (s, e) => SystemNavigationManager.GetForCurrentView().BackRequested += BackRequested;
            Unloaded += (s, e) =>
            {
                SystemNavigationManager.GetForCurrentView().BackRequested -= BackRequested;
                importing?.Cancel();
                Quick.Close();
                finished = true;
                files = null;
            };
        }

        internal async void LoadFiles()
        {
            try
            {
                if (!operation.Data.Contains(StandardDataFormats.StorageItems))
                    throw new InvalidDataException("请选择文件或照片。暂不支持直接分享文字、链接或剪贴板图像。");
                var items = await operation.Data.GetStorageItemsAsync();
                if (finished) return;
                files = ShareFiles.FromStorageItems(items);
                Summary.Text = $"来自其他应用的 {files.Count} 个文件";
                FileNames.Text = string.Join("\n", files.Select(f => f.Name));
                ShowChoices();
            }
            catch (Exception ex)
            {
                if (finished) return;
                SetBusy(false);
                TitleText.Text = "无法接收分享";
                Summary.Text = ex is InvalidDataException ? ex.Message : $"无法读取来源文件。请确认文件可用后再分享。（{ex.HResult:X8}）";
                ExitButton.Content = "关闭";
            }
        }

        private void SetBusy(bool value)
        {
            Busy.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
            Busy.IsIndeterminate = value;
        }

        private void ShowChoices(string feedback = "")
        {
            SetBusy(false);
            Chooser.Visibility = Choices.Visibility = Visibility.Visible;
            Quick.Visibility = Visibility.Collapsed;
            QuickButton.IsEnabled = files.Count <= NearbyProtocol.MaxFiles;
            ExitButton.IsEnabled = true;
            Feedback.Text = feedback + (QuickButton.IsEnabled ? "" : $" 快速分享一次最多发送 {NearbyProtocol.MaxFiles} 个文件。");
        }

        private async void Http_Click(object sender, RoutedEventArgs args)
        {
            if (finished || imported || importing != null || files == null) return;
            Choices.Visibility = Visibility.Collapsed;
            SetBusy(true);
            Feedback.Text = "正在准备 HTTP 文件列表…";
            using (var cancel = new CancellationTokenSource())
            {
                importing = cancel;
                try
                {
                    var folder = await FileHelper.GetTempFolderAsync();
                    var saved = await ShareFiles.ImportHttpAsync(files, ApplicationData.Current.TemporaryFolder, folder,
                        FileHelper.GetSizeLimitBytes(), n => Feedback.Text = $"正在添加文件 {n} / {files.Count}…", cancel.Token);
                    if (finished) return;
                    imported = true;
                    RefreshExistingHttpView();
                    SetBusy(false);
                    TitleText.Text = "已添加到 HTTP 网页传输";
                    Summary.Text = $"已保存 {saved.Count} 个文件";
                    FileNames.Text = string.Join("\n", saved.Select(f => f.Name));
                    Feedback.Text = "如果网页服务器尚未运行，请打开 HTTP 网页传输，点“启动”，再让对方用浏览器访问显示的地址。";
                    OpenHttp.Visibility = Visibility.Visible;
                    ExitButton.Content = "完成";
                }
                catch (Exception ex)
                {
                    if (finished) return;
                    if (cancel.IsCancellationRequested) Finish(false);
                    else ShowChoices(ex is InvalidDataException ? ex.Message : $"导入失败，请检查源文件、文件夹权限和剩余空间。（{ex.HResult:X8}）");
                }
                finally { importing = null; }
            }
        }

        private static async void RefreshExistingHttpView()
        {
            try
            {
                var view = Windows.ApplicationModel.Core.CoreApplication.MainView;
                await view.CoreWindow.Dispatcher.RunAsync(CoreDispatcherPriority.Normal, async () =>
                {
                    var shell = AppShell.Current;
                    if (shell != null) await shell.RefreshHttpAsync();
                });
            }
            catch { /* A cold share activation may have no normal window yet. */ }
        }

        private async void Quick_Click(object sender, RoutedEventArgs e)
        {
            if (finished || importing != null || files == null || files.Count > NearbyProtocol.MaxFiles) return;
            Chooser.Visibility = Visibility.Collapsed;
            Quick.Visibility = Visibility.Visible;
            try { await Quick.OpenAsync(new Models.FileItem[0], files); }
            catch (Exception ex)
            {
                if (finished) return;
                Quick.Close();
                ShowChoices($"无法打开快速分享，请检查 Wi-Fi 和蓝牙。（{ex.HResult:X8}）");
            }
        }

        private async void OpenHttp_Click(object sender, RoutedEventArgs e)
        {
            if (!imported || finished) return;
            OpenHttp.IsEnabled = false;
            try
            {
                var options = new LauncherOptions { TargetApplicationPackageFamilyName = Package.Current.Id.FamilyName };
                if (await Launcher.LaunchUriAsync(new Uri("cxdrop-web:files"), options)) { Finish(true); return; }
            }
            catch { /* Some mobile builds do not allow switching from the share view. */ }
            Feedback.Text = "文件已添加。请点“完成”，再从应用列表打开 CX Drop 的 HTTP 网页传输页。";
        }

        private void BackRequested(object sender, BackRequestedEventArgs e)
        {
            if (e.Handled || finished) return;
            e.Handled = true;
            if (Quick.Visibility == Visibility.Visible) ReturnToChoice();
            else Exit_Click(null, null);
        }

        private void ReturnToChoice()
        {
            if (finished) return;
            if (Quick.Transferring) return;
            Quick.Close();
            ShowChoices();
        }

        private void Exit_Click(object sender, RoutedEventArgs e)
        {
            if (importing != null)
            {
                ExitButton.IsEnabled = false;
                Feedback.Text = "正在取消…";
                importing.Cancel();
                return;
            }
            Finish(imported);
        }

        private void Finish(bool success)
        {
            if (finished) return;
            finished = true;
            Quick.Close();
            files = null;
            try
            {
                if (success) operation.ReportCompleted();
                else operation.DismissUI();
            }
            catch
            {
                try { operation.ReportError(success ? "操作已完成，但无法关闭分享窗口。" : "分享已取消。"); } catch { }
            }
        }
    }
}
