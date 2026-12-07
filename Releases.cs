using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace WindControl;

internal sealed class Release
{
    public string Version { get; set; }
    public long Size { get; set; }
    public string Sha256 { get; set; }
    public string Signature { get; set; }
    public string Apply { get; set; }
}

internal sealed class ReleaseTrust
{
    public string Peer { get; set; }
    public string PublicKey { get; set; }
}

internal sealed class ReleaseState
{
    public Release Active { get; set; }
    public Release Previous { get; set; }
    public string Rejected { get; set; }
    public string Notice { get; set; }
}

internal static class Releases
{
    public static Version VersionNumber => Assembly.GetExecutingAssembly().GetName().Version;
    private const long PackageMaximum = 32 * 1024 * 1024;
    private static string DirectoryFor(string root) => Path.Combine(root, "updates");
    private static string StatePath(string root) => Path.Combine(DirectoryFor(root), "state.json");
    private static string StagedPath(string root) => Path.Combine(DirectoryFor(root), "staged.json");
    public static string Configuration(string root) => Path.Combine(root, "update-source.json");
    private static string Package(string directory, Release release) => Path.Combine(directory, "WindControl-" + release.Version + ".exe");

    private static bool Valid(Release release) => release != null && Version.TryParse(release.Version, out var version) &&
        version.ToString(4) == release.Version && release.Size > 0 && release.Size <= PackageMaximum && Wire.IsHash(release.Sha256) &&
        (release.Apply == null || release.Apply == "clients" || release.Apply == "both");

    private static byte[] SignedBytes(Release release) => Encoding.UTF8.GetBytes((release.Apply == null ? "WindControl-Release-v1\n" : "WindControl-Release-v2\n") +
        release.Version + "\n" + release.Size.ToString(System.Globalization.CultureInfo.InvariantCulture) + "\n" + release.Sha256.ToUpperInvariant() +
        (release.Apply == null ? "" : "\n" + release.Apply));

    internal static Release Sign(string binary, string privateKey, string apply = null)
    {
        using (var file = File.OpenRead(binary))
        using (var sha = SHA256.Create())
        using (var key = new RSACryptoServiceProvider(new CspParameters(24)) { PersistKeyInCsp = false })
        {
            var release = new Release { Version = AssemblyName.GetAssemblyName(binary).Version.ToString(4), Size = file.Length, Sha256 = Wire.Hex(sha.ComputeHash(file)), Apply = apply };
            if (!Valid(release)) throw new InvalidDataException("Некорректный пакет.");
            key.FromXmlString(privateKey);
            if (key.KeySize < 3072) throw new CryptographicException("Для выпуска требуется ключ RSA не менее 3072 бит.");
            release.Signature = Convert.ToBase64String(key.SignData(SignedBytes(release), CryptoConfig.MapNameToOID("SHA256")));
            return release;
        }
    }

    internal static void Verify(Release release, string publicKey)
    {
        if (!Valid(release) || string.IsNullOrEmpty(release.Signature)) throw new InvalidDataException("Некорректное описание выпуска.");
        using (var key = new RSACryptoServiceProvider(new CspParameters(24)) { PersistKeyInCsp = false })
        {
            key.FromXmlString(publicKey);
            if (key.KeySize < 3072 || !key.PublicOnly || !key.VerifyData(SignedBytes(release), CryptoConfig.MapNameToOID("SHA256"), Convert.FromBase64String(release.Signature)))
                throw new CryptographicException("Подпись выпуска не подтверждена.");
        }
    }

