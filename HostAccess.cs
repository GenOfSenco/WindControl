using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace WindControl;

internal sealed partial class HostRelay
{
    private AccessPolicy access;
    private readonly Queue<NetworkActivity> observed = new Queue<NetworkActivity>();
    private readonly Dictionary<string, DateTime> eventRate = new Dictionary<string, DateTime>(StringComparer.Ordinal);
    private readonly Dictionary<string, (DateTime Updated, double Credit)> eventBudget = new Dictionary<string, (DateTime, double)>();
    private readonly Dictionary<(string From, string To, string Lane), NetworkActivity> networkLanes =
        new Dictionary<(string, string, string), NetworkActivity>();
    // A restart advances the sequence so a polling client can distinguish the new event history.
    private long sequence = DateTime.UtcNow.Ticks;
    private long updateEpoch;
    private string AccessPath => Path.Combine(identity.Root, "rooms.json");

    private void LoadAccessPolicy() => access = File.Exists(AccessPath) ? Storage.Load<AccessPolicy>(AccessPath) : new AccessPolicy();

    private bool CanConnect(string from, string to)
    {
        if (!devices.TryGetValue(from, out var source) || !devices.TryGetValue(to, out var target)) return false;
        if (source.Profile.Admin) return true;
        if (target.Profile.Server && (invitations == null || !target.Profile.Admin)) return false;
        if (target.Profile.Admin) return true;
        return !string.IsNullOrEmpty(source.Profile.Room) &&
            string.Equals(source.Profile.Room, target.Profile.Room, StringComparison.OrdinalIgnoreCase);
    }

    private bool CanSee(string from, string to) => from == to || CanConnect(from, to) ||
        devices.TryGetValue(to, out var target) && target.Profile.Server;

    internal bool ServerDesktopAllowed(string peer)
    {
        lock (gate) return devices.TryGetValue(peer, out var device) && device.Profile.Admin && access.ServerDesktopOwner == peer;
    }

    private static bool IsOnline(Device device, DateTime now) => device.LastPresence == DateTime.MinValue
        ? device.Waiting.Count > 0 || now - device.LastListening < TimeSpan.FromSeconds(8)
        : now - device.LastPresence < TimeSpan.FromSeconds(9) || now - device.LastListening < TimeSpan.FromSeconds(4);

    private static PortableContact Contact(Device device) => new PortableContact
    {
        Id = device.Profile.Id, Name = device.Profile.Name, Room = device.Profile.Room,
        Admin = device.Profile.Admin, Server = device.Profile.Server,
        Online = IsOnline(device, DateTime.UtcNow), Version = device.ClientVersion
    };

