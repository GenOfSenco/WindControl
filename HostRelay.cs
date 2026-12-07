using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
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

internal sealed partial class HostRelay : IDisposable
{
    private readonly HostIdentity identity;
    private readonly string releaseKey;
    private readonly TcpListener listener;
    private readonly IPAddress listenAddress;
    private TcpListener standby;
    private DateTime retryStandby;
    private readonly ConcurrentDictionary<TcpClient, byte> connections = new ConcurrentDictionary<TcpClient, byte>();
    private readonly SortedDictionary<string, Device> devices = new SortedDictionary<string, Device>(StringComparer.Ordinal);
    private readonly Dictionary<string, PendingDevice> pending = new Dictionary<string, PendingDevice>(StringComparer.Ordinal);
    private readonly object gate = new object();
    private readonly SemaphoreSlim publication = new SemaphoreSlim(1, 1);
    private readonly PersonalCloud cloud;
    private readonly PersonalCloud sharedCloud;
    private readonly PersonalCloud commonCloud;
    private readonly string personalPath, commonPath;
    private readonly OwnerIntake ownerIntake;
    private readonly PublicServiceApi serviceApi;
    private readonly Dictionary<string, PersonalInvite> invitations;
    private readonly HostMetrics metrics;
    private int connectionLimit = 64;
    private int activeConnections;
    private int activeTransfers;
    private bool draining;
    private volatile string publishedVersion;
    private int disposed;

    public int Port { get; }
    public string Error { get; private set; }
    public bool TransferInProgress => Volatile.Read(ref activeTransfers) > 0;
    internal bool TryBeginRestart()
    {
        lock (gate)
        {
            if (disposed != 0 || draining || activeTransfers != 0) return false;
            draining = true;
            return true;
        }
    }

    internal void CancelRestart() { lock (gate) draining = false; }

    private bool BeginTransfer()
    {
        lock (gate)
        {
            if (disposed != 0 || draining) return false;
            Interlocked.Increment(ref activeTransfers);
            return true;
        }
    }

    public int ConnectedDevices
    {
        get { lock (gate) return devices.Values.Count(device => device.Sockets.Count > 0); }
    }

    public HostRelay(HostIdentity identity, IPAddress address, int port, string releaseKey = null, bool serverVolumes = false,
        bool personal = false, int publicApiPort = PublicServiceApi.LoopbackPort)
    {
        this.identity = identity;
        this.releaseKey = releaseKey;
        if (personal) invitations = new Dictionary<string, PersonalInvite>(StringComparer.Ordinal);
        string previous = Path.Combine(identity.Root, "Облако");
        string installation = identity.CertificateHash().Substring(0, 20);
        personalPath = serverVolumes ? VolumePath("D:\\", installation, "Personal", previous) : previous;
        commonPath = Path.Combine(identity.Root, "Общее облако");
        if (serverVolumes && !string.Equals(Path.GetPathRoot(commonPath), "C:\\", StringComparison.OrdinalIgnoreCase))
            commonPath = VolumePath("C:\\", installation, "Shared", commonPath);
        cloud = new PersonalCloud(personalPath, total: PersonalCloud.ServerLimit, legacy: personalPath == previous ? null : previous);
        commonCloud = new PersonalCloud(commonPath, PersonalCloud.ServerLimit);
        sharedCloud = new PersonalCloud(Path.Combine(identity.Root, "Общие папки"));
        ownerIntake = new OwnerIntake(Path.Combine(identity.Root, "Лимиты входящих"));
        listenAddress = address;
        publishedVersion = Releases.Published(identity.ReleasesDirectory)?.Version;
        foreach (var device in identity.ReadApproved()) devices.Add(device.Id, new Device(device));
        LoadAccessPolicy();
        SetConnectionLimit();
        listener = new TcpListener(address, port) { ExclusiveAddressUse = true };
        listener.Start(32);
        metrics = new HostMetrics();
        Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        serviceApi = new PublicServiceApi(identity.Root, CallPublicService, publicApiPort);
        Task.Run(() => Accept(listener, true));
    }

