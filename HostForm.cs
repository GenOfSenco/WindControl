using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace WindControl;

internal sealed class HostForm : Form
{
    private static readonly Color Canvas = Color.FromArgb(17, 23, 31);
    private static readonly Color Ink = Color.FromArgb(235, 243, 250);
    private static readonly Color Muted = Color.FromArgb(173, 189, 207);
    private static readonly Color Accent = Color.FromArgb(118, 231, 189);
    private readonly string root;
    private readonly bool loopbackOnly;
    private readonly string readiness;
    private readonly string launcher;
    private readonly bool fronted;
    private readonly bool background;
    private readonly string executable = Assembly.GetExecutingAssembly().Location;
    private readonly Label heading = TextLabel("Запускаем сервер…", 20, Ink, true);
    private readonly Label state = TextLabel("Готовим защищённое соединение", 12, Muted);
    private readonly Label network = TextLabel("", 11, Muted);
    private readonly Label devices = TextLabel("", 11, Muted);
    private readonly Button clients = ActionButton("Открыть клиентский ZIP", true);
    private readonly Button refresh = ActionButton("Проверить адрес");
    private readonly Button firewall = ActionButton("Разрешить в Windows");
    private readonly Button localClient = ActionButton("Клиент сервера");
    private readonly Button gatewayButton = ActionButton("HTTPS-шлюз…");
    private readonly Button approve = ActionButton("Разрешить устройство", true);
    private readonly Button revoke = ActionButton("Отозвать доступ");
    private readonly Button startup = ActionButton("Автозапуск");
    private readonly Label startupState = TextLabel("", 10, Muted);
    private readonly ListView members = new ListView { View = View.Details, FullRowSelect = true, MultiSelect = false,
        HideSelection = false, Dock = DockStyle.Fill, BackColor = Color.FromArgb(25, 36, 48), ForeColor = Ink, BorderStyle = BorderStyle.None };
    private readonly Timer timer = new Timer { Interval = 750 };
    private HostIdentity identity;
    private HostRelay relay;
    private PortableProfile localProfile;
    private Node node;
    private DesktopSession desktop;
    private MainForm clientWindow;
    private GatewayConfig gateway;
    private GatewayBridge bridge;
    private string networkDescription;
    private bool busy;
    private bool closing;
    private bool ready;
    private string publishKey;
    private string pendingRelease;
    private DateTime applyAfter;
    private DateTime retryStart;
    private DateTime checkFrontAt;
    private int retrySeconds = 2;
    private bool startupFailed;
    private bool preserveFront;
    private bool configuringStartup;
    private bool startupAttempted;
    private DateTime startupStatusAt;
    private string memberSignature;

    public HostForm(string root, bool loopbackOnly = false, string readiness = null, string launcher = null, bool fronted = false,
        bool background = false)
    {
        this.root = root;
        this.loopbackOnly = loopbackOnly;
        this.readiness = readiness;
        this.launcher = launcher;
        this.fronted = fronted;
        this.background = background;
        Text = "WindControl Server";
        Icon = SystemIcons.Application;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(795, 565);
        MinimumSize = new Size(750, 520);
        BackColor = Canvas;
        ForeColor = Ink;
        Font = new Font("Segoe UI", 10);
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 9, Padding = new Padding(25, 16, 25, 17) };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        foreach (int height in new[] { 36, 54, 45, 54, 48, 35, -1, 46, 34 })
            layout.RowStyles.Add(new RowStyle(height == -1 ? SizeType.Percent : SizeType.Absolute, height == -1 ? 100 : height));
        layout.Controls.Add(TextLabel("WindControl Server", 13, Accent, true), 0, 0);
        layout.Controls.Add(heading, 0, 1);
        layout.Controls.Add(state, 0, 2);
        layout.Controls.Add(network, 0, 3);
        var actions = new FlowLayoutPanel { Dock = DockStyle.Fill, Margin = Padding.Empty, WrapContents = false };
        actions.Controls.AddRange(new Control[] { clients, localClient, gatewayButton, refresh, firewall });
        layout.Controls.Add(actions, 0, 4);
        layout.Controls.Add(devices, 0, 5);
        members.AccessibleName = "Устройства и запросы на подключение";
        members.Columns.Add("Устройство", 275);
        members.Columns.Add("Код", 109);
        members.Columns.Add("Доступ", 180);
        members.Resize += (_, __) => members.Columns[0].Width = Math.Max(150, members.ClientSize.Width - 306);
        layout.Controls.Add(members, 0, 6);
        var moderation = new FlowLayoutPanel { Dock = DockStyle.Fill, Margin = Padding.Empty, WrapContents = false };
        moderation.Controls.AddRange(new Control[] { approve, revoke, startup });
        layout.Controls.Add(moderation, 0, 7);
        layout.Controls.Add(startupState, 0, 8);
        Controls.Add(layout);

