using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading;

namespace WindControl;

internal static class Verification
{
    public static int RunUpdateApi(string root, bool recoveryLauncher = false)
    {
        string hostRoot = Path.Combine(root, "host");
        string clientRoot = Path.Combine(root, "client");
        string launcher = Path.Combine(root, "lab-launcher.exe");
        string hostLauncher = recoveryLauncher ? Path.Combine(root, "WindControl-Recovery.exe") : launcher;
        string candidate = Path.Combine(root, "candidate.exe");
        string damaged = Path.Combine(root, "damaged.exe");
        Directory.CreateDirectory(clientRoot);
        File.Copy(typeof(Verification).Assembly.Location, launcher);
        if (recoveryLauncher) File.Copy(launcher, hostLauncher);
        using (var log = new StreamWriter(Path.Combine(root, "update-api-test.txt")) { AutoFlush = true })
        using (var key = new RSACryptoServiceProvider(3072, new CspParameters(24)) { PersistKeyInCsp = false })
        using (var unknown = new RSACryptoServiceProvider(3072, new CspParameters(24)) { PersistKeyInCsp = false })
        {
            try
            {
                string publicKey = key.ToXmlString(false);
                PortableProfile profile;
                using (var identity = new HostIdentity(hostRoot))
                {
                    profile = identity.LocalClient(8443);
                    profile.InitializeAccount(null, "API integration client");
                    profile.UpdateKey = publicKey;
                    identity.Remember(new ApprovedDevice { Id = profile.Id, Name = profile.Name, TokenHash = Wire.HashText(profile.Token) });
                    Storage.Save(Releases.Configuration(hostRoot), new ReleaseTrust { Peer = Portable.UpdatePeer, PublicKey = publicKey });
                }
                using (Process.Start(new ProcessStartInfo(hostLauncher, "--host --host-loopback --root " + Program.Quote(hostRoot)) { UseShellExecute = false })) { }
                string zip = Path.Combine(hostRoot, "Клиенты", "WindControl-client.zip");
                WaitUntil(() => File.Exists(zip), "Host window did not prepare a client bundle.");
                using (var archive = ZipFile.OpenRead(zip))
                using (var reader = new StreamReader(archive.GetEntry("portable.json").Open()))
                {
                    var bundled = Wire.Parse<PortableProfile>(reader.ReadToEnd());
                    profile.Port = bundled.Port;
                    profile.AlternatePorts = bundled.AlternatePorts;
                }
                Storage.Save(Path.Combine(clientRoot, "portable.json"), profile);
                using (Process.Start(new ProcessStartInfo(launcher, "--root " + Program.Quote(clientRoot)) { UseShellExecute = false })) { }

                var valid = Releases.Sign(candidate, key.ToXmlString(true), "both");
                int portOwner = recoveryLauncher ? HostFront.PortOwner(hostRoot) : 0;
                if (recoveryLauncher) Require(portOwner > 0, "Recovery did not start a dedicated port process.");
                using (var publisher = new Portable(profile))
                {
                    Require(UpdateApi.Status(publisher).Version == Releases.VersionNumber.ToString(), "Host reported the wrong initial version.");
                    Require(UpdateApi.Publish(publisher, candidate, valid).Status == "admin-required", "Ordinary client could publish.");
                    Require(publisher.ClaimOwner(key.ToXmlString(true)).Status == "ok", "Owner proof was rejected.");
                    var alien = Releases.Sign(candidate, unknown.ToXmlString(true), "both");
                    Require(UpdateApi.Publish(publisher, candidate, alien).Status == "bad-signature", "Host accepted an untrusted signing key.");
                    var modified = Releases.Sign(candidate, key.ToXmlString(true));
                    modified.Apply = "both";
                    Require(UpdateApi.Publish(publisher, candidate, modified).Status == "bad-signature", "Host accepted unsigned restart instructions.");
                    byte[] changed = File.ReadAllBytes(candidate);
                    changed[changed.Length - 8] ^= 0x7f;
                    File.WriteAllBytes(damaged, changed);
                    Require(UpdateApi.Publish(publisher, damaged, valid).Status == "invalid-package", "Host accepted a corrupt signed upload.");
                    Require(UpdateApi.Publish(publisher, candidate, valid).Status == "published", "A signed upload failed.");
                    log.WriteLine("PASS: approved publisher, invalid signer rejected, unsigned restart policy rejected, corrupt package rejected, signed release published");

                    WaitUntil(() => Releases.State(hostRoot).Active?.Version == valid.Version && Releases.State(clientRoot).Active?.Version == valid.Version,
                        "One of the applications did not automatically restart and commit the new signed version.", 55);
                    Reply status = UpdateApi.Status(publisher);
                    Require(status.Version == valid.Version && status.PublishedVersion == valid.Version, "Running host version was not confirmed after restart.");
                    if (recoveryLauncher) Require(HostFront.PortOwner(hostRoot) == portOwner, "The public port process changed during the successful update.");
                    Require(UpdateApi.Publish(publisher, candidate, valid).Status == "published", "Repeating published release was not idempotent.");
                    log.WriteLine("PASS: both native processes automatically restarted, completed readiness checks and activated " + valid.Version + "; repeat publication was idempotent");
                    string failing = Path.Combine(root, "broken.exe");
                    if (File.Exists(failing))
                    {
                        var failed = Releases.Sign(failing, key.ToXmlString(true), "both");
                        Require(UpdateApi.Publish(publisher, failing, failed).Status == "published", "Broken startup test was not published.");
                        WaitUntil(() => Releases.State(hostRoot).Rejected == failed.Version &&
                            Releases.State(clientRoot).Rejected == failed.Version &&
                            Releases.State(hostRoot).Active?.Version == valid.Version && Releases.State(clientRoot).Active?.Version == valid.Version,
                            "Failed release did not roll both endpoints back.", 65);
                        Require(UpdateApi.Status(publisher).Version == valid.Version, "Previous server did not come back after the broken update.");
                        if (recoveryLauncher) Require(HostFront.PortOwner(hostRoot) == portOwner, "The public port process changed during rollback.");
                        log.WriteLine("PASS: signed update that could not start was rejected; previous server and client recovered.");
                    }
                }
                if (recoveryLauncher) log.WriteLine("PASS: the same public port process survived update and rollback.");
                log.WriteLine("ALL UPDATE API CHECKS PASSED");
                return 0;
            }
            catch (Exception ex) { log.WriteLine(ex); return 1; }
            finally { StopUpdateLab(launcher, hostLauncher, hostRoot, clientRoot); }
        }
    }

