using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CX_Drop.Helpers;
using CX_Drop.Models;
using CX_Drop.Nearby;
using Windows.ApplicationModel;
using Windows.ApplicationModel.DataTransfer;
using Windows.Networking.Sockets;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.UI.Core;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;

namespace CX_Drop
{
    public sealed partial class NearbyView : UserControl
    {
        private readonly ObservableCollection<NearbyPeer> _peers = new ObservableCollection<NearbyPeer>();
        private readonly Dictionary<NearbyPeer, DateTime> _seen = new Dictionary<NearbyPeer, DateTime>();
        private readonly DispatcherTimer _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(8) };
        private readonly CoreDispatcher _viewDispatcher;
        private NearbyNetwork _network;
        private DataTransferManager _manager;
        private PendingFileQueue _pending = new PendingFileQueue();
        private IReadOnlyList<StorageFile> _selected => _pending.Files;
        private IReadOnlyList<StorageFile> _sharing;
        private ReceivedBatch _received;
        private CancellationTokenSource _operation;
        private TaskCompletionSource<bool> _decision;
        private readonly IncomingShareToast _incomingToast = new IncomingShareToast();

        private void ClearDecision()
        {
            var pending = _decision;
            _decision = null;
            _incomingToast.Dismiss();
            pending?.TrySetResult(false);
        }
        private bool _active;
        private bool _picking;
        private bool _starting;
        private int _generation;
        internal event Action MenuRequested;
        internal event Action HeaderChanged;
        internal string ModeName => ModeTitle.Text;
        internal bool CanConfigure => _active && !_shareTarget && ReadyPanel.IsHitTestVisible && !Discovering && _operation == null;
        private MenuFlyout _deviceMenu;
        internal void ShowSettings(FrameworkElement anchor)
        {
            if (!CanConfigure || _deviceMenu != null) return;
            try
            {
                // Use the visible header in this window. The system share target
                // has its own chooser and never needs to construct this flyout.
                var menu = new MenuFlyout();
                var devices = new MenuFlyoutItem { Text = "附近设备" };
                var other = new MenuFlyoutItem { Text = "其他设备" };
                devices.Click += (s, e) => SelectDeviceMode(false);
                other.Click += (s, e) => SelectDeviceMode(true);
                menu.Items.Add(devices);
                menu.Items.Add(other);
                menu.Closed += (s, e) => { if (_deviceMenu == s) _deviceMenu = null; };
                _deviceMenu = menu;
                menu.ShowAt(anchor);
            }
            catch (Exception)
            {
                _deviceMenu = null;
                StatusText.Text = "请关闭当前菜单后重试。";
            }
        }

        private void HideDeviceMenu()
        {
            var menu = _deviceMenu;
            _deviceMenu = null;
            if (menu != null) TransferCleanup.Try(menu.Hide);
        }
        internal event Action ViewFilesRequested;
        internal event Action SharedFilesSent;
        internal bool Transferring => _operation != null;
        private bool _shareTarget;
        private readonly bool _canOpenNearShareSettings = SupportsNearShareSettings();
        private string _displayName = TransferName.App;
        internal Func<bool> BrowserRunning;

        public NearbyView()
        {
            InitializeComponent();
            _viewDispatcher = Dispatcher;
            SizeChanged += (s, e) => SetViewport(e.NewSize.Width, e.NewSize.Height);
            PeerList.ItemsSource = _peers;
            StatusText.RegisterPropertyChangedCallback(TextBlock.TextProperty, (s, p) =>
                StatusPanel.Visibility = Show(!string.IsNullOrEmpty(StatusText.Text)));
            ConnectionMode.SelectionChanged += ModeChanged;
            Directions.SelectionChanged += (s, e) =>
            {
                if (!_active || e.OriginalSource != Directions) return;
                StatusText.Text = "";
                LastBatchPanel.Visibility = Visibility.Collapsed;
                RefreshActions();
            };
            _timer.Tick += Tick;
            Unloaded += (s, e) => Close();
        }

