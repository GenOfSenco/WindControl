using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace WindControl;

internal class DesktopOverlay : Form
{
    protected DesktopOverlay()
    {
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        TopMost = true;
        DoubleBuffered = true;
        BackColor = Color.FromArgb(19, 23, 30);
        ForeColor = Color.FromArgb(218, 228, 242);
    }

    protected override bool ShowWithoutActivation => true;
    protected override CreateParams CreateParams
    {
        get { var options = base.CreateParams; options.ExStyle |= 0x08000080; return options; }
    }

    protected bool ExcludeFromCapture() => SetWindowDisplayAffinity(Handle, 0x11);

    [DllImport("user32.dll")] private static extern bool SetWindowDisplayAffinity(IntPtr window, uint affinity);

    internal static GraphicsPath Rounded(Rectangle area, int radius)
    {
        int d = Math.Min(radius * 2, Math.Min(area.Width, area.Height));
        var path = new GraphicsPath();
        path.AddArc(area.Left, area.Top, d, d, 180, 90);
        path.AddArc(area.Right - d, area.Top, d, d, 270, 90);
        path.AddArc(area.Right - d, area.Bottom - d, d, d, 0, 90);
        path.AddArc(area.Left, area.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }
}

internal sealed class DesktopSessionBadge : DesktopOverlay
{
    private static readonly Rectangle StopArea = new Rectangle(8, 24, 28, 28);
    private readonly Action stop;
    private Point? dragOffset;
    private bool stopPressed;
    private long position;
    private int visibleLocally;

    public DesktopSessionBadge(string name, bool control, Action stop)
    {
        this.stop = stop;
        Text = "WindControl · " + (control ? "Удалённое управление" : "Просмотр экрана");
        AccessibleName = Text;
        Opacity = 0.79;
        ClientSize = new Size(44, 58);
        Rectangle area = Screen.PrimaryScreen.WorkingArea;
        Location = new Point(area.Right - Width - 11, area.Top + 10);
        using (var shape = DropShape()) Region = new Region(shape);
        AccessibleDescription = name + " · верхняя часть для перетаскивания, круг для завершения сеанса";
        RecordPosition();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        ExcludeFromCapture();
    }

    protected override void OnShown(EventArgs e)
    {
        ExcludeFromCapture();
        base.OnShown(e);
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        Volatile.Write(ref visibleLocally, Visible ? 1 : 0);
    }

    protected override void OnLocationChanged(EventArgs e)
    {
        base.OnLocationChanged(e);
        RecordPosition();
    }

    private void RecordPosition() => Interlocked.Exchange(ref position, ((long)Left << 32) | (uint)Top);

    internal bool BlocksRemotePress(Point point)
    {
        if (Volatile.Read(ref visibleLocally) == 0) return false;
        long packed = Interlocked.Read(ref position);
        return new Rectangle((int)(packed >> 32), (int)packed, 44, 58).Contains(point);
    }

    private static GraphicsPath DropShape()
    {
        var path = new GraphicsPath();
        path.StartFigure();
        path.AddBezier(22, 1, 13, 1, 11, 8, 7, 18);
        path.AddBezier(7, 18, 3, 26, 1, 30, 1, 38);
        path.AddBezier(1, 38, 1, 51, 10, 57, 22, 57);
        path.AddBezier(22, 57, 34, 57, 43, 51, 43, 38);
        path.AddBezier(43, 38, 43, 30, 41, 26, 37, 18);
        path.AddBezier(37, 18, 33, 8, 31, 1, 22, 1);
        path.CloseFigure();
        return path;
    }

