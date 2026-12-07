using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace WindControl;

// Holds the public endpoints while the signed server worker is replaced.
// The forwarding process never terminates TLS or handles device credentials.
internal static class HostFront
{
    private static string Flag(string root) => Path.Combine(root, "front-enabled.json");
    private static string StopPath(string root) => Path.Combine(root, "front-stop.json");
    private static string StatusPath(string root) => Path.Combine(root, "front-status.json");
    private static string TargetPath(string root) => Path.Combine(root, "front-target.json");

    internal static bool Enabled(string root) => File.Exists(Flag(root));

    internal static void Start(string root, bool loopback)
    {
        Storage.TryDelete(StopPath(root));
        if (!Enabled(root)) Storage.Save(Flag(root), true, true);
        var current = Live(root);
        if (current != null) return;
        var start = new ProcessStartInfo(typeof(HostFront).Assembly.Location,
            "--front --root " + Program.Quote(root) + (loopback ? " --host-loopback" : ""))
        { UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden };
        using (Process.Start(start)) { }
    }

    internal static void SetTarget(string root, int port) => Storage.Save(TargetPath(root), port, true);

    internal static void Stop(string root)
    {
        Storage.TryDelete(TargetPath(root));
        Storage.Save(StopPath(root), true, true);
    }

    internal static int[] Ports(string root) => Live(root)?.Ports ?? Array.Empty<int>();
    internal static int PortOwner(string root) => Live(root)?.Pid ?? 0;

    private static State Live(string root)
    {
        try
        {
            if (!File.Exists(StatusPath(root))) return null;
            var state = Storage.Load<State>(StatusPath(root));
            using (var process = Process.GetProcessById(state.Pid))
                return !process.HasExited && process.StartTime.ToUniversalTime().Ticks == state.Start ? state : null;
        }
        catch (Exception ex) when (ex is IOException || ex is ArgumentException || ex is InvalidOperationException ||
            ex is System.ComponentModel.Win32Exception || ex is UnauthorizedAccessException) { return null; }
    }

    internal static int Run(string root, bool loopback)
    {
        if (!File.Exists(Path.Combine(root, "server.identity")) || !Enabled(root)) return 1;
        using (var single = new Mutex(false, @"Local\WindControl-Front-" + Wire.HashText(root.ToUpperInvariant())))
        {
            try { if (!single.WaitOne(0)) return 0; }
            catch (AbandonedMutexException) { }
            try
            {
                using var lifetime = HostStartup.LockWorker(root, "host-front.lock");
                return lifetime == null ? 0 : RunEndpoints(root, loopback);
            }
            finally { single.ReleaseMutex(); }
        }
    }

    private static int RunEndpoints(string root, bool loopback)
    {
        var listeners = new Dictionary<int, TcpListener>();
        var connections = new ConcurrentDictionary<TcpClient, byte>();
        var listenOn = loopback ? IPAddress.Loopback : IPAddress.Any;
        using (var capacity = new SemaphoreSlim(100, 100))
        using (var stopping = new CancellationTokenSource())
        using (var process = Process.GetCurrentProcess())
        {
            var status = new State { Pid = process.Id, Start = process.StartTime.ToUniversalTime().Ticks };
            Storage.Save(StatusPath(root), status, true);
            try
            {
                while (!File.Exists(StopPath(root)))
                {
                    foreach (var port in new[] { 8443, 8444 })
                    {
                        if (listeners.ContainsKey(port)) continue;
                        var socket = new TcpListener(listenOn, port) { ExclusiveAddressUse = true };
                        try { socket.Start(48); }
                        catch (SocketException) { socket.Stop(); continue; }
                        listeners.Add(port, socket);
                        _ = Serve(socket, root, connections, capacity, stopping.Token);
                        status.Ports = listeners.Keys.OrderBy(p => p).ToArray();
                        Storage.Save(StatusPath(root), status, true);
                    }
                    Thread.Sleep(500);
                }
                return 0;
            }
            finally
            {
                stopping.Cancel();
                foreach (var socket in listeners.Values) socket.Stop();
                foreach (var socket in connections.Keys) socket.Close();
                Storage.TryDelete(StatusPath(root));
            }
        }
    }

    private static async Task Serve(TcpListener endpoint, string root, ConcurrentDictionary<TcpClient, byte> connections,
        SemaphoreSlim capacity, CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            TcpClient remote;
            try { remote = await endpoint.AcceptTcpClientAsync().ConfigureAwait(false); }
            catch (Exception ex) when (ex is SocketException || ex is ObjectDisposedException || ex is InvalidOperationException) { return; }
            if (stop.IsCancellationRequested || !capacity.Wait(0)) { remote.Dispose(); continue; }
            connections.TryAdd(remote, 0);
            if (stop.IsCancellationRequested) remote.Close();
            _ = Forward(remote, root, connections, capacity);
        }
    }

    private static async Task Forward(TcpClient remote, string root, ConcurrentDictionary<TcpClient, byte> connections,
        SemaphoreSlim capacity)
    {
        try
        {
            if (!File.Exists(TargetPath(root))) return;
            int port = Storage.Load<int>(TargetPath(root));
            if (port < 1024 || port > 65535 || port == 8443 || port == 8444) return;
            using (var local = new TcpClient())
            {
                await local.ConnectAsync(IPAddress.Loopback, port).ConfigureAwait(false);
                local.NoDelay = remote.NoDelay = true;
                var uplink = remote.GetStream().CopyToAsync(local.GetStream(), 65_536);
                var downlink = local.GetStream().CopyToAsync(remote.GetStream(), 65_536);
                await Task.WhenAny(uplink, downlink).ConfigureAwait(false);
                remote.Close();
                local.Close();
                await Task.WhenAll(uplink, downlink).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is IOException || ex is SocketException || ex is ArgumentException ||
            ex is InvalidOperationException || ex is UnauthorizedAccessException) { }
        finally
        {
            connections.TryRemove(remote, out _);
            remote.Dispose();
            try { capacity.Release(); } catch (ObjectDisposedException) { }
        }
    }

    private sealed class State
    {
        public int Pid { get; set; }
        public long Start { get; set; }
        public int[] Ports { get; set; } = Array.Empty<int>();
    }
}
