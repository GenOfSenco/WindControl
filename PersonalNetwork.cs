using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace WindControl;

internal sealed class PersonalNetwork
{
#if WINDCONTROL_PRIVATE
    internal static bool Enabled => false;
#else
    internal static bool Enabled => true;
#endif

    private const string Prefix = "wc1.";
    private readonly string home;
    private readonly bool loopback;
    private readonly HostIdentity identity;
    private readonly HostRelay host;
    private readonly NodeSettings settings;
    private readonly string settingsPath;

    internal bool OwnsNode => host != null;

    private PersonalNetwork(string home, HostIdentity identity = null, HostRelay host = null, NodeSettings settings = null, bool loopback = false)
    {
        this.home = home;
        this.loopback = loopback;
        this.identity = identity;
        this.host = host;
        this.settings = settings;
        settingsPath = Path.Combine(home, "own", "node.json");
    }

    internal static int Run(string installRoot, string choice, string certificate, string executable, bool loopback)
    {
        string home = Path.Combine(installRoot, "open");
        if (choice == "host") return RunOwnNode(home, loopback);
        if (choice == "join") return RunJoinedNode(home, certificate);
        return ChooseNetwork(home, executable, loopback);
    }

    private static int ChooseNetwork(string home, string executable, bool loopback)
    {
        using var window = SetupWindow("Ваши сети", 520, 343);
        window.StartPosition = FormStartPosition.CenterScreen;
        window.Icon = Program.WindowIcon;
        AddLabel(window, "WindControl", 25, 23, 464, 37, 21);
        AddLabel(window, "Создайте свою сеть или введите приглашение от владельца.", 26, 74, 465, 46);
        var networks = new ListBox { Location = new Point(26, 127), Size = new Size(466, 141), IntegralHeight = false,
            BackColor = Color.FromArgb(26, 32, 43), ForeColor = Color.WhiteSmoke, BorderStyle = BorderStyle.None };
        var profiles = JoinedProfiles(home);
        foreach (var profile in profiles) networks.Items.Add(profile.Label + "  ·  " + profile.Profile.Host);
        if (profiles.Length == 0) networks.Items.Add("Здесь появятся сети, к которым вы присоединились");
        else networks.SelectedIndex = 0;
        window.Controls.Add(networks);
        bool existing = File.Exists(Path.Combine(home, "own", "node.json"));
        AddButton(window, existing ? "Мой узел" : "Создать сеть", 26, 282, 151, () => Launch("--personal-host"));
        AddButton(window, "Ввести код", 185, 282, 147, () =>
        {
            string value = PasteInvite(window);
            if (value == null) return;
            try { Launch("--personal-join " + Import(home, value)); }
            catch (Exception ex) when (ex is IOException || ex is ArgumentException || ex is FormatException || ex is CryptographicException || ex is InvalidOperationException)
            { MessageBox.Show(window, ex.Message, "WindControl", MessageBoxButtons.OK, MessageBoxIcon.Information); }
        });
        var open = AddButton(window, "Открыть сеть", 340, 282, 152, OpenSaved);
        open.Enabled = profiles.Length != 0;
        networks.DoubleClick += (_, __) => OpenSaved();
        window.ShowDialog();
        return 0;

        void OpenSaved()
        {
            if (networks.SelectedIndex >= 0 && networks.SelectedIndex < profiles.Length)
                Launch("--personal-join " + profiles[networks.SelectedIndex].Profile.Certificate);
        }

        void Launch(string arguments)
        {
            using (Process.Start(new ProcessStartInfo(executable, arguments + RootArguments(home, loopback)) { UseShellExecute = false })) { }
            window.Close();
        }
    }

