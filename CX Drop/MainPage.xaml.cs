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
using Windows.Networking.Sockets;
using Windows.Networking; // added to reference HostNameType
using System.Text;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Navigation;

namespace CX_Drop
{
    public sealed partial class MainPage : Page
    {
        private SimpleHttpServer _server;
        private ObservableCollection<FileItem> _fileList = new ObservableCollection<FileItem>();
        private int _port = 8080;
        private string _password = "";
        private bool _useIPv6 = false;
        private string _adapterType = "Auto";

        // cache available icon files from package
        private static List<StorageFile> _availableIconFiles;

        // monitoring fields
        private StorageFolder _tempFolder;
        private StorageFileQueryResult _fileQuery;

        // suppression flag to avoid re-entrant selection-change handling
        private bool _suppressSelectionChange = false;

        // scheduling fields
        private DispatcherTimer _schedulerTimer;
        private bool _scheduleOperationInProgress = false;
        private bool _autoScheduleEnabled = false;
        private TimeSpan _scheduleStart = TimeSpan.Zero;
        private TimeSpan _scheduleEnd = TimeSpan.Zero;

        // auto-stop fields
        private bool _autoStopEnabled = false;
        private int _autoStopMinutes = 0; // minutes after server start to auto-stop
        private DateTimeOffset? _serverStartTime = null;

        // keep a reference to the internal ScrollViewer to control scroll behavior
        private ScrollViewer _fileListScrollViewer = null;

        // debounce timer for tile updates
        private DispatcherTimer _tileDebounceTimer;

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

            // apply schedule settings from storage and start scheduler
            _ = ApplyScheduleSettingsFromStorage();

            UpdateServerStatus();

            // Refresh IPs when network changes (e.g., switching from wired to WiFi)
            NetworkInformation.NetworkStatusChanged += NetworkStatusChanged;

            // Push initial tile content so the primary tile shows dynamic content
            ScheduleTileUpdate();
        }

