using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace WindControl;

internal static class WebViewDependencies
{
    public static void Register() => AppDomain.CurrentDomain.AssemblyResolve += (_, args) =>
    {
        string name = new AssemblyName(args.Name).Name;
        if (name != "Microsoft.Web.WebView2.Core" && name != "Microsoft.Web.WebView2.WinForms") return null;
        return Assembly.Load(Read("WindControl." + name.Substring("Microsoft.Web.".Length) + ".dll"));
    };

    internal static string PrepareLoader(string root)
    {
        string architecture = RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant();
        string folder = Path.Combine(root, "webview-loader", Releases.VersionNumber.ToString(), architecture);
        Directory.CreateDirectory(folder);
        string path = Path.Combine(folder, "WebView2Loader.dll");
        var binary = Read("WindControl.WebView2Loader." + architecture + ".dll");
        if (!File.Exists(path) || !System.Linq.Enumerable.SequenceEqual(File.ReadAllBytes(path), binary))
        {
            string staged = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllBytes(staged, binary);
                if (File.Exists(path)) File.Replace(staged, path, null);
                else File.Move(staged, path);
            }
            finally { Storage.TryDelete(staged); }
        }
        return folder;
    }

    internal static async Task InstallRuntimeAsync(string root, CancellationToken stop)
    {
        const string expectedHash = "10FD2720374297D03886C70BB3EF26DCDF985D55B30EF885DA05233037FA0375";
        byte[] binary;
        try { binary = Read("WindControl.WebView2.Setup.exe"); }
        catch (FileNotFoundException)
        {
            throw new InvalidOperationException("Установите Microsoft Edge WebView2 Runtime, затем снова запустите WindControl.");
        }
        using (var sha = SHA256.Create())
            if (!string.Equals(Wire.Hex(sha.ComputeHash(binary)), expectedHash, StringComparison.Ordinal))
                throw new InvalidDataException("Проверка загрузчика WebView2 не прошла.");

        string folder = Path.Combine(root, "webview-loader");
        Directory.CreateDirectory(folder);
        string installer = Path.Combine(folder, "WebView2Setup." + Guid.NewGuid().ToString("N") + ".exe");
        try
        {
            File.WriteAllBytes(installer, binary);
            using (var process = Process.Start(new ProcessStartInfo(installer, "/silent /install") { UseShellExecute = false, CreateNoWindow = true }))
            {
                if (process == null) throw new IOException("Windows не запустила загрузчик WebView2.");
                var elapsed = Stopwatch.StartNew();
                while (!process.HasExited)
                {
                    if (elapsed.Elapsed >= TimeSpan.FromMinutes(3))
                        throw new IOException("Microsoft ещё устанавливает WebView2. Повторите запуск после завершения установки.");
                    await Task.Delay(350, stop);
                }
                if (process.ExitCode != 0)
                    throw new IOException("Загрузка WebView2 завершилась с кодом " + process.ExitCode + ".");
            }
        }
        finally { Storage.TryDelete(installer); }
    }

    internal static bool RuntimeMissing(Exception error)
    {
        int code = error.HResult;
        return error is FileNotFoundException || error.GetType().Name == "WebView2RuntimeNotFoundException" ||
            code == unchecked((int)0x80070002) || code == unchecked((int)0x80070003) || code == unchecked((int)0x80070490);
    }

    internal static byte[] Read(string name)
    {
        using (var stream = typeof(WebViewDependencies).Assembly.GetManifestResourceStream(name) ?? throw new FileNotFoundException(name))
        using (var bytes = new MemoryStream())
        {
            stream.CopyTo(bytes);
            return bytes.ToArray();
        }
    }
}
