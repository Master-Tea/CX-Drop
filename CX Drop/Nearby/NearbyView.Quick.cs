using System;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Windows.ApplicationModel;
using Windows.Storage;
using Windows.System;
using Windows.System.Profile;
using Windows.UI.Core;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using CX_Drop.QuickShare;
using CX_Drop.Helpers;
using CX_Drop.Nearby;

namespace CX_Drop
{
    public sealed partial class NearbyView
    {
        private AndroidOptions _android;
        private AndroidDiscovery _quick;
        private bool _showWindowsManual;
        private readonly ObservableCollection<QuickPeer> _quickPeers = new ObservableCollection<QuickPeer>();
        private readonly DispatcherTimer _quickTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(6) };

        private static bool SupportsNearShareSettings()
        {
            if (AnalyticsInfo.VersionInfo.DeviceFamily != "Windows.Desktop") return false;
            var architecture = Package.Current.Id.Architecture;
            return architecture == ProcessorArchitecture.X86 || architecture == ProcessorArchitecture.X64;
        }

        private async void NearShareSettings_Click(object sender, RoutedEventArgs e)
        {
            int generation = _generation;
            try
            {
                // Windows 10: Shared experiences. Windows 11: Nearby sharing.
                if (await Launcher.LaunchUriAsync(new Uri("ms-settings:crossdevice"))) return;
            }
            catch (Exception) { /* Settings may be disabled by policy. */ }
            if (_active && generation == _generation && NearShareSettingsButton.Visibility == Visibility.Visible)
                StatusText.Text = "无法打开就近共享设置。请在 Windows 设置中搜索“就近共享”。";
        }

        private void EndQuick()
        {
            var current = _quick;
            if (current == null) return;
            _quick = null;
            _quickTimer.Stop();
            _quickTimer.Tick -= QuickTick;
            current.Dispose();
            _showWindowsManual = false;
            WindowsManual.Visibility = Visibility.Collapsed;
            Searching.IsIndeterminate = false;
            QuickLive.Visibility = Visibility.Collapsed;
            QuickDetails.Text = "";
            _quickPeers.Clear();
            RefreshActions();
        }

        private void QuickTick(object sender, object e)
        {
            foreach (var item in _quickPeers.Where(p => (DateTime.UtcNow - p.Seen).TotalSeconds > 35).ToArray()) _quickPeers.Remove(item);
        }

        private bool _cancelRequested;
        private void QuickStop_Click(object sender, RoutedEventArgs args)
        {
            EndQuick();
            StatusText.Text = Receiving ? "已停止接收，附近设备无法再发现本机。" : "已停止查找设备。";
        }

        private async void StartQuick(bool receiving)
        {
            if (!_active || _quick != null || _operation != null || !CanStartDirect()) return;
            if (!receiving && (_selected.Count < 1 || _selected.Count > NearbyProtocol.MaxFiles))
            { StatusText.Text = "请先选择 1 到 100 个文件。"; return; }
            AndroidDiscovery current = null;
            try
            {
                current = _quick = new AndroidDiscovery(_viewDispatcher, AnalyticsInfo.VersionInfo.DeviceFamily == "Windows.Mobile", _android, _displayName);
                ConfigureDiscovery(current, receiving);
                await current.Start(receiving);
            }
            catch (Exception ex)
            {
                if (!_active || current != _quick) return;
                EndQuick();
                StatusText.Text = $"无法开始查找，请检查蓝牙和 Wi-Fi。（{ex.HResult:X8}）";
            }
        }

        private void ConfigureDiscovery(AndroidDiscovery current, bool receiving)
        {
            RefreshActions();
            LastBatchPanel.Visibility = Visibility.Collapsed;
            QuickLive.Visibility = Visibility.Visible;
            Searching.IsIndeterminate = true;
            Scroller.ChangeView(null, 0, null, true);
            QuickTargets.ItemsSource = _quickPeers;
            QuickTargets.Visibility = Show(!receiving);
            _showWindowsManual = false;
            WindowsManual.Visibility = Visibility.Collapsed;
            WindowsAddress.Text = "";
            QuickStop.Label = receiving ? "停止接收" : "停止查找";
            QuickHeading.Text = receiving ? current.Local.Name : "附近的设备";
            QuickDetails.Text = receiving ? "在 Android 分享菜单中选择上面的设备名。3 分钟后自动隐藏。" : "请在对方设备开启接收并保持页面打开。";
            if (receiving && _android.Alliance && !AllianceRadio.SupportsServiceData)
                QuickDetails.Text += "\n旧版 CatShare 补丁显示为 CX Drop " + current.Local.Id + "。";
            StatusText.Text = receiving ? "正在准备从安卓接收…" : "正在查找附近设备…";
            current.Notice = message =>
            {
                if (_quick != current || _operation != null) return;
                foreach (var peer in _quickPeers.Where(p => !current.Available(p)).ToArray()) _quickPeers.Remove(peer);
                StatusText.Text = message;
            };
            current.Failed = error => { if (_quick == current) { StopNetwork(); StatusText.Text = error; } };
            current.Credentials = (ssid, password) =>
            {
                if (_quick != current) return;
                StatusText.Text = "在 Android 加入此 Wi-Fi，提示无互联网时请保持连接。";
                QuickDetails.Text = "网络   " + ssid + "\n密码   " + password + "\n\n" + QuickDetails.Text;
            };
            current.Found = peer =>
            {
                if (_quick != current || _operation != null) return;
                AndroidDiscovery.Observe(_quickPeers, peer);
            };
            current.Incoming = (source, connection, wifi) => QuickTransfer(source, null, connection, wifi);
            _quickTimer.Tick += QuickTick;
            _quickTimer.Start();
        }

