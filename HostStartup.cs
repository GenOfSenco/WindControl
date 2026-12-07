using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.AccessControl;
using System.Security.Authentication;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Microsoft.Win32;

namespace WindControl;

internal static class HostStartup
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string LauncherFile = "WindControl-Bootstrap.exe";
    private static string DirectoryFor(string root) => Path.Combine(root, "boot");
    private static string SetupPath(string root) => Path.Combine(DirectoryFor(root), "setup.json");
    private static string ProbePath(string root) => Path.Combine(DirectoryFor(root), "probe.json");
    private static string HandoffPath(string root) => Path.Combine(DirectoryFor(root), "interactive.json");
    private static string WorkerPath(string root) => Path.Combine(DirectoryFor(root), "worker.json");
    private static string TaskName(string root) => "WindControl Server " + Wire.HashText(Path.GetFullPath(root).ToUpperInvariant()).Substring(0, 12);
    internal static string BootIdentity(string root) => Path.Combine(DirectoryFor(root), "identity.local");
    private static string Bootstrap(string root) => Path.Combine(DirectoryFor(root), LauncherFile);
    internal static string Launcher(string root, string fallback) => File.Exists(Bootstrap(root)) ? Bootstrap(root) : fallback;
    internal static bool IsDefaultRoot(string root) => string.Equals(Path.GetFullPath(root).TrimEnd('\\'),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WindControlServer"), StringComparison.OrdinalIgnoreCase);

    internal sealed class Setup
    {
        public bool AtLogon { get; set; }
        public bool AtBoot { get; set; }
        public bool? TunnelAtBoot { get; set; }
        public string Note { get; set; }
    }

    private sealed class ProcessStamp
    {
        public int Pid { get; set; }
        public long Start { get; set; }
        public bool Background { get; set; }
    }

    internal static FileStream LockWorker(string root, string lockFile = "host-runtime.lock")
    {
        try { return new FileStream(Path.Combine(root, lockFile), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException ex) when ((ex.HResult & 0xFFFF) == 32 || (ex.HResult & 0xFFFF) == 33) { return null; }
    }

    internal static void RecordWorker(string root, bool background)
    {
        if (!Directory.Exists(DirectoryFor(root))) return;
        using (var process = Process.GetCurrentProcess()) Storage.Save(WorkerPath(root), Stamp(process, background), true);
    }

    private static ProcessStamp Stamp(Process process, bool background = false) => new ProcessStamp
        { Pid = process.Id, Start = process.StartTime.ToUniversalTime().Ticks, Background = background };

    private static ProcessStamp LiveStamp(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var value = Storage.Load<ProcessStamp>(path);
            using (var process = Process.GetProcessById(value.Pid))
                return !process.HasExited && process.StartTime.ToUniversalTime().Ticks == value.Start ? value : null;
        }
        catch (Exception ex) when (ex is IOException || ex is ArgumentException || ex is InvalidOperationException || ex is Win32Exception ||
            ex is UnauthorizedAccessException) { return null; }
    }

    internal static bool RequestHandoff(string root)
    {
        var worker = LiveStamp(WorkerPath(root));
        if (worker?.Background != true) return false;
        using (var process = Process.GetCurrentProcess()) Storage.Save(HandoffPath(root), Stamp(process), true);
        return true;
    }

    internal static bool InteractiveRequested(string root) => LiveStamp(HandoffPath(root)) != null;

    internal static Setup Status(string root)
    {
        var setup = File.Exists(SetupPath(root)) ? Storage.Load<Setup>(SetupPath(root)) : new Setup();
        using (var key = Registry.CurrentUser.OpenSubKey(RunKey))
            setup.AtLogon = key?.GetValue(TaskName(root)) is string && File.Exists(Bootstrap(root));
        return setup;
    }

    internal static bool BootVerified(string root) => File.Exists(ProbePath(root)) && Storage.Load<bool>(ProbePath(root));

    internal static void ConfirmTls(HostIdentity identity)
    {
        var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        try
        {
            var accepted = Task.Run(() =>
            {
                using (var socket = server.AcceptTcpClient())
                {
                    socket.ReceiveTimeout = socket.SendTimeout = 4000;
                    using (var tls = new SslStream(socket.GetStream()))
                    {
                        tls.AuthenticateAsServer(identity.Certificate, false, SslProtocols.Tls12, false);
                        tls.WriteByte(47);
                    }
                }
            });
            using (var client = new TcpClient())
            {
                client.ReceiveTimeout = client.SendTimeout = 4000;
                client.Connect((IPEndPoint)server.LocalEndpoint);
                using (var tls = new SslStream(client.GetStream(), false, (_, certificate, __, ___) =>
                    certificate?.GetCertHashString() == identity.Certificate.GetCertHashString()))
                {
                    tls.AuthenticateAsClient("WindControl Server", null, SslProtocols.Tls12, false);
                    if (tls.ReadByte() != 47) throw new IOException("TLS-проверка автозапуска не подтвердила ответ.");
                }
            }
            accepted.GetAwaiter().GetResult();
        }
        finally { server.Stop(); }
    }

    internal static void Install(HostIdentity identity, string executable, bool loopback, bool requestBoot, bool tunnel)
    {
        string root = identity.Root;
        var setup = new Setup();
        try
        {
            string directory = DirectoryFor(root);
            SecureDirectory(directory);
            string bootstrap = Bootstrap(root);
            if (!File.Exists(bootstrap))
            {
                string staging = bootstrap + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try { File.Copy(executable, staging); File.Move(staging, bootstrap); }
                finally { Storage.TryDelete(staging); }
            }
            using (var key = Registry.CurrentUser.CreateSubKey(RunKey))
                key.SetValue(TaskName(root), Program.Quote(bootstrap) + Arguments(root, "--host --host-logon", loopback), RegistryValueKind.String);
            setup.AtLogon = true;
            if (File.Exists(SetupPath(root))) setup.AtBoot = Storage.Load<Setup>(SetupPath(root)).AtBoot;
            setup.TunnelAtBoot = Tailscale(tunnel);
            if (!requestBoot) return;
            using (var user = WindowsIdentity.GetCurrent())
            {
                if (!new WindowsPrincipal(user).IsInRole(WindowsBuiltInRole.Administrator))
                {
                    if (!setup.AtBoot) setup.Note = "Для запуска до входа нажмите «Автозапуск» и подтвердите запрос Windows.";
                    return;
                }
                identity.PrepareBootIdentity(BootIdentity(root));
                dynamic scheduler = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service", true));
                scheduler.Connect();
                dynamic folder = scheduler.GetFolder("\\");
                string arguments = Arguments(root, "--host-boot-monitor", loopback).TrimStart();
                bool alreadyRegistered = setup.AtBoot && Registered(folder, TaskName(root), bootstrap, arguments, user.User.Value);
                if (alreadyRegistered && BootVerified(root)) return;
                if (!alreadyRegistered)
                {
                    Storage.TryDelete(ProbePath(root));
                    folder.RegisterTask(TaskName(root), TaskXml(user.User.Value, bootstrap, arguments), 6, user.User.Value, null, 2, null);
                }
                setup.AtBoot = true;
                dynamic registered = folder.GetTask(TaskName(root));
                registered.Run(null);
            }
        }
        catch (Exception ex)
        {
            setup.Note = ex.GetBaseException().Message;
        }
        finally
        {
            if (Directory.Exists(DirectoryFor(root))) Storage.Save(SetupPath(root), setup, true);
        }
    }

    private static bool Registered(dynamic folder, string name, string command, string arguments, string user)
    {
        try
        {
            dynamic task = folder.GetTask(name);
            XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";
            var doc = XDocument.Parse((string)task.Xml);
            return (bool)task.Enabled && doc.Descendants(ns + "BootTrigger").Any() &&
                (string)doc.Descendants(ns + "Command").FirstOrDefault() == command &&
                (string)doc.Descendants(ns + "Arguments").FirstOrDefault() == arguments &&
                (string)doc.Descendants(ns + "UserId").FirstOrDefault() == user &&
                (string)doc.Descendants(ns + "LogonType").FirstOrDefault() == "S4U";
        }
        catch (System.Runtime.InteropServices.COMException ex) when ((uint)ex.HResult == 0x80070002) { return false; }
    }

    internal static void SecureDirectory(string path)
    {
        using (var user = WindowsIdentity.GetCurrent())
        {
            var acl = new DirectorySecurity();
            acl.SetAccessRuleProtection(true, false);
            acl.AddAccessRule(new FileSystemAccessRule(user.User, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            var dir = Directory.CreateDirectory(path, acl);
            if ((dir.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("Папка автозапуска WindControl не должна быть ссылкой.");
            dir.SetAccessControl(acl);
        }
    }

    private static string Arguments(string root, string flags, bool loopback) =>
        " " + flags + " --root " + Program.Quote(root) + (loopback ? " --host-loopback" : "");

    internal static string TaskXml(string user, string executable, string arguments)
    {
        XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";
        XElement Item(string name, params object[] content) => new XElement(ns + name, content);
        return Item("Task", new XAttribute("version", "1.3"),
            Item("RegistrationInfo", Item("Description", "WindControl Server startup before Windows sign-in")),
            Item("Triggers", Item("BootTrigger", Item("Enabled", "true"))),
            Item("Principals", Item("Principal", new XAttribute("id", "Owner"), Item("UserId", user),
                Item("LogonType", "S4U"), Item("RunLevel", "LeastPrivilege"))),
            Item("Settings", Item("MultipleInstancesPolicy", "IgnoreNew"), Item("DisallowStartIfOnBatteries", "false"),
                Item("StopIfGoingOnBatteries", "false"), Item("StartWhenAvailable", "true"), Item("RunOnlyIfNetworkAvailable", "false"),
                Item("ExecutionTimeLimit", "PT0S"), Item("RestartOnFailure", Item("Interval", "PT1M"), Item("Count", "10"))),
            Item("Actions", new XAttribute("Context", "Owner"), Item("Exec", Item("Command", executable),
                Item("Arguments", arguments), Item("WorkingDirectory", Path.GetDirectoryName(executable))))).ToString();
    }

    internal static int Monitor(string root, bool loopback)
    {
        try
        {
            if (Environment.UserInteractive || !File.Exists(BootIdentity(root))) return 1;
            Storage.TryDelete(ProbePath(root));
            using (var identity = new HostIdentity(root, background: true)) ConfirmTls(identity);
            Storage.Save(ProbePath(root), true, true);
            Storage.TryDelete(Path.Combine(DirectoryFor(root), "last-boot-error.txt"));
            var bootstrap = Bootstrap(root);
            var wait = TimeSpan.FromSeconds(2);
            while (true)
            {
                bool occupied;
                using (var worker = LockWorker(root)) occupied = worker == null;
                if (occupied || InteractiveRequested(root)) { Thread.Sleep(1500); continue; }
                using (var process = Process.Start(new ProcessStartInfo(bootstrap, Arguments(root, "--host --host-background", loopback))
                    { UseShellExecute = false, WindowStyle = ProcessWindowStyle.Hidden, CreateNoWindow = true }))
                    if (process != null && !process.WaitForExit(3000)) process.WaitForExit();
                Thread.Sleep(wait);
            }
        }
        catch (Exception ex)
        {
            try { File.WriteAllText(Path.Combine(DirectoryFor(root), "last-boot-error.txt"), ex.GetBaseException().Message); }
            catch (Exception error) when (error is IOException || error is UnauthorizedAccessException) { }
            return 1;
        }
    }

    private static bool? Tailscale(bool enable)
    {
        string executable = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Tailscale", "tailscale.exe");
        if (!File.Exists(executable)) return null;
        try
        {
            string prefs = RunTailscale(executable, "debug prefs");
            if (prefs == null) return null;
            var state = Wire.Parse<TailscalePrefs>(prefs);
            if (state.ForceDaemon || !enable || !state.WantRunning) return state.ForceDaemon;
            RunTailscale(executable, "set --unattended=true");
            prefs = RunTailscale(executable, "debug prefs");
            return prefs != null && Wire.Parse<TailscalePrefs>(prefs).ForceDaemon;
        }
        catch (Exception ex) when (ex is Win32Exception || ex is InvalidOperationException || ex is IOException || ex is ArgumentException)
        { return null; }
    }

    private static string RunTailscale(string executable, string args)
    {
        using (var process = Process.Start(new ProcessStartInfo(executable, args)
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true }))
        {
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(5000)) { process.Kill(); return null; }
            error.GetAwaiter().GetResult();
            return process.ExitCode == 0 ? output.GetAwaiter().GetResult() : null;
        }
    }

    private sealed class TailscalePrefs
    {
        public bool ForceDaemon { get; set; }
        public bool WantRunning { get; set; }
    }
}