        clients.Enabled = refresh.Enabled = firewall.Enabled = approve.Enabled = revoke.Enabled = localClient.Enabled = gatewayButton.Enabled = false;
        clients.Click += (_, __) => OpenClients();
        refresh.Click += async (_, __) => await Prepare();
        firewall.Click += async (_, __) => await RequestFirewall();
        localClient.Click += (_, __) => ShowLocalClient();
        gatewayButton.Click += async (_, __) => await ConfigureGateway();
        approve.Click += (_, __) => MembershipChange(true);
        revoke.Click += (_, __) => MembershipChange(false);
        startup.Enabled = false;
        startup.Click += async (_, __) => await ConfigureStartup();
        members.SelectedIndexChanged += (_, __) => UpdateMemberActions();
        timer.Tick += async (_, __) =>
        {
            if (background && !busy && (relay == null || !relay.TransferInProgress) && node?.TransferInProgress != true &&
                HostStartup.InteractiveRequested(root) && (relay == null || relay.TryBeginRestart()))
            {
                preserveFront = true;
                Close();
                return;
            }
            if (fronted && !busy && !closing && DateTime.UtcNow >= checkFrontAt)
            {
                checkFrontAt = DateTime.UtcNow.AddSeconds(3);
                if (HostFront.Ports(root).Length == 0) startupFailed = true;
            }
            if (!busy && !closing && (relay == null || relay.Error != null || startupFailed) &&
                DateTime.UtcNow >= retryStart)
            {
                await Prepare();
                return;
            }
            if (relay == null) return;
            if (!fronted) relay.MaintainPortPair();
            RefreshMembers();
            network.Text = bridge == null ? networkDescription : networkDescription + "\r\n" + bridge.Status;
            if (relay.Error != null && !busy)
            {
                heading.Text = "Сервер остановлен";
                state.Text = relay.Error;
            }
            if (!background && !configuringStartup && DateTime.UtcNow >= startupStatusAt)
            {
                startupStatusAt = DateTime.UtcNow.AddSeconds(3);
                RefreshStartup();
            }
            TryApply();
        };
        Shown += async (_, __) => { timer.Start(); await Prepare(); };
        FormClosing += (_, args) =>
        {
            if (!busy && !configuringStartup) { closing = true; return; }
            args.Cancel = true;
            state.Text = "Дождитесь окончания подготовки, затем закройте окно.";
        };
        FormClosed += (_, __) =>
        {
            timer.Dispose();
            if (fronted && !preserveFront)
                try { HostFront.Stop(root); } catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { }
            desktop?.Dispose(); node?.Dispose(); bridge?.Dispose(); relay?.Dispose(); identity?.Dispose();
        };
    }

    private async Task Prepare()
    {
        if (busy) return;
        busy = true;
        refresh.Enabled = false;
        try
        {
            if (identity == null)
            {
                identity = await Task.Run(() => new HostIdentity(root, background));
                if (File.Exists(GatewayPath)) gateway = Storage.Load<GatewayConfig>(GatewayPath);
                if (File.Exists(Releases.Configuration(root))) publishKey = Storage.Load<ReleaseTrust>(Releases.Configuration(root)).PublicKey;
            }
            if (relay == null || relay.Error != null)
            {
                bridge?.Dispose();
                bridge = null;
                clientWindow?.Close();
                desktop?.Dispose();
                node?.Dispose();
                relay?.Dispose();
                relay = null;
                relay = fronted ? new HostRelay(identity, IPAddress.Loopback, 0, publishKey, serverVolumes: !loopbackOnly) :
                    Start(identity, loopbackOnly ? IPAddress.Loopback : IPAddress.Any, publishKey);
                if (!fronted) relay.MaintainPortPair();
                localProfile = identity.LocalClient(relay.Port);
                relay.ApproveLocal(localProfile);
                var transport = new Portable(localProfile);
                node = new Node(identity.LocalClientDirectory, transport.View, portable: transport,
                    dropDirectory: Program.InboxBeside(launcher ?? executable));
                desktop = background ? null : new DesktopSession(this, node, identity.LocalClientDirectory, id => relay.ServerDesktopAllowed(id));
                node.Start();
                if (fronted) HostFront.SetTarget(root, relay.Port);
            }
            int advertised = relay.Port;
            if (fronted)
            {
                HostFront.Start(root, loopbackOnly);
                var available = HostFront.Ports(root);
                if (available.Length == 0) throw new IOException("Ожидаем освобождения портов WindControl 8443 и 8444.");
                advertised = available.Contains(8443) ? 8443 : 8444;
            }
            if (!ready && readiness != null)
            {
                var answer = await Task.Run(() =>
                {
                    var target = new PortableProfile
                    {
                        Id = localProfile.Id, Token = localProfile.Token, Enrollment = localProfile.Enrollment,
                        Name = localProfile.Name, Certificate = localProfile.Certificate, Contacts = localProfile.Contacts,
                        Host = "127.0.0.1", Port = advertised
                    };
                    using (var probe = new Portable(target)) return UpdateApi.Status(probe);
                });
                if (answer.Status != "ok" || answer.Version != Releases.VersionNumber.ToString())
                    throw new IOException("Сервер ещё не подтвердил готовность по защищённому соединению.");
                Storage.Save(readiness, Releases.VersionNumber.ToString());
                Storage.TryDelete(Path.Combine(root, "last-start-error.txt"));
                ready = true;
            }
            startupFailed = false;
            retrySeconds = 2;
            if (!background && !startupAttempted && HostStartup.IsDefaultRoot(root))
            {
                startupAttempted = true;
                _ = ConfigureStartup(automatic: true);
            }
            startup.Enabled = !background && !configuringStartup;
            if (bridge == null && !string.IsNullOrEmpty(gateway?.Url) && !loopbackOnly) bridge = new GatewayBridge(gateway, relay.Port);
            localClient.Enabled = gatewayButton.Enabled = true;
            firewall.Enabled = !loopbackOnly;
            heading.Text = "Сервер запущен";
            state.Text = "Определяем адрес и готовим клиентский ZIP…";
            string publicAddress = null;
            var localAddresses = loopbackOnly ? new[] { IPAddress.Loopback.ToString() } : await Task.Run(HostIdentity.LocalAddresses);
            bool tunnel = !loopbackOnly && await Task.Run(HostIdentity.TunnelPresent);
            publicAddress = localAddresses.FirstOrDefault(HostIdentity.IsPublicIpv4);
            if (!loopbackOnly && !tunnel && publicAddress == null && bridge == null)
            {
                try { publicAddress = await HostIdentity.ExternalAddress(); }
                catch (Exception ex) when (ex is WebException || ex is IOException || ex is OperationCanceledException) { }
            }
            var address = publicAddress ?? localAddresses.FirstOrDefault();
            if (address == null && bridge == null)
            {
                state.Text = "Адрес пока не найден. Подключите сервер к сети и нажмите «Проверить адрес».";
                return;
            }
            await Task.Run(() => identity.BuildClient(address, localAddresses, advertised, executable, publishKey, bridge == null ? null : gateway));
            networkDescription = bridge != null ? "Интернет-клиенты используют HTTPS, устройства рядом могут подключаться по локальной сети."
                : publicAddress != null ? $"Адрес {publicAddress}:{advertised} найден. Доступ извне пока не проверен."
                : tunnel ? "Обнаружен VPN. Для разных сетей подключите публичный HTTPS-шлюз."
                : $"Локальная сеть · {address}:{advertised}. Для подключения извне доступен HTTPS-шлюз.";
            state.Text = "Клиентский ZIP готов. Используйте один архив на всех устройствах.";
            clients.Enabled = true;
        }
        catch (Exception ex)
        {
            if (relay == null || relay.Error != null || fronted && HostFront.Ports(root).Length == 0 || (!ready && readiness != null))
            {
                startupFailed = true;
                retryStart = DateTime.UtcNow.AddSeconds(retrySeconds);
                retrySeconds = Math.Min(15, retrySeconds * 2);
                heading.Text = "Восстанавливаем сервер";
                if (readiness != null)
                    try { File.WriteAllText(Path.Combine(root, "last-start-error.txt"), ex.GetBaseException().Message); }
                    catch (Exception error) when (error is IOException || error is UnauthorizedAccessException) { }
            }
            state.Text = ex.GetBaseException().Message;
        }
        finally { busy = false; refresh.Enabled = true; }
    }

    private string GatewayPath => Path.Combine(root, "gateway.json");

    private async Task ConfigureStartup(bool automatic = false)
    {
        if (identity == null || configuringStartup || background) return;
        configuringStartup = true;
        startup.Enabled = false;
        try
        {
            if (automatic)
                await Task.Run(() => HostStartup.Install(identity, executable, loopbackOnly, requestBoot: true, tunnel: !loopbackOnly));
            else
            {
                var args = "--configure-boot --root " + Program.Quote(root) + (loopbackOnly ? " --host-loopback" : "");
                using (var process = Process.Start(new ProcessStartInfo(executable, args)
                    { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden }))
                    if (process != null) await Task.Run(() => process.WaitForExit());
            }
            RefreshStartup();
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) { startupState.Text = "Windows отменила настройку автозапуска."; }
        catch (Exception ex) { startupState.Text = ex.GetBaseException().Message; }
        finally { startup.Enabled = true; configuringStartup = false; }
    }

    private void RefreshStartup()
    {
        try
        {
            var status = HostStartup.Status(root);
            startupState.Text = status.AtBoot ? HostStartup.BootVerified(root) ? "Автозапуск при включении Windows проверен." :
                "Автозапуск при включении настроен · проверяем фоновый вход." :
                status.AtLogon ? "Автозапуск после входа · «Автозапуск» включает работу до входа." : "Настройте запуск через кнопку «Автозапуск».";
            if (status.TunnelAtBoot == false) startupState.Text += " Tailscale ждёт входа в Windows.";
            if (!string.IsNullOrEmpty(status.Note) && status.AtBoot) startupState.Text = status.Note;
        }
        catch (Exception ex) when (ex is IOException || ex is ArgumentException || ex is InvalidOperationException || ex is UnauthorizedAccessException)
        { startupState.Text = ex.GetBaseException().Message; }
    }

    private void TryApply()
    {
        if (busy || closing || configuringStartup || launcher == null || relay?.TransferInProgress != false || node?.TransferInProgress == true ||
            clientWindow?.CanRestart == false || desktop?.Active == true) return;
        try
        {
            var update = Releases.Staged(root);
            if (update?.Apply != "both" || !Version.TryParse(update.Version, out var version) || version <= Releases.VersionNumber) return;
            if (pendingRelease != update.Version)
            {
                pendingRelease = update.Version;
                applyAfter = DateTime.UtcNow.AddSeconds(3);
                state.Text = "Подписанное обновление " + version.ToString(3) + " принято · готовим перезапуск";
                return;
            }
            if (DateTime.UtcNow < applyAfter) return;
            if (!relay.TryBeginRestart()) return;
            try { Program.Restart(HostStartup.Launcher(root, launcher), root, true, loopbackOnly, background); }
            catch { relay.CancelRestart(); throw; }
            preserveFront = true;
            Close();
        }
        catch (Exception ex) { state.Text = ex.GetBaseException().Message; applyAfter = DateTime.UtcNow.AddMinutes(1); }
    }

    private void ShowLocalClient()
    {
        if (node == null) return;
        if (clientWindow == null || clientWindow.IsDisposed)
        {
            clientWindow = new MainForm(node, identity.LocalClientDirectory, null, null) { Text = "WindControl · Клиент сервера" };
            clientWindow.Show(this);
        }
        else
        {
            clientWindow.Show();
            clientWindow.WindowState = FormWindowState.Normal;
            clientWindow.Activate();
        }
    }

    private async Task ConfigureGateway()
    {
        if (relay == null || busy) return;
        var current = gateway ?? new GatewayConfig { OwnerSecret = Wire.NewToken(), ClientSecret = Wire.NewToken() };
        using (var dialog = new Form { Text = "Публичный HTTPS-шлюз", ClientSize = new Size(555, 208), StartPosition = FormStartPosition.CenterParent,
            Font = Font, FormBorderStyle = FormBorderStyle.FixedDialog, MaximizeBox = false, MinimizeBox = false })
        {
            var label = new Label { Left = 18, Top = 14, Width = 516, Height = 65,
                Text = "Шлюз запускается на отдельно доступном из интернета узле. Укажите его HTTPS-адрес. Сервер WindControl сам подключится к нему, даже если домашний роутер не принимает входящие подключения." };
            var url = new TextBox { Left = 18, Top = 86, Width = 516, Text = current.Url ?? "", AccessibleName = "HTTPS-адрес шлюза" };
            var export = new Button { Left = 18, Top = 136, Width = 213, Height = 36, Text = "Сохранить файл для шлюза" };
            var save = new Button { Left = 350, Top = 136, Width = 184, Height = 36, Text = "Применить адрес" };
            dialog.Controls.AddRange(new Control[] { label, url, export, save });
            export.Click += (_, __) =>
            {
                try
                {
                    using (var file = new SaveFileDialog { FileName = "gateway-credentials.json", Filter = "JSON (*.json)|*.json", OverwritePrompt = true })
                    {
                        if (file.ShowDialog(dialog) != DialogResult.OK) return;
                        Storage.Save(GatewayPath, current, true);
                        gateway = current;
                        Storage.Save(file.FileName, new GatewayConfig { OwnerSecret = current.OwnerSecret, ClientSecret = current.ClientSecret }, true);
                        label.Text = "Файл сохранён. Поместите его рядом с gateway.py на публичном узле и запустите шлюз.";
                    }
                }
                catch (Exception ex) { label.Text = ex.GetBaseException().Message; }
            };
            save.Click += (_, __) =>
            {
                try
                {
                    current.Url = string.IsNullOrWhiteSpace(url.Text) ? null : GatewayConfig.BaseUri(url.Text).AbsoluteUri;
                    Storage.Save(GatewayPath, current, true);
                    gateway = current;
                    dialog.DialogResult = DialogResult.OK;
                }
                catch (Exception ex) { label.Text = ex.GetBaseException().Message; }
            };
            if (dialog.ShowDialog(this) != DialogResult.OK) return;
        }
        bridge?.Dispose();
        bridge = null;
        await Prepare();
    }

    private static HostRelay Start(HostIdentity identity, IPAddress address, string publicKey)
    {
        string hint = Path.Combine(identity.Root, "relay-port.json");
        int previous = File.Exists(hint) ? Storage.Load<int>(hint) : 8443;
        if (previous != 8443 && previous != 8444) previous = 8443;
        HostRelay server;
        try { server = new HostRelay(identity, address, previous, publicKey, serverVolumes: !IPAddress.IsLoopback(address)); }
        catch (SocketException error) when (error.SocketErrorCode == SocketError.AddressAlreadyInUse || error.SocketErrorCode == SocketError.AccessDenied)
        { server = new HostRelay(identity, address, previous == 8443 ? 8444 : 8443, publicKey, serverVolumes: !IPAddress.IsLoopback(address)); }
        try { Storage.Save(hint, server.Port, true); }
        catch { server.Dispose(); throw; }
        return server;
    }

    private void OpenClients()
    {
        try
        {
            // Open only the folder containing distributable archives; connection secrets stay in the host directory.
            Program.Open(identity.Clients);
        }
        catch (Exception ex) { state.Text = ex.GetBaseException().Message; }
    }

    private ContactRow Selection() => members.SelectedItems.Count == 0 ? null : (ContactRow)members.SelectedItems[0].Tag;

    private void RefreshMembers()
    {
        var current = relay.Contacts().OrderBy(row => !row.Pending).ThenBy(row => row.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
        devices.Text = $"Устройства · в сети {current.Count(row => row.Online)} · ожидают разрешения {current.Count(row => row.Pending)}";
        string signature = string.Join("\n", current.Select(row => row.Id + "/" + row.Name + "/" + row.Pending + "/" + row.Online));
        if (signature == memberSignature) return;
        memberSignature = signature;
        string selected = Selection()?.Id;
        members.BeginUpdate();
        members.Items.Clear();
        foreach (var row in current)
        {
            var item = new ListViewItem(new[] { row.Name, row.Id.Substring(0, 8), row.Pending ? "Ожидает" : row.Online ? "В сети" : "Разрешено" }) { Tag = row };
            members.Items.Add(item);
            if (row.Id == selected) item.Selected = true;
        }
        if (selected == null && current.Length == 1) members.Items[0].Selected = true;
        members.EndUpdate();
        UpdateMemberActions();
    }

    private void UpdateMemberActions()
    {
        var current = Selection();
        approve.Enabled = current?.Pending == true;
        revoke.Enabled = current != null && !current.Pending && current.Id != localProfile?.Id;
    }

    private void MembershipChange(bool allow)
    {
        var current = Selection();
        if (current == null || current.Pending != allow || relay == null || current.Id == localProfile?.Id) return;
        try
        {
            if (allow) relay.Approve(current.Id);
            else relay.Revoke(current.Id);
            state.Text = current.Name + (allow ? " · доступ разрешён" : " · доступ отозван");
            RefreshMembers();
        }
        catch (Exception ex) { state.Text = ex.GetBaseException().Message; }
    }

    private async Task RequestFirewall()
    {
        if (relay == null) return;
        firewall.Enabled = false;
        try
        {
            using (var process = Process.Start(new ProcessStartInfo(executable, "--host-firewall " + (fronted ? 8443 : relay.Port))
                { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden }))
            {
                int result = await Task.Run(() => { process.WaitForExit(); return process.ExitCode; });
                if (!closing) state.Text = result == 0 ? "Windows разрешил входящие подключения к серверу." : "Windows не добавил правило входящего подключения.";
            }
        }
        catch (System.ComponentModel.Win32Exception error)
        { if (!closing) state.Text = error.NativeErrorCode == 1223 ? "Разрешение Windows отменено." : error.GetBaseException().Message; }
        finally { if (!closing) firewall.Enabled = true; }
    }

    internal static int AllowWindowsFirewall(string requestedPort)
    {
        if (!int.TryParse(requestedPort, out int port) || (port != 8443 && port != 8444)) return 2;
        string name = "WindControl Server TCP (local network)";
        string rule = $"name={Program.Quote(name)} dir=in action=allow protocol=TCP localport=8443,8444 remoteip=localsubnet profile=any";
        using (var command = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "netsh.exe"),
            "advfirewall firewall add rule " + rule) { UseShellExecute = false, CreateNoWindow = true }))
        {
            command.WaitForExit();
            return command.ExitCode;
        }
    }

    private static Label TextLabel(string text, int size, Color fore, bool bold = false) => new Label { Text = text, Dock = DockStyle.Fill,
        Margin = Padding.Empty, ForeColor = fore, Font = new Font("Segoe UI", size, bold ? FontStyle.Bold : FontStyle.Regular), TextAlign = ContentAlignment.MiddleLeft };

    private static Button ActionButton(string text, bool main = false)
    {
        var button = new Button { Text = text, AutoSize = true, Height = 36, FlatStyle = FlatStyle.Flat, Margin = new Padding(0, 5, 9, 0),
            Padding = new Padding(10, 0, 10, 0), ForeColor = main ? Canvas : Ink, BackColor = main ? Accent : Color.FromArgb(30, 43, 58) };
        button.FlatAppearance.BorderSize = 0;
        return button;
    }
}
