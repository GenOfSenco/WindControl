using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace WindControl;

internal sealed class CloudEntry
{
    public string Id { get; set; }
    public string Name { get; set; }
    public string Folder { get; set; }
    public string Owner { get; set; }
    public string Hash { get; set; }
    public bool CanDelete { get; set; }
    public long Size { get; set; }
}

internal sealed class PersonalCloud
{
    internal const long Limit = 5L * 1024 * 1024 * 1024;
    internal const long ServerLimit = 100L * 1024 * 1024 * 1024;
    private readonly string root;
    private readonly string legacy;
    private readonly long limit;
    private readonly PoolQuota pool;
    private readonly ConcurrentDictionary<string, Space> spaces = new ConcurrentDictionary<string, Space>();

    internal PersonalCloud(string root, long limit = Limit, long total = 0, string legacy = null)
    {
        this.root = root;
        this.limit = limit;
        this.legacy = legacy;
        if (total > 0) pool = new PoolQuota(root, total);
    }

    internal void Serve(string device, RelayHello operation, Stream stream, string owner = null, string room = null)
    {
        var space = spaces.GetOrAdd(device, id => new Space(Path.Combine(root, id), limit, pool, legacy == null ? null : Path.Combine(legacy, id)));
        try { space.Execute(operation, stream, owner, room); }
        catch (UnauthorizedAccessException) { ReplyWith(stream, "storage"); }
        catch (IOException ex) when (!(ex is EndOfStreamException) && ex.InnerException == null) { ReplyWith(stream, "storage"); }
    }

    private static void ReplyWith(Stream stream, string status) => Wire.Write(stream, new Reply { Status = status });

    private sealed class PoolQuota
    {
        private readonly object gate = new object();
        private readonly string root;
        private readonly long ceiling;
        private long allocated = -1;

        internal PoolQuota(string root, long ceiling) { this.root = root; this.ceiling = ceiling; }

        private void Load()
        {
            if (allocated >= 0) return;
            allocated = !Directory.Exists(root) ? 0 : Directory.EnumerateDirectories(root)
                .SelectMany(directory => Directory.EnumerateDirectories(directory))
                .Where(directory => Wire.IsId(Path.GetFileName(directory)) || directory.EndsWith(".upload", StringComparison.Ordinal))
                .Sum(directory =>
                {
                    string metadata = Path.Combine(directory, "entry.json");
                    return File.Exists(metadata) ? Math.Max(0, Storage.Load<CloudEntry>(metadata)?.Size ?? 0) : 0;
                });
        }

        internal long Available { get { lock (gate) { Load(); return Math.Max(0, ceiling - allocated); } } }

        internal bool Take(long size)
        {
            lock (gate)
            {
                Load();
                if (size > ceiling - allocated) return false;
                allocated += size;
                return true;
            }
        }

        internal void Return(long size) { lock (gate) { Load(); allocated = Math.Max(0, allocated - size); } }
    }

    private sealed class Space
    {
        private readonly object gate = new object();
        private readonly string path;
        private readonly string legacy;
        private readonly PoolQuota pool;
        private readonly long limit;
        private readonly SortedDictionary<string, CloudEntry> files = new SortedDictionary<string, CloudEntry>(StringComparer.Ordinal);
        private readonly Dictionary<string, CloudEntry> partial = new Dictionary<string, CloudEntry>(StringComparer.Ordinal);
        private readonly HashSet<string> uploading = new HashSet<string>(StringComparer.Ordinal);
        private readonly Dictionary<string, string> legacyFiles = new Dictionary<string, string>(StringComparer.Ordinal);
        private readonly HashSet<string> folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private long used, reserved;
        private DateTime cleanupAt;

        internal Space(string path, long limit, PoolQuota pool, string legacy)
        { this.path = path; this.limit = limit; this.pool = pool; this.legacy = legacy; }

