using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using CX_Drop.Helpers;
using CX_Drop.Nearby;
using Windows.Networking.Sockets;
using Windows.Storage;
using Windows.System;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media.Imaging;

namespace CX_Drop
{
    public sealed partial class NearbyView
    {
        private DirectPeer _wireless;
        private DirectPeer.Target[] _targets;
        private DirectLink _direct;
        private bool _openingBrowser, _browserSent;
        private readonly DispatcherTimer _linkTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(3) };

        private async void SelectDeviceMode(bool other)
        {
            if (!CanConfigure || other == _otherDevices) return;
            _otherDevices = other;
            ++_generation;
            StatusText.Text = "";
            LastBatchPanel.Visibility = Visibility.Collapsed;
            await ApplyModeAsync();
        }

        private async void ModeChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_active || !_otherDevices || _operation != null) return;
            ++_generation;
            StatusText.Text = "";
            LastBatchPanel.Visibility = Visibility.Collapsed;
            await ApplyModeAsync();
        }

        private async Task ApplyModeAsync()
        {
            if (!_active) return;
            StopNetwork();
            RefreshActions();
            Scroller.ChangeView(null, 0, null, true);
            if (Lan) await StartNetworkAsync();
        }

        private void Browser_Click(object sender, RoutedEventArgs e) => ConnectionMode.SelectedIndex = 1;
        private void StopPeer_Click(object sender, RoutedEventArgs e)
        {
            EndPeer();
            StatusText.Text = "已停止。";
        }

        private void EndPeer()
        {
            var peer = _wireless;
            _wireless = null;
            peer?.Dispose();
            _targets = null;
            DirectTargets.ItemsSource = null;
            UseBrowser.Visibility = Visibility.Visible;
            if (peer != null) RefreshActions();
        }

        private DirectPeer BeginPeer(bool receiving)
        {
            EndPeer();
            StopPeer.Label = receiving ? "停止等待" : "取消查找";
            var peer = _wireless = new DirectPeer(Dispatcher, _displayName);
            peer.Status += message => { if (_wireless == peer) StatusText.Text = message; };
            peer.Failed += message =>
            {
                if (peer != _wireless) return;
                StopNetwork();
                StatusText.Text = message;
            };
            peer.Incoming += async socket =>
            {
                if (peer != _wireless) { TransferCleanup.Try(socket.Dispose); return; }
                await RunAsync(socket, async op =>
                {
                    SetBusy(true);
                    StatusText.Text = "正在接收文件清单…";
                    await ReceiveBatchAsync(socket, peer.Local, op);
                    if (_operation == op && StatusText.Text == "正在接收文件清单…")
                        StatusText.Text = "未接收文件，请检查单文件大小上限。";
                });
                if (peer == _wireless) EndPeer();
            };
            RefreshActions();
            UseBrowser.Visibility = LastBatchPanel.Visibility = Visibility.Collapsed;
            return peer;
        }

        private bool CanStartDirect()
        {
            if (!_active || _operation != null || Discovering || _picking) return false;
            if (BrowserRunning?.Invoke() != true) return true;
            StatusText.Text = "请先在主界面关闭网页服务器，避免它同时分享临时文件夹。";
            return false;
        }

        private void WaitPeer_Click(object sender, RoutedEventArgs e)
        {
            if (!CanStartDirect()) return;
            try
            {
                var peer = BeginPeer(true);
                StatusText.Text = "等待接收 · 请让对方选择尾号 " + peer.Local.Id.Substring(0, 4).ToUpperInvariant() + " 的设备。";
                peer.Listen();
            }
            catch
            {
                EndPeer();
                StatusText.Text = "本机无法开启 Wi-Fi Direct 服务。请检查无线网卡，或选择浏览器直连。";
            }
        }

        private async void FindPeer_Click(object sender, RoutedEventArgs e)
        {
            if (!CanStartDirect()) return;
            if (_selected.Count == 0) { StatusText.Text = "请先选择要发送的文件。"; return; }
            if (_selected.Count > NearbyProtocol.MaxFiles) { StatusText.Text = "每批最多 100 个文件。"; return; }
            DirectPeer peer = null;
            StatusText.Text = "正在查找等待接收的 CX Drop…";
            try
            {
                peer = BeginPeer(false);
                var targets = await peer.FindAsync();
                if (_wireless != peer) return;
                if (targets.Count == 0)
                {
                    EndPeer();
                    StatusText.Text = "没有发现接收端。请确认对方已点“等待接收”，也可以选择浏览器直连。";
                    return;
                }
                StatusText.Text = "核对接收端显示的四位尾号，点选设备即可发送。";
                _targets = targets.ToArray();
                DirectTargets.ItemsSource = _targets.Select(t => t.Label).ToArray();
                RefreshActions();
            }
            catch
            {
                if (peer != _wireless) return;
                EndPeer();
                StatusText.Text = "查找失败，请确认已开启 Wi-Fi 且设备支持 Wi-Fi Direct 服务。";
            }
        }

        private async void DirectTarget_Click(object sender, ItemClickEventArgs e)
        {
            var peer = _wireless;
            if (_targets == null || peer == null || _operation != null) return;
            var matches = _targets.Where(t => t.Label == (e.ClickedItem as string)).ToArray();
            if (matches.Length != 1)
            {
                EndPeer();
                StatusText.Text = "无法区分接收设备，请让对方重新点“等待接收”。";
                return;
            }
            var target = matches[0];
            var files = _selected;
            var socket = CreateSocket();
            if (socket == null) return;
            await RunAsync(socket, async op =>
            {
                SetBusy(true);
                StatusText.Text = "正在直连 " + target.Label + "…";
                op.CancelAfter(TimeSpan.FromSeconds(55));
                var remote = await peer.ConnectAsync(target, socket, op.Token);
                if (_operation != op) return;
                StatusText.Text = "等待对方确认…";
                await NearbyProtocol.SendAsync(socket.InputStream.AsStreamForRead(), socket.OutputStream.AsStreamForWrite(),
                    peer.Local, remote, files, false, ProgressFor(op, "正在发送"), op);
                if (_operation != op) return;
                StatusText.Text = $"对方已校验并保存 {files.Count} 个文件。";
                if (_shareTarget) SharedFilesSent?.Invoke();
            });
            if (peer == _wireless) EndPeer();
        }

        private async void WifiSettings_Click(object sender, RoutedEventArgs e)
        {
            try { if (await Launcher.LaunchUriAsync(new Uri("ms-settings:network-wifi"))) return; } catch { }
            StatusText.Text = "请在系统设置中打开 Wi-Fi，连接对方的个人热点。";
        }

        private async void Hotspot_Click(object sender, RoutedEventArgs e) => await StartDirectAsync(true);

        private async void DirectToggle_Click(object sender, RoutedEventArgs e)
        {
            if (_direct == null) await StartDirectAsync(false);
            else
            {
                StopNetwork();
                StatusText.Text = "直连已结束。";
                if (_shareTarget && _browserSent) SharedFilesSent?.Invoke();
            }
        }

        private void StopDirect()
        {
            _linkTimer.Stop();
            _linkTimer.Tick -= DirectExpired;
            var link = _direct;
            _direct = null;
            link?.Dispose();
            _openingBrowser = false;
            DirectToggle.Content = "创建临时直连";
            DirectToggle.IsEnabled = true;
            FilePanel.Visibility = HotspotPanel.Visibility = Visibility.Visible;
            DirectDetails.Visibility = DirectShort.Visibility = Visibility.Collapsed;
            DirectQr.Source = null;
            DirectShort.Text = DirectInfo.Text = DirectStep.Text = "";
        }

        private void DirectExpired(object sender, object args)
        {
            if (_direct == null || _operation != null) return;
            StopNetwork();
            StatusText.Text = "直连已空闲 3 分钟，已自动关闭。";
        }

        private void RestartTimer()
        {
            _linkTimer.Stop();
            _linkTimer.Start();
        }

        private async Task StartDirectAsync(bool useHotspot)
        {
            if (_openingBrowser || _direct != null || !CanStartDirect()) return;
            int generation = _generation;
            _openingBrowser = true;
            _browserSent = false;
            RefreshActions();
            DirectToggle.IsEnabled = false;
            LastBatchPanel.Visibility = HotspotPanel.Visibility = Visibility.Collapsed;
            var published = _pending.ForBrowser(Receiving);
            StatusText.Text = "正在准备 Wi-Fi 直连…";
            try
            {
                var folder = await FileHelper.GetTempFolderAsync();
                if (!_active || !_openingBrowser || generation != _generation) return;
                var exchange = new DirectExchange(published, FileHelper.GetSizeLimitBytes(), ApplicationData.Current.TemporaryFolder, folder, _displayName);
                var link = _direct = new DirectLink(Dispatcher, exchange);
                link.Failed += message =>
                {
                    if (_direct != link) return;
                    StopNetwork();
                    StatusText.Text = message;
                };
                link.NetworkReady += (ssid, password) =>
                {
                    if (_direct != link) return;
                    StatusText.Text = "等待对方加入临时 Wi-Fi…";
                    DirectStep.Text = "1　打开对方的 Wi-Fi 设置，或扫码加入";
                    DirectInfo.Text = "网络　" + ssid + "\n密码　" + password;
                    ShowQr("WIFI:T:WPA;S:" + ssid + ";P:" + password + ";;");
                };
                link.LinkReady += url =>
                {
                    if (_direct != link) return;
                    RestartTimer();
                    StatusText.Text = "传输页已就绪 · 已分享 " + exchange.Files.Count + " 个文件";
                    DirectStep.Text = (useHotspot ? "" : "2　") + "在对方浏览器打开传输页";
                    DirectInfo.Text = url;
                    ShowQr(url);
                };
                link.ShortNameReady += url =>
                {
                    if (_direct != link) return;
                    DirectShort.Text = "支持本地名称的设备可直接打开并收藏\n" + url + "\n本机点“允许”后即可收发。也可以扫码打开。";
                    DirectShort.Visibility = Visibility.Visible;
                };
                link.Incoming += (s, request, input, output) => BrowserRequest(link, exchange, s, request, input, output);
                DirectToggle.IsEnabled = true;
                DirectToggle.Content = "结束直连";
                _linkTimer.Tick += DirectExpired;
                RestartTimer();
                if (useHotspot) await link.UseHotspotAsync();
                else link.Advertise();
            }
            catch (Exception ex)
            {
                if (generation != _generation || !_openingBrowser) return;
                StopNetwork();
                StatusText.Text = ex is InvalidDataException ? ex.Message : useHotspot ?
                    "请确认本机已连接对方的 Wi-Fi 热点，并检查端口 45830。" :
                    "无法创建临时 Wi-Fi。请打开 Wi-Fi、关闭本机移动热点，或改用对方的热点。";
            }
        }

        private async void BrowserRequest(DirectLink link, DirectExchange exchange, StreamSocket socket,
            DirectExchange.Request request, Stream input, Stream output)
        {
            if (_direct != link) { TransferCleanup.Try(socket.Dispose); return; }
            if (_operation != null)
            {
                using (var timeout = new CancellationTokenSource(3000))
                {
                    try { await DirectExchange.RespondAsync(output, "409 Conflict", "对方正在传输，请稍后重试。", timeout.Token); }
                    catch { }
                    finally { TransferCleanup.Try(socket.Dispose); }
                }
                return;
            }
            await RunAsync(socket, async op =>
            {
                if (request.IsEntry)
                {
                    op.CancelAfter(TimeSpan.FromSeconds(75));
                    bool allowed = await exchange.AdmitAsync(request, output,
                        () => AskAsync(op, "允许打开传输页？", "来自 " + request.Address,
                            string.Join("\n", exchange.Files.Select(f => f.Name)),
                            exchange.Files.Count == 0 ? "对方可以向你发送文件。" : "对方可以下载上述文件并向你发送文件。", false), op.Token);
                    if (_operation == op) StatusText.Text = allowed ? "已允许对方浏览器收发。" : "已拒绝访问。";
                    return;
                }
                bool download = request.Method == "GET";
                bool offer = request.Route.StartsWith("offer/", StringComparison.Ordinal);
                if (!offer)
                {
                    SetBusy(true);
                    StatusText.Text = download ? "正在发送…" : "正在接收…";
                }
                var saved = await exchange.ServeAsync(request, input, output,
                    (name, length) => AskAsync(op, "对方请求发送文件", $"来自浏览器 · 1 个文件 · {DataSize(length)}", name,
                        "文件将保存到临时文件夹。", true), ProgressFor(op, download ? "正在发送" : "正在接收"), op);
                if (_operation != op) return;
                if (saved != null)
                {
                    StatusText.Text = "已收到 " + saved.Name;
                }
                else if (request.Sent)
                {
                    _browserSent = true;
                    StatusText.Text = "已发送到对方浏览器。";
                }
                else if (!offer) StatusText.Text = "传输请求已失效，请重新选择文件。";
            });
            if (_direct == link) RestartTimer();
        }

        private void ShowQr(string text)
        {
            DirectDetails.Visibility = Visibility.Visible;
            DirectQr.Source = null;
            try
            {
                const int size = 408;
                var matrix = new ZXing.QrCode.QRCodeWriter().encode(text, ZXing.BarcodeFormat.QR_CODE, size, size);
                var image = new WriteableBitmap(size, size);
                var data = new byte[size * size * 4];
                for (int y = 0; y < size; y++)
                    for (int x = 0; x < size; x++)
                    {
                        int offset = (y * size + x) * 4;
                        byte value = matrix[x, y] ? (byte)0 : (byte)255;
                        data[offset] = data[offset + 1] = data[offset + 2] = value;
                        data[offset + 3] = 255;
                    }
                using (var stream = image.PixelBuffer.AsStream()) stream.Write(data, 0, data.Length);
                image.Invalidate();
                DirectQr.Source = image;
                DirectQr.Visibility = Visibility.Visible;
            }
            catch { DirectQr.Visibility = Visibility.Collapsed; }
        }
    }
}
