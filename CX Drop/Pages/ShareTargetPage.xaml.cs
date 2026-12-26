using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Windows.ApplicationModel;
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
        private SystemNavigationManager navigation;
        private NearbyView quick;
        private bool readingStarted, finished, imported;

        internal ShareTargetPage(ShareOperation operation)
        {
            InitializeComponent();
            this.operation = operation;
            var window = Window.Current;
            bool alreadyVisible = window.Visible;
            window.Activated += ShareActivated;
            Loaded += (s, e) =>
            {
                if (finished || navigation != null) return;
                // An already visible share host may not raise another Activated event.
                if (alreadyVisible) LoadFiles();
                try
                {
                    navigation = SystemNavigationManager.GetForCurrentView();
                    navigation.BackRequested += BackRequested;
                }
                catch (Exception) { navigation = null; /* Share hosts may only expose the in-page back button. */ }
            };
            Unloaded += (s, e) =>
            {
                finished = true;
                TransferCleanup.Try(() => window.Activated -= ShareActivated);
                if (navigation != null) TransferCleanup.Try(() => navigation.BackRequested -= BackRequested);
                navigation = null;
                if (importing != null) TransferCleanup.Try(importing.Cancel);
                CloseQuick();
                files = null;
            };
        }

        private void ShareActivated(object sender, WindowActivatedEventArgs e)
        {
            if (e.WindowActivationState != CoreWindowActivationState.Deactivated) LoadFiles();
        }

        private async void LoadFiles()
        {
            if (readingStarted || finished) return;
            readingStarted = true;
            try
            {
                // Let activation return before contacting the source app. ShareOperation
                // belongs to this window; only the agile DataPackageView goes to a worker.
                await Task.Yield();
                if (finished) return;
                var data = operation.Data;
                var selection = await Task.Run(() => ShareFiles.ReadAsync(data));
                if (finished) return;
                files = selection;
                Summary.Text = $"来自其他应用的 {files.Count} 个文件";
                FileNames.Text = Describe(files);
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

        private static string Describe(IReadOnlyList<StorageFile> items)
        {
            // A system share has no 100-file limit for HTTP. Bound the amount
            // of text laid out by the phone's share window.
            var names = string.Join("\n", items.Take(NearbyProtocol.MaxFiles).Select(f => f.Name));
            return items.Count <= NearbyProtocol.MaxFiles ? names : names + $"\n另有 {items.Count - NearbyProtocol.MaxFiles} 个文件";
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
            string android;
            try { android = QuickShare.AndroidOptions.Load().Label; }
            catch (Exception) { android = "Quick Share 或互传联盟"; }
            AndroidHint.Text = "安卓：" + android + "。Windows：系统就近共享。Mac：局域网 AirDrop（实验性）。";
            OtherButton.IsEnabled = QuickButton.IsEnabled = files.Count <= NearbyProtocol.MaxFiles;
            ExitButton.IsEnabled = true;
            Feedback.Text = feedback + (QuickButton.IsEnabled ? "" : $" 快速分享一次最多发送 {NearbyProtocol.MaxFiles} 个文件。");
        }

        private async void Http_Click(object sender, RoutedEventArgs args)
        {
            if (finished || imported || importing != null || quick != null || files == null) return;
            var selection = files;
            Choices.Visibility = Visibility.Collapsed;
            SetBusy(true);
            Feedback.Text = "正在准备 HTTP 文件列表…";
            using (var cancel = new CancellationTokenSource())
            {
                importing = cancel;
                try
                {
                    var folder = await FileHelper.GetTempFolderAsync();
                    cancel.Token.ThrowIfCancellationRequested();
                    var saved = await ShareFiles.ImportHttpAsync(selection, ApplicationData.Current.TemporaryFolder, folder,
                        FileHelper.GetSizeLimitBytes(), n => { if (!finished) Feedback.Text = $"正在添加文件 {n} / {selection.Count}…"; }, cancel.Token);
                    if (finished) return;
                    imported = true;
                    TitleText.Text = "已添加到 HTTP 网页传输";
                    Summary.Text = $"已保存 {saved.Count} 个文件";
                    FileNames.Text = Describe(saved);
                    ExitButton.Content = "完成";
                    importing = null;
                    await OpenServerAsync();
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

        private async void Quick_Click(object sender, RoutedEventArgs e)
        {
            if (finished || imported || quick != null || importing != null || files == null || files.Count > NearbyProtocol.MaxFiles) return;
            NearbyView view = null;
            try
            {
                view = quick = new NearbyView();
                view.MenuRequested += ReturnToChoice;
                view.SharedFilesSent += SharedFilesSent;
                QuickHost.Child = view;
                Chooser.Visibility = Visibility.Collapsed;
                await view.OpenAsync(new Models.FileItem[0], files, otherDevices: sender == OtherButton);
            }
            catch (Exception ex)
            {
                if (finished || view != quick) return;
                CloseQuick();
                ShowChoices($"无法打开快速分享，可重试或选择 HTTP 网页传输。（{ex.HResult:X8}）");
            }
        }

        private void SharedFilesSent() => Finish(true);

        private void CloseQuick()
        {
            var view = quick;
            if (view == null) return;
            quick = null;
            view.MenuRequested -= ReturnToChoice;
            view.SharedFilesSent -= SharedFilesSent;
            TransferCleanup.Try(view.Close);
            QuickHost.Child = null;
        }

        private async void OpenHttp_Click(object sender, RoutedEventArgs e) => await OpenServerAsync();

        private async Task OpenServerAsync()
        {
            if (!imported || finished) return;
            OpenHttp.IsEnabled = false;
            SetBusy(true);
            Feedback.Text = "正在打开 HTTP 服务器…";
            try
            {
                var options = new LauncherOptions { TargetApplicationPackageFamilyName = Package.Current.Id.FamilyName };
                var request = ShareFiles.RequestServer();
                if (await Launcher.LaunchUriAsync(request, options)) { Finish(true); return; }
                ShareFiles.TakeServerRequest(request);
            }
            catch { /* Some mobile builds do not allow switching from the share view. */ }
            if (finished) return;
            SetBusy(false);
            OpenHttp.IsEnabled = true;
            OpenHttp.Visibility = Visibility.Visible;
            Feedback.Text = "文件已添加。若系统无法切换窗口，请打开 CX Drop 的 HTTP 网页传输页，点“启动”。";
        }

        private void BackRequested(object sender, BackRequestedEventArgs e)
        {
            if (e.Handled || finished) return;
            e.Handled = true;
            if (quick != null) ReturnToChoice();
            else Exit_Click(null, null);
        }

        private void ReturnToChoice()
        {
            if (finished || quick == null || quick.Transferring) return;
            CloseQuick();
            ShowChoices();
        }

        private void Exit_Click(object sender, RoutedEventArgs e)
        {
            if (importing != null)
            {
                ExitButton.IsEnabled = false;
                Feedback.Text = "正在取消…";
                TransferCleanup.Try(importing.Cancel);
                return;
            }
            Finish(imported);
        }

        private void Finish(bool success)
        {
            if (finished) return;
            finished = true;
            CloseQuick();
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
