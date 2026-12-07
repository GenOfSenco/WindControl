using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace WindControl;

internal sealed class PortableProfile
{
    public string Host { get; set; }
    public string LocalHost { get; set; }
    public string[] LocalHosts { get; set; }
    public int Port { get; set; }
    public int[] AlternatePorts { get; set; }
    public string Certificate { get; set; }
    public string Id { get; set; }
    public string Name { get; set; }
    public string Token { get; set; }
    public string UpdateKey { get; set; }
    public string Enrollment { get; set; }
    public string GatewayUrl { get; set; }
    public string GatewaySecret { get; set; }
    public PortableContact[] Contacts { get; set; }

    public bool UsesApproval => Wire.IsHash(Enrollment);

    public void InitializeAccount(PortableProfile previous, string name = null)
    {
        if (!UsesApproval) return;
        if (previous != null && previous.UsesApproval && previous.Certificate == Certificate && Wire.IsId(previous.Id) && Wire.IsHash(previous.Token))
        {
            Id = previous.Id;
            Token = previous.Token;
            Name = previous.Name;
        }
        else
        {
            Id = Guid.NewGuid().ToString("N");
            Token = Wire.NewToken();
            Name = name ?? Environment.MachineName;
        }
    }
}

internal sealed class PortableContact
{
    public string Id { get; set; }
    public string Name { get; set; }
    public bool Online { get; set; }
    public bool Admin { get; set; }
    public bool Server { get; set; }
    public string Room { get; set; }
    public bool Pending { get; set; }
    public string Version { get; set; }
}

internal sealed class RelayHello
{
    public ServiceApiRequest Api { get; set; }
    public string Action { get; set; }
    public string Id { get; set; }
    public string Token { get; set; }
    public string Target { get; set; }
    public string Name { get; set; }
    public string Enrollment { get; set; }
    public string After { get; set; }
    public string Value { get; set; }
    public string Proof { get; set; }
    public long Size { get; set; }
    public string Version { get; set; }
    public NetworkActivity Activity { get; set; }
    public NetworkActivity[] Activities { get; set; }
    public int ActivityVersion { get; set; }
    public long Since { get; set; }
    public string Folder { get; set; }
    public string FolderAfter { get; set; }
    public string Hash { get; set; }
    public long Offset { get; set; }
}

internal sealed class Portable : IDisposable
{
    public const string UpdatePeer = "00000000000000000000000000000000";
    private readonly PortableProfile profile;
    private readonly ConcurrentDictionary<IDisposable, byte> open = new ConcurrentDictionary<IDisposable, byte>();
    private readonly ManualResetEvent stopping = new ManualResetEvent(false);
    private readonly AutoResetEvent wake = new AutoResetEvent(false);
    private readonly AutoResetEvent catalogWake = new AutoResetEvent(false);
    private readonly AutoResetEvent activityWake = new AutoResetEvent(false);
    private readonly ConcurrentQueue<NetworkActivity> activities = new ConcurrentQueue<NetworkActivity>();
    private readonly ConcurrentDictionary<string, byte> activeShares = new ConcurrentDictionary<string, byte>();
    private readonly SemaphoreSlim capacity = new SemaphoreSlim(12, 12);
    private long registered;
    private long bootstrapUntil;
    private int listenerSlots;
    private volatile string status;
    private volatile string workingHost;
    private int workingPort;
    private readonly Uri gateway;
    private volatile PortableContact[] directory = Array.Empty<PortableContact>();
    private readonly object rosterGate = new object();
    private string rosterPath, rosterStamp;
    private volatile HashSet<string> presence;
    internal volatile RelayPulse Pulse;
    private volatile string displayName;
    private volatile bool admin, server;
    internal Action<NetworkActivity> Observed { get; set; }
    internal Action UpdateRequested { get; set; }
    private long lastUpdateEpoch;
    private string publishedVersion;
    public string PublishedVersion => Volatile.Read(ref publishedVersion);
    public bool UsesDirectory => profile.UsesApproval;
    private bool Connected => DateTime.UtcNow.Ticks - Interlocked.Read(ref registered) < TimeSpan.FromSeconds(45).Ticks;

