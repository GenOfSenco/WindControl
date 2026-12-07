using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace WindControl;

internal sealed class ServiceApiRequest
{
    public string Label { get; set; }
    public string Service { get; set; }
    public int LifetimeDays { get; set; }
    public int RequestsPerMinute { get; set; }
    public ServiceApiOperation[] Operations { get; set; }
}

internal sealed class ServiceApiOperation
{
    public string Id { get; set; }
    public string Method { get; set; }
    public string Fingerprint { get; set; }
}

internal sealed class ServiceApiKeyInfo
{
    public string Id { get; set; }
    public string Label { get; set; }
    public string Service { get; set; }
    public string[] Operations { get; set; }
    public int RequestsPerMinute { get; set; }
    public DateTime? Expires { get; set; }
}

internal sealed class PublicServiceApi : IDisposable
{
    internal const string Caller = "00000000000000000000000000000001";
    internal const int LoopbackPort = 8874;
    private const int HeaderLimit = 8192;
    private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);
    private readonly string statePath;
    private readonly int port;
    private readonly Func<string, ServiceQuery, Task<Reply>> invoke;
    private readonly object gate = new object();
    private readonly SemaphoreSlim capacity = new SemaphoreSlim(12, 12);
    private readonly ConcurrentDictionary<TcpClient, byte> connections = new ConcurrentDictionary<TcpClient, byte>();
    private TcpListener listener;
    private ApiState state;
    private readonly Dictionary<string, int> rates = new Dictionary<string, int>(StringComparer.Ordinal);
    private DateTime minute;
    private int disposed;

    internal PublicServiceApi(string root, Func<string, ServiceQuery, Task<Reply>> invoke, int port = LoopbackPort)
    {
        statePath = Path.Combine(root, "service-public-api.json");
        this.port = port;
        this.invoke = invoke;
        try { state = File.Exists(statePath) ? Storage.Load<ApiState>(statePath) : new ApiState(); }
        catch (Exception ex) when (ex is IOException || ex is ArgumentException || ex is InvalidOperationException)
        { state = new ApiState(); }
        if (state?.Grants == null) state = new ApiState();
        if (state.Enabled)
            try { Start(); }
            catch (SocketException) { }
    }

    internal Reply Configure(string url)
    {
        if (url != null && (!Uri.TryCreate(url, UriKind.Absolute, out var address) || address.Scheme != "https" ||
            address.UserInfo.Length != 0 || address.Query.Length != 0 || address.Fragment.Length != 0 ||
            address.AbsolutePath != "/" || url.Length > 300)) return Status("api-invalid-url");
        lock (gate)
        {
            if (disposed != 0) return Status("api-disabled");
            try
            {
                if (listener == null) Start();
                Save(new ApiState { Enabled = true, Url = url?.TrimEnd('/'), Grants = state.Grants });
                return new Reply { Status = "ok", ApiBaseUrl = BaseUrl };
            }
            catch (SocketException) { return Status("api-port-busy"); }
        }
    }

    internal Reply KeyCommand(string owner, string action, string id, ServiceApiRequest request)
    {
        try { return ManageKey(owner, action, id, request); }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
        { return new Reply { Status = "api-storage-error", Note = "Ошибка сохранения ключа (" + ex.HResult.ToString("X8") + ")." }; }
    }

    private Reply ManageKey(string owner, string action, string id, ServiceApiRequest request)
    {
        lock (gate)
        {
            var active = state.Grants.Where(grant => !Expired(grant)).ToArray();
            if (action == "service-api-list")
                return new Reply { Status = "ok", ApiBaseUrl = BaseUrl,
                    ApiKeys = active.Where(key => key.Owner == owner).Select(key => key.Info()).ToArray() };
            if (action == "service-api-revoke")
            {
                var existing = active.SingleOrDefault(key => key.Owner == owner && key.Id == id);
                if (existing == null) return Status("not-found");
                Save(new ApiState { Enabled = state.Enabled, Url = state.Url, Grants = active.Where(key => key != existing).ToArray() });
                rates.Remove(existing.Id);
                return Status("ok");
            }
            if (listener == null || !state.Enabled) return Status("api-disabled");
            if (!Valid(request)) return Status("invalid-key-options");
            if (active.Length >= 100 || active.Count(key => key.Owner == owner) >= 30) return Status("key-limit");
            string token = Wire.NewToken();
            var entry = new ApiGrant { Id = Guid.NewGuid().ToString("N"), Owner = owner, Hash = Wire.HashText(token),
                Label = request.Label.Trim(), Service = request.Service, RequestsPerMinute = request.RequestsPerMinute,
                Operations = request.Operations,
                Expires = request.LifetimeDays == 0 ? (DateTime?)null : DateTime.UtcNow.AddDays(request.LifetimeDays) };
            Save(new ApiState { Enabled = state.Enabled, Url = state.Url, Grants = active.Concat(new[] { entry }).ToArray() });
            return new Reply { Status = "ok", ApiBaseUrl = BaseUrl, ApiToken = token };
        }
    }

    internal Reply Disable()
    {
        lock (gate)
        {
            Save(new ApiState { Enabled = false, Url = state.Url, Grants = state.Grants });
            listener?.Stop();
            listener = null;
        }
        foreach (var socket in connections.Keys) socket.Close();
        return Status("ok");
    }

    private string BaseUrl => listener == null ? null : (state.Url ?? "http://127.0.0.1:" + ((IPEndPoint)listener.LocalEndpoint).Port) + "/api/v1";

    private void Save(ApiState next)
    {
        for (int attempt = 0;; attempt++)
        {
            try { Storage.Save(statePath, next, true); break; }
            catch (IOException ex) when (attempt < 3 && (ex.HResult & 0xFFFF) is 5 or 32 or 33 or 1175 or 1176)
            { Thread.Sleep(45 << attempt); }
        }
        state = next;
    }

    private static bool Valid(ServiceApiRequest request) =>
        request?.Label?.Trim().Length is > 0 and <= 64 && !request.Label.Any(char.IsControl) &&
        Slug(request.Service) && request.LifetimeDays is >= 0 and <= 365 && request.RequestsPerMinute is >= 0 and <= 120 &&
        request.Operations is { Length: >= 1 and <= 8 } && request.Operations.All(op =>
            op != null && Slug(op.Id) && op.Method is "GET" or "POST" && Wire.IsHash(op.Fingerprint)) &&
        request.Operations.Select(op => op.Id).Distinct().Count() == request.Operations.Length;

    private static bool Slug(string value) => value != null && Regex.IsMatch(value, @"\A[a-z0-9][a-z0-9_-]{0,47}\z");

    private static bool Expired(ApiGrant grant) => grant.Expires.HasValue && grant.Expires.Value <= DateTime.UtcNow;

    private void Start()
    {
        var endpoint = new TcpListener(IPAddress.Loopback, port) { ExclusiveAddressUse = true };
        try { endpoint.Start(16); }
        catch { endpoint.Stop(); throw; }
        listener = endpoint;
        _ = Accept(endpoint);
    }

    private async Task Accept(TcpListener endpoint)
    {
        try
        {
            while (Volatile.Read(ref disposed) == 0)
            {
                var socket = await endpoint.AcceptTcpClientAsync().ConfigureAwait(false);
                if (!capacity.Wait(0)) { socket.Dispose(); continue; }
                connections.TryAdd(socket, 0);
                if (Volatile.Read(ref disposed) != 0) socket.Close();
                _ = Task.Run(() => Serve(socket));
            }
        }
        catch (Exception ex) when (ex is SocketException || ex is ObjectDisposedException || ex is InvalidOperationException) { }
    }

    private async Task Serve(TcpClient socket)
    {
        try
        {
            socket.SendTimeout = 5000;
            using var stream = new BufferedStream(socket.GetStream(), 4096);
            HttpCall call;
            using (var deadline = new CancellationTokenSource(5000))
            using (deadline.Token.Register(socket.Close))
                call = ReadCall(stream);
            if (call == null) { Write(stream, 400, new { error = "invalid-request" }); return; }
            if (call.Path == "/health" && call.Method == "GET") { Write(stream, 200, new { status = "ok" }); return; }
            if (call.Path != "/api/v1" && !call.Path.StartsWith("/api/v1/", StringComparison.Ordinal))
            { Write(stream, 404, new { error = "not-found" }); return; }

            ApiGrant grant;
            ServiceApiOperation operation = null;
            int failure = 0;
            lock (gate)
            {
                string hash = Wire.IsHash(call.Token) ? Wire.HashText(call.Token) : null;
                grant = hash == null || !state.Enabled ? null : state.Grants.FirstOrDefault(entry => entry.Hash == hash && !Expired(entry));
                if (grant == null) failure = 401;
                else if (call.Path != "/api/v1")
                {
                    operation = grant.Operations.FirstOrDefault(op => op.Id == call.Path.Substring(8) && op.Method == call.Method);
                    if (operation == null) failure = 403;
                    else if (!Reserve(grant)) failure = 429;
                }
                else if (call.Method != "GET") failure = 405;
            }
            if (failure != 0)
            {
                Write(stream, failure, new { error = failure switch { 401 => "invalid-key", 403 => "operation-denied",
                    429 => "rate-limit", _ => "invalid-method" } });
                return;
            }
            if (operation == null)
            {
                Write(stream, 200, new { service = grant.Service, operations = grant.Operations.Select(op => new { id = op.Id, method = op.Method }).ToArray() });
                return;
            }
            var result = await invoke(grant.Owner, new ServiceQuery
            {
                Id = grant.Service, Operation = operation.Id, EndpointFingerprint = operation.Fingerprint, Body = call.Body
            }).ConfigureAwait(false);
            int code = result.Status switch
            {
                "ok" => result.ServiceStatus is >= 200 and < 300 ? 200 : 502,
                "bad-input" => 400, "operation-unavailable" => 404, "rate-limit" => 429,
                "offline" or "service-busy" => 503, _ => 502
            };
            Write(stream, code, new { status = result.Status, upstreamStatus = result.ServiceStatus, body = result.ServiceBody });
        }
        catch (Exception ex) when (ex is IOException || ex is SocketException || ex is ArgumentException ||
            ex is InvalidOperationException || ex is NotSupportedException) { }
        finally { connections.TryRemove(socket, out _); socket.Dispose(); capacity.Release(); }
    }

    private bool Reserve(ApiGrant grant)
    {
        if (grant.RequestsPerMinute == 0) return true;
        if (DateTime.UtcNow >= minute) { rates.Clear(); minute = DateTime.UtcNow.AddMinutes(1); }
        rates.TryGetValue(grant.Id, out int used);
        if (used >= grant.RequestsPerMinute) return false;
        rates[grant.Id] = used + 1;
        return true;
    }

    private static HttpCall ReadCall(Stream stream)
    {
        var bytes = new byte[HeaderLimit];
        int length = 0;
        do
        {
            int next = stream.ReadByte();
            if (next < 0 || next > 126 || next < 32 && next != 13 && next != 10 && next != 9) return null;
            bytes[length++] = (byte)next;
        } while (length < HeaderLimit && (length < 4 || bytes[length - 4] != 13 || bytes[length - 3] != 10 ||
            bytes[length - 2] != 13 || bytes[length - 1] != 10));
        if (length == HeaderLimit) return null;
        var lines = Encoding.ASCII.GetString(bytes, 0, length - 4).Split(new[] { "\r\n" }, StringSplitOptions.None);
        var first = lines[0].Split(' ');
        if (first.Length != 3 || first[0] is not ("GET" or "POST") || first[2] is not ("HTTP/1.1" or "HTTP/1.0") ||
            !first[1].StartsWith("/", StringComparison.Ordinal) || first[1].Length > 256) return null;
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines.Skip(1))
        {
            int cut = line.IndexOf(':');
            if (cut < 1 || line.Substring(0, cut).Any(c => !char.IsLetterOrDigit(c) && c != '-') || headers.ContainsKey(line.Substring(0, cut)))
                return null;
            headers.Add(line.Substring(0, cut), line.Substring(cut + 1).Trim());
        }
        if (headers.ContainsKey("Transfer-Encoding") || headers.ContainsKey("Expect")) return null;
        int size = 0;
        if (headers.TryGetValue("Content-Length", out var declared) && (!int.TryParse(declared, NumberStyles.None,
            CultureInfo.InvariantCulture, out size) || size < 0 || size > ServiceRuntime.BodyLimit)) return null;
        if (first[0] == "GET" && size != 0 || first[0] == "POST" && !headers.ContainsKey("Content-Length")) return null;
        if (size > 0 && (!headers.TryGetValue("Content-Type", out var type) ||
            !string.Equals(type.Split(';')[0].Trim(), "application/json", StringComparison.OrdinalIgnoreCase))) return null;
        headers.TryGetValue("Authorization", out var authorization);
        string token = authorization?.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) == true ? authorization.Substring(7) : null;
        var data = new byte[size];
        for (int offset = 0; offset < size;)
        {
            int read = stream.Read(data, offset, size - offset);
            if (read == 0) return null;
            offset += read;
        }
        return new HttpCall { Method = first[0], Path = first[1], Token = token, Body = size == 0 ? null : Utf8.GetString(data) };
    }

    private static void Write(Stream stream, int status, object payload)
    {
        string reason = status switch { 200 => "OK", 400 => "Bad Request", 401 => "Unauthorized", 403 => "Forbidden",
            404 => "Not Found", 405 => "Method Not Allowed", 429 => "Too Many Requests", 503 => "Service Unavailable", _ => "Bad Gateway" };
        byte[] body = Utf8.GetBytes(Wire.Json(payload));
        byte[] header = Encoding.ASCII.GetBytes("HTTP/1.1 " + status + " " + reason + "\r\nContent-Type: application/json; charset=utf-8\r\n" +
            "Cache-Control: no-store\r\nX-Content-Type-Options: nosniff\r\nConnection: close\r\nContent-Length: " + body.Length + "\r\n\r\n");
        stream.Write(header, 0, header.Length);
        stream.Write(body, 0, body.Length);
        stream.Flush();
    }

    private static Reply Status(string value) => new Reply { Status = value };

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        lock (gate) { listener?.Stop(); listener = null; }
        foreach (var socket in connections.Keys) socket.Close();
    }

    private sealed class HttpCall
    {
        public string Method, Path, Token, Body;
    }

    private sealed class ApiState
    {
        public bool Enabled { get; set; }
        public string Url { get; set; }
        public ApiGrant[] Grants { get; set; } = Array.Empty<ApiGrant>();
    }

    private sealed class ApiGrant
    {
        public string Id { get; set; }
        public string Owner { get; set; }
        public string Hash { get; set; }
        public string Label { get; set; }
        public string Service { get; set; }
        public ServiceApiOperation[] Operations { get; set; }
        public int RequestsPerMinute { get; set; }
        public DateTime? Expires { get; set; }

        public ServiceApiKeyInfo Info() => new ServiceApiKeyInfo { Id = Id, Label = Label, Service = Service,
            Operations = Operations.Select(op => op.Id).ToArray(), Expires = Expires, RequestsPerMinute = RequestsPerMinute };
    }
}
