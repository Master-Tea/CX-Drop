using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Windows.Storage;
using Windows.System;
using Windows.UI.Input;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;
using CX_Drop.Helpers;
using CX_Drop.Models;
using CX_Drop.Nearby;

namespace CX_Drop
{
    public sealed partial class NearbyView
    {
        private CancellationTokenSource pendingPreviews, receivedPreviews;
        private MenuFlyout fileMenu;

        private void SetRows(ListView list, IReadOnlyList<StorageFile> files)
        {
            bool pending = list == PendingList;
            var previous = pending ? pendingPreviews : receivedPreviews;
            if (previous != null) TransferCleanup.Try(previous.Cancel);
            previous?.Dispose();
            var source = new CancellationTokenSource();
            if (pending) pendingPreviews = source;
            else receivedPreviews = source;
            list.ItemsSource = files.Select(CreateRow).ToArray();
            if (pending) QueueSummary.Text = $"待发送  ·  {files.Count} 个文件";
        }

        private static FileItem CreateRow(StorageFile file)
        {
            var row = new FileItem { Source = file, FileSize = -1 };
            try { row.FileName = file.Name; }
            catch (Exception) { row.FileName = "文件已不可用"; row.MarkUnavailable(); }
            return row;
        }

        private void ShowReceived(IReadOnlyList<StorageFile> files)
        {
            LastBatchText.Text = $"共 {files.Count} 个文件";
            SetRows(ReceivedList, files);
        }

        private void ClearRows()
        {
            if (fileMenu != null) TransferCleanup.Try(fileMenu.Hide);
            fileMenu = null;
            if (pendingPreviews != null) TransferCleanup.Try(pendingPreviews.Cancel);
            pendingPreviews?.Dispose();
            if (receivedPreviews != null) TransferCleanup.Try(receivedPreviews.Cancel);
            receivedPreviews?.Dispose();
            pendingPreviews = receivedPreviews = null;
            PendingList.ItemsSource = ReceivedList.ItemsSource = null;
        }

        private void SetViewport(double width, double height)
        {
            // Keep both tabs accessible in a narrow desktop window. On phones
            // the system settings shortcut is hidden entirely.
            bool compact = width < 420;
            SettingsLabel.Visibility = Show(!compact);
            const double actionWidth = 144;
            NearShareSettingsButton.Width = compact ? 44 : actionWidth;
            FindButton.Width = compact ? 112 : actionWidth;

            // Reserve space for the header, tabs and commands on short phones.
            // Compact phone rows keep four files and three nearby devices in
            // their respective viewports on a short 4.5-inch display.
            PendingList.MaxHeight = ReceivedList.MaxHeight = Math.Max(192, Math.Min(260, height * 0.32));
            QuickTargets.MaxHeight = Math.Max(150, Math.Min(200, height * 0.25));
        }

        private async void FileRow_Loading(ListViewBase sender, ContainerContentChangingEventArgs e)
        {
            var source = sender == PendingList ? pendingPreviews : receivedPreviews;
            if (!(e.Item is FileItem row)) return;
            if (e.InRecycleQueue) { FilePreview.Recycle(row); return; }
            if (source != null) await FilePreview.LoadAsync(row, source.Token);
        }

        private void File_RightTapped(object sender, RightTappedRoutedEventArgs e)
        {
            e.Handled = true;
            if (fileMenu == null) OpenFileMenu((FrameworkElement)sender);
        }

        private void File_Holding(object sender, HoldingRoutedEventArgs e)
        {
            if (e.HoldingState != HoldingState.Started) return;
            e.Handled = true;
            OpenFileMenu((FrameworkElement)sender);
        }

        private void FileMenu_Click(object sender, RoutedEventArgs e) => OpenFileMenu((FrameworkElement)sender);
        private async void FileDetails_Click(object sender, ItemClickEventArgs e) => await DetailsAsync((FileItem)e.ClickedItem);

        private async Task DetailsAsync(FileItem row)
        {
            if (!_active || row?.Source == null) return;
            int generation = _generation;
            var f = row.Source;
            var info = row.DisplayFileName;
            try
            {
                info += "\n\n类型：" + (string.IsNullOrWhiteSpace(f.DisplayType) ? "文件" : f.DisplayType);
                var properties = await f.GetBasicPropertiesAsync();
                info += $"\n大小：{FilePreview.Size((long)properties.Size)}（{properties.Size:N0} 字节）\n修改时间：{properties.DateModified:g}";
                if (!string.IsNullOrEmpty(f.Path)) info += "\n位置：" + f.Path;
            }
            catch { info += "\n无法读取详细信息。"; }
            if (!_active || _operation != null || generation != _generation) return;
            var text = new TextBlock { Text = info, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
            var scroll = new ScrollViewer { Content = text, HorizontalScrollMode = ScrollMode.Disabled,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            await new LegacyDialog { Title = "文件详情", Content = scroll, CloseButtonText = "关闭" }.ShowAsync();
        }

        private void OpenFileMenu(FrameworkElement anchor)
        {
            if (!_active || fileMenu != null || _operation != null || !(anchor.DataContext is FileItem row)) return;
            var file = row.Source;
            var flyout = new MenuFlyout();
            void Add(string label, Action action)
            {
                var command = new MenuFlyoutItem { Text = label };
                command.Click += (s, e) => { if (_active && _operation == null) action(); };
                flyout.Items.Add(command);
            }
            Add("打开", () => Launch(file, false));
            Add("打开方式", () => Launch(file, true));
            Add("文件详情", async () => await DetailsAsync(row));
            // Let the phone dismiss the row menu before opening the system share UI.
            bool shareAfterClose = false;
            if (!_shareTarget && _manager != null) Add("系统共享", () => shareAfterClose = true);
            if (PendingList.Items.Contains(row) && !_shareTarget)
            {
                flyout.Items.Add(new MenuFlyoutSeparator());
                Add("从待发列表移除", () =>
                {
                    if (_quick != null) EndQuick();
                    if (Discovering) return;
                    SelectFiles(_selected.Where(f => f != file).ToArray());
                    StatusText.Text = "";
                });
            }
            fileMenu = flyout;
            flyout.Closed += (s, e) =>
            {
                if (fileMenu != s) return;
                fileMenu = null;
                if (shareAfterClose && _active && _operation == null) Share(new[] { file });
            };
            try { flyout.ShowAt(anchor); }
            catch (Exception) { fileMenu = null; /* The row was recycled. */ }
        }

        private async void Launch(StorageFile file, bool choose)
        {
            try { if (await Launcher.LaunchFileAsync(file, new LauncherOptions { DisplayApplicationPicker = choose })) return; }
            catch { }
            if (_active) StatusText.Text = "无法打开此文件，请确认文件仍存在且有可用的应用。";
        }

        private async void Append_Click(object sender, RoutedEventArgs e) => await PickFilesAsync(true);
        private void ClearQueue_Click(object sender, RoutedEventArgs e)
        {
            if (_operation != null || Discovering || _shareTarget) return;
            SelectFiles(new StorageFile[0]);
            StatusText.Text = "";
        }
    }
}