    public Portable(PortableProfile profile)
    {
        if (profile == null || (string.IsNullOrWhiteSpace(profile.Host) && string.IsNullOrWhiteSpace(profile.GatewayUrl)) || profile.Port < 1 || profile.Port > 65535 ||
            !Wire.IsId(profile.Id) || !Wire.IsHash(profile.Certificate) || !Wire.IsHash(profile.Token) ||
            string.IsNullOrWhiteSpace(profile.Name) || profile.Contacts == null ||
            profile.Contacts.Any(peer => !Wire.IsId(peer.Id) || peer.Id == profile.Id || string.IsNullOrWhiteSpace(peer.Name)) ||
            profile.Contacts.Select(peer => peer.Id).Distinct().Count() != profile.Contacts.Length)
            throw new InvalidDataException("Профиль portable.json повреждён.");
        this.profile = profile;
        if (!string.IsNullOrEmpty(profile.GatewayUrl))
        {
            if (!Wire.IsHash(profile.GatewaySecret)) throw new InvalidDataException("Профиль шлюза повреждён.");
            gateway = GatewayConfig.BaseUri(profile.GatewayUrl);
        }
    }

    public NetworkView View() => new NetworkView
    {
        Self = new Peer { Id = profile.Id, Name = displayName ?? profile.Name, Address = IPAddress.Loopback, Online = true, IsAdmin = admin, IsServer = server },
        Peers = CurrentContacts(),
        RelayOnline = Connected,
        Status = Connected ? "Узел обмена подключён" : (status ?? "Подключаемся к узлу обмена…")
    };

    private Peer[] CurrentContacts()
    {
        if (!UsesDirectory) return profile.Contacts.Select(item => new Peer { Id = item.Id, Name = item.Name, Online = true }).ToArray();
        var online = presence;
        var known = directory.Select(item => new Peer { Id = item.Id, Name = item.Name,
            Online = Connected && (online?.Contains(item.Id) ?? item.Online),
            IsAdmin = item.Admin, IsServer = item.Server, Version = item.Version }).ToList();
        if ((Connected || DateTime.UtcNow.Ticks < Interlocked.Read(ref bootstrapUntil)) && !string.IsNullOrEmpty(profile.UpdateKey))
            known.Add(new Peer { Id = UpdatePeer, Name = "Выпуски WindControl", Online = true });
        return known.ToArray();
    }

    public void Start(Action<Stream, NetworkView, Peer> receive, string root = null)
    {
        if (UsesDirectory && root != null)
        {
            rosterPath = Path.Combine(root, "Известные устройства.json");
            try
            {
                if (File.Exists(rosterPath))
                {
                    directory = (Storage.Load<PortableContact[]>(rosterPath) ?? Array.Empty<PortableContact>())
                        .Where(KnownContact).ToArray();
                    rosterStamp = Wire.Json(directory);
                }
            }
            catch (Exception ex) when (Expected(ex)) { }
        }
        Task.Run(() => WaitForIncoming(receive));
        if (UsesDirectory)
        {
            Task.Run(CatalogLoop);
            Task.Run(EventLoop);
            Task.Run(() => WaitForIncoming(receive, standby: true));
            Task.Run(() => WaitForIncoming(receive, standby: true));
        }
        else Task.Run(() => WaitForIncoming(receive));
    }

    public void Refresh() { wake.Set(); catalogWake.Set(); }

    private bool KnownContact(PortableContact item) =>
        item != null && Wire.IsId(item.Id) && item.Id != profile.Id && !string.IsNullOrWhiteSpace(item.Name);

    private void SaveRoster(PortableContact[] contacts)
    {
        directory = contacts;
        if (rosterPath == null) return;
        try
        {
            var offline = contacts.Select(item => new PortableContact { Id = item.Id, Name = item.Name,
                Admin = item.Admin, Server = item.Server, Room = item.Room, Version = item.Version }).ToArray();
            string stamp = Wire.Json(offline);
            if (stamp == rosterStamp) return;
            Storage.Save(rosterPath, offline, true);
            rosterStamp = stamp;
        }
        catch (Exception ex) when (Expected(ex)) { }
    }

