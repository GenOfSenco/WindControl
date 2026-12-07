using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace WindControl;

internal sealed class Node : IDisposable
{
    private readonly Func<NetworkView> discover;
    private readonly string publishDirectory;
    private readonly string root;
    private readonly Portable portable;
    private readonly int port;
    private readonly string dropDirectory;
    private readonly ManualResetEvent stopping = new ManualResetEvent(false);
    private readonly AutoResetEvent changed = new AutoResetEvent(false);
    private readonly AutoResetEvent refresh = new AutoResetEvent(false);
    private readonly AutoResetEvent probe = new AutoResetEvent(false);
    private readonly ConcurrentDictionary<TcpClient, byte> sockets = new ConcurrentDictionary<TcpClient, byte>();
    private readonly ConcurrentDictionary<string, byte> incomingFiles = new ConcurrentDictionary<string, byte>();
    private readonly ConcurrentDictionary<string, long> online = new ConcurrentDictionary<string, long>();
    private readonly ConcurrentDictionary<string, long> progress = new ConcurrentDictionary<string, long>();
    private readonly ConcurrentDictionary<string, string> sendIssues = new ConcurrentDictionary<string, string>();
    private readonly object dispatchGate = new object();
    private readonly HashSet<string> dispatching = new HashSet<string>();
    private readonly ConcurrentDictionary<string, long> lastBenchmark = new ConcurrentDictionary<string, long>();
    private readonly SemaphoreSlim incomingSlots = new SemaphoreSlim(20, 20);
    private readonly object listenerLock = new object();
    private TcpListener listener;
    private volatile NetworkView view = new NetworkView { Status = "Проверяем подключение…" };
    private int revision;
    private int queueRevision;
    private int disposed;

    public Storage Store { get; }
    internal ServiceRuntime Services { get; }
    public NetworkView View => view;
    public int Revision => Volatile.Read(ref revision);
    public int LastResumeCount => Volatile.Read(ref resumedTransfers);
    private int resumedTransfers;
    private int checkingRelease;
    private const int BenchmarkBytes = 16 * 1024 * 1024;
    private const int PhotoBatchLanes = 3;
    private const int FilesPerConnection = 16;
    private static readonly Version BatchProtocolVersion = new Version(0, 2, 9);
    public string UpdateStatus { get; private set; }
    public string UpdateVersion { get; private set; }
    public bool ReleaseReady { get; private set; }
    public bool TransferInProgress => !incomingFiles.IsEmpty || !progress.IsEmpty;
    public bool IsPortable => portable != null;
    internal Reply AdminCommand(string action, string target = null, string value = null, string after = null, ServiceApiRequest api = null) =>
        (portable ?? throw new IOException("Администрирование доступно через сервер WindControl.")).Command(
            new RelayHello { Action = action, Target = target, Value = value, After = after, Api = api });
    internal Action<OrganismSignal> Signal { get; set; }
    internal Action<Stream, Peer, Request> ShareDesktop { get; set; }
    public long Progress(Message message) => progress.TryGetValue(Storage.Key(message), out long offset) ? offset : 0;
    public string Issue(Message message) => sendIssues.TryGetValue(Storage.Key(message), out string messageError) ? messageError : null;

    public Node(string root, Func<NetworkView> discover, string publishDirectory = null, int port = Wire.Port, Portable portable = null,
        string dropDirectory = null)
    {
        this.root = root;
        this.discover = discover;
        this.publishDirectory = publishDirectory;
        this.port = port;
        this.portable = portable;
        this.dropDirectory = dropDirectory;
        Store = new Storage(root);
        Services = new ServiceRuntime(root);
    }

    public void Start()
    {
        if (portable != null) portable.Observed = activity => Signal?.Invoke(new OrganismSignal
            { kind = "observed", peer = activity.From, target = activity.To, data = activity.Type, size = activity.Size,
                lane = activity.Lane, phase = activity.Phase, file = activity.File, at = activity.At,
                batch = activity.Batch, batchCount = activity.BatchCount });
        if (portable != null) portable.UpdateRequested = () => probe.Set();
        portable?.Start(Receive, root);
        Task.Run(DiscoverLoop);
        Task.Run(QueueLoop);
        Task.Run(MonitorLoop);
    }

    public void RequestRefresh()
    {
        portable?.Refresh();
        refresh.Set();
        probe.Set();
        changed.Set();
    }

    public bool IsReachable(Peer peer) => portable?.UsesDirectory == true ? peer.Online :
        online.TryGetValue(peer.Id, out var time) && DateTime.UtcNow.Ticks - time < TimeSpan.FromSeconds(10).Ticks;

    public void QueueText(Peer peer, string text, string stream = null, int part = 0, bool end = false) =>
        Queue(NewMessage(peer, new Offer { Id = Id(), Kind = stream == null ? "text" : "fragment", Text = text, Stream = stream,
            Part = part, End = end, Presentation = stream == null && LooksLikeApi(text) ? "api" : null }));

    internal void QueueSecret(Peer peer, string ciphertext) =>
        Queue(NewMessage(peer, new Offer { Id = Id(), Kind = "text", Presentation = "secret", Text = ciphertext }));