    private static bool InStop(Point point)
    {
        int x = point.X - 22, y = point.Y - 38;
        return x * x + y * y <= 14 * 14;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var canvas = e.Graphics;
        canvas.SmoothingMode = SmoothingMode.AntiAlias;
        using (var shape = DropShape())
        using (var fill = new LinearGradientBrush(ClientRectangle, Color.FromArgb(42, 48, 62),
            Color.FromArgb(14, 17, 24), 90f))
        using (var border = new Pen(Color.FromArgb(135, 147, 167)))
        using (var dot = new SolidBrush(Color.FromArgb(186, 200, 220)))
        using (var button = new SolidBrush(InStop(PointToClient(Cursor.Position)) ? Color.FromArgb(170, 88, 100) : Color.FromArgb(115, 59, 71)))
        {
            canvas.FillPath(fill, shape);
            canvas.DrawPath(border, shape);
            for (int row = 0; row < 2; row++)
                for (int col = 0; col < 3; col++)
                    canvas.FillEllipse(dot, 15 + col * 6, 12 + row * 5, 3, 3);
            canvas.FillEllipse(button, StopArea);
            canvas.FillRectangle(Brushes.WhiteSmoke, 18, 34, 8, 8);
        }
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left) return;
        stopPressed = InStop(e.Location);
        if (!stopPressed && e.Y < StopArea.Top) dragOffset = e.Location;
        Capture = stopPressed || dragOffset.HasValue;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        Cursor = InStop(e.Location) ? Cursors.Hand : e.Y < StopArea.Top ? Cursors.SizeAll : Cursors.Default;
        if (dragOffset is Point anchor)
        {
            Point pointer = Cursor.Position;
            Rectangle area = Screen.FromPoint(pointer).WorkingArea;
            Location = new Point(Math.Max(area.Left, Math.Min(area.Right - Width, pointer.X - anchor.X)),
                Math.Max(area.Top, Math.Min(area.Bottom - Height, pointer.Y - anchor.Y)));
        }
        Invalidate();
    }

    protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); Invalidate(); }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button != MouseButtons.Left) return;
        bool end = stopPressed && InStop(e.Location);
        stopPressed = false;
        dragOffset = null;
        Capture = false;
        if (end) stop();
    }

}

internal sealed class DesktopDropWheel : DesktopOverlay
{
    private const int MaxVisible = 3;
    private readonly Node node;
    private readonly CancellationToken session;
    private readonly bool localEdge;
    private readonly Action<string> status;
    private readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer { Interval = 65 };
    private Peer[] peers = Array.Empty<Peer>();
    private DesktopPetals petals;
    private volatile DesktopWheelView snapshot;
    private string[] labels = Array.Empty<string>();
    private int first, hovered = -1;
    private long releaseAt, pageAt, geometry;
    private Point? pageGesture;
    private int opening, leftHeld;
    private bool sending;
    private string caption;
    private int captionSector;
    private Rectangle edgeScreen;
    private long openedAt, scrolledAt;
    private string[] previousLabels;
    private IntPtr wheelHook;
    private readonly WheelHook onWheel;

    public DesktopDropWheel(Node node, CancellationToken session, bool localEdge = false, Action<string> status = null)
    {
        this.node = node;
        this.session = session;
        this.localEdge = localEdge;
        this.status = status;
        if (localEdge) onWheel = ObserveDragWheel;
        Text = "WindControl";
        // OLE still needs a hit-testable window to receive file paths from Explorer.
        // The controller draws the file menu while this window receives the drop.
        Opacity = 0.01;
        BackColor = Color.Black;
        DoubleBuffered = false;
        AllowDrop = true;
        DragEnter += DragPosition;
        DragOver += DragPosition;
        DragLeave += (_, __) =>
        {
            SetHover(-1);
            if (localEdge) { TrackRemoteDrag(false); releaseAt = DesktopGeometry.Now + 240; }
        };
        DragDrop += DropFiles;
        timer.Tick += (_, __) =>
        {
            if (session.IsCancellationRequested) { Dismiss(); return; }
            if (localEdge && (DesktopGeometry.Now - openedAt < 280 || DesktopGeometry.Now - scrolledAt < 220))
                Invalidate();
            if (Volatile.Read(ref leftHeld) != 0 && releaseAt == 0)
            {
                if (pageAt != 0 && DesktopGeometry.Now >= pageAt)
                {
                    pageAt = 0;
                    Advance(Direction(hovered));
                }
                return;
            }
            if (releaseAt == 0) releaseAt = DesktopGeometry.Now + 550;
            if (DesktopGeometry.Now >= releaseAt && !sending) Dismiss();
        };
        if (localEdge) timer.Interval = 24;
    }

    public long Geometry => Interlocked.Read(ref geometry);
    internal bool Sending => sending;
    public DesktopWheelView Snapshot => snapshot;
    public void TrackRemoteDrag(bool held) => Volatile.Write(ref leftHeld, held ? 1 : 0);

    internal void ArmEdge(Rectangle screen, bool enabled)
    {
        if (!localEdge || IsDisposed) return;
        if (!enabled)
        {
            edgeScreen = Rectangle.Empty;
            if (Visible) Dismiss();
            return;
        }
        if (Visible && edgeScreen == screen) return;
        edgeScreen = screen;
        Dismiss();
    }