        private void Load()
        {
            if (loaded) return;
            Directory.CreateDirectory(path);
            foreach (string marker in Directory.EnumerateFiles(path, "*.folder"))
            {
                string folder = Storage.Load<string>(marker);
                if (!string.IsNullOrEmpty(folder) && ValidFolder(folder)) folders.Add(folder);
            }
            foreach (var directory in Directory.EnumerateDirectories(path))
            {
                string id = Path.GetFileName(directory);
                if (!Wire.IsId(id))
                {
                    string partialId = Path.GetFileNameWithoutExtension(id);
                    if (Wire.IsId(partialId) && id.EndsWith(".upload", StringComparison.Ordinal)) RecoverUpload(directory, partialId);
                    if (Wire.IsId(partialId) && id.EndsWith(".deleted", StringComparison.Ordinal)) Remove(directory);
                    continue;
                }
                if (!File.Exists(Path.Combine(directory, "entry.json")) || !File.Exists(Path.Combine(directory, "data"))) continue;
                var entry = Storage.Load<CloudEntry>(Path.Combine(directory, "entry.json"));
                if (entry?.Id != id || !ValidName(entry.Name) || !ValidFolder(entry.Folder) ||
                    new FileInfo(Path.Combine(directory, "data")).Length != entry.Size)
                    throw new InvalidDataException("Запись облака повреждена.");
                used += entry.Size;
                files.Add(id, entry);
            }
            if (legacy != null && Directory.Exists(legacy))
                foreach (string directory in Directory.EnumerateDirectories(legacy))
                {
                    string id = Path.GetFileName(directory);
                    string metadata = Path.Combine(directory, "entry.json");
                    var data = new FileInfo(Path.Combine(directory, "data"));
                    if (!Wire.IsId(id) || files.ContainsKey(id) || !File.Exists(metadata) || !data.Exists) continue;
                    var entry = Storage.Load<CloudEntry>(metadata);
                    if (entry?.Id != id || !ValidName(entry.Name) || !ValidFolder(entry.Folder) || data.Length != entry.Size) continue;
                    files.Add(id, entry);
                    legacyFiles.Add(id, directory);
                    used += entry.Size;
                }
            loaded = true;
        }

        private void RecoverUpload(string directory, string id)
        {
            string metadata = Path.Combine(directory, "entry.json");
            if (File.Exists(metadata) && DateTime.UtcNow - File.GetLastWriteTimeUtc(metadata) < TimeSpan.FromDays(3))
            {
                try
                {
                    var item = Storage.Load<CloudEntry>(metadata);
                    if (item?.Id == id && Wire.IsHash(item.Hash) && ValidName(item.Name) && ValidFolder(item.Folder) &&
                        item.Size >= 0 && item.Size <= limit - reserved)
                    {
                        partial.Add(id, item);
                        reserved += item.Size;
                        return;
                    }
                }
                catch (Exception ex) when (ex is IOException || ex is ArgumentException || ex is InvalidOperationException) { }
            }
            try
            {
                var stale = File.Exists(metadata) ? Storage.Load<CloudEntry>(metadata) : null;
                if (stale?.Size > 0) pool?.Return(stale.Size);
            }
            catch (Exception ex) when (ex is IOException || ex is ArgumentException || ex is InvalidOperationException) { }
            Remove(directory);
        }

        private bool loaded;

        internal void Execute(RelayHello operation, Stream stream, string owner, string room)
        {
            if (!ValidFolder(operation.Folder)) { ReplyWith(stream, "invalid-folder"); return; }
            lock (gate) Load();
            switch (operation.Action)
            {
                case "cloud-list":
                    Reply page;
                    lock (gate)
                    {
                        string folder = operation.Folder ?? "";
                        var entries = files.Values.Where(file => string.Equals(file.Folder ?? "", folder, StringComparison.OrdinalIgnoreCase) &&
                            string.CompareOrdinal(file.Id, operation.After) > 0).Take(25).ToArray();
                        string prefix = folder.Length == 0 ? "" : folder + "/";
                        var children = operation.After != null ? Array.Empty<string>() : files.Values.Select(file => file.Folder ?? "").Concat(folders)
                            .Where(path => path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && path.Length > prefix.Length)
                            .Select(path => path.Substring(prefix.Length).Split('/')[0]).Distinct(StringComparer.OrdinalIgnoreCase)
                            .Where(name => string.Compare(name, operation.FolderAfter, StringComparison.OrdinalIgnoreCase) > 0)
                            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase).Take(49).ToArray();
                        page = new Reply { Status = "ok", Files = entries.Take(24).Select(entry => Visible(entry, owner)).ToArray(), Offset = used, Limit = limit,
                            Available = Math.Min(Math.Min(Math.Max(0, limit - used - reserved), pool?.Available ?? long.MaxValue), FreeDisk()),
                            After = entries.Length > 24 ? entries[23].Id : null, Folders = children.Take(48).ToArray(),
                            FolderAfter = children.Length > 48 ? children[47] : null, Scope = room };
                    }
                    Wire.Write(stream, page);
                    return;
                case "cloud-put":
                    Upload(operation, stream, owner);
                    return;
                case "cloud-get":
                    Download(operation.Target, operation.Offset, stream, owner);
                    return;
                case "cloud-delete":
                    Delete(operation.Target, stream, owner);
                    return;
                case "cloud-mkdir":
                    if (string.IsNullOrEmpty(operation.Folder)) { ReplyWith(stream, "invalid-folder"); return; }
                    lock (gate)
                    {
                        string marker = Path.Combine(path, Wire.HashText(operation.Folder.ToUpperInvariant()).Substring(0, 24) + ".folder");
                        Storage.Save(marker, operation.Folder, true);
                        folders.Add(operation.Folder);
                    }
                    ReplyWith(stream, "ok");
                    return;
            }
        }