        internal async Task OpenAsync(IReadOnlyList<FileItem> selected, IReadOnlyList<StorageFile> shared = null,
            PendingFileQueue pending = null, bool otherDevices = false)
        {
            if (_active) return;
            _shareTarget = shared != null;
            _pending = _shareTarget ? new PendingFileQueue() : pending ?? new PendingFileQueue();
            ShareHeader.Visibility = Show(_shareTarget);
            _android = QuickShare.AndroidOptions.Load();
            _otherDevices = otherDevices;
            ConnectionMode.SelectedIndex = 0;
            ReceiveTab.Visibility = Show(!_shareTarget);
            Directions.IsLocked = _shareTarget;
            MenuGlyph.Glyph = _shareTarget ? "\uE72B" : "\uE700";
            Windows.UI.Xaml.Automation.AutomationProperties.SetName(MenuButton, _shareTarget ? "返回选择传输方式" : "打开导航菜单");
            Directions.SelectedIndex = 0;
            _active = true;
            ReadyPanel.IsHitTestVisible = false;
            int generation = ++_generation;
            if (!_shareTarget)
            {
                Application.Current.Suspending += Suspending;
                Application.Current.Resuming += Resuming;
                try
                {
                    _manager = DataTransferManager.GetForCurrentView();
                    _manager.DataRequested += DataRequested;
                }
                catch { _manager = null; }
            }
            StatusText.Text = "";
            AddressBox.Text = "";
            LastBatchPanel.Visibility = Visibility.Collapsed;
            Scroller.ChangeView(null, 0, null, true);
            SetBusy(false);
            var name = await TransferName.LoadAsync();
            if (generation != _generation) return;
            _displayName = name;
            if (_shareTarget) SelectFiles(shared);
            else if (selected.Count > 0)
            {
                // Resolve the entire HTTP selection before updating the window queue.
                SelectionActions.Visibility = Visibility.Collapsed;
                HeaderChanged?.Invoke();
                try
                {
                    var files = new List<StorageFile>();
                    var folder = await FileHelper.GetTempFolderAsync();
                    foreach (var item in selected)
                    {
                        if (generation != _generation) return;
                        files.Add(await folder.GetFileAsync(item.FileName));
                    }
                    if (generation != _generation) return;
                    SelectFiles(files, true);
                }
                catch
                {
                    if (generation != _generation) return;
                    StatusText.Text = "部分文件已不可用，原待发列表已保留。";
                    RefreshPendingFiles();
                }
            }
            else RefreshPendingFiles();
            ReadyPanel.IsHitTestVisible = true;
            await ApplyModeAsync();
            if (_shareTarget && !_otherDevices && generation == _generation) StartQuick(false);
        }

        private void Menu_Click(object sender, RoutedEventArgs e) => MenuRequested?.Invoke();
        private void Back_Click(object sender, RoutedEventArgs e) => ViewFilesRequested?.Invoke();

        internal void Close()
        {
            if (!_active) return;
            _active = false;
            ++_generation;
            StopNetwork();
            if (!_shareTarget)
            {
                Application.Current.Suspending -= Suspending;
                Application.Current.Resuming -= Resuming;
            }
            if (_manager != null) TransferCleanup.Try(() => _manager.DataRequested -= DataRequested);
            _manager = null;
            _sharing = null;
            _received = null;
            // Drop this view's reference only. The main window owns its queue;
            // the share target owns a separate, short-lived selection.
            _pending = new PendingFileQueue();
            ClearRows();
            HideDeviceMenu();
            SelectionText.Text = LastBatchText.Text = "";
        }