    private void ThinEdge()
    {
        var old = Region;
        Region = null;
        old?.Dispose();
        int height = Math.Min(420, edgeScreen.Height * 3 / 5);
        Bounds = new Rectangle(edgeScreen.Right - 7, edgeScreen.Top + (edgeScreen.Height - height) / 2, 7, height);
        Opacity = 0.01;
        if (!Visible) Show();
    }

    public void OpenAtEdge(Control dispatcher, Rectangle bounds, int cursorY)
    {
        if (Geometry != 0 || session.IsCancellationRequested || Interlocked.Exchange(ref opening, 1) != 0) return;
        try
        {
            dispatcher.BeginInvoke((Action)(() =>
            {
                try { if (!IsDisposed && Volatile.Read(ref leftHeld) != 0) Open(bounds, cursorY); }
                finally { Interlocked.Exchange(ref opening, 0); }
            }));
        }
        catch (InvalidOperationException) { Interlocked.Exchange(ref opening, 0); }
    }

    private void Open(Rectangle bounds, int cursorY)
    {
        if (Geometry != 0 || !localEdge && Visible || session.IsCancellationRequested) return;
        peers = node.View.Peers.Where(peer => peer.Id != Portable.UpdatePeer && node.IsReachable(peer) &&
            (localEdge || !peer.IsServer || node.View.Self?.IsAdmin == true)).ToArray();
        if (peers.Length == 0) return;
        first = 0;
        hovered = -1;
        pageAt = releaseAt = 0;
        pageGesture = null;
        caption = null;
        captionSector = -1;
        previousLabels = null;
        openedAt = DesktopGeometry.Now;
        int width = Math.Min(localEdge ? 294 : 196, Math.Min(bounds.Width / 3, bounds.Height / 2));
        int height = width * 2;
        if (width < 120) return;
        int top = Math.Max(bounds.Top, Math.Min(bounds.Bottom - height, cursorY - height / 2));
        Bounds = new Rectangle(bounds.Right - width, top, width, height);
        petals?.Dispose();
        petals = new DesktopPetals(Width, Height, Slots);
        ShapeWindow();
        Interlocked.Exchange(ref geometry, DesktopGeometry.Pack(Bounds, bounds));
        if (localEdge)
        {
            Opacity = 0.98;
            if (Overflow) wheelHook = SetWindowsHookEx(14, onWheel, GetModuleHandle(null), 0);
        }
        else ExcludeFromCapture();
        UpdateLabels();
        if (!Visible) Show();
        timer.Start();
    }

    public void ReleaseDrag() => releaseAt = DesktopGeometry.Now + 600;

    public void Dismiss()
    {
        timer.Stop();
        ReleaseWheelHook();
        snapshot = null;
        Interlocked.Exchange(ref geometry, 0);
        if (localEdge && !edgeScreen.IsEmpty) ThinEdge();
        else if (Visible) Hide();
    }

    private bool Overflow => peers.Length > MaxVisible;
    private int Capacity => Overflow ? 2 : peers.Length;
    private int Slots => Overflow ? 4 : Capacity;
    private int Direction(int index) => !Overflow ? 0 :
        index == 0 && first > 0 ? -1 : index == Slots - 1 && first + Capacity < peers.Length ? 1 : 0;
    private Peer Recipient(int index)
    {
        int offset = index - (Overflow ? 1 : 0);
        return offset >= 0 && offset < Capacity ? peers[first + offset] : null;
    }

    internal void ScrollRecipients(int direction)
    {
        if (Geometry == 0 || direction == 0 || IsDisposed) return;
        try { BeginInvoke((Action)(() => Advance(direction))); }
        catch (InvalidOperationException) { }
    }

    private void Advance(int direction)
    {
        if (!Visible || sending || !Overflow || direction == 0 || Volatile.Read(ref leftHeld) == 0) return;
        int next = Math.Max(0, Math.Min(peers.Length - Capacity, first + Math.Sign(direction)));
        if (next == first) return;
        first = next;
        previousLabels = labels;
        scrolledAt = DesktopGeometry.Now;
        pageGesture = Cursor.Position;
        SetHover(-1);
        ShapeWindow();
        UpdateLabels();
    }
    private void ShapeWindow()
    {
        var shape = new Region();
        shape.MakeEmpty();
        if (localEdge) shape.Union(new Rectangle(Width - 7, 0, 7, Height));
        else using (var aperture = new GraphicsPath())
        {
            aperture.AddEllipse(Width * 0.53f, -Height * 0.08f, Width * 0.72f, Height * 1.16f);
            shape.Union(aperture);
        }
        for (int i = 0; i < Slots; i++)
        {
            if (Recipient(i) == null && Direction(i) == 0) continue;
            shape.Union(petals.Paths[i]);
        }
        var old = Region;
        Region = shape;
        old?.Dispose();
    }

