using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace WindControl;

internal sealed class GatewayConfig
{
    public string Url { get; set; }
    public string OwnerSecret { get; set; }
    public string ClientSecret { get; set; }

    public static Uri BaseUri(string url)
    {
        if (!Uri.TryCreate(url?.Trim().TrimEnd('/') + "/", UriKind.Absolute, out var address) ||
            (!string.Equals(address.Scheme, "https", StringComparison.OrdinalIgnoreCase) && !(address.IsLoopback && address.Scheme == "http")) ||
            !string.IsNullOrEmpty(address.UserInfo) || !string.IsNullOrEmpty(address.Query) || !string.IsNullOrEmpty(address.Fragment))
            throw new InvalidDataException("Нужен публичный HTTPS-адрес шлюза.");
        return address;
    }
}

internal sealed class GatewaySession
{
    public string Id { get; set; }
    public string Token { get; set; }
}

internal static class GatewayApi
{
    public static HttpWebRequest Request(Uri address, string path, string method, string token, int timeout)
    {
        var request = (HttpWebRequest)WebRequest.Create(new Uri(address, path));
        request.Method = method;
        request.AllowAutoRedirect = false;
        if (address.IsLoopback) request.Proxy = null;
        if (token != null) request.Headers[HttpRequestHeader.Authorization] = "Bearer " + token;
        request.Timeout = timeout;
        request.ReadWriteTimeout = timeout;
        request.ServicePoint.ConnectionLimit = 64;
        if (method == "POST") request.ContentLength = 0;
        return request;
    }

    public static HttpWebResponse Response(HttpWebRequest request)
    {
        try { return (HttpWebResponse)request.GetResponse(); }
        catch (WebException exception) when (exception.Response is HttpWebResponse response) { return response; }
    }

    public static GatewayStream Session(Uri address, bool owner, string credential)
    {
        var request = Request(address, owner ? "v1/accept" : "v1/sessions", owner ? "GET" : "POST", credential, 15_000);
        using (var response = Response(request))
        {
            if (owner && response.StatusCode == HttpStatusCode.NoContent) return null;
            if (response.StatusCode != (owner ? HttpStatusCode.OK : HttpStatusCode.Created))
                throw new IOException("Шлюз не принял подключение (HTTP " + (int)response.StatusCode + ").");
            if (response.ContentLength < 1 || response.ContentLength > 4096) throw new IOException("Некорректный ответ шлюза.");
            using (var reader = new StreamReader(response.GetResponseStream(), Encoding.UTF8))
            {
                var session = Wire.Parse<GatewaySession>(reader.ReadToEnd());
                if (!Wire.IsId(session?.Id) || !Wire.IsHash(session.Token)) throw new IOException("Некорректная сессия шлюза.");
                return new GatewayStream(address, session);
            }
        }
    }
}

internal sealed class GatewayStream : Stream
{
    private readonly Uri address;
    private readonly string path;
    private readonly string token;
    private volatile HttpWebRequest reading;
    private volatile HttpWebRequest writing;
    private readonly byte[] received = new byte[Wire.BufferSize];
    private int start;
    private int size;
    private int disposed;

    public GatewayStream(Uri address, GatewaySession session)
    {
        this.address = address;
        path = "v1/sessions/" + session.Id;
        token = session.Token;
    }

    public override bool CanRead => true;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override bool CanTimeout => true;
    public override int ReadTimeout { get; set; } = 60_000;
    public override int WriteTimeout { get; set; } = 60_000;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Flush() { }

