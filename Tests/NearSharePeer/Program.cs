// Optional independent loopback receiver using nearby-sharing/android v1.9.5.
using Microsoft.Extensions.Logging.Abstractions;
using ShortDev.Microsoft.ConnectedDevices;
using ShortDev.Microsoft.ConnectedDevices.Encryption;
using ShortDev.Microsoft.ConnectedDevices.NearShare;
using ShortDev.Microsoft.ConnectedDevices.Transports;
using System.Collections.Frozen;
using System.Net;

var mode = args.Single();
using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
using var platform = new ConnectedDevicesPlatform(new LocalDeviceInfo {
    Name = "Windows Test", Type = DeviceType.Windows10Desktop, OemManufacturerName = "Test", OemModelName = "PC",
    DeviceCertificate = ConnectedDevicesPlatform.CreateDeviceCertificate(CdpEncryptionParams.Default)
}, NullLoggerFactory.Instance);
var transport = new Loopback();
platform.AddTransport(transport);
platform.Advertise(timeout.Token);
platform.Listen(timeout.Token);
var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
NearShareReceiver.FileTransfer += transfer =>
{
    if (transfer.DeviceName != "测试手机" || transfer.TotalFiles != (mode == "single" ? 1 : 3) ||
        transfer.Files[0].Name != "照片 你好.bin" || (mode != "single" &&
        (transfer.Files[1].Name != "empty.txt" || transfer.Files[2].Name != "second.bin")))
    { done.TrySetException(new Exception("Wrong sender or file list")); return; }
    if (mode == "decline")
    {
        transfer.Cancel();
        done.TrySetResult(true);
        return;
    }
    var streams = transfer.Files.ToFrozenDictionary(f => f.Id, f => (Stream)new MemoryStream());
    transfer.Finished += () =>
    {
        byte[] expected = new byte[3 * 1024 * 1024 + 19];
        new Random(44).NextBytes(expected);
        done.TrySetResult(((MemoryStream)streams[0]).ToArray().SequenceEqual(expected) &&
            (mode == "single" || (((MemoryStream)streams[1]).ToArray().Length == 0 &&
                ((MemoryStream)streams[2]).ToArray().SequenceEqual(new byte[] { 0, 1, 2, 254, 255 }))));
    };
    transfer.Accept(streams);
};
NearShareReceiver.Register(platform);
Console.WriteLine(await transport.Port.Task.WaitAsync(timeout.Token));
if (!await done.Task.WaitAsync(timeout.Token)) throw new Exception("Payload mismatch");
NearShareReceiver.Unregister();
sealed class Loopback : ICdpDiscoverableTransport
{
    public readonly TaskCompletionSource<int> Port = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly System.Net.Sockets.TcpListener listener = new(IPAddress.Loopback, 0);
    public CdpTransportType TransportType => CdpTransportType.Tcp;
    public EndpointInfo GetEndpoint() => new(TransportType, "127.0.0.1", "5040");
    public Task<CdpSocket> ConnectAsync(EndpointInfo endpoint, CancellationToken token) => throw new NotSupportedException();
    public event DeviceConnectedEventHandler DeviceConnected;
    public event DeviceDiscoveredEventHandler DeviceDiscovered { add { } remove { } }
    public Task Discover(CancellationToken token) => Task.CompletedTask;
    public Task Advertise(LocalDeviceInfo info, CancellationToken token) => Task.Delay(Timeout.Infinite, token);
    public async Task Listen(CancellationToken token)
    {
        listener.Start();
        Port.SetResult(((IPEndPoint)listener.LocalEndpoint).Port);
        var client = await listener.AcceptTcpClientAsync(token);
        listener.Stop();
        var stream = client.GetStream();
        DeviceConnected(this, new CdpSocket { Endpoint = GetEndpoint(), InputStream = stream, OutputStream = stream, Close = client.Dispose });
        await Task.Delay(Timeout.Infinite, token);
    }
    public void Dispose() => listener.Stop();
}