    private static int RunOwnNode(string home, bool loopback)
    {
        string root = Path.Combine(home, "own");
        using var singleton = new Mutex(false, @"Local\WindControl-personal-" + Wire.HashText(home.ToUpperInvariant()));
        using var processLock = Acquire(singleton);
        if (processLock == null) return AlreadyOpen();
        string settingsPath = Path.Combine(root, "node.json");
        var settings = File.Exists(settingsPath) ? Storage.Load<NodeSettings>(settingsPath) :
            new NodeSettings { Name = Environment.MachineName, Address = loopback ? "127.0.0.1" : HostIdentity.LocalAddresses().FirstOrDefault() ?? "127.0.0.1",
                Port = 8443, ExternalPort = 8443 };
        bool first = !File.Exists(settingsPath);
        if (first && !EditSettings(null, settings, true)) return 0;
        using var identity = new HostIdentity(root);
        using var relay = StartOwnRelay(identity, settings, loopback);
        if (relay == null) return 0;
        Storage.Save(settingsPath, settings, true);
        string local = Path.Combine(root, "device");
        string profilePath = ProfilePath(local);
        var old = File.Exists(profilePath) ? Load<PortableProfile>(profilePath) : null;
        var profile = new PortableProfile
        {
            Host = "127.0.0.1", Port = relay.Port, Certificate = identity.CertificateHash(), Enrollment = identity.Enrollment,
            Contacts = Array.Empty<PortableContact>()
        };
        profile.InitializeAccount(old, settings.Name);
        Save(profilePath, profile);
        relay.ApproveLocal(profile, owner: true);
        return Show(local, profile, new PersonalNetwork(home, identity, relay, settings, loopback));
    }