    public override int Read(byte[] buffer, int offset, int count)
    {
        if (count == 0) return 0;
        var deadline = Stopwatch.StartNew();
        while (start == size)
        {
            if (Volatile.Read(ref disposed) != 0) return 0;
            int remaining = Math.Max(1, ReadTimeout - (int)deadline.ElapsedMilliseconds);
            if (remaining <= 1) throw new IOException("Шлюз не получил ответ от второго устройства.");
            reading = GatewayApi.Request(address, path + "/read", "GET", token, Math.Min(15_000, remaining));
            try
            {
                if (Volatile.Read(ref disposed) != 0) return 0;
                using (var response = GatewayApi.Response(reading))
                {
                    if (response.StatusCode == HttpStatusCode.NoContent) continue;
                    if (response.StatusCode == HttpStatusCode.Gone) return 0;
                    if (response.StatusCode != HttpStatusCode.OK || response.ContentLength < 1 || response.ContentLength > received.Length)
                        throw new IOException("Некорректный ответ шлюза при чтении.");
                    size = (int)response.ContentLength;
                    start = 0;
                    using (var source = response.GetResponseStream())
                    {
                        int done = 0;
                        while (done < size)
                        {
                            int take = source.Read(received, done, size - done);
                            if (take == 0) throw new EndOfStreamException();
                            done += take;
                        }
                    }
                }
            }
            finally { reading = null; }
        }
        int copied = Math.Min(count, size - start);
        Buffer.BlockCopy(received, start, buffer, offset, copied);
        start += copied;
        return copied;
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        while (count > 0)
        {
            if (Volatile.Read(ref disposed) != 0) throw new ObjectDisposedException(nameof(GatewayStream));
            int chunk = Math.Min(count, Wire.BufferSize);
            var request = GatewayApi.Request(address, path + "/write", "POST", token, Math.Min(22_000, WriteTimeout));
            request.ContentLength = chunk;
            request.ContentType = "application/octet-stream";
            request.AllowWriteStreamBuffering = false;
            request.ServicePoint.Expect100Continue = false;
            writing = request;
            try
            {
                if (Volatile.Read(ref disposed) != 0) throw new ObjectDisposedException(nameof(GatewayStream));
                using (var body = request.GetRequestStream()) body.Write(buffer, offset, chunk);
                using (var response = GatewayApi.Response(request))
                    if (response.StatusCode != HttpStatusCode.NoContent) throw new IOException("Шлюз не подтвердил передачу (HTTP " + (int)response.StatusCode + ").");
            }
            finally { writing = null; }
            offset += chunk;
            count -= chunk;
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && Interlocked.Exchange(ref disposed, 1) == 0)
        {
            reading?.Abort();
            writing?.Abort();
            _ = Task.Run(() =>
            {
                try { using (GatewayApi.Response(GatewayApi.Request(address, path, "DELETE", token, 3000))) { } }
                catch (WebException) { }
            });
        }
        base.Dispose(disposing);
    }
}

internal sealed class GatewayBridge : IDisposable
{
    private readonly Uri address;
    private readonly string owner;
    private readonly int port;
    private readonly ManualResetEvent stopping = new ManualResetEvent(false);
    private readonly ConcurrentDictionary<GatewayStream, byte> sessions = new ConcurrentDictionary<GatewayStream, byte>();
    private readonly SemaphoreSlim capacity = new SemaphoreSlim(32, 32);
    public string Status { get; private set; } = "Подключаем шлюз…";

    public GatewayBridge(GatewayConfig config, int port)
    {
        address = GatewayConfig.BaseUri(config.Url);
        owner = config.OwnerSecret;
        this.port = port;
        _ = Task.Run(Receive);
    }

    private void Receive()
    {
        int delay = 1;
        while (!stopping.WaitOne(0))
        {
            try
            {
                var session = GatewayApi.Session(address, true, owner);
                Status = "HTTPS-шлюз подключён";
                delay = 1;
                if (session == null) continue;
                if (stopping.WaitOne(0) || !capacity.Wait(0)) { session.Dispose(); continue; }
                sessions.TryAdd(session, 0);
                _ = Task.Run(() => Forward(session));
            }
            catch (Exception ex) when (ex is IOException || ex is WebException || ex is ArgumentException || ex is InvalidOperationException)
            {
                Status = "Шлюз недоступен · " + ex.GetBaseException().Message;
                stopping.WaitOne(TimeSpan.FromSeconds(delay));
                delay = Math.Min(15, delay * 2);
            }
        }
    }

    private async Task Forward(GatewayStream session)
    {
        try
        {
            using (var local = new TcpClient())
            {
                await local.ConnectAsync(IPAddress.Loopback, port).ConfigureAwait(false);
                using (var stream = local.GetStream())
                {
                    var inwards = Task.Run(() => session.CopyTo(stream));
                    var outwards = Task.Run(() => stream.CopyTo(session));
                    await Task.WhenAny(inwards, outwards).ConfigureAwait(false);
                    session.Dispose();
                    local.Close();
                    await Task.WhenAll(inwards, outwards).ConfigureAwait(false);
                }
            }
        }
        catch (Exception ex) when (ex is IOException || ex is SocketException || ex is WebException || ex is InvalidOperationException) { }
        finally
        {
            sessions.TryRemove(session, out _);
            session.Dispose();
            capacity.Release();
        }
    }

    public void Dispose()
    {
        stopping.Set();
        foreach (var session in sessions.Keys) session.Dispose();
    }
}