        private void ShowQuickBatch(ReceivedBatch batch)
        {
            _received = batch;
            ShowReceived(batch.Files);
            ForwardBtn.Content = "共享文件";
            ForwardBtn.IsEnabled = _manager != null;
            RelayHint.Text = $"已保存到 CX Drop 临时文件夹  ·  {DataSize(batch.Offer.Total)}";
            LastBatchPanel.Visibility = Visibility.Visible;
            StatusText.Text = "";
        }

        private void ShowQuickSent(int count, bool confirmed)
        {
            StatusText.Text = confirmed ? $"已发送 {count} 个文件，对方已确认结束。" : "文件已发出，未收到结束确认。请在 Android 上核实。";
            if (_shareTarget && confirmed) SharedFilesSent?.Invoke();
        }

        private void WindowsConnect_Click(object sender, RoutedEventArgs args)
        {
            if (_quick == null || _operation != null || Receiving) return;
            try
            {
                var peer = NearShareDiscovery.Manual(WindowsAddress.Text.Trim());
                var source = _quick.Choose(peer);
                if (source == null) throw new IOException("请重新查找 Windows 电脑。");
                QuickTransfer(source, peer, null);
            }
            catch (Exception ex)
            {
                StatusText.Text = ex is IOException ? ex.Message : "无法读取局域网地址，请检查 Wi-Fi 后重试。";
                Scroller.ChangeView(null, 0, null, true);
            }
        }

        private void WindowsManual_Click(object sender, RoutedEventArgs args)
        {
            if (_quick == null || Receiving) return;
            _showWindowsManual = !_showWindowsManual;
            WindowsManual.Visibility = Show(_showWindowsManual);
            WindowsManualCommand.Label = _showWindowsManual ? "隐藏手动连接" : "手动连接 Windows";
            if (_showWindowsManual) Scroller.ChangeView(null, Scroller.ScrollableHeight, null, true);
        }