        private static CloudEntry Visible(CloudEntry entry, string owner) => new CloudEntry
        { Id = entry.Id, Name = entry.Name, Size = entry.Size, Folder = entry.Folder, Hash = entry.Hash,
            CanDelete = owner == null || entry.Owner == owner };

        private static bool Same(CloudEntry actual, CloudEntry proposed) => actual.Size == proposed.Size &&
            actual.Name == proposed.Name && actual.Folder == proposed.Folder && actual.Owner == proposed.Owner &&
            string.Equals(actual.Hash, proposed.Hash, StringComparison.OrdinalIgnoreCase);

        private void Upload(RelayHello operation, Stream stream, string owner)
        {
            long size = operation.Size;
            bool resumable = Wire.IsHash(operation.Hash);
            if (!ValidName(operation.Name) || size < 0 || !Wire.IsId(operation.Target) || operation.Hash != null && !resumable)
            { ReplyWith(stream, "invalid"); return; }
            string id = operation.Target;
            string temporary = Path.Combine(path, id + ".upload");
            string target = Path.Combine(path, id);
            var entry = new CloudEntry { Id = id, Name = operation.Name, Size = size, Folder = operation.Folder,
                Owner = owner, Hash = operation.Hash };
            string issue = null;
            lock (gate)
            {
                RemoveExpiredUploads();
                if (files.TryGetValue(id, out var saved)) issue = Same(saved, entry) ? "saved" : "conflict";
                else if (uploading.Contains(id)) issue = "busy";
                else if (partial.TryGetValue(id, out var waiting))
                {
                    if (!Same(waiting, entry)) issue = "conflict";
                }
                else if (size > limit - used - reserved || size > FreeDisk() || pool?.Take(size) == false) issue = "quota";
                else
                {
                    try
                    {
                        Directory.CreateDirectory(temporary);
                        if (resumable)
                        {
                            Storage.Save(Path.Combine(temporary, "entry.json"), entry, true);
                            partial.Add(id, entry);
                        }
                        reserved += size;
                    }
                    catch { pool?.Return(size); throw; }
                }
                if (issue == null) uploading.Add(id);
            }
            if (issue != null) { ReplyWith(stream, issue); return; }
            bool discard = !resumable;
            bool committed = false;
            try
            {
                using (var file = new FileStream(Path.Combine(temporary, "data"), resumable ? FileMode.OpenOrCreate : FileMode.CreateNew, FileAccess.ReadWrite,
                    FileShare.None, Wire.BufferSize, FileOptions.SequentialScan))
                {
                    if (file.Length > size) file.SetLength(0);
                    long offset = file.Length;
                    file.Position = offset;
                    Wire.Write(stream, new Reply { Status = "upload", Offset = offset });
                    Wire.Copy(stream, file, size - offset);
                    file.Flush(true);
                    if (resumable)
                    {
                        file.Position = 0;
                        using (var hash = SHA256.Create())
                            if (!string.Equals(Wire.Hex(hash.ComputeHash(file)), entry.Hash, StringComparison.OrdinalIgnoreCase))
                            { discard = true; ReplyWith(stream, "checksum"); return; }
                    }
                }
                if (!resumable) Storage.Save(Path.Combine(temporary, "entry.json"), entry);
                lock (gate)
                {
                    Directory.Move(temporary, target);
                    files.Add(id, entry);
                    used += size;
                    committed = true;
                }
                discard = true;
                ReplyWith(stream, "saved");
            }
            finally
            {
                lock (gate)
                {
                    uploading.Remove(id);
                    if (discard)
                    {
                        partial.Remove(id);
                        reserved -= size;
                        if (!committed) pool?.Return(size);
                        if (Directory.Exists(temporary)) Remove(temporary);
                    }
                }
            }
        }

        private void RemoveExpiredUploads()
        {
            DateTime now = DateTime.UtcNow;
            if (now < cleanupAt) return;
            cleanupAt = now.AddMinutes(1);
            foreach (var item in partial.ToArray())
            {
                if (uploading.Contains(item.Key)) continue;
                string directory = Path.Combine(path, item.Key + ".upload");
                if (now - File.GetLastWriteTimeUtc(Path.Combine(directory, "entry.json")) < TimeSpan.FromDays(3)) continue;
                Remove(directory);
                pool?.Return(item.Value.Size);
                partial.Remove(item.Key);
                reserved -= item.Value.Size;
            }
        }

