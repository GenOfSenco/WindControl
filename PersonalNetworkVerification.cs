using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Authentication;

namespace WindControl;

internal static class PersonalNetworkVerification
{
    internal static int Run(string root)
    {
        Directory.CreateDirectory(root);
        using var report = new StreamWriter(Path.Combine(root, "personal-network-test.txt")) { AutoFlush = true };
        try
        {
            using var identity = new HostIdentity(Path.Combine(root, "host"));
            using var host = new HostRelay(identity, IPAddress.Loopback, 0, personal: true);
            var local = identity.LocalClient(host.Port);
            host.ApproveLocal(local, owner: true);
            using var owner = new Portable(local);
            Check(owner.Command(new RelayHello { Action = "admin-view" }).Contacts.Single().Server, "Owner is not the local network node.");
            Check(owner.Command(new RelayHello { Action = "admin-server-control", Value = "on" }).Status == "unsupported",
                "The personal node allowed unattended desktop access.");

            var code = PersonalNetwork.Encode(new PersonalNetwork.Invitation { Host = "127.0.0.1", Port = host.Port,
                Name = "Lab node", Certificate = identity.CertificateHash(), Token = host.IssueInvitation() });
            var decoded = PersonalNetwork.Decode(code);
            Check(decoded.Port == host.Port && decoded.Certificate == identity.CertificateHash(), "Invite URL did not round-trip.");
            var profile = Guest(host.Port, decoded.Certificate, decoded.Token);
            using var guest = new Portable(profile);
            using var copiedCode = new Portable(Guest(host.Port, decoded.Certificate, decoded.Token));
            using var sharedSeed = new Portable(Guest(host.Port, decoded.Certificate, identity.Enrollment));
            Check(Listen(sharedSeed, identity.Enrollment) == "denied", "The host's private enrollment seed admitted a new device.");
            Check(Listen(guest, decoded.Token) == "pending" && Listen(copiedCode, decoded.Token) == "denied",
                "The same invitation was accepted for a second device.");
            Check(guest.Command(new RelayHello { Action = "cloud-list" }).Status == "denied", "A pending device opened storage.");
            Check(owner.Command(new RelayHello { Action = "admin-approve", Target = profile.Id }).Status == "ok", "Owner approval failed.");
            Check(guest.Command(new RelayHello { Action = "admin-view" }).Status == "denied", "A guest received admin rights.");
            Check(guest.Command(new RelayHello { Action = "directory" }).Contacts.Single(item => item.Id == local.Id).Admin,
                "A guest cannot discover the host as owner.");
            Check(Listen(copiedCode, decoded.Token) == "denied", "An approved code was reusable.");

            string cancelled = host.IssueInvitation();
            var unapproved = Guest(host.Port, decoded.Certificate, cancelled);
            using var pending = new Portable(unapproved);
            Check(Listen(pending, cancelled) == "pending", "A second invite did not work.");
            host.RevokeInvitations();
            Check(Listen(pending, cancelled) == "denied" &&
                owner.Command(new RelayHello { Action = "admin-approve", Target = unapproved.Id }).Status == "not-found",
                "Revocation left a pending invitation accessible.");
            Check(owner.Command(new RelayHello { Action = "admin-revoke", Target = profile.Id }).Status == "ok" &&
                guest.Command(new RelayHello { Action = "directory" }).Status == "denied", "Revocation left a guest authenticated.");

            using var other = new Portable(Guest(host.Port, Wire.NewToken(), host.IssueInvitation()));
            try
            {
                other.Command(new RelayHello { Action = "directory" });
                throw new InvalidOperationException("A forged certificate pin was accepted.");
            }
            catch (AuthenticationException) { }
            report.WriteLine("PASS: certificate pin, owner bootstrap, single-use enrollment, approval and revocation, guest privileges, consent-only policy.");
            return 0;
        }
        catch (Exception ex) { report.WriteLine(ex); return 1; }
    }

    private static PortableProfile Guest(int port, string certificate, string token)
    {
        var profile = new PortableProfile { Host = "127.0.0.1", Port = port, Certificate = certificate,
            Enrollment = token, Contacts = Array.Empty<PortableContact>() };
        profile.InitializeAccount(null, "Guest");
        return profile;
    }

    private static string Listen(Portable portable, string enrollment) =>
        portable.Command(new RelayHello { Action = "listen", Enrollment = enrollment, Name = "Guest" }).Status;

    private static void Check(bool success, string reason)
    {
        if (!success) throw new InvalidOperationException(reason);
    }
}