        private void Suspending(object sender, SuspendingEventArgs e)
        {
            if (!_active) return;
            if (_operation != null || _direct != null || _wireless != null || _quick != null) StatusText.Text = "应用挂起时已结束连接，请重新发起传输。";
            StopNetwork();
        }
        private async void Resuming(object sender, object e)
        {
            // Resuming is raised on a worker. A picker may already have returned
            // or a new search may have started by the time this reaches the UI.
            try
            {
                Task restart = Task.CompletedTask;
                await _viewDispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
                {
                    if (_active && Lan && _network == null && !Discovering) restart = StartNetworkAsync();
                });
                await restart;
            }
            catch (Exception) { /* Dispatcher closed while resuming. */ }
        }

        private async Task StartNetworkAsync()
        {
            if (!_active || !Lan || _starting || _operation != null) return;
            StopNetwork();
            _starting = true;
            int generation = _generation;
            NearbyNetwork network = null;
            IdentityText.Text = "正在连接局域网…";
            NetworkText.Text = "";
            try
            {
                network = _network = new NearbyNetwork(_viewDispatcher, _displayName);
                network.Found += Found;
                network.Incoming += Incoming;
                bool discovery = await network.StartAsync();
                if (network != _network) return;
                IdentityText.Text = "本机  " + network.Local.Label;
                NetworkText.Text = discovery ? "保持两端此页打开即可收发，无需启动网页服务器。" : "自动发现不可用，请输入对方的 IPv4 地址。";
                _timer.Start();
            }
            catch (Exception ex)
            {
                if (generation != _generation || !_starting || network != _network) return;
                StopNetwork();
                IdentityText.Text = "暂时无法连接";
                NetworkText.Text = ex is InvalidOperationException ? ex.Message : "请检查网络和端口 45829，点击刷新重试。";
            }
            finally { if (network == _network && generation == _generation) _starting = false; }
        }

        private void StopNetwork()
        {
            // Detach first: cancellation may complete a pending confirmation or
            // transfer synchronously and re-enter the view during navigation.
            var operation = _operation;
            _operation = null;
            if (operation != null) TransferCleanup.Try(operation.Cancel);
            ClearDecision();
            StopDirect();
            EndPeer();
            _timer.Stop();
            EndQuick();
            _starting = false;
            _network?.Dispose();
            _network = null;
            _seen.Clear();
            _peers.Clear();
            SetBusy(false);
            UpdateSelection();
        }

        private async void Tick(object sender, object e)
        {
            var network = _network;
            if (network == null) return;
            foreach (var peer in _peers.Where(p => (DateTime.UtcNow - _seen[p]).TotalSeconds > 32).ToList())
            {
                _peers.Remove(peer);
                _seen.Remove(peer);
            }
            EmptyText.Visibility = _peers.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            await network.AnnounceAsync(false);
        }

        private async void Refresh_Click(object sender, RoutedEventArgs e)
        {
            if (_operation != null || _starting) return;
            var network = _network;
            if (network == null || (!await network.AnnounceAsync(true) && network == _network)) await StartNetworkAsync();
        }

        private void Found(NearbyPeer peer)
        {
            var previous = _peers.FirstOrDefault(p => p.Address == peer.Address);
            if (previous != null && previous.Id == peer.Id)
            {
                _seen[previous] = DateTime.UtcNow;
                return;
            }
            if (previous != null)
            {
                _peers.Remove(previous);
                _seen.Remove(previous);
            }
            if (_peers.Count >= 64) return;
            _seen[peer] = DateTime.UtcNow;
            _peers.Add(peer);
            EmptyText.Visibility = Visibility.Collapsed;
        }

        private static string DescribeFiles(IReadOnlyList<StorageFile> files)
        {
            if (files.Count == 0) return "可从主列表勾选，也可在这里选择。";
            return files.Count == 1 ? files[0].Name : files[0].Name + " 等 " + files.Count + " 个文件";
        }

        private bool SelectFiles(IReadOnlyList<StorageFile> files, bool append = false)
        {
            bool updated = _pending.TrySelect(files, append);
            if (!updated) StatusText.Text = $"一次最多发送 {NearbyProtocol.MaxFiles} 个文件，原待发列表已保留。";
            RefreshPendingFiles();
            return updated;
        }

        private void RefreshPendingFiles()
        {
            SetRows(PendingList, _selected);
            ShareBtn.IsEnabled = _manager != null && _selected.Count > 0;
            RefreshActions();
            UpdateSelection();
        }

        private static Visibility Show(bool value) => value ? Visibility.Visible : Visibility.Collapsed;
        private bool _otherDevices;
        private bool Lan => _otherDevices && ConnectionMode.SelectedIndex == 2;
        private bool PeerMode => _otherDevices && ConnectionMode.SelectedIndex == 0;
        private bool Receiving => Directions.SelectedIndex == 1;
        private bool Discovering => _quick != null || _wireless != null || _direct != null || _openingBrowser;

        private void RefreshActions()
        {
            if (!_active) return;
            bool quick = !_otherDevices, browser = _otherDevices && ConnectionMode.SelectedIndex == 1, lan = Lan;
            bool selected = _selected.Count > 0;
            bool ready = !Discovering && _operation == null;
            Directions.Visibility = Show(ready);
            ModeTitle.Text = quick ? "附近设备" : "其他设备";
            AndroidFootnote.Visibility = Show(quick && Receiving);
            AndroidFootnote.Text = "Quick Share · 互传联盟 · Mac AirBridge";
            ConnectionMode.Visibility = Show(_otherDevices && ready);
            LanPanel.Visibility = Show(lan);
            LanSend.Visibility = Show(!Receiving);
            PeerPanel.Visibility = Show(PeerMode);
            DirectPanel.Visibility = Show(browser && (Receiving || selected || Discovering));
            PickButton.Visibility = Show(!selected);
            bool queued = ready && selected && !Receiving;
            bool searching = _quick != null && _operation == null;
            bool directSearch = _wireless != null && _operation == null;
            bool transferring = _operation != null && _decision == null && ProgressPanel.Visibility == Visibility.Visible;
            SelectionActions.Visibility = Show((queued && !_shareTarget) || searching || directSearch || transferring);
            AppendButton.Visibility = ClearQueue.Visibility = ReselectButton.Visibility = Show(queued && !_shareTarget);
            ShareBtn.Visibility = Show(queued && lan && !_shareTarget);
            FindButton.Visibility = Show(queued && (PeerMode || quick));
            QuickStop.Visibility = Show(searching);
            WindowsManualCommand.Visibility = Show(searching && !Receiving);
            WindowsManualCommand.Label = _showWindowsManual ? "隐藏手动连接" : "手动连接 Windows";
            StopPeer.Visibility = Show(directSearch);
            CancelButton.Visibility = Show(transferring);
            CommandHint.Text = queued ? $"{_selected.Count} 项" :
                directSearch && _targets != null ? "选择设备" :
                searching || directSearch ? (Receiving ? "等待接收" : "正在查找设备") : "";
            PendingPanel.Visibility = Show(selected && !Receiving && (ready || searching));
            SelectionGlyph.Visibility = SelectionText.Visibility = Show(!selected);
            QueueSummary.Visibility = Show(searching);
            HeaderChanged?.Invoke();
            ListenButton.Visibility = Show(PeerMode || quick);
            SelectionGlyph.Glyph = selected ? "\uE8A5" : "\uE8E5";
            SendTitle.FontSize = selected ? 18 : 20;
            SendTitle.Text = selected ? $"已选择 {_selected.Count} 个文件" : quick ? "发送到附近设备" : browser ? "通过浏览器分享" : "发送到 CX Drop";
            SelectionText.Text = selected ? "" : quick ? "选择文件后，点“查找设备”选择接收方。" :
                browser ? "只有选中的文件会出现在对方的传输页。" : lan ? "选择文件，再从附近的设备中选择接收方。" : "让对方在 CX Drop 中点“开始接收”。";
            ReceiveTitle.Text = quick ? "从 Android 或 Mac 接收" : browser ? "通过浏览器接收" : lan ? "在局域网内接收" : "从 CX Drop 接收";
            ReceiveHint.Text = quick ? $"点“开始接收”，再从 Android 分享菜单或 Mac 的 AirBridge 选择 {_android.Label}。" :
                browser ? "创建传输页后，让对方在浏览器中上传文件。" : lan ? "保持此页打开，等待对方选择本机。" : "打开 Wi-Fi，再让对方在“发送”页选择本机。";
            PlatformRoutes.Visibility = Show(ready && quick && !Receiving);
            MacGuideButton.Visibility = Show(ready && quick && !Receiving);
            AndroidRoute.Text = selected ? _android.Route : $"开启 {_android.Label}。";
            WindowsRoute.Text = selected ? "就近共享 · 同一专用网络或蓝牙" : "将“就近共享”设为“附近的所有人”。";
            MacRoute.Text = selected ? "AirBridge · 局域网 Quick Share" : "安装 AirBridge 后在此显示。";
            RouteHint.Visibility = Show(ready && (lan || (quick && Receiving)));
            NearShareSettingsButton.Visibility = Show(ready && quick && _canOpenNearShareSettings);
            RouteHint.Text = lan ? "局域网传输未加密，建议仅在可信网络使用。" : _android.Route;
        }

        private void Find_Click(object sender, RoutedEventArgs e)
        {
            if (!_otherDevices) StartQuick(false);
            else if (PeerMode) FindPeer_Click(sender, e);
        }

        private void Listen_Click(object sender, RoutedEventArgs e)
        {
            if (!_otherDevices) StartQuick(true);
            else if (PeerMode) WaitPeer_Click(sender, e);
        }

        private async void Pick_Click(object sender, RoutedEventArgs e) => await PickFilesAsync(false);

        private async Task PickFilesAsync(bool append)
        {
            if (_picking || _operation != null || _shareTarget || Discovering) return;
            _picking = true;
            int generation = _generation;
            try
            {
                var picker = new FileOpenPicker();
                picker.FileTypeFilter.Add("*");
                var files = await picker.PickMultipleFilesAsync();
                if (generation == _generation && files != null && files.Count > 0)
                {
                    if (!SelectFiles(files, append)) return;
                    LastBatchPanel.Visibility = Visibility.Collapsed;
                    StatusText.Text = "";
                    Scroller.ChangeView(null, 0, null, true);
                }
            }
            catch { StatusText.Text = "无法读取所选文件。"; }
            finally { _picking = false; }
        }

        private void PeerList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            RelayCheck.IsChecked = false;
            UpdateSelection();
        }

        private void UpdateSelection()
        {
            var peer = PeerList.SelectedItem as NearbyPeer;
            RelayCheck.Visibility = peer?.CanRelay == true ? Visibility.Visible : Visibility.Collapsed;
            RelayExplanation.Visibility = peer?.Desktop == true ? Visibility.Visible : Visibility.Collapsed;
            RelayExplanation.Text = peer?.CanRelay == true
                ? "中转需要兼容的 x64 电脑和 NekoDrop，电脑接收后再选择苹果设备。"
                : "此电脑可接收文件。中转 AirDrop 需要 Windows 10 2004 或更高版本及 NekoDrop。";
            SendBtn.IsEnabled = peer != null && _selected.Count > 0 && _network != null;
            EmptyText.Visibility = _peers.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private void SetBusy(bool busy)
        {
            if (busy) HideDeviceMenu();
            OfferPanel.Visibility = Decisions.Visibility = Visibility.Collapsed;
            ReadyPanel.Visibility = Show(!busy);
            ProgressPanel.Visibility = Show(busy);
            Searching.IsIndeterminate = !busy && _quick != null;
            Progress.IsIndeterminate = busy;
            Progress.Value = 0;
            ByteText.Text = PinText.Text = OfferFiles.Text = "";
            StatusText.FontSize = busy ? 22 : 15;
            RefreshActions();
            if (busy || LastBatchPanel.Visibility == Visibility.Visible) Scroller.ChangeView(null, 0, null, true);
        }

        private async Task RunAsync(StreamSocket socket, Func<CancellationTokenSource, Task> transfer)
        {
            try
            {
                if ((_network == null && _wireless == null && _direct == null) || _operation != null || _picking) return;
                using (var op = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
                using (op.Token.CloseOnCancel(socket))
                {
                    _operation = op;
                    try { await transfer(op); }
                    catch (Exception ex)
                    {
                        if (_operation == op)
                        {
                            if (op.IsCancellationRequested) StatusText.Text = "传输已取消或连接超时。";
                            else if (ex is InvalidDataException || ex is EndOfStreamException) StatusText.Text = ex.Message;
                            else StatusText.Text = "连接或保存失败。请检查网络、可用空间和对方是否在附近互传页面。";
                        }
                    }
                    finally
                    {
                        if (_operation == op)
                        {
                            _operation = null;
                            ClearDecision();
                            SetBusy(false);
                        }
                    }
                }
            }
            finally { TransferCleanup.Try(socket.Dispose); }
        }

        private Action<long, long> ProgressFor(CancellationTokenSource op, string action)
        {
            return (done, total) =>
            {
                var ignored = _viewDispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
                {
                    if (_operation != op) return;
                    Progress.IsIndeterminate = false;
                    Progress.Value = total == 0 ? 100 : done * 100.0 / total;
                    StatusText.Text = $"{action}  {Progress.Value:0}%";
                    ByteText.Text = DataSize(done) + "  /  " + DataSize(total);
                });
            };
        }

        private StreamSocket CreateSocket()
        {
            try { return new StreamSocket(); }
            catch (Exception ex)
            {
                StatusText.Text = $"无法建立连接，请检查网络后重试。（{ex.HResult:X8}）";
                return null;
            }
        }

        private async void Connect_Click(object sender, RoutedEventArgs e)
        {
            if (_network == null) { await StartNetworkAsync(); if (_network == null) return; }
            var address = AddressBox.Text.Trim();
            var socket = CreateSocket();
            if (socket == null) return;
            await RunAsync(socket, async op =>
            {
                SetBusy(true);
                StatusText.Text = "正在连接…";
                await _network.ConnectAsync(socket, address, op.Token);
                var peer = await NearbyProtocol.ReadPeerAsync(socket.InputStream.AsStreamForRead(), address, op.Token);
                await NearbyProtocol.EndProbeAsync(socket.OutputStream.AsStreamForWrite(), op.Token);
                if (_operation != op) return;
                Found(peer);
                var selected = _peers.FirstOrDefault(p => p.Address == address && p.Id == peer.Id);
                if (selected == null) throw new InvalidDataException("附近设备过多，请重新打开附近互传。");
                // A manually connected peer may never multicast. Recheck its id on each send.
                _seen[selected] = DateTime.MaxValue;
                PeerList.SelectedItem = selected;
                StatusText.Text = "已连接 " + peer.Name;
            });
        }

        private async void Send_Click(object sender, RoutedEventArgs e)
        {
            var peer = PeerList.SelectedItem as NearbyPeer;
            if (peer == null || _selected.Count == 0 || _network == null) return;
            bool relay = peer.CanRelay && RelayCheck.IsChecked == true;
            var files = _selected;
            var network = _network;
            var socket = CreateSocket();
            if (socket == null) return;
            await RunAsync(socket, async op =>
            {
                SetBusy(true);
                StatusText.Text = "正在等待 " + peer.Name + " 确认…";
                await network.ConnectAsync(socket, peer.Address, op.Token);
                await NearbyProtocol.SendAsync(socket.InputStream.AsStreamForRead(), socket.OutputStream.AsStreamForWrite(),
                    network.Local, peer, files, relay, ProgressFor(op, "正在发送"), op);
                if (_operation != op) return;
                StatusText.Text = relay ? "电脑已保存。请在电脑上选择 NekoDrop 完成 AirDrop 中转。" : $"对方已保存 {files.Count} 个文件。";
                if (_shareTarget) SharedFilesSent?.Invoke();
            });
        }

        private async void Incoming(StreamSocket socket)
        {
            await RunAsync(socket, async op =>
            {
                await ReceiveBatchAsync(socket, _network.Local, op);
            });
        }

        private async Task ReceiveBatchAsync(StreamSocket socket, NearbyPeer local, CancellationTokenSource op)
        {
            var remote = socket.Information.RemoteAddress.CanonicalName;
            var folder = await FileHelper.GetTempFolderAsync();
            var batch = await NearbyProtocol.ReceiveAsync(socket.InputStream.AsStreamForRead(), socket.OutputStream.AsStreamForWrite(),
                local, remote, FileHelper.GetSizeLimitBytes(), (offer, ct) => ConfirmAsync(offer, op),
                ApplicationData.Current.TemporaryFolder, folder, ProgressFor(op, "正在接收"), op);
            if (batch == null || _operation != op) return;
            _received = batch;
            StatusText.Text = $"已收到并校验 {batch.Files.Count} 个文件。";
            ShowReceived(batch.Files);
            ForwardBtn.Content = batch.Offer.Relay ? "继续中转" : "共享文件";
            ForwardBtn.IsEnabled = _manager != null;
            RelayHint.Text = local.CanRelay ? "转发到苹果设备需在此电脑安装 NekoDrop。在系统共享中选 NekoDrop，再选苹果设备。" : "文件已保存到 CX Drop 临时文件夹。";
            LastBatchPanel.Visibility = Visibility.Visible;
        }

        private Task<bool> ConfirmAsync(NearbyOffer offer, CancellationTokenSource op)
        {
            string sender = _wireless != null ? offer.Sender.Name : offer.Sender.Label;
            return AskAsync(op, "收到文件请求", $"来自 {sender}\n{offer.Names.Length} 个文件  ·  {DataSize(offer.Total)}",
                string.Join("\n", offer.Names), (offer.Relay ? "对方请求中转 AirDrop。接收后由你选择是否转发。\n" : "") +
                "文件将保存到临时文件夹。", true);
        }

        private static string DataSize(long bytes) => bytes < 1024 ? $"{bytes} B" : bytes < 1048576 ? $"{bytes / 1024.0:0.#} KB" :
            bytes < 1073741824 ? $"{bytes / 1048576.0:0.##} MB" : $"{bytes / 1073741824.0:0.##} GB";

        private async Task<bool> AskAsync(CancellationTokenSource op, string title, string summary, string names, string note, bool receive,
            string code = null, string confirm = null, int seconds = 60)
        {
            var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(op.Token))
            using (deadline.Token.Register(() => answer.TrySetResult(false)))
            {
                var timeout = TimeSpan.FromSeconds(seconds);
                var expires = DateTimeOffset.Now.Add(timeout);
                deadline.CancelAfter(timeout);
                await _viewDispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
                {
                    if (_operation != op || answer.Task.IsCompleted) { answer.TrySetResult(false); return; }
                    _decision = answer;
                    SetBusy(true);
                    ProgressPanel.Visibility = Visibility.Collapsed;
                    Progress.IsIndeterminate = false;
                    OfferPanel.Visibility = Decisions.Visibility = Visibility.Visible;
                    StatusText.Text = title;
                    PinText.Visibility = Show(code != null);
                    PinText.Text = code ?? "";
                    OfferSummary.Text = summary;
                    OfferFiles.Text = names;
                    AcceptButton.Content = confirm ?? (receive ? "接收" : "允许");
                    OfferNote.Text = note + $"\n{seconds} 秒内未确认将自动拒绝。" +
                        (receive && BrowserRunning?.Invoke() == true ? "\n网页服务器正在运行，接收的文件也将出现在网页上。" : "");
                    if (receive) _incomingToast.Show(summary, expires);
                });
                bool accepted = await answer.Task.ConfigureAwait(false);
                await _viewDispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
                {
                    if (_operation != op || _decision != answer) return;
                    ClearDecision();
                    SetBusy(accepted);
                    StatusText.Text = accepted ? (receive ? "正在接收…" : "正在连接…") : "已拒绝或确认超时。";
                });
                return accepted && !op.IsCancellationRequested;
            }
        }

        private void Accept_Click(object sender, RoutedEventArgs e) => _decision?.TrySetResult(true);
        private void Decline_Click(object sender, RoutedEventArgs e) => _decision?.TrySetResult(false);
        private void Cancel_Click(object sender, RoutedEventArgs e)
        {
            _cancelRequested = true;
            if (_operation != null) TransferCleanup.Try(_operation.Cancel);
        }
        private void Share_Click(object sender, RoutedEventArgs e) => Share(_selected);
        private void Forward_Click(object sender, RoutedEventArgs e) => Share(_received?.Files);

        private void Share(IReadOnlyList<StorageFile> files)
        {
            if (_manager == null || files == null || files.Count == 0) return;
            try
            {
                _sharing = files;
                DataTransferManager.ShowShareUI();
            }
            catch
            {
                _sharing = null;
                StatusText.Text = "无法打开系统共享，请在资源管理器中选择文件并共享。";
            }
        }

        private void DataRequested(DataTransferManager sender, DataRequestedEventArgs args)
        {
            var files = _sharing;
            _sharing = null;
            try
            {
                if (!_active || files == null || files.Count == 0)
                {
                    args.Request.FailWithDisplayText("请先选择要共享的文件。");
                    return;
                }
                args.Request.Data.Properties.Title = DescribeFiles(files);
                args.Request.Data.SetStorageItems(files, true);
            }
            catch (Exception)
            {
                try { args.Request.FailWithDisplayText("文件已不可用，请重新选择。"); } catch { }
            }
        }
    }
}
