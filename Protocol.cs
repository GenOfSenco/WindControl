using System;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Web.Script.Serialization;

namespace WindControl;

internal static class Wire
{
    public const int Port = 40487;
    public const int TextLimit = 16000;
    public const int BufferSize = 256 * 1024;
    public const long CheckpointSize = 8L * 1024 * 1024;
    private const int FrameLimit = 128 * 1024;

    private static JavaScriptSerializer Serializer() => new JavaScriptSerializer
    {
        MaxJsonLength = FrameLimit,
        RecursionLimit = 16
    };

    public static string Json<T>(T value) => Serializer().Serialize(value);
    public static T Parse<T>(string value) => Serializer().Deserialize<T>(value);

    public static void Write<T>(Stream stream, T value)
    {
        string json = Json(value);
        int length = Encoding.UTF8.GetByteCount(json);
        if (length > FrameLimit) throw new InvalidDataException("Заголовок слишком большой.");
        var frame = new byte[4 + length];
        frame[0] = (byte)(length >> 24);
        frame[1] = (byte)(length >> 16);
        frame[2] = (byte)(length >> 8);
        frame[3] = (byte)length;
        Encoding.UTF8.GetBytes(json, 0, json.Length, frame, 4);
        stream.Write(frame, 0, frame.Length);
    }

    public static T Read<T>(Stream stream) where T : class
    {
        var prefix = new byte[4];
        ReadExactly(stream, prefix, prefix.Length);
        int length = IPAddress.NetworkToHostOrder(BitConverter.ToInt32(prefix, 0));
        if (length < 2 || length > FrameLimit) throw new InvalidDataException("Некорректный заголовок.");
        var body = new byte[length];
        ReadExactly(stream, body, length);
        return Parse<T>(Encoding.UTF8.GetString(body)) ?? throw new InvalidDataException("Пустой заголовок.");
    }

    private static void ReadExactly(Stream stream, byte[] buffer, int length)
    {
        int done = 0;
        while (done < length)
        {
            int read = stream.Read(buffer, done, length - done);
            if (read == 0) throw new EndOfStreamException();
            done += read;
        }
    }

    public static void Copy(Stream input, Stream output, long length, Action<byte[], int, long> chunk = null)
    {
        if (length <= 0) return;
        var buffer = new byte[(int)Math.Min(length, BufferSize)];
        long copied = 0;
        while (copied < length)
        {
            int count = input.Read(buffer, 0, (int)Math.Min(buffer.Length, length - copied));
            if (count == 0) throw new EndOfStreamException();
            output?.Write(buffer, 0, count);
            copied += count;
            chunk?.Invoke(buffer, count, copied);
        }
    }

    public static string Hex(byte[] bytes) => BitConverter.ToString(bytes).Replace("-", "");
    public static string NewToken()
    {
        var bytes = new byte[32];
        using (var random = RandomNumberGenerator.Create()) random.GetBytes(bytes);
        return Hex(bytes);
    }
    public static string HashText(string value)
    {
        using (var hash = SHA256.Create()) return Hex(hash.ComputeHash(Encoding.UTF8.GetBytes(value)));
    }
    public static bool IsHash(string candidate) => candidate?.Length == 64 && Array.TrueForAll(candidate.ToCharArray(), Uri.IsHexDigit);
    public static bool IsId(string candidate) => Guid.TryParseExact(candidate, "N", out var id) && id.ToString("N") == candidate;
}

internal sealed class Offer
{
    public string Id { get; set; }
    public string Kind { get; set; }
    public string Text { get; set; }
    public string Name { get; set; }
    public long Size { get; set; }
    public string Sha256 { get; set; }
    public string Stream { get; set; }
    public int Part { get; set; }
    public bool End { get; set; }
    public string Presentation { get; set; }
    public string Batch { get; set; }
    public int BatchIndex { get; set; }
    public int BatchCount { get; set; }
    internal bool IsLargeFile => Kind == "file" && Size >= 16L * 1024 * 1024;

    internal string VisualKind
    {
        get
        {
            if (Kind == "file") return IsLargeFile ? "laser" : Batch != null || Node.IsPhoto(Name) ? "photos" : "file";
            if (Presentation == "secret" || Presentation == "api") return Presentation;
            if (Kind == "fragment") return "stream";
            return (Text?.Length ?? 0) >= 4096 ? "context" : "text";
        }
    }

    public bool IsValid()
    {
        if (!Wire.IsId(Id)) return false;
        if (Presentation != null && !(Kind == "text" && (Presentation == "api" || Presentation == "secret")) &&
            !(Kind == "file" && Presentation == "photos")) return false;
        if (Batch != null && (Kind != "file" || !Wire.IsId(Batch) || BatchCount < 2 || BatchCount > 128 ||
            BatchIndex < 0 || BatchIndex >= BatchCount)) return false;
        switch (Kind)
        {
            case "file":
                return Size >= 0 && Wire.IsHash(Sha256) && !string.IsNullOrWhiteSpace(Name) && Name.Length <= 255 &&
                    Name != "." && Name != ".." && Name == Path.GetFileName(Name) && Name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0;
            case "text":
                return !string.IsNullOrWhiteSpace(Text) && Text.Length <= Wire.TextLimit;
            case "fragment":
                return Wire.IsId(Stream) && Part > 0 && Text != null && Text.Length <= Wire.TextLimit && (Text.Length > 0 || End);
            default:
                return false;
        }
    }
}

