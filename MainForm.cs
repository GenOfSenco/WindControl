using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace WindControl;

internal sealed class MainForm : Form
{
    private static readonly Color Canvas = Color.FromArgb(17, 23, 31);
    private static readonly Color Sidebar = Color.FromArgb(23, 32, 42);
    private static readonly Color Surface = Color.FromArgb(28, 38, 50);
    private static readonly Color Accent = Color.FromArgb(118, 231, 189);
    private static readonly Color Ink = Color.FromArgb(231, 240, 247);
    private static readonly Color Muted = Color.FromArgb(159, 174, 193);
    private readonly Node node;
    private readonly string root;
    private readonly string launcher;
    private readonly ListBox devices = new ListBox();
    private readonly ListView history = new ListView();
    private readonly TextBox compose = new TextBox();
    private readonly TextBox detail = new TextBox();
    private readonly Label composeLabel = TextLabel("Сообщение · Enter для отправки", 10, Muted);
    private readonly Label title = TextLabel("Выберите устройство", 20, Ink, true);
    private readonly Label connection = TextLabel("", 10, Muted);
    private readonly Label network = TextLabel("", 10, Muted);
    private readonly Label activity = TextLabel("", 9, Muted);
    private readonly Label update = TextLabel("", 9, Muted);
    private readonly Button send = ButtonFor("Отправить", true);
    private readonly Button file = ButtonFor("Файл…");
    private readonly Button live = ButtonFor("Поток");
    private readonly Button finish = ButtonFor("Завершить");
    private readonly Button save = ButtonFor("Сохранить файл…");
    private readonly Button reveal = ButtonFor("Расшифровать…");
    private readonly Button diagnose = ButtonFor("Замер связи");
    private readonly Timer timer = new Timer { Interval = 500 };
    private readonly NotifyIcon tray;
    private TableLayoutPanel conversation;
    private string streamId;
    private int streamPart;
    private string historyPeer;
    private int historyRevision = -1;
    private bool preparingFile;
    private bool measuring;
    private DateTime nextRestart;

    internal bool CanRestart => !preparingFile && !measuring && streamId == null && compose.TextLength == 0 && !node.TransferInProgress;

    private Peer Selected => (devices.SelectedItem as DeviceRow)?.Peer;