        protected override async void OnNavigatedTo(NavigationEventArgs e)
        {
            base.OnNavigatedTo(e);
            if (e.NavigationMode != NavigationMode.Back)
                return;

            StopMonitoringTempFolder();
            await Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Normal, () => _fileList.Clear());
            await LoadTempFilesAsync();
            await StartMonitoringTempFolderAsync();
        }

        // Apply schedule settings read from local settings and start scheduler timer
        public async Task ApplyScheduleSettingsFromStorage()
        {
            try
            {
                var local = ApplicationData.Current.LocalSettings;
                bool autoSched = false;
                TimeSpan st = TimeSpan.FromHours(8);
                TimeSpan et = TimeSpan.FromHours(22);
                bool autoStop = false;
                int stopVal = 0;
                string unit = "分钟";

                try { if (local.Values.ContainsKey("AutoSchedule")) bool.TryParse(local.Values["AutoSchedule"]?.ToString(), out autoSched); } catch { }
                try { if (local.Values.ContainsKey("AutoScheduleStart")) TimeSpan.TryParse(local.Values["AutoScheduleStart"]?.ToString(), out st); } catch { }
                try { if (local.Values.ContainsKey("AutoScheduleEnd")) TimeSpan.TryParse(local.Values["AutoScheduleEnd"]?.ToString(), out et); } catch { }
                try { if (local.Values.ContainsKey("AutoStopEnabled")) bool.TryParse(local.Values["AutoStopEnabled"]?.ToString(), out autoStop); } catch { }
                try { if (local.Values.ContainsKey("AutoStopValue")) int.TryParse(local.Values["AutoStopValue"]?.ToString(), out stopVal); } catch { }
                try { if (local.Values.ContainsKey("AutoStopUnit")) unit = local.Values["AutoStopUnit"]?.ToString() ?? unit; } catch { }

                _autoScheduleEnabled = autoSched;
                _scheduleStart = st;
                _scheduleEnd = et;
                _autoStopEnabled = autoStop;
                _autoStopMinutes = Math.Max(0, stopVal) * (unit == "小时" ? 60 : 1);

                // start or stop scheduler timer
                StartOrStopSchedulerTimer();

                // evaluate immediately to enforce current settings
                await EvaluateScheduleAsync();
            }
            catch { }
        }

        private void StartOrStopSchedulerTimer()
        {
            try
            {
                if (_schedulerTimer != null)
                {
                    _schedulerTimer.Stop();
                    _schedulerTimer.Tick -= SchedulerTimer_Tick;
                    _schedulerTimer = null;
                }

                // only create timer if either auto-schedule or auto-stop is enabled
                if (_autoScheduleEnabled || _autoStopEnabled)
                {
                    _schedulerTimer = new DispatcherTimer();
                    _schedulerTimer.Interval = TimeSpan.FromSeconds(30);
                    _schedulerTimer.Tick += SchedulerTimer_Tick;
                    _schedulerTimer.Start();
                }
            }
            catch { }
        }

        private async void SchedulerTimer_Tick(object sender, object e)
        {
            await EvaluateScheduleAsync();
        }

        private async Task EvaluateScheduleAsync()
        {
            if (_scheduleOperationInProgress) return;
            _scheduleOperationInProgress = true;
            try
            {
                // Auto-stop enforcement
                if (_autoStopEnabled && _server != null && _server.IsRunning && _serverStartTime.HasValue && _autoStopMinutes > 0)
                {
                    var elapsed = DateTimeOffset.Now - _serverStartTime.Value;
                    if (elapsed.TotalMinutes >= _autoStopMinutes)
                    {
                        _ = ShowToastAsync("服务器已达到自动关闭时长，正在停止...");
                        try { await StopServerAsync(); } catch { }
                        _scheduleOperationInProgress = false;
                        return;
                    }
                }

                // Auto-schedule enforcement
                if (_autoScheduleEnabled)
                {
                    var now = DateTime.Now.TimeOfDay;
                    bool inWindow;
                    if (_scheduleStart <= _scheduleEnd)
                    {
                        // normal window
                        inWindow = now >= _scheduleStart && now < _scheduleEnd;
                    }
                    else
                    {
                        // window wraps midnight
                        inWindow = now >= _scheduleStart || now < _scheduleEnd;
                    }

                    if (inWindow)
                    {
                        // If SettingsPage is currently open, do not auto-start the server even in the running window
                        bool settingsOpen = false;
                        try
                        {
                            if (Window.Current.Content is Frame frame && frame.Content is SettingsPage) settingsOpen = true;
                        }
                        catch { settingsOpen = false; }

                        // ensure server running (but skip auto-start when settings page is open)
                        if (_server == null || !_server.IsRunning)
                        {
                            if (!settingsOpen)
                            {
                                await StartServerAsync();
                                // record start time for auto-stop
                                _serverStartTime = DateTimeOffset.Now;
                            }
                        }
                    }
                    else
                    {
                        // ensure server stopped
                        if (_server != null && _server.IsRunning)
                        {
                            await StopServerAsync();
                        }
                    }
                }
            }
            catch { }
            finally { _scheduleOperationInProgress = false; }
        }

        // Public helper to stop server programmatically
        public async Task StopServerAsync()
        {
            try
            {
                if (_server != null && _server.IsRunning)
                {
                    await _server.StopAsync();
                }
            }
            catch { }
            finally
            {
                _serverStartTime = null;
                await Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Normal, UpdateServerStatus);
            }
        }

        // Modified StartServerAsync to record start time
        public async Task StartServerAsync()
        {
            try
            {
                if (_server == null || !_server.IsRunning)
                {
                    // ensure any UI state updates happen on UI thread
                    await Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Normal, () => { StartStopBtn.IsEnabled = false; });
                    _server = new SimpleHttpServer(_port, _fileList, _password, _useIPv6);
                    var ok = await _server.StartAsync();
                    if (ok)
                    {
                        _serverStartTime = DateTimeOffset.Now;
                    }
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
                            IsImage = sf.FileType.ToLower().Contains(".jpg") || sf.FileType.ToLower().Contains(".png") || sf.FileType.ToLower().Contains(".jpeg") || sf.FileType.ToLower().Contains(".gif") || sf.FileType.ToLower().Contains(".bmp"),
                            Sequence = ++_sequenceCounter
                        };
                        await Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Normal, () => _fileList.Add(item));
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
                            IsImage = sf.FileType.ToLower().Contains(".jpg") || sf.FileType.ToLower().Contains(".png") || sf.FileType.ToLower().Contains(".jpeg") || sf.FileType.ToLower().Contains(".gif") || sf.FileType.ToLower().Contains(".bmp"),
                            Sequence = ++_sequenceCounter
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
                ScheduleTileUpdate();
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
                // Check if dynamic tile is enabled
                bool tileEnabled = true;
                try
                {
                    var local = Windows.Storage.ApplicationData.Current.LocalSettings;
                    if (local.Values.ContainsKey("TileEnabled"))
                        bool.TryParse(local.Values["TileEnabled"]?.ToString(), out tileEnabled);
                }
                catch { }

                if (!tileEnabled)
                {
                    ClearTileContent();
                    return;
                }

                string statusText = (_server != null && _server.IsRunning) ? "运行中" : "已停止";
                int count = 0;
                long totalSize = 0;
                List<FileItem> sortedFiles = null;
                await Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Normal, () =>
                {
                    count = _fileList?.Count ?? 0;
                    totalSize = _fileList?.Sum(f => f.FileSize) ?? 0;
                    sortedFiles = _fileList?
                        .OrderByDescending(f => f.IsPinned)
                        .ThenByDescending(f => f.UploadTime)
                        .ToList() ?? new List<FileItem>();
                });

                var updater = TileUpdateManager.CreateTileUpdaterForApplication();
                updater.EnableNotificationQueue(true);
                updater.Clear();
                try
                {
                    var scheduled = updater.GetScheduledTileNotifications();
                    foreach (var s in scheduled) updater.RemoveFromSchedule(s);
                }
                catch { }

                // Update badge with file count
                try
                {
                    var badgeUpdater = BadgeUpdateManager.CreateBadgeUpdaterForApplication();
                    if (count > 0)
                    {
                        var badgeXml = BadgeUpdateManager.GetTemplateContent(BadgeTemplateType.BadgeNumber);
                        var badgeElement = badgeXml.GetElementsByTagName("badge")[0] as XmlElement;
                        badgeElement.SetAttribute("value", count.ToString());
                        badgeUpdater.Update(new BadgeNotification(badgeXml));
                    }
                    else
                    {
                        badgeUpdater.Clear();
                    }
                }
                catch { }

                // Read tile update frequency from settings
                int pct = 60;
                try
                {
                    var local = Windows.Storage.ApplicationData.Current.LocalSettings;
                    if (local.Values.ContainsKey("TileFreqPct")) int.TryParse(local.Values["TileFreqPct"]?.ToString(), out pct);
                }
                catch { }
                pct = Math.Max(10, Math.Min(200, pct));
                double intervalMinutes = Math.Max(1.0, 1.0 * (100.0 / pct));

                if (sortedFiles == null) sortedFiles = new List<FileItem>();

                const int capMedium = 2;
                const int capWide = 3;
                const int capLarge = 3;

                if (sortedFiles.Count == 0)
                {
                    var xmlEmpty = BuildTileXml(statusText, count, 0,
                        new List<FileItem>(), new List<FileItem>(), new List<FileItem>());
                    try { var doc = new XmlDocument(); doc.LoadXml(xmlEmpty); updater.Update(new TileNotification(doc)); } catch { }
                    return;
                }

                int totalPages = (sortedFiles.Count + capMedium - 1) / capMedium;
                totalPages = Math.Min(totalPages, 12);

                var now = DateTimeOffset.Now;
                for (int p = 0; p < totalPages; p++)
                {
                    var medItems = sortedFiles.Skip(p * capMedium).Take(capMedium).ToList();
                    var wideItems = sortedFiles.Skip(p * capWide).Take(capWide).ToList();
                    var largeItems = sortedFiles.Skip(p * capLarge).Take(capLarge).ToList();

                    var xml = BuildTileXml(statusText, count, totalSize, medItems, wideItems, largeItems);

                    try
                    {
                        var doc = new XmlDocument();
                        doc.LoadXml(xml);
                        var scheduledTime = now.AddMinutes(p * intervalMinutes);
                        if (scheduledTime <= DateTimeOffset.Now) scheduledTime = DateTimeOffset.Now.AddMinutes(1);
                        var scheduled = new ScheduledTileNotification(doc, scheduledTime);
                        scheduled.Id = "CXDropTilePage_" + p;
                        updater.AddToSchedule(scheduled);
                    }
                    catch { }
                }

                // Push immediate notification for page 0
                try
                {
                    var firstMed = sortedFiles.Take(capMedium).ToList();
                    var firstWide = sortedFiles.Take(capWide).ToList();
                    var firstLarge = sortedFiles.Take(capLarge).ToList();
                    var xmlNow = BuildTileXml(statusText, count, totalSize, firstMed, firstWide, firstLarge);
                    var docNow = new XmlDocument(); docNow.LoadXml(xmlNow);
                    updater.Update(new TileNotification(docNow));
                }
                catch { }
            }
            catch
            {
                // ignore tile update failures
            }
        }

        private string BuildTileXml(string statusText, int count, long totalSize, List<FileItem> medItems, List<FileItem> wideItems, List<FileItem> largeItems)
        {
            string EscapeXml(string s) => string.IsNullOrEmpty(s) ? string.Empty : s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;").Replace("'", "&apos;");
            string Truncate(string s, int max)
            {
                if (string.IsNullOrEmpty(s)) return string.Empty;
                if (s.Length <= max) return s;
                return s.Substring(0, Math.Max(0, max - 3)) + "...";
            }
            string FormatSize(long bytes)
            {
                if (bytes < 1024) return $"{bytes} B";
                if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
                if (bytes < 1024L * 1024 * 1024) return $"{bytes / 1024.0 / 1024.0:F1} MB";
                return $"{bytes / 1024.0 / 1024.0 / 1024.0:F2} GB";
            }

            var xml = new StringBuilder();
            xml.Append("<tile><visual version='2'>");

            // TileSmall - file count badge
            xml.Append("<binding template='TileSmall' branding='none'>");
            xml.AppendFormat("<text hint-style='titleNumeral' hint-align='center'>{0}</text>", count);
            xml.Append("<text hint-style='captionSubtle' hint-align='center'>个文件</text>");
            xml.Append("</binding>");

            // TileMedium - header + file names
            xml.Append("<binding template='TileMedium' branding='name'>");
            xml.Append("<text hint-style='subtitle'>CX Drop</text>");
            xml.AppendFormat("<text hint-style='captionSubtle'>{0} · {1}个文件</text>", EscapeXml(statusText), count);
            foreach (var f in medItems)
                xml.AppendFormat("<text hint-style='body'>{0}</text>", EscapeXml(Truncate(f.FileName, 20)));
            xml.Append("</binding>");

            // TileWide - two-column: status left, files right
            xml.Append("<binding template='TileWide' branding='none'>");
            xml.Append("<group><subgroup hint-weight='35'>");
            xml.Append("<text hint-style='base' hint-align='left'>CX Drop</text>");
            xml.AppendFormat("<text hint-style='captionSubtle' hint-wrap='false'>{0}</text>", EscapeXml(statusText));
            xml.AppendFormat("<text hint-style='titleNumeral'>{0}</text>", count);
            xml.Append("<text hint-style='captionSubtle'>个文件</text>");
            xml.Append("</subgroup><subgroup hint-weight='65'>");
            foreach (var f in wideItems)
                xml.AppendFormat("<text hint-style='body'>{0}</text>", EscapeXml(Truncate(f.FileName, 30)));
            if (wideItems.Count == 0)
                xml.Append("<text hint-style='body'>-</text>");
            xml.Append("</subgroup></group>");
            xml.Append("</binding>");

            // TileLarge - two-column: status left, files+sizes right
            xml.Append("<binding template='TileLarge' branding='none'>");
            xml.Append("<group><subgroup hint-weight='40'>");
            xml.Append("<text hint-style='base' hint-align='left'>CX Drop</text>");
            xml.AppendFormat("<text hint-style='captionSubtle' hint-wrap='false'>{0}</text>", EscapeXml(statusText));
            xml.AppendFormat("<text hint-style='titleNumeral'>{0}</text>", count);
            xml.Append("<text hint-style='captionSubtle'>个文件</text>");
            xml.AppendFormat("<text hint-style='captionSubtle'>总大小 {0}</text>", EscapeXml(FormatSize(totalSize)));
            xml.Append("</subgroup><subgroup hint-weight='60'>");
            foreach (var f in largeItems)
            {
                xml.AppendFormat("<text hint-style='body'>{0}</text>", EscapeXml(Truncate(f.FileName, 35)));
                xml.AppendFormat("<text hint-style='captionSubtle'>{0}</text>", EscapeXml(FormatSize(f.FileSize)));
            }
            if (largeItems.Count == 0)
                xml.Append("<text hint-style='body'>-</text>");
            xml.Append("</subgroup></group>");
            xml.Append("</binding>");

            xml.Append("</visual></tile>");
            return xml.ToString();
        }

        private void ScheduleTileUpdate()
        {
            try
            {
                if (_tileDebounceTimer == null)
                {
                    _tileDebounceTimer = new DispatcherTimer();
                    _tileDebounceTimer.Interval = TimeSpan.FromSeconds(2);
                    _tileDebounceTimer.Tick += async (s, e) =>
                    {
                        _tileDebounceTimer.Stop();
                        await UpdateSecondaryTileAsync();
                    };
                }
                _tileDebounceTimer.Stop();
                _tileDebounceTimer.Start();
            }
            catch
            {
                var _ = UpdateSecondaryTileAsync();
            }
        }

        public void ClearTileContent()
        {
            try
            {
                var updater = TileUpdateManager.CreateTileUpdaterForApplication();
                updater.Clear();
                try
                {
                    var scheduled = updater.GetScheduledTileNotifications();
                    foreach (var s in scheduled) updater.RemoveFromSchedule(s);
                }
                catch { }

                // Clear badge
                try
                {
                    var badgeUpdater = BadgeUpdateManager.CreateBadgeUpdaterForApplication();
                    badgeUpdater.Clear();
                }
                catch { }
            }
            catch { }
        }

        private async void FileList_CollectionChanged(object sender, NotifyCollectionChangedEventArgs e)
        {
            if (e.NewItems != null)
            {
                foreach (var obj in e.NewItems)
                {
                    if (obj is FileItem fi)
                    {
                        await SetIconForItemAsync(fi);
                    }
                }
            }

            // Update visuals on UI thread
            await Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Normal, () => UpdatePinnedVisuals());

            // update tile to reflect new file count
            ScheduleTileUpdate();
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
            _useIPv6 = (local.Values["IPMode"]?.ToString() ?? "IPv4") == "IPv6";
            _adapterType = (local.Values["AdapterType"] ?? "Auto").ToString();
        }

        private async void UpdateServerStatus()
        {
            if (_server != null && _server.IsRunning)
            {
                ServerStatusText.Text = "服务器状态：运行中";
                var ip = await GetLocalIpAsync();
                ServerUrlText.Text = _useIPv6 ? $"http://[{FormatIpv6(ip)}]:{_port}" : $"http://{ip}:{_port}";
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

        private static string FormatIpv6(string ip)
        {
            // URL-encode the scope ID (e.g. fe80::1%12 -> fe80::1%2512)
            return ip.Contains("%") ? ip.Replace("%", "%25") : ip;
        }

        private uint? GetTargetIanaInterfaceType()
        {
            switch (_adapterType)
            {
                case "Ethernet": return 6;
                case "WiFi": return 71;
                case "MobileHotspot": return 243;
                default: return null; // Auto - no filter
            }
        }

        private async Task<string> GetLocalIpAsync()
        {
            try
            {
                var targetType = _useIPv6 ? HostNameType.Ipv6 : HostNameType.Ipv4;
                uint? targetIana = GetTargetIanaInterfaceType();
                var hostnames = await Task.Run(() => NetworkInformation.GetHostNames());

                // Priority order for Auto mode: Ethernet(6) > WiFi(71) > MobileHotspot(243) > any
                uint[] priorityOrder = { 6, 71, 243 };
                var candidates = new List<string>();

                foreach (var h in hostnames)
                {
                    if (h.Type != targetType) continue;
                    var ip = h.CanonicalName;
                    if (_useIPv6 && ip == "::1") continue;
                    if (!_useIPv6 && ip.StartsWith("127.")) continue;

                    // Only require NetworkAdapter when filtering by a specific type
                    if (targetIana.HasValue)
                    {
                        var na = h.IPInformation?.NetworkAdapter;
                        if (na == null) continue;
                        if (na.IanaInterfaceType != targetIana.Value) continue;
                    }

                    candidates.Add(ip);
                }

                candidates = candidates.Distinct().ToList();
                if (candidates.Count > 0)
                {
                    // Auto mode: prefer Ethernet > WiFi > MobileHotspot by IANA type
                    if (!targetIana.HasValue)
                    {
                        foreach (var pri in priorityOrder)
                        {
                            foreach (var h in hostnames)
                            {
                                if (h.Type != targetType) continue;
                                var ip = h.CanonicalName;
                                if ((_useIPv6 && ip == "::1") || (!_useIPv6 && ip.StartsWith("127."))) continue;
                                var na = h.IPInformation?.NetworkAdapter;
                                if (na == null) continue;
                                if (na.IanaInterfaceType == pri) return ip;
                            }
                        }
                    }
                    return candidates[0];
                }

                // Fallback: DNS resolve local hostname
                try
                {
                    var domainHosts = NetworkInformation.GetHostNames();
                    var localName = domainHosts.FirstOrDefault(h => h.Type == HostNameType.DomainName) ?? new HostName("localhost");
                    if (localName != null)
                    {
                        var eps = await DatagramSocket.GetEndpointPairsAsync(localName, "0");
                        foreach (var ep in eps)
                        {
                            var host = ep.RemoteHostName;
                            if (host == null) continue;
                            if (_useIPv6 && host.Type == HostNameType.Ipv6 && host.CanonicalName != "::1")
                                return host.CanonicalName;
                            if (!_useIPv6 && host.Type == HostNameType.Ipv4 && !host.CanonicalName.StartsWith("127."))
                                return host.CanonicalName;
                        }
                    }
                }
                catch { }
            }
            catch { }

            return _useIPv6 ? "::1" : "127.0.0.1";
        }

        private void NetworkStatusChanged(object sender)
        {
            _ = Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Normal, UpdateServerStatus);
        }

        private async void StartStopBtn_Click(object sender, RoutedEventArgs e)
        {
            StartStopBtn.IsEnabled = false;
            try
            {
                if (_server == null || !_server.IsRunning)
                {
                    _server = new SimpleHttpServer(_port, _fileList, _password, _useIPv6);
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
                            IsImage = copy.FileType.ToLower().Contains(".jpg") || copy.FileType.ToLower().Contains(".png") || copy.FileType.ToLower().Contains(".jpeg") || copy.FileType.ToLower().Contains(".gif") || copy.FileType.ToLower().Contains(".bmp"),
                            Sequence = ++_sequenceCounter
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
                            IsImage = sf.FileType.ToLower().Contains(".jpg") || sf.FileType.ToLower().Contains(".png") || sf.FileType.ToLower().Contains(".jpeg") || sf.FileType.ToLower().Contains(".gif") || sf.FileType.ToLower().Contains(".bmp"),
                            Sequence = ++_sequenceCounter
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
                ScheduleTileUpdate();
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
            await Task.CompletedTask;
        }

        private async void CopyIpButton_Click(object sender, RoutedEventArgs e)
        {
            var url = ServerUrlText.Text?.Trim();
            if (string.IsNullOrEmpty(url))
            {
                var d = new ContentDialog { Title = "复制IP地址", Content = "请先运行服务器。", CloseButtonText = "确定" };
                await d.ShowAsync();
                return;
            }
            var pkg = new Windows.ApplicationModel.DataTransfer.DataPackage();
            pkg.SetText(url);
            Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(pkg);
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

        // Update pinned visuals for all list items (apply accent background for pinned)
        private void UpdatePinnedVisuals()
        {
            try
            {
                var accent = Application.Current.Resources.TryGetValue("SystemControlBackgroundAccentBrush", out var ac) ? ac as SolidColorBrush : null;
                foreach (var it in _fileList)
                {
                    try
                    {
                        var container = GetContainerForItem(it);
                        if (container != null)
                        {
                            if (it.IsPinned && accent != null)
                            {
                                container.Background = accent;
                                container.Foreground = new SolidColorBrush(Windows.UI.Colors.White);
                            }
                            else
                            {
                                container.ClearValue(Control.BackgroundProperty);
                                container.ClearValue(Control.ForegroundProperty);
                            }
                        }
                    }
                    catch { }
                }
            }
            catch { }
        }

        // Simplify PinFile_Click to delegate to TogglePinForItem
        private void PinFile_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var mfi = sender as MenuFlyoutItem;
                if (mfi == null) return;
                var container = mfi.CommandParameter as FileItem;
                if (container == null)
                {
                    var parent = mfi?.Parent as MenuFlyout;
                    if (parent != null)
                    {
                        var target = parent.Target as FrameworkElement;
                        if (target != null) container = target.DataContext as FileItem;
                    }
                }
                if (container == null) return;
                TogglePinForItem(container);
            }
            catch { }
        }

        // Remove duplicate/older async TogglePinForItem (the other definition was deleted) and keep this consolidated implementation
        private void TogglePinForItem(FileItem item)
        {
            try
            {
                if (item == null) return;

                if (!item.IsPinned)
                {
                    item.IsPinned = true;
                    item.PinTime = DateTimeOffset.Now;
                }
                else
                {
                    item.IsPinned = false;
                    item.PinTime = null;
                }

                // Reorder: pinned by PinTime desc, then unpinned by original Sequence asc
                var pinned = _fileList.Where(f => f.IsPinned).OrderByDescending(f => f.PinTime ?? DateTimeOffset.MinValue).ToList();
                var unpinned = _fileList.Where(f => !f.IsPinned).OrderBy(f => f.Sequence).ToList();

                var selected = FileListView.SelectedItems.Cast<FileItem>().ToList();
                _fileList.CollectionChanged -= FileList_CollectionChanged;
                try
                {
                    _fileList.Clear();
                    foreach (var p in pinned) _fileList.Add(p);
                    foreach (var u in unpinned) _fileList.Add(u);
                }
                finally { _fileList.CollectionChanged += FileList_CollectionChanged; }

                // restore selection
                try
                {
                    FileListView.SelectedItems.Clear();
                    foreach (var s in selected) FileListView.SelectedItems.Add(s);
                }
                catch { }

                // update visuals for pinned state
                UpdatePinnedVisuals();

                ScheduleTileUpdate();
            }
            catch { }
        }

        // Ensure RightTapped and Holding handlers exist (wired from XAML)
        private void FileListView_RightTapped(object sender, RightTappedRoutedEventArgs e)
        {
            try
            {
                var elem = (e.OriginalSource as FrameworkElement);
                while (elem != null && !(elem.DataContext is FileItem)) elem = elem.Parent as FrameworkElement;
                if (elem == null) return;
                var item = elem.DataContext as FileItem;
                if (item == null) return;
                ShowPinFlyoutForElement(elem, item);
            }
            catch { }
        }

        private void FileListView_Holding(object sender, HoldingRoutedEventArgs e)
        {
            try
            {
                var elem = (e.OriginalSource as FrameworkElement);
                while (elem != null && !(elem.DataContext is FileItem)) elem = elem.Parent as FrameworkElement;
                if (elem == null) return;
                var item = elem.DataContext as FileItem;
                if (item == null) return;
                ShowPinFlyoutForElement(elem, item);
            }
            catch { }
        }

        // Add helper to get ListViewItem container for a FileItem
        private ListViewItem GetContainerForItem(FileItem item)
        {
            try
            {
                return (ListViewItem)FileListView.ContainerFromItem(item);
            }
            catch { return null; }
        }

        // When adding items, assign increasing sequence
        private long _sequenceCounter = 0;

        // Show flyout with correct label based on pinned state
        private void ShowPinFlyoutForElement(FrameworkElement elem, FileItem item)
        {
            try
            {
                var flyout = new MenuFlyout();

                // Pin/Unpin with glyph icon (Segoe MDL2 Assets U+E718)
                var miPin = new MenuFlyoutItem { Text = item.IsPinned ? "取消固定" : "固定该文件" };
                miPin.CommandParameter = item;
                miPin.Click += (ss, ee) => { TogglePinForItem(item); };
                miPin.Icon = new FontIcon { Glyph = "\uE718", FontFamily = new Windows.UI.Xaml.Media.FontFamily("Segoe MDL2 Assets") };
                flyout.Items.Add(miPin);

                // Save single file with save symbol
                var miSave = new MenuFlyoutItem { Text = "保存该文件" };
                miSave.CommandParameter = item;
                miSave.Click += async (ss, ee) => { await SaveSingleFileAsync(item); };
                miSave.Icon = new SymbolIcon(Symbol.Save);
                flyout.Items.Add(miSave);

                // Delete single file with delete symbol
                var miDel = new MenuFlyoutItem { Text = "删除该文件" };
                miDel.CommandParameter = item;
                miDel.Click += async (ss, ee) => { await DeleteSingleFileAsync(item); };
                miDel.Icon = new SymbolIcon(Symbol.Delete);
                flyout.Items.Add(miDel);

                flyout.ShowAt(elem);
            }
            catch { }
        }

        // Save a single file to user-selected folder
        private async Task SaveSingleFileAsync(FileItem item)
        {
            try
            {
                if (item == null) return;
                var picker = new FolderPicker();
                picker.FileTypeFilter.Add("*");
                var folder = await picker.PickSingleFolderAsync();
                if (folder == null) return;
                try
                {
                    var src = await StorageFile.GetFileFromPathAsync(item.FilePath);
                    await src.CopyAsync(folder, item.FileName, NameCollisionOption.GenerateUniqueName);
                    await ShowToastAsync($"已保存：{item.FileName}");
                }
                catch
                {
                    try { await ShowToastAsync($"保存文件 {item.FileName} 时出错。"); } catch { }
                }
            }
            catch { }
        }

        // Delete a single file from list and disk (with confirmation)
        private async Task DeleteSingleFileAsync(FileItem item)
        {
            try
            {
                if (item == null) return;

                var dlg = new ContentDialog
                {
                    Title = "确认删除",
                    Content = $"确定要删除文件 '{item.FileName}' 吗？此操作将从临时文件夹中删除该文件。",
                    PrimaryButtonText = "删除",
                    CloseButtonText = "取消"
                };
                var res = await dlg.ShowAsync();
                if (res != ContentDialogResult.Primary) return;

                // remove from collection if present
                try
                {
                    if (_file_list_Contains(item)) _fileList.Remove(item);
                }
                catch { }

                // try to delete underlying storage file
                try
                {
                    var sf = await StorageFile.GetFileFromPathAsync(item.FilePath);
                    if (sf != null) await sf.DeleteAsync();
                    await ShowToastAsync($"已删除：{item.FileName}");
                }
                catch { try { await ShowToastAsync($"删除文件 {item.FileName} 时出错。"); } catch { } }

                // update UI state
                try { UpdateSelectAllCheckboxState(); } catch { }
                try { UpdatePinnedVisuals(); } catch { }
                try { ScheduleTileUpdate(); } catch { }
            }
            catch { }
        }

        // attempt to speed up mouse wheel scrolling by handling PointerWheelChanged and using ChangeView
        private void FileListView_Loaded(object sender, RoutedEventArgs e)
        {
            try
            {
                if (_fileListScrollViewer != null) return;
                _fileListScrollViewer = FindDescendantScrollViewer(FileListView);
                if (_fileListScrollViewer != null)
                {
                    // disable built-in inertia to make scroll more 'direct' when using mouse wheel
                    try { _fileListScrollViewer.IsScrollInertiaEnabled = false; } catch { }
                }
            }
            catch { }
        }

        private void FileListView_PointerWheelChanged(object sender, Windows.UI.Xaml.Input.PointerRoutedEventArgs e)
        {
            try
            {
                if (_fileListScrollViewer == null) _fileListScrollViewer = FindDescendantScrollViewer(FileListView);
                if (_fileListScrollViewer == null) return;

                // get wheel delta (Windows uses MouseWheelDelta)
                var props = e.GetCurrentPoint(null).Properties;
                int delta = props.MouseWheelDelta; // positive for up, negative for down

                // adjust multiplier to make scrolling faster
                double multiplier = 2.5; // increase from default to make it more responsive

                // compute new offset
                double current = _fileListScrollViewer.VerticalOffset;
                double newOffset = current - (delta / 120.0) * 48.0 * multiplier; // 48 pixels per notch base

                // clamp
                if (newOffset < 0) newOffset = 0;
                if (newOffset > _fileListScrollViewer.ScrollableHeight) newOffset = _fileListScrollViewer.ScrollableHeight;

                // perform immediate change without animation
                _fileListScrollViewer.ChangeView(null, newOffset, null, disableAnimation: true);

                e.Handled = true;
            }
            catch { }
        }

        private ScrollViewer FindDescendantScrollViewer(DependencyObject root)
        {
            if (root == null) return null;
            int count = Windows.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < count; i++)
            {
                var child = Windows.UI.Xaml.Media.VisualTreeHelper.GetChild(root, i);
                if (child is ScrollViewer sv) return sv;
                var res = FindDescendantScrollViewer(child);
                if (res != null) return res;
            }
            return null;
        }
    }
}
