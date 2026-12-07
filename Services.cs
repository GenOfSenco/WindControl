using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace WindControl;

internal sealed class ServiceQuery
{
    public string Id { get; set; }
    public string Operation { get; set; }
    public string Body { get; set; }
    public string AgentToken { get; set; }
    public string EndpointFingerprint { get; set; }
}

internal class ServiceOperation
{
    public string Id { get; set; }
    public string Method { get; set; }
    public string Description { get; set; }
    public string InputSchema { get; set; }
    public string OutputSchema { get; set; }
    public string Example { get; set; }

    internal ServiceOperation Describe() => new ServiceOperation
    {
        Id = Id, Method = Method, Description = Description, InputSchema = InputSchema,
        OutputSchema = OutputSchema, Example = Example
    };
}

internal sealed class ServiceEndpoint : ServiceOperation
{
    public string Endpoint { get; set; }
}

internal sealed class ServiceAgentGrant
{
    public string Device { get; set; }
    public string TokenHash { get; set; }
    public string[] Operations { get; set; }
}

internal sealed class ServiceDefinition
{
    public string Id { get; set; }
    public string Name { get; set; }
    public string Description { get; set; }
    public string Version { get; set; }
    public string Help { get; set; }
    public string[] AllowedDevices { get; set; }
    public ServiceAgentGrant[] Agents { get; set; }
    public ServiceEndpoint[] Operations { get; set; }
    public int RequestsPerMinute { get; set; } = 30;
}

internal sealed class ServiceCard
{
    public string Id { get; set; }
    public string Name { get; set; }
    public string Description { get; set; }
    public string Version { get; set; }
    public string Provider { get; set; }
    public string ProviderName { get; set; }
    public string Help { get; set; }
    public ServiceOperation[] Operations { get; set; }
    public int RequestsPerMinute { get; set; }
}

internal sealed class ServiceRuntime
{
    internal const int BodyLimit = 12_000;
    private const int ConfigLimit = 128 * 1024;
    private readonly string config, audit;
    private readonly object gate = new object();
    private readonly object auditGate = new object();
    private readonly SemaphoreSlim capacity = new SemaphoreSlim(4, 4);
    private readonly Dictionary<string, int> requests = new Dictionary<string, int>();
    private DateTime minute;
    private DateTime configStamp;
    private long configLength = -1;
    private ServiceDefinition[] definitions = Array.Empty<ServiceDefinition>();

    internal ServiceRuntime(string root)
    {
        config = Path.Combine(root, "services.json");
        audit = Path.Combine(root, "service-audit.jsonl");
    }

    internal ServiceDefinition[] Published()
    {
        lock (gate)
        {
            var file = new FileInfo(config);
            if (!file.Exists) { configLength = -1; return Array.Empty<ServiceDefinition>(); }
            if (file.Length == configLength && file.LastWriteTimeUtc == configStamp) return definitions;
            definitions = ReadConfig(config);
            configLength = file.Length;
            configStamp = file.LastWriteTimeUtc;
            return definitions;
        }
    }

    internal void Import(string path)
    {
        var document = ReadConfig(path);
        lock (gate) { Storage.Save(config, document, true); configLength = -1; }
    }

    internal void Register(string path)
    {
        var entries = ReadConfig(path);
        lock (gate)
        {
            var merged = Published().Where(item => !entries.Any(candidate => candidate.Id == item.Id)).Concat(entries).ToArray();
            if (merged.Length > 20 || Encoding.UTF8.GetByteCount(Wire.Json(merged)) > ConfigLimit)
                throw new InvalidDataException("Список публикаций превышает допустимый размер.");
            Storage.Save(config, merged, true);
            configLength = -1;
        }
    }

    internal void Remove(string id)
    {
        lock (gate)
        {
            Storage.Save(config, Published().Where(item => item.Id != id).ToArray(), true);
            configLength = -1;
        }
    }