    private void ObserveVersion(string version)
    {
        if (version == null || version == Interlocked.Exchange(ref publishedVersion, version)) return;
        UpdateRequested?.Invoke();
    }

    private void WaitForIncoming(Action<Stream, NetworkView, Peer> receive, bool standby = false)
    {
        var retry = 1;
        while (!stopping.WaitOne(0))
        {
            if (standby && (!Connected || Volatile.Read(ref listenerSlots) < 3)) { stopping.WaitOne(450); continue; }
            IDisposable socket = null;
            SslStream stream = null;
            try
            {
                socket = Open(60_000, out stream);
                Wire.Write(stream, new RelayHello { Action = "listen", Id = profile.Id, Token = profile.Token, Enrollment = profile.Enrollment,
                    Name = profile.Name, Version = Releases.VersionNumber.ToString() });
                var acceptedReply = Wire.Read<Reply>(stream);
                var acceptedStatus = acceptedReply.Status;
                if (acceptedStatus == "pending")
                {
                    if (standby) { stopping.WaitOne(2200); continue; }
                    Interlocked.Exchange(ref registered, 0);
                    lock (rosterGate) if (directory.Length != 0) SaveRoster(Array.Empty<PortableContact>());
                    if (Version.TryParse(acceptedReply.PublishedVersion, out var latest) && latest > Releases.VersionNumber)
                    {
                        Interlocked.Exchange(ref bootstrapUntil, DateTime.UtcNow.AddSeconds(12).Ticks);
                        ObserveVersion(acceptedReply.PublishedVersion);
                    }
                    status = "Ожидает разрешения на сервере · " + profile.Name + " · " + profile.Id.Substring(0, 8);
                    Close(socket, stream);
                    socket = null;
                    stream = null;
                    WaitHandle.WaitAny(new WaitHandle[] { stopping, wake }, 2300);
                    continue;
                }
                if (acceptedStatus != "ok") throw new IOException("Сервер отклонил профиль.");
                if (!standby) Volatile.Write(ref listenerSlots, acceptedReply.ListenerSlots);
                bool justConnected = !Connected;
                Interlocked.Exchange(ref registered, DateTime.UtcNow.Ticks);
                ObserveVersion(acceptedReply.PublishedVersion);
                if (justConnected) catalogWake.Set();
                retry = 1;
                var offers = Wire.Read<Reply>(stream);
                if (offers.Status != "paired") continue;
                var view = View();
                var originating = view.Peers.FirstOrDefault(peer => peer.Id == offers.Peer);
                if (UsesDirectory && Wire.IsId(offers.Peer) && !string.IsNullOrWhiteSpace(offers.Name))
                    originating = new Peer { Id = offers.Peer, Name = offers.Name, Online = true, IsAdmin = offers.Admin, IsServer = offers.Server,
                        IsPublicApiCaller = offers.PublicApiCaller && offers.Peer == PublicServiceApi.Caller };
                if (originating == null || !capacity.Wait(0)) continue;
                var accepted = socket;
                var acceptedStream = stream;
                socket = null;
                stream = null;
                Task.Run(() =>
                {
                    try { receive(acceptedStream, view, originating); }
                    catch (Exception ex) when (Expected(ex)) { }
                    finally { Close(accepted, acceptedStream); capacity.Release(); }
                });
            }
            catch (Exception ex) when (Expected(ex))
            {
                if (standby) stopping.WaitOne(TimeSpan.FromSeconds(retry));
                else
                {
                    if (UsesDirectory) Interlocked.Exchange(ref registered, 0);
                    status = "Связь с узлом потеряна · " + ex.Message;
                    WaitHandle.WaitAny(new WaitHandle[] { stopping, wake }, TimeSpan.FromSeconds(retry));
                }
                retry = Math.Min(15, retry * 2);
            }
            finally { Close(socket, stream); }
        }
    }

