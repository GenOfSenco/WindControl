using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using System.Windows.Forms;

namespace WindControl;

internal static class Program
{
    private static readonly Lazy<Icon> BrandIcon = new Lazy<Icon>(() =>
        Icon.ExtractAssociatedIcon(Assembly.GetExecutingAssembly().Location) ?? SystemIcons.Application);
    internal static Icon WindowIcon => BrandIcon.Value;
    [DllImport("user32.dll")] private static extern bool SetProcessDPIAware();

    [STAThread]
    private static int Main(string[] args)
    {
        string Get(string flag)
        {
            int index = Array.IndexOf(args, flag);
            return index < 0 || index + 1 == args.Length ? null : args[index + 1];
        }

        string installRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WindControl");
        string packagedProfile = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "portable.json");
        string root = Path.GetFullPath(Get("--root") ?? installRoot);
        try
        {
            if (args.Contains("--claim-admin")) return UpdateApi.Claim(Get("--profile"), Get("--key"), Get("--server-control"), Get("--report"));
            if (args.Contains("--fleet-status")) return UpdateApi.FleetStatus(Get("--profile"), Get("--report"));
            if (args.Contains("--service-register")) return ServiceClient.Register(Get("--profile"), Get("--manifest"), Get("--report"));
            var serviceCommand = args.FirstOrDefault(arg => arg is "--service-peers" or "--service-search" or "--service-list" or "--service-info" or "--service-call");
            if (serviceCommand != null)
                return ServiceClient.Command(serviceCommand.Substring(2), Get("--profile"), Get("--peer"), Get("--service"),
                    Get("--operation"), Get("--input"), Get("--grant-file"), Get("--report"), Get("--query"));
            if (args.Contains("--front")) return HostFront.Run(root, args.Contains("--host-loopback"));
            if (args.Contains("--host-boot-monitor")) return HostStartup.Monitor(root, args.Contains("--host-loopback"));
            if (args.Contains("--configure-boot"))
            {
                if (!File.Exists(Path.Combine(root, "server.identity"))) return 2;
                bool localOnly = args.Contains("--host-loopback");
                using (var bootIdentity = new HostIdentity(root))
                    HostStartup.Install(bootIdentity, Assembly.GetExecutingAssembly().Location, localOnly, true, !localOnly);
                return 0;
            }
            string publicApi = args.Contains("--public-api-funnel") ? "service-api-funnel" :
                args.Contains("--public-api-enable") ? "service-api-enable" : args.Contains("--public-api-status") ? "service-api-list" : null;
            if (publicApi != null)
                return UpdateApi.Command(Get("--profile"), null, null, null, Get("--report"), publicApi, Get("--url"));
            if (args.Contains("--publish-api") || args.Contains("--api-status") || args.Contains("--cloud-layout") || args.Contains("--startup-status"))
                return UpdateApi.Command(Get("--profile"), Get("--publish-api"), Get("--key"), Get("--apply"), Get("--report"),
                    args.Contains("--startup-status") ? "server-startup-status" : args.Contains("--cloud-layout") ? "cloud-layout" : null);
            if (int.TryParse(Get("--wait-pid"), out int oldPid))
            {
                try { using (var old = Process.GetProcessById(oldPid)) if (!old.WaitForExit(20_000)) return 1; }
                catch (ArgumentException) { }
            }
            if (args.Contains("--test-gateway")) return Verification.RunGateway(root);
            if (args.Contains("--test-native-server")) return Verification.RunNativeServer(root);
            if (args.Contains("--test-update-api")) return Verification.RunUpdateApi(root, args.Contains("--recovery-launcher"));
            if (args.Contains("--test-host-startup")) return HostStartupVerification.Run(root);
            if (args.Contains("--test-personal-network")) return PersonalNetworkVerification.Run(root);
            if (args.Contains("--test-public-api")) return PublicServiceApiVerification.Run(root);
            if (args.Contains("--test-desktop-video")) return DesktopVideoVerification.Run(root);
            if (args.Contains("--test-access")) return AccessVerification.Run(root);
            if (args.Contains("--test-portable")) return Verification.RunPortable(root);
            if (args.Contains("--test")) return Verification.Run(root);
            if (args.Contains("--host-firewall")) return HostForm.AllowWindowsFirewall(Get("--host-firewall"));
            string executableName = Path.GetFileName(Assembly.GetExecutingAssembly().Location);
            bool recoveryHost = string.Equals(executableName, "WindControl-Recovery.exe", StringComparison.OrdinalIgnoreCase);
            bool hostRequested = args.Contains("--host") || string.Equals(executableName, "WindControl-Server.exe", StringComparison.OrdinalIgnoreCase);
            if (PersonalNetwork.Enabled && !args.Contains("--worker") &&
                (args.Contains("--networks") || args.Contains("--personal-host") || args.Contains("--personal-join") ||
                 hostRequested && !args.Contains("--host-loopback") ||
                 args.Length == 0 && !recoveryHost && !File.Exists(packagedProfile)))
            {
                SetProcessDPIAware();
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                string choice = args.Contains("--personal-host") || hostRequested ? "host" : args.Contains("--personal-join") ? "join" : "menu";
                return PersonalNetwork.Run(Get("--root") == null ? installRoot : root, choice, Get("--personal-join"),
                    Assembly.GetExecutingAssembly().Location, args.Contains("--host-loopback"));
            }
            if (recoveryHost || hostRequested)
                return RunHost(Get("--root") == null ? installRoot + "Server" : root, args.Contains("--host-loopback"), args.Contains("--worker"),
                    Get("--ready"), Get("--launcher") ?? Assembly.GetExecutingAssembly().Location, args.Contains("--rollback"), recoveryHost,
                    args.Contains("--host-background"), args.Contains("--host-logon"));
            PortableProfile bundled = null;
            bool guestBundle = false;
            if (!args.Contains("--worker") && Get("--demo") == null && !args.Contains("--keygen") && !args.Contains("--publish"))
            {
                using (var embedded = Assembly.GetExecutingAssembly().GetManifestResourceStream("WindControl.GuestProfile.json"))
                    if (embedded != null)
                    {
                        using (var reader = new StreamReader(embedded))
                            bundled = Wire.Parse<PortableProfile>(reader.ReadToEnd());
                        guestBundle = true;
                    }
                if (!guestBundle && File.Exists(packagedProfile))
                    bundled = Storage.Load<PortableProfile>(packagedProfile) ?? throw new InvalidDataException("Профиль portable.json повреждён.");
            }
            if (bundled != null)
            {
                if (!Wire.IsHash(bundled.Certificate) || (!bundled.UsesApproval && !Wire.IsId(bundled.Id)))
                    throw new InvalidDataException("Профиль portable.json повреждён.");
                string existing = Path.Combine(root, "portable.json");
                if (Get("--root") == null && bundled.UsesApproval)
                    root = Path.Combine(installRoot, guestBundle ? "guest-profiles" : "profiles", bundled.Certificate.ToUpperInvariant());
                else if (Get("--root") == null && File.Exists(existing) && Storage.Load<PortableProfile>(existing)?.Id != bundled.Id)
                    root = Path.Combine(installRoot, "profiles", bundled.Id);
            }
            Directory.CreateDirectory(root);
            if (args.Contains("--keygen")) { GenerateKeys(root); return 0; }
            if (args.Contains("--publish"))
            {
                Publish(Get("--publish"), Get("--key"), Get("--releases") ?? root);
                return 0;
            }
            string releaseDirectory = Get("--releases");
            string launcher = Get("--launcher") ?? Assembly.GetExecutingAssembly().Location;
            bool worker = args.Contains("--worker");
            var demo = Get("--demo");
            if (demo != null && (Get("--root") == null || (demo != "a" && demo != "b"))) return 2;

            string identity;
            using (var sha = SHA256.Create()) identity = Wire.Hex(sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(root.ToUpperInvariant())));
            var boot = new Mutex(false, "Local\\WindControl-launch-" + identity);
            var ui = new Mutex(false, "Local\\WindControl-ui-" + identity);
            var show = new EventWaitHandle(false, EventResetMode.AutoReset, "Local\\WindControl-show-" + identity);
            using (boot)
            using (ui)
            using (show)
            {
                if (!worker)
                {
                    if (!Acquire(boot)) { show.Set(); return 0; }
                    try
                    {
                        if (!Acquire(ui)) { show.Set(); return 0; }
                        ui.ReleaseMutex();
                        if (bundled != null)
                        {
                            string profilePath = Path.Combine(root, "portable.json");
                            bool exists = File.Exists(profilePath);
                            if (bundled.UsesApproval) bundled.InitializeAccount(exists ? Storage.Load<PortableProfile>(profilePath) : null);
                            if (!exists || File.ReadAllText(profilePath) != Wire.Json(bundled))
                                Storage.Save(profilePath, bundled, true);
                        }
                        if (args.Contains("--rollback")) Releases.Rollback(root);
                        try { if (demo == null && Releases.LaunchSelected(root, releaseDirectory, launcher: launcher, preferCurrent: guestBundle)) return 0; }
                        catch (Exception ex) when (ex is IOException || ex is ArgumentException || ex is InvalidOperationException ||
                            ex is UnauthorizedAccessException || ex is CryptographicException) { }
                        if (!Acquire(ui)) { show.Set(); return 0; }
                    }
                    finally { boot.ReleaseMutex(); }
                }
                else if (!Acquire(ui)) return 0;

                try
                {
                    SetProcessDPIAware();
                    Application.EnableVisualStyles();
                    Application.SetCompatibleTextRenderingDefault(false);
                    Portable transport = null;
                    if (demo == null)
                    {
                        string profilePath = Path.Combine(root, "portable.json");
                        if (File.Exists(profilePath))
                        {
                            var profile = Storage.Load<PortableProfile>(profilePath);
                            transport = new Portable(profile);
                            if (!string.IsNullOrEmpty(profile.UpdateKey) && !File.Exists(Releases.Configuration(root)))
                                Storage.Save(Releases.Configuration(root), new ReleaseTrust { Peer = Portable.UpdatePeer, PublicKey = profile.UpdateKey });
                        }
                    }
                    Func<NetworkView> discover = demo != null ? (Func<NetworkView>)(() => Peers.Demo(demo)) :
                        transport != null ? transport.View : (Func<NetworkView>)(() => Peers.Discover(root));
                    using (var node = new Node(root, discover, releaseDirectory, portable: transport, dropDirectory:
                        demo == null ? InboxBeside(launcher) : Path.Combine(root, "Входящие WindControl")))
                    {
                        WebViewDependencies.Register();
                        node.Start();
                        RunClient(node, root, Get("--ready"), demo, demo == null ? launcher : null, show);
                    }
                }
                finally { ui.ReleaseMutex(); }
            }
            return 0;
        }
        catch (Exception ex)
        {
            if (args.Contains("--test") || args.Contains("--test-portable") || args.Contains("--test-native-server") || args.Contains("--test-gateway") || args.Contains("--test-update-api") || args.Contains("--publish") || args.Contains("--keygen") || args.Contains("--host-background"))
            {
                try { File.WriteAllText(Path.Combine(root, "error.txt"), ex.ToString()); } catch (IOException) { }
            }
            else MessageBox.Show(ex.GetBaseException().Message, "WindControl", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static void RunClient(Node node, string root, string readiness, string demo, string launcher, EventWaitHandle show)
    {
        using (var window = new OrganismForm(node, root, readiness, demo, launcher, () => show.WaitOne(0))) Application.Run(window);
    }

    private static int RunHost(string root, bool loopback, bool worker, string readiness, string launcher, bool rollback,
        bool recoveryHost, bool background, bool logon)
    {
        if (recoveryHost && !File.Exists(Path.Combine(root, "server.identity")))
        {
            MessageBox.Show("На этом ПК под текущим пользователем не найдены прежние данные WindControl Server. " +
                "Откройте восстановление на серверном ПК под тем же пользователем Windows, который запускал сервер.",
                "WindControl · Восстановление", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return 1;
        }
        Directory.CreateDirectory(root);
        launcher = HostStartup.Launcher(root, launcher);
        bool fronted = recoveryHost || HostFront.Enabled(root);
        string configuration = Releases.Configuration(root);
        if (!File.Exists(configuration))
        {
            string publicKey = ReadPublisherKey();
            if (publicKey != null) Storage.Save(configuration, new ReleaseTrust { Peer = Portable.UpdatePeer, PublicKey = publicKey }, true);
        }
        using (var boot = new Mutex(false, "Local\\WindControl-Windows-Server-Boot"))
        using (var singleHost = new Mutex(false, "Local\\WindControl-Windows-Server"))
        {
            if (!worker)
            {
                if (!Acquire(boot)) return 0;
                try
                {
                    if (!HostAvailable(root, background)) return 0;
                    if (!Acquire(singleHost))
                    {
                        if (!background && !logon) MessageBox.Show("Окно сервера уже запущено.", "WindControl Server", MessageBoxButtons.OK, MessageBoxIcon.Information);
                        return 0;
                    }
                    singleHost.ReleaseMutex();
                    if (fronted) HostFront.Start(root, loopback);
                    if (rollback) Releases.Rollback(root);
                    if (File.Exists(configuration) &&
                        Releases.LaunchSelected(root, null, launcher: launcher, host: true, loopback: loopback, background: background,
                            preferCurrent: recoveryHost && !rollback)) return 0;
                    if (!Acquire(singleHost)) return 0;
                }
                finally { boot.ReleaseMutex(); }
            }
            else if (!Acquire(singleHost)) return 1;

            try
            {
                using var lifetime = HostStartup.LockWorker(root);
                if (lifetime == null) return worker ? 1 : 0;
                HostStartup.RecordWorker(root, background);
                SetProcessDPIAware();
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                using (var form = new HostForm(root, loopback, readiness, launcher, fronted, background)) Application.Run(form);
            }
            finally { singleHost.ReleaseMutex(); }
        }
        return 0;
    }

    private static bool HostAvailable(string root, bool background)
    {
        using (var probe = HostStartup.LockWorker(root))
            if (probe != null) return true;
        if (background || !HostStartup.RequestHandoff(root)) return false;
        var clock = Stopwatch.StartNew();
        while (clock.ElapsedMilliseconds < 60_000)
        {
            Thread.Sleep(250);
            using (var probe = HostStartup.LockWorker(root))
                if (probe != null) return true;
        }
        return false;
    }

    private static string ReadPublisherKey()
    {
        string publicKey = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "release.public.xml");
        if (File.Exists(publicKey)) return File.ReadAllText(publicKey).Trim();
        using (var embedded = Assembly.GetExecutingAssembly().GetManifestResourceStream("WindControl.release.public.xml"))
        {
            if (embedded == null) return null;
            using (var reader = new StreamReader(embedded)) return reader.ReadToEnd().Trim();
        }
    }

    internal static void Restart(string launcher, string root, bool host = false, bool loopback = false, bool background = false)
    {
        string args = "--wait-pid " + Process.GetCurrentProcess().Id + " --root " + Quote(root);
        if (host) args += " --host";
        if (loopback) args += " --host-loopback";
        if (background) args += " --host-background";
        using (Process.Start(new ProcessStartInfo(launcher, args) { UseShellExecute = false,
            WindowStyle = background ? ProcessWindowStyle.Hidden : ProcessWindowStyle.Normal, CreateNoWindow = background })) { }
    }

    internal static string InboxBeside(string executable)
    {
        string install = Path.GetDirectoryName(Path.GetFullPath(executable));
        return Path.Combine(Directory.GetParent(install)?.FullName ?? install, "Входящие WindControl");
    }

    private static bool Acquire(Mutex mutex)
    {
        try { return mutex.WaitOne(0); }
        catch (AbandonedMutexException) { return true; }
    }

    internal static string Quote(string value)
    {
        string prefix = value.TrimEnd('\\');
        return "\"" + prefix + new string('\\', 2 * (value.Length - prefix.Length)) + "\"";
    }

    private static void GenerateKeys(string root)
    {
        string privatePath = Path.Combine(root, "release.private.xml");
        string publicPath = Path.Combine(root, "release.public.xml");
        if (File.Exists(privatePath) || File.Exists(publicPath)) throw new IOException("Файлы ключей уже существуют.");
        using (var rsa = new RSACryptoServiceProvider(3072, new CspParameters(24)) { PersistKeyInCsp = false })
        {
            using (var file = new FileStream(privatePath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(file)) writer.Write(rsa.ToXmlString(true));
            File.WriteAllText(publicPath, rsa.ToXmlString(false));
        }
    }

    private static void Publish(string binary, string key, string directory)
    {
        if (binary == null || key == null) throw new ArgumentException("Укажите --publish <exe> и --key <закрытый XML>.");
        Directory.CreateDirectory(directory);
        var release = Releases.Sign(binary, File.ReadAllText(key));
        var target = Path.Combine(directory, "WindControl-" + release.Version + ".exe");
        if (File.Exists(target)) Releases.VerifyFile(target, release);
        else File.Copy(binary, target, false);
        Storage.Save(Path.Combine(directory, "manifest.json"), release, true);
    }

    internal static void Open(string destination) => Process.Start(new ProcessStartInfo(destination) { UseShellExecute = true });
}
