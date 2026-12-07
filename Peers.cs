using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace WindControl;

internal sealed class Peer
{
    public string Id { get; set; }
    public string Name { get; set; }
    public IPAddress Address { get; set; }
    public bool Online { get; set; }
    public bool IsAdmin { get; set; }
    public bool IsServer { get; set; }
    public bool IsPublicApiCaller { get; set; }
    public string Version { get; set; }
}

internal sealed class NetworkView
{
    public Peer Self { get; set; }
    public Peer[] Peers { get; set; } = Array.Empty<Peer>();
    public string Status { get; set; }
    public bool RelayOnline { get; set; } = true;
}

internal static class Peers
{
    public static NetworkView Discover(string root)
    {
        string exe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Tailscale", "tailscale.exe");
        if (!File.Exists(exe)) return new NetworkView { Status = "Установите Tailscale и войдите в свою сеть" };

        using (var cli = Process.Start(new ProcessStartInfo(exe, "status --json")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8
        }))
        {
            var output = cli.StandardOutput.ReadToEndAsync();
            var error = cli.StandardError.ReadToEndAsync();
            if (!cli.WaitForExit(3500))
            {
                try { cli.Kill(); } catch (InvalidOperationException) { }
                return new NetworkView { Status = "Tailscale не ответил · повторяем проверку" };
            }
            if (!Task.WaitAll(new Task[] { output, error }, 1000) || string.IsNullOrWhiteSpace(output.Result))
                return new NetworkView { Status = "Ожидаем подключения Tailscale" };
            var path = Path.Combine(root, "allowed-peers.txt");
            var allowed = File.Exists(path) ? new HashSet<string>(File.ReadLines(path).Select(line => line.Trim()), StringComparer.Ordinal) : null;
            var tailnetPath = Path.Combine(root, "tailnet.txt");
            string expectedTailnet = File.Exists(tailnetPath) ? File.ReadAllText(tailnetPath).Trim().TrimEnd('.') : null;
            return ParseView(output.Result, LocalTailscaleAddresses(), allowed, expectedTailnet);
        }
    }

    private static HashSet<IPAddress> LocalTailscaleAddresses() => new HashSet<IPAddress>(NetworkInterface.GetAllNetworkInterfaces()
        .Where(adapter => adapter.OperationalStatus == OperationalStatus.Up && (adapter.Name.IndexOf("Tailscale", StringComparison.OrdinalIgnoreCase) >= 0 ||
            adapter.Description.IndexOf("Tailscale", StringComparison.OrdinalIgnoreCase) >= 0))
        .SelectMany(adapter => adapter.GetIPProperties().UnicastAddresses.Select(address => address.Address)));

    internal static NetworkView ParseView(string json, HashSet<IPAddress> local, HashSet<string> allowed, string expectedTailnet = null)
    {
        var status = Wire.Parse<TailscaleStatus>(json);
        if (status?.BackendState != "Running") return new NetworkView { Status = "Откройте Tailscale и подключитесь к своей сети" };
        string domain = status.CurrentTailnet?.MagicDNSSuffix?.TrimEnd('.') ?? status.MagicDNSSuffix?.TrimEnd('.');
        if (string.IsNullOrEmpty(domain))
            return new NetworkView { Status = "Включите MagicDNS для этой сети Tailscale" };
        if (!string.IsNullOrEmpty(expectedTailnet) && !string.Equals(domain, expectedTailnet, StringComparison.OrdinalIgnoreCase))
            return new NetworkView { Status = "В Tailscale выбрана другая сеть" };

        var self = Convert(status.Self, domain);
        if (self == null || !local.Contains(self.Address))
            return new NetworkView { Status = "Ожидаем сетевой интерфейс Tailscale" };

        var peers = (status.Peer?.Values.AsEnumerable() ?? Enumerable.Empty<TailscalePeer>())
            .Where(item => item.InNetworkMap && !item.ShareeNode && !item.Expired && (allowed == null || allowed.Contains(item.ID)))
            .Select(item => Convert(item, domain)).Where(item => item != null && item.Id != self.Id)
            .OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
        return new NetworkView { Self = self, Peers = peers, Status = "Tailscale подключён" };
    }

    private static Peer Convert(TailscalePeer item, string domain)
    {
        var name = item?.DNSName?.TrimEnd('.');
        if (name == null || !name.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase) ||
            !Regex.IsMatch(item.ID ?? "", @"\A[A-Za-z0-9_-]{1,128}\z")) return null;
        foreach (var ip in item.TailscaleIPs ?? Array.Empty<string>())
        {
            if (!IPAddress.TryParse(ip, out var address)) continue;
            var bytes = address.GetAddressBytes();
            if (bytes.Length == 4 && bytes[0] == 100 && (bytes[1] & 192) == 64)
                return new Peer { Id = item.ID, Name = name.Substring(0, name.Length - domain.Length - 1), Address = address, Online = item.Online };
        }
        return null;
    }

    public static NetworkView Demo(string selected)
    {
        var devices = new[]
        {
            new Peer { Id = "demo-a", Address = IPAddress.Parse("127.0.0.2"), Name = "Север", Online = true },
            new Peer { Id = "demo-b", Address = IPAddress.Parse("127.0.0.3"), Name = "Юг", Online = true }
        };
        return new NetworkView { Self = devices.Single(peer => peer.Id == "demo-" + selected),
            Peers = devices.Where(peer => peer.Id != "demo-" + selected).ToArray(), Status = "Локальная проверка · 127.0.0.0/8" };
    }

    private sealed class TailscaleStatus
    {
        public string BackendState { get; set; }
        public string MagicDNSSuffix { get; set; }
        public TailnetInfo CurrentTailnet { get; set; }
        public TailscalePeer Self { get; set; }
        public Dictionary<string, TailscalePeer> Peer { get; set; }
    }

    private sealed class TailnetInfo { public string MagicDNSSuffix { get; set; } }

    private sealed class TailscalePeer
    {
        public string ID { get; set; }
        public string DNSName { get; set; }
        public string[] TailscaleIPs { get; set; }
        public bool Online { get; set; }
        public bool InNetworkMap { get; set; }
        public bool ShareeNode { get; set; }
        public bool Expired { get; set; }
    }
}
