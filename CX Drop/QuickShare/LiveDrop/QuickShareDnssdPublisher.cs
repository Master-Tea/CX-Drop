// Adapted for CX Drop on 2026-12-19 from RetiredLake/LiveDrop (ce641ccca3060d188fcf342f5b3ee9b78ed82f21).
// GPL-3.0. See QUICKSHARE.md for source, attribution and changes.
using System;
using System.Linq;
using System.Threading.Tasks;
using Windows.Foundation.Metadata;
using Windows.Networking;
using Windows.Networking.Connectivity;
using Windows.Networking.ServiceDiscovery.Dnssd;
using Windows.Networking.Sockets;

namespace CX_Drop.QuickShare
{
    internal sealed class QuickShareDnssdPublisher : IDisposable
    {
        private readonly string _serviceInstanceName;
        private readonly string _endpointInfo;
        private DnssdServiceInstance _service;
        internal bool Registered => _service != null;

        internal QuickShareDnssdPublisher(string serviceInstanceName, byte[] endpointInfo)
        {
            _serviceInstanceName = serviceInstanceName;
            _endpointInfo = ProtocolUtilities.Base64Url(endpointInfo ?? new byte[0]);
        }

        internal async Task<bool> RegisterAsync(StreamSocketListener listener, string address)
        {
            if (listener == null || !ApiInformation.IsTypePresent("Windows.Networking.ServiceDiscovery.Dnssd.DnssdServiceInstance"))
                return false;

            try
            {
                var hostNames = NetworkInformation.GetHostNames();
                var hostName = hostNames.FirstOrDefault(
                    item => item.Type == HostNameType.DomainName &&
                            item.RawName.EndsWith(".local", StringComparison.OrdinalIgnoreCase));
                if (hostName == null) return false;
                var service = new DnssdServiceInstance(
                    _serviceInstanceName,
                    hostName,
                    checked((ushort)int.Parse(listener.Information.LocalPort)));
                service.TextAttributes["n"] = _endpointInfo;
                var localHost = hostNames.FirstOrDefault(item => item.Type == HostNameType.Ipv4 &&
                    string.Equals(item.RawName, address, StringComparison.OrdinalIgnoreCase));
                var adapter = localHost == null || localHost.IPInformation == null ? null : localHost.IPInformation.NetworkAdapter;
                if (adapter == null) return false;
                var result = await service.RegisterStreamSocketListenerAsync(listener, adapter);
                if (result == null || result.Status != DnssdRegistrationStatus.Success)
                    return false;
                _service = service;
                return true;
            }
            catch
            {
                _service = null;
                return false;
            }
        }

        public void Dispose()
        {
            _service = null;
        }
    }
}