    internal Reply Handle(Peer caller, string provider, string action, ServiceQuery query)
    {
        var timer = Stopwatch.StartNew();
        bool agent = query?.AgentToken != null;
        Reply result;
        try { result = Respond(caller, provider, action, query ?? new ServiceQuery()); }
        catch (Exception ex) when (ex is IOException || ex is ArgumentException || ex is InvalidOperationException || ex is UnauthorizedAccessException)
        { result = new Reply { Status = "service-config" }; }
        if (action == "service-call") Audit(caller.Id, agent, query, result, timer.ElapsedMilliseconds);
        return result;
    }

    private Reply Respond(Peer caller, string provider, string action, ServiceQuery query)
    {
        string tokenHash = query.AgentToken == null ? null : Wire.IsHash(query.AgentToken) ? Wire.HashText(query.AgentToken) : "";
        var services = Published();
        if (action == "service-list")
            return new Reply { Status = "ok", Services = services.Where(service => Allowed(service, caller.Id, tokenHash).Length > 0)
                .Select(service => Describe(service, provider)).ToArray() };

        var selected = services.FirstOrDefault(service => service.Id == query.Id);
        var operations = selected == null ? Array.Empty<ServiceEndpoint>() : Allowed(selected, caller.Id, tokenHash);
        if (operations.Length == 0) return new Reply { Status = "service-unavailable" };
        if (action == "service-info")
        {
            var detail = Describe(selected, provider);
            detail.Help = selected.Help;
            detail.Operations = operations.Select(operation => operation.Describe()).ToArray();
            return new Reply { Status = "ok", Services = new[] { detail } };
        }

        var endpoint = operations.FirstOrDefault(operation => operation.Id == query.Operation);
        if (endpoint == null) return new Reply { Status = "operation-unavailable" };
        return Execute(caller.Id, selected, endpoint, query.Body);
    }

    internal Reply HandlePublic(ServiceQuery query)
    {
        var timer = Stopwatch.StartNew();
        Reply result;
        try
        {
            var service = Published().FirstOrDefault(item => item.Id == query?.Id);
            var endpoint = service?.Operations.FirstOrDefault(item => item.Id == query.Operation);
            result = endpoint == null || Fingerprint(endpoint) != query.EndpointFingerprint
                ? new Reply { Status = "operation-unavailable" } : Execute(PublicServiceApi.Caller, service, endpoint, query.Body);
        }
        catch (Exception ex) when (ex is IOException || ex is ArgumentException || ex is InvalidOperationException || ex is UnauthorizedAccessException)
        { result = new Reply { Status = "service-config" }; }
        Audit(PublicServiceApi.Caller, true, query, result, timer.ElapsedMilliseconds);
        return result;
    }

    internal static string Fingerprint(ServiceEndpoint endpoint) =>
        Wire.HashText(endpoint.Id + "\n" + endpoint.Method + "\n" + endpoint.Endpoint);

    private Reply Execute(string caller, ServiceDefinition service, ServiceEndpoint endpoint, string body)
    {
        if (endpoint.Method == "GET" && !string.IsNullOrEmpty(body) ||
            endpoint.Method == "POST" && !JsonValue(body, BodyLimit)) return new Reply { Status = "bad-input" };
        if (!capacity.Wait(0)) return new Reply { Status = "service-busy" };
        try
        {
            if (!Reserve(caller, service)) return new Reply { Status = "rate-limit" };
            return Invoke(endpoint, body);
        }
        finally { capacity.Release(); }
    }

    private bool Reserve(string caller, ServiceDefinition service)
    {
        lock (gate)
        {
            var now = DateTime.UtcNow;
            if (now >= minute) { requests.Clear(); minute = now.AddMinutes(1); }
            var key = caller + "/" + service.Id;
            requests.TryGetValue(key, out int used);
            if (used >= service.RequestsPerMinute) return false;
            requests[key] = used + 1;
            return true;
        }
    }

    private static ServiceEndpoint[] Allowed(ServiceDefinition service, string peer, string tokenHash)
    {
        if (tokenHash == null) return service.AllowedDevices.Contains(peer) ? service.Operations : Array.Empty<ServiceEndpoint>();
        var grant = service.Agents.FirstOrDefault(agent => agent.Device == peer && SameHash(agent.TokenHash, tokenHash));
        return grant == null ? Array.Empty<ServiceEndpoint>() : service.Operations.Where(operation => grant.Operations.Contains(operation.Id)).ToArray();
    }

