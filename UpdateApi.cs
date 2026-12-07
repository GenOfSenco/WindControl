using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace WindControl;

internal static class UpdateApi
{
    public static int Command(string profilePath, string binary, string privateKey, string apply, string report, string query = null, string value = null)
    {
        if (string.IsNullOrEmpty(report)) return 2;
        try
        {
            var profile = Storage.Load<PortableProfile>(profilePath ?? throw new ArgumentException("Укажите --profile для одобренного устройства."));
            using (var transport = new Portable(profile))
            {
                Reply response;
                if (binary == null) response = query == null ? Status(transport) : transport.Command(new RelayHello { Action = query, Value = value });
                else
                {
                    var key = File.ReadAllText(privateKey ?? throw new ArgumentException("Укажите --key."));
                    var release = Releases.Sign(binary, key, apply);
                    Releases.Verify(release, profile.UpdateKey);
                    var running = Status(transport);
                    if (Version.TryParse(running.Version, out var current) && current >= new Version(0, 1, 3))
                    {
                        var claim = transport.ClaimOwner(key);
                        if (claim.Status != "ok") throw new UnauthorizedAccessException("Роль владельца отклонена · " + claim.Status);
                    }
                    response = Publish(transport, binary, release);
                }
                Storage.Save(report, response, true);
                return response.Status == "ok" || response.Status == "published" ? 0 : 1;
            }
        }
        catch (Exception ex) { Storage.Save(report, new Reply { Status = "error", Note = ex.GetBaseException().Message }, true); return 1; }
    }

    internal static int Claim(string profilePath, string privateKey, string serverControl, string report)
    {
        if (string.IsNullOrEmpty(report)) return 2;
        try
        {
            var profile = Storage.Load<PortableProfile>(profilePath);
            using (var transport = new Portable(profile))
            {
                var result = transport.ClaimOwner(File.ReadAllText(privateKey));
                if (result.Status == "ok" && serverControl != null)
                    result = transport.Command(new RelayHello { Action = "admin-server-control", Value = serverControl });
                Storage.Save(report, result, true);
                return result.Status == "ok" ? 0 : 1;
            }
        }
        catch (Exception ex) { Storage.Save(report, new Reply { Status = "error", Note = ex.GetBaseException().Message }, true); return 1; }
    }

    internal static int FleetStatus(string profilePath, string report)
    {
        if (string.IsNullOrEmpty(report)) return 2;
        try
        {
            using (var transport = new Portable(Storage.Load<PortableProfile>(profilePath)))
            {
                var server = Status(transport);
                var contacts = new List<PortableContact>();
                string after = null;
                bool admin = false, unattended = false;
                do
                {
                    var page = transport.Command(new RelayHello { Action = "admin-view", After = after });
                    if (page.Status != "ok") throw new UnauthorizedAccessException("Данные сети доступны владельцу.");
                    admin = page.Admin;
                    unattended = page.Unattended;
                    contacts.AddRange(page.Contacts);
                    if (page.After != null && string.CompareOrdinal(page.After, after) <= 0) throw new IOException("Список устройств повреждён.");
                    after = page.After;
                } while (after != null);

                var results = new string[contacts.Count];
                Parallel.For(0, contacts.Count, new ParallelOptions { MaxDegreeOfParallelism = 4 }, index =>
                {
                    var contact = contacts[index];
                    if (!contact.Online || contact.Pending || contact.Admin) return;
                    try
                    {
                        transport.Connect(new Peer { Id = contact.Id }, 2500, stream =>
                        {
                            Wire.Write(stream, new Request { Action = "ping", Target = contact.Id });
                            var reply = Wire.Read<Reply>(stream);
                            if (reply.Status == "ok" && reply.Peer == contact.Id) results[index] = reply.Version;
                        });
                    }
                    catch (Exception ex) when (ex is IOException || ex is ArgumentException || ex is InvalidOperationException ||
                        ex is AggregateException || ex is System.Net.Sockets.SocketException || ex is System.Security.Authentication.AuthenticationException) { }
                });
                Storage.Save(report, new { Status = "ok", Server = server.Version, Published = server.PublishedVersion, Admin = admin,
                    ServerUnattended = unattended, Devices = contacts.Select((peer, index) => new
                    { peer.Name, peer.Online, peer.Pending, peer.Admin, peer.Server, Version = results[index] ?? peer.Version }).ToArray() }, true);
                return 0;
            }
        }
        catch (Exception ex) { Storage.Save(report, new Reply { Status = "error", Note = ex.GetBaseException().Message }, true); return 1; }
    }

    internal static Reply Status(Portable transport)
    {
        Reply answer = null;
        var target = new Peer { Id = Portable.UpdatePeer, Online = true };
        transport.Connect(target, 6000, network =>
        {
            Wire.Write(network, new Request { Action = "update-status", Target = target.Id });
            answer = Wire.Read<Reply>(network);
        });
        return answer;
    }

    internal static Reply Publish(Portable transport, string binary, Release release)
    {
        Reply answer = null;
        var target = new Peer { Id = Portable.UpdatePeer, Online = true };
        transport.Connect(target, 60_000, network =>
        {
            Wire.Write(network, new Request { Action = "publish-update", Target = target.Id, Release = release });
            answer = Wire.Read<Reply>(network);
            if (answer.Status != "upload") return;
            using (var file = File.OpenRead(binary)) Wire.Copy(file, network, release.Size);
            answer = Wire.Read<Reply>(network);
        });
        return answer;
    }
}
