using System;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Windows.Storage;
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
        private readonly ObservableCollection<QuickPeer> _quickPeers = new ObservableCollection<QuickPeer>();
        private readonly DispatcherTimer _quickTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(6) };

        private void EndQuick()
        {
            var current = _quick;
            if (current == null) return;
            _quick = null;
            _quickTimer.Stop();
            _quickTimer.Tick -= QuickTick;
            current.Dispose();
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
            StatusText.Text = "已停止，设备不再可见。";
        }

        private async void StartQuick(bool receiving)
        {
            if (_quick != null || _operation != null || !CanStartDirect()) return;
            if (!receiving && (_selected.Count < 1 || _selected.Count > NearbyProtocol.MaxFiles))
            { StatusText.Text = "请先选择 1 到 100 个文件。"; return; }
            var current = _quick = new AndroidDiscovery(Dispatcher, AnalyticsInfo.VersionInfo.DeviceFamily == "Windows.Mobile", _android);
            RefreshActions();
            LastBatchPanel.Visibility = Visibility.Collapsed;
            QuickLive.Visibility = Visibility.Visible;
            Searching.IsIndeterminate = true;
            Scroller.ChangeView(null, 0, null, true);
            QuickTargets.ItemsSource = _quickPeers;
            QuickTargets.Visibility = Show(!receiving);
            QuickStop.Label = receiving ? "停止接收" : "停止查找";
            QuickHeading.Text = receiving ? current.Local.Name : "附近的设备";
            QuickDetails.Text = receiving ? "在 Android 分享菜单中选择上面的设备名。3 分钟后自动隐藏。" : "请核对设备名称，点选后发送。";
            StatusText.Text = "正在准备 Android 分享…";
            current.Notice = message =>
            {
                if (_quick != current || _operation != null) return;
                foreach (var peer in _quickPeers.Where(p => !current.Available(p.Alliance)).ToArray()) _quickPeers.Remove(peer);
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
            await current.Start(receiving);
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

        private void QuickTarget_Click(object sender, ItemClickEventArgs args)
        {
            var peer = args.ClickedItem as QuickPeer;
            if (_quick == null || _operation != null || !_quickPeers.Contains(peer)) return;
            var source = _quick.Choose(peer);
            if (source != null) QuickTransfer(source, peer, null);
        }

        private async void QuickTransfer(QuickDiscovery current, QuickPeer target, IFrameChannel connection, WifiOffer wifi = null)
        {
            if (_quick?.Owns(current) != true || _operation != null) { connection?.Dispose(); return; }
            using (var operation = new CancellationTokenSource(TimeSpan.FromSeconds(25)))
            {
                _operation = operation;
                SetBusy(true);
                var selected = _selected;
                bool receiving = target == null;
                QuickSession session = null;
                AllianceSession alliance = null;
                _cancelRequested = false;
                StatusText.Text = receiving ? "正在读取请求…" : "正在连接 " + target.Name + "…";
                try
                {
                    if (wifi != null || target?.Alliance == true)
                    {
                        alliance = new AllianceSession(current.Local, operation, ProgressFor(operation, receiving ? "Wi-Fi 接收中" : "Wi-Fi 发送中"));
                        if (receiving)
                        {
                            operation.CancelAfter(65000);
                            if (!await AskAsync(operation, "加入互传临时网络？", QuickIdentity.CleanName(wifi.Ssid), "",
                                "仅在刚刚选择了本机时加入。对方连接等待时间很短，请尽快确认。", false, null, "加入", 10)) return;
                            operation.CancelAfter(25000);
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
                            operation.CancelAfter(40000);
                            bool confirmed = await Task.Run(() => current.SendAlliance(target, alliance));
                            if (_operation == operation) ShowQuickSent(selected.Count, confirmed);
                        }
                        return;
                    }
                    if (!receiving) connection = await current.Connect(target, operation.Token);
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
                        var ignored = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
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
                    string stage = alliance?.Stage ?? session?.Stage ?? "连接设备";
                    string reason = operation.IsCancellationRequested ? "等待超时，请重新发起分享。" :
                        ex is InvalidDataException || ex is IOException || ex is InvalidOperationException ? ex.Message :
                        stage == "保存文件" ? "请检查可用空间和文件夹权限。" : "请保持两台设备的 Wi-Fi 开启后再试。";
                    StatusText.Text = _cancelRequested ? "已取消传输。" : $"{stage}失败\n{reason}（{ex.HResult:X8}）";
                }
                finally
                {
                    connection?.Dispose();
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