    private static bool SameHash(string expected, string actual)
    {
        if (actual.Length != expected.Length) return false;
        int difference = 0;
        for (int i = 0; i < expected.Length; i++) difference |= char.ToUpperInvariant(expected[i]) ^ actual[i];
        return difference == 0;
    }

    private static Reply Invoke(ServiceEndpoint endpoint, string body)
    {
        var request = (HttpWebRequest)WebRequest.Create(endpoint.Endpoint);
        request.Method = endpoint.Method;
        request.Proxy = null;
        request.AllowAutoRedirect = false;
        request.MaximumResponseHeadersLength = 16;
        request.Timeout = 10_000;
        request.ReadWriteTimeout = 4000;
        request.ServicePoint.Expect100Continue = false;
        request.Accept = "application/json, text/plain";
        using (var deadline = new CancellationTokenSource(12_000))
        using (deadline.Token.Register(request.Abort))
        {
            try
            {
                if (endpoint.Method == "POST")
                {
                    byte[] data = Encoding.UTF8.GetBytes(body);
                    request.ContentType = "application/json; charset=utf-8";
                    request.ContentLength = data.Length;
                    using (var outbound = request.GetRequestStream()) outbound.Write(data, 0, data.Length);
                }
                using (var response = (HttpWebResponse)request.GetResponse()) return ReadResponse(response);
            }
            catch (WebException ex) when (ex.Response is HttpWebResponse)
            {
                using (var response = (HttpWebResponse)ex.Response)
                    return new Reply { Status = "service-http-error", ServiceStatus = (int)response.StatusCode };
            }
            catch (WebException) { return new Reply { Status = deadline.IsCancellationRequested ? "service-timeout" : "service-offline" }; }
            catch (IOException) { return new Reply { Status = deadline.IsCancellationRequested ? "service-timeout" : "service-response" }; }
        }
    }

    private static Reply ReadResponse(HttpWebResponse response)
    {
        int code = (int)response.StatusCode;
        if (code < 200 || code >= 300) return new Reply { Status = "service-http-error", ServiceStatus = code };
        if (response.ContentLength > BodyLimit) return new Reply { Status = "response-too-large", ServiceStatus = code };
        using (var stream = response.GetResponseStream())
        {
            var bytes = new byte[BodyLimit + 1];
            int total = 0;
            while (total < bytes.Length)
            {
                int count = stream.Read(bytes, total, bytes.Length - total);
                if (count == 0) break;
                total += count;
            }
            return total > BodyLimit ? new Reply { Status = "response-too-large", ServiceStatus = code } :
                new Reply { Status = "ok", ServiceStatus = code, ServiceBody = Encoding.UTF8.GetString(bytes, 0, total) };
        }
    }

