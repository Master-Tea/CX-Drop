using System;
using System.Collections.ObjectModel;
using System.Linq;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media.Imaging;
using Windows.Storage.Pickers;
using Windows.Storage;
using Windows.UI.Popups;
using CX_Drop.Models;
using CX_Drop.Http;
using CX_Drop.Helpers;
using Windows.Networking.Connectivity;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading.Tasks;
using Windows.Networking;
using Windows.UI.Xaml.Media;
using Windows.UI;
using System.Collections.Specialized;
using System.IO;
using Windows.Storage.Streams;
using System.Collections.Generic;
using Windows.ApplicationModel;

namespace CX_Drop
{
    public sealed partial class MainPage : Page
    {
        private SimpleHttpServer _server;
        private ObservableCollection<FileItem> _fileList = new ObservableCollection<FileItem>();
        private int _port = 8080;
        private string _password = "";
        private string _currentIp = "127.0.0.1";

        // cache available icon files from package
        private static List<StorageFile> _availableIconFiles;

        public MainPage()

        {
            this.InitializeComponent();
            FileListView.ItemsSource = _fileList;
            FileListView.SelectionMode = ListViewSelectionMode.Multiple;
            _fileList.CollectionChanged += FileList_CollectionChanged;
            // start loading icon files in background
            _ = LoadAvailableIconFilesAsync();
            LoadSettings();
            UpdateServerStatus();
        }

        private async Task LoadAvailableIconFilesAsync()
        {
            try
            {
                if (_availableIconFiles != null) return;
                var pkg = Package.Current;
                var installed = pkg.InstalledLocation;
                var assets = await installed.GetFolderAsync("Assets");
                var iconsFolder = await assets.GetFolderAsync("File icon");
                var files = await iconsFolder.GetFilesAsync();
                _availableIconFiles = files.ToList();
            }
            catch
            {
                _availableIconFiles = new List<StorageFile>();
            }
        }

        private async void FileList_CollectionChanged(object sender, NotifyCollectionChangedEventArgs e)
        {
            if (e.NewItems == null) return;
            foreach (var obj in e.NewItems)
            {
                if (obj is FileItem fi)
                {
                    // set icon async
                    await SetIconForItemAsync(fi);
                }
            }
        }

        private async Task SetIconForItemAsync(FileItem fi)
        {
            try
            {
                if (fi == null) return;
                if (fi.IsImage)
                {
                    // load thumbnail from the actual image file
                    try
                    {
                        var sf = await StorageFile.GetFileFromPathAsync(fi.FilePath);
                        using (var stream = await sf.OpenAsync(FileAccessMode.Read))
                        {
                            var bmp = new BitmapImage();
                            await bmp.SetSourceAsync(stream);
                            fi.Icon = bmp;
                            return;
                        }
                    }
                    catch
                    {
                        // fallthrough to generic image icon
                    }
                }

                // non-image or failed to load image - pick icon by extension
                var ext = Path.GetExtension(fi.FileName ?? "").ToLowerInvariant();
                var iconFile = await FindBestIconFileForExtensionAsync(ext);
                BitmapImage bmpIcon = null;
                if (iconFile != null)
                {
                    try
                    {
                        var uri = new Uri("ms-appx:///" + iconFile.Path.Replace('\\', '/'));
                        bmpIcon = new BitmapImage(uri);
                    }
                    catch
                    {
                        bmpIcon = null;
                    }
                }
                if (bmpIcon == null)
                {
                    // fallback to a generic file icon in package (try 'file.png' or similar)
                    try
                    {
                        var genericUri = new Uri("ms-appx:///Assets/File icon/file.png");
                        bmpIcon = new BitmapImage(genericUri);
                    }
                    catch
                    {
                        bmpIcon = null;
                    }
                }
                fi.Icon = bmpIcon;
            }
            catch
            {
                // ignore errors
            }
        }

        private async Task<StorageFile> FindBestIconFileForExtensionAsync(string ext)
        {
            // ensure icons loaded
            await LoadAvailableIconFilesAsync();
            if (_availableIconFiles == null || !_availableIconFiles.Any()) return null;

            // direct mapping: audio extensions should use MediaPlayerFileExtension.png if available
            var audioExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".mp3", ".wav", ".ogg", ".m4a", ".aac", ".flac" };
            if (!string.IsNullOrEmpty(ext) && audioExts.Contains(ext))
            {
                var mediaIcon = _availableIconFiles.FirstOrDefault(f => f.Name.IndexOf("MediaPlayerFileExtension", StringComparison.OrdinalIgnoreCase) >= 0 || f.Name.IndexOf("media", StringComparison.OrdinalIgnoreCase) >= 0);
                if (mediaIcon != null) return mediaIcon;
            }

