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
using System.Threading.Tasks;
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
using Windows.Storage.Search;
using Windows.Foundation;
using Windows.UI.Notifications;
using Windows.Data.Xml.Dom;
using Windows.UI.StartScreen;
using Windows.Networking; // added to reference HostNameType
using System.Text;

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

        // monitoring fields
        private StorageFolder _tempFolder;
        private StorageFileQueryResult _fileQuery;

        // suppression flag to avoid re-entrant selection-change handling
        private bool _suppressSelectionChange = false;

        public MainPage()
        {
            this.InitializeComponent();
            FileListView.ItemsSource = _fileList;
            FileListView.SelectionMode = ListViewSelectionMode.Multiple;
            _fileList.CollectionChanged += FileList_CollectionChanged;
            // ensure the SelectAll checkbox supports indeterminate state
            try { SelectAllCheckbox.IsThreeState = true; } catch { }
            // start loading icon files in background
            _ = LoadAvailableIconFilesAsync();
            LoadSettings();
            // load any existing files from temp folder into the in-app list
            _ = LoadTempFilesAsync();
            // start monitoring temp folder for real-time changes
            _ = StartMonitoringTempFolderAsync();
            UpdateServerStatus();
        }

        protected override async void OnNavigatedTo(Windows.UI.Xaml.Navigation.NavigationEventArgs e)
        {
            base.OnNavigatedTo(e);
            try
            {
                var param = e.Parameter as string;
                if (!string.IsNullOrEmpty(param) && param.IndexOf("launchAndStartServer", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    await StartServerAsync();
                }
            }
            catch { }
        }

        // Public helper to start server programmatically (used by tile activation)
        public async Task StartServerAsync()
        {
            try
            {
                if (_server == null || !_server.IsRunning)
                {
                    // ensure any UI state updates happen on UI thread
                    await Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Normal, () => { StartStopBtn.IsEnabled = false; });
                    _server = new SimpleHttpServer(_port, _fileList, _password);
                    var ok = await _server.StartAsync();
                    if (!ok)
                    {
                        var dlg = new ContentDialog { Title = "错误", Content = $"无法监听端口 {_port}，可能被占用，请尝试清除后台并重启应用程序后再试。", CloseButtonText = "确定" };
                        await dlg.ShowAsync();
                    }
                    await Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Normal, () => StartStopBtn.IsEnabled = true);
                    UpdateServerStatus();
                }
            }
            catch
            {
                try { await Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Normal, () => StartStopBtn.IsEnabled = true); } catch { }
            }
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

        // Load files that already exist in the app's temporary folder when the client starts.
        private async Task LoadTempFilesAsync()
        {
            try
            {
                var folder = await FileHelper.GetTempFolderAsync();
                var files = await folder.GetFilesAsync();
                if (files == null || files.Count == 0) return;
                foreach (var sf in files)
                {
                    try
                    {
                        var props = await sf.GetBasicPropertiesAsync();
                        var item = new FileItem
                        {
                            FileName = sf.Name,
                            FileSize = (long)props.Size,
                            UploadTime = sf.DateCreated,
                            FilePath = sf.Path,
                            IsImage = sf.FileType.ToLower().Contains(".jpg") || sf.FileType.ToLower().Contains(".png") || sf.FileType.ToLower().Contains(".jpeg") || sf.FileType.ToLower().Contains(".gif") || sf.FileType.ToLower().Contains(".bmp")
                        };
                        _fileList.Add(item);
                    }
                    catch
                    {
                        // ignore individual file errors
                    }
                }
            }
            catch
            {
                // ignore errors when accessing the folder
            }
        }

        // Start monitoring the temp folder for changes and keep _fileList synchronized.
        private async Task StartMonitoringTempFolderAsync()
        {
            try
            {
                _tempFolder = await FileHelper.GetTempFolderAsync();
                if (_tempFolder == null) return;
                // Use a file query result so we can subscribe to ContentsChanged
                _fileQuery = _tempFolder.CreateFileQuery();
                _fileQuery.ContentsChanged += FileQuery_ContentsChanged;
            }
            catch
            {
                // ignore monitoring errors
            }
        }

        private void StopMonitoringTempFolder()
        {
            try
            {
                if (_fileQuery != null)
                {
                    _fileQuery.ContentsChanged -= FileQuery_ContentsChanged;
                    _fileQuery = null;
                }
                _tempFolder = null;
            }
            catch
            {
                // ignore
            }
        }

        // Handler invoked when the contents of the temp folder change.
        private async void FileQuery_ContentsChanged(IStorageQueryResultBase sender, object args)
        {
            try
            {
                if (sender == null) return;

                // show sync animation
                await Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Normal, () =>
                {
                    try
                    {
                        var ring = this.FindName("SyncRing") as ProgressRing;
                        if (ring != null) { ring.Visibility = Visibility.Visible; ring.IsActive = true; }
                    }
                    catch { }
                });

                // get configured size limit (MB)
                var local = ApplicationData.Current.LocalSettings;
                long sizeLimitBytes = 100L * 1024 * 1024; // default 100 MB
                try
                {
                    if (local.Values.ContainsKey("SizeLimitMB") && long.TryParse(local.Values["SizeLimitMB"]?.ToString(), out var mb))
                    {
                        sizeLimitBytes = Math.Max(0, mb) * 1024 * 1024;
                    }
                }
                catch { }

                // fetch current files via the query result (works for changes)
                IReadOnlyList<StorageFile> files = null;
                try
                {
                    files = await _fileQuery.GetFilesAsync();
                }
                catch
                {
                    // fallback to folder enumeration
                    try { files = await _tempFolder.GetFilesAsync(); } catch { files = new List<StorageFile>(); }
                }
                if (files == null) files = new List<StorageFile>();

                // prepare lookup
                var currentPaths = new HashSet<string>(files.Select(f => f.Path), StringComparer.OrdinalIgnoreCase);

                // remove items that no longer exist
                await Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Normal, () =>
                {
                    var toRemove = _fileList.Where(fi => !currentPaths.Contains(fi.FilePath)).ToList();
                    foreach (var r in toRemove) _fileList.Remove(r);
                });

                // add new files
                foreach (var sf in files)
                {
                    var exists = _fileList.Any(fi => string.Equals(fi.FilePath, sf.Path, StringComparison.OrdinalIgnoreCase));
                    if (exists) continue;
                    try
                    {
                        var props = await sf.GetBasicPropertiesAsync();
                        // skip oversized files
                        if (props.Size > (ulong)sizeLimitBytes && sizeLimitBytes > 0)
                        {
                            // notify user about oversized file
                            _ = ShowToastAsync($"临时文件夹内发现过大文件：{sf.Name}，已忽略。请删除或调整大小上限。");
                            continue;
                        }
                        var item = new FileItem
                        {
                            FileName = sf.Name,
                            FileSize = (long)props.Size,
                            UploadTime = sf.DateCreated,
                            FilePath = sf.Path,
                            IsImage = sf.FileType.ToLower().Contains(".jpg") || sf.FileType.ToLower().Contains(".png") || sf.FileType.ToLower().Contains(".jpeg") || sf.FileType.ToLower().Contains(".gif") || sf.FileType.ToLower().Contains(".bmp")
                        };
                        await Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Normal, () => _fileList.Add(item));
                    }
                    catch
                    {
                        // ignore file-specific errors
                    }
                }

                // hide sync animation after small delay to allow UI to update
                await Task.Delay(600);
                await Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Normal, () =>
                {
                    try
                    {
                        var ring = this.FindName("SyncRing") as ProgressRing;
                        if (ring != null) { ring.IsActive = false; ring.Visibility = Visibility.Collapsed; }
                    }
                    catch { }
                });

                // update select-all checkbox state
                await Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Normal, UpdateSelectAllCheckboxState);

                // update secondary tile to reflect any changes
                await UpdateSecondaryTileAsync();
            }
            catch
            {
                // ignore monitoring handler errors
            }
        }

        public async Task UpdateSecondaryTileAsync()
        {
            try
            {
                var tileId = "CXDropSecondaryTile";

                // Ensure secondary tile exists and has logos for all sizes so user can pick small/medium/wide/large
                if (SecondaryTile.Exists(tileId))
                {
                    try
                    {
                        var existing = new SecondaryTile(tileId);
                        // assign logos from package assets (ensure these files exist in manifest)
                        try { existing.VisualElements.Square150x150Logo = new Uri("ms-appx:///Assets/Square150x150Logo.png"); } catch { }
                        try { existing.VisualElements.Wide310x150Logo = new Uri("ms-appx:///Assets/Wide310x150Logo.png"); } catch { }
                        try { existing.VisualElements.Square310x310Logo = new Uri("ms-appx:///Assets/LargeTile.png"); } catch { }
                        try { existing.VisualElements.Square71x71Logo = new Uri("ms-appx:///Assets/SmallTile.png"); } catch { }
                        // show app name on tiles to be safer for visibility
                        try { existing.VisualElements.ShowNameOnSquare150x150Logo = true; } catch { }
                        try { existing.VisualElements.ShowNameOnWide310x150Logo = true; } catch { }
                        try { existing.VisualElements.ShowNameOnSquare310x310Logo = true; } catch { }
                        // apply update
                        try { await existing.UpdateAsync(); } catch { }
                    }
                    catch { /* ignore failures updating visuals */ }
                }

                if (!SecondaryTile.Exists(tileId)) return;

                string statusText = (_server != null && _server.IsRunning) ? "运行中" : "已停止";
                int count = 0;
                await Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Normal, () => { count = _fileList?.Count ?? 0; });

                // get recent file names (most recent first)
                var recentFiles = _fileList.OrderByDescending(f => f.UploadTime).Select(f => f.FileName).ToList();

                // prepare header line
                var header = $"服务器：{statusText}  列表中有 {count} 个文件";

                // helper to escape xml
                string EscapeXml(string s) => string.IsNullOrEmpty(s) ? string.Empty : s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;").Replace("'", "&apos;");
                string Truncate(string s, int max)
                {
                    if (string.IsNullOrEmpty(s)) return string.Empty;
                    if (s.Length <= max) return s;
                    return s.Substring(0, Math.Max(0, max - 3)) + "...";
                }

                var updater = TileUpdateManager.CreateTileUpdaterForSecondaryTile(tileId);
                updater.EnableNotificationQueue(true);
                updater.Clear();
                // remove previously scheduled notifications
                try
                {
                    var scheduled = updater.GetScheduledTileNotifications();
                    foreach (var s in scheduled) updater.RemoveFromSchedule(s);
                }
                catch { }

                // read tile update frequency from settings (percent)
                int pct = 60;
                try
                {
                    var local = Windows.Storage.ApplicationData.Current.LocalSettings;
                    if (local.Values.ContainsKey("TileFreqPct")) int.TryParse(local.Values["TileFreqPct"]?.ToString(), out pct);
                }
                catch { }
                pct = Math.Max(10, Math.Min(200, pct)); // allow wider range but clamp

                // base interval in minutes, lower => faster flips; scheduled tile requires at least 1 minute interval
                double baseIntervalMinutes = 1.0; // 1 minute base
                double intervalMinutes = baseIntervalMinutes * (100.0 / pct);
                if (intervalMinutes < 1.0) intervalMinutes = 1.0; // minimum 1 minute

                if (recentFiles == null) recentFiles = new List<string>();

                // capacities per size
                const int capMedium = 2; // square150 pages
                const int capWide = 3;   // wide shows up to 3, no paging
                const int capLarge = 6;  // large shows up to 6, no paging (random when >6)

                if (recentFiles.Count == 0)
                {
                    // single immediate notification with header only
                    var xmlSingle = new StringBuilder();
                    xmlSingle.Append("<tile>");
                    xmlSingle.Append("<visual version='2'>");
                    xmlSingle.Append("<binding template='TileSquare150x150Text04'>");
                    xmlSingle.AppendFormat("<text id='1'>{0}</text>", EscapeXml(header));
                    xmlSingle.Append("</binding>");
                    xmlSingle.Append("<binding template='TileWide310x150Text09'>");
                    xmlSingle.AppendFormat("<text id='1'>{0}</text>", EscapeXml(header));
                    xmlSingle.Append("</binding>");
                    xmlSingle.Append("<binding template='TileSquare310x310TextList'>");
                    xmlSingle.AppendFormat("<text id='1'>{0}</text>", EscapeXml(header));
                    xmlSingle.Append("</binding>");
                    xmlSingle.Append("</visual>");
                    xmlSingle.Append("</tile>");
                    try { var doc = new XmlDocument(); doc.LoadXml(xmlSingle.ToString()); updater.Update(new TileNotification(doc)); } catch { }
                    return;
                }

                // Prepare wide (single set) - take first up to 3
                var wideNames = recentFiles.Take(capWide).Select(x => Truncate(x, 30)).ToList();

                // Prepare large (single set). If more than capLarge, choose random capLarge distinct files
                List<string> largeNames;
                if (recentFiles.Count <= capLarge)
                {
                    largeNames = recentFiles.Take(capLarge).Select(x => Truncate(x, 45)).ToList();
                }
                else
                {
                    // random sample of capLarge
                    var rnd = new Random();
                    var indices = Enumerable.Range(0, recentFiles.Count).OrderBy(_ => rnd.Next()).Take(capLarge).ToList();
                    largeNames = indices.Select(idx => Truncate(recentFiles[idx], 45)).ToList();
                }

                // Number of medium pages required: ceil(n/2)
                int slidesMedium = (recentFiles.Count + capMedium - 1) / capMedium;
                // Limit slides to reasonable number
                slidesMedium = Math.Min(slidesMedium, 12);

                // Schedule notifications for each medium page at intervals so medium tile flips
                // Use local time for scheduling (ScheduledTileNotification expects local delivery time)
                var now = DateTimeOffset.Now;
                for (int p = 0; p < slidesMedium; p++)
                {
                    var med = recentFiles.Skip(p * capMedium).Take(capMedium).Select(x => Truncate(x, 20)).ToList();

                    var xml = new StringBuilder();
                    xml.Append("<tile>");
                    xml.Append("<visual version='2'>");

                    // medium (square150) - header + up to 2 names (this changes per page)
                    xml.Append("<binding template='TileSquare150x150Text04'>");
                    xml.AppendFormat("<text id='1'>{0}</text>", EscapeXml(header));
                    for (int j = 0; j < med.Count; j++) xml.AppendFormat("<text id='{0}'>{1}</text>", j + 2, EscapeXml(med[j] ?? string.Empty));
                    xml.Append("</binding>");

                    // wide (wide310) - header + up to 3 names (fixed across pages)
                    xml.Append("<binding template='TileWide310x150Text09'>");
                    xml.AppendFormat("<text id='1'>{0}</text>", EscapeXml(header));
                    for (int j = 0; j < wideNames.Count; j++) xml.AppendFormat("<text id='{0}'>{1}</text>", j + 2, EscapeXml(wideNames[j] ?? string.Empty));
                    xml.Append("</binding>");

                    // large (square310) - header + up to 6 names (fixed across pages)
                    xml.Append("<binding template='TileSquare310x310TextList'>");
                    xml.AppendFormat("<text id='1'>{0}</text>", EscapeXml(header));
                    for (int j = 0; j < largeNames.Count; j++) xml.AppendFormat("<text id='{0}'>{1}</text>", j + 2, EscapeXml(largeNames[j] ?? string.Empty));
                    xml.Append("</binding>");

                    xml.Append("</visual>");
                    xml.Append("</tile>");

                    try
                    {
                        var doc = new XmlDocument();
                        doc.LoadXml(xml.ToString());
                        var scheduledTime = now.AddMinutes(p * intervalMinutes);
                        // ensure scheduled time is in the future and at least 1 minute ahead
                        if (scheduledTime <= DateTimeOffset.Now) scheduledTime = DateTimeOffset.Now.AddMinutes(1);
                        var scheduled = new ScheduledTileNotification(doc, scheduledTime);
                        // give each notification a unique ID so we can remove later if needed
                        scheduled.Id = "CXDropTilePage_" + p;
                        updater.AddToSchedule(scheduled);
                    }
                    catch { }
                }

                // Also push one immediate notification to ensure tile updates quickly
                try
                {
                    var firstMed = recentFiles.Take(capMedium).Select(x => Truncate(x, 20)).ToList();
                    var xmlNow = new StringBuilder();
                    xmlNow.Append("<tile>");
                    xmlNow.Append("<visual version='2'>");
                    xmlNow.Append("<binding template='TileSquare150x150Text04'>");
                    xmlNow.AppendFormat("<text id='1'>{0}</text>", EscapeXml(header));
                    for (int j = 0; j < firstMed.Count; j++) xmlNow.AppendFormat("<text id='{0}'>{1}</text>", j + 2, EscapeXml(firstMed[j] ?? string.Empty));
                    xmlNow.Append("</binding>");
                    xmlNow.Append("<binding template='TileWide310x150Text09'>");
                    xmlNow.AppendFormat("<text id='1'>{0}</text>", EscapeXml(header));
                    for (int j = 0; j < wideNames.Count; j++) xmlNow.AppendFormat("<text id='{0}'>{1}</text>", j + 2, EscapeXml(wideNames[j] ?? string.Empty));
                    xmlNow.Append("</binding>");
                    xmlNow.Append("<binding template='TileSquare310x310TextList'>");
                    xmlNow.AppendFormat("<text id='1'>{0}</text>", EscapeXml(header));
                    for (int j = 0; j < largeNames.Count; j++) xmlNow.AppendFormat("<text id='{0}'>{1}</text>", j + 2, EscapeXml(largeNames[j] ?? string.Empty));
                    xmlNow.Append("</binding>");
                    xmlNow.Append("</visual>");
                    xmlNow.Append("</tile>");

                    var docNow = new XmlDocument(); docNow.LoadXml(xmlNow.ToString());
                    updater.Update(new TileNotification(docNow));
                }
                catch { }
            }
            catch
            {
                // ignore tile update failures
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

            // update tile to reflect new file count
            await UpdateSecondaryTileAsync();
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
            keywords.AddRange(new[] { ext?.TrimStart('.') ?? "", "file", "document" });

            // search for the first icon filename that contains any keyword
            foreach (var kw in keywords.Where(k => !string.IsNullOrWhiteSpace(k)))
            {
                var found = _availableIconFiles.FirstOrDefault(f => f.Name.IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0 && f.Name.IndexOf("MediaPlayerFileExtension", StringComparison.OrdinalIgnoreCase) < 0);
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
                StartStopBtn.ClearValue(Button.BackgroundProperty);
                StartStopBtn.ClearValue(Button.ForegroundProperty);
            }

            // update secondary tile to reflect server status
            await UpdateSecondaryTileAsync();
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
            var files = await picker.PickMultipleFilesAsync();
            if (files != null && files.Count > 0)
            {
                var folder = await FileHelper.GetTempFolderAsync();
                var local = Windows.Storage.ApplicationData.Current.LocalSettings;
                long sizeLimitBytes = 100L * 1024 * 1024; // default 100 MB
                try
                {
                    if (local.Values.ContainsKey("SizeLimitMB") && long.TryParse(local.Values["SizeLimitMB"]?.ToString(), out var mb))
                    {
                        sizeLimitBytes = Math.Max(0, mb) * 1024 * 1024;
                    }
                }
                catch { }

                foreach (var file in files)
                {
                    try
                    {
                        var origProps = await file.GetBasicPropertiesAsync();
                        if (origProps != null && origProps.Size > (ulong)sizeLimitBytes && sizeLimitBytes > 0)
                        {
                            _ = ShowToastAsync($"文件 {file.Name} 超出大小上限（{sizeLimitBytes / (1024 * 1024)} MB），已忽略。");
                            continue;
                        }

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

        private async void RefreshBtn_Click(object sender, RoutedEventArgs e)
        {
            await RefreshFileListAsync();
        }

        private async Task RefreshFileListAsync()
        {
            try
            {
                await Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Normal, () =>
                {
                    try { SyncRing.Visibility = Visibility.Visible; SyncRing.IsActive = true; } catch { }
                });

                var folder = await FileHelper.GetTempFolderAsync();
                if (folder == null)
                {
                    await Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Normal, () => _fileList.Clear());
                    return;
                }

                var local = ApplicationData.Current.LocalSettings;
                long sizeLimitBytes = 100L * 1024 * 1024;
                try { if (local.Values.ContainsKey("SizeLimitMB") && long.TryParse(local.Values["SizeLimitMB"]?.ToString(), out var mb)) sizeLimitBytes = Math.Max(0, mb) * 1024 * 1024; } catch { }

                var files = await folder.GetFilesAsync();
                var currentPaths = new HashSet<string>(files.Select(f => f.Path), StringComparer.OrdinalIgnoreCase);

                await Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Normal, () =>
                {
                    var toRemove = _fileList.Where(fi => !currentPaths.Contains(fi.FilePath)).ToList();
                    foreach (var r in toRemove) _fileList.Remove(r);
                });

                foreach (var sf in files)
                {
                    var exists = _fileList.Any(fi => string.Equals(fi.FilePath, sf.Path, StringComparison.OrdinalIgnoreCase));
                    if (exists) continue;
                    try
                    {
                        var props = await sf.GetBasicPropertiesAsync();
                        if (props.Size > (ulong)sizeLimitBytes && sizeLimitBytes > 0)
                        {
                            _ = ShowToastAsync($"临时文件夹内发现过大文件：{sf.Name}，已忽略。请删除或调整大小上限。");
                            continue;
                        }
                        var item = new FileItem
                        {
                            FileName = sf.Name,
                            FileSize = (long)props.Size,
                            UploadTime = sf.DateCreated,
                            FilePath = sf.Path,
                            IsImage = sf.FileType.ToLower().Contains(".jpg") || sf.FileType.ToLower().Contains(".png") || sf.FileType.ToLower().Contains(".jpeg") || sf.FileType.ToLower().Contains(".gif") || sf.FileType.ToLower().Contains(".bmp")
                        };
                        await Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Normal, () => _fileList.Add(item));
                    }
                    catch { }
                }

                await Task.Delay(300);
            }
            catch { }
            finally
            {
                await Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Normal, () => { try { SyncRing.IsActive = false; SyncRing.Visibility = Visibility.Collapsed; } catch { } UpdateSelectAllCheckboxState(); });
                await UpdateSecondaryTileAsync();
            }
        }

        private void SelectAllCheckbox_Checked(object sender, RoutedEventArgs e)
        {
            if (_suppressSelectionChange) return;
            _suppressSelectionChange = true;
            try
            {
                // Ensure selection changes happen on UI thread
                var uiOp = Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Normal, () =>
                {
                    try
                    {
                        FileListView.SelectedItems.Clear();
                        // add existing items
                        foreach (var it in _fileList)
                        {
                            try { FileListView.SelectedItems.Add(it); } catch { }
                        }
                    }
                    catch { }
                });
                // continue after UI work completes
                uiOp.AsTask().ContinueWith(t =>
                {
                    _suppressSelectionChange = false;
                    var _ = Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Normal, UpdateSelectAllCheckboxState);
                });
            }
            catch
            {
                _suppressSelectionChange = false;
            }
        }

        private void SelectAllCheckbox_Unchecked(object sender, RoutedEventArgs e)
        {
            if (_suppressSelectionChange) return;
            _suppressSelectionChange = true;
            try
            {
                var uiOp = Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Normal, () =>
                {
                    try { FileListView.SelectedItems.Clear(); } catch { }
                });
                uiOp.AsTask().ContinueWith(t =>
                {
                    _suppressSelectionChange = false;
                    var __ = Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Normal, UpdateSelectAllCheckboxState);
                });
            }
            catch
            {
                _suppressSelectionChange = false;
            }
        }

        private void FileListView_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressSelectionChange) return;
            UpdateSelectAllCheckboxState();
        }

        private void UpdateSelectAllCheckboxState()
        {
            try
            {
                if (SelectAllCheckbox == null) return;
                var total = _fileList.Count;
                var sel = FileListView?.SelectedItems?.Count ?? 0;
                if (total == 0)
                {
                    // avoid triggering events while changing IsChecked
                    _suppressSelectionChange = true;
                    SelectAllCheckbox.IsEnabled = false;
                    SelectAllCheckbox.IsChecked = false;
                    _suppressSelectionChange = false;
                    return;
                }
                _suppressSelectionChange = true;
                SelectAllCheckbox.IsEnabled = true;
                if (sel == 0) SelectAllCheckbox.IsChecked = false;
                else if (sel == total) SelectAllCheckbox.IsChecked = true;
                else SelectAllCheckbox.IsChecked = null; // indeterminate
                _suppressSelectionChange = false;
            }
            catch { }
        }

        private async Task ShowToastAsync(string message)
        {
            try
            {
                string EscapeXml(string s) => string.IsNullOrEmpty(s) ? string.Empty : s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;").Replace("'", "&apos;");
                var toastXmlString = $"<toast><visual><binding template='ToastGeneric'><text>CX Drop 提示</text><text>{EscapeXml(message)}</text></binding></visual></toast>";
                var xml = new Windows.Data.Xml.Dom.XmlDocument();
                xml.LoadXml(toastXmlString);
                var toast = new Windows.UI.Notifications.ToastNotification(xml);
                var notifier = Windows.UI.Notifications.ToastNotificationManager.CreateToastNotifier();
                notifier.Show(toast);
            }
            catch { }
        }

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
