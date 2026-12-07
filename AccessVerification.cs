using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Threading;

namespace WindControl;

internal static class AccessVerification
{
    internal static int Run(string root)
    {
        Directory.CreateDirectory(root);
        using (var log = new StreamWriter(Path.Combine(root, "access-test.txt")) { AutoFlush = true })
        using (var key = new RSACryptoServiceProvider(3072, new CspParameters(24)) { PersistKeyInCsp = false })
        {
            try
            {
                using (var identity = new HostIdentity(Path.Combine(root, "host")))
                using (var relay = new HostRelay(identity, IPAddress.Loopback, 0, key.ToXmlString(false)))
                {
                    var host = identity.LocalClient(relay.Port);
                    relay.ApproveLocal(host);
                    var left = Profile(identity, relay.Port, "Друг · ноутбук");
                    var right = Profile(identity, relay.Port, "Друг · ПК");
                    var owner = Profile(identity, relay.Port, "Владелец");
                    using (var server = new Portable(host))
                    using (var a = new Portable(left))
                    using (var b = new Portable(right))
                    using (var admin = new Portable(owner))
                    using (var wa = new Node(Path.Combine(root, "a"), a.View, portable: a, dropDirectory: Path.Combine(root, "self-files")))
                    using (var wb = new Node(Path.Combine(root, "b"), b.View, portable: b, dropDirectory: Path.Combine(root, "received-files")))
                    using (var wh = new Node(Path.Combine(root, "server-client"), server.View, portable: server))
                    using (var wo = new Node(Path.Combine(root, "owner"), admin.View, portable: admin))
                    {
                        wh.Start();
                        wa.Start();
                        wb.Start();
                        wo.Start();
                        Wait(() => relay.Contacts().Count(x => x.Pending) == 3, "Missing enrollments.");
                        relay.Approve(owner.Id);
                        admin.Refresh();
                        Check(admin.ClaimOwner(key.ToXmlString(true)).Status == "ok", "The owner was not recognized.");
                        string executable = typeof(AccessVerification).Assembly.Location;
                        var release = Releases.Sign(executable, key.ToXmlString(true), "clients");
                        Check(UpdateApi.Publish(admin, executable, release).Status == "published", "Could not publish test release.");
                        var unapproved = a.Command(new RelayHello { Action = "listen", Enrollment = left.Enrollment,
                            Name = left.Name, Version = "0.2.5.0" });
                        Check(unapproved.Status == "pending" && unapproved.PublishedVersion == release.Version,
                            "Pending installer was not told about the current release.");
                        a.Connect(new Peer { Id = Portable.UpdatePeer }, 5000, stream =>
                        {
                            Wire.Write(stream, new Request { Action = "manifest", Target = Portable.UpdatePeer });
                            var reply = Wire.Read<Reply>(stream);
                            Check(reply.Status == "ok" && reply.Release.Version == release.Version, "Pending installer cannot read the manifest.");
                            Releases.Verify(reply.Release, key.ToXmlString(false));
                        });
                        Check(a.Command(new RelayHello { Action = "directory" }).Status == "denied" &&
                              a.Command(new RelayHello { Action = "cloud-list" }).Status == "denied",
                            "An unapproved installer can use the network.");
                        log.WriteLine("PASS: pending installers discover and verify a release without gaining network access.");
                        foreach (var device in new[] { left, right })
                            Check(admin.Command(new RelayHello { Action = "admin-approve", Target = device.Id }).Status == "ok",
                                "Could not admit to the default group.");
                        a.Refresh();
                        b.Refresh();
                        Wait(() => a.View().Peers.Any(x => x.Id == host.Id && x.IsServer) &&
                            a.View().Peers.Any(x => x.Id == owner.Id && x.IsAdmin), "Server and owner are not visible by default.");
                        Check(!a.View().Peers.Any(x => x.Id == right.Id), "Ordinary devices can see one another by default.");
                        Check(a.Command(new RelayHello { Action = "admin-refresh" }).Status == "denied", "Guest can request fleet updates.");
                        try { a.Connect(new Peer { Id = right.Id }, 4000, _ => { }); throw new InvalidOperationException("Default group dial was accepted."); }
                        catch (IOException ex) { Check(ex.Message.Contains("ограничил"), "Unassigned peer was not rejected by policy."); }
                        Check(admin.Command(new RelayHello { Action = "admin-room", Value = "Личная комната" }).Status == "ok", "Could not create room.");
                        foreach (var device in new[] { left, right })
                            Check(admin.Command(new RelayHello { Action = "admin-move", Target = device.Id, Value = "Личная комната" }).Status == "ok",
                                "Could not admit to room.");
                        a.Refresh();
                        b.Refresh();
                        Wait(() => a.View().Peers.Any(x => x.Id == right.Id && x.Online), "Room devices do not see each other.");
                        Check(a.View().Peers.Count(x => x.Id == host.Id || x.Id == owner.Id) == 2, "Room change lost server or owner visibility.");
                        Check(a.Command(new RelayHello { Action = "admin-room", Value = "Недопустимо" }).Status == "denied", "Normal client can manage rooms.");
                        Check(a.ClaimOwner(key.ToXmlString(true)).Status == "owner-already-assigned", "Room peer claimed a second owner role.");
                        try { a.Connect(server.View().Self, 4000, _ => { }); throw new InvalidOperationException("Cross-room dial was accepted."); }
                        catch (IOException ex) { Check(ex.Message.Contains("ограничил"), "Cross-room dial was not rejected by policy."); }
                        Check(admin.Command(new RelayHello { Action = "admin-server-control", Value = "on" }).Status == "ok" &&
                              relay.ServerDesktopAllowed(owner.Id) && !relay.ServerDesktopAllowed(left.Id), "Unattended grant is not scoped to the owner.");
                        Check(admin.Command(new RelayHello { Action = "admin-rename", Target = host.Id, Value = "Мой сервер" }).Status == "ok",
                            "Owner could not rename server.");
                        server.Refresh();
                        Wait(() => server.View().Self.Name == "Мой сервер", "Server rename did not propagate.");
                        Check(admin.Command(new RelayHello { Action = "admin-refresh" }).Status == "ok", "Admin refresh rejected.");
                        log.WriteLine("PASS: owner proof, room enrollment, true relay ACL, protected admin commands, scoped server access and rename.");

                        var peer = a.View().Peers.Single(p => p.Id == right.Id);
                        var encrypted = SecretEnvelope.Seal("Проверка секрета", "a unique test password");
                        Check(SecretEnvelope.Unseal(encrypted, "a unique test password") == "Проверка секрета", "Secret was corrupted.");
                        try { SecretEnvelope.Unseal(encrypted, "incorrect test password"); throw new InvalidOperationException("Invalid password accepted."); }
                        catch (InvalidDataException) { }
                        wa.QueueSecret(peer, encrypted);
                        string first = Path.Combine(root, "first.png"), second = Path.Combine(root, "second.pdf");
                        File.WriteAllBytes(first, new byte[] { 1, 2, 3 });
                        File.WriteAllBytes(second, new byte[] { 4, 5, 6 });
                        var ownerPeer = a.View().Peers.Single(p => p.Id == owner.Id);
                        a.Connect(ownerPeer, 5000, stream =>
                        {
                            Wire.Write(stream, new Request { Action = "desktop-v2", Target = owner.Id, DesktopControl = true });
                            Check(Wire.Read<Reply>(stream).Status == "denied", "Guest can request owner control.");
                        });
                        a.Connect(ownerPeer, 5000, stream =>
                        {
                            Wire.Write(stream, new Request { Action = "send", Target = owner.Id, Offer = new Offer {
                                Id = Guid.NewGuid().ToString("N"), Kind = "file", Name = "large.bin",
                                Size = OwnerIntake.Limit + 1, Sha256 = new string('A', 64) } });
                            Check(Wire.Read<Reply>(stream).Status == "quota", "Owner quota accepted an oversized wire offer.");
                        });
                        wa.QueueText(ownerPeer, "Разрешённое сообщение");
                        Wait(() => wo.History("received").Any(item => item.Offer.Text == "Разрешённое сообщение"), "Owner could not receive a guest message.");
                        a.CloudUpload(first);
                        var view = a.CloudPage(null);
                        var cloudFile = view.Files.Single();
                        Check(view.Limit == PersonalCloud.Limit && view.Offset == 3 && cloudFile.Name == "first.png", "Invalid private cloud listing.");
                        Check(b.CloudPage(null).Files.Length == 0, "Cloud files leaked to a different device.");
                        try { b.CloudDelete(cloudFile.Id); throw new InvalidOperationException("A peer deleted a different device's file."); }
                        catch (IOException ex) { Check(ex.Message.Contains("недоступен"), "Private file was not rejected."); }
                        Check(a.Command(new RelayHello { Action = "cloud-put", Target = Guid.NewGuid().ToString("N"),
                            Size = PersonalCloud.Limit, Name = "too-large.bin" }).Status == "quota", "Cloud upload ignored remaining space.");
                        string download = Path.Combine(root, "download.png");
                        a.CloudDownload(cloudFile.Id, download);
                        Check(File.ReadAllBytes(first).SequenceEqual(File.ReadAllBytes(download)), "Cloud download did not match.");
                        a.CloudDelete(cloudFile.Id);
                        Check(a.CloudPage(null).Offset == 0, "Removing a file did not return quota.");
                        var ledgerPath = Path.Combine(root, "quota-ledger");
                        var ledger = new OwnerIntake(ledgerPath);
                        var reservation = new Offer { Id = Guid.NewGuid().ToString("N"), Kind = "file", Size = OwnerIntake.Limit };
                        Check(ledger.Reserve(left.Id, owner.Id, reservation) == "ok" &&
                            new OwnerIntake(ledgerPath).Reserve(left.Id, owner.Id, reservation) == "ok" &&
                            new OwnerIntake(ledgerPath).Reserve(left.Id, owner.Id, new Offer {
                                Id = Guid.NewGuid().ToString("N"), Kind = "file", Size = 1 }) == "quota",
                            "Owner quota did not survive restart or counted an identical retry twice.");
                        log.WriteLine("PASS: default isolation, owner-only management, private cloud and both byte quotas.");
                        CheckSharedCloud(root, a, b, admin, log);
                        wa.QueueFiles(peer, new[] { first, second });
                        Wait(() => wb.History("received").Length == 3 && Directory.Exists(wb.Inbox) &&
                            Directory.GetFiles(wb.Inbox).Length == 2, "Files or encrypted message did not arrive.");
                        var messages = wb.History("received");
                        Check(messages.Single(x => x.Offer.Kind == "text").Offer.Text == encrypted &&
                            messages.Where(x => x.Offer.Kind == "file").All(x => x.Offer.VisualKind == "photos"), "Missing batch or secret metadata.");
                        var watcher = admin.Command(new RelayHello { Action = "events" }).Sequence;
                        admin.Command(new RelayHello { Action = "events", Since = watcher });
                        Thread.Sleep(260);
                        string lane = Guid.NewGuid().ToString("N");
                        a.Command(new RelayHello { Action = "events", Since = watcher, Activity = new NetworkActivity
                            { To = right.Id, Type = "photos", Size = 2, Lane = lane } });
                        Check(admin.Command(new RelayHello { Action = "events", Since = watcher }).Activities.Any(activity => activity.Lane == lane),
                            "Allowed observer did not receive transfer metadata.");
                        Check(server.Command(new RelayHello { Action = "events", Since = watcher }).Activities.Length == 0,
                            "Restricted room activity leaked.");
                        var current = admin.Command(new RelayHello { Action = "events", ActivityVersion = 2 });
                        Check(current.ActivityVersion == 2 && current.Presence.Contains(left.Id) && current.Presence.Contains(right.Id),
                            "Current participants did not reach the observer.");
                        Wait(() =>
                        {
                            var load = admin.Command(new RelayHello { Action = "events", ActivityVersion = 2 }).Pulse?.Host;
                            return load?.Cpu is >= 0 and <= 1 && load.Memory is >= 0 and <= 1;
                        }, "The relay did not include genuine CPU and memory measurements.");
                        var files = Enumerable.Range(0, 2).Select(_ => new NetworkActivity
                            { To = right.Id, Type = "laser", Lane = Guid.NewGuid().ToString("N"), File = true, Phase = "active" }).ToArray();
                        a.Command(new RelayHello { Action = "events", ActivityVersion = 2, Activities = files });
                        var opened = admin.Command(new RelayHello { Action = "events", ActivityVersion = 2, Since = current.Sequence });
                        Check(opened.Pulse.LargeFiles == 2 && files.All(file => opened.Activities.Any(e => e.Lane == file.Lane && e.Phase == "active")),
                            "Concurrent files did not appear as independent lanes.");
                        var privateView = server.Command(new RelayHello { Action = "events", ActivityVersion = 2, Since = current.Sequence });
                        Check(privateView.Pulse.LargeFiles == 0 && privateView.Activities.Length == 0 && !privateView.Presence.Contains(left.Id),
                            "Presence or file lanes crossed the room boundary.");
                        foreach (var file in files) file.Phase = "end";
                        a.Command(new RelayHello { Action = "events", ActivityVersion = 2, Activities = files });
                        var closed = admin.Command(new RelayHello { Action = "events", ActivityVersion = 2, Since = opened.Sequence });
                        Check(closed.Pulse.LargeFiles == 0 && files.All(file => closed.Activities.Any(e => e.Lane == file.Lane && e.Phase == "end")),
                            "Completed files left stale lanes.");
                        var largePaths = Enumerable.Range(1, 2).Select(i => Path.Combine(root, "large-" + i + ".bin")).ToArray();
                        foreach (var path in largePaths)
                            using (var file = File.Create(path)) file.SetLength(16 * 1024 * 1024);
                        wa.QueueFiles(peer, largePaths);
                        Wait(() => wb.History("received").Count(message => message.Offer.IsLargeFile) == 2 &&
                            Directory.GetFiles(wb.Inbox, "large-*.bin").Length == 2, "Both large files did not reach the inbox.");
                        Wait(() => a.View().Peers.Any(item => item.Id == right.Id && item.Version == Releases.VersionNumber.ToString()),
                            "The catalog did not advertise batch support.");
                        var photoPaths = Enumerable.Range(1, 12).Select(i => Path.Combine(root, "album-" + i + ".jpg")).ToArray();
                        for (int i = 0; i < photoPaths.Length; i++) File.WriteAllBytes(photoPaths[i], Enumerable.Repeat((byte)i, 128 * 1024).ToArray());
                        var batchTimer = System.Diagnostics.Stopwatch.StartNew();
                        wa.QueueFiles(peer, photoPaths);
                        Wait(() => Directory.GetFiles(wb.Inbox, "album-*.jpg").Length == photoPaths.Length, "The 12-file album did not arrive.");
                        var album = wb.History("received").Where(message => message.Offer.Name?.StartsWith("album-", StringComparison.Ordinal) == true).ToArray();
                        Check(album.Length == 12 && album.Select(item => item.Offer.Batch).Distinct().Count() == 1 &&
                            album.Select(item => item.Offer.BatchIndex).Distinct().Count() == 12, "The photo batch lost its identity or members.");
                        foreach (var path in photoPaths)
                            Check(File.ReadAllBytes(path).SequenceEqual(File.ReadAllBytes(Path.Combine(wb.Inbox, Path.GetFileName(path)))), "Album data mismatch.");
                        log.WriteLine(FormattableString.Invariant($"PASS: a 12-file photo album kept its batch metadata and matched bytes in {batchTimer.Elapsed.TotalMilliseconds:F0} ms on loopback."));
                        CheckBatchResume(a, wb, peer, left.Id, log);
                        ServiceVerification.Run(root, wa, wb, wo, left, right, owner, log);
                        wb.Dispose();
                        Wait(() => a.View().Peers.Any(item => item.Id == right.Id && !item.Online) &&
                            admin.View().Peers.Any(item => item.Id == right.Id && !item.Online), "Offline peer vanished or remained active.");
                        const string preserved = "Оставить в очереди";
                        wa.QueueText(peer, preserved);
                        wa.QueueFile(peer, photoPaths[0]);
                        var waiting = wa.History("pending", peer.Id).Single(item => item.Offer.Kind == "file");
                        string payload = wa.Store.Payload(waiting, false);
                        Wait(() => wa.CancelPending(peer.Id, waiting.Offer.Id), "The offline file could not be cancelled.");
                        Check(!File.Exists(payload) && wa.History("pending", peer.Id).Single().Offer.Text == preserved &&
                            !wa.CancelPending(peer.Id, waiting.Offer.Id), "Cancellation removed other work or left a queued payload.");
                        var copy = wa.CopyIntoInbox(photoPaths[0], Path.GetFileName(photoPaths[0]));
                        var duplicate = wa.CopyIntoInbox(photoPaths[0], Path.GetFileName(photoPaths[0]));
                        Check(copy != duplicate && File.ReadAllBytes(copy).SequenceEqual(File.ReadAllBytes(photoPaths[0])) &&
                            File.ReadAllBytes(duplicate).SequenceEqual(File.ReadAllBytes(copy)), "Self-drop could not save a collision-safe copy.");
                        log.WriteLine("PASS: an offline file was cancelled without removing other queued items; self-drop saved local copies.");
                        var offlineProfile = Wire.Parse<PortableProfile>(Wire.Json(left));
                        offlineProfile.Port = 1;
                        using (var offline = new Portable(offlineProfile))
                        {
                            offline.Start((_, __, ___) => { }, Path.Combine(root, "a"));
                            Check(offline.View().Peers.Any(item => item.Id == right.Id && !item.Online),
                                "The known device disappeared when starting the client offline.");
                        }
                        log.WriteLine("PASS: offline peers remain visible for authorized members and survive a client restart.");
                        log.WriteLine("PASS: mixed batch, verified inbox files, encryption, room-scoped presence, independent file lanes and shared relay state.");
                    }
                }
                return 0;
            }
            catch (Exception ex) { log.WriteLine(ex); return 1; }
        }
    }

