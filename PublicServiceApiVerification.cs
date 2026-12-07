using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace WindControl;

internal static class PublicServiceApiVerification
{
    internal static int Run(string root)
    {
        Directory.CreateDirectory(root);
        using var report = new StreamWriter(Path.Combine(root, "public-api-test.txt")) { AutoFlush = true };
        var local = new TcpListener(IPAddress.Loopback, 0);
        local.Start();
        try
        {
            string endpoint = "http://127.0.0.1:" + ((IPEndPoint)local.LocalEndpoint).Port;
            using var identity = new HostIdentity(Path.Combine(root, "host"));
            using var relay = new HostRelay(identity, IPAddress.Loopback, 0, personal: true, publicApiPort: 0);
            var ownerProfile = identity.LocalClient(relay.Port);
            relay.ApproveLocal(ownerProfile, owner: true);
            using var owner = new Portable(ownerProfile);
            string invite = relay.IssueInvitation();
            var profile = new PortableProfile { Host = "127.0.0.1", Port = relay.Port, Certificate = identity.CertificateHash(),
                Enrollment = invite, Contacts = Array.Empty<PortableContact>() };
            profile.InitializeAccount(null, "Service provider");
            using var provider = new Portable(profile);
            Check(provider.Command(new RelayHello { Action = "listen", Enrollment = invite, Name = profile.Name }).Status == "pending", "Provider is not pending.");
            Check(owner.Command(new RelayHello { Action = "admin-approve", Target = profile.Id }).Status == "ok", "Provider cannot be approved.");
            Check(provider.Command(new RelayHello { Action = "service-api-enable" }).Status == "denied", "Guest can publish the HTTP listener.");
            var configured = owner.Command(new RelayHello { Action = "service-api-enable" });
            Check(configured.Status == "ok", "HTTP listener failed to start.");
            string url = configured.ApiBaseUrl;
            string providerRoot = Path.Combine(root, "provider");
            Directory.CreateDirectory(providerRoot);
            using var node = new Node(providerRoot, provider.View, portable: provider);
            var echo = new ServiceEndpoint { Id = "echo", Method = "POST", Endpoint = endpoint + "/echo",
                Description = "Echo the input", InputSchema = "{}", OutputSchema = "{}" };
            var status = new ServiceEndpoint { Id = "status", Method = "GET", Endpoint = endpoint + "/status",
                Description = "Report status", InputSchema = "{}", OutputSchema = "{}" };
            var definitions = new[] { new ServiceDefinition { Id = "demo", Name = "Fixture", Version = "1.0", Description = "Echo",
                Help = "Example", Operations = new[] { echo, status } } };
            Storage.Save(Path.Combine(providerRoot, "services.json"), definitions, true);
            node.Start();
            var clock = Stopwatch.StartNew();
            while (!node.View.RelayOnline && clock.ElapsedMilliseconds < 7000) Thread.Sleep(100);
            Check(node.View.RelayOnline, "Provider is offline.");

            var issue = provider.Command(new RelayHello { Action = "service-api-create", Api = new ServiceApiRequest
            {
                Label = "Test publisher", Service = "demo", LifetimeDays = 1, RequestsPerMinute = 1,
                Operations = new[] { new ServiceApiOperation { Id = echo.Id, Method = echo.Method,
                    Fingerprint = ServiceRuntime.Fingerprint(echo) } }
            } });
            Check(issue.Status == "ok" && Wire.IsHash(issue.ApiToken), "Key issuance failed: " + issue.Status + " " + issue.Note);
            var ownKeys = provider.Command(new RelayHello { Action = "service-api-list" }).ApiKeys;
            Check(ownKeys.Length == 1 && ownKeys[0].Expires > DateTime.UtcNow &&
                owner.Command(new RelayHello { Action = "service-api-list" }).ApiKeys.Length == 0, "Key leaked to another account.");
            Check(!File.ReadAllText(Path.Combine(identity.Root, "service-public-api.json")).Contains(issue.ApiToken), "Plaintext key was stored.");
            Check(Http(url).Code == 401, "Anonymous access was accepted.");
            Check(Http(url, issue.ApiToken).Body.Contains("echo") && !Http(url, issue.ApiToken).Body.Contains(endpoint), "Unexpected operation discovery data.");
            Check(Http(url + "/status", issue.ApiToken).Code == 403 && Http(url + "/echo", issue.ApiToken).Code == 403,
                "The grant permitted an unlisted operation or wrong method.");

            var upstream = Task.Run(() => ServeEcho(local));
            const string input = "{\"demo\":42}";
            var result = Http(url + "/echo", issue.ApiToken, input);
            Check(result.Code == 200 && (string)((System.Collections.Generic.Dictionary<string, object>)Wire.Parse<object>(result.Body))["body"] == input,
                "The public request did not reach the provider or the response changed.");
            Check(upstream.Wait(4000), "Upstream did not complete.");
            Check(Http(url + "/echo", issue.ApiToken, input).Code == 429, "The rate limit was not enforced.");
            Check(owner.Command(new RelayHello { Action = "service-api-revoke", Target = ownKeys[0].Id }).Status == "not-found",
                "A different account could revoke a key.");
            Check(provider.Command(new RelayHello { Action = "service-api-revoke", Target = ownKeys[0].Id }).Status == "ok" &&
                Http(url, issue.ApiToken).Code == 401, "Revoked key remained usable.");

            var broad = provider.Command(new RelayHello { Action = "service-api-create", Api = new ServiceApiRequest
            {
                Label = "No key limit", Service = "demo", LifetimeDays = 0, RequestsPerMinute = 0,
                Operations = definitions[0].Operations.Select(op => new ServiceApiOperation { Id = op.Id, Method = op.Method,
                    Fingerprint = ServiceRuntime.Fingerprint(op) }).ToArray()
            } });
            Check(broad.Status == "ok" && Http(url, broad.ApiToken).Body.Contains("status"), "Unrestricted key did not get both selected operations.");
            echo.Endpoint = endpoint + "/different";
            Storage.Save(Path.Combine(providerRoot, "services.json"), definitions, true);
            Check(Http(url + "/echo", broad.ApiToken, input).Code == 404, "Old key reached an operation with changed routing.");
            Check(owner.Command(new RelayHello { Action = "service-api-disable" }).Status == "ok" &&
                provider.Command(new RelayHello { Action = "service-api-list" }).ApiBaseUrl == null, "Admin could not turn off the entry point.");
            report.WriteLine("PASS: real HTTP-to-TLS-relay-to-provider call, authentication, operation and method scope, rate, key privacy, revocation, and route changes.");
            return 0;
        }
        catch (Exception ex) { report.WriteLine(ex); return 1; }
        finally { local.Stop(); }
    }

