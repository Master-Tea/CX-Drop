using System;
using System.Collections.ObjectModel;
using System.Linq;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Media.Imaging;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.UI.Popups;
using System.Threading.Tasks;
using System.IO;
using Windows.UI.Xaml.Input;
using System.Collections.Generic;
using Windows.UI;
using Windows.ApplicationModel;
using CX_Drop.Http;
using CX_Drop.Helpers;
using System.Net;
using System.Text;
using Windows.Storage.Streams;
using System.Runtime.InteropServices.WindowsRuntime;
using System.IO.Compression;
using Windows.Storage.AccessCache; // for FutureAccessList

namespace CX_Drop.Pages
{
    public sealed partial class ServerPage : Page
    {
        private FileServerHttpServer _server;
        private ObservableCollection<ServerPageFileItem> _items = new ObservableCollection<ServerPageFileItem>();
        private StorageFolder _rootFolder;
        private string _rootPath;
        private int _port = 8081;
        private bool _useIPv6 = false;

        public ServerPage()
        {
            this.InitializeComponent();

            // Avoid runtime initialization inside designer
            if (Windows.ApplicationModel.DesignMode.DesignModeEnabled)
            {
                return;
            }

            ItemsListView.ItemsSource = _items;
            _ = LoadRootFolderFromSettingsAsync();
        }

        private async Task LoadRootFolderFromSettingsAsync()
        {
            var local = ApplicationData.Current.LocalSettings;
            _useIPv6 = (local.Values["IPMode"]?.ToString() ?? "IPv4") == "IPv6";
            if (local.Values.ContainsKey("ServerRootPath"))
            {
                try
                {
                    var token = local.Values["ServerRootPath"].ToString();
                    _rootFolder = await StorageApplicationPermissions.FutureAccessList.GetFolderAsync(token);
                }
                catch { _rootFolder = null; }
            }

            if (_rootFolder == null)
            {
                var dlg = new LegacyDialog { Title = "��ѡ������Ŀ¼", Content = "�״�ʹ������ѡ������Ŀ¼", PrimaryButtonText = "ѡ��", CloseButtonText = "ȡ��" };
                var res = await dlg.ShowAsync();
                if (res == LegacyDialogResult.Primary)
                {
                    var picker = new FolderPicker();
                    picker.FileTypeFilter.Add("*");
                    var f = await picker.PickSingleFolderAsync();
                    if (f != null)
                    {
                        var token = StorageApplicationPermissions.FutureAccessList.Add(f);
                        ApplicationData.Current.LocalSettings.Values["ServerRootPath"] = token;
                        _rootFolder = f;
                    }
                }
            }

            if (_rootFolder != null)
            {
                RootPathText.Text = _rootFolder.Path;
                _rootPath = _rootFolder.Path;
                await RefreshItemsAsync(string.Empty);
            }
            else
            {
                RootPathText.Text = "δѡ���Ŀ¼";
            }
        }

        private async Task RefreshItemsAsync(string relative)
        {
            try
            {
                _items.Clear();
                StorageFolder folder = _rootFolder;
                if (!string.IsNullOrEmpty(relative))
                {
                    folder = await _rootFolder.GetFolderAsync(relative);
                }
                // get folders first
                var folders = await folder.GetFoldersAsync();
                foreach (var f in folders.OrderBy(x => x.Name))
                {
                    _items.Add(new ServerPageFileItem { Name = f.Name, IsFolder = true, Modified = f.DateCreated.ToString(), Meta = "�ļ���", Icon = new BitmapImage(new Uri("ms-appx:///Assets/Folder.png")), FullPath = f.Path });
                }
                var files = await folder.GetFilesAsync();
                foreach (var fi in files.OrderByDescending(x => x.DateCreated))
                {
                    var props = await fi.GetBasicPropertiesAsync();
                    _items.Add(new ServerPageFileItem { Name = fi.Name, IsFolder = false, Modified = fi.DateCreated.ToString(), Meta = FormatSize((long)props.Size), Icon = new BitmapImage(new Uri("ms-appx:///Assets/File.png")), FullPath = fi.Path });
                }
                BuildBreadcrumb(relative);
            }
            catch { }
        }

