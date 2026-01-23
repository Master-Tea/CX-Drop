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
using System.Runtime.InteropServices.WindowsRuntime;
using System.Reflection;
using ZXing;
using ZXing.Common;
using ZXing.Mobile;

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

                // non-image or failed to load image - pick icon to extension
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
        private async void StartStopBtn_Click(object sender, RoutedEventArgs e)
        {
            StartStopBtn.IsEnabled = false;
            try
            {
                if (_server == null || !_server.IsRunning)
                {
                    _server = new SimpleHttpServer(_port, _fileList, _password);
                    var ok = await _server.StartAsync();
                    if (!ok)
                    {
                        // 提示端口占用
                        var dlg = new ContentDialog { Title = "错误", Content = $"无法监听端口 {_port}，可能被占用，请尝试清除后台并重启应用程序后再试。", CloseButtonText = "确定" };
                        await dlg.ShowAsync();
                    }
                }
                else
                {
                    await _server.StopAsync();
                }
                UpdateServerStatus();
            }
            finally
            {
                StartStopBtn.IsEnabled = true;
            }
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
        private async void SettingsBtn_Click(object sender, RoutedEventArgs e)
        {
            // If server is running, prevent opening settings and show a warning dialog
            if (_server != null && _server.IsRunning)
            {
                var dlg = new ContentDialog
                {
                    Title = "提示",
                    Content = "请先关闭服务器，再启动设置页面。",
                    CloseButtonText = "确定"
                };
                await dlg.ShowAsync();
                return;
            }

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

        private async void QrButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var url = ServerUrlText.Text?.Trim();
                if (string.IsNullOrEmpty(url))
                {
                    var d = new ContentDialog { Title = "IP地址二维码 提示", Content = "请先运行服务器。", CloseButtonText = "确定" };
                    await d.ShowAsync();
                    return;
                }

                int size = 300;

                // Try several possible assembly names to locate ZXing QRCodeWriter and BarcodeFormat
                string[] asmNames = new[] { "zxing.portable", "zxing", "ZXing.Net", "ZXing", "ZXing.Net.Mobile", "zxing.core" };
                Type qrWriterType = null;
                Type barcodeFormatType = null;
                foreach (var asm in asmNames)
                {
                    try
                    {
                        qrWriterType = Type.GetType($"ZXing.QrCode.QRCodeWriter, {asm}", false, false)
                                     ?? Type.GetType($"ZXing.QrCode.QRCodeWriter,{asm}", false, false)
                                     ?? Type.GetType("ZXing.QrCode.QRCodeWriter", false, false);
                        barcodeFormatType = Type.GetType($"ZXing.BarcodeFormat, {asm}", false, false)
                                            ?? Type.GetType($"ZXing.BarcodeFormat,{asm}", false, false)
                                            ?? Type.GetType("ZXing.BarcodeFormat", false, false);
                    }
                    catch { qrWriterType = null; barcodeFormatType = null; }
                    if (qrWriterType != null && barcodeFormatType != null) break;
                }

                if (qrWriterType == null || barcodeFormatType == null)
                {
                    // diagnostics: try each candidate and report
                    var sb = new System.Text.StringBuilder();
                    sb.AppendLine("尝试定位 ZXing 类型，结果：");
                    foreach (var asm in asmNames)
                    {
                        bool q = false, f = false;
                        try
                        {
                            q = Type.GetType($"ZXing.QrCode.QRCodeWriter, {asm}", false, false) != null || Type.GetType("ZXing.QrCode.QRCodeWriter", false, false) != null;
                        }
                        catch { q = false; }
                        try
                        {
                            f = Type.GetType($"ZXing.BarcodeFormat, {asm}", false, false) != null || Type.GetType("ZXing.BarcodeFormat", false, false) != null;
                        }
                        catch { f = false; }
                        sb.AppendLine($"  {asm}: QRCodeWriter={q}, BarcodeFormat={f}");
                    }
                    sb.AppendLine();
                    sb.AppendLine("提示：请确认已安装 ZXing.Net.Mobile 及其依赖的 ZXing.Core/zxing.portable。推荐安装 zxing.portable 或 ZXing.Net 的核心包与 ZXing.Net.Mobile 一起使用。");

                    var dlg = new ContentDialog { Title = "ZXing 类型查找诊断", Content = new ScrollViewer { Content = new TextBlock { Text = sb.ToString(), TextWrapping = TextWrapping.Wrap }, Height = 300, Width = 600 }, CloseButtonText = "确定" };
                    await dlg.ShowAsync();

                    var d = new ContentDialog { Title = "错误", Content = "未能找到 ZXing 的二维码编码器类型。请查看诊断信息以确认安装的程序集。", CloseButtonText = "确定" };
                    await d.ShowAsync();
                    return;
                }

                var qrWriter = Activator.CreateInstance(qrWriterType);
                var enumVal = Enum.Parse(barcodeFormatType, "QR_CODE");

                // find encode method (string, BarcodeFormat, int, int)
                MethodInfo encodeMethod = qrWriterType.GetMethods().FirstOrDefault(m => m.Name.Equals("encode", StringComparison.OrdinalIgnoreCase) && m.GetParameters().Length == 4);
                if (encodeMethod == null)
                {
                    var d = new ContentDialog { Title = "错误", Content = "QR encoder encode 方法未找到。", CloseButtonText = "确定" };
                    await d.ShowAsync();
                    return;
                }

                object matrixObj = null;
                try
                {
                    matrixObj = encodeMethod.Invoke(qrWriter, new object[] { url, enumVal, size, size });
                }
                catch (TargetInvocationException tie)
                {
                    var inner = tie.InnerException?.ToString() ?? tie.ToString();
                    var d = new ContentDialog { Title = "错误", Content = "生成二维码时抛出异常：" + inner, CloseButtonText = "确定" };
                    await d.ShowAsync();
                    return;
                }

                if (matrixObj == null)
                {
                    var d = new ContentDialog { Title = "错误", Content = "生成二维码失败（BitMatrix 为空）。", CloseButtonText = "确定" };
                    await d.ShowAsync();
                    return;
                }

                var matrixType = matrixObj.GetType();
                var widthProp = matrixType.GetRuntimeProperty("Width");
                var heightProp = matrixType.GetRuntimeProperty("Height");
                int w = (int)(widthProp?.GetValue(matrixObj) ?? size);
                int h = (int)(heightProp?.GetValue(matrixObj) ?? size);

                MethodInfo getMethod = matrixType.GetMethod("get_Item", new Type[] { typeof(int), typeof(int) })
                                    ?? matrixType.GetMethods().FirstOrDefault(m => m.ReturnType == typeof(bool) && m.GetParameters().Length == 2);
                if (getMethod == null)
                {
                    var d = new ContentDialog { Title = "错误", Content = "无法读取 BitMatrix 内容（未找到索引器/方法）。", CloseButtonText = "确定" };
                    await d.ShowAsync();
                    return;
                }

                var pixels = new byte[w * h * 4];
                for (int y = 0; y < h; y++)
                {
                    for (int x = 0; x < w; x++)
                    {
                        bool bit = false;
                        try { bit = (bool)getMethod.Invoke(matrixObj, new object[] { x, y }); } catch { bit = false; }
                        int idx = (y * w + x) * 4;
                        if (bit)
                        {
                            pixels[idx] = 0; pixels[idx + 1] = 0; pixels[idx + 2] = 0; pixels[idx + 3] = 255;
                        }
                        else
                        {
                            pixels[idx] = 255; pixels[idx + 1] = 255; pixels[idx + 2] = 255; pixels[idx + 3] = 255;
                        }
                    }
                }

                var wb = new WriteableBitmap(w, h);
                using (var stream = wb.PixelBuffer.AsStream())
                {
                    await stream.WriteAsync(pixels, 0, pixels.Length);
                }

                var image = new Image { Source = wb, Width = size, Height = size };
                var dialog = new ContentDialog { Title = "IP 地址二维码", Content = image, PrimaryButtonText = "确定" };
                await dialog.ShowAsync();
            }
            catch (Exception ex)
            {
                var d = new ContentDialog { Title = "错误", Content = ex.ToString(), CloseButtonText = "确定" };
                await d.ShowAsync();
            }
        }
    }
}
