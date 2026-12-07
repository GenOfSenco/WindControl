using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;

namespace WindControl;

internal static class RecentShardFiles
{
    private static readonly Guid Downloads = new Guid("374DE290-123F-4565-9164-39C4925E467B");

    internal static string[] Read(Node node)
    {
        var now = DateTime.UtcNow;
        var drives = DriveInfo.GetDrives().Where(drive => drive.DriveType is DriveType.Fixed or DriveType.Removable)
            .Select(drive => drive.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var ranked = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        bool Local(string path) => !string.IsNullOrEmpty(path) && drives.Contains(Path.GetPathRoot(path));
        void Add(string path, DateTime activity, double weight)
        {
            try
            {
                if (!Local(path)) return;
                var file = new FileInfo(path);
                if (!file.Exists || (file.Attributes & (FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint)) != 0 ||
                    file.Name.StartsWith(".", StringComparison.Ordinal) || file.Extension.ToLowerInvariant() is ".lnk" or ".tmp" or ".part" or ".crdownload")
                    return;
                var age = Math.Max(0, (now - activity).TotalHours);
                var score = weight / (1 + Math.Log(1 + age / 12));
                if (!ranked.TryGetValue(file.FullName, out double previous) || score > previous) ranked[file.FullName] = score;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException) { }
        }

        foreach (var item in node.History("received", limit: 180).Where(message => message.Offer.Kind == "file"))
        {
            try { Add(node.IncomingFile(item.Peer, item.Offer.Id), new DateTime(item.Time, DateTimeKind.Utc), 105); }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException) { }
        }

        string recent = Environment.GetFolderPath(Environment.SpecialFolder.Recent);
        if (Local(recent))
        {
            object shell = null;
            try
            {
                shell = Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("00021401-0000-0000-C000-000000000046")));
                var link = (ShellLink)shell;
                var buffer = new StringBuilder(32768);
                foreach (var item in Entries(recent, "*.lnk").OrderByDescending(entry => entry.LastWriteTimeUtc).Take(240))
                {
                    try
                    {
                        ((IPersistFile)shell).Load(item.FullName, 0);
                        buffer.Clear();
                        if (link.GetPath(buffer, buffer.Capacity, IntPtr.Zero, 4) == 0)
                            Add(Environment.ExpandEnvironmentVariables(buffer.ToString()), item.LastWriteTimeUtc, 110);
                    }
                    catch (COMException) { }
                }
            }
            catch (COMException) { }
            finally { if (shell != null) Marshal.ReleaseComObject(shell); }
        }

        var folders = new Queue<(string Path, int Depth, double Weight)>();
        foreach (var folder in new[] { (KnownFolder(Downloads), 96.0),
            (Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), 77.0),
            (Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), 75.0), (node.Inbox, 88.0) })
            if (Local(folder.Item1)) folders.Enqueue((folder.Item1, 0, folder.Item2));
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int visited = 0, inspected = 0;
        while (folders.Count != 0 && visited < 84 && inspected < 7000)
        {
            var folder = folders.Dequeue();
            if (!seen.Add(folder.Path)) continue;
            visited++;
            var entries = Entries(folder.Path, "*").OrderByDescending(item => item.LastWriteTimeUtc);
            foreach (var entry in entries)
            {
                if (++inspected > 7000) break;
                if ((entry.Attributes & (FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint)) != 0) continue;
                if (entry is FileInfo)
                    Add(entry.FullName, entry.LastWriteTimeUtc > entry.CreationTimeUtc ? entry.LastWriteTimeUtc : entry.CreationTimeUtc, folder.Weight);
                else if (folder.Depth < 2)
                    folders.Enqueue((entry.FullName, folder.Depth + 1, folder.Weight));
            }
        }
        return ranked.OrderByDescending(item => item.Value).ThenBy(item => item.Key, StringComparer.OrdinalIgnoreCase)
            .Take(512).Select(item => item.Key).ToArray();
    }

    private static FileSystemInfo[] Entries(string folder, string pattern)
    {
        try { return new DirectoryInfo(folder).EnumerateFileSystemInfos(pattern).Take(7000).ToArray(); }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException)
        { return Array.Empty<FileSystemInfo>(); }
    }

    private static string KnownFolder(Guid folder)
    {
        int result = SHGetKnownFolderPath(ref folder, 0, IntPtr.Zero, out IntPtr path);
        try { return result == 0 ? Marshal.PtrToStringUni(path) : null; }
        finally { Marshal.FreeCoTaskMem(path); }
    }

    [DllImport("shell32.dll")]
    private static extern int SHGetKnownFolderPath(ref Guid folder, uint flags, IntPtr token, out IntPtr path);

    [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ShellLink
    {
        [PreserveSig]
        int GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder file, int length, IntPtr findData, uint flags);
    }
}