            // mapping of extensions to keywords to match icon filenames
            var map = new Dictionary<string, string[]>
            {
                { ".jpg", new[]{"image","img","jpg","photo","picture"} },
                { ".jpeg", new[]{"image","img","jpeg","jpg","photo","picture"} },
                { ".png", new[]{"image","img","png","photo","picture"} },
                { ".gif", new[]{"image","img","gif","photo","picture"} },
                { ".bmp", new[]{"image","img","bmp","photo","picture"} },
                { ".mp3", new[]{"audio","music","mp3"} },
                { ".wav", new[]{"audio","sound","wav"} },
                { ".ogg", new[]{"audio","sound","ogg"} },
                { ".mp4", new[]{"video","mp4","movie"} },
                { ".mkv", new[]{"video","mkv","movie"} },
                { ".avi", new[]{"video","avi","movie"} },
                { ".pdf", new[]{"pdf","acrobat"} },
                { ".doc", new[]{"word","doc"} },
                { ".docx", new[]{"word","docx","doc"} },
                { ".xls", new[]{"excel","xls"} },
                { ".xlsx", new[]{"excel","xlsx"} },
                { ".ppt", new[]{"ppt","powerpoint","pptx"} },
                { ".pptx", new[]{"ppt","powerpoint","pptx"} },
                { ".zip", new[]{"zip","archive","compress"} },
                { ".rar", new[]{"rar","archive"} },
                { ".7z", new[]{"7z","archive"} },
                { ".txt", new[]{"text","txt"} }
            };

            var keywords = new List<string>();
            if (!string.IsNullOrEmpty(ext) && map.ContainsKey(ext)) keywords.AddRange(map[ext]);
            // always try filename-based generic keywords
            keywords.AddRange(new[] { ext?.TrimStart('.') ?? "", "file", "document" });

            // search for the first icon filename that contains any keyword
            foreach (var kw in keywords.Where(k => !string.IsNullOrWhiteSpace(k)))
            {
                var found = _availableIconFiles.FirstOrDefault(f => f.Name.IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0
                                                                      && f.Name.IndexOf("MediaPlayerFileExtension", StringComparison.OrdinalIgnoreCase) < 0);
                if (found != null) return found;
            }

            // fallback: try specifically 'other' icon
            var other = _availableIconFiles.FirstOrDefault(f => f.Name.IndexOf("other", StringComparison.OrdinalIgnoreCase) >= 0 || f.Name.Equals("other.png", StringComparison.OrdinalIgnoreCase));
            if (other != null) return other;

            // final fallback: try any png or svg
            var any = _availableIconFiles.FirstOrDefault(f => f.FileType.Equals(".png", StringComparison.OrdinalIgnoreCase) || f.FileType.Equals(".svg", StringComparison.OrdinalIgnoreCase) || f.FileType.Equals(".ico", StringComparison.OrdinalIgnoreCase));
            return any;
        }