    private Reply AdministrativeRequest(ApprovedDevice caller, RelayHello hello)
    {
        lock (gate)
        {
            if (!devices.ContainsKey(caller.Id)) return new Reply { Status = "denied" };
            if (hello.Action == "rename-self")
            {
                string ownName = Clean(hello.Value);
                if (ownName.Length == 0) return new Reply { Status = "invalid-name" };
                ChangeDevice(devices[caller.Id], profile => profile.Name = ownName);
                return new Reply { Status = "ok" };
            }
            if (hello.Action == "admin-claim")
            {
                if (!OwnerProof.Verify(caller.Id, identity.CertificateHash(), hello.Proof, releaseKey))
                    return new Reply { Status = "denied" };
                if (!caller.Admin)
                {
                    if (devices.Values.Any(device => device.Profile.Admin)) return new Reply { Status = "owner-already-assigned" };
                    var replacement = Clone(caller);
                    replacement.Admin = true;
                    identity.Remember(replacement);
                    CopyAccess(replacement, caller);
                }
                return new Reply { Status = "ok", Admin = true };
            }
            if (!caller.Admin) return new Reply { Status = "denied" };
            switch (hello.Action)
            {
                case "admin-view":
                    RemoveStaleRequests();
                    var page = devices.Values.Select(Contact)
                        .Concat(pending.Values.Select(p => new PortableContact { Id = p.Profile.Id, Name = p.Profile.Name, Pending = true }))
                        .Where(p => string.CompareOrdinal(p.Id, hello.After) > 0).OrderBy(p => p.Id, StringComparer.Ordinal).Take(101).ToArray();
                    return new Reply { Status = "ok", Admin = true, Contacts = page.Take(100).ToArray(),
                        After = page.Length > 100 ? page[99].Id : null, Rooms = access.Rooms, Unattended = access.ServerDesktopOwner == caller.Id };
                case "admin-room":
                    string room = Clean(hello.Value);
                    if (room.Length == 0 || access.Rooms.Length >= 128 && !access.Rooms.Contains(room, StringComparer.OrdinalIgnoreCase))
                        return new Reply { Status = "invalid-room" };
                    SavePolicy(new AccessPolicy { Rooms = access.Rooms.Concat(new[] { room }).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
                        ServerDesktopOwner = access.ServerDesktopOwner });
                    return new Reply { Status = "ok" };
                case "admin-approve":
                    if (invitations != null) PruneInvitations();
                    if (!pending.ContainsKey(hello.Target ?? "")) return new Reply { Status = "not-found" };
                    string assigned = FindRoom(hello.Value);
                    if (assigned == null) return new Reply { Status = "invalid-room" };
                    Approve(hello.Target, assigned);
                    return new Reply { Status = "ok" };
                case "admin-move":
                    string destination = FindRoom(hello.Value);
                    if (destination == null) return new Reply { Status = "invalid-room" };
                    if (!devices.TryGetValue(hello.Target ?? "", out var moved) || moved.Profile.Admin || moved.Profile.Server)
                        return new Reply { Status = "not-found" };
                    ChangeDevice(moved, profile => profile.Room = destination);
                    foreach (var socket in DetachSockets(moved)) socket.Close();
                    return new Reply { Status = "ok" };
                case "admin-rename":
                    string name = Clean(hello.Value);
                    if (name.Length == 0) return new Reply { Status = "invalid-name" };
                    if (!devices.TryGetValue(hello.Target ?? "", out var named)) return new Reply { Status = "not-found" };
                    ChangeDevice(named, profile => profile.Name = name);
                    return new Reply { Status = "ok" };
                case "admin-revoke":
                    if (!devices.TryGetValue(hello.Target ?? "", out var revoked) || revoked.Profile.Admin || revoked.Profile.Server)
                        return new Reply { Status = "not-found" };
                    Revoke(hello.Target);
                    return new Reply { Status = "ok" };
                case "admin-server-control":
                    if (invitations != null) return new Reply { Status = "unsupported" };
                    if (hello.Value != "on" && hello.Value != "off") return new Reply { Status = "invalid" };
                    SavePolicy(new AccessPolicy { Rooms = access.Rooms, ServerDesktopOwner = hello.Value == "on" ? caller.Id : null });
                    var server = devices.Values.FirstOrDefault(device => device.Profile.Server);
                    if (hello.Value == "off" && server != null)
                        foreach (var socket in DetachSockets(server)) socket.Close();
                    return new Reply { Status = "ok" };
                case "admin-refresh":
                    if (DateTime.UtcNow.Ticks - updateEpoch > TimeSpan.FromSeconds(15).Ticks) updateEpoch = DateTime.UtcNow.Ticks;
                    return new Reply { Status = "ok" };
                default: return new Reply { Status = "unsupported" };
            }
        }
    }

    private Reply ExchangeEvents(ApprovedDevice caller, RelayHello hello)
    {
        lock (gate)
        {
            if (!devices.TryGetValue(caller.Id, out var participant)) return new Reply { Status = "denied" };
            bool batch = hello.ActivityVersion == 2;
            var now = DateTime.UtcNow;
            if (participant.LastListening != DateTime.MinValue) participant.LastPresence = now;
            long timestamp = new DateTimeOffset(now).ToUnixTimeMilliseconds();
            var items = new[] { hello.Activity }.Concat(batch ? hello.Activities ?? Array.Empty<NetworkActivity>() : Array.Empty<NetworkActivity>());
            double credit = 0;
            if (batch)
            {
                credit = eventBudget.TryGetValue(caller.Id, out var budget)
                    ? Math.Min(400, budget.Credit + Math.Max(0, (now - budget.Updated).TotalSeconds) * 64) : 400;
            }
            foreach (var item in items.Take(batch ? 32 : 1))
            {
                if (item == null || item.To == caller.Id || !Wire.IsId(item.To) || !CanConnect(caller.Id, item.To) ||
                    item.Type is not ("api" or "text" or "context" or "photos" or "laser" or "file" or "secret" or "stream" or "transfer") ||
                    (item.Lane != null && !Wire.IsId(item.Lane))) continue;
                if (item.Phase != null && (!Wire.IsId(item.Lane) || item.Phase is not ("active" or "end") ||
                    item.Type is not ("laser" or "stream" or "transfer"))) continue;
                if (batch)
                {
                    if (credit < 1) break;
                    credit--;
                }
                else
                {
                    if (eventRate.TryGetValue(caller.Id, out var next) && next > now) break;
                    eventRate[caller.Id] = now.AddMilliseconds(120);
                }
                bool hasBatch = item.Type == "photos" && Wire.IsId(item.Batch) && item.BatchCount is >= 2 and <= 128;
                var accepted = new NetworkActivity { Sequence = ++sequence, From = caller.Id, To = item.To, Type = item.Type,
                    Size = Math.Max(0, item.Size), Lane = item.Lane, Phase = item.Phase, At = timestamp, File = item.File,
                    Batch = hasBatch ? item.Batch : null, BatchCount = hasBatch ? item.BatchCount : 0 };
                var key = (caller.Id, item.To, item.Lane);
                if (item.Phase == "active" && (networkLanes.Count < 192 || networkLanes.ContainsKey(key))) networkLanes[key] = accepted;
                else if (item.Phase == "end") networkLanes.Remove(key);
                observed.Enqueue(accepted);
                if (observed.Count > 256) observed.Dequeue();
            }
            if (batch) eventBudget[caller.Id] = (now, credit);
            foreach (var lane in networkLanes.Where(pair => timestamp - pair.Value.At >
                (pair.Value.Type == "stream" ? 11_000 : 6_000)).Select(pair => pair.Key).ToArray()) networkLanes.Remove(lane);

            var history = hello.Since <= 0 || hello.Since > sequence
                ? (batch ? networkLanes.Values.OrderBy(e => e.Sequence) : Enumerable.Empty<NetworkActivity>())
                : observed.Where(e => e.Sequence > hello.Since && timestamp - e.At <= 11_000);
            bool Visible(NetworkActivity e) =>
                CanSee(caller.Id, e.From) && CanSee(caller.Id, e.To) && CanConnect(e.From, e.To);
            var updates = history.Where(e => e.From != caller.Id && e.To != caller.Id && Visible(e))
                .Where(e => batch || e.Phase != "end").ToArray();
            var presence = batch ? devices.Values.Where(device => device.Profile.Id != caller.Id && CanSee(caller.Id, device.Profile.Id) &&
                IsOnline(device, now))
                .Select(device => device.Profile.Id).Take(1001).ToArray() : null;
            RelayPulse pulse = null;
            if (batch)
            {
                var active = networkLanes.Values.Where(Visible).ToArray();
                double traffic = observed.Where(e => e.Phase == null && timestamp - e.At <= 4200 && Visible(e))
                    .Sum(e => Math.Max(0, 1 - (timestamp - e.At) / 4200.0) * 0.13);
                pulse = new RelayPulse { At = timestamp, Traffic = Math.Min(1, traffic),
                    LargeFiles = active.Count(e => e.Type == "laser"), Screens = active.Count(e => e.Type == "stream"), Host = metrics.Current };
            }
            return new Reply { Status = "ok", Sequence = sequence, Activities = updates, Pulse = pulse,
                ActivityVersion = batch ? 2 : 0, Presence = presence?.Length > 1000 ? null : presence };
        }
    }