        private async void MacGuide_Click(object sender, RoutedEventArgs args)
        {
            var steps = new StackPanel();
            steps.Children.Add(new TextBlock
            {
                Text = "Mac 需要安装 AirBridge，安装后才会出现在 CX Drop 的 Mac 列表中。",
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 10)
            });
            steps.Children.Add(new TextBlock
            {
                Text = "1. 在 Mac 打开“终端”，粘贴下面的安装命令：",
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 4)
            });
            steps.Children.Add(new TextBox
            {
                Text = "curl -fsSL https://raw.githubusercontent.com/sunkaramahesh09/airbridge/main/install.sh | bash",
                IsReadOnly = true,
                TextWrapping = TextWrapping.Wrap,
                IsTextPredictionEnabled = false,
                Margin = new Thickness(0, 0, 0, 10)
            });
            steps.Children.Add(new TextBlock
            {
                Text = "2. 安装完成后打开“访达 → 隔空投送”，临时允许“所有人”发现；保持 Mac 的 Wi-Fi 和蓝牙开启，并允许本地网络访问。",
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 10)
            });
            steps.Children.Add(new TextBlock
            {
                Text = "3. 让 Mac 和 WP 连接同一可信 Wi-Fi，在 CX Drop 点“查找设备”。识别到的条目会标记为“Mac · AirBridge / Quick Share”。",
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 10)
            });
            steps.Children.Add(new TextBlock
            {
                Text = "如果仍然找不到 Mac，请保持访达的隔空投送窗口打开，检查访客网络隔离和 VPN；也可以在终端运行 airbridge doctor 查看状态。",
                TextWrapping = TextWrapping.Wrap
            });

            var dialog = new ContentDialog
            {
                Title = "Mac 安装指引",
                Content = new ScrollViewer
                {
                    Content = steps,
                    MaxHeight = 420,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto
                },
                PrimaryButtonText = "完成",
                SecondaryButtonText = "打开项目页面",
                DefaultButton = ContentDialogButton.Primary
            };
            if (await dialog.ShowAsync() == ContentDialogResult.Secondary)
            {
                try { await Launcher.LaunchUriAsync(new Uri("https://github.com/sunkaramahesh09/airbridge")); }
                catch { StatusText.Text = "无法打开 AirBridge 项目页面，请手动访问 GitHub。"; }
            }
        }

        private void QuickTarget_Click(object sender, ItemClickEventArgs args)
        {
            var peer = args.ClickedItem as QuickPeer;
            if (_quick == null || _operation != null || !_quickPeers.Contains(peer)) return;
            var source = _quick.Choose(peer);
            if (source != null) QuickTransfer(source, peer, null);
        }

        private async void QuickTransfer(QuickDiscovery current, QuickPeer target, IFrameChannel connection, WifiOffer wifi = null)
        {
            if (_quick?.Owns(current) != true || _operation != null) { TransferCleanup.Try(() => connection?.Dispose()); return; }
            using (var operation = new CancellationTokenSource(TimeSpan.FromSeconds(35)))
            {
                _operation = operation;
                SetBusy(true);
                var selected = _selected;
                bool receiving = target == null;
                QuickSession session = null;
                AllianceSession alliance = null;
                NearShareSender windows = null;
                AirDropSender mac = null;
                _cancelRequested = false;
                StatusText.Text = receiving ? "正在读取请求…" : "正在连接 " + (target.Name ?? target.Address) + "…";
                try
                {
                    if (target?.AirDrop != null || target?.Windows == true)
                    {
                        void Status(string text)
                        {
                            var ignored = _viewDispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
                            { if (_operation == operation && _decision == null) StatusText.Text = text; });
                        }
                        if (target.AirDrop != null) mac = new AirDropSender(current.Local.Name, operation, ProgressFor(operation, "正在发送文件"), Status);
                        else windows = new NearShareSender(current.Local.Name, operation, ProgressFor(operation, "发送到 Windows"), Status);
                        var list = mac != null ? await mac.Prepare(selected) : await windows.Prepare(selected);
                        operation.CancelAfter(65000);
                        string note = mac != null ? "无法验证接收设备身份。仅在可信网络发送，请核对设备名称和 IP 地址，并在对方设备上确认。" :
                            target.Name == null ? "手动连接无法验证电脑名称。请对照电脑的 Wi-Fi 或以太网属性核对 IPv4 地址，确认无误后再发送。" :
                            "请核对电脑名称。发送后，请在电脑的系统通知中选择保存。";
                        if (!await AskAsync(operation, mac != null ? "局域网 AirDrop · 确认发送" : "Windows 就近共享 · 确认发送",
                            $"{target.Name ?? "手动连接"}  ·  {target.Route}\n{selected.Count} 个文件  ·  {DataSize(list.Total)}",
                            string.Join("\n", list.Names), note, false, null, "发送")) return;
                        if (mac != null) await mac.Send(target, current.StopAirDropBeacon); else await windows.Send(target);
                        if (_operation == operation) ShowQuickSent(selected.Count, true);
                        return;
                    }
                    if (wifi != null || target?.Alliance == true)
                    {
                        alliance = new AllianceSession(current.Local, operation, ProgressFor(operation, receiving ? "Wi-Fi 接收中" : "Wi-Fi 发送中"));
                        alliance.StageChanged = text =>
                        {
                            var ignored = _viewDispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
                            {
                                if (_operation == operation && _decision == null) StatusText.Text = text + "…";
                            });
                        };
                        if (receiving)
                        {
                            operation.CancelAfter(65000);
                            if (!await AskAsync(operation, "加入互传临时网络？", QuickIdentity.CleanName(wifi.Ssid), "",
                                "仅在刚刚选择了本机时加入。对方连接等待时间很短，请尽快确认。", false, null, "加入", 10)) return;
                            operation.CancelAfter(25000);
                            alliance.Stage = "加入互传临时 Wi-Fi";
                            var host = await current.JoinAlliance(wifi, operation.Token);
                            var folder = await FileHelper.GetTempFolderAsync();
                            var staging = ApplicationData.Current.TemporaryFolder;
                            long limit = FileHelper.GetSizeLimitBytes();
                            var batch = await Task.Run(() => alliance.Receive(host, wifi, staging, folder, limit, (name, first, count, size) =>
                                AskAsync(operation, "互传联盟 · 收到文件请求", $"来自 {name}\n{count} 个文件  ·  {DataSize(size)}",
                                    count == 1 ? first : $"{first} 等 {count} 个文件（对方仅提供首个名称）", "请确认来源，文件将保存到临时文件夹。", true, seconds: 30)));
                            if (_operation == operation && batch != null) ShowQuickBatch(batch);
                        }
                        else
                        {
                            var list = await Task.Run(() => alliance.Prepare(selected));
                            operation.CancelAfter(65000);
                            if (!await AskAsync(operation, "互传联盟 · 确认发送", $"发往 {target.Name}  ·  {DataSize(list.Total)}",
                                string.Join("\n", list.Names), "将创建临时 Wi-Fi。请确认接收设备，互传联盟不显示安全码。", false, null, "发送")) return;
                            operation.CancelAfter(65000);
                            alliance.Stage = "启动 Wi-Fi Direct 组主";
                            bool confirmed = await Task.Run(() => current.SendAlliance(target, alliance));
                            if (_operation == operation) ShowQuickSent(selected.Count, confirmed);
                        }
                        return;
                    }
                    if (!receiving)
                    {
                        if (target.BleAddress != 0) StatusText.Text = "建立 Quick Share 蓝牙握手…";
                        connection = await current.Connect(target, operation.Token);
                    }
                    operation.Token.ThrowIfCancellationRequested();
                    session = current.Session(connection, operation, (name, code, network) =>
                        AskAsync(operation, network == null ? "创建临时 Wi-Fi？" : "加入临时 Wi-Fi？", name,
                            network == null ? "将加密发送本次临时网络的密码给对方。" : "网络  " + QuickIdentity.CleanName(network.Ssid),
                            "请核对安全码。连接期间可能离开当前 Wi-Fi。", false, code, network == null ? "创建" : "加入"));
                    session.PeerId = target?.Id;
                    session.AllowSend = (name, code, list) => AskAsync(operation, "核对安全码",
                        $"发往 {name}  ·  {DataSize(list.Total)}", string.Join("\n", list.Names),
                        "确认两台设备上的四位数字相同。", false, code, "发送");
                    session.Status = text =>
                    {
                        var ignored = _viewDispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
                        { if (_operation == operation && _decision == null) StatusText.Text = text; });
                    };
                    session.Progress = ProgressFor(operation, receiving ? "Wi-Fi 接收中" : "Wi-Fi 发送中");
                    if (receiving)
                    {
                        var folder = await FileHelper.GetTempFolderAsync();
                        var staging = ApplicationData.Current.TemporaryFolder;
                        long limit = FileHelper.GetSizeLimitBytes();
                        var batch = await Task.Run(() => session.ReceiveAsync(staging, folder, limit, (name, code, offer) =>
                            AskAsync(operation, "核对安全码", $"来自 {QuickIdentity.CleanName(name)}\n{offer.Names.Length} 个文件  ·  {DataSize(offer.Total)}",
                                string.Join("\n", offer.Names), "确认两台设备上的四位数字相同。", true, code)));
                        if (_operation == operation && batch != null) ShowQuickBatch(batch);
                    }
                    else
                    {
                        await Task.Run(() => session.SendAsync(target.Name, selected));
                        if (_operation == operation) ShowQuickSent(selected.Count, session.Confirmed);
                    }
                }
                catch (Exception ex)
                {
                    if (_operation != operation) return;
                    string stage = mac?.Stage ?? windows?.Stage ?? alliance?.Stage ?? session?.Stage ?? "连接设备";
                    string reason = operation.IsCancellationRequested ? "等待超时，请重新发起分享。" :
                        windows != null && NearShareDiscovery.Unreachable(ex) ? (target.ViaBluetooth ?
                            "蓝牙连接不可达。请先配对，或重新查找并选择 IP 地址条目，也可输入电脑 IPv4 地址。" :
                            $"无法通过局域网到达 {target.Address}。请核对两端子网、VPN 路由和访客网络隔离。") :
                        ex is InvalidDataException || ex is IOException || ex is InvalidOperationException ? ex.Message :
                        mac != null ? "请检查对方是否开启接收，或改用浏览器直连。" :
                        windows != null ? "请检查电脑的就近共享范围、蓝牙或专用网络。" :
                        stage == "保存文件" ? "请检查可用空间和文件夹权限。" : "请保持两台设备的 Wi-Fi 开启后再试。";
                    StatusText.Text = _cancelRequested ? "已取消传输。" : $"{stage}失败\n{reason}（{ex.HResult:X8}）";
                }
                finally
                {
                    if (connection != null) TransferCleanup.Try(connection.Dispose);
                    if (_operation == operation)
                    {
                        _operation = null;
                        ClearDecision();
                        EndQuick();
                        SetBusy(false);
                    }
                }
            }
        }
    }
}