internal sealed class Request
{
    public int Protocol { get; set; } = 1;
    public string Target { get; set; }
    public string Action { get; set; }
    public Offer Offer { get; set; }
    public Offer[] Offers { get; set; }
    public ServiceQuery Service { get; set; }
    public string Version { get; set; }
    public Release Release { get; set; }
    public bool DesktopControl { get; set; }
    public bool DesktopUnattended { get; set; }
    public bool DesktopDuplex { get; set; }
    public bool DesktopOverlay { get; set; }
    public bool DesktopDetachedWheel { get; set; }
    public bool DesktopDelta { get; set; }
    public bool DesktopPixelDelta { get; set; }
}

internal sealed class Reply
{
    public bool PublicApiCaller { get; set; }
    public string ApiBaseUrl { get; set; }
    public string ApiToken { get; set; }
    public ServiceApiKeyInfo[] ApiKeys { get; set; }
    public string Status { get; set; }
    public string Peer { get; set; }
    public string Name { get; set; }
    public PortableContact[] Contacts { get; set; }
    public string After { get; set; }
    public long Offset { get; set; }
    public long[] BatchOffsets { get; set; }
    public string Version { get; set; }
    public Release Release { get; set; }
    public string PublishedVersion { get; set; }
    public string Note { get; set; }
    public ServiceCard[] Services { get; set; }
    public int ServiceStatus { get; set; }
    public string ServiceBody { get; set; }
    public bool Admin { get; set; }
    public bool Server { get; set; }
    public long Sequence { get; set; }
    public string[] Rooms { get; set; }
    public NetworkActivity[] Activities { get; set; }
    public int ActivityVersion { get; set; }
    public int ListenerSlots { get; set; }
    public string[] Presence { get; set; }
    public RelayPulse Pulse { get; set; }
    public CloudEntry[] Files { get; set; }
    public string[] Folders { get; set; }
    public string FolderAfter { get; set; }
    public string Scope { get; set; }
    public string PersonalDrive { get; set; }
    public string SharedDrive { get; set; }
    public bool StartupAtLogon { get; set; }
    public bool StartupAtBoot { get; set; }
    public bool StartupVerified { get; set; }
    public bool? TunnelAtBoot { get; set; }
    public long Limit { get; set; }
    public long? Available { get; set; }
    public bool Unattended { get; set; }
    public bool DesktopDuplex { get; set; }
    public bool DesktopOverlay { get; set; }
    public bool DesktopDetachedWheel { get; set; }
    public bool DesktopDelta { get; set; }
    public bool DesktopPixelDelta { get; set; }
}

internal sealed class Message
{
    public string Peer { get; set; }
    public string PeerName { get; set; }
    public long Time { get; set; }
    public Offer Offer { get; set; }
}

internal sealed class Storage
{
    private readonly string root;
    private readonly object enqueueLock = new object();
    private long clock;

    public Storage(string root)
    {
        this.root = root;
        foreach (var name in new[] { "pending", "sent", "received", "parts", "files", "outgoing", "inbox" })
            Directory.CreateDirectory(Path.Combine(root, name));
    }

    public string Area(string name) => Path.Combine(root, name);
    public static string Key(Message value) => value.Peer + "_" + value.Offer.Id;
    public string PathFor(string area, Message value) => Path.Combine(Area(area), Key(value) + ".json");
    public string Payload(Message value, bool incoming) => Path.Combine(Area(incoming ? "files" : "outgoing"), Key(value) + ".bin");
    public static T Load<T>(string path) => Wire.Parse<T>(File.ReadAllText(path, Encoding.UTF8));

    public static void Save<T>(string path, T value, bool replace = false)
    {
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                var bytes = Encoding.UTF8.GetBytes(Wire.Json(value));
                file.Write(bytes, 0, bytes.Length);
                file.Flush(true);
            }
            if (replace && File.Exists(path)) File.Replace(temp, path, null);
            else File.Move(temp, path);
        }
        finally { TryDelete(temp); }
    }

    public void Enqueue(Message message)
    {
        lock (enqueueLock)
        {
            message.Time = clock = Math.Max(DateTime.UtcNow.Ticks, clock + 1);
            Save(PathFor("pending", message), message);
        }
    }

    public void Delivered(Message message)
    {
        File.Move(PathFor("pending", message), PathFor("sent", message));
        if (message.Offer.Kind == "file") TryDelete(Payload(message, false));
    }

    public static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