    private string FindRoom(string requested) => string.IsNullOrEmpty(requested) ? "" :
        access.Rooms.FirstOrDefault(room => string.Equals(room, requested, StringComparison.OrdinalIgnoreCase));

    private static string Clean(string value) => new string((value ?? "").Take(64).Where(c => !char.IsControl(c)).ToArray()).Trim();

    private void SavePolicy(AccessPolicy next) { Storage.Save(AccessPath, next, true); access = next; }

    private void ChangeDevice(Device device, Action<ApprovedDevice> change)
    {
        var replacement = Clone(device.Profile);
        change(replacement);
        identity.Remember(replacement);
        CopyAccess(replacement, device.Profile);
    }

    private static ApprovedDevice Clone(ApprovedDevice source) => new ApprovedDevice
        { Id = source.Id, TokenHash = source.TokenHash, Name = source.Name, Admin = source.Admin, Room = source.Room, Server = source.Server };

    private static void CopyAccess(ApprovedDevice source, ApprovedDevice target)
    { target.Name = source.Name; target.Room = source.Room; target.Admin = source.Admin; target.Server = source.Server; }

    internal sealed class AccessPolicy
    {
        public string[] Rooms { get; set; } = Array.Empty<string>();
        public string ServerDesktopOwner { get; set; }
    }
}

internal static class OwnerProof
{
    private static byte[] Payload(string device, string pin) =>
        Encoding.UTF8.GetBytes("WindControl:owner:v1\n" + device + "\n" + pin.ToUpperInvariant());

    internal static string Sign(string device, string pin, string privateKey)
    {
        using (var rsa = new RSACryptoServiceProvider())
        {
            rsa.PersistKeyInCsp = false;
            rsa.FromXmlString(privateKey);
            return Convert.ToBase64String(rsa.SignData(Payload(device, pin), CryptoConfig.MapNameToOID("SHA256")));
        }
    }

    internal static bool Verify(string device, string pin, string proof, string publicKey)
    {
        if (string.IsNullOrWhiteSpace(publicKey) || string.IsNullOrWhiteSpace(proof) || proof.Length > 4096) return false;
        try
        {
            using (var rsa = new RSACryptoServiceProvider())
            {
                rsa.PersistKeyInCsp = false;
                rsa.FromXmlString(publicKey);
                return rsa.VerifyData(Payload(device, pin), CryptoConfig.MapNameToOID("SHA256"), Convert.FromBase64String(proof));
            }
        }
        catch (Exception ex) when (ex is CryptographicException || ex is FormatException || ex is ArgumentException) { return false; }
    }
}