    private static string VolumePath(string drive, string installation, string folder, string fallback)
    {
        string path = Path.Combine(drive, "WindControlData", installation, folder);
        try
        {
            if (!new DriveInfo(drive).IsReady) return fallback;
            Directory.CreateDirectory(path);
            return path;
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { return fallback; }
    }

    internal void MaintainPortPair()
    {
        if (Port != 8443 && Port != 8444) return;
        lock (gate)
        {
            if (disposed != 0 || standby != null || DateTime.UtcNow < retryStandby) return;
            retryStandby = DateTime.UtcNow.AddSeconds(3);
            var other = new TcpListener(listenAddress, Port == 8443 ? 8444 : 8443) { ExclusiveAddressUse = true };
            try { other.Start(32); }
            catch (SocketException) { other.Stop(); return; }
            standby = other;
            _ = Task.Run(() => Accept(other, false));
        }
    }

    private async Task Accept(TcpListener endpoint, bool primary)
    {
        try
        {
            while (Volatile.Read(ref disposed) == 0)
            {
                var socket = await endpoint.AcceptTcpClientAsync().ConfigureAwait(false);
                if (Interlocked.Increment(ref activeConnections) > Volatile.Read(ref connectionLimit))
                { Interlocked.Decrement(ref activeConnections); socket.Dispose(); continue; }
                connections.TryAdd(socket, 0);
                if (Volatile.Read(ref disposed) != 0) socket.Close();
                _ = Task.Run(() => Serve(socket));
            }
        }
        catch (Exception ex) when (ex is SocketException || ex is ObjectDisposedException || ex is InvalidOperationException)
        {
            if (Volatile.Read(ref disposed) == 0 && primary) Error = ex.GetBaseException().Message;
        }
        finally
        {
            if (!primary)
            {
                endpoint.Stop();
                lock (gate) if (standby == endpoint) standby = null;
            }
        }
    }

    private async Task Serve(TcpClient socket)
    {
        Device authenticated = null;
        try
        {
            socket.NoDelay = true;
            socket.ReceiveTimeout = 5000;
            socket.SendTimeout = 10000;
            using (var stream = new SslStream(socket.GetStream(), false))
            {
                var handshake = stream.AuthenticateAsServerAsync(identity.Certificate, false, SslProtocols.Tls12, false);
                await AwaitWithin(handshake, 5000).ConfigureAwait(false);
                var hello = Wire.Read<RelayHello>(stream);
                if (!Wire.IsId(hello.Id) || hello.Id == Portable.UpdatePeer || hello.Id == PublicServiceApi.Caller || !Wire.IsHash(hello.Token)) return;
                string tokenHash = Wire.HashText(hello.Token);
                string denial;
                bool bootstrap = false;
                lock (gate)
                {
                    denial = "denied";
                    if (devices.TryGetValue(hello.Id, out var device))
                    {
                        if (Matches(device.Profile.TokenHash, tokenHash) && device.Sockets.Count < 16)
                        {
                            device.Sockets.Add(socket);
                            authenticated = device;
                            if (hello.Action == "listen" && Version.TryParse(hello.Version, out var version))
                                device.ClientVersion = version.ToString();
                        }
                    }
                    else if (hello.Action == "listen")
                        denial = invitations == null
                            ? Matches(identity.Enrollment, hello.Enrollment) ? RequestApproval(hello, tokenHash) : "denied"
                            : RequestInvitedApproval(hello, tokenHash);
                    else if (invitations == null && hello.Action == "dial" && hello.Target == Portable.UpdatePeer &&
                        Matches(identity.Enrollment, hello.Enrollment) && pending.TryGetValue(hello.Id, out var request) &&
                        DateTime.UtcNow - request.LastSeen < TimeSpan.FromSeconds(30) && Matches(request.Profile.TokenHash, tokenHash))
                        bootstrap = true;
                }
                if (authenticated == null)
                {
                    if (bootstrap && BeginTransfer())
                    {
                        try { ServeRelease(stream, null); }
                        finally { Interlocked.Decrement(ref activeTransfers); }
                    }
                    else Wire.Write(stream, new Reply { Status = denial, PublishedVersion = denial == "pending" ? publishedVersion : null });
                    return;
                }
                switch (hello.Action)
                {
                    case "service-api-enable" when authenticated.Profile.Admin:
                        Wire.Write(stream, serviceApi.Configure(string.IsNullOrWhiteSpace(hello.Value) ? null : hello.Value));
                        break;
                    case "service-api-funnel" when authenticated.Profile.Admin:
                        Wire.Write(stream, ServiceApiFunnel.Configure(serviceApi));
                        break;
                    case "service-api-disable" when authenticated.Profile.Admin:
                        Wire.Write(stream, serviceApi.Disable());
                        break;
                    case "service-api-list":
                    case "service-api-create":
                    case "service-api-revoke":
                        Wire.Write(stream, serviceApi.KeyCommand(authenticated.Profile.Id, hello.Action, hello.Target, hello.Api));
                        break;
                    case "listen": await WaitForPeer(authenticated, stream, socket).ConfigureAwait(false); break;
                    case "directory": Wire.Write(stream, DirectoryPage(hello.Id, hello.After)); break;
                    case "events": Wire.Write(stream, ExchangeEvents(authenticated.Profile, hello)); break;
                    case "cloud-list":
                    case "cloud-put":
                    case "cloud-get":
                    case "cloud-delete":
                    case "cloud-mkdir":
                        if (!BeginTransfer()) { Wire.Write(stream, new Reply { Status = "busy" }); break; }
                        try { cloud.Serve(authenticated.Profile.Id, hello, stream); }
                        finally { Interlocked.Decrement(ref activeTransfers); }
                        break;
                    case "shared-cloud-list":
                    case "shared-cloud-put":
                    case "shared-cloud-get":
                    case "shared-cloud-delete":
                    case "shared-cloud-mkdir":
                        if (!BeginTransfer()) { Wire.Write(stream, new Reply { Status = "busy" }); break; }
                        try
                        {
                            hello.Action = hello.Action.Substring("shared-".Length);
                            commonCloud.Serve("common", hello, stream, hello.Id, "Общее облако");
                        }
                        finally { Interlocked.Decrement(ref activeTransfers); }
                        break;
                    case "cloud-layout" when authenticated.Profile.Admin:
                        Wire.Write(stream, new Reply { Status = "ok", PersonalDrive = Path.GetPathRoot(personalPath), SharedDrive = Path.GetPathRoot(commonPath),
                            Limit = PersonalCloud.ServerLimit });
                        break;
                    case "server-startup-status" when authenticated.Profile.Admin:
                        var startup = HostStartup.Status(identity.Root);
                        Wire.Write(stream, new Reply { Status = "ok", Version = Releases.VersionNumber.ToString(),
                            StartupAtLogon = startup.AtLogon, StartupAtBoot = startup.AtBoot, StartupVerified = HostStartup.BootVerified(identity.Root),
                            TunnelAtBoot = startup.TunnelAtBoot, Note = startup.Note });
                        break;
                    case "room-cloud-list":
                    case "room-cloud-put":
                    case "room-cloud-get":
                    case "room-cloud-delete":
                        string room;
                        lock (gate) room = authenticated.Profile.Room;
                        if (string.IsNullOrEmpty(room)) { Wire.Write(stream, new Reply { Status = "room-required" }); break; }
                        if (!BeginTransfer()) { Wire.Write(stream, new Reply { Status = "busy" }); break; }
                        try
                        {
                            hello.Action = hello.Action.Substring("room-".Length);
                            sharedCloud.Serve(Wire.HashText(room.ToUpperInvariant()).Substring(0, 32), hello, stream, hello.Id, room);
                        }
                        finally { Interlocked.Decrement(ref activeTransfers); }
                        break;
                    case "dial" when hello.Target == Portable.UpdatePeer:
                        if (!BeginTransfer()) { Wire.Write(stream, new Reply { Status = "busy" }); break; }
                        try { ServeRelease(stream, authenticated.Profile); }
                        finally { Interlocked.Decrement(ref activeTransfers); }
                        break;
                    case "dial" when hello.Target != hello.Id && Wire.IsId(hello.Target):
                        if (!BeginTransfer()) { Wire.Write(stream, new Reply { Status = "busy" }); break; }
                        try { await Connect(hello.Target, authenticated.Profile, stream, socket).ConfigureAwait(false); }
                        finally { Interlocked.Decrement(ref activeTransfers); }
                        break;
                    default: Wire.Write(stream, AdministrativeRequest(authenticated.Profile, hello)); break;
                }
            }
        }
        catch (Exception ex) when (Expected(ex)) { }
        finally
        {
            if (authenticated != null) lock (gate) authenticated.Sockets.Remove(socket);
            connections.TryRemove(socket, out _);
            socket.Dispose();
            Interlocked.Decrement(ref activeConnections);
        }
    }

    private async Task WaitForPeer(Device device, Stream stream, TcpClient socket)
    {
        var waiter = new Waiter(stream, socket);
        lock (gate)
        {
            if (device.Waiting.Count >= 3)
            {
                foreach (var old in device.Waiting.Where(waiting => SocketEnded(waiting.Socket)).ToArray())
                {
                    RemoveWaiter(device, old);
                    old.Ready.TrySetResult(false);
                    old.Finished.TrySetResult(false);
                }
            }
            if (device.Waiting.Count >= 3) return;
            device.Waiting.Add(waiter);
            device.LastListening = DateTime.UtcNow;
            device.ListenerAvailable.TrySetResult(true);
        }
        try
        {
            // A dial waits for this acknowledgement before it writes into the same TLS stream.
            Wire.Write(stream, new Reply { Status = "ok", PublishedVersion = publishedVersion, ListenerSlots = 3 });
            waiter.Ready.TrySetResult(true);
            var finished = waiter.Finished.Task;
            await Task.WhenAny(finished, Task.Delay(28_000)).ConfigureAwait(false);
            bool expired;
            lock (gate) expired = RemoveWaiter(device, waiter);
            if (expired) Wire.Write(stream, new Reply { Status = "renew" });
            else await finished.ConfigureAwait(false);
        }
        finally
        {
            waiter.Ready.TrySetResult(false);
            lock (gate) RemoveWaiter(device, waiter);
        }
    }

    private async Task Connect(string target, ApprovedDevice source, Stream sender, TcpClient socket)
    {
        bool allowed, limited;
        lock (gate)
        {
            allowed = CanConnect(source.Id, target);
            limited = allowed && !source.Admin && !source.Server && devices[target].Profile.Admin;
        }
        if (!allowed) { Wire.Write(sender, new Reply { Status = "denied" }); return; }
        Request preflight = null;
        if (limited)
        {
            Wire.Write(sender, new Reply { Status = "paired", Peer = target });
            preflight = Wire.Read<Request>(sender);
            if (preflight.Protocol != 1 || preflight.Target != target ||
                preflight.Action is not ("ping" or "service-list" or "service-info" or "service-call") &&
                (preflight.Action != "send" || preflight.Offer?.IsValid() != true))
            { Wire.Write(sender, new Reply { Status = "denied" }); return; }
        }
        var patience = Stopwatch.StartNew();
        for (;;)
        {
            var waiter = await TakeWaiter(source.Id, target, patience).ConfigureAwait(false);
            if (waiter == null)
            {
                Wire.Write(sender, new Reply { Status = "offline" });
                return;
            }
            try
            {
                if (!await waiter.Ready.Task.ConfigureAwait(false)) continue;
                if (preflight?.Action == "send")
                {
                    string status = ownerIntake.Reserve(source.Id, target, preflight.Offer);
                    if (status != "ok")
                    {
                        Wire.Write(waiter.Stream, new Reply { Status = "renew" });
                        Wire.Write(sender, new Reply { Status = status });
                        return;
                    }
                }
                try { Wire.Write(waiter.Stream, new Reply { Status = "paired", Peer = source.Id, Name = source.Name, Admin = source.Admin, Server = source.Server }); }
                catch (Exception ex) when (Expected(ex)) { continue; }
                if (preflight == null) Wire.Write(sender, new Reply { Status = "paired", Peer = target });
                else Wire.Write(waiter.Stream, preflight);
                var a = Pipe(sender, waiter.Stream);
                var b = Pipe(waiter.Stream, sender);
                await Task.WhenAny(a, b).ConfigureAwait(false);
                socket.Close();
                waiter.Socket.Close();
                try { await Task.WhenAll(a, b).ConfigureAwait(false); }
                catch (Exception ex) when (Expected(ex)) { }
                return;
            }
            finally { waiter.Finished.TrySetResult(true); }
        }
    }

    private async Task<Waiter> TakeWaiter(string source, string target, Stopwatch patience)
    {
        for (;;)
        {
            Task available;
            int remaining;
            lock (gate)
            {
                if ((source != PublicServiceApi.Caller && !CanConnect(source, target)) || !devices.TryGetValue(target, out var device)) return null;
                if (device.Waiting.Count > 0)
                {
                    var waiter = device.Waiting[0];
                    RemoveWaiter(device, waiter);
                    return waiter;
                }
                remaining = 650 - (int)patience.ElapsedMilliseconds;
                if (remaining <= 0 || DateTime.UtcNow - device.LastListening > TimeSpan.FromSeconds(3)) return null;
                available = device.ListenerAvailable.Task;
            }
            if (await Task.WhenAny(available, Task.Delay(remaining)).ConfigureAwait(false) != available) return null;
        }
    }

    private async Task<Reply> CallPublicService(string provider, ServiceQuery query)
    {
        if (!BeginTransfer()) return new Reply { Status = "service-busy" };
        try
        {
            var waiting = await TakeWaiter(PublicServiceApi.Caller, provider, Stopwatch.StartNew()).ConfigureAwait(false);
            if (waiting == null) return new Reply { Status = "offline" };
            try
            {
                if (!await waiting.Ready.Task.ConfigureAwait(false)) return new Reply { Status = "offline" };
                waiting.Socket.ReceiveTimeout = 16_000;
                Wire.Write(waiting.Stream, new Reply { Status = "paired", Peer = PublicServiceApi.Caller,
                    Name = "HTTP API", PublicApiCaller = true });
                Wire.Write(waiting.Stream, new Request { Action = "service-public-call", Target = provider, Service = query });
                return Wire.Read<Reply>(waiting.Stream);
            }
            catch (Exception ex) when (Expected(ex)) { return new Reply { Status = "offline" }; }
            finally { waiting.Finished.TrySetResult(true); }
        }
        finally { Interlocked.Decrement(ref activeTransfers); }
    }

    private static bool RemoveWaiter(Device device, Waiter waiter)
    {
        if (!device.Waiting.Remove(waiter)) return false;
        if (device.Waiting.Count == 0) device.ListenerAvailable = NewSignal();
        return true;
    }

    private static bool SocketEnded(TcpClient client)
    {
        try { var socket = client.Client; return socket == null || socket.Poll(0, SelectMode.SelectRead) && socket.Available == 0; }
        catch (Exception ex) when (Expected(ex)) { return true; }
    }

    private static TcpClient[] DetachSockets(Device device)
    {
        foreach (var waiter in device.Waiting)
        {
            waiter.Ready.TrySetResult(false);
            waiter.Finished.TrySetResult(false);
        }
        device.Waiting.Clear();
        device.ListenerAvailable = NewSignal();
        device.LastListening = device.LastPresence = DateTime.MinValue;
        return device.Sockets.ToArray();
    }

    private static TaskCompletionSource<bool> NewSignal() => new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

    private void ServeRelease(Stream stream, ApprovedDevice caller)
    {
        Wire.Write(stream, new Reply { Status = "paired", Peer = Portable.UpdatePeer });
        var request = Wire.Read<Request>(stream);
        if (request.Protocol != 1 || request.Target != Portable.UpdatePeer) return;
        switch (request.Action)
        {
            case "manifest":
            case "release":
                Releases.Serve(identity.ReleasesDirectory, request, stream);
                break;
            case "update-status":
                if (caller == null) { Wire.Write(stream, new Reply { Status = "denied" }); break; }
                Wire.Write(stream, new Reply { Status = "ok", Version = Releases.VersionNumber.ToString(),
                    PublishedVersion = publishedVersion, Note = Releases.State(identity.Root).Notice });
                break;
            case "publish-update":
                if (caller?.Admin != true) { Wire.Write(stream, new Reply { Status = "admin-required" }); return; }
                if (string.IsNullOrEmpty(releaseKey)) { Wire.Write(stream, new Reply { Status = "publisher-not-configured" }); return; }
                if (!publication.Wait(0)) { Wire.Write(stream, new Reply { Status = "busy" }); return; }
                try { Releases.ReceivePublication(identity.ReleasesDirectory, identity.Root, releaseKey, request.Release, stream); }
                finally
                {
                    try { publishedVersion = Releases.Published(identity.ReleasesDirectory)?.Version; }
                    finally { publication.Release(); }
                }
                break;
            default:
                Wire.Write(stream, new Reply { Status = "unsupported" });
                break;
        }
    }

    private static async Task Pipe(Stream source, Stream destination)
    {
        var buffer = new byte[Wire.BufferSize];
        for (;;)
        {
            var read = source.ReadAsync(buffer, 0, buffer.Length);
            await AwaitWithin(read, 120_000).ConfigureAwait(false);
            int count = await read.ConfigureAwait(false);
            if (count == 0) return;
            await AwaitWithin(destination.WriteAsync(buffer, 0, count), 120_000).ConfigureAwait(false);
        }
    }

    private static async Task AwaitWithin(Task task, int limit)
    {
        if (!task.IsCompleted)
        {
            using (var timeout = new CancellationTokenSource())
            {
                var delay = Task.Delay(limit, timeout.Token);
                if (await Task.WhenAny(task, delay).ConfigureAwait(false) != task)
                {
                    _ = task.ContinueWith(failure => { _ = failure.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
                    throw new IOException("Истекло время ожидания соединения.");
                }
                timeout.Cancel();
            }
        }
        await task.ConfigureAwait(false);
    }

    private static bool Matches(string expected, string actual)
    {
        if (actual == null || actual.Length != expected.Length) return false;
        int difference = 0;
        for (int i = 0; i < expected.Length; i++) difference |= expected[i] ^ actual[i];
        return difference == 0;
    }

    private static bool Expected(Exception ex) => ex is IOException || ex is SocketException || ex is AuthenticationException ||
        ex is InvalidOperationException || ex is ArgumentException || ex is CryptographicException || ex is UnauthorizedAccessException;

    private string RequestApproval(RelayHello hello, string tokenHash)
    {
        if (pending.TryGetValue(hello.Id, out var existing))
        {
            if (!Matches(existing.Profile.TokenHash, tokenHash)) return "denied";
            existing.LastSeen = DateTime.UtcNow;
            return "pending";
        }
        RemoveStaleRequests();
        if (pending.Count >= 256) return "busy";
        string name = new string((hello.Name ?? "").Take(64).Where(c => !char.IsControl(c)).ToArray()).Trim();
        if (name.Length == 0) name = "Устройство";
        pending.Add(hello.Id, new PendingDevice(new ApprovedDevice { Id = hello.Id, TokenHash = tokenHash, Name = name }));
        return "pending";
    }

    internal string IssueInvitation()
    {
        lock (gate)
        {
            if (invitations == null) throw new InvalidOperationException("Этот узел не использует разовые приглашения.");
            PruneInvitations();
            if (invitations.Count >= 64) throw new IOException("Слишком много активных приглашений.");
            string token = Wire.NewToken();
            invitations.Add(Wire.HashText(token), new PersonalInvite { Expires = DateTime.UtcNow.AddMinutes(30) });
            return token;
        }
    }

    internal void RevokeInvitations()
    {
        lock (gate)
        {
            if (invitations == null) return;
            foreach (var invitation in invitations.Values)
                if (invitation.Device != null) pending.Remove(invitation.Device);
            invitations.Clear();
        }
    }

    private void PruneInvitations()
    {
        foreach (var key in invitations.Where(entry => entry.Value.Expires <= DateTime.UtcNow).Select(entry => entry.Key).ToArray())
        {
            var invitation = invitations[key];
            if (invitation.Device != null) pending.Remove(invitation.Device);
            invitations.Remove(key);
        }
    }

    private string RequestInvitedApproval(RelayHello hello, string tokenHash)
    {
        PruneInvitations();
        if (!Wire.IsHash(hello.Enrollment) || !invitations.TryGetValue(Wire.HashText(hello.Enrollment), out var invitation))
            return "denied";
        if (invitation.Device != null &&
            (invitation.Device != hello.Id || !Matches(invitation.DeviceToken, tokenHash))) return "denied";
        if (pending.ContainsKey(hello.Id) && invitation.Device == null) return "denied";
        string result = RequestApproval(hello, tokenHash);
        if (result == "pending")
        {
            invitation.Device = hello.Id;
            invitation.DeviceToken = tokenHash;
        }
        return result;
    }

    private sealed class PersonalInvite
    {
        public DateTime Expires { get; set; }
        public string Device { get; set; }
        public string DeviceToken { get; set; }
    }

    private void RemoveStaleRequests()
    {
        if (invitations != null) PruneInvitations();
        DateTime cutoff = DateTime.UtcNow.AddMinutes(-15);
        foreach (var stale in pending.Where(pair => pair.Value.LastSeen < cutoff).Select(pair => pair.Key).ToArray()) pending.Remove(stale);
    }

    internal ContactRow[] Contacts()
    {
        lock (gate)
        {
            RemoveStaleRequests();
            return pending.Values.Select(row => new ContactRow(row.Profile.Id, row.Profile.Name, true, false))
                .Concat(devices.Values.Select(row => new ContactRow(row.Profile.Id, row.Profile.Name, false, IsOnline(row, DateTime.UtcNow)))).ToArray();
        }
    }

    internal void Approve(string id, string room = null)
    {
        lock (gate)
        {
            if (!pending.TryGetValue(id, out var request)) return;
            request.Profile.Room = room;
            identity.Remember(request.Profile);
            devices.Add(id, new Device(request.Profile));
            pending.Remove(id);
            if (invitations != null)
                foreach (var key in invitations.Where(entry => entry.Value.Device == id).Select(entry => entry.Key).ToArray())
                    invitations.Remove(key);
            SetConnectionLimit();
        }
    }

    internal void ApproveLocal(PortableProfile profile, bool owner = false)
    {
        lock (gate)
        {
            string hash = Wire.HashText(profile.Token);
            if (devices.TryGetValue(profile.Id, out var approved))
            {
                if (!Matches(approved.Profile.TokenHash, hash)) throw new InvalidDataException("Профиль клиента сервера изменился.");
                if (!approved.Profile.Server || owner && !approved.Profile.Admin)
                {
                    approved.Profile.Server = true;
                    if (owner) approved.Profile.Admin = true;
                    identity.Remember(approved.Profile);
                }
                return;
            }
            var local = new ApprovedDevice { Id = profile.Id, Name = profile.Name, TokenHash = hash, Server = true, Admin = owner };
            identity.Remember(local);
            devices.Add(local.Id, new Device(local));
            pending.Remove(local.Id);
            SetConnectionLimit();
        }
    }

    internal void Revoke(string id)
    {
        TcpClient[] close;
        lock (gate)
        {
            if (!devices.TryGetValue(id, out var device)) return;
            identity.Forget(id);
            devices.Remove(id);
            SetConnectionLimit();
            close = DetachSockets(device);
        }
        foreach (var socket in close) socket.Close();
    }

    private Reply DirectoryPage(string ownId, string after)
    {
        lock (gate)
        {
            if (!devices.TryGetValue(ownId, out var current)) return new Reply { Status = "denied" };
            var page = devices.Where(item => item.Key != ownId && string.CompareOrdinal(item.Key, after) > 0)
                .Where(item => CanSee(ownId, item.Key)).Take(101).Select(item => Contact(item.Value)).ToArray();
            return new Reply { Status = "ok", Contacts = page.Take(100).ToArray(), After = page.Length > 100 ? page[99].Id : null,
                PublishedVersion = publishedVersion, Admin = current.Profile.Admin, Server = current.Profile.Server, Name = current.Profile.Name,
                Sequence = updateEpoch };
        }
    }

    private void SetConnectionLimit() => Volatile.Write(ref connectionLimit, (int)Math.Min(int.MaxValue, 64L + devices.Count * 5L));

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        serviceApi.Dispose();
        metrics.Dispose();
        listener.Stop();
        bool resetIdle;
        lock (gate) { standby?.Stop(); resetIdle = draining && activeTransfers == 0; }
        foreach (var socket in connections.Keys)
        {
            if (resetIdle)
                try { socket.LingerState = new LingerOption(true, 0); }
                catch (Exception ex) when (Expected(ex)) { }
            socket.Close();
        }
    }

    private sealed class Device
    {
        public readonly ApprovedDevice Profile;
        public readonly List<Waiter> Waiting = new List<Waiter>();
        public readonly HashSet<TcpClient> Sockets = new HashSet<TcpClient>();
        public TaskCompletionSource<bool> ListenerAvailable = NewSignal();
        public DateTime LastListening;
        public DateTime LastPresence;
        public string ClientVersion;
        public Device(ApprovedDevice profile) { Profile = profile; }
    }

    private sealed class PendingDevice
    {
        public readonly ApprovedDevice Profile;
        public DateTime LastSeen = DateTime.UtcNow;
        public PendingDevice(ApprovedDevice profile) { Profile = profile; }
    }

    private sealed class Waiter
    {
        public readonly Stream Stream;
        public readonly TcpClient Socket;
        public readonly TaskCompletionSource<bool> Ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource<bool> Finished = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        public Waiter(Stream stream, TcpClient socket) { Stream = stream; Socket = socket; }
    }
}

internal sealed class ContactRow
{
    public string Id { get; }
    public string Name { get; }
    public bool Pending { get; }
    public bool Online { get; }
    public ContactRow(string id, string name, bool pending, bool online) { Id = id; Name = name; Pending = pending; Online = online; }
}
