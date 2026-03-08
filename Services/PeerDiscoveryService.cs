using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using FileX.Models;

namespace FileX.Services;

public class PeerDiscoveryService
{
    private readonly int _port;
    private readonly int _discoveryPort;
    private readonly string _machineName = Environment.MachineName;
    private readonly string _instanceId = Guid.NewGuid().ToString("N")[..8];
    private readonly int _intervalSeconds;
    private readonly int _timeoutSeconds;
    private readonly ConcurrentDictionary<string, PeerInfo> _peers = new();

    public event Action<PeerInfo>? OnPeerDiscovered;
    public event Action<string>? OnPeerLost;

    public PeerDiscoveryService(int port, int discoveryPort, int intervalSeconds, int timeoutSeconds)
    {
        _port = port;
        _discoveryPort = discoveryPort;
        _intervalSeconds = intervalSeconds;
        _timeoutSeconds = timeoutSeconds;
    }

    public List<PeerInfo> GetPeers() => _peers.Values.ToList();
    public PeerInfo? GetPeer(string peerId) => _peers.GetValueOrDefault(peerId);

    public async Task StartAsync(CancellationToken ct)
    {
        await Task.WhenAll(BroadcastAsync(ct), ListenAsync(ct), CleanupAsync(ct));
    }

    private async Task BroadcastAsync(CancellationToken ct)
    {
        using var client = new UdpClient();
        client.EnableBroadcast = true;
        var msg = JsonSerializer.Serialize(new { instanceId = _instanceId, machineName = _machineName, port = _port });
        var data = Encoding.UTF8.GetBytes(msg);
        var ep = new IPEndPoint(IPAddress.Broadcast, _discoveryPort);

        while (!ct.IsCancellationRequested)
        {
            try { await client.SendAsync(data, data.Length, ep); }
            catch { }
            try { await Task.Delay(_intervalSeconds * 1000, ct); }
            catch (OperationCanceledException) { break; }
        }
    }

    private async Task ListenAsync(CancellationToken ct)
    {
        using var listener = new UdpClient();
        listener.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        listener.Client.Bind(new IPEndPoint(IPAddress.Any, _discoveryPort));

        while (!ct.IsCancellationRequested)
        {
            try
            {
                var result = await listener.ReceiveAsync(ct);
                var json = Encoding.UTF8.GetString(result.Buffer);
                var d = JsonSerializer.Deserialize<JsonElement>(json);
                var instId = d.GetProperty("instanceId").GetString() ?? "";
                if (instId == _instanceId) continue;

                var name = d.GetProperty("machineName").GetString() ?? "";
                var peerPort = d.GetProperty("port").GetInt32();
                var ip = result.RemoteEndPoint.Address.ToString();
                if (ip.StartsWith("::ffff:")) ip = ip[7..];

                var peerId = $"{ip}:{peerPort}";
                var isNew = !_peers.ContainsKey(peerId);
                _peers[peerId] = new PeerInfo
                {
                    Id = peerId, MachineName = name,
                    Address = $"http://{ip}:{peerPort}",
                    LastSeen = DateTime.UtcNow
                };
                if (isNew) OnPeerDiscovered?.Invoke(_peers[peerId]);
            }
            catch (OperationCanceledException) { break; }
            catch { }
        }
    }

    private async Task CleanupAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(10_000, ct); }
            catch (OperationCanceledException) { break; }

            foreach (var p in _peers.Where(x => (DateTime.UtcNow - x.Value.LastSeen).TotalSeconds > _timeoutSeconds).ToList())
            {
                if (_peers.TryRemove(p.Key, out _))
                    OnPeerLost?.Invoke(p.Key);
            }
        }
    }
}