    private static void StopUpdateLab(string launcher, string hostLauncher, string hostRoot, string clientRoot)
    {
        foreach (var process in Process.GetProcesses())
        using (process)
        {
            if (process.Id == Process.GetCurrentProcess().Id || !(process.ProcessName.Equals("lab-launcher", StringComparison.OrdinalIgnoreCase) ||
                process.ProcessName.StartsWith("WindControl-", StringComparison.OrdinalIgnoreCase))) continue;
            try
            {
                string path = process.MainModule.FileName;
                if (!path.Equals(launcher, StringComparison.OrdinalIgnoreCase) &&
                    !path.Equals(hostLauncher, StringComparison.OrdinalIgnoreCase) &&
                    !path.StartsWith(Path.Combine(hostRoot, "updates") + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) &&
                    !path.StartsWith(Path.Combine(clientRoot, "updates") + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) continue;
                if (!process.CloseMainWindow() || !process.WaitForExit(3000)) { process.Kill(); process.WaitForExit(3000); }
            }
            catch (Exception ex) when (ex is InvalidOperationException || ex is System.ComponentModel.Win32Exception) { }
        }
    }

    public static int RunGateway(string root)
    {
        using (var log = new StreamWriter(Path.Combine(root, "gateway-test.txt")) { AutoFlush = true })
        {
            try
            {
                var config = Storage.Load<GatewayConfig>(Path.Combine(root, "gateway-credentials.json"));
                using (var identity = new HostIdentity(Path.Combine(root, "host")))
                using (var relay = new HostRelay(identity, IPAddress.Loopback, 0))
                {
                    var hostProfile = identity.LocalClient(relay.Port);
                    relay.ApproveLocal(hostProfile);
                    using (var hostLink = new Portable(hostProfile))
                    using (var hostNode = new Node(identity.LocalClientDirectory, hostLink.View, portable: hostLink))
                    {
                        hostNode.Start();
                        var bridge = new GatewayBridge(config, relay.Port);
                        try
                        {
                            var remoteProfile = new PortableProfile
                            {
                                Port = relay.Port, Certificate = hostProfile.Certificate, Enrollment = hostProfile.Enrollment,
                                GatewayUrl = config.Url, GatewaySecret = config.ClientSecret, Contacts = Array.Empty<PortableContact>()
                            };
                            remoteProfile.InitializeAccount(null, "Удалённое устройство");
                            using (var remote = new Portable(remoteProfile))
                            using (var receiver = new Node(Path.Combine(root, "client"), remote.View, portable: remote))
                            {
                                receiver.Start();
                                try
                                {
                                    WaitUntil(() => relay.Contacts().Any(row => row.Id == remoteProfile.Id && row.Pending), "Gateway client did not reach enrollment.");
                                }
                                catch (TimeoutException)
                                {
                                    log.WriteLine(bridge.Status);
                                    log.WriteLine(remote.View().Status);
                                    throw;
                                }
                                relay.Approve(remoteProfile.Id);
                                remote.Refresh();
                                hostLink.Refresh();
                                WaitUntil(() => remote.View().Peers.Any(peer => peer.Id == hostProfile.Id && peer.Online) &&
                                    hostLink.View().Peers.Any(peer => peer.Id == remoteProfile.Id && peer.Online), "Gateway and built-in client did not discover each other.");
                                var hostPeer = remote.View().Peers.Single(peer => peer.Id == hostProfile.Id);
                                var remotePeer = hostLink.View().Peers.Single(peer => peer.Id == remoteProfile.Id);
                                receiver.QueueText(hostPeer, "Через HTTPS API");
                                hostNode.QueueText(remotePeer, "Ответ клиента сервера");
                                WaitUntil(() => hostNode.History("sent").Length == 1 && receiver.History("sent").Length == 1, "Two-way gateway delivery failed.");
                                string payload = Path.Combine(root, "gateway-payload.bin");
                                var bytes = new byte[2 * 1024 * 1024];
                                new Random(45583).NextBytes(bytes);
                                File.WriteAllBytes(payload, bytes);
                                receiver.QueueFile(hostPeer, payload);
                                WaitUntil(() => receiver.History("sent").Length == 2, "File did not pass through the gateway.");
                                Require(hostNode.History("received").Any(item => item.Offer.Kind == "file"), "Gateway file was not durably received.");
                                log.WriteLine("PASS: public-API transport to an outbound-only host, private TLS enrollment, built-in participant, two-way text and SHA-256 verified file");
                                bridge.Dispose();
                                receiver.QueueText(hostPeer, "После восстановления шлюза");
                                Thread.Sleep(700);
                                Require(receiver.History("pending").Length == 1, "Message disappeared while bridge was disconnected.");
                                bridge = new GatewayBridge(config, relay.Port);
                                remote.Refresh();
                                receiver.RequestRefresh();
                                WaitUntil(() => receiver.History("sent").Length == 3, "Queued message did not resume after bridge restart.");
                                log.WriteLine("PASS: public bridge reconnect and delivery of a queued message");
                            }
                        }
                        finally { bridge.Dispose(); }
                    }
                }
                log.WriteLine("ALL GATEWAY CHECKS PASSED");
                return 0;
            }
            catch (Exception ex) { log.WriteLine(ex); return 1; }
        }
    }

    public static int RunNativeServer(string root)
    {
        Directory.CreateDirectory(root);
        string host = Path.Combine(root, "host");
        using (var log = new StreamWriter(Path.Combine(root, "native-server-test.txt")) { AutoFlush = true })
        using (var key = new RSACryptoServiceProvider(3072, new CspParameters(24)) { PersistKeyInCsp = false })
        {
            try
            {
                string fingerprint;
                string invite;
                using (var identity = new HostIdentity(host))
                {
                    fingerprint = identity.Certificate.Thumbprint;
                    invite = identity.Enrollment;
                }
                string idA;
                using (var identity = new HostIdentity(host))
                using (var relay = new HostRelay(identity, IPAddress.Loopback, 0))
                {
                    Require(fingerprint == identity.Certificate.Thumbprint && invite == identity.Enrollment && relay.Contacts().Length == 0,
                        "Fresh host changed certificate/invitation or had preconfigured devices.");
                    string candidate = Path.Combine(root, "candidate.exe");
                    string publicKey = File.Exists(candidate) ? key.ToXmlString(false) : null;
                    identity.BuildClient("127.0.0.2", new[] { "127.0.0.1" }, relay.Port, typeof(Verification).Assembly.Location, publicKey);
                    Require(Directory.GetFiles(identity.Clients, "*.zip").Single() == identity.ClientArchive, "Expected one common client ZIP.");
                    string left = Path.Combine(root, "left");
                    string right = Path.Combine(root, "right");
                    ZipFile.ExtractToDirectory(identity.ClientArchive, left);
                    ZipFile.ExtractToDirectory(identity.ClientArchive, right);
                    var profileA = Storage.Load<PortableProfile>(Path.Combine(left, "portable.json"));
                    var profileB = Storage.Load<PortableProfile>(Path.Combine(right, "portable.json"));
                    Require(profileA.Id == null && profileA.Token == null && profileA.Enrollment == profileB.Enrollment, "Shared ZIP contained a device credential.");
                    profileA.InitializeAccount(null, "Север");
                    profileB.InitializeAccount(null, "Юг");
                    Require(profileA.Id != profileB.Id && profileA.Token != profileB.Token, "Clients did not create independent credentials.");
                    idA = profileA.Id;
                    using (var linkA = new Portable(profileA))
                    using (var linkB = new Portable(profileB))
                    using (var a = new Node(left, linkA.View, portable: linkA))
                    using (var b = new Node(right, linkB.View, portable: linkB))
                    {
                        a.Start();
                        b.Start();
                        WaitUntil(() => relay.Contacts().Count(row => row.Pending) == 2, "Two enrollment requests did not appear.");
                        try
                        {
                            linkA.Connect(linkB.View().Self, 4000, _ => { });
                            throw new InvalidOperationException("Unapproved device connected to another peer.");
                        }
                        catch (IOException) { }
                        relay.Approve(profileA.Id);
                        a.RequestRefresh();
                        WaitUntil(() => relay.Contacts().Any(row => row.Id == profileA.Id && row.Online), "First device did not connect after approval.");
                        Require(linkA.View().Peers.All(peer => peer.Id != profileB.Id), "Unapproved device leaked into the directory.");
                        relay.Approve(profileB.Id);
                        a.RequestRefresh();
                        b.RequestRefresh();
                        WaitUntil(() => linkA.View().Peers.Any(peer => peer.Id == profileB.Id && peer.Online) &&
                            linkB.View().Peers.Any(peer => peer.Id == profileA.Id && peer.Online), "Both approved devices were not discovered.");
                        var peerB = linkA.View().Peers.Single(peer => peer.Id == profileB.Id);
                        for (int i = 0; i < 32; i++)
                        {
                            linkA.Connect(peerB, 2500, network =>
                            {
                                Wire.Write(network, new Request { Action = "ping", Target = peerB.Id });
                                Require(Wire.Read<Reply>(network).Peer == peerB.Id, "Rapid successive connections lost the receive listener.");
                            });
                        }
                        log.WriteLine("PASS: 32 consecutive connections survive the gap while the receiver re-registers its listener");
                        a.QueueText(peerB, "Один ZIP для всех");
                        WaitUntil(() => a.History("sent").Length == 1, "Text was not delivered through approved peers.");
                        string file = Path.Combine(root, "transfer.bin");
                        byte[] bytes = new byte[8 * 1024 * 1024];
                        new Random(40587).NextBytes(bytes);
                        File.WriteAllBytes(file, bytes);
                        a.QueueFile(peerB, file);
                        WaitUntil(() => a.History("sent").Length == 2, "File was not delivered by the native relay.");
                        Require(b.History("received").Any(item => item.Offer.Text == "Один ZIP для всех") && b.History("received").Any(item => item.Offer.Kind == "file"),
                            "Recipient data was missing.");
                        log.WriteLine("PASS: same ZIP, unique IDs, approval before access, address fallback, directory, text and verified file transfer");

                        var photos = Enumerable.Range(1, 12).Select(i => Path.Combine(root, $"photo-{i:00}.jpg")).ToArray();
                        foreach (var photo in photos) File.WriteAllBytes(photo, bytes.Take(128 * 1024).ToArray());
                        using (var overlap = new CountdownEvent(3))
                        {
                            int starts = 0;
                            a.Signal = signal =>
                            {
                                if (signal.kind == "transfer-out" && signal.data == "photos" && Interlocked.Increment(ref starts) <= 3)
                                {
                                    overlap.Signal();
                                    overlap.Wait(TimeSpan.FromSeconds(8));
                                }
                            };
                            var timer = Stopwatch.StartNew();
                            try
                            {
                                a.QueueFiles(peerB, photos);
                                WaitUntil(() => a.History("sent").Count(item => item.Offer.BatchCount == photos.Length) == photos.Length,
                                    "The relay did not confirm all 12 photos.");
                            }
                            finally { a.Signal = null; }
                            Require(overlap.IsSet, "Photo batch did not open three concurrent send lanes through the relay.");
                            var received = b.History("received").Where(item => item.Offer.BatchCount == photos.Length).ToArray();
                            Require(received.Select(item => item.Offer.Batch).Distinct().Count() == 1 &&
                                received.Select(item => item.Offer.BatchIndex).OrderBy(i => i).SequenceEqual(Enumerable.Range(0, photos.Length)),
                                "Recipient did not retain the complete ordered photo batch.");
                            log.WriteLine(FormattableString.Invariant($"PASS: 12 photos acknowledged through three concurrent relay lanes in {timer.Elapsed.TotalSeconds:0.00}s"));
                        }

                        for (int i = 3; i <= 7; i++)
                        {
                            var additional = Storage.Load<PortableProfile>(Path.Combine(left, "portable.json"));
                            additional.InitializeAccount(null, "Проверка " + i);
                            using (var device = new Portable(additional))
                            {
                                device.Start((_, __, ___) => { });
                                WaitUntil(() => relay.Contacts().Any(row => row.Id == additional.Id && row.Pending), "New device was prevented from joining.");
                                relay.Approve(additional.Id);
                            }
                        }
                        Require(relay.Contacts().Count(row => !row.Pending) == 7, "Server was restricted to the original five devices.");
                        foreach (var approved in relay.Contacts().Where(row => row.Id != profileA.Id && row.Id != profileB.Id)) relay.Revoke(approved.Id);
                        log.WriteLine("PASS: same client ZIP expanded approval from two to seven devices");

                        if (publicKey != null)
                        {
                            var release = Releases.Sign(candidate, key.ToXmlString(true));
                            File.Copy(candidate, Path.Combine(identity.ReleasesDirectory, "WindControl-" + release.Version + ".exe"));
                            Storage.Save(Path.Combine(identity.ReleasesDirectory, "manifest.json"), release);
                            string updates = Path.Combine(root, "update-check");
                            Directory.CreateDirectory(updates);
                            Storage.Save(Releases.Configuration(updates), new ReleaseTrust { Peer = Portable.UpdatePeer, PublicKey = publicKey });
                            Require(Releases.Stage(updates, a, linkA.View()), "Signed update from native relay did not stage.");
                            log.WriteLine("PASS: signed update served by the native relay");
                        }

                        relay.Revoke(profileB.Id);
                        a.RequestRefresh();
                        WaitUntil(() => linkA.View().Peers.All(peer => peer.Id != profileB.Id), "Revoked device still appeared in the directory.");
                    }
                }
                using (var identity = new HostIdentity(host))
                    Require(identity.ReadApproved().Single().Id == idA, "Approval or revocation did not survive host restart.");
                log.WriteLine("PASS: revocation, persistent approvals, pinned certificate and invitation");
                log.WriteLine("ALL NATIVE SERVER CHECKS PASSED");
                return 0;
            }
            catch (Exception ex) { log.WriteLine(ex); return 1; }
        }
    }

    public static int RunPortable(string root)
    {
        using (var log = new StreamWriter(Path.Combine(root, "portable-test.txt")) { AutoFlush = true })
        {
            try
            {
                var left = Storage.Load<PortableProfile>(Path.Combine(root, "left", "portable.json"));
                var right = Storage.Load<PortableProfile>(Path.Combine(root, "right", "portable.json"));
                using (var linkA = new Portable(left))
                using (var linkB = new Portable(right))
                using (var a = new Node(Path.Combine(root, "left"), linkA.View, portable: linkA))
                using (var b = new Node(Path.Combine(root, "right"), linkB.View, portable: linkB))
                {
                    a.Start();
                    var target = linkA.View().Peers.Single(peer => peer.Id != Portable.UpdatePeer);
                    a.QueueText(target, "Очередь через внешний узел");
                    Thread.Sleep(500);
                    Require(a.History("pending").Length == 1, "Portable sender discarded a message while its peer was offline.");
                    b.Start();
                    try { WaitUntil(() => a.History("sent").Length == 1, "Portable queue did not replay through TLS relay."); }
                    catch (TimeoutException)
                    {
                        log.WriteLine("A " + linkA.View().Status + " / B " + linkB.View().Status);
                        foreach (var pending in a.History("pending")) log.WriteLine(a.Issue(pending) ?? "No send attempt");
                        throw;
                    }
                    Require(b.History("received").Single().Offer.Text == "Очередь через внешний узел", "Portable message was corrupted.");
                    var transfer = Path.Combine(root, "relay-payload.bin");
                    var bytes = new byte[1024 * 1024];
                    new Random(688).NextBytes(bytes);
                    using (var output = File.Create(transfer))
                        for (int i = 0; i < 32; i++) output.Write(bytes, 0, bytes.Length);
                    var timer = Stopwatch.StartNew();
                    a.QueueFile(target, transfer);
                    WaitUntil(() => a.History("sent").Length == 2, "Portable file was not delivered.");
                    log.WriteLine(FormattableString.Invariant($"PASS: portable TLS relay, offline delivery, verified 32 MiB copied and delivered in {timer.Elapsed.TotalSeconds:0.00} s"));
                    log.WriteLine("PASS: portable two-way measurement: " + a.Measure(target));

                    string pin = left.Certificate;
                    left.Certificate = new string('B', 64);
                    using (var wrongPin = new Portable(left))
                    {
                        try { wrongPin.Connect(target, 3000, _ => { }); throw new InvalidOperationException("Wrong relay pin accepted."); }
                        catch (System.Security.Authentication.AuthenticationException) { }
                    }
                    left.Certificate = pin;
                    left.Token = new string('A', 64);
                    using (var wrongToken = new Portable(left))
                    {
                        try { wrongToken.Connect(target, 3000, _ => { }); throw new InvalidOperationException("Wrong portable token accepted."); }
                        catch (IOException) { }
                    }
                    log.WriteLine("PASS: incorrect server certificate pin and device token rejected");
                    left.Token = Storage.Load<PortableProfile>(Path.Combine(root, "left", "portable.json")).Token;
                    if (!string.IsNullOrEmpty(left.UpdateKey))
                    {
                        string updates = Path.Combine(root, "release-test");
                        Directory.CreateDirectory(updates);
                        Storage.Save(Releases.Configuration(updates), new ReleaseTrust { Peer = Portable.UpdatePeer, PublicKey = left.UpdateKey });
                        Require(Releases.Stage(updates, a, linkA.View()), "Signed update did not download from the central node.");
                        log.WriteLine("PASS: update downloaded through central node and verified against the pinned signing key");
                    }
                }
                log.WriteLine("ALL PORTABLE CHECKS PASSED");
                return 0;
            }
            catch (Exception ex) { log.WriteLine(ex); return 1; }
        }
    }

    public static int Run(string root)
    {
        Directory.CreateDirectory(root);
        string run = Path.Combine(root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(run);
        using (var log = new StreamWriter(Path.Combine(root, "verification.txt")) { AutoFlush = true })
        {
            try
            {
                TestDiscovery();
                TestExchange(run, log);
                TestRelease(run, root, log);
                try { Directory.Delete(run, true); }
                catch (IOException) { log.WriteLine("Temporary test data remains at " + run); }
                log.WriteLine("ALL CHECKS PASSED");
                return 0;
            }
            catch (Exception ex) { log.WriteLine(ex); return 1; }
        }
    }

    private static void TestDiscovery()
    {
        const string suffix = "test-tailnet.ts.net";
        var sample = new
        {
            BackendState = "Running", CurrentTailnet = new { MagicDNSSuffix = suffix }, Self = Device("own", "PC", "100.70.1.1"),
            Peer = new Dictionary<string, object> { ["good"] = Device("good", "near", "100.70.1.2"),
                ["outside"] = Device("outside", "foreign", "100.70.1.3", "other.ts.net"),
                ["shared"] = Device("shared", "shared", "100.70.1.4", shared: true),
                ["listed"] = Device("listed", "listed", "100.70.1.5"),
                ["expired"] = Device("expired", "expired", "100.70.1.6", expired: true) }
        };
        object Device(string id, string name, string address, string domain = null, bool shared = false, bool expired = false) => new
            { ID = id, DNSName = name + "." + (domain ?? suffix) + ".", TailscaleIPs = new[] { address }, Online = true, InNetworkMap = true,
                ShareeNode = shared, Expired = expired };
        var local = new HashSet<IPAddress> { IPAddress.Parse("100.70.1.1") };
        var discovered = Peers.ParseView(Wire.Json(sample), local, new HashSet<string> { "good", "outside", "shared", "expired" });
        Require(discovered.Self?.Id == "own" && discovered.Peers.Single().Id == "good", "Tailnet or allowlist filtering failed.");
        Require(Peers.ParseView(Wire.Json(sample), new HashSet<IPAddress>(), null).Self == null, "Listener could bind without the Tailscale interface.");
        Require(Peers.ParseView(Wire.Json(sample), local, null, "different-tailnet.ts.net").Self == null, "A configured tailnet restriction was ignored.");
    }

    private static void TestExchange(string root, TextWriter log)
    {
        var left = Peers.Demo("a");
        var right = Peers.Demo("b");
        string pathA = Path.Combine(root, "a");
        string pathB = Path.Combine(root, "b");
        const int port = 40587;
        using (var previous = new Node(pathA, () => left, port: port))
        {
            previous.QueueText(left.Peers[0], "После перезапуска");
            var stream = Guid.NewGuid().ToString("N");
            previous.QueueText(left.Peers[0], "Первая часть", stream, 1);
            previous.QueueText(left.Peers[0], "Вторая часть", stream, 2, true);
        }
        using (var a = new Node(pathA, () => left, port: port))
        using (var b = new Node(pathB, () => right, port: port))
        {
            a.Start();
            Thread.Sleep(700);
            Require(a.History("pending").Length == 3, "Offline messages were discarded.");
            b.Start();
            WaitUntil(() => a.History("sent").Length == 3, "Persistent queue did not replay.");
            var received = b.History("received").OrderBy(item => item.Time).ToArray();
            Require(received.Length == 3 && received[0].Offer.Text == "После перезапуска" && received[1].Offer.Part == 1 &&
                received[2].Offer.Part == 2 && received[2].Offer.End, "Fragment order or message contents changed.");
            a.WithPeer(left.Self, left.Peers[0], 2000, network =>
            {
                Wire.Write(network, new Request { Action = "send", Target = right.Self.Id, Offer = received[0].Offer });
                Require(Wire.Read<Reply>(network).Status == "saved", "Duplicate did not acknowledge the original.");
                var modified = received[0].Offer;
                modified.Text = "Конфликт";
                a.WithPeer(left.Self, left.Peers[0], 2000, connection =>
                {
                    Wire.Write(connection, new Request { Action = "send", Target = right.Self.Id, Offer = modified });
                    Require(Wire.Read<Reply>(connection).Status == "conflict", "Duplicate ID with altered payload was accepted.");
                });
            });
            Require(b.History("received").Length == 3, "Duplicate created another receipt.");

            using (var unauthorized = new TcpClient(new IPEndPoint(IPAddress.Parse("127.0.0.4"), 0)))
            {
                unauthorized.ReceiveTimeout = 1500;
                unauthorized.Connect(right.Self.Address, port);
                try { Require(unauthorized.GetStream().ReadByte() == -1, "Unknown device received a response."); }
                catch (IOException ex) when (ex.InnerException is SocketException socket &&
                    (socket.SocketErrorCode == SocketError.ConnectionReset || socket.SocketErrorCode == SocketError.ConnectionAborted)) { }
            }
            b.QueueText(right.Peers[0], "Ответ");
            WaitUntil(() => a.History("received").Any(item => item.Offer.Text == "Ответ"), "Devices were not symmetric.");
            log.WriteLine("PASS: discovery isolation, unknown peer rejection, queue restart, ordered fragments, duplicate and conflict handling, both directions");

            var latency = new Stopwatch();
            var timings = new List<double>();
            for (int i = 0; i < 80; i++)
            {
                latency.Restart();
                var ping = new Offer { Id = Guid.NewGuid().ToString("N"), Kind = "text", Text = "Проверка задержки" };
                a.WithPeer(left.Self, left.Peers[0], 3000, stream =>
                {
                    Wire.Write(stream, new Request { Action = "send", Target = right.Self.Id, Offer = ping });
                    Require(Wire.Read<Reply>(stream).Status == "saved", "Benchmark message was not saved.");
                });
                timings.Add(latency.Elapsed.TotalMilliseconds);
            }
            timings.Sort();
            log.WriteLine(FormattableString.Invariant($"Loopback durable delivery 80 samples, p50={timings[39]:0.00} ms p95={timings[75]:0.00} ms p99={timings[79]:0.00} ms"));

            var block = new byte[1024 * 1024];
            new Random(234).NextBytes(block);
            var offer = new Offer { Id = Guid.NewGuid().ToString("N"), Kind = "file", Size = 128L * block.Length, Name = "benchmark.bin" };
            var item = new Message { Peer = right.Self.Id, PeerName = right.Self.Name, Offer = offer };
            string payload = a.Store.Payload(item, false);
            using (var output = File.Create(payload))
                for (int i = 0; i < 128; i++) output.Write(block, 0, block.Length);
            using (var input = File.OpenRead(payload))
            using (var hash = SHA256.Create()) offer.Sha256 = Wire.Hex(hash.ComputeHash(input));

            a.WithPeer(left.Self, left.Peers[0], 3000, network =>
            {
                Wire.Write(network, new Request { Action = "send", Target = right.Self.Id, Offer = offer });
                Require(Wire.Read<Reply>(network).Offset == 0, "New transfer did not begin at zero.");
                for (int i = 0; i < 16; i++) network.Write(block, 0, block.Length);
            });
            WaitUntil(() => new FileInfo(Path.Combine(b.Store.Area("files"), "demo-a_" + offer.Id + ".bin")).Length == 16L * block.Length,
                "Interrupted transfer did not keep its prefix.");
            var transfer = Stopwatch.StartNew();
            a.Queue(item);
            a.QueueText(left.Peers[0], "Одновременно с загрузкой");
            WaitUntil(() => a.History("sent").Any(message => message.Offer.Id == offer.Id), "Interrupted file did not complete.");
            transfer.Stop();
            var downloaded = b.History("received").Single(message => message.Offer.Id == offer.Id);
            using (var file = File.OpenRead(b.Store.Payload(downloaded, true)))
            using (var sha = SHA256.Create()) Require(Wire.Hex(sha.ComputeHash(file)) == offer.Sha256, "File hash changed after resume.");
            Require(b.LastResumeCount > 0, "File was retransferred rather than resumed.");
            log.WriteLine(FormattableString.Invariant($"PASS: resumed SHA-256 verified 128 MiB file after 16 MiB interruption; remaining 112 MiB in {transfer.Elapsed.TotalSeconds:0.00} s, {112 / transfer.Elapsed.TotalSeconds:0.0} MiB/s incl. queue and disk"));
            log.WriteLine("PASS: diagnostic accepted and measured two-way stream: " + a.Measure(left.Peers[0]));
        }
    }

    private static void TestRelease(string run, string root, TextWriter log)
    {
        string binary = Path.Combine(root, "candidate.exe");
        string broken = Path.Combine(root, "broken.exe");
        using (var key = new RSACryptoServiceProvider(3072, new CspParameters(24)) { PersistKeyInCsp = false })
        {
            var current = typeof(Verification).Assembly.Location;
            var manifest = Releases.Sign(current, key.ToXmlString(true));
            Releases.Verify(manifest, key.ToXmlString(false));
            Releases.VerifyFile(current, manifest);
            manifest.Sha256 = new string('A', 64);
            try { Releases.Verify(manifest, key.ToXmlString(false)); throw new InvalidOperationException("Invalid signature was accepted."); }
            catch (CryptographicException) { }
            if (!File.Exists(binary) || !File.Exists(broken)) { log.WriteLine("PASS: signature verification; live update fixtures missing"); return; }

            string serve = Path.Combine(run, "published");
            string destination = Path.Combine(run, "updated");
            Directory.CreateDirectory(serve);
            Directory.CreateDirectory(destination);
            Storage.Save(Releases.Configuration(destination), new ReleaseTrust { Peer = "demo-b", PublicKey = key.ToXmlString(false) });
            var left = Peers.Demo("a");
            var right = Peers.Demo("b");
            const int port = 40588;
            using (var publisher = new Node(Path.Combine(run, "publisher"), () => right, serve, port))
            using (var client = new Node(destination, () => left, port: port))
            {
                publisher.Start();
                WaitUntil(() => publisher.View.Self != null, "Release service did not start.");
                Publish(binary);
                Require(Releases.Stage(destination, client, left), "Signed release did not stage via network.");
                var good = Releases.Sign(binary, key.ToXmlString(true));
                string updates = Path.Combine(destination, "updates");
                try
                {
                    Require(Releases.LaunchSelected(destination, null, 3), "Healthy candidate did not start.");
                    Require(Releases.State(destination).Active.Version == good.Version, "Healthy candidate was not committed.");
                }
                finally { StopWorker(updates, good); }
                Publish(broken);
                Require(Releases.Stage(destination, client, left), "Broken candidate could not be staged for rollback test.");
                try
                {
                    Require(Releases.LaunchSelected(destination, null, 3), "Launcher did not fall back to the prior healthy binary.");
                    var state = Releases.State(destination);
                    Require(state.Active.Version == good.Version && state.Rejected == System.Reflection.AssemblyName.GetAssemblyName(broken).Version.ToString(4),
                        "Broken candidate displaced the last working version.");
                    Require(!Releases.Stage(destination, client, left), "Rejected version was offered again.");
                }
                finally { StopWorker(updates, good); }
                log.WriteLine("PASS: signed version downloaded, activated and verified; next version failed to start, fallback launched; rejected version held back");
            }

            void Publish(string path)
            {
                var release = Releases.Sign(path, key.ToXmlString(true));
                File.Copy(path, Path.Combine(serve, "WindControl-" + release.Version + ".exe"));
                Storage.Save(Path.Combine(serve, "manifest.json"), release, true);
            }
        }
    }

    private static void StopWorker(string directory, Release release)
    {
        foreach (var process in Process.GetProcessesByName("WindControl-" + release.Version))
        using (process)
        {
            if (string.Equals(process.MainModule.FileName, Path.Combine(directory, "WindControl-" + release.Version + ".exe"), StringComparison.OrdinalIgnoreCase))
            {
                process.Kill();
                process.WaitForExit(3000);
            }
        }
    }

    private static void WaitUntil(Func<bool> condition, string failure, int seconds = 15)
    {
        var timer = Stopwatch.StartNew();
        while (timer.Elapsed < TimeSpan.FromSeconds(seconds))
        {
            try { if (condition()) return; }
            catch (FileNotFoundException) { }
            Thread.Sleep(25);
        }
        throw new TimeoutException(failure);
    }

    private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
}