        private void LoadSettings()
        {
            var local = ApplicationData.Current.LocalSettings;
            if (local.Values.ContainsKey("Port")) int.TryParse(local.Values["Port"].ToString(), out _port);
            if (local.Values.ContainsKey("Password")) _password = local.Values["Password"].ToString();
        }
        private async void UpdateServerStatus()
        {
            if (_server != null && _server.IsRunning)
            {
                ServerStatusText.Text = "服务器状态：运行中";
                _currentIp = await GetLocalIpAsync();
                ServerUrlText.Text = $"http://{_currentIp}:{_port}";
                StartStopBtnText.Text = "停止";
                StartStopBtnIcon.Symbol = Windows.UI.Xaml.Controls.Symbol.Stop;
                // 设置按钮为主题色并调整文字为白色
                var accent = Application.Current.Resources.TryGetValue("SystemControlBackgroundAccentBrush", out var ac) ? ac as Brush : null;
                if (accent != null)
                {
                    StartStopBtn.Background = accent;
                    StartStopBtn.Foreground = new SolidColorBrush(Colors.White);
                }
            }
            else
            {
                ServerStatusText.Text = "服务器状态：已停止";
                ServerUrlText.Text = "";
                StartStopBtnText.Text = "启动";
                StartStopBtnIcon.Symbol = Windows.UI.Xaml.Controls.Symbol.Play;
                // 恢复默认样式
                StartStopBtn.ClearValue(Button.BackgroundProperty);
                StartStopBtn.ClearValue(Button.ForegroundProperty);
            }
        }
        private async Task<string> GetLocalIpAsync()
        {
            string ip = "127.0.0.1";
            try
            {
                var icp = NetworkInformation.GetInternetConnectionProfile();
                if (icp != null && icp.NetworkAdapter != null)
                {
                    var hostnames = await Task.Run(() => NetworkInformation.GetHostNames());
                    var ipHost = hostnames.FirstOrDefault(h =>
                        h.IPInformation != null &&
                        h.IPInformation.NetworkAdapter != null &&
                        h.IPInformation.NetworkAdapter.NetworkAdapterId == icp.NetworkAdapter.NetworkAdapterId &&
                        h.Type == HostNameType.Ipv4);
                    if (ipHost != null)
                        ip = ipHost.CanonicalName;
                }
            }
            catch { }
            return ip;
        }
        private void StartStopBtn_Click(object sender, RoutedEventArgs e)
        {
            if (_server == null || !_server.IsRunning)
            {
                _server = new SimpleHttpServer(_port, _fileList, _password);
                _server.Start();
            }
            else
            {
                _server.Stop();
            }
            UpdateServerStatus();
        }
        private async void OpenFolderBtn_Click(object sender, RoutedEventArgs e)
        {
            var folder = await FileHelper.GetTempFolderAsync();
            await Windows.System.Launcher.LaunchFolderAsync(folder);
        }
        private async void ClearTempBtn_Click(object sender, RoutedEventArgs e)
        {
            // show confirmation dialog
            var dialog = new ContentDialog()
            {
                Title = "确认清空临时文件",
                Content = "此操作将删除所有临时文件，且无法恢复。确定要继续吗？",
                PrimaryButtonText = "确定",
                CloseButtonText = "取消"
            };
            var result = await dialog.ShowAsync();
            if (result == ContentDialogResult.Primary)
            {
                await FileHelper.ClearTempFolderAsync();
                _fileList.Clear();
            }
        }
        private async void AddFileBtn_Click(object sender, RoutedEventArgs e)
        {
            var picker = new FileOpenPicker();
            picker.FileTypeFilter.Add("*");
            // allow picking multiple files
            var files = await picker.PickMultipleFilesAsync();
            if (files != null && files.Count > 0)
            {
                var folder = await FileHelper.GetTempFolderAsync();
                foreach (var file in files)
                {
                    try
                    {
                        var copy = await file.CopyAsync(folder, file.Name, NameCollisionOption.GenerateUniqueName);
                        var props = await copy.GetBasicPropertiesAsync();
                        var item = new FileItem
                        {
                            FileName = copy.Name,
                            FileSize = (long)props.Size,
                            UploadTime = DateTimeOffset.Now,
                            FilePath = copy.Path,
                            IsImage = copy.FileType.ToLower().Contains(".jpg") || copy.FileType.ToLower().Contains(".png") || copy.FileType.ToLower().Contains(".jpeg") || copy.FileType.ToLower().Contains(".gif") || copy.FileType.ToLower().Contains(".bmp")
                        };
                        _fileList.Add(item);
                    }
                    catch
                    {
                        // ignore individual file errors and continue with others
                    }
                }
            }
        }
        private void SettingsBtn_Click(object sender, RoutedEventArgs e)
        {
            Frame.Navigate(typeof(SettingsPage));
        }
        private async void SaveSelectedBtn_Click(object sender, RoutedEventArgs e)
        {
            var selected = FileListView.SelectedItems.Cast<FileItem>().ToList();
            if (!selected.Any()) return;
            var picker = new FolderPicker();
            picker.FileTypeFilter.Add("*");
            var folder = await picker.PickSingleFolderAsync();
            if (folder != null)
            {
                foreach (var file in selected)
                {
                    var src = await StorageFile.GetFileFromPathAsync(file.FilePath);
                    await src.CopyAsync(folder, file.FileName, NameCollisionOption.GenerateUniqueName);
                }
            }
        }
        private void DeleteSelectedBtn_Click(object sender, RoutedEventArgs e)
        {
            var selected = FileListView.SelectedItems.Cast<FileItem>().ToList();
            foreach (var file in selected)
            {
                if (_file_list_Contains(file)) _fileList.Remove(file);
            }
        }

        private bool _file_list_Contains(FileItem file) => _fileList.Contains(file);
    }
}