    private static (int Code, string Body) Http(string url, string token = null, string body = null)
    {
        var request = (HttpWebRequest)WebRequest.Create(url);
        request.Proxy = null;
        request.Timeout = 10_000;
        request.ServicePoint.Expect100Continue = false;
        if (token != null) request.Headers["Authorization"] = "Bearer " + token;
        if (body != null)
        {
            request.Method = "POST";
            request.ContentType = "application/json";
            byte[] data = Encoding.UTF8.GetBytes(body);
            request.ContentLength = data.Length;
            using var outbound = request.GetRequestStream();
            outbound.Write(data, 0, data.Length);
        }
        try { using var response = (HttpWebResponse)request.GetResponse(); return Read(response); }
        catch (WebException ex) when (ex.Response is HttpWebResponse)
        { using var response = (HttpWebResponse)ex.Response; return Read(response); }
    }

    private static (int Code, string Body) Read(HttpWebResponse response)
    {
        using var reader = new StreamReader(response.GetResponseStream());
        return ((int)response.StatusCode, reader.ReadToEnd());
    }

    private static void ServeEcho(TcpListener listener)
    {
        using var socket = listener.AcceptTcpClient();
        using var stream = socket.GetStream();
        using var reader = new StreamReader(stream, Encoding.ASCII);
        stream.ReadTimeout = 4000;
        Check(reader.ReadLine()?.StartsWith("POST /echo ", StringComparison.Ordinal) == true, "Wrong upstream route.");
        int size = 0;
        for (string line; !string.IsNullOrEmpty(line = reader.ReadLine());)
            if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)) size = int.Parse(line.Substring(15));
        Check(size is > 0 and < 500, "Bad upstream size.");
        var body = new char[size];
        Check(reader.ReadBlock(body, 0, body.Length) == size, "Truncated upstream body.");
        byte[] response = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nConnection: close\r\nContent-Length: " +
            size + "\r\n\r\n" + new string(body));
        stream.Write(response, 0, response.Length);
    }

    private static void Check(bool success, string reason)
    {
        if (!success) throw new InvalidOperationException(reason);
    }
}
