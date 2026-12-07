using System;
using System.Collections.Concurrent;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace WindControl;

internal sealed class OrganismForm : Form
{
    private const string Address = "https://windcontrol-preview.local/";
    private readonly Node node;
    private readonly string root, readiness, demo, launcher;
    private readonly Func<bool> showRequested;
    private WebView2 web;
    private readonly Panel startup = new Panel { Dock = DockStyle.Fill };
    private readonly Label startupStatus = new Label { ForeColor = Color.FromArgb(229, 232, 240), AutoSize = true, Dock = DockStyle.Top,
        TextAlign = ContentAlignment.MiddleCenter, Font = new Font("Segoe UI Semibold", 13) };
    private readonly Label startupNetwork = new Label { ForeColor = Color.FromArgb(155, 169, 189), AutoSize = true, Dock = DockStyle.Top,
        TextAlign = ContentAlignment.MiddleCenter, Font = new Font("Segoe UI", 10) };
    private readonly Button retryVisual = new Button { Text = "Повторить запуск визуализации", AutoSize = true, Anchor = AnchorStyles.None,
        FlatStyle = FlatStyle.Flat, ForeColor = Color.White, BackColor = Color.FromArgb(33, 40, 54), Visible = false };
    private readonly System.Threading.CancellationTokenSource startupLifetime = new System.Threading.CancellationTokenSource();
    private readonly DesktopSession desktop;
    private readonly PersonalNetwork personal;
    private readonly DesktopDropWheel edgeDrop;
    private readonly Timer timer = new Timer { Interval = 200 };
    private readonly NotifyIcon tray;
    private readonly ContextMenuStrip trayMenu = new ContextMenuStrip();
    private readonly ConcurrentQueue<OrganismSignal> pending = new ConcurrentQueue<OrganismSignal>();
    private readonly ConcurrentQueue<OrganismSignal> incoming = new ConcurrentQueue<OrganismSignal>();
    private IncomingOverlay incomingOverlay;
    private string pendingChatNotice;
    private string catalog;
    private string revealPeer;
    private RelayPulse lastPulse;
    private bool pageReady, fileBusy, checking, initializing;
    private bool desktopRendering;
    private TaskCompletionSource<ClientAction> dialogResponse;
    private string dialogId;
    private Peer chatPeer;
    private bool chatReading;
    private int chatRevision = -1;
    private bool outboxOpen, outboxReading;
    private int outboxRevision = -1;
    private int outboxPage;
    private const int OutboxPageSize = 96;
    private DateTime retryUpdate;
    private string offeredVersion;
    private DateTime installAfter;
    private bool updateDeferred;
    private string[] stagedFiles = Array.Empty<string>();
    private string[] fragmentFiles = Array.Empty<string>();
    private string fragmentRequest;
    private (DateTime Time, string[] Files) recentShardCache;
    private Task<string[]> recentShardScan;
    private CloudEntry[] cloudEntries = Array.Empty<CloudEntry>();
    private string cloudAfter;
    private string cloudFolder, cloudFolderAfter;
    private bool sharedCloud;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);
    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        ApplyDarkCaption(Handle);
    }

    internal static void ApplyDarkCaption(IntPtr handle)
    {
        int immersive = 1, caption = 0x0C0908, controls = 0xA29B94;
        DwmSetWindowAttribute(handle, 20, ref immersive, sizeof(int));
        DwmSetWindowAttribute(handle, 35, ref caption, sizeof(int));
        DwmSetWindowAttribute(handle, 36, ref controls, sizeof(int));
    }

    public OrganismForm(Node node, string root, string readiness, string demo, string launcher, Func<bool> showRequested = null,
        PersonalNetwork personal = null)
    {
        this.node = node;
        this.root = root;
        this.readiness = readiness;
        this.demo = demo;
        this.launcher = launcher;
        this.showRequested = showRequested;
        this.personal = personal;
        Text = "WindControl" + (demo == null ? "" : " · " + Peers.Demo(demo).Self.Name);
        ClientSize = new Size(1320, 815);
        MinimumSize = new Size(650, 435);
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Color.FromArgb(8, 9, 12);
        Icon = Program.WindowIcon;
        SetupStartup();
        desktop = new DesktopSession(this, node, root, personal?.OwnsNode == true ? _ => false : null,
            allowUnattended: !PersonalNetwork.Enabled);
        if (demo == null) edgeDrop = new DesktopDropWheel(node, System.Threading.CancellationToken.None, true, Notice);
        node.Signal = signal =>
        {
            if (pending.Count < 160) pending.Enqueue(signal);
            if (signal.kind == "received" && signal.messageId != null)
            {
                incoming.Enqueue(signal);
                if (incoming.Count > 64) incoming.TryDequeue(out _);
            }
        };
        timer.Tick += (_, __) => RefreshPage();
        Shown += async (_, __) => { timer.Start(); await Initialize(); };
        trayMenu.Items.Add("Открыть", null, (_, __) => Restore());
        trayMenu.Items.Add("Все устройства", null, async (_, __) => { Restore(); await ShowDevices(); });
        if (personal != null) trayMenu.Items.Add("Мои сети", null, (_, __) => personal.OpenLauncher());
        trayMenu.Items.Add("Выход", null, (_, __) => Close());
        tray = new NotifyIcon { Text = Text, Icon = Icon, ContextMenuStrip = trayMenu, Visible = true };
        tray.DoubleClick += (_, __) => Restore();
        FormClosed += (_, __) =>
        {
            dialogResponse?.TrySetResult(null);
            timer.Dispose();
            startupLifetime.Cancel();
            startupLifetime.Dispose();
            node.Signal = null;
            desktop.Dispose();
            edgeDrop?.Dispose();
            incomingOverlay?.Dispose();
            tray.Dispose();
            trayMenu.Dispose();
        };
    }

    private void SetupStartup()
    {
        var center = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 6, Padding = new Padding(30) };
        center.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        center.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
        for (int i = 0; i < 4; i++) center.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        center.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
        var emblem = new PictureBox { Size = new Size(78, 78), SizeMode = PictureBoxSizeMode.Zoom,
            Anchor = AnchorStyles.None, Image = Icon.ToBitmap(), Margin = new Padding(0, 0, 0, 21) };
        emblem.Disposed += (_, __) => emblem.Image?.Dispose();
        startupStatus.Margin = new Padding(0, 0, 0, 8);
        startupStatus.MaximumSize = new Size(550, 0);
        startupNetwork.MaximumSize = new Size(550, 0);
        retryVisual.Margin = new Padding(0, 18, 0, 0);
        retryVisual.Click += async (_, __) => { node.RequestRefresh(); await Initialize(); };
        center.Controls.Add(emblem, 0, 1);
        center.Controls.Add(startupStatus, 0, 2);
        center.Controls.Add(startupNetwork, 0, 3);
        center.Controls.Add(retryVisual, 0, 4);
        startup.Controls.Add(center);
        Controls.Add(startup);
        startupStatus.Text = "Открываем WindControl";
    }

    private async Task Initialize()
    {
        if (initializing || IsDisposed) return;
        var stop = startupLifetime.Token;
        initializing = true;
        retryVisual.Visible = false;
        startupStatus.Text = "Готовим визуализацию";
        string phase = "загрузчик";
        try
        {
            CoreWebView2Environment.SetLoaderDllFolderPath(WebViewDependencies.PrepareLoader(root));
            phase = "WebView2";
            bool repaired = false;
            try { await OpenRenderer("webview", stop); }
            catch (Exception ex) when (WebViewDependencies.RuntimeMissing(ex.GetBaseException()) && !stop.IsCancellationRequested)
            {
                try { await OpenRenderer("webview-recovery", stop); }
                catch (Exception recoveryError) when (WebViewDependencies.RuntimeMissing(recoveryError.GetBaseException()) && !stop.IsCancellationRequested)
                {
                    phase = "восстановление WebView2";
                    startupStatus.Text = "Настраиваем Microsoft WebView2. Это нужно при первом запуске.";
                    await WebViewDependencies.InstallRuntimeAsync(root, stop);
                    repaired = true;
                }
            }
            if (repaired) await OpenRenderer("webview-recovery", stop);
            phase = "интерфейс";
            var core = web.CoreWebView2;
            var page = WebViewDependencies.Read("WindControl.Organism.html");
            string config = Encoding.UTF8.GetString(WebViewDependencies.Read("WindControl.Organism.json")).TrimStart('\uFEFF');
            core.Settings.AreHostObjectsAllowed = false;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.AreBrowserAcceleratorKeysEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.IsGeneralAutofillEnabled = false;
            core.Settings.IsPasswordAutosaveEnabled = false;
            core.NavigationStarting += (_, args) =>
            {
                args.Cancel = args.Uri != Address;
                if (!args.Cancel) { pageReady = false; desktopRendering = false; catalog = null; lastPulse = null; dialogResponse?.TrySetResult(null); }
            };
            core.NavigationCompleted += (_, args) =>
            {
                if (args.IsSuccess || args.WebErrorStatus == CoreWebView2WebErrorStatus.OperationCanceled) return;
                startup.Visible = true;
                startup.BringToFront();
                startupStatus.Text = "Не удалось загрузить визуализацию · " + args.WebErrorStatus;
                retryVisual.Visible = true;
            };
            core.FrameNavigationStarting += (_, args) => args.Cancel = true;
            core.NewWindowRequested += (_, args) => args.Handled = true;
            core.DownloadStarting += (_, args) => args.Cancel = true;
            core.PermissionRequested += (_, args) => args.State = CoreWebView2PermissionState.Deny;
            core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
            core.WebResourceRequested += (_, args) =>
            {
                const string headers = "Content-Type: text/html; charset=utf-8\r\nCache-Control: no-store\r\n" +
                    "Content-Security-Policy: default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; frame-ancestors 'none'";
                args.Response = args.Request.Uri == Address && args.Request.Method == "GET"
                    ? core.Environment.CreateWebResourceResponse(new MemoryStream(page, false), 200, "OK", headers)
                    : core.Environment.CreateWebResourceResponse(new MemoryStream(), 404, "Not Found", "");
            };
            string bridge = Encoding.UTF8.GetString(WebViewDependencies.Read("WindControl.Organism.js"));
            await core.AddScriptToExecuteOnDocumentCreatedAsync(
                "Object.defineProperty(window, 'windControlConfig', { value: Object.freeze(" + config + ") });\n" + bridge);
            core.WebMessageReceived += async (_, args) => await ReceiveAction(args);
            core.Navigate(Address);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception ex) when (!stop.IsCancellationRequested && !IsDisposed)
        {
            var failure = ex.GetBaseException();
            startupStatus.Text = "Визуализация пока недоступна · " + phase + " (0x" + failure.HResult.ToString("X8") + ")";
            retryVisual.Visible = true;
            try { File.WriteAllText(Path.Combine(root, "startup-error.txt"), phase + Environment.NewLine + failure); }
            catch (Exception error) when (error is IOException || error is UnauthorizedAccessException) { }
        }
        finally { initializing = false; }
    }

    private async Task OpenRenderer(string dataFolder, System.Threading.CancellationToken stop)
    {
        if (web != null) { Controls.Remove(web); web.Dispose(); }
        web = new WebView2 { Dock = DockStyle.Fill, DefaultBackgroundColor = BackColor };
        Controls.Add(web);
        startup.BringToFront();
        var environment = await CoreWebView2Environment.CreateAsync(null, Path.Combine(root, dataFolder));
        stop.ThrowIfCancellationRequested();
        await web.EnsureCoreWebView2Async(environment);
        stop.ThrowIfCancellationRequested();
    }

    private void RefreshPage()
    {
        if (showRequested?.Invoke() == true) Restore();
        var view = node.View;
        PresentIncoming();
        if (!pageReady || web?.CoreWebView2 == null)
        {
            string status = view.Status + (string.IsNullOrEmpty(node.UpdateStatus) ? "" : " · " + node.UpdateStatus);
            if (status != startupNetwork.Text) startupNetwork.Text = status;
            if (!initializing) TryInstallUpdate();
            return;
        }
        if (edgeDrop != null)
            edgeDrop.ArmEdge(Screen.FromRectangle(WindowState == FormWindowState.Minimized ? RestoreBounds : Bounds).Bounds,
                Visible && view.RelayOnline && view.Self != null && !desktop.Active);
        if (desktop.Active != desktopRendering)
        {
            desktopRendering = desktop.Active;
            Post(new { kind = "desktop-render", active = desktopRendering });
        }
        if (pendingChatNotice != null)
        {
            var peer = pendingChatNotice;
            pendingChatNotice = null;
            _ = OpenChatNotice(peer);
        }
        var devices = view.Peers.Where(p => p.Id != Portable.UpdatePeer)
            .Select(p => new { id = p.Id, name = p.Name, online = node.IsReachable(p), server = p.IsServer, admin = p.IsAdmin }).ToArray();
        string payload = Wire.Json(new { kind = "network", self = view.Self?.Name, selfId = view.Self?.Id,
            selfServer = view.Self?.IsServer == true, status = view.Status, update = node.UpdateStatus, devices,
            admin = view.Self?.IsAdmin == true, online = view.RelayOnline, portable = node.IsPortable,
            personal = personal != null, ownNode = personal?.OwnsNode == true, consentOnly = PersonalNetwork.Enabled });
        if (catalog != payload)
        {
            catalog = payload;
            web.CoreWebView2.PostWebMessageAsJson(payload);
        }
        if (revealPeer != null && devices.Any(device => device.id == revealPeer))
        {
            Post(new { kind = "reveal-peer", peer = revealPeer });
            revealPeer = null;
        }
        var pulse = node.Pulse;
        if (pulse != lastPulse)
        {
            lastPulse = pulse;
            Post(new { kind = "relay-pulse", pulse });
        }
        if (!pending.IsEmpty)
        {
            var events = new System.Collections.Generic.List<OrganismSignal>(24);
            while (events.Count < 24 && pending.TryDequeue(out var signal)) events.Add(signal);
            if (events.Any(signal => signal.kind == "inbox-error"))
                Notice("Файл сохранён в истории. Папка «Входящие WindControl» недоступна для записи.");
            Post(new { kind = "activity", events });
        }
        if (chatPeer != null && dialogResponse != null && !chatReading && chatRevision != node.Revision)
            _ = UpdateChatHistory(chatPeer, dialogId);
        if (outboxOpen && dialogResponse != null && !outboxReading && outboxRevision != node.Revision)
            _ = UpdateOutbox(dialogId);
        TryInstallUpdate();
    }

    private void TryInstallUpdate()
    {
        if (launcher == null || !node.ReleaseReady || string.IsNullOrEmpty(node.UpdateVersion)) return;
        var now = DateTime.UtcNow;
        if (pageReady && offeredVersion != node.UpdateVersion)
        {
            offeredVersion = node.UpdateVersion;
            installAfter = now.AddSeconds(20);
            updateDeferred = false;
            Post(new { kind = "update-ready", version = offeredVersion, delay = 20 });
        }
        if (now < installAfter || now < retryUpdate || desktop.Active || dialogResponse != null ||
            fileBusy || edgeDrop?.Sending == true || node.TransferInProgress) return;
        try
        {
            if (Releases.Staged(root) == null) return;
            Program.Restart(launcher, root);
            Close();
        }
        catch (Exception ex)
        {
            Notice(ex.GetBaseException().Message);
            retryUpdate = DateTime.UtcNow.AddMinutes(1);
        }
    }

    private void UpdateChoice(ClientAction action)
    {
        if (!node.ReleaseReady || action.value != offeredVersion || offeredVersion != node.UpdateVersion) return;
        if (action.action == "update-later")
        {
            updateDeferred = true;
            installAfter = DateTime.UtcNow.AddMinutes(10);
            return;
        }
        installAfter = DateTime.UtcNow;
        TryInstallUpdate();
    }

    private async Task ReceiveAction(CoreWebView2WebMessageReceivedEventArgs args)
    {
        if (args.Source != Address || IsDisposed) return;
        try
        {
            var action = Wire.Parse<ClientAction>(args.WebMessageAsJson);
            if (action?.action == "dialog-result")
            {
                if (action.requestId == dialogId) dialogResponse?.TrySetResult(action.cancelled ? null : action);
                return;
            }
            if (pageReady && action?.action == "fragment-context")
            {
                await ProvideFragmentContext(action.requestId);
                return;
            }
            if (pageReady && action?.action is "update-install" or "update-later")
            {
                UpdateChoice(action);
                return;
            }
            if (pageReady && action?.action == "cancel-queued" && action.requestId == dialogId &&
                (outboxOpen || chatPeer?.Id == action.peer))
            {
                bool cancelled = await Task.Run(() => node.CancelPending(action.peer, action.messageId));
                Notice(cancelled ? "Убрано из очереди" : "Этой отправки уже нет в очереди ожидания.");
                return;
            }
            if (pageReady && action?.action == "outbox-page" && outboxOpen && action.requestId == dialogId)
            {
                outboxPage = Math.Max(0, outboxPage + (action.value == "next" ? 1 : -1));
                outboxRevision = -1;
                return;
            }
            if (pageReady && action?.action is "open-incoming" or "open-chat-notice")
            {
                if (action.action == "open-incoming") OpenIncoming(action.peer, action.messageId);
                else await OpenChatNotice(action.peer);
                return;
            }
            if (dialogResponse != null) return;
            switch (action?.action)
            {
                case "ready":
                    if (pageReady) return;
                    pageReady = true;
                    startup.Hide();
                    if (readiness != null) Storage.Save(readiness, Releases.VersionNumber.ToString());
                    if (demo == null) _ = RecentShardSnapshot();
                    RefreshPage();
                    return;
                case "render-error":
                    startupStatus.Text = "Графический движок не запустился";
                    retryVisual.Visible = true;
                    startup.Show();
                    startup.BringToFront();
                    return;
                case "devices": await ShowDevices(); return;
                case "outbox": if (pageReady) await ShowOutbox(); return;
                case "show-update":
                    if (!string.IsNullOrEmpty(offeredVersion) && node.ReleaseReady)
                        Post(new { kind = "update-ready", version = offeredVersion,
                            delay = updateDeferred ? 0 : Math.Max(0, (int)Math.Ceiling((installAfter - DateTime.UtcNow).TotalSeconds)) });
                    return;
                case "fragment-file":
                    if (pageReady) await DropFragmentFile(action);
                    return;
                case "local-services": if (pageReady) await LocalServices(); return;
                case "public-api-settings":
                    if (pageReady && node.View.Self?.IsAdmin == true) await ConfigurePublicApi();
                    return;
                case "open-networks":
                    if (pageReady) personal?.OpenLauncher();
                    return;
                case "own-address":
                    if (pageReady && personal?.EditAddress(this) == true) Notice("Адрес для новых приглашений сохранён");
                    return;
                case "own-invite":
                    if (pageReady && personal?.OwnsNode == true && dialogResponse == null)
                    {
                        var confirmation = await Ask("confirm", "Пригласить человека",
                            "Код можно использовать для одного устройства в течение 30 минут. Подключение появится в заявках.",
                            action: "Скопировать код");
                        if (confirmation != null)
                        {
                            Clipboard.SetText(personal.CreateInvite(node.View.Self?.Name));
                            Notice("Код скопирован. Отправьте его человеку, которого приглашаете.");
                        }
                    }
                    return;
                case "own-revoke-invites":
                    if (pageReady && personal?.OwnsNode == true && await Ask("confirm", "Отозвать приглашения",
                        "Все незавершённые заявки по этим кодам исчезнут.", action: "Отозвать", danger: true) != null)
                    {
                        personal.RevokeInvites();
                        Notice("Действующие приглашения отозваны");
                    }
                    return;
                case "service-guide": if (pageReady) ExportServiceGuide(); return;
                case "discover-services": if (pageReady) await DiscoverServices(); return;
                case "inbox":
                    if (node.Inbox == null) return;
                    Directory.CreateDirectory(node.Inbox);
                    Program.Open(node.Inbox);
                    return;
                case "stage-files":
                    if (!pageReady || fileBusy) return;
                    stagedFiles = stagedFiles.Concat(DroppedPaths(args)).Distinct(StringComparer.OrdinalIgnoreCase).Take(128).ToArray();
                    UpdateSelection();
                    return;
                case "cloud-list":
                case "cloud-room-list":
                case "cloud-more":
                case "cloud-folder":
                case "cloud-more-folders":
                    if (pageReady && !fileBusy)
                    {
                        fileBusy = true;
                        try
                        {
                            bool continuation = action.action is "cloud-folder" or "cloud-more" or "cloud-more-folders";
                            bool shared = action.action == "cloud-room-list" || continuation && sharedCloud;
                            string folder = action.action == "cloud-folder" ? action.peer : continuation ? cloudFolder : null;
                            await ListCloud(shared, folder, action.action == "cloud-more" ? cloudAfter : null,
                                action.action == "cloud-more-folders" ? cloudFolderAfter : null);
                        }
                        finally { fileBusy = false; }
                    }
                    return;
                case "cloud-put":
                case "cloud-personal-put":
                case "cloud-put-folder":
                case "cloud-personal-folder":
                case "cloud-drop":
                case "cloud-staged":
                    if (pageReady)
                    {
                        bool current = action.action is "cloud-put" or "cloud-put-folder";
                        await UploadCloud(action.action == "cloud-drop" ? DroppedPaths(args, directories: true) :
                            action.action == "cloud-staged" ? stagedFiles : null, action.action == "cloud-staged",
                            current && sharedCloud, current ? cloudFolder : null, action.action is "cloud-put-folder" or "cloud-personal-folder");
                    }
                    return;
                case "cloud-get":
                case "cloud-delete":
                    if (pageReady && !fileBusy) await CloudFile(action);
                    return;
                case "cloud-get-folder":
                    if (pageReady && !fileBusy && !string.IsNullOrEmpty(cloudFolder)) await DownloadCloudFolder();
                    return;
                case "clear-files":
                    if (fileBusy) return;
                    stagedFiles = Array.Empty<string>();
                    UpdateSelection();
                    return;
                case "choose-staged":
                    if (pageReady && stagedFiles.Length > 0) await ChooseFileReceiver();
                    return;
                case "rename-self":
                    var name = await EnterName("Имя устройства", node.View.Self?.Name, "Это имя увидят другие участники вашей сети.");
                    if (!string.IsNullOrWhiteSpace(name)) await AdminAction("rename-self", null, name.Trim());
                    return;
                case "refresh":
                    node.RequestRefresh();
                    Notice("Проверяем связь с устройствами…");
                    return;
            }
            if (pageReady && node.View.Self?.IsAdmin == true && action?.action?.StartsWith("admin-", StringComparison.Ordinal) == true)
            {
                await Manage(action);
                return;
            }
            if (!pageReady || string.IsNullOrEmpty(action?.peer)) return;
            var target = node.View.Peers.FirstOrDefault(p => p.Id == action.peer && p.Id != Portable.UpdatePeer);
            if (target == null) { Notice("Устройство больше не доступно."); return; }
            if (node.View.Self?.IsAdmin != true && target.IsServer && (personal == null || !target.IsAdmin)) return;
            if (node.View.Self?.IsAdmin != true && target.IsAdmin && action.action is not ("file" or "dropped-file" or "send-staged" or "send-note" or "chat" or "services" or "recent-files" or "clipboard-send" or "run-chain"))
                return;
            switch (action.action)
            {
                case "desktop": desktop.Open(target, true); break;
                case "desktop-unattended":
                    if (node.View.Self?.IsAdmin == true) desktop.Open(target, true, true);
                    break;
                case "screen": desktop.Open(target, false); break;
                case "chat": await ShowChat(target); break;
                case "services": await BrowseServices(target); break;
                case "run-chain": await RunChain(target, action.steps); break;
                case "send-note":
                    var text = (await Ask("note", "Отправить владельцу", action: "Отправить"))?.value;
                    if (!string.IsNullOrWhiteSpace(text)) { node.QueueText(target, text.Trim()); Notice("Сообщение в очереди"); }
                    break;
                case "file": await SendFiles(target, null); break;
                case "recent-files":
                    var recent = await Task.Run(node.RecentInboxFiles);
                    var selected = await Choose("Недавние входящие", recent.Select(System.IO.Path.GetFileName).ToArray());
                    if (selected.HasValue) await SendFiles(target, new[] { recent[selected.Value] });
                    break;
                case "clipboard-send": await SendClipboard(target); break;
                case "dropped-file":
                    var dropped = DroppedPaths(args, directories: target.IsServer);
                    if (target.IsServer && dropped.Any(Directory.Exists)) await UploadCloud(dropped, false);
                    else await SendFiles(target, dropped);
                    break;
                case "send-staged":
                    if (stagedFiles.Length > 0 && await SendFiles(target, stagedFiles))
                    {
                        stagedFiles = Array.Empty<string>();
                        UpdateSelection();
                    }
                    break;
                case "ping":
                    if (checking) return;
                    checking = true;
                    try { Notice(target.Name + " · " + await Task.Run(() => node.Ping(target)) + " мс"); }
                    catch { node.Emit("unreachable", target.Id); throw; }
                    finally { checking = false; }
                    break;
            }
        }
        catch (Exception ex) when (!IsDisposed) { Notice(ex.GetBaseException().Message); }
    }

    private async Task Manage(ClientAction request)
    {
        switch (request.action)
        {
            case "admin-room":
                var room = await EnterName("Новая комната", null, "Устройства в комнате увидят только доступные им узлы.");
                if (!string.IsNullOrWhiteSpace(room)) await AdminAction("admin-room", null, room.Trim());
                return;
            case "admin-refresh":
                await AdminAction("admin-refresh");
                Notice("Клиенты получат запрос на проверку подписанного выпуска.");
                return;
            case "admin-server-control":
                var settings = await Task.Run(() => node.AdminCommand("admin-view"));
                RequireOk(settings);
                string toggle = settings.Unattended ? "off" : "on";
                string query = settings.Unattended ? "Отключить доступ без запроса к рабочему столу сервера?"
                    : "Разрешить этому ноутбуку подключаться к рабочему столу сервера без подтверждения?";
                if (await Ask("confirm", "Доступ к серверу", query, action: settings.Unattended ? "Отключить" : "Разрешить") != null)
                    await AdminAction("admin-server-control", null, toggle);
                return;
        }

        var catalog = await Task.Run(() => ReadAdministration());
        var selected = catalog.Contacts.FirstOrDefault(peer => peer.Id == request.peer);
        if (request.action == "admin-approve" || request.action == "admin-members")
        {
            var matches = catalog.Contacts.Where(peer => request.action == "admin-members" || peer.Pending).ToArray();
            var index = await Choose(request.action == "admin-members" ? "Устройства и комнаты" : "Заявки на подключение",
                matches.Select(peer => peer.Name + (peer.Pending ? " · заявка " + peer.Id.Substring(0, 6) :
                    " · " + (string.IsNullOrEmpty(peer.Room) ? "Без комнаты" : peer.Room) +
                    (peer.Version == null ? "" : " · " + peer.Version))).ToArray());
            if (!index.HasValue) return;
            selected = matches[index.Value];
        }
        if (selected == null) { Notice("Устройство больше не доступно."); return; }
        if (request.action == "admin-rename" || selected.Server || selected.Admin)
        {
            var value = await EnterName("Имя устройства", selected.Name, "Новое имя появится у участников сети.");
            if (!string.IsNullOrWhiteSpace(value)) await AdminAction("admin-rename", selected.Id, value.Trim());
            return;
        }
        if (request.action == "admin-revoke")
        {
            if (await Ask("confirm", "Отозвать доступ", "Устройство «" + selected.Name + "» потеряет доступ к сети.",
                action: "Отозвать", danger: true) != null)
                await AdminAction("admin-revoke", selected.Id);
            return;
        }
        var rooms = new[] { "Только сервер и админ" }.Concat(catalog.Rooms).ToArray();
        var chosen = await Choose(selected.Pending ? "Разрешить устройство в комнате" : "Комната устройства", rooms);
        if (chosen.HasValue)
            await AdminAction(selected.Pending ? "admin-approve" : "admin-move", selected.Id, chosen.Value == 0 ? "" : rooms[chosen.Value]);
    }

    private async Task ListCloud(bool shared, string folder, string after = null, string folderAfter = null)
    {
        var page = await Task.Run(() => node.CloudPage(after, shared, folder, folderAfter));
        cloudEntries = page.Files ?? Array.Empty<CloudEntry>();
        cloudAfter = page.After;
        cloudFolder = folder;
        cloudFolderAfter = page.FolderAfter;
        sharedCloud = shared;
        Post(new { kind = "cloud-list", entries = cloudEntries, more = cloudAfter != null, next = after != null,
            used = page.Offset, limit = page.Limit, folders = page.Folders, moreFolders = cloudFolderAfter != null,
            folder, shared, scope = page.Scope });
    }

    private async Task UploadCloud(string[] paths, bool staged, bool shared = false, string folder = null, bool directory = false)
    {
        if (fileBusy || paths?.Length == 0) return;
        string uploadDirectory = null;
        if (directory)
        {
            using (var dialog = new FolderBrowserDialog { Description = "Выберите папку для загрузки" })
            {
                if (dialog.ShowDialog(this) != DialogResult.OK) return;
                uploadDirectory = dialog.SelectedPath;
            }
        }
        else if (paths == null)
        {
            using (var dialog = new OpenFileDialog { Title = "Загрузить в личное облако", CheckFileExists = true, Multiselect = true })
            {
                if (dialog.ShowDialog(this) != DialogResult.OK) return;
                paths = dialog.FileNames;
            }
        }
        fileBusy = true;
        try
        {
            int done = 0;
            var targets = await Task.Run(() => (directory ? new[] { uploadDirectory } : paths.Take(128))
                .SelectMany(path => Directory.Exists(path) ? UploadPaths(path, folder) : new[] { (File: path, Folder: folder, Directory: false) }).ToArray());
            string relay = node.View.Peers.FirstOrDefault(peer => peer.IsServer)?.Id;
            var album = targets.Where(target => !target.Directory && new FileInfo(target.File).Length < 16L * 1024 * 1024).ToArray();
            string batch = album.Length > 1 ? Guid.NewGuid().ToString("N") : null;
            foreach (var target in targets)
            {
                if (target.Directory)
                {
                    await Task.Run(() => node.CloudCreateFolder(target.Folder, shared));
                    continue;
                }
                string path = target.File;
                Notice("Облако · загружаем " + Path.GetFileName(path));
                long size = new FileInfo(path).Length;
                string lane = Guid.NewGuid().ToString("N");
                bool laser = size >= 16L * 1024 * 1024;
                try
                {
                    await Task.Run(() => node.CloudUpload(path, shared, target.Folder, () =>
                    {
                        if (laser) pending.Enqueue(new OrganismSignal { kind = "transfer-out", peer = relay, data = "laser", lane = lane });
                    }));
                    if (!laser) pending.Enqueue(new OrganismSignal { kind = "sent", peer = relay,
                        data = batch == null ? "file" : "photos", size = batch == null ? size : 1, lane = lane, file = true,
                        batch = batch, batchCount = album.Length });
                }
                finally
                {
                    if (laser) pending.Enqueue(new OrganismSignal { kind = "transfer-out-end", peer = relay, data = "laser", lane = lane });
                }
                done++;
                if (staged) stagedFiles = stagedFiles.Where(file => !string.Equals(file, path, StringComparison.OrdinalIgnoreCase)).ToArray();
            }
            Notice(done == 0 ? "Папка создана в облаке" : "Сохранено в облаке · " + done);
        }
        finally
        {
            fileBusy = false;
            if (staged) UpdateSelection();
        }
    }

    private static (string File, string Folder, bool Directory)[] UploadPaths(string directory, string target)
    {
        string name = new DirectoryInfo(directory).Name;
        var queued = new System.Collections.Generic.Queue<(string Disk, string Folder)>();
        var files = new System.Collections.Generic.List<(string File, string Folder, bool Directory)>();
        queued.Enqueue((directory, string.IsNullOrEmpty(target) ? name : target + "/" + name));
        while (queued.Count > 0)
        {
            var item = queued.Dequeue();
            if (item.Folder.Length > 240 || item.Folder.Count(c => c == '/') >= 12)
                throw new IOException("Папка слишком глубоко вложена.");
            files.Add((null, item.Folder, true));
            foreach (string path in Directory.EnumerateFileSystemEntries(item.Disk))
            {
                var attributes = File.GetAttributes(path);
                if ((attributes & FileAttributes.ReparsePoint) != 0) continue;
                if ((attributes & FileAttributes.Directory) != 0) queued.Enqueue((path, item.Folder + "/" + Path.GetFileName(path)));
                else files.Add((path, item.Folder, false));
            }
        }
        return files.ToArray();
    }

    private async Task CloudFile(ClientAction request)
    {
        var entry = cloudEntries.FirstOrDefault(file => file.Id == request.peer);
        if (entry == null) return;
        fileBusy = true;
        try
        {
            if (request.action == "cloud-delete")
            {
                await Task.Run(() => node.CloudDelete(entry.Id, sharedCloud));
                Notice("Удалено из облака · " + entry.Name);
                await ListCloud(sharedCloud, cloudFolder);
                return;
            }
            using (var dialog = new SaveFileDialog { Title = "Скачать из личного облака", FileName = entry.Name, OverwritePrompt = true })
            {
                if (dialog.ShowDialog(this) != DialogResult.OK) return;
                Notice("Облако · скачиваем " + entry.Name);
                await Task.Run(() => node.CloudDownload(entry.Id, dialog.FileName, sharedCloud));
            }
            Notice("Скачано · " + entry.Name);
        }
        finally { fileBusy = false; }
    }

    private async Task DownloadCloudFolder()
    {
        using (var dialog = new FolderBrowserDialog { Description = "Куда сохранить папку из облака?" })
        {
            if (dialog.ShowDialog(this) != DialogResult.OK) return;
            string folder = cloudFolder, root = dialog.SelectedPath;
            bool shared = sharedCloud;
            fileBusy = true;
            try
            {
                Notice("Облако · скачиваем папку");
                var name = folder.Split('/').Last();
                int count = await Task.Run(() => DownloadTree(shared, folder, CloudDestination(root, name)));
                Notice("Папка скачана · " + count + " файлов");
            }
            finally { fileBusy = false; }
        }
    }

    private int DownloadTree(bool shared, string folder, string destination)
    {
        Directory.CreateDirectory(destination);
        if ((File.GetAttributes(destination) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Папка для скачивания ведёт в другое расположение.");
        int count = 0;
        var first = node.CloudPage(null, shared, folder);
        for (var page = first; ; page = node.CloudPage(page.After, shared, folder))
        {
            foreach (var file in page.Files)
            {
                string path = CloudDestination(destination, file.Name);
                int suffix = 2;
                while (File.Exists(path) || Directory.Exists(path))
                {
                    if (File.Exists(path) && Wire.IsHash(file.Hash) && SameCloudFile(path, file)) break;
                    path = CloudDestination(destination, Path.GetFileNameWithoutExtension(file.Name) + " (" + suffix++ + ")" + Path.GetExtension(file.Name));
                }
                if (!File.Exists(path)) node.CloudDownload(file.Id, path, shared);
                count++;
            }
            if (page.After == null) break;
        }
        for (var page = first; ; page = node.CloudPage(null, shared, folder, page.FolderAfter))
        {
            foreach (var child in page.Folders ?? Array.Empty<string>())
                count += DownloadTree(shared, folder + "/" + child, CloudDestination(destination, child));
            if (page.FolderAfter == null) break;
        }
        return count;
    }

    private static string CloudDestination(string directory, string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name is "." or ".." || name != Path.GetFileName(name) ||
            name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name != name.Trim() || name.EndsWith(".", StringComparison.Ordinal))
            throw new InvalidDataException("Облако прислало недопустимое имя файла или папки.");
        return Path.Combine(directory, name);
    }

    private static bool SameCloudFile(string path, CloudEntry entry)
    {
        var local = new FileInfo(path);
        if (local.Length != entry.Size || (local.Attributes & FileAttributes.ReparsePoint) != 0) return false;
        using (var file = local.OpenRead())
        using (var hash = System.Security.Cryptography.SHA256.Create())
            return string.Equals(Wire.Hex(hash.ComputeHash(file)), entry.Hash, StringComparison.OrdinalIgnoreCase);
    }

    private Reply ReadAdministration()
    {
        var members = new System.Collections.Generic.List<PortableContact>();
        string after = null;
        Reply reply;
        do
        {
            reply = node.AdminCommand("admin-view", after: after);
            RequireOk(reply);
            members.AddRange(reply.Contacts);
            if (reply.After != null && string.CompareOrdinal(reply.After, after) <= 0) throw new IOException("Список устройств повреждён.");
            after = reply.After;
        } while (after != null);
        reply.Contacts = members.ToArray();
        return reply;
    }

    private async Task AdminAction(string action, string peer = null, string value = null)
    {
        RequireOk(await Task.Run(() => node.AdminCommand(action, peer, value)));
        if (action == "admin-approve") revealPeer = peer;
        node.RequestRefresh();
        Notice("Изменения сохранены");
    }

    private static void RequireOk(Reply reply)
    {
        if (reply.Status != "ok") throw new IOException("Сервер отклонил действие · " + reply.Status);
    }

    private static string[] DroppedPaths(CoreWebView2WebMessageReceivedEventArgs args, bool directories = false) =>
        args.AdditionalObjects.Take(128).Select(item => item is CoreWebView2File file ? file.Path : (item as FileInfo)?.FullName)
            .Where(path => !string.IsNullOrEmpty(path) && Path.IsPathRooted(path) && (File.Exists(path) || directories && Directory.Exists(path))).ToArray();

    private void UpdateSelection() => Post(new { kind = "selection", count = stagedFiles.Length, photos = Node.ArePhotos(stagedFiles) });

    private async Task<ClientAction> Ask(string mode, string title, string detail = null, string value = null,
        string[] options = null, string action = null, bool danger = false, object history = null,
        bool streaming = false, string revealed = null, string peerId = null, bool? peerOnline = null)
    {
        if (!pageReady || dialogResponse != null || IsDisposed) return null;
        dialogId = Guid.NewGuid().ToString("N");
        dialogResponse = new TaskCompletionSource<ClientAction>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            Post(new { kind = "dialog", id = dialogId, mode, title, detail, value, options, action, danger, history, streaming, revealed, peerId, peerOnline });
            return await dialogResponse.Task;
        }
        finally { dialogId = null; dialogResponse = null; }
    }

    private async Task<string> EnterName(string title, string initial, string detail)
    {
        string value = (await Ask("name", title, detail, initial, action: "Сохранить"))?.value?.Trim();
        return value?.Length is > 0 and <= 64 && !value.Any(char.IsControl) ? value : null;
    }

    private async Task<int?> Choose(string title, string[] options)
    {
        if (options.Length == 0)
        {
            await Ask("info", title, "Список пока пуст.", action: "Готово");
            return null;
        }
        var result = await Ask("choice", title, options: options, action: "Выбрать");
        return int.TryParse(result?.value, out int index) && index >= 0 && index < options.Length ? index : (int?)null;
    }

    private async Task ShowDevices()
    {
        var devices = node.View.Peers.Where(peer => peer.Id != Portable.UpdatePeer).ToArray();
        var index = await Choose("Устройства", devices.Select(peer => peer.Name + (peer.IsServer ? " · Сервер" : "") +
            (node.IsReachable(peer) ? "" : " · Вне сети")).ToArray());
        if (index.HasValue) Post(new { kind = "focus-peer", peer = devices[index.Value].Id });
    }

    private async Task ProvideFragmentContext(string id)
    {
        if (string.IsNullOrEmpty(id) || id.Length > 48) return;
        fragmentRequest = id;
        fragmentFiles = Array.Empty<string>();
        string[] clipboardFiles = Array.Empty<string>();
        try { clipboardFiles = Clipboard.GetFileDropList().Cast<string>().Take(128).ToArray(); }
        catch (ExternalException) { }
        var selected = stagedFiles.Concat(clipboardFiles).ToArray();
        var files = demo == null ? await RecentShardSnapshot() : Array.Empty<string>();
        var candidates = await Task.Run(() => selected.Where(File.Exists).Concat(files)
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(512).ToArray());
        if (fragmentRequest != id || IsDisposed) return;
        fragmentFiles = candidates;
        Post(new { kind = "fragment-context", id, files = fragmentFiles.Select(Path.GetFileName).ToArray() });
    }

    private async Task<string[]> RecentShardSnapshot()
    {
        if (recentShardCache.Files != null && DateTime.UtcNow - recentShardCache.Time < TimeSpan.FromSeconds(15))
            return recentShardCache.Files;
        var scan = recentShardScan ??= Task.Run(() => RecentShardFiles.Read(node));
        try
        {
            var files = await scan;
            recentShardCache = (DateTime.UtcNow, files);
            return files;
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ExternalException || ex is ArgumentException)
        {
            return recentShardCache.Files ?? Array.Empty<string>();
        }
        finally { if (recentShardScan == scan) recentShardScan = null; }
    }

    private async Task DropFragmentFile(ClientAction action)
    {
        if (action.requestId != fragmentRequest || !int.TryParse(action.value, out int index) ||
            index < 0 || index >= fragmentFiles.Length || fileBusy) return;
        var path = fragmentFiles[index];
        fragmentRequest = null;
        if (!File.Exists(path)) { Notice("Файл перемещён или удалён."); return; }
        var self = node.View.Self;
        if (self == null) return;
        if (action.extra == "server")
        {
            if (node.IsPortable && node.View.RelayOnline && (self.IsServer ? action.peer == self.Id :
                node.View.Peers.Any(peer => peer.IsServer && peer.Id == action.peer)))
                await UploadCloud(new[] { path }, false);
        }
        else if (action.peer == self.Id)
        {
            fileBusy = true;
            try
            {
                string copy = await Task.Run(() => node.CopyIntoInbox(path, Path.GetFileName(path)));
                Notice("Во входящих · " + Path.GetFileName(copy));
            }
            finally { fileBusy = false; }
        }
        else
        {
            var target = node.View.Peers.FirstOrDefault(peer => peer.Id == action.peer && peer.Id != Portable.UpdatePeer && !peer.IsServer);
            if (target != null) await SendFiles(target, new[] { path });
        }
    }

    private void PresentIncoming()
    {
        if (incoming.IsEmpty) return;
        bool foreground = pageReady && Visible && WindowState != FormWindowState.Minimized && GetForegroundWindow() == Handle;
        if (!foreground && desktop.Hosting) return;
        var notices = new System.Collections.Generic.List<OrganismSignal>(16);
        while (notices.Count < 16 && incoming.TryDequeue(out var signal)) notices.Add(signal);
        if (notices.Count == 0) return;
        if (foreground) Post(new { kind = "incoming", items = notices });
        else
        {
            incomingOverlay ??= new IncomingOverlay(signal =>
            {
                if (signal.file) OpenIncoming(signal.peer, signal.messageId);
                else
                {
                    if (WindowState == FormWindowState.Minimized || !Visible) Restore();
                    else Activate();
                    pendingChatNotice = signal.peer;
                }
            });
            foreach (var signal in notices) incomingOverlay.Present(signal);
        }
    }

    private async Task OpenChatNotice(string peer)
    {
        var sender = node.View.Peers.FirstOrDefault(device => device.Id == peer);
        if (sender == null || chatPeer?.Id == sender.Id) return;
        dialogResponse?.TrySetResult(null);
        for (int attempt = 0; dialogResponse != null && attempt < 10; attempt++) await Task.Delay(25);
        if (!IsDisposed) await ShowChat(sender);
    }

    private void OpenIncoming(string peer, string id)
    {
        try
        {
            string path = node.IncomingFile(peer, id);
            if (path != null)
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", "/select," + Program.Quote(path)) { UseShellExecute = false });
            else if (node.Inbox != null && Directory.Exists(node.Inbox)) Program.Open(node.Inbox);
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is System.ComponentModel.Win32Exception)
        { if (pageReady) Notice("Не удалось открыть «Входящие»"); }
    }

    private void ExportServiceGuide()
    {
        using (var picker = new SaveFileDialog { FileName = "WindControl-подключение.md", Filter = "Markdown (*.md)|*.md", OverwritePrompt = true })
        {
            if (picker.ShowDialog(this) != DialogResult.OK) return;
            string guide = Encoding.UTF8.GetString(WebViewDependencies.Read("WindControl.ServiceGuide.md")).TrimStart('\uFEFF');
            File.WriteAllText(picker.FileName, guide + "\n## Этот компьютер\n\n- Профиль WindControl: `" +
                Path.Combine(root, "portable.json") + "`\n- WindControl: `" + System.Reflection.Assembly.GetExecutingAssembly().Location + "`\n", new UTF8Encoding(false));
            Notice("Инструкция сохранена");
        }
    }

    private async Task DiscoverServices()
    {
        if (checking) return;
        checking = true;
        var available = new System.Collections.Generic.List<Peer>();
        try
        {
            foreach (var group in node.View.Peers.Where(peer => !peer.IsServer && peer.Id != Portable.UpdatePeer && node.IsReachable(peer))
                .Select((peer, i) => new { peer, i }).GroupBy(item => item.i / 4))
            {
                var inspected = await Task.WhenAll(group.Select(async item =>
                {
                    try
                    {
                        var list = await Task.Run(() => node.ServiceRequest(item.peer, "service-list", new ServiceQuery()));
                        return list.Status == "ok" && list.Services?.Length > 0 ? item.peer : null;
                    }
                    catch (Exception ex) when (ex is IOException || ex is InvalidOperationException || ex is AggregateException ||
                        ex is System.Net.Sockets.SocketException || ex is System.Security.Authentication.AuthenticationException) { return null; }
                }));
                available.AddRange(inspected.Where(peer => peer != null));
            }
        }
        finally { checking = false; }
        if (available.Count == 0) { await Ask("info", "Сервисы сети", "Доступных публикаций пока нет. Сервис появится после того, как его владелец выдаст доступ.", action: "Готово"); return; }
        var chosen = await Choose("Сервисы сети", available.Select(peer => peer.Name).ToArray());
        if (chosen.HasValue) await BrowseServices(available[chosen.Value]);
    }

    private async Task LocalServices()
    {
        var known = await Task.Run(node.Services.Published);
        var options = new[] { "Загрузить манифест сервисов" }.Concat(known.Select(service => service.Name)).ToArray();
        var choice = await Choose("Мои сервисы", options);
        if (choice == null) return;
        if (choice == 0)
        {
            using (var picker = new OpenFileDialog { Filter = "Манифест WindControl (*.json)|*.json", CheckFileExists = true })
            {
                if (picker.ShowDialog(this) != DialogResult.OK) return;
                if (await Ask("info", "Опубликовать сервисы", "Список из выбранного файла заменит текущий. Доступ получат только перечисленные устройства и агенты.",
                    action: "Опубликовать") == null) return;
                await Task.Run(() => node.Services.Import(picker.FileName));
                Notice("Сервисы опубликованы");
            }
            return;
        }
        var service = known[choice.Value - 1];
        var optionsIndex = await Choose(service.Name, new[] { "Описание и доступ", "Внешний HTTP API", "Снять с публикации" });
        if (optionsIndex == 0)
            await Ask("info", service.Name, service.Help + "\nУстройств с доступом: " + service.AllowedDevices.Length +
                " · Разрешений агентов: " + service.Agents.Length, action: "Готово");
        else if (optionsIndex == 1) await ManageServiceApi(service);
        else if (optionsIndex == 2 && await Ask("info", "Снять с публикации", service.Name, action: "Снять", danger: true) != null)
        {
            await Task.Run(() => node.Services.Remove(service.Id));
            Notice("Сервис снят с публикации");
        }
    }

    private async Task ManageServiceApi(ServiceDefinition service)
    {
        if (!node.IsPortable) { Notice("Внешний API доступен через узел WindControl."); return; }
        var current = await Task.Run(() => node.AdminCommand("service-api-list"));
        RequireOk(current);
        bool admin = node.View.Self?.IsAdmin == true;
        var actions = new[] { "Создать ключ", "Отозвать ключ" };
        if (admin) actions = actions.Concat(new[] { "Публичный адрес" }).ToArray();
        var selected = await Choose("HTTP API · " + service.Name, actions);
        if (selected == null) return;
        if (selected == 2) { await ConfigurePublicApi(); return; }
        if (selected == 1)
        {
            var keys = (current.ApiKeys ?? Array.Empty<ServiceApiKeyInfo>()).Where(key => key.Service == service.Id).ToArray();
            var row = await Choose("Ключи · " + service.Name, keys.Select(key => key.Label + " · " +
                string.Join(", ", key.Operations)).ToArray());
            if (row.HasValue && await Ask("info", "Отозвать ключ", keys[row.Value].Label, action: "Отозвать", danger: true) != null)
            {
                RequireOk(await Task.Run(() => node.AdminCommand("service-api-revoke", target: keys[row.Value].Id)));
                Notice("Ключ отозван");
            }
            return;
        }
        if (string.IsNullOrEmpty(current.ApiBaseUrl))
        { Notice("Владелец узла должен подключить публичный HTTPS-адрес API."); return; }
        var choice = await Choose("Доступ к операциям",
            new[] { "Все текущие операции" }.Concat(service.Operations.Select(operation => operation.Method + " " + operation.Id)).ToArray());
        if (!choice.HasValue) return;
        var limits = await Choose("Ограничения ключа", new[]
        {
            "7 дней · 10 запросов в минуту", "30 дней · 60 запросов в минуту", "Без срока и отдельных квот"
        });
        if (!limits.HasValue) return;
        string label = await EnterName("Метка ключа", service.Name, "Например, имя получателя или название интеграции.");
        if (label == null) return;
        var operations = choice.Value == 0 ? service.Operations : new[] { service.Operations[choice.Value - 1] };
        var result = await Task.Run(() => node.AdminCommand("service-api-create", api: new ServiceApiRequest
        {
            Label = label, Service = service.Id, LifetimeDays = new[] { 7, 30, 0 }[limits.Value],
            RequestsPerMinute = new[] { 10, 60, 0 }[limits.Value],
            Operations = operations.Select(operation => new ServiceApiOperation
                { Id = operation.Id, Method = operation.Method, Fingerprint = ServiceRuntime.Fingerprint(operation) }).ToArray()
        }));
        RequireOk(result);
        Clipboard.SetText(result.ApiBaseUrl + Environment.NewLine + "Authorization: Bearer " + result.ApiToken);
        await Ask("info", "Адрес и ключ скопированы", "Передайте их получателю по доверенному каналу. Сам ключ показывается при создании.",
            action: "Готово");
    }

    private async Task ConfigurePublicApi()
    {
        var choice = await Choose("Публичный адрес API", new[]
            { "Опубликовать через Tailscale", "Подключить HTTPS-прокси", "Выключить HTTP API" });
        if (!choice.HasValue) return;
        string url = null;
        if (choice == 0 && await Ask("info", "Открыть HTTP API через Funnel",
            "Будет настроен отдельный публичный HTTPS-порт 10000. Каждая операция потребует действующий ключ.",
            action: "Включить") == null) return;
        if (choice == 1)
        {
            url = (await Ask("name", "Публичный адрес HTTPS", "Прокси должен передавать HTTP на 127.0.0.1:8874 на компьютере узла.",
                "https://api.example.org", action: "Сохранить"))?.value?.Trim();
            if (string.IsNullOrEmpty(url)) return;
        }
        if (choice == 2 && await Ask("info", "Выключить HTTP API", "Внешние вызовы перестанут работать до повторного включения.",
            action: "Выключить", danger: true) == null) return;
        string action = new[] { "service-api-funnel", "service-api-enable", "service-api-disable" }[choice.Value];
        var reply = await Task.Run(() => node.AdminCommand(action, value: url));
        if (reply.Status != "ok" && !string.IsNullOrEmpty(reply.Note)) { Notice(reply.Note); return; }
        RequireOk(reply);
        if (choice == 2) Notice("HTTP API выключен");
        else await Ask("info", "Адрес API", reply.ApiBaseUrl, action: "Готово");
    }

    private async Task BrowseServices(Peer peer)
    {
        var list = await Task.Run(() => node.ServiceRequest(peer, "service-list", new ServiceQuery()));
        RequireOk(list);
        var cards = list.Services ?? Array.Empty<ServiceCard>();
        var chosen = await Choose("Сервисы · " + peer.Name, cards.Select(card => card.Name + " · " + card.Version).ToArray());
        if (chosen == null) return;
        var card = cards[chosen.Value];
        var detail = await Task.Run(() => node.ServiceRequest(peer, "service-info", new ServiceQuery { Id = card.Id }));
        RequireOk(detail);
        var service = detail.Services.Single();
        var selected = await Choose(service.Name, new[] { "Описание сервиса" }.Concat(service.Operations.Select(operation => operation.Id + " · " + operation.Description)).ToArray());
        if (selected == null) return;
        if (selected == 0) { await Ask("info", service.Name, service.Help, action: "Готово", peerId: peer.Id); return; }
        var operation = service.Operations[selected.Value - 1];
        string body = null;
        if (operation.Method == "POST")
        {
            var input = await Ask("note", operation.Id, operation.Description, operation.Example ?? "{}", action: "Выполнить", peerId: peer.Id);
            if (input == null) return;
            body = input.value;
        }
        else if (await Ask("info", operation.Id, operation.Description, action: "Выполнить", peerId: peer.Id) == null) return;
        Notice("Запрос отправлен · " + service.Name);
        var result = await Task.Run(() => node.ServiceRequest(peer, "service-call",
            new ServiceQuery { Id = card.Id, Operation = operation.Id, Body = body }));
        if (result.Status != "ok")
        {
            await Ask("info", "Сервис не выполнил запрос", result.Status + (result.ServiceStatus > 0 ? " · HTTP " + result.ServiceStatus : ""), action: "Готово");
            return;
        }
        await Ask("note", "Результат · " + service.Name, "HTTP " + result.ServiceStatus,
            string.IsNullOrEmpty(result.ServiceBody) ? "Запрос выполнен" : result.ServiceBody, action: "Готово", peerId: peer.Id);
    }

    private async Task ChooseFileReceiver()
    {
        var devices = node.View.Peers.Where(peer => peer.Id != Portable.UpdatePeer && (!peer.IsServer || node.View.Self?.IsAdmin == true)).ToArray();
        var index = await Choose("Кому отправить файлы", devices.Select(peer => peer.Name).ToArray());
        if (index.HasValue && await SendFiles(devices[index.Value], stagedFiles))
        {
            stagedFiles = Array.Empty<string>();
            UpdateSelection();
        }
    }

    private async Task<bool> SendClipboard(Peer target)
    {
        if (Clipboard.ContainsFileDropList())
        {
            var files = Clipboard.GetFileDropList().Cast<string>().Where(File.Exists).Take(128).ToArray();
            if (files.Length == 0) { Notice("В буфере обмена нет файлов для отправки"); return false; }
            if (await Ask("info", "Отправить файлы из буфера", files.Length + " файлов · " + target.Name, action: "Отправить", peerId: target.Id) != null)
                return await SendFiles(target, files);
            return false;
        }
        string text = Clipboard.ContainsText() ? Clipboard.GetText() : null;
        if (string.IsNullOrWhiteSpace(text)) { Notice("Буфер обмена пуст"); return false; }
        if (text.Length > Wire.TextLimit) { Notice("Текст из буфера длиннее 16 000 символов"); return false; }
        var confirmed = await Ask("note", "Отправить текст из буфера", target.Name, text, action: "Отправить", peerId: target.Id);
        if (!string.IsNullOrWhiteSpace(confirmed?.value))
        {
            node.QueueText(target, confirmed.value);
            Notice("Сообщение в очереди");
            return true;
        }
        return false;
    }

    private async Task RunChain(Peer target, string[] steps)
    {
        var supported = new System.Collections.Generic.Dictionary<string, string>(StringComparer.Ordinal)
        { ["file"] = "Выбрать файлы", ["send-staged"] = "Отправить выбранные файлы", ["clipboard-send"] = "Отправить из буфера",
            ["ping"] = "Проверить связь", ["chat"] = "Открыть переписку" };
        bool restricted = target.IsAdmin && node.View.Self?.IsAdmin != true;
        if (steps is not { Length: >= 2 and <= 6 } || steps.Any(step => step == null || !supported.ContainsKey(step) || restricted && step == "ping"))
            return;
        if (await Ask("info", "Цепочка · " + target.Name, string.Join(" → ", steps.Select(step => supported[step])),
            action: "Выполнить", peerId: target.Id) == null) return;
        var files = stagedFiles;
        for (int i = 0; i < steps.Length; i++)
        {
            if (IsDisposed || !node.View.Peers.Any(peer => peer.Id == target.Id)) return;
            Notice((i + 1) + "/" + steps.Length + " · " + supported[steps[i]]);
            switch (steps[i])
            {
                case "file": if (!await SendFiles(target, null)) return; break;
                case "send-staged":
                    if (files.Length == 0 || !await SendFiles(target, files)) return;
                    stagedFiles = stagedFiles.Except(files, StringComparer.OrdinalIgnoreCase).ToArray();
                    UpdateSelection();
                    break;
                case "clipboard-send": if (!await SendClipboard(target)) return; break;
                case "ping": await Task.Run(() => node.Ping(target)); break;
                case "chat":
                    if (!restricted) { await ShowChat(target); break; }
                    var message = await Ask("note", "Отправить владельцу", action: "Отправить", peerId: target.Id);
                    if (string.IsNullOrWhiteSpace(message?.value)) return;
                    node.QueueText(target, message.value);
                    break;
            }
        }
        Notice("Цепочка завершена");
    }

    private ChatEntry[] ReadChat(string peer) => new[] { "received", "sent", "pending" }
        .SelectMany(area => node.History(area, peer, 24).Select(message => new ChatEntry(area, message)))
        .OrderByDescending(entry => entry.Message.Time).Take(24).Reverse().ToArray();

    private object ChatHistory(ChatEntry[] entries) => entries.Select(entry =>
    {
        var message = entry.Message;
        var offer = message.Offer;
        bool secret = offer.Presentation == "secret";
        string text = secret ? "Сообщение под паролем" : offer.Kind == "file" ? offer.Name : offer.Text ?? "";
        return new { id = offer.Id, peer = message.Peer, recipient = message.PeerName, secret, area = entry.Area, kind = offer.Kind,
            sending = entry.Area == "pending" && node.IsDispatching(message), bytes = offer.Kind == "file" ? offer.Size : 0,
            time = new DateTime(message.Time, DateTimeKind.Utc).ToLocalTime().ToString("HH:mm"),
            text = text.Length > 420 ? text.Substring(0, 420) + "…" : text };
    }).ToArray();

    private async Task ShowOutbox()
    {
        outboxOpen = true;
        outboxRevision = -1;
        outboxPage = 0;
        try { await Ask("outbox", "Исходящая очередь"); }
        finally { outboxOpen = false; }
    }

    private async Task UpdateOutbox(string id)
    {
        outboxReading = true;
        int revision = node.Revision;
        int page = outboxPage;
        try
        {
            var result = await Task.Run(() =>
            {
                var messages = node.History("pending").OrderBy(item => item.Time).ToArray();
                int current = Math.Min(page, Math.Max(0, (messages.Length - 1) / OutboxPageSize));
                int start = current * OutboxPageSize;
                var entries = messages.Skip(start).Take(OutboxPageSize).Select(item => new ChatEntry("pending", item)).ToArray();
                return (Current: current, More: start + OutboxPageSize < messages.Length, History: ChatHistory(entries));
            });
            if (IsDisposed || dialogId != id || page != outboxPage) return;
            outboxPage = result.Current;
            outboxRevision = revision;
            Post(new { kind = "outbox-history", id, history = result.History, previous = outboxPage > 0, more = result.More });
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
        {
            outboxRevision = revision;
            if (!IsDisposed) Notice(ex.GetBaseException().Message);
        }
        finally { outboxReading = false; }
    }

    private async Task UpdateChatHistory(Peer peer, string id)
    {
        chatReading = true;
        int revision = node.Revision;
        try
        {
            var history = await Task.Run(() => ChatHistory(ReadChat(peer.Id)));
            if (IsDisposed || dialogId != id) return;
            chatRevision = revision;
            Post(new { kind = "chat-history", id, history });
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
        {
            chatRevision = revision;
            if (!IsDisposed) Notice(ex.GetBaseException().Message);
        }
        finally { chatReading = false; }
    }

    private async Task ShowChat(Peer peer)
    {
        if (chatPeer != null) return;
        chatPeer = peer;
        string draft = "", stream = null, revealed = null, problem = null;
        int part = 0;
        try
        {
            while (!IsDisposed && pageReady)
            {
                chatRevision = node.Revision;
                var history = await Task.Run(() => ChatHistory(ReadChat(peer.Id)));
                var result = await Ask("chat", peer.Name, problem, draft, action: "Отправить",
                    history: history, streaming: stream != null, revealed: revealed, peerId: peer.Id, peerOnline: node.IsReachable(peer));
                revealed = problem = null;
                if (result == null) return;
                draft = result.value ?? "";
                if (draft.Length > Wire.TextLimit) { draft = draft.Substring(0, Wire.TextLimit); }
                try
                {
                    if (result.extra == "file")
                    {
                        await SendFiles(peer, null);
                        continue;
                    }
                    if (result.extra == "reveal")
                    {
                        var offer = await Task.Run(() => ReadChat(peer.Id).Select(entry => entry.Message.Offer)
                            .FirstOrDefault(candidate => candidate.Id == result.messageId && candidate.Presentation == "secret"));
                        if (offer == null || string.IsNullOrEmpty(result.password) || result.password.Length > 256) continue;
                        revealed = await Task.Run(() => SecretEnvelope.Unseal(offer.Text, result.password));
                        continue;
                    }
                    if (result.extra == "finish" && stream != null)
                    {
                        node.QueueText(peer, draft, stream, part + 1, true);
                        stream = null;
                        draft = "";
                        continue;
                    }
                    if (string.IsNullOrWhiteSpace(draft)) continue;
                    if (!string.IsNullOrEmpty(result.password))
                    {
                        if (result.password.Length > 256) throw new InvalidDataException("Слишком длинный пароль.");
                        var ciphertext = await Task.Run(() => SecretEnvelope.Seal(draft, result.password));
                        node.QueueSecret(peer, ciphertext);
                    }
                    else
                    {
                        if (result.extra == "stream" && stream == null) { stream = Guid.NewGuid().ToString("N"); part = 0; }
                        node.QueueText(peer, draft, stream, stream == null ? 0 : part + 1);
                        if (stream != null) part++;
                    }
                    draft = "";
                }
                catch (Exception ex) when (ex is IOException || ex is ArgumentException || ex is FormatException ||
                    ex is UnauthorizedAccessException || ex is System.Security.Cryptography.CryptographicException)
                { problem = ex.GetBaseException().Message; }
            }
        }
        finally
        {
            chatPeer = null;
            if (!IsDisposed && pageReady) Post(new { kind = "chat-close" });
            if (stream != null && !IsDisposed)
                try { node.QueueText(peer, "", stream, part + 1, true); } catch (IOException) { }
        }
    }

    private sealed class ChatEntry
    {
        public readonly string Area;
        public readonly Message Message;
        public ChatEntry(string area, Message message) { Area = area; Message = message; }
    }

    private async Task<bool> SendFiles(Peer peer, string[] paths)
    {
        if (fileBusy || paths?.Length == 0) return false;
        fileBusy = true;
        try
        {
            if (paths == null)
            {
                using (var dialog = new OpenFileDialog { Title = "Отправить файлы · " + peer.Name, CheckFileExists = true, Multiselect = true })
                {
                    if (dialog.ShowDialog(this) != DialogResult.OK) return false;
                    paths = dialog.FileNames;
                }
            }
            Notice("Готовим отправку · " + peer.Name + "…");
            await Task.Run(() => node.QueueFiles(peer, paths));
            Notice("В исходящей очереди · " + paths.Length);
            return true;
        }
        finally { fileBusy = false; }
    }

    private void Post<T>(T message)
    {
        if (!IsDisposed && web.CoreWebView2 != null) web.CoreWebView2.PostWebMessageAsJson(Wire.Json(message));
    }

    private void Notice(string text) => Post(new { kind = "notice", text });

    private void Restore()
    {
        Show();
        WindowState = FormWindowState.Normal;
        Activate();
    }

    private sealed class ClientAction
    {
        public string action { get; set; }
        public string peer { get; set; }
        public string requestId { get; set; }
        public bool cancelled { get; set; }
        public string value { get; set; }
        public string extra { get; set; }
        public string password { get; set; }
        public string messageId { get; set; }
        public string[] steps { get; set; }
    }
}