    private int Sector(Point location)
    {
        for (int i = 0; i < Slots; i++)
        {
            if (Recipient(i) == null && Direction(i) == 0) continue;
            if (petals.Paths[i].IsVisible(location)) return i;
        }
        return -1;
    }

    private void SetHover(int sector)
    {
        if (hovered == sector) return;
        hovered = sector;
        pageAt = 0;
        Publish();
        if (localEdge) Invalidate();
    }

    private void Publish()
    {
        snapshot = new DesktopWheelView
        {
            Geometry = Geometry, Width = Width, Height = Height, Hover = hovered, Labels = labels, Scrollable = Overflow
        };
    }

    private void UpdateLabels()
    {
        labels = new string[Slots];
        for (int i = 0; i < Slots; i++)
        {
            if (i == captionSector && caption != null) labels[i] = caption;
            else if (Direction(i) < 0) labels[i] = "‹ " + first;
            else if (Direction(i) > 0) labels[i] = (peers.Length - first - Capacity) + " ›";
            else
            {
                var peer = Recipient(i);
                labels[i] = localEdge && peer?.IsServer == true && node.View.Self?.IsAdmin != true ? "Личное облако" : peer?.Name;
            }
        }
        Publish();
        if (localEdge) Invalidate();
    }

    private static bool CanCopy(DragEventArgs args) =>
        args.Data?.GetDataPresent(DataFormats.FileDrop, false) == true && (args.AllowedEffect & DragDropEffects.Copy) != 0;

    private void DragPosition(object sender, DragEventArgs args)
    {
        var point = new Point(args.X, args.Y);
        if (localEdge && CanCopy(args))
        {
            TrackRemoteDrag(true);
            if (!sending) releaseAt = 0;
            if (Geometry == 0 && !edgeScreen.IsEmpty) Open(edgeScreen, args.Y);
            if (Geometry == 0) return;
        }
        if (pageGesture is Point anchor && Math.Abs(point.X - anchor.X) + Math.Abs(point.Y - anchor.Y) > 10)
            pageGesture = null;
        int sector = pageGesture == null && !session.IsCancellationRequested && CanCopy(args) ? Sector(PointToClient(point)) : -1;
        SetHover(sector);
        args.Effect = Recipient(sector) != null ? DragDropEffects.Copy : DragDropEffects.None;
        if (Direction(sector) == 0) return;
        if (pageAt == 0) pageAt = DesktopGeometry.Now + 650;
    }

    private async void DropFiles(object sender, DragEventArgs args)
    {
        args.Effect = DragDropEffects.None;
        if (sending || pageGesture != null || session.IsCancellationRequested || !CanCopy(args)) return;
        int sector = Sector(PointToClient(new Point(args.X, args.Y)));
        var recipient = Recipient(sector);
        if (recipient == null) return;
        captionSector = sector;
        string id = recipient.Id;
        var peer = node.View.Peers.FirstOrDefault(entry => entry.Id == id && entry.Id != Portable.UpdatePeer);
        var paths = args.Data.GetData(DataFormats.FileDrop, false) as string[];
        if (peer == null || !node.IsReachable(peer) || paths == null || paths.Length is < 1 or > 128 || paths.Any(path => !File.Exists(path)))
        {
            caption = peer == null || !node.IsReachable(peer) ? "Устройство недоступно" : "Выберите до 128 файлов";
            ReleaseDrag();
            UpdateLabels();
            return;
        }
        // The drag source always retains its original files.
        args.Effect = DragDropEffects.Copy;
        sending = true;
        caption = "Добавляю в очередь";
        UpdateLabels();
        try
        {
            await Task.Run(() =>
            {
                if (session.IsCancellationRequested) return;
                if (localEdge && peer.IsServer && node.View.Self?.IsAdmin != true)
                    foreach (string path in paths) node.CloudUpload(path);
                else node.QueueFiles(peer, paths);
            });
            caption = "Отправка · " + paths.Length;
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is InvalidOperationException ||
            ex is ArgumentException || ex is NotSupportedException)
        { caption = localEdge ? ex.GetBaseException().Message : "Отправка прервана"; }
        finally
        {
            sending = false;
            ReleaseDrag();
            if (!IsDisposed && Visible) UpdateLabels();
            if (localEdge && !IsDisposed) status?.Invoke(caption);
        }
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        if (localEdge && wheelHook == IntPtr.Zero) Advance(-Math.Sign(e.Delta));
        base.OnMouseWheel(e);
    }

