using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace WindControl;

internal sealed class HostIdentity : IDisposable
{
    private const int VirtualInterface = 53; // IANA ifType propVirtual, also used by Windows VPN drivers.
    public X509Certificate2 Certificate { get; }
    public string Enrollment { get; }
    public string Root { get; }
    public string Clients => Path.Combine(Root, "Клиенты");
    public string ClientArchive => Path.Combine(Clients, "WindControl-client.zip");
    public string ReleasesDirectory => Path.Combine(Root, "Обновления");
    public string LocalClientDirectory => Path.Combine(Root, "server-client");
    private string ApprovedDirectory => Path.Combine(Root, "approved");

    public HostIdentity(string root, bool background = false)
    {
        Root = root;
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(Clients);
        Directory.CreateDirectory(ReleasesDirectory);
        Directory.CreateDirectory(ApprovedDirectory);
        string statePath = background ? HostStartup.BootIdentity(root) : Path.Combine(root, "server.identity");
        HostState state;
        if (File.Exists(statePath))
        {
            state = ReadState(statePath, background ? DataProtectionScope.LocalMachine : DataProtectionScope.CurrentUser);
        }
        else
        {
            if (background) throw new IOException("Сертификат WindControl для автозапуска не подготовлен.");
            using (var rsa = new RSACng(3072))
            {
                var request = new CertificateRequest("CN=WindControl Server", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
                request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
                request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, false));
                using (var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-10), DateTimeOffset.UtcNow.AddYears(10)))
                    state = new HostState { Pfx = Convert.ToBase64String(cert.Export(X509ContentType.Pfx)) };
            }
        }
        if (!Wire.IsHash(state.Enrollment))
        {
            if (background) throw new InvalidDataException("Профиль WindControl для автозапуска повреждён.");
            state.Enrollment = Wire.NewToken();
            var data = Encoding.UTF8.GetBytes(Wire.Json(state));
            try { Storage.Save(statePath, Convert.ToBase64String(ProtectedData.Protect(data, null, DataProtectionScope.CurrentUser)), true); }
            finally { Array.Clear(data, 0, data.Length); }
        }
        Enrollment = state.Enrollment;
        Certificate = new X509Certificate2(Convert.FromBase64String(state.Pfx), (string)null, X509KeyStorageFlags.UserKeySet);
    }

    internal void PrepareBootIdentity(string path)
    {
        var state = ReadState(Path.Combine(Root, "server.identity"), DataProtectionScope.CurrentUser);
        var bytes = Encoding.UTF8.GetBytes(Wire.Json(state));
        try { Storage.Save(path, Convert.ToBase64String(ProtectedData.Protect(bytes, null, DataProtectionScope.LocalMachine)), true); }
        finally { Array.Clear(bytes, 0, bytes.Length); }
    }

    private static HostState ReadState(string path, DataProtectionScope protection)
    {
        var protectedData = Convert.FromBase64String(Storage.Load<string>(path));
        byte[] clear = ProtectedData.Unprotect(protectedData, null, protection);
        try { return Wire.Parse<HostState>(Encoding.UTF8.GetString(clear)); }
        finally { Array.Clear(clear, 0, clear.Length); }
    }

    internal ApprovedDevice[] ReadApproved() => Directory.EnumerateFiles(ApprovedDirectory, "*.json")
        .Select(Storage.Load<ApprovedDevice>).Where(device => Wire.IsId(device.Id) && Wire.IsHash(device.TokenHash)).ToArray();

    internal void Remember(ApprovedDevice device) => Storage.Save(Path.Combine(ApprovedDirectory, device.Id + ".json"), device, true);
    internal void Forget(string id) => File.Delete(Path.Combine(ApprovedDirectory, id + ".json"));

    internal string CertificateHash()
    {
        using (var hash = SHA256.Create()) return Wire.Hex(hash.ComputeHash(Certificate.RawData));
    }

    internal PortableProfile LocalClient(int port)
    {
        Directory.CreateDirectory(LocalClientDirectory);
        string path = Path.Combine(LocalClientDirectory, "portable.json");
        var old = File.Exists(path) ? Storage.Load<PortableProfile>(path) : null;
        var profile = new PortableProfile { Enrollment = Enrollment, Host = "127.0.0.1", Port = port,
            AlternatePorts = AlternateServerPorts(port), Certificate = CertificateHash(), Contacts = Array.Empty<PortableContact>() };
        profile.InitializeAccount(old, Environment.MachineName + " (сервер)");
        Storage.Save(path, profile, true);
        return profile;
    }

    public void BuildClient(string host, string[] localHosts, int port, string executable, string publicKey, GatewayConfig gateway = null)
    {
        string fingerprint = CertificateHash();
        string manifest = Path.Combine(Clients, "addresses.json");
        string stamp = Wire.Json(new[] { host, string.Join(",", localHosts), port.ToString(), fingerprint, new FileInfo(executable).LastWriteTimeUtc.Ticks.ToString(),
            publicKey ?? "", gateway?.Url ?? "", gateway == null ? "" : Wire.HashText(gateway.ClientSecret) });
        if (File.Exists(manifest) && string.Equals(Storage.Load<string>(manifest), stamp, StringComparison.Ordinal) && File.Exists(ClientArchive)) return;

        var profile = new PortableProfile { Enrollment = Enrollment, Host = host, LocalHost = localHosts.FirstOrDefault(), LocalHosts = localHosts, Port = port,
            AlternatePorts = AlternateServerPorts(port), Certificate = fingerprint, Contacts = Array.Empty<PortableContact>(), UpdateKey = publicKey,
            GatewayUrl = gateway?.Url, GatewaySecret = gateway?.ClientSecret };
        string temp = ClientArchive + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var zip = ZipFile.Open(temp, ZipArchiveMode.Create))
            {
                zip.CreateEntryFromFile(executable, "WindControl.exe", CompressionLevel.Optimal);
                using (var writer = new StreamWriter(zip.CreateEntry("portable.json").Open(), new UTF8Encoding(false))) writer.Write(Wire.Json(profile));
                using (var writer = new StreamWriter(zip.CreateEntry("ПУСК.txt").Open(), new UTF8Encoding(true)))
                    writer.WriteLine("Распакуйте архив целиком и запустите WindControl.exe. На сервере один раз одобрите это устройство.");
            }
            if (File.Exists(ClientArchive)) File.Replace(temp, ClientArchive, null);
            else File.Move(temp, ClientArchive);
        }
        finally { Storage.TryDelete(temp); }
        Storage.Save(manifest, stamp, true);
    }

    private static int[] AlternateServerPorts(int port) => port == 8443 ? new[] { 8444 } : port == 8444 ? new[] { 8443 } : Array.Empty<int>();

    public static string[] LocalAddresses()
    {
        return LocalNetworks().Select(address => address.Address.ToString()).Distinct().Take(5).ToArray();
    }

    internal static UnicastIPAddressInformation[] LocalNetworks()
    {
        return NetworkInterface.GetAllNetworkInterfaces().Where(network => network.OperationalStatus == OperationalStatus.Up && IsLanAdapter(network))
            .Select(network => network.GetIPProperties())
            .OrderByDescending(props => props.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any)))
            .SelectMany(props => props.UnicastAddresses).Where(entry => entry.Address.AddressFamily == AddressFamily.InterNetwork &&
                !IPAddress.IsLoopback(entry.Address) && !entry.Address.Equals(IPAddress.Any) &&
                !(entry.Address.GetAddressBytes()[0] == 169 && entry.Address.GetAddressBytes()[1] == 254)).ToArray();
    }

    internal static bool TunnelPresent() => NetworkInterface.GetAllNetworkInterfaces().Any(network => network.OperationalStatus == OperationalStatus.Up &&
        IsTunnel(network.NetworkInterfaceType, network.Name + " " + network.Description) &&
        network.GetIPProperties().UnicastAddresses.Any(entry => entry.Address.AddressFamily == AddressFamily.InterNetwork));

    private static bool IsLanAdapter(NetworkInterface network)
    {
        string label = network.Name + " " + network.Description;
        if (IsTunnel(network.NetworkInterfaceType, label) || Has(label, "LightWeight Filter") || Has(label, "Packet Scheduler") || Has(label, "WAN Miniport")) return false;
        var type = network.NetworkInterfaceType;
        return type == NetworkInterfaceType.Ethernet || type == NetworkInterfaceType.GigabitEthernet || type == NetworkInterfaceType.FastEthernetFx ||
            type == NetworkInterfaceType.FastEthernetT || type == NetworkInterfaceType.Wireless80211 || type == NetworkInterfaceType.Ethernet3Megabit;
    }

    private static bool IsTunnel(NetworkInterfaceType type, string label) => type == NetworkInterfaceType.Tunnel || type == NetworkInterfaceType.Ppp ||
        (int)type == VirtualInterface || new[] { "Happ", "Wintun", "WireGuard", "Tailscale", "Cloudflare WARP", "OpenVPN", "TAP-Windows",
            "ZeroTier", "vEthernet", "Host-Only", "VMware Network Adapter", "Docker", "WSL" }.Any(item => Has(label, item));

    private static bool Has(string value, string part) => value.IndexOf(part, StringComparison.OrdinalIgnoreCase) >= 0;

    internal static bool IsPublicIpv4(string text)
    {
        if (!IPAddress.TryParse(text, out var address) || address.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(address)) return false;
        var b = address.GetAddressBytes();
        return b[0] > 0 && b[0] < 224 && b[0] != 10 && !(b[0] == 100 && b[1] >= 64 && b[1] <= 127) &&
            !(b[0] == 169 && b[1] == 254) && !(b[0] == 172 && b[1] >= 16 && b[1] <= 31) && !(b[0] == 192 && b[1] == 168) &&
            !(b[0] == 198 && (b[1] == 18 || b[1] == 19));
    }

    public static async Task<string> ExternalAddress()
    {
        var request = (HttpWebRequest)WebRequest.Create("https://api.ipify.org/");
        request.AllowAutoRedirect = false;
        request.Proxy = null;
        using (var timeout = new CancellationTokenSource(3500))
        using (timeout.Token.Register(request.Abort))
        using (var response = await request.GetResponseAsync().ConfigureAwait(false))
        using (var reader = new StreamReader(response.GetResponseStream()))
        {
            var buffer = new char[64];
            int count = await reader.ReadBlockAsync(buffer, 0, buffer.Length).ConfigureAwait(false);
            var text = new string(buffer, 0, count).Trim();
            if (!IPAddress.TryParse(text, out var address) || address.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(address)) return null;
            return address.ToString();
        }
    }

    public void Dispose() => Certificate.Dispose();

    private sealed class HostState
    {
        public string Pfx { get; set; }
        public string Enrollment { get; set; }
    }
}

internal sealed class ApprovedDevice
{
    public string Id { get; set; }
    public string TokenHash { get; set; }
    public string Name { get; set; }
    public string Room { get; set; }
    public bool Admin { get; set; }
    public bool Server { get; set; }
}