    private static PortableProfile Profile(HostIdentity identity, int port, string name)
    {
        var profile = new PortableProfile { Host = "127.0.0.1", Port = port, Certificate = identity.CertificateHash(),
            Enrollment = identity.Enrollment, Contacts = Array.Empty<PortableContact>() };
        profile.InitializeAccount(null, name);
        return profile;
    }

    private static void CheckSharedCloud(string root, Portable a, Portable b, Portable other, TextWriter log)
    {
        byte[] source = Enumerable.Range(0, 16384).Select(i => (byte)(i % 251)).ToArray();
        string checksum;
        using (var hash = SHA256.Create()) checksum = Wire.Hex(hash.ComputeHash(source));
        string id = Guid.NewGuid().ToString("N");
        var upload = new RelayHello { Action = "shared-cloud-put", Target = id, Name = "shared.bin", Folder = "Проект/Материалы",
            Size = source.Length, Hash = checksum };
        const int half = 8192;
        a.CloudExchange(upload, stream =>
        {
            var response = Wire.Read<Reply>(stream);
            Check(response.Status == "upload" && response.Offset == 0, "The new cloud upload was not accepted: " + response.Status);
            stream.Write(source, 0, half);
        });
        Check(b.CloudPage(null, true).Folders.Length == 0, "Unfinished uploads appeared in the shared room.");
        bool saved = false;
        Wait(() =>
        {
            a.CloudExchange(upload, stream =>
            {
                var response = Wire.Read<Reply>(stream);
                if (response.Status == "busy") return;
                Check(response.Status == "upload" && response.Offset == half, "Interrupted upload was not resumed: " + response.Status + " at " + response.Offset);
                stream.Write(source, half, half);
                saved = Wire.Read<Reply>(stream).Status == "saved";
            });
            return saved;
        }, "The interrupted shared upload did not complete.");
        var page = b.CloudPage(null, true);
        Check(page.Folders.SequenceEqual(new[] { "Проект" }) && page.Offset == source.Length && page.Limit == PersonalCloud.ServerLimit,
            "Shared quota or nested folder listing was incorrect.");
        var nested = b.CloudPage(null, true, upload.Folder);
        Check(nested.Files.Single().Id == id && !nested.Files[0].CanDelete, "The other participant could not read the file or was allowed to delete it.");
        var shared = other.CloudPage(null, true, upload.Folder);
        Check(shared.Files.Single().Id == id, "The common cloud was not available to an approved device outside the room.");
        a.CloudCreateFolder("Проект/Пустая/Вложенная", true);
        var empty = b.CloudPage(null, true, "Проект/Пустая");
        Check(empty.Folders.SequenceEqual(new[] { "Вложенная" }) && empty.Files.Length == 0, "Empty nested directories were lost.");
        var removed = b.Command(new RelayHello { Action = "shared-cloud-delete", Target = id });
        Check(removed.Status == "missing", "Another participant deleted a file without having placed it.");
        string download = Path.Combine(root, "shared-download.bin");
        File.WriteAllBytes(Path.Combine(root, ".windcontrol-cloud-" + id + ".part"), source.Take(half).ToArray());
        b.CloudDownload(id, download, true);
        Check(File.ReadAllBytes(download).SequenceEqual(source), "Resumed shared download did not match the stored file.");
        a.CloudDelete(id, true);
        Check(b.CloudPage(null, true).Offset == 0, "Deleting a shared file did not return quota.");
        log.WriteLine("PASS: shared folders were available to approved devices; interrupted upload and download resumed with SHA-256 integrity.");
    }