    private void CatalogLoop()
    {
        var signals = new WaitHandle[] { stopping, catalogWake };
        do
        {
            if (!Connected) continue;
            try
            {
                var contacts = new List<PortableContact>();
                string after = null;
                do
                {
                    var socket = Open(4000, out var stream);
                    try
                    {
                        Wire.Write(stream, new RelayHello { Action = "directory", Id = profile.Id, Token = profile.Token, After = after });
                        var page = Wire.Read<Reply>(stream);
                        if (page.Status != "ok" || page.Contacts == null) throw new IOException("Список устройств недоступен.");
                        ObserveVersion(page.PublishedVersion);
                        admin = page.Admin;
                        server = page.Server;
                        displayName = page.Name;
                        if (page.Sequence > lastUpdateEpoch)
                        {
                            lastUpdateEpoch = page.Sequence;
                            UpdateRequested?.Invoke();
                        }
                        contacts.AddRange(page.Contacts.Where(KnownContact));
                        if (page.After != null && (!Wire.IsId(page.After) || string.CompareOrdinal(page.After, after) <= 0))
                            throw new IOException("Список устройств повреждён.");
                        after = page.After;
                    }
                    finally { Close(socket, stream); }
                } while (after != null && !stopping.WaitOne(0));
                lock (rosterGate)
                    if (Connected) SaveRoster(contacts.OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase).ToArray());
            }
            catch (Exception ex) when (Expected(ex))
            {
                directory = directory.Select(item => new PortableContact { Id = item.Id, Name = item.Name,
                    Room = item.Room, Admin = item.Admin, Server = item.Server, Version = item.Version }).ToArray();
            }
        } while (WaitHandle.WaitAny(signals, 5500) != 0);
    }

    public void Connect(Peer peer, int timeout, Action<Stream> action)
    {
        var socket = Open(timeout, out var stream);
        try
        {
            Wire.Write(stream, new RelayHello { Action = "dial", Id = profile.Id, Token = profile.Token, Target = peer.Id,
                Enrollment = peer.Id == UpdatePeer ? profile.Enrollment : null, Version = Releases.VersionNumber.ToString() });
            var answer = Wire.Read<Reply>(stream);
            if (answer.Status != "paired" || answer.Peer != peer.Id)
                throw new IOException(answer.Status == "denied" ? "Сервер ограничил связь между этими устройствами." : "Получатель сейчас не подключён к узлу.");
            action(stream);
        }
        finally { Close(socket, stream); }
    }

    internal Reply ClaimOwner(string privateKey) => Command(new RelayHello
        { Action = "admin-claim", Proof = OwnerProof.Sign(profile.Id, profile.Certificate, privateKey) });

    internal Reply Command(RelayHello message)
    {
        var socket = Open(message.Action == "service-api-funnel" ? 25_000 : 6500, out var stream);
        try
        {
            message.Id = profile.Id;
            message.Token = profile.Token;
            Wire.Write(stream, message);
            return Wire.Read<Reply>(stream);
        }
        finally { Close(socket, stream); }
    }

    private static string CloudAction(string action, bool shared) => (shared ? "shared-cloud-" : "cloud-") + action;

    internal Reply CloudPage(string after, bool shared = false, string folder = null, string folderAfter = null) =>
        RequireCloud(Command(new RelayHello { Action = CloudAction("list", shared), After = after, Folder = folder, FolderAfter = folderAfter }), "ok");

    internal void CloudUpload(string path, bool shared = false, string folder = null, Action sending = null)
        => SendCloudFile(CloudExchange, profile.Id, new RelayHello { Action = CloudAction("put", shared), Folder = folder }, path, sending);

    internal static void SendCloudFile(Action<RelayHello, Action<Stream>> exchange, string sender, RelayHello operation, string path, Action sending = null)
    {
        using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, Wire.BufferSize, FileOptions.SequentialScan))
        using (var hash = SHA256.Create())
        {
            string fingerprint = Wire.Hex(hash.ComputeHash(file));
            string name = Path.GetFileName(path);
            operation.Target = Wire.HashText(Wire.Json(new[] { sender, operation.Folder, name, fingerprint })).Substring(0, 32).ToLowerInvariant();
            operation.Name = name;
            operation.Size = file.Length;
            operation.Hash = fingerprint;
            exchange(operation, stream =>
            {
                var response = Wire.Read<Reply>(stream);
                if (response.Status == "saved") return;
                RequireCloud(response, "upload");
                if (response.Offset < 0 || response.Offset > file.Length) throw new InvalidDataException("Сервер прислал неверное смещение.");
                file.Position = response.Offset;
                if (response.Offset < file.Length) sending?.Invoke();
                Wire.Copy(file, stream, file.Length - response.Offset);
                RequireCloud(Wire.Read<Reply>(stream), "saved");
            });
        }
    }

    internal void CloudDownload(string id, string path, bool shared = false)
        => ReadCloudFile(CloudExchange, new RelayHello { Action = CloudAction("get", shared), Target = id }, path, shared ? PersonalCloud.ServerLimit : PersonalCloud.Limit);

    internal static void ReadCloudFile(Action<RelayHello, Action<Stream>> exchange, RelayHello operation, string path, long limit)
    {
        string id = operation.Target;
        if (!Wire.IsId(id)) throw new InvalidDataException("Недействительный идентификатор файла.");
        string temporary = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path)), ".windcontrol-cloud-" + id + ".part");
        try
        {
            using (var output = new FileStream(temporary, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None,
                Wire.BufferSize, FileOptions.SequentialScan))
            {
                operation.Offset = output.Length;
                exchange(operation, stream =>
                {
                    var response = RequireCloud(Wire.Read<Reply>(stream), "ok");
                    var file = response.Files?.SingleOrDefault();
                    if (file?.Id != id || file.Size < 0 || file.Size > limit ||
                        response.Offset < 0 || response.Offset > file.Size || response.Offset > output.Length)
                        throw new InvalidDataException("Сервер прислал неверные данные файла.");
                    output.SetLength(response.Offset);
                    output.Position = response.Offset;
                    Wire.Copy(stream, output, file.Size - response.Offset);
                    output.Flush(true);
                    if (Wire.IsHash(file.Hash))
                    {
                        output.Position = 0;
                        using (var hash = SHA256.Create())
                            if (!string.Equals(Wire.Hex(hash.ComputeHash(output)), file.Hash, StringComparison.OrdinalIgnoreCase))
                                throw new InvalidDataException("Контрольная сумма файла не совпала. Повторите скачивание.");
                    }
                });
            }
            if (File.Exists(path)) File.Replace(temporary, path, null);
            else File.Move(temporary, path);
        }
        catch (InvalidDataException) { Storage.TryDelete(temporary); throw; }
    }

    internal void CloudDelete(string id, bool shared = false) =>
        RequireCloud(Command(new RelayHello { Action = CloudAction("delete", shared), Target = id }), "ok");

    internal void CloudCreateFolder(string folder, bool shared) =>
        RequireCloud(Command(new RelayHello { Action = CloudAction("mkdir", shared), Folder = folder }), "ok");

    internal void CloudExchange(RelayHello request, Action<Stream> exchange)
    {
        var socket = Open(60_000, out var stream);
        try
        {
            request.Id = profile.Id;
            request.Token = profile.Token;
            Wire.Write(stream, request);
            exchange(stream);
        }
        finally { Close(socket, stream); }
    }

    internal static Reply RequireCloud(Reply response, string status)
    {
        if (response.Status == status) return response;
        throw new IOException(response.Status switch
        {
            "quota" => "В облаке не хватает места.",
            "missing" => "Файл уже недоступен или действие не разрешено.",
            "room-required" => "Владелец сети должен добавить это устройство в комнату.",
            "disk-unavailable" => "Владелец диска приостановил доступ или отключил носитель.",
            "unsupported" => "Для общего облака требуется обновление сервера WindControl.",
            "denied" => "Доступ к облаку не разрешён.",
            "checksum" => "Сервер отклонил файл: контрольная сумма не совпала.",
            "invalid-folder" => "Проверьте имя и вложенность папки.",
            _ => "Облако временно недоступно."
        });
    }

    internal void PublishActivity(NetworkActivity activity)
    {
        if (!UsesDirectory || !Connected || activities.Count >= 768) return;
        activities.Enqueue(activity);
        activityWake.Set();
    }

    internal void ShareActivity(string peer, bool open)
    {
        if (open ? activeShares.TryAdd(peer, 0) : activeShares.TryRemove(peer, out _))
            PublishActivity(new NetworkActivity { To = peer, Type = "stream", Lane = peer, Phase = open ? "active" : "end" });
    }

    private void EventLoop()
    {
        long sequence = 0;
        bool batch = false;
        long refreshShares = 0;
        var signals = new WaitHandle[] { stopping, activityWake };
        int interval = 1250;
        while (WaitHandle.WaitAny(signals, interval) != 0)
        {
            if (!Connected) { presence = null; Pulse = null; sequence = 0; continue; }
            try
            {
                if (!activities.IsEmpty && stopping.WaitOne(batch ? 45 : 130)) break;
                var buffered = new List<NetworkActivity>(32);
                activities.TryDequeue(out var pending);
                if (batch)
                    while (buffered.Count < 31 && activities.TryDequeue(out var more)) buffered.Add(more);
                long now = DateTime.UtcNow.Ticks;
                if (batch && now >= refreshShares)
                {
                    foreach (var id in activeShares.Keys)
                        if (buffered.Count < 31 && pending?.To != id && !buffered.Any(item => item.Type == "stream" && item.To == id))
                            buffered.Add(new NetworkActivity { To = id, Type = "stream", Lane = id, Phase = "active" });
                    refreshShares = now + TimeSpan.FromSeconds(4).Ticks;
                }
                if (!batch && pending?.Phase == "end") pending = null;
                if (!batch && pending?.Phase == "active" && pending.Type == "laser")
                    pending = new NetworkActivity { To = pending.To, Lane = pending.Lane, Type = "laser", Size = pending.Size };
                var response = Command(new RelayHello { Action = "events", Since = sequence, Activity = pending,
                    Activities = batch && buffered.Count != 0 ? buffered.ToArray() : null, ActivityVersion = 2 });
                if (response.Status != "ok") { interval = 20_000; continue; }
                batch = response.ActivityVersion == 2;
                Pulse = response.Pulse;
                var next = response.Presence == null ? null : new HashSet<string>(response.Presence, StringComparer.Ordinal);
                var previous = presence;
                presence = next;
                if (next != null && (previous == null || !previous.SetEquals(next))) catalogWake.Set();
                sequence = response.Sequence;
                foreach (var item in response.Activities ?? Array.Empty<NetworkActivity>()) Observed?.Invoke(item);
                interval = activities.IsEmpty ? (batch ? 1050 : 1600) : batch ? 55 : 145;
            }
            catch (Exception ex) when (Expected(ex)) { presence = null; Pulse = null; sequence = 0; interval = 3500; }
        }
    }

    private IDisposable Open(int timeout, out SslStream stream)
    {
        var addresses = new[] { profile.Host, profile.LocalHost }.Concat(profile.LocalHosts ?? Array.Empty<string>())
            .Where(item => !string.IsNullOrWhiteSpace(item)).Distinct(StringComparer.OrdinalIgnoreCase).Take(7).ToArray();
        var local = HostIdentity.LocalNetworks();
        var routes = addresses.Where(item => OnLink(item, local)).Concat(gateway == null ? Array.Empty<string>() : new[] { "" })
            .Concat(addresses);
        if (workingHost != null) routes = new[] { workingHost }.Concat(routes);
        Exception failure = null;
        foreach (string route in routes.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (stopping.WaitOne(0)) break;
            if (route.Length == 0)
            {
                try { return OpenGateway(timeout, out stream); }
                catch (Exception ex) when (Expected(ex)) { failure = ex; }
                continue;
            }
            var ports = new[] { profile.Port }.Concat(profile.AlternatePorts ?? Array.Empty<int>())
                .Concat(profile.Port == 8443 ? new[] { 8444 } : profile.Port == 8444 ? new[] { 8443 } : Array.Empty<int>())
                .Where(port => port > 0 && port <= 65535).Distinct().Take(4);
            if (route == workingHost && workingPort != 0) ports = new[] { workingPort }.Concat(ports).Distinct();
            foreach (int port in ports)
            {
                try { return OpenAt(route, port, timeout, OnLink(route, local) ? 3000 : 8500, out stream); }
                catch (Exception ex) when (Expected(ex)) { failure = ex; }
            }
        }
        stream = null;
        if (failure is AuthenticationException) throw new AuthenticationException("Сертификат WindControl не совпал с профилем.", failure);
        throw new IOException(gateway == null ? "Узел WindControl недоступен по адресам профиля." : "Узел WindControl недоступен через шлюз и локальные адреса.", failure);
    }

    private static bool OnLink(string candidate, System.Net.NetworkInformation.UnicastIPAddressInformation[] interfaces)
    {
        if (!IPAddress.TryParse(candidate, out var address) || address.AddressFamily != AddressFamily.InterNetwork) return false;
        if (IPAddress.IsLoopback(address)) return true;
        var remote = address.GetAddressBytes();
        return interfaces.Any(network =>
        {
            var own = network.Address.GetAddressBytes();
            var mask = network.IPv4Mask.GetAddressBytes();
            return Enumerable.Range(0, 4).All(i => (remote[i] & mask[i]) == (own[i] & mask[i]));
        });
    }

    private IDisposable OpenGateway(int timeout, out SslStream stream)
    {
        var tunnel = GatewayApi.Session(gateway, false, profile.GatewaySecret);
        stream = null;
        open.TryAdd(tunnel, 0);
        try
        {
            if (stopping.WaitOne(0)) throw new ObjectDisposedException(nameof(Portable));
            tunnel.ReadTimeout = tunnel.WriteTimeout = 12_000;
            stream = Secure(tunnel, gateway.Host);
            tunnel.ReadTimeout = tunnel.WriteTimeout = Math.Max(timeout, 12_000);
            workingHost = "";
            return tunnel;
        }
        catch { Close(tunnel, stream); throw; }
    }

    private TcpClient OpenAt(string address, int port, int timeout, int dialLimit, out SslStream stream)
    {
        var socket = new TcpClient();
        stream = null;
        open.TryAdd(socket, 0);
        try
        {
            if (stopping.WaitOne(0)) throw new ObjectDisposedException(nameof(Portable));
            var connect = socket.ConnectAsync(address, port);
            if (!connect.Wait(Math.Min(timeout, dialLimit)))
            {
                connect.ContinueWith(task => { _ = task.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
                throw new IOException("Сервер обмена не ответил.");
            }
            socket.NoDelay = true;
            socket.ReceiveTimeout = Math.Min(5000, timeout);
            socket.SendTimeout = Math.Min(5000, timeout);
            stream = Secure(socket.GetStream(), address);
            socket.ReceiveTimeout = timeout;
            socket.SendTimeout = timeout;
            workingPort = port;
            workingHost = address;
            return socket;
        }
        catch { Close(socket, stream); throw; }
    }

    private SslStream Secure(Stream underlying, string host)
    {
        var stream = new SslStream(underlying, false, (_, certificate, __, ___) =>
        {
            if (certificate == null) return false;
            using (var hash = SHA256.Create())
                return string.Equals(Wire.Hex(hash.ComputeHash(certificate.GetRawCertData())), profile.Certificate, StringComparison.OrdinalIgnoreCase);
        });
        try { stream.AuthenticateAsClient(host, null, SslProtocols.Tls12, false); return stream; }
        catch { stream.Dispose(); throw; }
    }

    private void Close(IDisposable socket, Stream stream)
    {
        if (socket != null) open.TryRemove(socket, out _);
        try { stream?.Dispose(); } catch (IOException) { }
        socket?.Dispose();
    }

    private static bool Expected(Exception ex) => ex is IOException || ex is SocketException || ex is AuthenticationException ||
        ex is AggregateException || ex is ArgumentException || ex is InvalidOperationException || ex is CryptographicException || ex is UnauthorizedAccessException || ex is WebException;

    public void Dispose()
    {
        stopping.Set();
        foreach (var socket in open.Keys) socket.Dispose();
    }
}