        private long FreeDisk()
        {
            try { return new DriveInfo(Path.GetPathRoot(Path.GetFullPath(path))).AvailableFreeSpace; }
            catch (Exception ex) when (ex is IOException || ex is ArgumentException || ex is UnauthorizedAccessException) { return long.MaxValue; }
        }

        private void Download(string id, long requestedOffset, Stream stream, string owner)
        {
            FileStream data = null;
            CloudEntry entry = null;
            lock (gate)
                if (Wire.IsId(id) && files.TryGetValue(id, out entry))
                    data = new FileStream(Path.Combine(legacyFiles.TryGetValue(id, out var old) ? old : Path.Combine(path, id), "data"), FileMode.Open, FileAccess.Read,
                        FileShare.Read | FileShare.Delete, Wire.BufferSize, FileOptions.SequentialScan);
            if (data == null) { ReplyWith(stream, "missing"); return; }
            using (data)
            {
                long offset = Wire.IsHash(entry.Hash) && requestedOffset >= 0 && requestedOffset <= entry.Size ? requestedOffset : 0;
                data.Position = offset;
                Wire.Write(stream, new Reply { Status = "ok", Files = new[] { Visible(entry, owner) }, Offset = offset });
                Wire.Copy(data, stream, entry.Size - offset);
            }
        }

        private void Delete(string id, Stream stream, string owner)
        {
            string deleted = null;
            lock (gate)
                if (Wire.IsId(id) && files.TryGetValue(id, out var entry) && (owner == null || owner == entry.Owner))
                {
                    bool legacy = legacyFiles.TryGetValue(id, out string old);
                    string original = legacy ? old : Path.Combine(path, id);
                    deleted = original + ".deleted";
                    Directory.Move(original, deleted);
                    files.Remove(id);
                    legacyFiles.Remove(id);
                    used -= entry.Size;
                    if (!legacy) pool?.Return(entry.Size);
                }
            if (deleted != null) Remove(deleted);
            ReplyWith(stream, deleted == null ? "missing" : "ok");
        }

        private static bool ValidName(string name) => !string.IsNullOrWhiteSpace(name) && name.Length <= 255 &&
            name != "." && name != ".." && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 && name == Path.GetFileName(name);

        private static bool ValidFolder(string path) => string.IsNullOrEmpty(path) || path.Length <= 240 &&
            path.Split('/').Length <= 12 && path.Split('/').All(name => ValidName(name) && !name.EndsWith(".") && name.Trim() == name);

        private static void Remove(string directory)
        {
            foreach (string file in Directory.EnumerateFiles(directory)) File.Delete(file);
            Directory.Delete(directory);
        }
    }
}

internal sealed class OwnerIntake
{
    internal const long Limit = 1024L * 1024 * 1024;
    private readonly string root;
    private readonly ConcurrentDictionary<string, Ledger> accounts = new ConcurrentDictionary<string, Ledger>();

    internal OwnerIntake(string root) { this.root = root; }

    internal string Reserve(string sender, string recipient, Offer offer)
    {
        var account = accounts.GetOrAdd(sender, id => new Ledger(Path.Combine(root, id + ".log")));
        long bytes = offer.Kind == "file" ? offer.Size : Encoding.UTF8.GetByteCount(offer.Text ?? "");
        return account.Reserve(offer.Id, bytes, Wire.HashText(recipient + Wire.Json(offer)));
    }

    private sealed class Ledger
    {
        private readonly string path;
        private readonly Dictionary<string, string> offers = new Dictionary<string, string>(StringComparer.Ordinal);
        private readonly object gate = new object();
        private bool loaded;
        private long used;
        internal Ledger(string path) { this.path = path; }

        internal string Reserve(string id, long bytes, string stamp)
        {
            lock (gate)
            {
                if (!loaded)
                {
                    if (File.Exists(path))
                        foreach (var line in File.ReadLines(path))
                        {
                            var parts = line.Split(' ');
                            if (parts.Length != 3 || !Wire.IsId(parts[0]) || !Wire.IsHash(parts[2]) ||
                                !long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out long size) || size > Limit)
                                continue;
                            if (!offers.ContainsKey(parts[0])) { offers.Add(parts[0], parts[2]); used += size; }
                        }
                    loaded = true;
                }
                if (offers.TryGetValue(id, out var known)) return known == stamp ? "ok" : "conflict";
                if (bytes > Limit - used) return "quota";
                if (bytes == 0) return "ok";
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                using (var file = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read))
                {
                    var row = Encoding.ASCII.GetBytes("\n" + id + " " + bytes.ToString(CultureInfo.InvariantCulture) + " " + stamp + "\n");
                    file.Write(row, 0, row.Length);
                    file.Flush(true);
                }
                offers.Add(id, stamp);
                used += bytes;
                return "ok";
            }
        }
    }
}