    private static void CheckBatchResume(Portable sender, Node receiver, Peer peer, string from, TextWriter log)
    {
        byte[] source = Enumerable.Range(0, 16384).Select(i => (byte)(i % 251)).ToArray();
        string checksum;
        using (var hash = SHA256.Create()) checksum = Wire.Hex(hash.ComputeHash(source));
        string batch = Guid.NewGuid().ToString("N");
        var offers = Enumerable.Range(0, 2).Select(i => new Offer { Id = Guid.NewGuid().ToString("N"), Kind = "file",
            Name = "resume-" + i + ".bin", Batch = batch, BatchCount = 2, BatchIndex = i, Size = source.Length, Sha256 = checksum }).ToArray();
        var request = new Request { Action = "send-batch", Target = peer.Id, Offers = offers };
        const int half = 8192;
        sender.Connect(peer, 5000, stream =>
        {
            Wire.Write(stream, request);
            var ready = Wire.Read<Reply>(stream);
            Check(ready.Status == "batch-ready" && ready.BatchOffsets.SequenceEqual(new long[] { 0, 0 }), "Invalid initial batch offsets.");
            stream.Write(source, 0, half);
        });
        bool saved = false;
        Wait(() =>
        {
            sender.Connect(peer, 5000, stream =>
            {
                Wire.Write(stream, request);
                var ready = Wire.Read<Reply>(stream);
                if (ready.Status == "busy") return;
                Check(ready.Status == "batch-ready" && ready.BatchOffsets.SequenceEqual(new long[] { half, 0 }), "Batch lost the saved offset.");
                stream.Write(source, half, half);
                stream.Write(source, 0, source.Length);
                saved = Wire.Read<Reply>(stream).Status == "saved";
            });
            return saved;
        }, "The interrupted photo batch did not recover.");
        sender.Connect(peer, 5000, stream =>
        {
            Wire.Write(stream, request);
            var ready = Wire.Read<Reply>(stream);
            Check(ready.Status == "batch-ready" && ready.BatchOffsets.SequenceEqual(new long[] { -1, -1 }) &&
                Wire.Read<Reply>(stream).Status == "saved", "A repeat album upload was not idempotent.");
        });
        Check(receiver.History("received", from).Count(message => message.Offer.Batch == batch) == 2,
            "The interrupted group had missing or duplicate files.");
        log.WriteLine("PASS: a broken batched connection resumed each file at its durable offset and a repeated submission sent zero data.");
    }

    private static void Wait(Func<bool> ready, string message)
    {
        var deadline = DateTime.UtcNow.AddSeconds(24);
        while (!ready())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException(message);
            Thread.Sleep(100);
        }
    }

    private static void Check(bool success, string message)
    { if (!success) throw new InvalidOperationException(message); }
}
