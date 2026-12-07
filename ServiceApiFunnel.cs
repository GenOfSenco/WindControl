using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;

namespace WindControl;

internal static class ServiceApiFunnel
{
    private const int PublicPort = 10000;
    private static readonly string Target = "http://127.0.0.1:" + PublicServiceApi.LoopbackPort;

    internal static Reply Configure(PublicServiceApi api)
    {
        string exe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Tailscale", "tailscale.exe");
        if (!File.Exists(exe)) return Fail("Tailscale не найден. Подключите HTTPS-прокси к локальному порту API.");
        try
        {
            string status = Output(exe, "status --json");
            string host = status == null ? null : Wire.Parse<Status>(status)?.Self?.DNSName?.TrimEnd('.');
            if (string.IsNullOrEmpty(host) || !host.EndsWith(".ts.net", StringComparison.OrdinalIgnoreCase) ||
                Uri.CheckHostName(host) != UriHostNameType.Dns) return Fail("Сервер не подключён к Tailscale.");
            string key = host + ":" + PublicPort;
            string baseUrl = "https://" + key;
            string raw = Output(exe, "serve status --json");
            if (raw == null) return Fail("Tailscale не дал прочитать состояние маршрутов.");
            var before = Wire.Parse<Config>(raw);
            if (Owned(before, key)) return api.Configure(baseUrl);
            if (before?.TCP?.ContainsKey(PublicPort.ToString()) == true ||
                before?.Web?.ContainsKey(key) == true || before?.AllowFunnel?.ContainsKey(key) == true)
                return Fail("Порт Funnel 10000 уже используется. Укажите адрес своего HTTPS-прокси.");

            var local = api.Configure(null);
            if (local.Status != "ok") return local;
            if (Output(exe, "funnel --bg --yes --https=" + PublicPort + " " + Target) == null)
                return Fail("Tailscale отклонил публикацию. Проверьте права на Funnel на сервере.");
            string updated = Output(exe, "serve status --json");
            return updated != null && Owned(Wire.Parse<Config>(updated), key)
                ? api.Configure(baseUrl) : Fail("Tailscale пока не подтвердил HTTPS-маршрут API.");
        }
        catch (Exception ex) when (ex is IOException || ex is ArgumentException || ex is InvalidOperationException || ex is Win32Exception)
        { return Fail("Не удалось настроить HTTPS через Tailscale."); }
    }

    private static bool Owned(Config config, string key) =>
        config?.AllowFunnel?.TryGetValue(key, out bool publicRoute) == true && publicRoute &&
        config.Web?.TryGetValue(key, out var web) == true && web.Handlers?.Count == 1 &&
        web.Handlers.TryGetValue("/", out var handler) && handler.Proxy?.TrimEnd('/') == Target;

    private static Reply Fail(string note) => new Reply { Status = "funnel-unavailable", Note = note };

    private static string Output(string executable, string args)
    {
        using var process = Process.Start(new ProcessStartInfo(executable, args)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
        });
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(5000)) { process.Kill(); return null; }
        stderr.GetAwaiter().GetResult();
        return process.ExitCode == 0 ? stdout.GetAwaiter().GetResult() : null;
    }

    private sealed class Status { public SelfInfo Self { get; set; } }
    private sealed class SelfInfo { public string DNSName { get; set; } }
    private sealed class Config
    {
        public Dictionary<string, object> TCP { get; set; }
        public Dictionary<string, WebConfig> Web { get; set; }
        public Dictionary<string, bool> AllowFunnel { get; set; }
    }
    private sealed class WebConfig { public Dictionary<string, Handler> Handlers { get; set; } }
    private sealed class Handler { public string Proxy { get; set; } }
}
