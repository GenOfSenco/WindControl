using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Xml.Linq;

namespace WindControl;

internal static class HostStartupVerification
{
    internal static int Run(string root)
    {
        Directory.CreateDirectory(root);
        using var report = new StreamWriter(Path.Combine(root, "startup-test.txt")) { AutoFlush = true };
        try
        {
            string path = Path.Combine(root, "server");
            string cert;
            using (var owner = new HostIdentity(path))
            {
                string bootIdentity = HostStartup.BootIdentity(path);
                HostStartup.SecureDirectory(Path.GetDirectoryName(bootIdentity));
                owner.PrepareBootIdentity(bootIdentity);
                using var background = new HostIdentity(path, background: true);
                cert = owner.CertificateHash();
                Check(background.CertificateHash() == cert && background.Enrollment == owner.Enrollment,
                    "Background mode changed the existing server identity.");
                HostStartup.ConfirmTls(background);
            }
            Check(File.Exists(Path.Combine(path, "server.identity")), "The original server identity was replaced.");
            report.WriteLine("PASS: preserved the original fingerprint and established TLS with the protected background identity.");

            var xml = XDocument.Parse(HostStartup.TaskXml("S-1-5-21-1-2-3-1000", Path.Combine(path, "bootstrap.exe"), "--host-boot-monitor"));
            XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";
            Check(xml.Descendants(ns + "BootTrigger").Any() && xml.Descendants(ns + "RunLevel").Single().Value == "LeastPrivilege" &&
                xml.Descendants(ns + "LogonType").Single().Value == "S4U" && xml.Descendants(ns + "ExecutionTimeLimit").Single().Value == "PT0S",
                "The task did not use a persistent least-privilege boot trigger.");
            using (var first = HostStartup.LockWorker(path))
                Check(first != null && HostStartup.LockWorker(path) == null, "Another process could acquire the server lock.");
            using (var second = HostStartup.LockWorker(path)) Check(second != null, "The server lock could not be reacquired.");
            report.WriteLine("PASS: boot trigger, same-user context and exclusive server ownership.");

            var args = "--host --host-loopback --root " + Program.Quote(path);
            var executable = typeof(HostStartupVerification).Assembly.Location;
            using var running = Process.Start(new ProcessStartInfo(executable, args + " --host-background")
                { UseShellExecute = false, WindowStyle = ProcessWindowStyle.Hidden, CreateNoWindow = true });
            try
            {
                WaitFor(path, cert);
                using var interactive = Process.Start(new ProcessStartInfo(executable, args + " --host-logon")
                    { UseShellExecute = false, WindowStyle = ProcessWindowStyle.Hidden, CreateNoWindow = true });
                try
                {
                    Check(running.WaitForExit(18_000) && running.ExitCode == 0, "Background process did not yield to the interactive session.");
                    WaitFor(path, cert);
                    Check(!interactive.HasExited, "Interactive server did not remain running after handoff.");
                    report.WriteLine("PASS: background server accepted connections and handed off to the signed-in desktop with the same identity.");
                }
                finally { Stop(interactive); }
            }
            finally { Stop(running); }
            return 0;
        }
        catch (Exception ex) { report.WriteLine(ex); return 1; }
    }

    private static void WaitFor(string root, string certificate)
    {
        string profile = Path.Combine(root, "server-client", "portable.json");
        var clock = Stopwatch.StartNew();
        while (clock.ElapsedMilliseconds < 18_000)
        {
            if (File.Exists(profile))
            {
                try
                {
                    var config = Storage.Load<PortableProfile>(profile);
                    using (var link = new Portable(config))
                    {
                        var status = UpdateApi.Status(link);
                        Check(config.Certificate == certificate && status.Status == "ok" && status.Version == Releases.VersionNumber.ToString(),
                            "Wrong server was reached.");
                        return;
                    }
                }
                catch (Exception ex) when (ex is IOException || ex is System.Net.Sockets.SocketException || ex is AggregateException) { }
            }
            Thread.Sleep(150);
        }
        throw new IOException("The WindControl server did not respond within the test deadline.");
    }

    private static void Stop(Process process)
    {
        if (process == null || process.HasExited) return;
        if (!process.CloseMainWindow() || !process.WaitForExit(3000)) { process.Kill(); process.WaitForExit(3000); }
    }

    private static void Check(bool success, string message)
    {
        if (!success) throw new InvalidOperationException(message);
    }
}