    private static HostRelay StartOwnRelay(HostIdentity identity, NodeSettings settings, bool loopback)
    {
        while (true)
        {
            try { return new HostRelay(identity, loopback ? IPAddress.Loopback : IPAddress.Any, settings.Port, personal: true); }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.AddressAlreadyInUse)
            {
                MessageBox.Show("Этот порт уже занят. Укажите свободный порт для узла.", "WindControl", MessageBoxButtons.OK, MessageBoxIcon.Information);
                if (!EditSettings(null, settings, true)) return null;
            }
        }
    }

    private static int RunJoinedNode(string home, string certificate)
    {
        if (!Wire.IsHash(certificate)) throw new InvalidDataException("Сеть не найдена.");
        string root = Path.Combine(home, "joined", certificate.ToUpperInvariant());
        using var singleton = new Mutex(false, @"Local\WindControl-personal-" + Wire.HashText(root.ToUpperInvariant()));
        using var processLock = Acquire(singleton);
        if (processLock == null) return AlreadyOpen();
        var profile = Load<SavedNetwork>(ProfilePath(root)).Profile;
        if (profile.Certificate != certificate.ToUpperInvariant()) throw new InvalidDataException("Профиль сети повреждён.");
        return Show(root, profile, new PersonalNetwork(home));
    }

    private static int Show(string root, PortableProfile profile, PersonalNetwork network)
    {
        using var transport = new Portable(profile);
        using var node = new Node(root, transport.View, portable: transport, dropDirectory: Path.Combine(root, "Входящие WindControl"));
        WebViewDependencies.Register();
        node.Start();
        using var window = new OrganismForm(node, root, null, null, null, personal: network);
        Application.Run(window);
        return 0;
    }

    internal void OpenLauncher()
    {
        using (Process.Start(new ProcessStartInfo(typeof(Program).Assembly.Location, "--networks" + RootArguments(home, loopback))
            { UseShellExecute = false })) { }
    }

    private static string RootArguments(string home, bool loopback) =>
        " --root " + Program.Quote(Path.GetDirectoryName(home)) + (loopback ? " --host-loopback" : "");

    internal bool EditAddress(IWin32Window owner)
    {
        if (!OwnsNode) return false;
        var copy = new NodeSettings { Name = settings.Name, Port = settings.Port, Address = settings.Address, ExternalPort = settings.ExternalPort };
        if (!EditSettings(owner, copy, false)) return false;
        Storage.Save(settingsPath, copy, true);
        settings.Address = copy.Address;
        settings.ExternalPort = copy.ExternalPort;
        return true;
    }

    internal string CreateInvite(string label)
    {
        if (!OwnsNode) throw new InvalidOperationException("Приглашения выдаёт владелец сети.");
        return Encode(new Invitation { Host = settings.Address, Port = settings.ExternalPort, Name = label ?? settings.Name,
            Certificate = identity.CertificateHash(), Token = host.IssueInvitation() });
    }

    internal void RevokeInvites() => host?.RevokeInvitations();

    internal static string Encode(Invitation invitation) =>
        Prefix + Convert.ToBase64String(Encoding.UTF8.GetBytes(Wire.Json(invitation))).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    internal static Invitation Decode(string code)
    {
        code = code?.Trim();
        if (code == null || code.Length > 2500 || !code.StartsWith(Prefix, StringComparison.Ordinal))
            throw new InvalidDataException("Вставьте код приглашения WindControl.");
        string payload = code.Substring(Prefix.Length).Replace('-', '+').Replace('_', '/');
        payload = payload.PadRight((payload.Length + 3) / 4 * 4, '=');
        var invitation = Wire.Parse<Invitation>(Encoding.UTF8.GetString(Convert.FromBase64String(payload)));
        if (invitation == null || !ValidAddress(invitation.Host) || invitation.Port < 1 || invitation.Port > 65535 ||
            !Wire.IsHash(invitation.Certificate) || !Wire.IsHash(invitation.Token) || !ValidName(invitation.Name))
            throw new InvalidDataException("Код приглашения повреждён.");
        invitation.Certificate = invitation.Certificate.ToUpperInvariant();
        invitation.Token = invitation.Token.ToUpperInvariant();
        return invitation;
    }

    private static string Import(string home, string code)
    {
        var invite = Decode(code);
        string path = ProfilePath(Path.Combine(home, "joined", invite.Certificate));
        var old = File.Exists(path) ? Load<SavedNetwork>(path).Profile : null;
        var profile = new PortableProfile { Host = invite.Host, Port = invite.Port, Certificate = invite.Certificate,
            Enrollment = invite.Token, Contacts = Array.Empty<PortableContact>() };
        profile.InitializeAccount(old);
        Save(path, new SavedNetwork { Label = invite.Name, Profile = profile });
        return invite.Certificate;
    }

    private static SavedNetwork[] JoinedProfiles(string home)
    {
        var folder = Path.Combine(home, "joined");
        if (!Directory.Exists(folder)) return Array.Empty<SavedNetwork>();
        return Directory.EnumerateDirectories(folder).Take(100).Select(path =>
        {
            try { return Load<SavedNetwork>(ProfilePath(path)); }
            catch (Exception ex) when (ex is IOException || ex is CryptographicException || ex is FormatException || ex is InvalidOperationException)
            { return null; }
        }).Where(entry => entry?.Profile != null).OrderBy(entry => entry.Label).ToArray();
    }

    private static void Save<T>(string path, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        byte[] clear = Encoding.UTF8.GetBytes(Wire.Json(value));
        try { Storage.Save(path, Convert.ToBase64String(ProtectedData.Protect(clear, null, DataProtectionScope.CurrentUser)), true); }
        finally { Array.Clear(clear, 0, clear.Length); }
    }

    private static T Load<T>(string path)
    {
        var encrypted = Convert.FromBase64String(Storage.Load<string>(path));
        byte[] clear = ProtectedData.Unprotect(encrypted, null, DataProtectionScope.CurrentUser);
        try { return Wire.Parse<T>(Encoding.UTF8.GetString(clear)); }
        finally { Array.Clear(clear, 0, clear.Length); }
    }

    private static string ProfilePath(string root) => Path.Combine(root, "profile.local");

    private static bool ValidAddress(string address) => !string.IsNullOrEmpty(address) && address.Length <= 253 &&
        Uri.CheckHostName(address) is UriHostNameType.Dns or UriHostNameType.IPv4 &&
        address == address.Trim() && address != "0.0.0.0";

    private static bool ValidName(string value) => value?.Length is > 0 and <= 64 && !value.Any(char.IsControl);

    private static string PasteInvite(IWin32Window owner)
    {
        using var window = SetupWindow("Подключиться к сети", 520, 174);
        AddLabel(window, "Вставьте код, который прислал владелец сети.", 20, 20, 481, 33);
        var input = AddText(window, "", 20, 59, 480, 2500);
        window.AcceptButton = AddButton(window, "Подключиться", 20, 112, 165, () => window.DialogResult = DialogResult.OK);
        return window.ShowDialog(owner) == DialogResult.OK ? input.Text : null;
    }

    private static bool EditSettings(IWin32Window owner, NodeSettings state, bool first)
    {
        using var window = SetupWindow(first ? "Создать свою сеть" : "Адрес приглашений", 540, first ? 354 : 238);
        if (owner == null) window.StartPosition = FormStartPosition.CenterScreen;
        int y = 16;
        TextBox name = null;
        TextBox port = null;
        if (first)
        {
            AddLabel(window, "Имя узла", 20, y, 490, 24);
            name = AddText(window, state.Name, 20, y + 25, 498, 64);
            AddLabel(window, "Порт на этом компьютере", 20, y + 59, 490, 24);
            port = AddText(window, state.Port.ToString(), 20, y + 83, 498, 5);
            y += 116;
        }
        AddLabel(window, "Адрес в приглашении", 20, y, 490, 24);
        var address = AddText(window, state.Address, 20, y + 25, 498, 253);
        AddLabel(window, "Порт в приглашении", 20, y + 60, 490, 23);
        var external = AddText(window, state.ExternalPort.ToString(), 20, y + 84, 498, 5);
        AddLabel(window, "Дома подойдёт локальный IP. Из другой сети нужен доступный адрес.", 20, y + 114, 497, 40);
        window.AcceptButton = AddButton(window, first ? "Создать" : "Сохранить", 20, y + 157, 167, () =>
        {
            string newName = name?.Text.Trim() ?? state.Name;
            string newAddress = address.Text.Trim();
            if (!ValidName(newName) || !ValidAddress(newAddress) || !ushort.TryParse(external.Text.Trim(), out ushort externalPort) || externalPort == 0 ||
                !ushort.TryParse(port?.Text.Trim() ?? state.Port.ToString(), out ushort localPort) || localPort == 0)
            {
                MessageBox.Show(window, "Укажите имя, IPv4 или домен без схемы и порты от 1 до 65535.", "WindControl");
                return;
            }
            state.Name = newName; state.Address = newAddress; state.Port = localPort; state.ExternalPort = externalPort;
            window.DialogResult = DialogResult.OK;
        });
        return window.ShowDialog(owner) == DialogResult.OK;
    }

    private static void AddLabel(Form owner, string text, int x, int y, int width, int height, int size = 10) =>
        owner.Controls.Add(new Label { Text = text, Bounds = new Rectangle(x, y, width, height), Font = new Font("Segoe UI", size) });

    private static Form SetupWindow(string title, int width, int height)
    {
        var window = ClientDialogs.Window(title, width, height);
        window.Icon = Program.WindowIcon;
        window.HandleCreated += (_, __) => OrganismForm.ApplyDarkCaption(window.Handle);
        return window;
    }

    private static TextBox AddText(Form owner, string value, int x, int y, int width, int maxLength)
    {
        var box = new TextBox { Text = value, Location = new Point(x, y), Width = width, MaxLength = maxLength,
            BackColor = Color.FromArgb(13, 17, 24), ForeColor = Color.WhiteSmoke, BorderStyle = BorderStyle.FixedSingle };
        owner.Controls.Add(box);
        return box;
    }

    private static Button AddButton(Form owner, string text, int x, int y, int width, Action action)
    {
        var button = new Button { Text = text, Bounds = new Rectangle(x, y, width, 38), FlatStyle = FlatStyle.Flat,
            BackColor = Color.FromArgb(37, 52, 70), ForeColor = Color.WhiteSmoke };
        button.FlatAppearance.BorderSize = 0;
        button.Click += (_, __) => action();
        owner.Controls.Add(button);
        return button;
    }

    private static IDisposable Acquire(Mutex mutex)
    {
        try { if (!mutex.WaitOne(0)) return null; }
        catch (AbandonedMutexException) { }
        return new MutexLease(mutex);
    }

    private static int AlreadyOpen()
    {
        MessageBox.Show("Окно этой сети уже открыто.", "WindControl");
        return 0;
    }

    private sealed class MutexLease : IDisposable
    {
        private readonly Mutex mutex;
        internal MutexLease(Mutex mutex) { this.mutex = mutex; }
        public void Dispose() => mutex.ReleaseMutex();
    }

    internal sealed class Invitation
    {
        public string Host { get; set; }
        public int Port { get; set; }
        public string Name { get; set; }
        public string Certificate { get; set; }
        public string Token { get; set; }
    }

    private sealed class NodeSettings
    {
        public string Name { get; set; }
        public string Address { get; set; }
        public int Port { get; set; }
        public int ExternalPort { get; set; }
    }

    private sealed class SavedNetwork
    {
        public string Label { get; set; }
        public PortableProfile Profile { get; set; }
    }
}