        private string FormatSize(long s)
        {
            if (s < 1024) return s + " B";
            if (s < 1024 * 1024) return (s / 1024.0).ToString("0.0") + " KB";
            if (s < 1024L * 1024L * 1024L) return (s / (1024.0 * 1024.0)).ToString("0.0") + " MB";
            return (s / (1024.0 * 1024.0 * 1024.0)).ToString("0.0") + " GB";
        }

        private void BuildBreadcrumb(string relative)
        {
            BreadcrumbPanel.Children.Clear();
            var root = new TextBlock { Text = "��Ŀ¼", Margin = new Thickness(0, 0, 6, 0), Foreground = new SolidColorBrush(Colors.Blue) };
            root.Tapped += async (s, e) => { await RefreshItemsAsync(string.Empty); };
            BreadcrumbPanel.Children.Add(root);
            if (string.IsNullOrEmpty(relative)) return;
            var parts = relative.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries);
            var acc = new List<string>();
            for (int i = 0; i < parts.Length; i++)
            {
                acc.Add(parts[i]);
                var btn = new TextBlock { Text = " > " + parts[i], Margin = new Thickness(0, 0, 6, 0), Foreground = new SolidColorBrush(Colors.Blue) };
                var rel = string.Join("/", acc);
                btn.Tapped += async (s, e) => { await RefreshItemsAsync(rel); };
                BreadcrumbPanel.Children.Add(btn);
            }
        }

        private async void ItemsListView_ItemClick(object sender, ItemClickEventArgs e)
        {
            var it = e.ClickedItem as ServerPageFileItem;
            if (it == null) return;
            if (it.IsFolder)
            {
                // compute relative path from root
                var rel = GetRelativePath(it.FullPath);
                await RefreshItemsAsync(rel);
            }
            else
            {
                // open file
                try { await Windows.System.Launcher.LaunchFileAsync(await StorageFile.GetFileFromPathAsync(it.FullPath)); } catch { }
            }
        }

        private string GetRelativePath(string fullPath)
        {
            if (string.IsNullOrEmpty(_rootPath)) return string.Empty;
            if (fullPath.StartsWith(_rootPath, StringComparison.OrdinalIgnoreCase))
            {
                var rel = fullPath.Substring(_rootPath.Length).TrimStart('\\', '/');
                return rel.Replace('\\', '/');
            }
            return fullPath;
        }