    private static bool LooksLikeApi(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        var trimmed = text.Trim();
        if (!(trimmed.StartsWith("{") && trimmed.EndsWith("}")) && !(trimmed.StartsWith("[") && trimmed.EndsWith("]"))) return false;
        try { return Wire.Parse<object>(trimmed) != null; }
        catch (Exception ex) when (ex is ArgumentException || ex is InvalidOperationException) { return false; }
    }

    public void QueueFile(Peer peer, string path) => QueueFile(peer, path, null, 0, 0, false);

    internal void QueueFiles(Peer peer, string[] paths)
    {
        if (paths.Length == 0 || paths.Length > 128) throw new InvalidDataException("Выберите от одного до 128 файлов.");
        string batch = paths.Length > 1 ? Id() : null;
        bool photos = ArePhotos(paths);
        try
        {
            for (int i = 0; i < paths.Length; i++) QueueFile(peer, paths[i], batch, i, paths.Length, photos, notify: false);
        }
        finally { WakeQueue(); }
    }

    internal static bool ArePhotos(string[] paths) => paths.Length > 1 && paths.All(IsPhoto);

    internal static bool IsPhoto(string name) => PhotoTypes.Contains(Path.GetExtension(name) ?? "");

    private static readonly System.Collections.Generic.HashSet<string> PhotoTypes =
        new System.Collections.Generic.HashSet<string>(new[] { ".jpg", ".jpeg", ".png", ".webp", ".heic", ".heif", ".avif", ".gif", ".tif", ".tiff", ".bmp" },
            StringComparer.OrdinalIgnoreCase);