    internal static void VerifyFile(string path, Release release)
    {
        using (var file = File.OpenRead(path))
        using (var sha = SHA256.Create())
        {
            if (file.Length != release.Size || !string.Equals(Wire.Hex(sha.ComputeHash(file)), release.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new CryptographicException("Хеш файла обновления не совпал.");
        }
        if (AssemblyName.GetAssemblyName(path).Version.ToString(4) != release.Version)
            throw new InvalidDataException("Версия сборки отличается от подписанного манифеста.");
    }

    public static void Serve(string directory, Request request, Stream network)
    {
        var path = directory == null ? null : Path.Combine(directory, "manifest.json");
        var release = path != null && File.Exists(path) ? Storage.Load<Release>(path) : null;
        if (!Valid(release) || (request.Action == "release" && request.Version != release.Version))
        {
            Wire.Write(network, new Reply { Status = "missing" });
            return;
        }
        if (request.Action == "manifest") { Wire.Write(network, new Reply { Status = "ok", Release = release }); return; }

        using (var package = new FileStream(Package(directory, release), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            if (package.Length != release.Size) { Wire.Write(network, new Reply { Status = "missing" }); return; }
            Wire.Write(network, new Reply { Status = "ok", Release = release });
            Wire.Copy(package, network, release.Size);
        }
    }

    internal static Release Published(string directory)
    {
        var path = Path.Combine(directory, "manifest.json");
        return File.Exists(path) ? Storage.Load<Release>(path) : null;
    }

    internal static Release Staged(string root) => File.Exists(StagedPath(root)) ? Storage.Load<Release>(StagedPath(root)) : null;

    internal static void ReceivePublication(string directory, string root, string publicKey, Release release, Stream network)
    {
        try { Verify(release, publicKey); }
        catch (Exception ex) when (ex is IOException || ex is CryptographicException || ex is FormatException || ex is ArgumentException || ex is System.Xml.XmlException)
        { Wire.Write(network, new Reply { Status = "bad-signature" }); return; }

        var previous = Published(directory);
        if (previous != null && Valid(previous))
        {
            int order = Version.Parse(release.Version).CompareTo(Version.Parse(previous.Version));
            if (order < 0 || (order == 0 && !string.Equals(release.Signature, previous.Signature, StringComparison.Ordinal)))
            { Wire.Write(network, new Reply { Status = "version-conflict", PublishedVersion = previous.Version }); return; }
        }

        string target = Package(directory, release);
        if (!File.Exists(target))
        {
            string temp = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                Wire.Write(network, new Reply { Status = "upload" });
                using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    Wire.Copy(network, file, release.Size);
                    file.Flush(true);
                }
                VerifyFile(temp, release);
                if (!string.Equals(AssemblyName.GetAssemblyName(temp).Name, "WindControl", StringComparison.Ordinal))
                    throw new InvalidDataException("Пакет должен содержать приложение WindControl.");
                File.Move(temp, target);
            }
            catch (Exception ex) when (ex is CryptographicException || ex is BadImageFormatException || ex is InvalidDataException)
            { Wire.Write(network, new Reply { Status = "invalid-package" }); return; }
            finally { Storage.TryDelete(temp); }
        }
        else
        {
            try
            {
                VerifyFile(target, release);
                if (AssemblyName.GetAssemblyName(target).Name != "WindControl") throw new InvalidDataException();
            }
            catch (Exception ex) when (ex is IOException || ex is CryptographicException || ex is BadImageFormatException)
            { Wire.Write(network, new Reply { Status = "version-conflict" }); return; }
        }

        Storage.Save(Path.Combine(directory, "manifest.json"), release, true);
        if (release.Apply == "both" && Version.Parse(release.Version) > VersionNumber && State(root).Rejected != release.Version)
        {
            Directory.CreateDirectory(DirectoryFor(root));
            string installed = Package(DirectoryFor(root), release);
            if (!File.Exists(installed)) File.Copy(target, installed);
            VerifyFile(installed, release);
            Storage.Save(StagedPath(root), release, true);
        }
        Wire.Write(network, new Reply { Status = "published", Version = VersionNumber.ToString(), PublishedVersion = release.Version });
    }

    public static bool Stage(string root, Node node, NetworkView snapshot)
    {
        var trust = Storage.Load<ReleaseTrust>(Configuration(root));
        var origin = snapshot.Peers.SingleOrDefault(peer => peer.Id == trust.Peer);
        if (origin == null) throw new IOException("Узел обновлений сейчас недоступен.");
        Release release = null;
        node.WithPeer(snapshot.Self, origin, 5000, network =>
        {
            Wire.Write(network, new Request { Action = "manifest", Target = origin.Id });
            var reply = Wire.Read<Reply>(network);
            if (reply.Status != "ok") throw new IOException("Узел пока не опубликовал выпуск.");
            release = reply.Release;
        });
        Verify(release, trust.PublicKey);
        var state = State(root);
        var candidate = Version.Parse(release.Version);
        if (candidate <= VersionNumber || state.Rejected == release.Version) return false;
        if (state.Active != null && Valid(state.Active) && candidate <= Version.Parse(state.Active.Version)) return false;

        string directory = DirectoryFor(root);
        Directory.CreateDirectory(directory);
        string target = Package(directory, release);
        string temp = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            if (File.Exists(target))
            {
                try { VerifyFile(target, release); }
                catch (Exception ex) when (ex is IOException || ex is CryptographicException || ex is BadImageFormatException)
                { File.Delete(target); }
            }
            if (!File.Exists(target))
            {
                node.WithPeer(snapshot.Self, origin, 30_000, network =>
                {
                    Wire.Write(network, new Request { Action = "release", Target = origin.Id, Version = release.Version });
                    var reply = Wire.Read<Reply>(network);
                    if (reply.Status != "ok" || reply.Release?.Signature != release.Signature) throw new IOException("Выпуск изменился во время скачивания.");
                    using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        Wire.Copy(network, file, release.Size);
                        file.Flush(true);
                    }
                });
                VerifyFile(temp, release);
                File.Move(temp, target);
            }
            Storage.Save(StagedPath(root), release, true);
            return true;
        }
        finally { Storage.TryDelete(temp); }
    }

    internal static ReleaseState State(string root)
    {
        try { return File.Exists(StatePath(root)) ? Storage.Load<ReleaseState>(StatePath(root)) ?? new ReleaseState() : new ReleaseState(); }
        catch (Exception ex) when (ex is IOException || ex is ArgumentException || ex is InvalidOperationException || ex is UnauthorizedAccessException)
        { return new ReleaseState(); }
    }

    internal static bool LaunchSelected(string root, string publishDirectory, int checkSeconds = 12, string launcher = null,
        bool host = false, bool loopback = false, bool preferCurrent = false, bool background = false)
    {
        string stagedPath = StagedPath(root);
        var state = State(root);
        if (state.Active == null && !File.Exists(stagedPath)) return false;
        var trust = Storage.Load<ReleaseTrust>(Configuration(root));
        Release staged = null;
        if (File.Exists(stagedPath))
        {
            try { staged = Storage.Load<Release>(stagedPath); }
            catch (Exception ex) when (ex is IOException || ex is ArgumentException || ex is InvalidOperationException) { }
            Storage.TryDelete(stagedPath);
        }
        if (Valid(staged) && staged.Version != state.Rejected && Version.Parse(staged.Version) > VersionNumber &&
            (!Valid(state.Active) || Version.Parse(staged.Version) > Version.Parse(state.Active.Version)))
        {
            if (Probe(root, publishDirectory, staged, trust.PublicKey, checkSeconds, launcher, host, loopback, background))
            {
                state.Previous = state.Active;
                state.Active = staged;
                state.Notice = "Установлена версия " + staged.Version;
                SaveState(root, state);
                CleanPackages(root, state);
                return true;
            }
            state.Rejected = staged.Version;
            state.Notice = "Версия " + staged.Version + " не запустилась · оставлена рабочая версия";
            SaveState(root, state);
        }
        if (preferCurrent && (!Valid(state.Active) || Version.Parse(state.Active.Version) <= VersionNumber))
        {
            return false;
        }
        if (Valid(state.Active) && Probe(root, publishDirectory, state.Active, trust.PublicKey, checkSeconds, launcher, host, loopback, background))
        {
            return true;
        }
        if (state.Active != null)
        {
            state.Rejected = state.Active.Version;
            state.Notice = "Восстановлена предыдущая версия";
            state.Active = state.Previous;
            state.Previous = null;
            SaveState(root, state);
            if (Valid(state.Active) && (!preferCurrent || Version.Parse(state.Active.Version) > VersionNumber) &&
                Probe(root, publishDirectory, state.Active, trust.PublicKey, checkSeconds, launcher, host, loopback, background))
            {
                return true;
            }
            state.Active = null;
            SaveState(root, state);
        }
        return false;
    }

    private static void SaveState(string root, ReleaseState state) => Storage.Save(StatePath(root), state, true);

    internal static void Rollback(string root)
    {
        var state = State(root);
        if (state.Active == null) return;
        state.Rejected = state.Active.Version;
        state.Active = state.Previous;
        state.Previous = null;
        state.Notice = "Выполнен ручной откат к предыдущей версии";
        SaveState(root, state);
        Storage.TryDelete(StagedPath(root));
    }

    private static void CleanPackages(string root, ReleaseState state)
    {
        foreach (string exe in Directory.EnumerateFiles(DirectoryFor(root), "WindControl-*.exe"))
        {
            if (exe != Package(DirectoryFor(root), state.Active) && (state.Previous == null || exe != Package(DirectoryFor(root), state.Previous)))
                Storage.TryDelete(exe);
        }
    }

    private static bool Probe(string root, string publishDirectory, Release release, string key, int duration, string launcher, bool host,
        bool loopback, bool background)
    {
        string ready = Path.Combine(DirectoryFor(root), Guid.NewGuid().ToString("N") + ".ready");
        try
        {
            string path = Package(DirectoryFor(root), release);
            Verify(release, key);
            // Hold the checked package open for read only until the executable is started.
            using (var pinned = File.OpenRead(path))
            {
                VerifyFile(path, release);
                string args = "--worker --root " + Program.Quote(root) + " --ready " + Program.Quote(ready);
                if (launcher != null) args += " --launcher " + Program.Quote(launcher);
                if (host) args += " --host";
                if (loopback) args += " --host-loopback";
                if (background) args += " --host-background";
                if (publishDirectory != null) args += " --releases " + Program.Quote(publishDirectory);
                using (var process = Process.Start(new ProcessStartInfo(path, args) { UseShellExecute = false,
                    WindowStyle = background ? ProcessWindowStyle.Hidden : ProcessWindowStyle.Normal, CreateNoWindow = background }))
                {
                    var elapsed = Stopwatch.StartNew();
                    int minimum = duration * 1000;
                    int limit = host ? Math.Max(minimum, 42_000) : 40_000;
                    long confirmedAt = -1;
                    while (elapsed.ElapsedMilliseconds <= limit)
                    {
                        if (process.WaitForExit(200)) return false;
                        if (confirmedAt < 0 && File.Exists(ready)) confirmedAt = elapsed.ElapsedMilliseconds;
                        if (confirmedAt >= 0 && (host
                            ? elapsed.ElapsedMilliseconds >= minimum && elapsed.ElapsedMilliseconds - confirmedAt >= 1000
                            : elapsed.ElapsedMilliseconds - confirmedAt >= 1800)) return true;
                    }
                    process.Kill();
                    process.WaitForExit(3000);
                    return false;
                }
            }
        }
        catch (Exception ex) when (ex is IOException || ex is CryptographicException || ex is ArgumentException ||
            ex is InvalidOperationException || ex is UnauthorizedAccessException || ex is System.ComponentModel.Win32Exception || ex is BadImageFormatException)
        { return false; }
        finally { Storage.TryDelete(ready); }
    }
}
