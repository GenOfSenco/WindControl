using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;

namespace WindControl;

internal static class ServiceVerification
{
    internal static void Run(string root, Node guest, Node provider, Node owner, PortableProfile guestProfile,
        PortableProfile providerProfile, PortableProfile agentProfile, TextWriter log)
    {
        var target = new Peer { Id = providerProfile.Id };
        var local = new TcpListener(IPAddress.Loopback, 0);
        local.Start();
        var endpoint = "http://127.0.0.1:" + ((IPEndPoint)local.LocalEndpoint).Port;
        var task = Task.Run(() => Serve(local));
        try
        {
            string token = Wire.NewToken();
            var manifest = new[] { new ServiceDefinition
            {
                Id = "sample", Name = "Обработка данных", Description = "Возвращает входной объект", Version = "1.0",
                Help = "Отправьте объект JSON в операцию echo.", AllowedDevices = new[] { guestProfile.Id },
                Agents = new[] { new ServiceAgentGrant { Device = owner.View.Self.Id, TokenHash = Wire.HashText(token), Operations = new[] { "echo" } } },
                Operations = new[] {
                    new ServiceEndpoint { Id = "echo", Method = "POST", Description = "Эхо JSON", Endpoint = endpoint + "/echo",
                        InputSchema = "{\"type\":\"object\"}", OutputSchema = "{\"type\":\"object\"}", Example = "{\"value\":1}" },
                    new ServiceEndpoint { Id = "status", Method = "GET", Description = "Статус", Endpoint = endpoint + "/status",
                        InputSchema = "{}", OutputSchema = "{}" }
                }
            } };
            string config = Path.Combine(root, "service-fixture.json");
            Storage.Save(config, manifest);
            string providerPortable = Path.Combine(root, "b", "portable.json");
            Storage.Save(providerPortable, providerProfile);
            try
            {
                RunCli("--service-register --profile " + Program.Quote(providerPortable) + " --manifest " + Program.Quote(config) +
                    " --report " + Program.Quote(Path.Combine(root, "service-registration-result.json")));
            }
            finally { Storage.TryDelete(providerPortable); }
            var list = guest.ServiceRequest(target, "service-list", new ServiceQuery());
            Check(list.Status == "ok" && list.Services.Single().Id == "sample", "Guest did not discover the service.");
            var hidden = owner.ServiceRequest(target, "service-list", new ServiceQuery());
            Check(hidden.Status == "ok" && hidden.Services.Length == 0, "Owner saw a service the provider did not share with them.");
            var scoped = owner.ServiceRequest(target, "service-info", new ServiceQuery { Id = "sample", AgentToken = token });
            Check(scoped.Status == "ok" && scoped.Services.Single().Operations.Single().Id == "echo" &&
                !Wire.Json(scoped).Contains(endpoint), "Agent scope or metadata isolation failed.");
            var denied = owner.ServiceRequest(target, "service-call", new ServiceQuery { Id = "sample", Operation = "status", AgentToken = token });
            Check(denied.Status == "operation-unavailable", "Agent invoked an operation outside the grant.");
            const string body = "{\"value\":29}";
            var result = guest.ServiceRequest(target, "service-call", new ServiceQuery { Id = "sample", Operation = "echo", Body = body });
            Check(result.Status == "ok" && result.ServiceStatus == 200 && result.ServiceBody == body, "Remote service did not return the result.");

            string input = Path.Combine(root, "service-input.json");
            File.WriteAllText(input, body);
            string grant = Path.Combine(root, "service-agent.token");
            string profile = Path.Combine(root, "service-agent-profile.json");
            File.WriteAllText(grant, token);
            Storage.Save(profile, agentProfile);
            try
            {
                string search = Path.Combine(root, "service-agent-search.json");
                string common = " --profile " + Program.Quote(profile) + " --grant-file " + Program.Quote(grant);
                RunCli("--service-search" + common + " --query " + Program.Quote("обработка") + " --report " + Program.Quote(search));
                Check(Storage.Load<Reply>(search).Services.Single().Provider == providerProfile.Id, "The agent did not find the provider by search.");
                string report = Path.Combine(root, "service-agent-result.json");
                string arguments = "--service-call" + common + " --peer " + target.Id +
                    " --service sample --operation echo --input " + Program.Quote(input) +
                    " --report " + Program.Quote(report);
                RunCli(arguments);
                Check(Storage.Load<Reply>(report).ServiceBody == body, "The agent CLI returned different data.");
            }
            finally { Storage.TryDelete(grant); Storage.TryDelete(profile); }

            provider.Services.Remove("sample");
            Check(guest.ServiceRequest(target, "service-list", new ServiceQuery()).Services.Length == 0,
                "Revoked service was still discoverable.");
            Task.WhenAny(task, Task.Delay(1500)).GetAwaiter().GetResult();
            Check(task.Status == TaskStatus.RanToCompletion, "The local HTTP test handler did not complete two calls.");
            string audit = File.ReadAllText(Path.Combine(root, "b", "service-audit.jsonl"));
            Check(audit.Contains("\"Agent\":true") && !audit.Contains(token) && !audit.Contains(body), "The service audit exposed private data.");
            log.WriteLine("PASS: a remote service was discovered and called through a real HTTP provider and the standalone agent CLI; scoped permissions and removal were enforced.");
        }
        finally { local.Stop(); }
    }

    private static void RunCli(string arguments)
    {
        using (var process = Process.Start(new ProcessStartInfo(typeof(ServiceVerification).Assembly.Location, arguments)
            { UseShellExecute = false, CreateNoWindow = true }))
            Check(process.WaitForExit(18_000) && process.ExitCode == 0, "The agent CLI did not receive a result.");
    }

    private static void Serve(TcpListener listener)
    {
        for (int i = 0; i < 2; i++)
        using (var socket = listener.AcceptTcpClient())
        using (var stream = socket.GetStream())
        using (var reader = new StreamReader(stream, Encoding.ASCII))
        {
            stream.ReadTimeout = 4000;
            Check(reader.ReadLine()?.StartsWith("POST /echo ", StringComparison.Ordinal) == true, "Unexpected service HTTP request.");
            int length = 0;
            for (string line; !string.IsNullOrEmpty(line = reader.ReadLine());)
                if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)) length = int.Parse(line.Substring(15).Trim());
            Check(length is > 0 and < 256, "Unexpected service input length.");
            var chars = new char[length];
            Check(reader.ReadBlock(chars, 0, chars.Length) == length, "Service payload was truncated.");
            var response = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nConnection: close\r\nContent-Length: " + length + "\r\n\r\n" + new string(chars));
            stream.Write(response, 0, response.Length);
        }
    }

    private static void Check(bool success, string message)
    { if (!success) throw new InvalidOperationException(message); }
}