    private void QueueFile(Peer peer, string path, string batch, int part, int total, bool photos, bool notify = true)
    {
        using (var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, Wire.BufferSize, FileOptions.SequentialScan))
        using (var hash = SHA256.Create())
        {
            var offer = new Offer { Id = Id(), Kind = "file", Name = Path.GetFileName(path), Size = input.Length,
                Batch = batch, BatchIndex = part, BatchCount = batch == null ? 0 : total, Presentation = photos ? "photos" : null };
            var message = NewMessage(peer, offer);
            string payload = Store.Payload(message, false);
            try
            {
                using (var output = new FileStream(payload, FileMode.CreateNew, FileAccess.Write, FileShare.None, Wire.BufferSize))
                {
                    Wire.Copy(input, output, offer.Size, (buffer, count, _) => hash.TransformBlock(buffer, 0, count, null, 0));
                    hash.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                    offer.Sha256 = Wire.Hex(hash.Hash);
                    output.Flush(true);
                }
                Queue(message, notify);
            }
            catch { Storage.TryDelete(payload); throw; }
        }
    }

    internal void Queue(Message message, bool notify = true)
    {
        if (!message.Offer.IsValid()) throw new InvalidDataException("Проверьте размер текста или имя файла.");
        Store.Enqueue(message);
        EmitTransfer("queued", message);
        if (notify) WakeQueue();
    }

    private void WakeQueue()
    {
        Interlocked.Increment(ref queueRevision);
        Interlocked.Increment(ref revision);
        changed.Set();
    }

    internal bool IsDispatching(Message message)
    {
        lock (dispatchGate) return dispatching.Contains(Storage.Key(message));
    }

    internal bool CancelPending(string peer, string id)
    {
        if (!Wire.IsId(peer) || !Wire.IsId(id)) return false;
        var message = new Message { Peer = peer, Offer = new Offer { Id = id } };
        var key = Storage.Key(message);
        var path = Store.PathFor("pending", message);
        lock (dispatchGate)
        {
            if (dispatching.Contains(key) || !File.Exists(path)) return false;
            File.Delete(path);
            Storage.TryDelete(Store.Payload(message, false));
            sendIssues.TryRemove(key, out _);
        }
        WakeQueue();
        return true;
    }

    private static string Id() => Guid.NewGuid().ToString("N");
    private static Message NewMessage(Peer peer, Offer offer) => new Message
        { Peer = peer.Id, PeerName = peer.Name, Time = DateTime.UtcNow.Ticks, Offer = offer };

    private void DiscoverLoop()
    {
        var wake = new WaitHandle[] { stopping, refresh };
        do
        {
            try { ApplyView(discover()); }
            catch (Exception ex) { ApplyView(new NetworkView { Status = "Переподключение · " + ex.GetBaseException().Message }); }
        } while (WaitHandle.WaitAny(wake, 4000) != 0);
    }

    private void ApplyView(NetworkView next)
    {
        lock (listenerLock)
        {
            if (disposed != 0) return;
            view = next;
            if (portable != null) return;
            if (listener?.LocalEndpoint is IPEndPoint active && active.Address.Equals(next.Self?.Address)) return;
            listener?.Stop();
            listener = null;
            foreach (var socket in sockets.Keys) socket.Close();
            if (next.Self == null) return;

            var current = new TcpListener(next.Self.Address, port) { ExclusiveAddressUse = true };
            current.Start(32);
            listener = current;
            Task.Run(() => AcceptLoop(current));
        }
    }

    private void AcceptLoop(TcpListener current)
    {
        for (;;)
        {
            TcpClient socket;
            try { socket = current.AcceptTcpClient(); }
            catch (Exception ex) when (ex is SocketException || ex is ObjectDisposedException || ex is InvalidOperationException)
            {
                lock (listenerLock)
                {
                    if (listener == current)
                    {
                        current.Stop();
                        listener = null;
                    }
                }
                return;
            }
            if (!(socket.Client.RemoteEndPoint is IPEndPoint origin) || !view.Peers.Any(peer => peer.Address.Equals(origin.Address)) ||
                !incomingSlots.Wait(0))
            {
                socket.Dispose();
                continue;
            }
            sockets.TryAdd(socket, 0);
            if (disposed != 0) socket.Close();
            Task.Run(() =>
            {
                try { Receive(socket, origin.Address); }
                catch (Exception ex) when (ex is IOException || ex is SocketException || ex is InvalidOperationException ||
                    ex is ArgumentException || ex is UnauthorizedAccessException || ex is CryptographicException) { }
                finally
                {
                    sockets.TryRemove(socket, out _);
                    socket.Dispose();
                    incomingSlots.Release();
                }
            });
        }
    }

    private void Receive(TcpClient socket, IPAddress origin)
    {
        var snapshot = view;
        var peer = snapshot.Peers.FirstOrDefault(device => device.Address.Equals(origin));
        if (snapshot.Self == null || peer == null) return;
        Configure(socket);
        Receive(socket.GetStream(), snapshot, peer);
    }

    private void Receive(Stream stream, NetworkView snapshot, Peer peer)
    {
        var request = Wire.Read<Request>(stream);
        if (request.Protocol != 1 || request.Target != snapshot.Self.Id) return;
        if (peer.IsPublicApiCaller)
        {
            if (request.Action != "service-public-call") { Respond(stream, "denied"); return; }
            var result = Services.HandlePublic(request.Service);
            Wire.Write(stream, result);
            if (result.Status == "ok") Signal?.Invoke(new OrganismSignal { kind = "received", data = "api", lane = Id() });
            return;
        }

        switch (request.Action)
        {
            case "ping":
                Wire.Write(stream, new Reply { Status = "ok", Peer = snapshot.Self.Id, Version = Releases.VersionNumber.ToString() });
                return;
            case "manifest":
            case "release":
                Releases.Serve(publishDirectory, request, stream);
                return;
            case "benchmark":
                long now = DateTime.UtcNow.Ticks;
                long previous = lastBenchmark.GetOrAdd(peer.Id, 0);
                if (now - previous < TimeSpan.FromSeconds(15).Ticks || !lastBenchmark.TryUpdate(peer.Id, now, previous))
                { Respond(stream, "busy"); return; }
                Respond(stream, "ok");
                Wire.Copy(stream, null, BenchmarkBytes);
                Respond(stream, "ok");
                SendProbeBytes(stream);
                return;
            case "send":
                if (request.Offer?.IsValid() != true) { Respond(stream, "invalid"); return; }
                ReceiveMessage(stream, NewMessage(peer, request.Offer));
                return;
            case "send-batch":
                if (snapshot.Self.IsAdmin && !peer.IsAdmin && !peer.IsServer)
                { Respond(stream, "denied"); return; }
                var offers = request.Offers;
                if (offers == null || offers.Length < 2 || offers.Length > FilesPerConnection ||
                    offers.Any(offer => offer?.IsValid() != true || offer.Batch == null || offer.IsLargeFile) ||
                    offers.Select(offer => offer.Batch).Distinct().Count() != 1 ||
                    offers.Select(offer => offer.Id).Distinct().Count() != offers.Length)
                { Respond(stream, "invalid"); return; }
                ReceiveBatch(stream, offers.Select(offer => NewMessage(peer, offer)).ToArray());
                return;
            case "desktop-v2":
                var share = ShareDesktop;
                if (share == null) Respond(stream, "unavailable");
                else share(stream, peer, request);
                return;
            case "service-list":
            case "service-info":
            case "service-call":
                var result = Services.Handle(peer, snapshot.Self.Id, request.Action, request.Service);
                Wire.Write(stream, result);
                if (request.Action == "service-call" && result.Status == "ok")
                    Signal?.Invoke(new OrganismSignal { kind = "received", peer = peer.Id, data = "api", lane = Id() });
                return;
            case "shared-disk":
                Respond(stream, "disk-unavailable");
                return;
        }
    }

    private bool ReceiveMessage(Stream stream, Message message)
    {
        string key = Storage.Key(message);
        if (!incomingFiles.TryAdd(key, 0)) { Respond(stream, "busy"); return false; }
        try { return ReceiveLocked(stream, message, null); }
        finally { ReleaseIncoming(message, key); }
    }

    private void ReceiveBatch(Stream stream, Message[] messages)
    {
        var locks = new List<(Message Message, string Key)>(messages.Length);
        var offsets = new long[messages.Length];
        try
        {
            for (int i = 0; i < messages.Length; i++)
            {
                var message = messages[i];
                string key = Storage.Key(message);
                if (!incomingFiles.TryAdd(key, 0)) { Respond(stream, "busy"); return; }
                locks.Add((message, key));
                string saved = Store.PathFor("received", message);
                if (File.Exists(saved))
                {
                    if (!SameOffer(saved, message)) { Respond(stream, "conflict"); return; }
                    offsets[i] = -1;
                    continue;
                }
                string part = Store.PathFor("parts", message);
                if (File.Exists(part) && !SameOffer(part, message)) { Respond(stream, "conflict"); return; }
                var payload = new FileInfo(Store.Payload(message, true));
                offsets[i] = payload.Exists && payload.Length <= message.Offer.Size ? payload.Length : 0;
            }
            Wire.Write(stream, new Reply { Status = "batch-ready", BatchOffsets = offsets });
            for (int i = 0; i < messages.Length; i++)
                if (!ReceiveLocked(stream, messages[i], offsets[i])) return;
            Respond(stream, "saved");
        }
        catch (UnauthorizedAccessException) { Respond(stream, "storage"); }
        catch (IOException ex) when (!(ex.InnerException is SocketException) && !(ex is EndOfStreamException)) { Respond(stream, "storage"); }
        finally
        {
            foreach (var item in locks) ReleaseIncoming(item.Message, item.Key);
        }
    }

    private void ReleaseIncoming(Message message, string key)
    {
        if (message.Offer.Kind == "file") EmitTransfer("transfer-in-end", message);
        incomingFiles.TryRemove(key, out _);
    }

    private bool ReceiveLocked(Stream stream, Message message, long? batchOffset)
    {
        try
        {
            string received = Store.PathFor("received", message);
            if (File.Exists(received))
            {
                bool same = SameOffer(received, message);
                if (!same || batchOffset == null) Respond(stream, same ? "saved" : "conflict");
                if (same) ExportIncoming(message);
                return same;
            }
            if (message.Offer.Kind == "file" && !ReceivePayload(stream, message, batchOffset)) return false;
            Storage.Save(received, message);
            if (message.Offer.Kind == "file") Storage.TryDelete(Store.PathFor("parts", message));
            Interlocked.Increment(ref revision);
            if (batchOffset == null) Respond(stream, "saved");
            ExportIncoming(message);
            EmitTransfer("received", message);
            return true;
        }
        catch (UnauthorizedAccessException) { Respond(stream, "storage"); }
        catch (IOException ex) when (!(ex.InnerException is SocketException) && !(ex is EndOfStreamException)) { Respond(stream, "storage"); }
        return false;
    }

    private bool PrepareIncomingPayload(Message message)
    {
        string part = Store.PathFor("parts", message);
        if (File.Exists(part)) return SameOffer(part, message);
        Storage.Save(part, message);
        return true;
    }

    private bool ReceivePayload(Stream stream, Message message, long? batchOffset)
    {
        var offer = message.Offer;
        string payload = Store.Payload(message, true);
        if (!PrepareIncomingPayload(message)) { Respond(stream, "conflict"); return false; }
        bool matches;
        using (var file = new FileStream(payload, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read, Wire.BufferSize, FileOptions.SequentialScan))
        using (var hash = SHA256.Create())
        {
            long offset = file.Length;
            if (offset > offer.Size) { file.SetLength(0); offset = 0; }
            if (batchOffset != null && batchOffset != offset) { Respond(stream, "conflict"); return false; }
            if (offset > 0) Interlocked.Increment(ref resumedTransfers);
            if (batchOffset == null) Wire.Write(stream, new Reply { Status = "continue", Offset = offset });
            Wire.Copy(file, null, offset, (bytes, count, _) => hash.TransformBlock(bytes, 0, count, null, 0));
            long checkpoint = offset;
            var activity = Stopwatch.StartNew();
            if (offer.Size > offset) EmitTransfer("transfer-in", message);
            Wire.Copy(stream, file, offer.Size - offset, (bytes, count, moved) =>
            {
                hash.TransformBlock(bytes, 0, count, null, 0);
                if (activity.ElapsedMilliseconds >= 650)
                {
                    EmitTransfer("transfer-in", message);
                    activity.Restart();
                }
                if (offset + moved - checkpoint < Wire.CheckpointSize) return;
                file.Flush(true);
                checkpoint = offset + moved;
            });
            hash.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
            matches = string.Equals(Wire.Hex(hash.Hash), offer.Sha256, StringComparison.OrdinalIgnoreCase);
            if (matches) file.Flush(true);
        }
        if (matches) return true;
        File.Delete(payload);
        Respond(stream, "checksum");
        return false;
    }

    private static bool SameOffer(string path, Message message) => Wire.Json(Storage.Load<Message>(path).Offer) == Wire.Json(message.Offer);
    private static void Respond(Stream stream, string status) => Wire.Write(stream, new Reply { Status = status });

    private static string OutgoingLane(Message message)
    {
        var offer = message.Offer;
        if (offer.IsLargeFile) return message.Peer + "/large/" + offer.Id;
        if (offer.Kind != "file") return message.Peer + "/message";
        if (offer.BatchCount > 1 && offer.VisualKind == "photos")
            return message.Peer + "/photo/" + offer.BatchIndex % PhotoBatchLanes;
        return message.Peer + "/file";
    }

    private void QueueLoop()
    {
        var lanes = new ConcurrentDictionary<string, byte>();
        var waits = new ConcurrentDictionary<string, DateTime>();
        var failures = new ConcurrentDictionary<string, int>();
        var jitter = new Random();
        int openedRevision = -1;
        Message[] queue = Array.Empty<Message>();
        var wake = new WaitHandle[] { stopping, changed };
        do
        {
            try
            {
                var snapshot = view;
                if (snapshot.Self == null) continue;
                int currentRevision = Volatile.Read(ref queueRevision);
                if (openedRevision != currentRevision)
                {
                    queue = History("pending").OrderBy(message => message.Time).ToArray();
                    openedRevision = currentRevision;
                }
                var activeLarge = lanes.Keys.Where(key => key.IndexOf("/large/", StringComparison.Ordinal) >= 0)
                    .GroupBy(key => key.Substring(0, 32)).ToDictionary(group => group.Key, group => group.Count());
                var pending = queue.GroupBy(OutgoingLane);
                foreach (var lane in pending)
                {
                    string key = lane.Key;
                    if (waits.TryGetValue(key, out var retry) && retry > DateTime.UtcNow) continue;
                    var message = lane.First();
                    activeLarge.TryGetValue(message.Peer, out var largeCount);
                    if (message.Offer.IsLargeFile && largeCount >= 2) continue;
                    var peer = snapshot.Peers.FirstOrDefault(device => device.Id == message.Peer);
                    if (peer == null || portable?.UsesDirectory == true && !peer.Online || !lanes.TryAdd(key, 0)) continue;
                    if (message.Offer.IsLargeFile) activeLarge[message.Peer] = largeCount + 1;
                    bool canBatch = message.Offer.Batch != null && !message.Offer.IsLargeFile &&
                        (!peer.IsAdmin || snapshot.Self.IsAdmin || snapshot.Self.IsServer) &&
                        Version.TryParse(peer.Version, out var version) && version >= BatchProtocolVersion;
                    var messages = canBatch
                        ? lane.TakeWhile(item => item.Offer.Batch == message.Offer.Batch).Take(FilesPerConnection).ToArray()
                        : new[] { message };
                    int delayRandom = jitter.Next(50, 350);
                    Task.Run(() =>
                    {
                        var current = message;
                        Message[] active = Array.Empty<Message>();
                        try
                        {
                            lock (dispatchGate)
                            {
                                active = messages.Where(item => File.Exists(Store.PathFor("pending", item))).ToArray();
                                foreach (var item in active) dispatching.Add(Storage.Key(item));
                            }
                            if (active.Length == 0) return;
                            Interlocked.Increment(ref revision);
                            current = active[0];
                            Send(snapshot.Self, peer, active, item => current = item);
                            waits.TryRemove(key, out _);
                            failures.TryRemove(key, out _);
                        }
                        catch (Exception ex)
                        {
                            int tries = failures.AddOrUpdate(key, 1, (_, count) => Math.Min(5, count + 1));
                            waits[key] = DateTime.UtcNow.AddMilliseconds(500 * (1 << tries) + delayRandom);
                            sendIssues[Storage.Key(current)] = ex.GetBaseException().Message;
                            if (tries == 1) EmitTransfer("retrying", current);
                            Interlocked.Increment(ref revision);
                        }
                        finally
                        {
                            if (active.Length != 0)
                            {
                                lock (dispatchGate)
                                    foreach (var item in active) dispatching.Remove(Storage.Key(item));
                                Interlocked.Increment(ref revision);
                            }
                            lanes.TryRemove(key, out _);
                            changed.Set();
                        }
                    });
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        } while (WaitHandle.WaitAny(wake, 350) != 0);
    }

    public Message[] History(string area, string peer = null, int limit = int.MaxValue)
    {
        var items = new List<Message>();
        var paths = Directory.EnumerateFiles(Store.Area(area), peer == null ? "*.json" : peer + "_*.json");
        if (limit != int.MaxValue) paths = paths.OrderByDescending(File.GetLastWriteTimeUtc).Take(limit);
        foreach (var path in paths)
        {
            try
            {
                var message = Storage.Load<Message>(path);
                if (message?.Offer?.IsValid() == true && message.Time > 0 && message.Time <= DateTime.MaxValue.Ticks)
                    items.Add(message);
            }
            catch (IOException) { }
            catch (ArgumentException) { }
            catch (InvalidOperationException) { }
        }
        return items.ToArray();
    }

    private void Send(Peer self, Peer peer, Message[] messages, Action<Message> begin)
    {
        var first = messages[0];
        WithPeer(self, peer, first.Offer.Kind == "file" ? 60_000 : 6_000, stream =>
        {
            try
            {
                if (messages.Length == 1)
                {
                    Wire.Write(stream, new Request { Action = "send", Target = peer.Id, Offer = first.Offer });
                    var reply = Wire.Read<Reply>(stream);
                    if (first.Offer.Kind == "file" && reply.Status == "continue" && reply.Offset >= 0 && reply.Offset <= first.Offer.Size)
                    {
                        SendFileBytes(stream, first, reply.Offset);
                        reply = Wire.Read<Reply>(stream);
                    }
                    RequireSaved(reply);
                }
                else
                {
                    Wire.Write(stream, new Request { Action = "send-batch", Target = peer.Id, Offers = messages.Select(item => item.Offer).ToArray() });
                    var batch = Wire.Read<Reply>(stream);
                    if (batch.Status != "batch-ready" || batch.BatchOffsets?.Length != messages.Length)
                        throw new IOException("Получатель отклонил подборку файлов.");
                    for (int i = 0; i < messages.Length; i++)
                    {
                        var message = messages[i];
                        begin(message);
                        long offset = batch.BatchOffsets[i];
                        if (offset < -1 || offset > message.Offer.Size)
                            throw new InvalidDataException("Получатель прислал неверное смещение файла.");
                        if (offset >= 0) SendFileBytes(stream, message, offset);
                    }
                    RequireSaved(Wire.Read<Reply>(stream));
                }
                foreach (var message in messages)
                {
                    begin(message);
                    Store.Delivered(message);
                    Interlocked.Increment(ref queueRevision);
                    sendIssues.TryRemove(Storage.Key(message), out _);
                    Interlocked.Increment(ref revision);
                    EmitTransfer("sent", message);
                }
            }
            finally
            {
                foreach (var message in messages)
                    if (progress.TryRemove(Storage.Key(message), out _)) EmitTransfer("transfer-out-end", message);
            }
        });
        online[peer.Id] = DateTime.UtcNow.Ticks;
    }

    private void SendFileBytes(Stream stream, Message message, long offset)
    {
        string key = Storage.Key(message);
        long length = message.Offer.Size;
        using (var file = new FileStream(Store.Payload(message, false), FileMode.Open, FileAccess.Read, FileShare.Read, Wire.BufferSize, FileOptions.SequentialScan))
        {
            if (file.Length != length) throw new IOException("Изменилась локальная копия файла.");
            file.Position = offset;
            var timer = Stopwatch.StartNew();
            var activity = Stopwatch.StartNew();
            progress[key] = offset;
            if (length > offset) EmitTransfer("transfer-out", message);
            Wire.Copy(file, stream, length - offset, (_, __, sent) =>
            {
                if (timer.ElapsedMilliseconds < 200) return;
                progress[key] = offset + sent;
                timer.Restart();
                if (activity.ElapsedMilliseconds < 650) return;
                EmitTransfer("transfer-out", message);
                activity.Restart();
            });
            progress[key] = length;
        }
    }

    private static void RequireSaved(Reply reply)
    {
        if (reply.Status == "saved") return;
        throw new IOException(reply.Status switch
        {
            "storage" => "Получатель не смог записать данные.",
            "checksum" => "Хеш не совпал, передача начнётся заново.",
            "conflict" => "Конфликт идентификатора на получателе.",
            "quota" => "Лимит отправки владельцу исчерпан · 1 ГБ на устройство.",
            "offline" => "Получатель сейчас вне сети.",
            _ => "Получатель пока не подтвердил запись."
        });
    }

    internal void WithPeer(Peer self, Peer peer, int timeout, Action<Stream> action)
    {
        if (portable != null) { portable.Connect(peer, timeout, action); return; }
        using (var socket = new TcpClient(new IPEndPoint(self.Address, 0)))
        {
            sockets.TryAdd(socket, 0);
            try
            {
                if (disposed != 0) throw new ObjectDisposedException(nameof(Node));
                var connecting = socket.ConnectAsync(peer.Address, port);
                if (!connecting.Wait(Math.Min(timeout, 2600)))
                {
                    // Closing the socket completes the pending connect. Observe its eventual failure.
                    connecting.ContinueWith(task => { _ = task.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
                    throw new IOException("Устройство не ответило.");
                }
                Configure(socket, timeout);
                action(socket.GetStream());
            }
            finally { sockets.TryRemove(socket, out _); }
        }
    }

    internal Reply ServiceRequest(Peer peer, string action, ServiceQuery query)
    {
        var result = ServiceClient.Exchange(work => WithPeer(View.Self, peer, 16_000, work), peer.Id, action, query);
        if (action == "service-call" && result.Status == "ok")
        {
            string lane = Id();
            Signal?.Invoke(new OrganismSignal { kind = "sent", peer = peer.Id, data = "api", lane = lane });
            portable?.PublishActivity(new NetworkActivity { To = peer.Id, Type = "api", Lane = lane });
        }
        return result;
    }

    internal int Ping(Peer peer)
    {
        var self = View.Self ?? throw new IOException("Сеть ещё подключается.");
        var elapsed = Stopwatch.StartNew();
        WithPeer(self, peer, 6500, stream =>
        {
            elapsed.Restart();
            Wire.Write(stream, new Request { Action = "ping", Target = peer.Id });
            var reply = Wire.Read<Reply>(stream);
            if (reply.Status != "ok" || reply.Peer != peer.Id) throw new IOException("Устройство не подтвердило ответ.");
        });
        online[peer.Id] = DateTime.UtcNow.Ticks;
        var ms = (int)elapsed.ElapsedMilliseconds;
        Emit("ping", peer.Id, milliseconds: ms);
        return ms;
    }

    internal void Emit(string kind, string peer, string data = null, long size = 0, int milliseconds = 0)
    {
        Signal?.Invoke(new OrganismSignal { kind = kind, peer = peer, data = data, size = size, milliseconds = milliseconds });
        if (kind == "screen-active" && data == "host")
            portable?.ShareActivity(peer, true);
        else if (kind == "screen-ended")
            portable?.ShareActivity(peer, false);
    }

    internal string Inbox => dropDirectory;

    internal string[] RecentInboxFiles()
    {
        if (dropDirectory == null) return Array.Empty<string>();
        var files = new List<string>();
        foreach (var item in History("received", limit: 32).Where(message => message.Offer.Kind == "file").OrderByDescending(message => message.Time))
        {
            try
            {
                string marker = Store.PathFor("inbox", item);
                if (!File.Exists(marker)) continue;
                string name = Storage.Load<string>(marker);
                if (string.IsNullOrEmpty(name) || name != Path.GetFileName(name)) continue;
                string path = Path.Combine(dropDirectory, name);
                if (File.Exists(path)) files.Add(path);
                if (files.Count == 8) break;
            }
            catch (Exception ex) when (ex is IOException || ex is ArgumentException || ex is UnauthorizedAccessException) { }
        }
        return files.ToArray();
    }
    private Portable Cloud => portable ?? throw new IOException("Облако доступно через узел WindControl.");
    internal Reply CloudPage(string after, bool shared = false, string folder = null, string folderAfter = null) =>
        Cloud.CloudPage(after, shared, folder, folderAfter);
    internal void CloudUpload(string path, bool shared = false, string folder = null, Action sending = null) => Cloud.CloudUpload(path, shared, folder, sending);
    internal void CloudCreateFolder(string folder, bool shared) => Cloud.CloudCreateFolder(folder, shared);
    internal void CloudDownload(string id, string path, bool shared = false) => Cloud.CloudDownload(id, path, shared);
    internal void CloudDelete(string id, bool shared = false) => Cloud.CloudDelete(id, shared);
    internal RelayPulse Pulse => portable?.Pulse;

    private void EmitTransfer(string kind, Message message)
    {
        var offer = message.Offer;
        string type = offer.VisualKind;
        bool file = offer.Kind == "file";
        string lane = offer.Stream ?? offer.Id;
        long value = type == "photos" ? 1 : file ? offer.Size :
            type == "secret" ? 0 : (offer.Text?.Length ?? 0);
        Signal?.Invoke(new OrganismSignal { kind = kind, peer = message.Peer, data = type, size = value, lane = lane, file = file,
            batch = type == "photos" ? offer.Batch : null, batchCount = type == "photos" ? offer.BatchCount : 0,
            title = kind == "received" ? message.PeerName : null, messageId = kind == "received" ? offer.Id : null,
            preview = kind != "received" ? null : file ? offer.Name : type == "secret" ? "Сообщение под паролем" :
                offer.Text?.Substring(0, Math.Min(140, offer.Text.Length)) });
        if (kind == "sent" && !offer.IsLargeFile)
            portable?.PublishActivity(new NetworkActivity { To = message.Peer, Type = type, Size = value, Lane = lane, File = file,
                Batch = type == "photos" ? offer.Batch : null, BatchCount = type == "photos" ? offer.BatchCount : 0 });
        else if (offer.IsLargeFile && (kind == "transfer-out" || kind == "transfer-out-end"))
            portable?.PublishActivity(new NetworkActivity { To = message.Peer, Type = "laser",
                Size = offer.Size, Lane = lane, File = true, Phase = kind == "transfer-out" ? "active" : "end" });
    }

    private void ExportIncoming(Message message)
    {
        if (dropDirectory == null || message.Offer.Kind != "file") return;
        var marker = Store.PathFor("inbox", message);
        if (File.Exists(marker)) return;
        try { ExportIncomingFile(message, marker); }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
        { Emit("inbox-error", message.Peer); }
    }

    internal string IncomingFile(string peer, string id)
    {
        if (dropDirectory == null || !Wire.IsId(peer) || !Wire.IsId(id)) return null;
        var message = new Message { Peer = peer, Offer = new Offer { Id = id } };
        string marker = Store.PathFor("inbox", message);
        if (!File.Exists(marker)) return null;
        string name = Storage.Load<string>(marker);
        if (string.IsNullOrEmpty(name) || name != Path.GetFileName(name)) return null;
        string path = Path.Combine(dropDirectory, name);
        return File.Exists(path) ? path : null;
    }

    private void ExportIncomingFile(Message message, string marker)
    {
        string path = CopyIntoInbox(Store.Payload(message, true), message.Offer.Name);
        Storage.Save(marker, Path.GetFileName(path), true);
    }

    internal string CopyIntoInbox(string source, string name)
    {
        if (dropDirectory == null) throw new IOException("Папка «Входящие WindControl» недоступна.");
        Directory.CreateDirectory(dropDirectory);
        string stem = Path.GetFileNameWithoutExtension(name);
        string extension = Path.GetExtension(name);
        string staged = Path.Combine(dropDirectory, ".windcontrol-" + Id() + ".part");
        try
        {
            File.Copy(source, staged);
            for (int suffix = 0; suffix < 1000; suffix++)
            {
                string path = Path.Combine(dropDirectory, suffix == 0 ? name : stem + " (" + suffix + ")" + extension);
                if (File.Exists(path) || Directory.Exists(path)) continue;
                try
                {
                    File.Move(staged, path);
                    return path;
                }
                catch (IOException) when (File.Exists(staged) && File.Exists(path)) { }
            }
            throw new IOException("Не удалось подобрать свободное имя в папке приёма.");
        }
        finally { Storage.TryDelete(staged); }
    }

    private static void Configure(TcpClient socket, int timeout = 60_000)
    {
        socket.NoDelay = true;
        socket.SendTimeout = timeout;
        socket.ReceiveTimeout = timeout;
    }

    private static void SendProbeBytes(Stream stream)
    {
        var buffer = new byte[Wire.BufferSize];
        using (var random = RandomNumberGenerator.Create()) random.GetBytes(buffer);
        for (int sent = 0; sent < BenchmarkBytes; sent += buffer.Length) stream.Write(buffer, 0, buffer.Length);
    }

    public string Measure(Peer peer)
    {
        var self = view.Self ?? throw new IOException("Tailscale ещё не подключён.");
        var times = new double[8];
        for (int i = 0; i < times.Length; i++)
        {
            var elapsed = Stopwatch.StartNew();
            WithPeer(self, peer, 3000, stream =>
            {
                Wire.Write(stream, new Request { Action = "ping", Target = peer.Id });
                if (Wire.Read<Reply>(stream).Peer != peer.Id) throw new IOException("Устройство не подтвердило свой адрес.");
            });
            times[i] = elapsed.Elapsed.TotalMilliseconds;
        }
        Array.Sort(times);
        double up = 0, down = 0;
        WithPeer(self, peer, 45_000, stream =>
        {
            Wire.Write(stream, new Request { Action = "benchmark", Target = peer.Id });
            if (Wire.Read<Reply>(stream).Status != "ok") throw new IOException("Повторите замер через 15 секунд.");
            var elapsed = Stopwatch.StartNew();
            SendProbeBytes(stream);
            if (Wire.Read<Reply>(stream).Status != "ok") throw new IOException("Замер не подтверждён.");
            up = BenchmarkBytes * 8 / Math.Max(0.001, elapsed.Elapsed.TotalSeconds) / 1e6;
            elapsed.Restart();
            Wire.Copy(stream, null, BenchmarkBytes);
            down = BenchmarkBytes * 8 / Math.Max(0.001, elapsed.Elapsed.TotalSeconds) / 1e6;
        });
        return $"{(times[3] + times[4]) / 2:0.#} мс · отправка {up:0.#} Мбит/с · приём {down:0.#} Мбит/с";
    }

    private void MonitorLoop()
    {
        var wake = new WaitHandle[] { stopping, probe };
        DateTime nextUpdate = DateTime.MinValue;
        string checkedVersion = null;
        long retryAfter = 0;
        do
        {
            var snapshot = portable?.View() ?? view;
            foreach (var peer in snapshot.Self == null || portable?.UsesDirectory == true ? Array.Empty<Peer>() : snapshot.Peers)
            {
                if (peer.Id == Portable.UpdatePeer) continue;
                Task.Run(() =>
                {
                    try
                    {
                        WithPeer(snapshot.Self, peer, 1900, stream =>
                        {
                            Wire.Write(stream, new Request { Action = "ping", Target = peer.Id });
                            var reply = Wire.Read<Reply>(stream);
                            if (reply.Status == "ok" && reply.Peer == peer.Id) online[peer.Id] = DateTime.UtcNow.Ticks;
                        });
                    }
                    catch (Exception ex) when (ex is IOException || ex is SocketException || ex is AggregateException ||
                        ex is ArgumentException || ex is InvalidOperationException || ex is System.Security.Authentication.AuthenticationException) { }
                });
            }
            string advertised = portable?.PublishedVersion;
            bool newRelease = advertised != Volatile.Read(ref checkedVersion) && Version.TryParse(advertised, out var latest) && latest > Releases.VersionNumber &&
                DateTime.UtcNow.Ticks >= Interlocked.Read(ref retryAfter);
            bool updatePeerAvailable = portable?.UsesDirectory != true || snapshot.Peers.Any(peer => peer.Id == Portable.UpdatePeer);
            if (snapshot.Self != null && updatePeerAvailable && (newRelease || DateTime.UtcNow >= nextUpdate) && File.Exists(Releases.Configuration(root)) && Interlocked.Exchange(ref checkingRelease, 1) == 0)
            {
                nextUpdate = DateTime.UtcNow.AddMinutes(2);
                Task.Run(() =>
                {
                    try
                    {
                        UpdateStatus = "Проверяем подписанное обновление…";
                        ReleaseReady = Releases.Stage(root, this, snapshot);
                        Volatile.Write(ref checkedVersion, advertised);
                        var staged = ReleaseReady ? Releases.Staged(root) : null;
                        UpdateVersion = staged?.Version;
                        UpdateStatus = ReleaseReady ? (staged?.Apply != null ? "Обновление готово · применится после окончания обмена" :
                            "Обновление готово · устанавливаем") : null;
                    }
                    catch (Exception ex)
                    {
                        Interlocked.Exchange(ref retryAfter, DateTime.UtcNow.AddSeconds(5).Ticks);
                        UpdateStatus = "Обновление отложено · " + ex.GetBaseException().Message;
                    }
                    finally { Volatile.Write(ref checkingRelease, 0); }
                });
            }
            int wakeReason = WaitHandle.WaitAny(wake, 4000);
            if (wakeReason == 0) break;
            if (wakeReason == 1) nextUpdate = DateTime.MinValue;
        } while (!stopping.WaitOne(0));
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        stopping.Set();
        changed.Set();
        lock (listenerLock) listener?.Stop();
        foreach (var socket in sockets.Keys) socket.Close();
        portable?.Dispose();
    }
}