    private void Audit(string caller, bool agent, ServiceQuery query, Reply result, long elapsed)
    {
        lock (auditGate)
        {
            try
            {
                if (File.Exists(audit) && new FileInfo(audit).Length > 256 * 1024)
                {
                    Storage.TryDelete(audit + ".previous");
                    File.Move(audit, audit + ".previous");
                }
                File.AppendAllText(audit, Wire.Json(new { At = DateTime.UtcNow.ToString("o"), Caller = caller, Agent = agent,
                    Service = Key(query?.Id) ? query.Id : null, Operation = Key(query?.Operation) ? query.Operation : null,
                    result.Status, result.ServiceStatus, Milliseconds = elapsed }) + Environment.NewLine, Encoding.UTF8);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { }
        }
    }

    private static ServiceCard Describe(ServiceDefinition service, string provider) => new ServiceCard
    { Id = service.Id, Name = service.Name, Description = service.Description, Version = service.Version, Provider = provider,
        RequestsPerMinute = service.RequestsPerMinute };

    private static bool Key(string value) => value != null && Regex.IsMatch(value, @"\A[a-z0-9][a-z0-9-]{0,47}\z");
    private static bool Text(string value, int limit) => !string.IsNullOrWhiteSpace(value) && Encoding.UTF8.GetByteCount(value) <= limit;
    private static bool JsonValue(string value, int limit)
    {
        if (!Text(value, limit)) return false;
        try { Wire.Parse<object>(value); return true; }
        catch (Exception ex) when (ex is ArgumentException || ex is InvalidOperationException) { return false; }
    }

    private static bool LocalEndpoint(string value) => Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
        uri.Scheme == "http" && uri.Host == "127.0.0.1" && uri.Port is >= 1024 and <= 65535 &&
        uri.UserInfo.Length == 0 && uri.Fragment.Length == 0 && uri.Query.Length == 0;

    private static ServiceDefinition[] ReadConfig(string path)
    {
        if (new FileInfo(path).Length > ConfigLimit) throw new InvalidDataException("Манифест сервисов слишком большой.");
        var services = Storage.Load<ServiceDefinition[]>(path);
        if (services == null || services.Length > 20 || services.Any(service => service == null || !Key(service.Id)) ||
            services.Select(service => service.Id).Distinct().Count() != services.Length)
            throw new InvalidDataException("Допустимо до 20 сервисов с уникальными идентификаторами.");
        foreach (var service in services)
        {
            service.AllowedDevices ??= Array.Empty<string>();
            service.Agents ??= Array.Empty<ServiceAgentGrant>();
            if (!Text(service.Name, 150) || !Text(service.Description, 420) || !Text(service.Version, 48) ||
                !Text(service.Help, 4000) || service.RequestsPerMinute is < 1 or > 120 || service.AllowedDevices.Length > 100 ||
                service.AllowedDevices.Any(device => !Wire.IsId(device)) || service.Operations is not { Length: >= 1 and <= 8 })
                throw new InvalidDataException("Проверьте описание, список устройств и операции сервиса " + service.Id + ".");
            if (service.Operations.Any(operation => operation == null || !Key(operation.Id) ||
                    operation.Method is not ("GET" or "POST") || !LocalEndpoint(operation.Endpoint) || !Text(operation.Description, 480) ||
                    !JsonValue(operation.InputSchema, 1200) || !JsonValue(operation.OutputSchema, 1200) ||
                    operation.Example != null && !JsonValue(operation.Example, 1200)) ||
                service.Operations.Select(operation => operation.Id).Distinct().Count() != service.Operations.Length)
                throw new InvalidDataException("Проверьте адреса и описания операций сервиса " + service.Id + ".");
            if (service.Agents.Length > 100 || service.Agents.Any(grant => grant == null || !Wire.IsId(grant.Device) || !Wire.IsHash(grant.TokenHash) ||
                    grant.Operations is not { Length: >= 1 and <= 8 } ||
                    grant.Operations.Any(id => !service.Operations.Any(operation => operation.Id == id))))
                throw new InvalidDataException("Проверьте разрешения агентов сервиса " + service.Id + ".");
            if (Encoding.UTF8.GetByteCount(Wire.Json(new { service.Help, Operations = service.Operations.Select(operation => operation.Describe()) })) > 90_000)
                throw new InvalidDataException("Описание сервиса слишком большое.");
        }
        return services;
    }
}

internal static class ServiceClient
{
    internal static int Register(string profilePath, string manifest, string report)
    {
        if (string.IsNullOrWhiteSpace(report)) return 2;
        try
        {
            string path = Path.GetFullPath(profilePath);
            if (!string.Equals(Path.GetFileName(path), "portable.json", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Укажите профиль portable.json этого устройства.");
            using (var link = new Portable(Storage.Load<PortableProfile>(path)))
                new ServiceRuntime(Path.GetDirectoryName(path)).Register(manifest);
            Storage.Save(report, new Reply { Status = "ok" }, true);
            return 0;
        }
        catch (Exception ex)
        {
            Storage.Save(report, new Reply { Status = "error", Note = ex.GetBaseException().Message }, true);
            return 1;
        }
    }
    internal static Reply Exchange(Action<Action<Stream>> connect, string peer, string action, ServiceQuery query)
    {
        Reply result = null;
        connect(stream =>
        {
            Wire.Write(stream, new Request { Action = action, Target = peer, Service = query });
            result = Wire.Read<Reply>(stream);
        });
        return result;
    }

    internal static int Command(string action, string profilePath, string peer, string service, string operation,
        string inputFile, string grantFile, string report, string search)
    {
        if (string.IsNullOrEmpty(report)) return 2;
        Reply result;
        try
        {
            var profile = Storage.Load<PortableProfile>(profilePath ?? throw new ArgumentException("Укажите профиль одобренного клиента."));
            using (var link = new Portable(profile))
            {
                string token = ReadSmall(grantFile, 100)?.Trim();
                if (grantFile != null && !Wire.IsHash(token)) throw new ArgumentException("Файл разрешения агента повреждён.");
                if (action == "service-peers") result = new Reply { Status = "ok", Peer = profile.Id, Contacts = Directory(link) };
                else if (action == "service-search")
                {
                    var words = Regex.Split(search ?? "", @"[^\p{L}\p{N}-]+").Where(word => word.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).Take(12).ToArray();
                    var found = new ConcurrentBag<ServiceCard>();
                    Parallel.ForEach(Directory(link).Where(device => device.Online && !device.Server &&
                        Version.TryParse(device.Version, out var version) && version >= new Version(0, 2, 9)),
                        new ParallelOptions { MaxDegreeOfParallelism = 4 }, provider =>
                    {
                        try
                        {
                            var answer = Exchange(work => link.Connect(new Peer { Id = provider.Id }, 4800, work),
                                provider.Id, "service-list", new ServiceQuery { AgentToken = token });
                            if (answer.Status != "ok") return;
                            foreach (var card in answer.Services ?? Array.Empty<ServiceCard>())
                            {
                                card.Provider = provider.Id;
                                card.ProviderName = provider.Name;
                                found.Add(card);
                            }
                        }
                        catch (Exception ex) when (ex is IOException || ex is System.Net.Sockets.SocketException || ex is AggregateException ||
                            ex is InvalidOperationException || ex is System.Security.Authentication.AuthenticationException) { }
                    });
                    var ranked = found.Select(card => new { Card = card, Score = Score(card, words) })
                        .Where(item => words.Length == 0 || item.Score > 0).OrderByDescending(item => item.Score)
                        .ThenBy(item => item.Card.Name, StringComparer.CurrentCultureIgnoreCase).Take(30).Select(item => item.Card).ToArray();
                    result = new Reply { Status = "ok", Services = ranked };
                }
                else
                {
                    if (!Wire.IsId(peer) || peer == profile.Id) throw new ArgumentException("Укажите идентификатор устройства.");
                    var query = new ServiceQuery { Id = service, Operation = operation,
                        Body = ReadSmall(inputFile, ServiceRuntime.BodyLimit), AgentToken = token };
                    result = Exchange(work => link.Connect(new Peer { Id = peer }, 16_000, work), peer, action, query);
                }
            }
        }
        catch (Exception ex) { result = new Reply { Status = "error", Note = ex.GetBaseException().Message }; }
        Storage.Save(report, result, true);
        return result.Status == "ok" ? 0 : 1;
    }

    private static PortableContact[] Directory(Portable link)
    {
        var contacts = new List<PortableContact>();
        string after = null;
        do
        {
            var page = link.Command(new RelayHello { Action = "directory", After = after });
            if (page.Status != "ok") throw new IOException("Каталог сети недоступен.");
            contacts.AddRange(page.Contacts);
            if (page.After != null && string.CompareOrdinal(page.After, after) <= 0) throw new IOException("Повреждён ответ каталога.");
            after = page.After;
        } while (after != null);
        return contacts.ToArray();
    }

    private static int Score(ServiceCard card, string[] words) => words.Sum(word =>
        card.Id?.IndexOf(word, StringComparison.OrdinalIgnoreCase) >= 0 || card.Name?.IndexOf(word, StringComparison.OrdinalIgnoreCase) >= 0 ? 3 :
        card.Description?.IndexOf(word, StringComparison.OrdinalIgnoreCase) >= 0 ? 1 : 0);

    private static string ReadSmall(string file, int maximum)
    {
        if (file == null) return null;
        if (new FileInfo(file).Length > maximum) throw new InvalidDataException("Входной файл слишком большой.");
        return File.ReadAllText(file, Encoding.UTF8);
    }
}