    // Explorer can keep wheel messages during an OLE drag. Listen only while the
    // expanded menu is open and consume only vertical wheel messages over it.
    private IntPtr ObserveDragWheel(int code, IntPtr message, IntPtr data)
    {
        if (code >= 0 && message.ToInt32() == 0x020A && Geometry != 0 && Volatile.Read(ref leftHeld) != 0)
        {
            var point = new Point(Marshal.ReadInt32(data), Marshal.ReadInt32(data, 4));
            int delta = (short)(Marshal.ReadInt32(data, 8) >> 16);
            if (Bounds.Contains(point) && delta != 0)
            {
                ScrollRecipients(-Math.Sign(delta));
                return new IntPtr(1);
            }
        }
        return CallNextHookEx(wheelHook, code, message, data);
    }

    private void ReleaseWheelHook()
    {
        if (wheelHook == IntPtr.Zero) return;
        UnhookWindowsHookEx(wheelHook);
        wheelHook = IntPtr.Zero;
    }

    private delegate IntPtr WheelHook(int code, IntPtr message, IntPtr data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr SetWindowsHookEx(int type, WheelHook hook, IntPtr module, uint thread);
    [DllImport("user32.dll")] private static extern IntPtr CallNextHookEx(IntPtr handle, int code, IntPtr message, IntPtr data);
    [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(IntPtr handle);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string name);

    protected override void OnPaint(PaintEventArgs paint)
    {
        base.OnPaint(paint);
        if (!localEdge || Geometry == 0 || petals == null) return;
        long now = DesktopGeometry.Now;
        float fade = Math.Min(1, (now - openedAt) / 220f);
        float scroll = Math.Min(1, (now - scrolledAt) / 190f);
        if (previousLabels != null && scroll < 1)
            petals.Paint(paint.Graphics, previousLabels, _ => 0, fade * (1 - scroll));
        petals.Paint(paint.Graphics, labels, index => index == hovered ? 1 : 0, fade * scroll);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { ReleaseWheelHook(); timer.Dispose(); petals?.Dispose(); snapshot = null; Interlocked.Exchange(ref geometry, 0); }
        base.Dispose(disposing);
    }
}

internal sealed class DesktopPetals : IDisposable
{
    public DesktopPetals(int width, int height, int slots)
    {
        Width = width;
        Height = height;
        Slots = slots;
        Paths = Enumerable.Range(0, slots).Select(Petal).ToArray();
    }

    public int Width { get; }
    public int Height { get; }
    private int Slots { get; }
    public GraphicsPath[] Paths { get; }

    private double SectorAngle => Math.Min(0.94, Math.PI * 0.93 / Math.Max(1, Slots));
    private double FirstAngle => Math.PI - SectorAngle * Slots / 2;
    private float InnerRadius => Math.Min(35, Width * 0.24f);
    private float OuterRadius => Width - 14;

    private PointF Polar(double radius, double angle) => new PointF(
        (float)(Width - 5 + Math.Cos(angle) * radius), (float)(Height * 0.5 + Math.Sin(angle) * radius));

    public PointF LabelCenter(int slot) =>
        Polar(InnerRadius + (OuterRadius - InnerRadius) * 0.58, FirstAngle + (slot + 0.5) * SectorAngle);