        private async void StartStopServerBtn_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (_server == null || !_server.IsRunning)
                {
                    _server = new FileServerHttpServer(_rootFolder, _port, _useIPv6);
                    var ok = await _server.StartAsync();
                    if (ok)
                    {
                        StatusEllipse.Fill = new SolidColorBrush(Colors.Green);
                        StatusText.Text = "������";
                    }
                    else
                    {
                        var dlg = new LegacyDialog { Title = "����", Content = "�޷������ļ������������ܶ˿ڱ�ռ�á�", CloseButtonText = "ȷ��" };
                        await dlg.ShowAsync();
                    }
                }
                else
                {
                    await _server.StopAsync();
                    StatusEllipse.Fill = new SolidColorBrush(Colors.Gray);
                    StatusText.Text = "��ֹͣ";
                }
            }
            catch { }
        }

        private async void UpButton_Click(object sender, RoutedEventArgs e)
        {
            // go up one level
            // determine current breadcrumb last
            string cur = string.Empty;
            if (BreadcrumbPanel.Children.Count > 1)
            {
                // build current relative
                var parts = new List<string>();
                for (int i = 1; i < BreadcrumbPanel.Children.Count; i++)
                {
                    var tb = BreadcrumbPanel.Children[i] as TextBlock;
                    if (tb != null)
                    {
                        var t = tb.Text.Replace(" > ", "");
                        parts.Add(t);
                    }
                }
                if (parts.Count > 0)
                {
                    parts.RemoveAt(parts.Count - 1);
                    cur = string.Join("/", parts);
                }
            }
            await RefreshItemsAsync(cur);
        }

        private async void ItemsListView_Holding(object sender, HoldingRoutedEventArgs e)
        {
            var elem = e.OriginalSource as FrameworkElement;
            while (elem != null && !(elem.DataContext is ServerPageFileItem)) elem = elem.Parent as FrameworkElement;
            if (elem == null) return;
            var item = elem.DataContext as ServerPageFileItem;
            if (item == null) return;
            ShowContextForItem(elem, item);
        }

        private void ItemsListView_RightTapped(object sender, RightTappedRoutedEventArgs e)
        {
            var elem = e.OriginalSource as FrameworkElement;
            while (elem != null && !(elem.DataContext is ServerPageFileItem)) elem = elem.Parent as FrameworkElement;
            if (elem == null) return;
            var item = elem.DataContext as ServerPageFileItem;
            if (item == null) return;
            ShowContextForItem(elem, item);
        }

        private void ShowContextForItem(FrameworkElement elem, ServerPageFileItem item)
        {
            var fly = new MenuFlyout();
            var miRename = new MenuFlyoutItem { Text = "������" };
            miRename.Click += async (s, e) => { await RenameItemAsync(item); };
            fly.Items.Add(miRename);
            var miDelete = new MenuFlyoutItem { Text = "ɾ��" };
            miDelete.Click += async (s, e) => { await DeleteItemAsync(item); };
            fly.Items.Add(miDelete);
            var miProps = new MenuFlyoutItem { Text = "����" };
            miProps.Click += async (s, e) => { await ShowPropertiesAsync(item); };
            fly.Items.Add(miProps);
            var miPack = new MenuFlyoutItem { Text = "�������" };
            miPack.Click += async (s, e) => { await DownloadSelectedAsZip(new[] { item }); };
            fly.Items.Add(miPack);
            fly.ShowAt(elem);
        }

        private async Task RenameItemAsync(ServerPageFileItem item)
        {
            var input = new TextBox { Text = item.Name };
            var dlg = new LegacyDialog { Title = "������", Content = input, PrimaryButtonText = "ȷ��", CloseButtonText = "ȡ��" };
            var res = await dlg.ShowAsync();
            if (res != LegacyDialogResult.Primary) return;
            try
            {
                if (item.IsFolder)
                {
                    var f = await StorageFolder.GetFolderFromPathAsync(item.FullPath);
                    await f.RenameAsync(input.Text);
                }
                else
                {
                    var sf = await StorageFile.GetFileFromPathAsync(item.FullPath);
                    await sf.RenameAsync(input.Text);
                }
                await RefreshItemsAsync(GetRelativePath(item.FullPath).Replace("/" + item.Name, ""));
            }
            catch { }
        }

        private async Task DeleteItemAsync(ServerPageFileItem item)
        {
            var dlg = new LegacyDialog { Title = "ɾ��", Content = $"ȷ��Ҫɾ�� {item.Name} ��", PrimaryButtonText = "ɾ��", CloseButtonText = "ȡ��" };
            var res = await dlg.ShowAsync();
            if (res != LegacyDialogResult.Primary) return;
            try
            {
                if (item.IsFolder)
                {
                    var f = await StorageFolder.GetFolderFromPathAsync(item.FullPath);
                    await f.DeleteAsync();
                }
                else
                {
                    var sf = await StorageFile.GetFileFromPathAsync(item.FullPath);
                    await sf.DeleteAsync();
                }
                await RefreshItemsAsync(GetRelativePath(item.FullPath).Replace("/" + item.Name, ""));
            }
            catch { }
        }

        private async Task ShowPropertiesAsync(ServerPageFileItem item)
        {
            var sb = new StringBuilder();
            sb.AppendLine("����: " + item.Name);
            sb.AppendLine("·��: " + item.FullPath);
            sb.AppendLine("�޸�ʱ��: " + item.Modified);
            sb.AppendLine("����: " + (item.IsFolder ? "�ļ���" : "�ļ�"));
            var dlg = new LegacyDialog { Title = "����", Content = new ScrollViewer { Content = new TextBlock { Text = sb.ToString(), TextWrapping = TextWrapping.Wrap } }, CloseButtonText = "ȷ��" };
            await dlg.ShowAsync();
        }

        private async void SelectToggle_Click(object sender, RoutedEventArgs e)
        {
            if (ItemsListView.SelectionMode == ListViewSelectionMode.Single) ItemsListView.SelectionMode = ListViewSelectionMode.Multiple;
            else ItemsListView.SelectionMode = ListViewSelectionMode.Single;
        }

        private async void UploadBtn_Click(object sender, RoutedEventArgs e)
        {
            var picker = new FileOpenPicker();
            picker.FileTypeFilter.Add("*");
            var files = await picker.PickMultipleFilesAsync();
            if (files == null || files.Count == 0) return;
            try
            {
                var folder = _rootFolder;
                foreach (var f in files)
                {
                    await f.CopyAsync(folder, f.Name, NameCollisionOption.GenerateUniqueName);
                }
                await RefreshItemsAsync(string.Empty);
            }
            catch { }
        }

        private async void NewFolderBtn_Click(object sender, RoutedEventArgs e)
        {
            var input = new TextBox { Text = "�½��ļ���" };
            var dlg = new LegacyDialog { Title = "�½��ļ���", Content = input, PrimaryButtonText = "����", CloseButtonText = "ȡ��" };
            var res = await dlg.ShowAsync();
            if (res == LegacyDialogResult.Primary)
            {
                try
                {
                    await _rootFolder.CreateFolderAsync(input.Text, CreationCollisionOption.GenerateUniqueName);
                    await RefreshItemsAsync(string.Empty);
                }
                catch { }
            }
        }

        private async void DeleteBtn_Click(object sender, RoutedEventArgs e)
        {
            var sel = ItemsListView.SelectedItems.Cast<ServerPageFileItem>().ToList();
            foreach (var it in sel)
            {
                await DeleteItemAsync(it);
            }
            await RefreshItemsAsync(string.Empty);
        }

        private async void DownloadSelectedBtn_Click(object sender, RoutedEventArgs e)
        {
            var sel = ItemsListView.SelectedItems.Cast<ServerPageFileItem>().ToList();
            await DownloadSelectedAsZip(sel);
        }

        private async Task DownloadSelectedAsZip(IEnumerable<ServerPageFileItem> items)
        {
            if (items == null || !items.Any()) return;
            var picker = new FileSavePicker();
            picker.DefaultFileExtension = ".zip";
            picker.SuggestedFileName = "selected_files";
            picker.FileTypeChoices.Add("ZIP �ļ�", new List<string> { ".zip" });
            var dest = await picker.PickSaveFileAsync();
            if (dest == null) return;
            try
            {
                using (var stream = await dest.OpenStreamForWriteAsync())
                using (var zip = new ZipArchive(stream, ZipArchiveMode.Create))
                {
                    foreach (var it in items)
                    {
                        if (it.IsFolder)
                        {
                            var folder = await StorageFolder.GetFolderFromPathAsync(it.FullPath);
                            await AddFolderToZipAsync(folder, zip, it.Name);
                        }
                        else
                        {
                            var sf = await StorageFile.GetFileFromPathAsync(it.FullPath);
                            var entry = zip.CreateEntry(sf.Name, CompressionLevel.Optimal);
                            using (var es = entry.Open())
                            using (var fs = await sf.OpenStreamForReadAsync())
                            {
                                await fs.CopyToAsync(es);
                            }
                        }
                    }
                }
            }
            catch { }
        }

        private async Task AddFolderToZipAsync(StorageFolder folder, ZipArchive zip, string entryRoot)
        {
            var files = await folder.GetFilesAsync();
            foreach (var f in files)
            {
                var entryName = entryRoot + "/" + f.Name;
                var entry = zip.CreateEntry(entryName, CompressionLevel.Optimal);
                using (var es = entry.Open())
                using (var fs = await f.OpenStreamForReadAsync())
                {
                    await fs.CopyToAsync(es);
                }
            }
            var subfolders = await folder.GetFoldersAsync();
            foreach (var sf in subfolders)
            {
                await AddFolderToZipAsync(sf, zip, entryRoot + "/" + sf.Name);
            }
        }

        private async void RefreshBtn_Click(object sender, RoutedEventArgs e)
        {
            await RefreshItemsAsync(string.Empty);
        }

        private async void RenameBtn_Click(object sender, RoutedEventArgs e)
        {
            var sel = ItemsListView.SelectedItems.Cast<ServerPageFileItem>().FirstOrDefault();
            if (sel != null) await RenameItemAsync(sel);
        }

        private async void PropertiesBtn_Click(object sender, RoutedEventArgs e)
        {
            var sel = ItemsListView.SelectedItems.Cast<ServerPageFileItem>().FirstOrDefault();
            if (sel != null) await ShowPropertiesAsync(sel);
        }
    }

    public class ServerPageFileItem
    {
        public string Name { get; set; }
        public string Meta { get; set; }
        public string Modified { get; set; }
        public bool IsFolder { get; set; }
        public ImageSource Icon { get; set; }
        public string FullPath { get; set; }
    }
}