    public MainForm(Node node, string root, string readiness, string demo, string launcher = null,
        string initialPeer = null, bool initialStream = false, bool auxiliary = false)
    {
        this.node = node;
        this.root = root;
        this.launcher = launcher;
        Text = demo == null ? "WindControl" : "WindControl · " + Peers.Demo(demo).Self.Name;
        ClientSize = new Size(1000, 660);
        MinimumSize = new Size(790, 560);
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Canvas;
        ForeColor = Ink;
        Font = new Font("Segoe UI", 10);
        Icon = Program.WindowIcon;

        var layout = Grid(2, 1);
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 250));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.Controls.Add(BuildSidebar(), 0, 0);
        layout.Controls.Add(BuildConversation(), 1, 0);
        Controls.Add(layout);

        ContextMenuStrip menu = null;
        if (!auxiliary)
        {
            menu = new ContextMenuStrip();
            menu.Items.Add("Открыть", null, (_, __) => Restore());
            menu.Items.Add("Выход", null, (_, __) => Close());
            tray = new NotifyIcon { Text = Text, Icon = Icon, ContextMenuStrip = menu, Visible = true };
            tray.DoubleClick += (_, __) => Restore();
            Resize += (_, __) => { if (WindowState == FormWindowState.Minimized) Hide(); };
        }
        FormClosed += (_, __) => { timer.Stop(); timer.Dispose(); tray?.Dispose(); menu?.Dispose(); };

        devices.SelectedIndexChanged += (_, __) => RefreshConversation();
        history.SelectedIndexChanged += (_, __) => ShowSelection();
        send.Click += (_, __) => SendText(false);
        finish.Click += (_, __) => SendText(true);
        file.Click += async (_, __) => await AttachFile();
        live.Click += (_, __) => StartStream();
        save.Click += async (_, __) => await SaveFile();
        reveal.Click += (_, __) =>
        {
            if (history.SelectedItems.Count == 0) return;
            var offer = ((HistoryRow)history.SelectedItems[0].Tag).Message.Offer;
            if (offer.Presentation != "secret") return;
            var password = ClientDialogs.TextEntry(this, "Пароль сообщения", masked: true);
            if (password == null) return;
            try { detail.Text = SecretEnvelope.Unseal(offer.Text, password); }
            catch (Exception ex) { activity.Text = ex.GetBaseException().Message; }
        };
        diagnose.Click += async (_, __) => await Measure();
        compose.KeyDown += (_, args) =>
        {
            if (args.KeyCode != Keys.Enter || args.Shift || !send.Enabled) return;
            args.SuppressKeyPress = true;
            SendText(false);
        };

        Shown += (_, __) =>
        {
            RefreshView();
            if (initialPeer != null)
                for (int i = 0; i < devices.Items.Count; i++)
                    if (((DeviceRow)devices.Items[i]).Peer.Id == initialPeer) { devices.SelectedIndex = i; break; }
            if (initialStream && Selected != null) StartStream();
            timer.Tick += (_, __) => RefreshView();
            if (readiness != null) timer.Tick += MarkReady;
            timer.Start();
        };

        void MarkReady(object sender, EventArgs args)
        {
            Storage.Save(readiness, Releases.VersionNumber.ToString());
            timer.Tick -= MarkReady;
        }
    }

    private Control BuildSidebar()
    {
        var panel = Grid(1, 6);
        panel.BackColor = Sidebar;
        panel.Padding = new Padding(18, 19, 18, 14);
        panel.RowStyles.Add(new RowStyle(SizeType.Absolute, 49));
        panel.RowStyles.Add(new RowStyle(SizeType.Absolute, 41));
        panel.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        panel.RowStyles.Add(new RowStyle(SizeType.Absolute, 40));
        panel.RowStyles.Add(new RowStyle(SizeType.Absolute, 45));
        panel.RowStyles.Add(new RowStyle(SizeType.Absolute, 45));
        panel.Controls.Add(TextLabel("WindControl", 16, Accent, true), 0, 0);
        panel.Controls.Add(TextLabel("Устройства", 12, Ink, true), 0, 1);

        devices.Dock = DockStyle.Fill;
        devices.BorderStyle = BorderStyle.None;
        devices.BackColor = Sidebar;
        devices.ForeColor = Ink;
        devices.DrawMode = DrawMode.OwnerDrawFixed;
        devices.ItemHeight = 54;
        devices.IntegralHeight = false;
        devices.AccessibleName = "Устройства приватной сети";
        devices.DrawItem += DrawDevice;
        panel.Controls.Add(devices, 0, 2);
        network.AutoEllipsis = true;
        panel.Controls.Add(network, 0, 3);

        var refresh = ButtonFor("Обновить");
        refresh.Dock = DockStyle.Fill;
        refresh.Click += (_, __) =>
        {
            activity.Text = "Проверяем устройства и доступность обновлений…";
            node.RequestRefresh();
        };
        panel.Controls.Add(refresh, 0, 4);
        var setup = ButtonFor(node.IsPortable ? "Папка данных ↗" : "Настроить Tailscale ↗");
        setup.Dock = DockStyle.Fill;
        setup.Click += (_, __) =>
        {
            try { Program.Open(node.IsPortable ? root : node.View.Self == null ? "https://tailscale.com/download/windows" : "https://console.tailscale.com/admin/machines"); }
            catch (Exception ex) { activity.Text = ex.GetBaseException().Message; }
        };
        panel.Controls.Add(setup, 0, 5);
        return panel;
    }

    private Control BuildConversation()
    {
        var panel = conversation = Grid(1, 10);
        panel.Padding = new Padding(24, 17, 24, 12);
        foreach (var row in new[] { 41, 28, -1, 0, 0, 30, 80, 46, 26, 22 })
            panel.RowStyles.Add(new RowStyle(row < 0 ? SizeType.Percent : SizeType.Absolute, row < 0 ? 100 : row));
        panel.Controls.Add(title, 0, 0);
        panel.Controls.Add(connection, 0, 1);

        history.Dock = DockStyle.Fill;
        history.BackColor = Surface;
        history.ForeColor = Ink;
        history.BorderStyle = BorderStyle.None;
        history.View = System.Windows.Forms.View.Details;
        history.FullRowSelect = true;
        history.HeaderStyle = ColumnHeaderStyle.None;
        history.HideSelection = false;
        history.MultiSelect = false;
        history.AccessibleName = "История переписки и передач";
        history.Columns.Add("Время", 63);
        history.Columns.Add("Направление", 74);
        history.Columns.Add("Содержимое", 350);
        history.Columns.Add("Статус", 152);
        history.Resize += (_, __) => history.Columns[2].Width = Math.Max(150, history.ClientSize.Width - 310);
        panel.Controls.Add(history, 0, 2);

        StyleEditor(detail);
        detail.ReadOnly = true;
        detail.AccessibleName = "Содержимое выбранного сообщения";
        panel.Controls.Add(detail, 0, 3);
        save.Visible = false;
        reveal.Visible = false;
        var fileActions = Actions(save, reveal);
        panel.Controls.Add(fileActions, 0, 4);
        panel.Controls.Add(composeLabel, 0, 5);

        StyleEditor(compose);
        compose.MaxLength = Wire.TextLimit;
        compose.AccessibleName = "Текст сообщения или фрагмента";
        panel.Controls.Add(compose, 0, 6);
        panel.Controls.Add(Actions(send, file, live, finish, diagnose), 0, 7);
        activity.AutoEllipsis = true;
        update.AutoEllipsis = true;
        panel.Controls.Add(activity, 0, 8);
        panel.Controls.Add(update, 0, 9);
        return panel;
    }

    private void RefreshView()
    {
        var view = node.View;
        var selected = Selected?.Id;
        network.Text = view.Self == null ? view.Status : view.Self.Name + " · " + view.Status;
        network.ForeColor = view.Self == null ? Muted : Accent;
        var rows = view.Peers.Where(peer => peer.Id != Portable.UpdatePeer).Select(peer => new DeviceRow { Peer = peer, Ready = node.IsReachable(peer) }).ToArray();
        bool same = devices.Items.Count == rows.Length;
        for (int i = 0; same && i < rows.Length; i++)
        {
            var old = (DeviceRow)devices.Items[i];
            same = old.Peer.Id == rows[i].Peer.Id && old.Peer.Name == rows[i].Peer.Name &&
                old.Peer.Online == rows[i].Peer.Online && old.Ready == rows[i].Ready;
        }
        if (!same)
        {
            devices.BeginUpdate();
            devices.Items.Clear();
            devices.Items.AddRange(rows);
            devices.SelectedIndex = Array.FindIndex(rows, row => row.Peer.Id == selected);
            if (devices.SelectedIndex < 0 && rows.Length == 1) devices.SelectedIndex = 0;
            devices.EndUpdate();
        }

        update.Text = node.UpdateStatus ?? (releaseNotice ?? ("Версия " + Releases.VersionNumber.ToString(3)));
        RefreshConversation();
        TryApply();
    }

    private void TryApply()
    {
        if (launcher == null || !node.ReleaseReady || !CanRestart || DateTime.UtcNow < nextRestart) return;
        try
        {
            if (Releases.Staged(root) == null) return;
            Program.Restart(launcher, root);
            Close();
        }
        catch (Exception ex) { activity.Text = ex.GetBaseException().Message; nextRestart = DateTime.UtcNow.AddMinutes(1); }
    }

    private string cachedNotice;
    private string releaseNotice => cachedNotice ?? (cachedNotice = Releases.State(root).Notice ?? "Версия " + Releases.VersionNumber.ToString(3));

    private void RefreshConversation()
    {
        var peer = Selected;
        bool selectionChanged = historyPeer != peer?.Id;
        if (selectionChanged && streamId != null) ResetStream();
        title.Text = peer?.Name ?? "Выберите устройство";
        connection.Text = peer == null ? (node.IsPortable ? node.View.Status : "Войдите на другом устройстве в эту же сеть и откройте WindControl.")
            : node.IsReachable(peer) ? "WindControl доступен" : "WindControl не отвечает · сообщения будут ждать в очереди";
        compose.Enabled = send.Enabled = file.Enabled = live.Enabled = peer != null;
        file.Enabled &= !preparingFile;
        diagnose.Enabled = !measuring && peer != null && node.IsReachable(peer);
        finish.Visible = streamId != null;
        live.Enabled &= streamId == null;
        composeLabel.Text = streamId == null ? "Сообщение · Enter для отправки" : "Фрагмент " + (streamPart + 1) + " · Enter для отправки";
        send.Text = streamId == null ? "Отправить" : "Отправить фрагмент";

        if (selectionChanged || historyRevision != node.Revision)
        {
            historyPeer = peer?.Id;
            historyRevision = node.Revision;
            LoadHistory(peer);
        }
        foreach (ListViewItem row in history.Items)
        {
            var entry = (HistoryRow)row.Tag;
            if (entry.Area != "pending" || entry.Message.Offer.Kind != "file") continue;
            long offset = node.Progress(entry.Message);
            if (offset > 0) row.SubItems[3].Text = ((double)offset / entry.Message.Offer.Size).ToString("P0");
        }
    }

    private void LoadHistory(Peer peer)
    {
        var previous = history.SelectedItems.Count == 0 ? null : ((HistoryRow)history.SelectedItems[0].Tag).Message.Offer.Id;
        history.BeginUpdate();
        history.Items.Clear();
        if (peer != null)
        {
            var items = new[] { "received", "sent", "pending" }.SelectMany(area => node.History(area, peer.Id, 250)
                .Select(message => new HistoryRow { Area = area, Message = message }))
                .OrderByDescending(entry => entry.Message.Time).Take(250).Reverse();
            foreach (var entry in items)
            {
                var message = entry.Message;
                var offer = message.Offer;
                string text = offer.Presentation == "secret" ? "Защищённое сообщение" :
                    offer.Kind == "file" ? offer.Name + "  ·  " + FormatBytes(offer.Size) :
                    offer.Kind == "fragment" ? "Поток / " + offer.Part + (offer.End ? " · конец" : "") + "   " + offer.Text : offer.Text;
                var item = new ListViewItem(new[] { new DateTime(message.Time, DateTimeKind.Utc).ToLocalTime().ToString("HH:mm"),
                    entry.Area == "received" ? "Вход" : "Вы", text.Replace('\r', ' ').Replace('\n', ' '),
                    entry.Area == "pending" ? (node.Issue(message) == null ? "В очереди" : "Повтор по сети") :
                        entry.Area == "received" ? "Получено" : "Доставлено" }) { Tag = entry };
                history.Items.Add(item);
                if (offer.Id == previous) item.Selected = true;
            }
            if (history.Items.Count > 0 && history.SelectedItems.Count == 0) history.Items[history.Items.Count - 1].EnsureVisible();
        }
        history.EndUpdate();
        ShowSelection();
    }

    private void ShowSelection()
    {
        var entry = history.SelectedItems.Count == 0 ? null : (HistoryRow)history.SelectedItems[0].Tag;
        var offer = entry?.Message.Offer;
        save.Visible = entry?.Area == "received" && offer.Kind == "file";
        reveal.Visible = offer?.Presentation == "secret";
        conversation.RowStyles[3].Height = entry == null ? 0 : 78;
        conversation.RowStyles[4].Height = save.Visible || reveal.Visible ? 42 : 0;
        detail.Text = offer == null ? "" : offer.Presentation == "secret" ? "Введите пароль отправителя." :
            offer.Kind == "file" ? offer.Name + "\r\n" + FormatBytes(offer.Size) : offer.Text;
        if (entry?.Area == "pending" && node.Issue(entry.Message) is string issue) detail.AppendText("\r\n" + issue);
    }

    private void SendText(bool end)
    {
        var peer = Selected;
        var text = compose.Text;
        if (peer == null || (!end && string.IsNullOrWhiteSpace(text))) return;
        try
        {
            node.QueueText(peer, text, streamId, streamPart + 1, end);
            if (streamId != null) streamPart++;
            if (end) ResetStream();
            compose.Clear();
            activity.Text = end ? "Последний фрагмент поставлен в очередь" : "Сохранено в исходящую очередь";
            compose.Focus();
            RefreshConversation();
        }
        catch (Exception ex) { activity.Text = ex.GetBaseException().Message; }
    }

    private void StartStream()
    {
        streamId = Guid.NewGuid().ToString("N");
        streamPart = 0;
        activity.Text = "Поток открыт · Enter отправляет очередной фрагмент";
        RefreshConversation();
        compose.Focus();
    }

    private void ResetStream() { streamId = null; streamPart = 0; }

    private async Task AttachFile()
    {
        var peer = Selected;
        if (peer == null || preparingFile) return;
        using (var dialog = new OpenFileDialog { Title = "Выберите файл для " + peer.Name, CheckFileExists = true })
        {
            if (dialog.ShowDialog(this) != DialogResult.OK) return;
            preparingFile = true;
            file.Enabled = false;
            activity.Text = "Готовим локальную копию и проверяем файл…";
            try
            {
                var path = dialog.FileName;
                await Task.Run(() => node.QueueFile(peer, path));
                activity.Text = "Файл сохранён в исходящую очередь";
            }
            catch (Exception ex) { activity.Text = ex.GetBaseException().Message; }
            finally { preparingFile = false; RefreshConversation(); }
        }
    }

    private async Task SaveFile()
    {
        if (history.SelectedItems.Count == 0) return;
        var entry = (HistoryRow)history.SelectedItems[0].Tag;
        if (entry.Area != "received" || entry.Message.Offer.Kind != "file") return;
        using (var dialog = new SaveFileDialog { FileName = entry.Message.Offer.Name, Title = "Сохранить полученный файл", OverwritePrompt = true })
        {
            if (dialog.ShowDialog(this) != DialogResult.OK) return;
            try
            {
                string destination = dialog.FileName;
                await Task.Run(() => File.Copy(node.Store.Payload(entry.Message, true), destination, true));
                activity.Text = "Файл сохранён";
            }
            catch (Exception ex) { activity.Text = ex.GetBaseException().Message; }
        }
    }

    private async Task Measure()
    {
        var peer = Selected;
        if (peer == null || measuring) return;
        measuring = true;
        diagnose.Enabled = false;
        activity.Text = "Измеряем задержку и передаём по 16 МБ в каждую сторону…";
        try { activity.Text = peer.Name + " · " + await Task.Run(() => node.Measure(peer)); }
        catch (Exception ex) { activity.Text = "Замер не завершён · " + ex.GetBaseException().Message; }
        finally { measuring = false; RefreshConversation(); }
    }

    private void Restore()
    {
        Show();
        WindowState = FormWindowState.Normal;
        Activate();
    }

    private void DrawDevice(object sender, DrawItemEventArgs args)
    {
        if (args.Index < 0) return;
        var row = (DeviceRow)devices.Items[args.Index];
        var bounds = args.Bounds;
        bool active = (args.State & DrawItemState.Selected) != 0;
        using (var fill = new SolidBrush(active ? Surface : Sidebar)) args.Graphics.FillRectangle(fill, bounds);
        using (var dot = new SolidBrush(row.Ready ? Accent : Muted)) args.Graphics.FillEllipse(dot, bounds.X + 10, bounds.Y + 13, 8, 8);
        TextRenderer.DrawText(args.Graphics, row.Peer.Name, Font, new Rectangle(bounds.X + 29, bounds.Y + 6, bounds.Width - 35, 22), Ink, TextFormatFlags.EndEllipsis);
        TextRenderer.DrawText(args.Graphics, row.Ready ? "Доступен" : row.Peer.Online ? "Ждёт клиента" : "Вне сети", Font,
            new Rectangle(bounds.X + 29, bounds.Y + 28, bounds.Width - 35, 22), row.Ready ? Accent : Muted, TextFormatFlags.EndEllipsis);
        if ((args.State & DrawItemState.Focus) != 0) args.DrawFocusRectangle();
    }

    private static string FormatBytes(long bytes) => bytes < 1024 ? bytes + " Б" : bytes < 1024 * 1024 ? (bytes / 1024.0).ToString("0.#") + " КБ" :
        bytes < 1024L * 1024 * 1024 ? (bytes / 1048576.0).ToString("0.#") + " МБ" : (bytes / 1073741824.0).ToString("0.##") + " ГБ";

    private static void StyleEditor(TextBox text)
    {
        text.Dock = DockStyle.Fill;
        text.Multiline = true;
        text.ScrollBars = ScrollBars.Vertical;
        text.BorderStyle = BorderStyle.FixedSingle;
        text.BackColor = Surface;
        text.ForeColor = Ink;
        text.Margin = new Padding(0, 5, 0, 0);
    }

    private static TableLayoutPanel Grid(int columns, int rows) => new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = columns, RowCount = rows, Margin = Padding.Empty };
    private static Label TextLabel(string text, int size, Color color, bool bold = false) => new Label { Text = text, Dock = DockStyle.Fill,
        Margin = Padding.Empty, TextAlign = ContentAlignment.MiddleLeft, ForeColor = color, Font = new Font("Segoe UI", size, bold ? FontStyle.Bold : FontStyle.Regular) };
    private static Button ButtonFor(string text, bool primary = false)
    {
        var button = new Button { Text = text, AutoSize = true, Padding = new Padding(10, 0, 10, 0), FlatStyle = FlatStyle.Flat,
            ForeColor = primary ? Canvas : Ink, BackColor = primary ? Accent : Surface, Height = 34, Margin = new Padding(0, 5, 8, 0) };
        button.FlatAppearance.BorderSize = 0;
        return button;
    }
    private static FlowLayoutPanel Actions(params Button[] actions)
    {
        var panel = new FlowLayoutPanel { Dock = DockStyle.Fill, Margin = Padding.Empty, WrapContents = false };
        panel.Controls.AddRange(actions);
        return panel;
    }
    private sealed class DeviceRow
    {
        public Peer Peer { get; set; }
        public bool Ready { get; set; }
        public override string ToString() => Peer.Name + (Ready ? " · Доступен" : " · Ожидает");
    }
    private sealed class HistoryRow { public Message Message; public string Area; }
}