    private GraphicsPath Petal(int slot)
    {
        double a0 = FirstAngle + slot * SectorAngle, a1 = a0 + SectorAngle;
        double inner = InnerRadius, outer = OuterRadius;
        double innerGap = Math.Min(SectorAngle * 0.25, 4.5 / inner);
        double outerGap = Math.Min(SectorAngle * 0.25, 4.5 / outer);
        double si = a0 + innerGap, ei = a1 - innerGap, so = a0 + outerGap, eo = a1 - outerGap;
        double corner = Math.Min(17, Math.Min((ei - si) * inner * 0.42, (eo - so) * outer * 0.42));
        double ci = corner / inner, co = corner / outer;
        var path = new GraphicsPath();
        void Quadratic(PointF first, PointF bend, PointF last)
        {
            var second = new PointF(first.X + (bend.X - first.X) * 2 / 3, first.Y + (bend.Y - first.Y) * 2 / 3);
            var third = new PointF(last.X + (bend.X - last.X) * 2 / 3, last.Y + (bend.Y - last.Y) * 2 / 3);
            path.AddBezier(first, second, third, last);
        }
        void Arc(double radius, double from, double to) => path.AddArc((float)(Width - 5 - radius), (float)(Height / 2.0 - radius),
            (float)(radius * 2), (float)(radius * 2), (float)(from * 180 / Math.PI), (float)((to - from) * 180 / Math.PI));

        Quadratic(Polar(inner + corner, si), Polar(inner, si), Polar(inner, si + ci));
        Arc(inner, si + ci, ei - ci);
        Quadratic(Polar(inner, ei - ci), Polar(inner, ei), Polar(inner + corner, ei));
        path.AddLine(Polar(inner + corner, ei), Polar(outer - corner, eo));
        Quadratic(Polar(outer - corner, eo), Polar(outer, eo), Polar(outer, eo - co));
        Arc(outer, eo - co, so + co);
        Quadratic(Polar(outer, so + co), Polar(outer, so), Polar(outer - corner, so));
        path.CloseFigure();
        return path;
    }

    public void Paint(Graphics canvas, string[] labels, Func<int, float> highlight, float opacity = 1f)
    {
        canvas.SmoothingMode = SmoothingMode.AntiAlias;
        using (var font = new Font("Segoe UI Semibold", Width >= 160 ? 9.5f : 8.5f))
        using (var ink = new SolidBrush(Color.FromArgb((int)(255 * opacity), 231, 237, 247)))
        using (var format = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center,
            Trimming = StringTrimming.EllipsisWord, FormatFlags = StringFormatFlags.LineLimit })
        {
            for (int i = 0; i < Slots; i++)
            {
                if (string.IsNullOrEmpty(labels[i])) continue;
                PointF center = LabelCenter(i);
                float light = Math.Max(0, Math.Min(1, highlight(i)));
                var path = Paths[i];
                using (var atmosphere = new PathGradientBrush(path))
                {
                    atmosphere.CenterPoint = center;
                    atmosphere.CenterColor = Color.FromArgb((int)(218 * opacity), 29 + (int)(46 * light), 42 + (int)(45 * light), 56 + (int)(51 * light));
                    atmosphere.SurroundColors = new[] { Color.FromArgb((int)(63 * opacity), 16, 20, 27) };
                    canvas.FillPath(atmosphere, path);
                    var area = path.GetBounds();
                    float width = Math.Min(Math.Min(center.X - area.Left, area.Right - center.X) * 2, OuterRadius * 0.79f);
                    if (width >= 18)
                        canvas.DrawString(labels[i], font, ink, new RectangleF(center.X - width / 2, center.Y - 19, width, 38), format);
                }
            }
        }
    }

    public void Dispose()
    {
        foreach (var path in Paths) path.Dispose();
    }
}

internal sealed class DesktopWheelView
{
    public long Geometry { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public int Hover { get; set; }
    public string[] Labels { get; set; }
    public bool Scrollable { get; set; }
}

internal static class DesktopGeometry
{
    public const int Units = 65535;
    public static int Normalize(int value, int extent) =>
        (int)Math.Max(0, Math.Min(Units, (long)value * Units / Math.Max(1, extent)));

    public static long Pack(Rectangle area, Rectangle screen) =>
        ((long)Normalize(area.Left - screen.Left, screen.Width) << 48) |
        ((long)Normalize(area.Top - screen.Top, screen.Height) << 32) |
        ((long)Normalize(area.Right - screen.Left, screen.Width) << 16) |
        (uint)Normalize(area.Bottom - screen.Top, screen.Height);

    public static Rectangle Unpack(long geometry) => Rectangle.FromLTRB((ushort)(geometry >> 48), (ushort)(geometry >> 32),
        (ushort)(geometry >> 16), (ushort)geometry);

    public static long Now => System.Diagnostics.Stopwatch.GetTimestamp() * 1000 / System.Diagnostics.Stopwatch.Frequency;
}
