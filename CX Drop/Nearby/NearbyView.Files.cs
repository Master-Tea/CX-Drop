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
            previous?.Cancel();
            previous?.Dispose();
            var source = new CancellationTokenSource();
            if (pending) pendingPreviews = source;
            else receivedPreviews = source;
            list.ItemsSource = files.Select(f => new FileItem
            {
                Source = f, FileName = f.Name, FileSize = -1
            }).ToArray();
            if (pending) QueueSummary.Text = $"待发送  ·  {files.Count} 个文件";
        }

        private void ShowReceived(IReadOnlyList<StorageFile> files)
        {
            LastBatchText.Text = $"共 {files.Count} 个文件";
            SetRows(ReceivedList, files);
        }

        private void ClearRows()
        {
            fileMenu?.Hide();
            fileMenu = null;
            pendingPreviews?.Cancel();
            pendingPreviews?.Dispose();
            receivedPreviews?.Cancel();
            receivedPreviews?.Dispose();
            pendingPreviews = receivedPreviews = null;
            PendingList.ItemsSource = ReceivedList.ItemsSource = null;
        }

        internal void SetViewport(double height)
        {
            // Reserve space for the header, tabs and commands on short phones.
            PendingList.MaxHeight = ReceivedList.MaxHeight = Math.Max(120, Math.Min(360, height * 0.43));
            QuickTargets.MaxHeight = Math.Max(108, Math.Min(260, height * 0.34));
        }

        private async void FileRow_Loading(ListViewBase sender, ContainerContentChangingEventArgs e)
        {
            var source = sender == PendingList ? pendingPreviews : receivedPreviews;
            if (!e.InRecycleQueue && source != null && e.Item is FileItem row)
                await FilePreview.LoadAsync(row, source.Token);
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
            var f = row.Source;
            var info = f.Name + "\n\n类型：" + (string.IsNullOrWhiteSpace(f.DisplayType) ? "文件" : f.DisplayType);
            try
            {
                var properties = await f.GetBasicPropertiesAsync();
                info += $"\n大小：{FilePreview.Size((long)properties.Size)}（{properties.Size:N0} 字节）\n修改时间：{properties.DateModified:g}";
                if (!string.IsNullOrEmpty(f.Path)) info += "\n位置：" + f.Path;
            }
            catch { info += "\n无法读取详细信息。"; }
            if (!_active || _operation != null) return;
            var text = new TextBlock { Text = info, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
            var scroll = new ScrollViewer { Content = text, HorizontalScrollMode = ScrollMode.Disabled,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            await new LegacyDialog { Title = "文件详情", Content = scroll, CloseButtonText = "关闭" }.ShowAsync();
        }

        private void OpenFileMenu(FrameworkElement anchor)
        {
            if (!_active || _operation != null || !(anchor.DataContext is FileItem row)) return;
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
            if (!_shareTarget && _manager != null) Add("系统共享", () => Share(new[] { file }));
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
            flyout.Closed += (s, e) => { if (fileMenu == flyout) fileMenu = null; };
            flyout.ShowAt(anchor);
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
