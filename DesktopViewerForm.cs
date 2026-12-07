using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace WindControl;

internal sealed class DesktopViewerForm : Form
{
    private readonly VideoPicture screen = new VideoPicture();
    private readonly Panel surface = new Panel { Dock = DockStyle.Fill, BackColor = Color.FromArgb(11, 14, 19) };
    private readonly Button toolbar = new Button { Size = new Size(32, 30), TabStop = false,
        FlatStyle = FlatStyle.Flat, BackColor = Color.FromArgb(22, 27, 35), Cursor = Cursors.Hand };
    private readonly Label status = new Label { AutoSize = true, TextAlign = ContentAlignment.MiddleLeft, Location = new Point(9, 8),
        BackColor = Color.FromArgb(23, 28, 37), Padding = new Padding(9, 6, 9, 6) };
    private readonly System.Windows.Forms.Timer controlsTimer = new System.Windows.Forms.Timer { Interval = 65 };
    private readonly System.Windows.Forms.Timer fileWheelTimer = new System.Windows.Forms.Timer { Interval = 16 };
    private readonly Queue<DesktopGesture> events = new Queue<DesktopGesture>();
    private readonly object gate = new object();
    private readonly bool control;
    private readonly AutoResetEvent pendingInput = new AutoResetEvent(false);
    private DesktopGesture movement;
    private bool ready, paused, transferBusy, overlay, framePosted, closing, inputDisposed;
    private MouseButtons heldButtons;
    private Bitmap pendingFrame;
    private Point lastPosition;
    private Rectangle remoteArea;
    private Rectangle wheelBounds;
    private Rectangle pointerBounds;
    private DesktopWheelView wheel;
    private DesktopPetals wheelPetals;
    private bool wheelProjected;
    private long cursor;
    private int pointerPosted;
    private long controlsUntil, topEdgeSince, wheelOpened, wheelClosing, wheelScrolled;
    private string[] wheelPrevious;
    private readonly float[] wheelGlow = new float[4];
    private bool fullScreen;
    private Rectangle normalBounds;
    private FormWindowState normalState;

    public DesktopViewerForm(string device, bool control, string inbox, Func<string[], Task> sendFiles)
    {
        this.control = control;
        Icon = Program.WindowIcon;
        Text = "WindControl · " + device + (control ? " · Управление" : " · Просмотр");
        ClientSize = new Size(880, 560);
        MinimumSize = new Size(545, 340);
        FormBorderStyle = FormBorderStyle.Sizable;
        MaximizeBox = true;
        StartPosition = FormStartPosition.CenterParent;
        BackColor = Color.FromArgb(11, 14, 19);
        ForeColor = Color.FromArgb(223, 232, 245);
        Font = new Font("Segoe UI", 9);
        KeyPreview = true;
        screen.Dock = DockStyle.Fill;

        toolbar.AccessibleName = "Открыть папку «Входящие WindControl»";
        toolbar.Enabled = !string.IsNullOrEmpty(inbox);
        toolbar.FlatAppearance.BorderSize = 0;
        toolbar.FlatAppearance.MouseOverBackColor = Color.FromArgb(47, 54, 68);
        toolbar.Paint += (_, e) =>
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using (var pen = new Pen(Color.FromArgb(185, 199, 216), 1.45f) { LineJoin = LineJoin.Round })
                e.Graphics.DrawPolygon(pen, new[] { new Point(8, 21), new Point(8, 9), new Point(14, 9), new Point(16, 12),
                    new Point(24, 12), new Point(24, 21) });
        };
        toolbar.Click += (_, __) =>
        {
            try { Directory.CreateDirectory(inbox); Program.Open(inbox); }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is System.ComponentModel.Win32Exception)
            { SetStatus("Папка «Входящие» недоступна"); }
            screen.Focus();
        };
        surface.Controls.Add(screen);
        surface.Controls.Add(status);
        surface.Controls.Add(toolbar);
        status.BringToFront();
        toolbar.BringToFront();
        surface.Resize += (_, __) => LayoutOverlay();
        toolbar.SizeChanged += (_, __) =>
        {
            if (toolbar.Width <= 0) return;
            using (var shape = DesktopOverlay.Rounded(toolbar.ClientRectangle, 11))
            {
                var previous = toolbar.Region;
                toolbar.Region = new Region(shape);
                previous?.Dispose();
            }
        };
        controlsTimer.Tick += (_, __) => UpdateControls();
        controlsTimer.Start();
        Controls.Add(surface);
        SetStatus("Подключаемся…");

        async Task Transfer(string[] paths)
        {
            if (transferBusy || paths.Length == 0) return;
            transferBusy = true;
            SetStatus("Готовим отправку…");
            try { await sendFiles(paths); if (!IsDisposed) SetStatus("Файлов в очереди · " + paths.Length); }
            catch (Exception ex) { if (!IsDisposed) SetStatus(ex.GetBaseException().Message); }
            finally { transferBusy = false; }
        }

        screen.AllowDrop = true;
        screen.DragEnter += (_, e) =>
        {
            if (!transferBusy && e.Data.GetDataPresent(DataFormats.FileDrop, false) && (e.AllowedEffect & DragDropEffects.Copy) != 0)
                e.Effect = DragDropEffects.Copy;
        };
        screen.DragDrop += async (_, e) =>
        {
            if (e.Data.GetData(DataFormats.FileDrop, false) is string[] paths) await Transfer(paths);
        };

        screen.Paint += DrawWheel;
        screen.Paint += DrawPointer;
        fileWheelTimer.Tick += (_, __) =>
        {
            long now = DesktopGeometry.Now;
            if (wheelClosing != 0 && now - wheelClosing >= 230) { ResetWheel(); return; }
            if (wheel == null || paused) { fileWheelTimer.Stop(); return; }
            bool redraw = wheelClosing != 0 || now - wheelOpened < 320 || now - wheelScrolled < 220;
            for (int i = 0; i < wheelGlow.Length; i++)
            {
                float step = (i == wheel.Hover ? 1f : 0f) - wheelGlow[i];
                if (Math.Abs(step) < 0.015f) continue;
                wheelGlow[i] += step * 0.25f;
                redraw = true;
            }
            if (redraw && !wheelBounds.IsEmpty) screen.Invalidate(wheelBounds);
            if (!redraw) fileWheelTimer.Stop();
        };
        if (control)
        {
            screen.MouseEnter += (_, __) => screen.Invalidate();
            screen.MouseLeave += (_, __) => screen.Invalidate();
            screen.MouseMove += (_, e) =>
            {
                Pointer("move", e.Location);
            };
            screen.MouseDown += (_, e) =>
            {
                if (!Pointer("down", e.Location, Button(e.Button))) return;
                screen.Focus();
                heldButtons |= e.Button;
                screen.Capture = true;
            };
            screen.MouseUp += (_, e) =>
            {
                if ((heldButtons & e.Button) == 0) return;
                if (!Pointer("up", e.Location, Button(e.Button))) ResetInput();
                heldButtons &= ~e.Button;
                if (heldButtons == MouseButtons.None) screen.Capture = false;
            };
            screen.MouseCaptureChanged += (_, __) =>
            {
                if (!screen.Capture && heldButtons != MouseButtons.None)
                    Post(() => { if (!screen.Capture && heldButtons != MouseButtons.None) ReleaseRemoteInput(); });
            };
            screen.MouseWheel += (_, e) =>
            {
                if (wheel?.Scrollable == true && wheelProjected && wheelBounds.Contains(e.Location) &&
                    (heldButtons & MouseButtons.Left) != 0)
                    Queue(new DesktopGesture { kind = "file-wheel", code = -Math.Sign(e.Delta) });
                else Pointer("wheel", e.Location, e.Delta);
            };
            KeyDown += (_, e) => Keyboard("keyDown", e);
            KeyUp += (_, e) => Keyboard("keyUp", e);
            Deactivate += (_, __) => ReleaseRemoteInput();
        }
        FormClosed += (_, __) =>
        {
            controlsTimer.Dispose();
            fileWheelTimer.Dispose();
            wheelPetals?.Dispose();
            lock (gate)
            {
                closing = true;
                pendingFrame?.Dispose();
                pendingFrame = null;
                if (!inputDisposed) pendingInput.Set();
            }
            var old = screen.Image;
            screen.Image = null;
            old?.Dispose();
        };
    }

    private void SetStatus(string text)
    {
        status.Text = text;
        controlsUntil = DesktopGeometry.Now + 1700;
        UpdateControls();
    }

    private void UpdateControls()
    {
        var point = surface.PointToClient(Cursor.Position);
        long now = DesktopGeometry.Now;
        bool topEdge = surface.ClientRectangle.Contains(point) && point.Y <= toolbar.Bottom + 8 &&
            point.X >= toolbar.Left - 8;
        if (!topEdge) topEdgeSince = 0;
        else if (topEdgeSince == 0) topEdgeSince = now;
        bool interacting = toolbar.Visible && toolbar.Bounds.Contains(point);
        bool show = !ready || paused || heldButtons == MouseButtons.None &&
            (now < controlsUntil || interacting || topEdgeSince != 0 && now - topEdgeSince >= 170);
        if (toolbar.Visible != show) toolbar.Visible = show;
        status.Visible = !ready || paused || now < controlsUntil && status.Text != SessionStatus();
    }

    private void ToggleFullScreen()
    {
        SuspendLayout();
        if (!fullScreen)
        {
            var monitor = Screen.FromControl(this);
            normalState = WindowState;
            normalBounds = normalState == FormWindowState.Normal ? Bounds : RestoreBounds;
            WindowState = FormWindowState.Normal;
            FormBorderStyle = FormBorderStyle.None;
            Bounds = monitor.Bounds;
            fullScreen = true;
        }
        else
        {
            FormBorderStyle = FormBorderStyle.Sizable;
            Bounds = normalBounds;
            WindowState = normalState;
            fullScreen = false;
        }
        ResumeLayout(true);
        LayoutOverlay();
        controlsUntil = DesktopGeometry.Now + 1250;
        screen.Focus();
    }

    private void LayoutOverlay()
    {
        toolbar.Left = Math.Max(8, surface.Width - toolbar.Width - 8);
        toolbar.Top = 8;
        LayoutExtension();
    }

    private void LayoutExtension()
    {
        var video = DisplayBounds();
        var area = remoteArea;
        if (wheelClosing != 0) return;
        if (wheel == null || area.IsEmpty || video.IsEmpty || !ready || paused)
        {
            SetWheelBounds(Rectangle.Empty, false);
            return;
        }
        int width = Math.Min(318, Math.Min(screen.Width * 39 / 100, screen.Height * 47 / 100));
        if (width < 50) { SetWheelBounds(Rectangle.Empty, false); return; }
        int height = width * 2;
        int center = video.Top + (area.Top + area.Height / 2) * video.Height / DesktopGeometry.Units;
        int top = Math.Max(0, Math.Min(screen.Height - height, center - height / 2));
        int available = screen.Width - video.Right - 5;
        int right = available >= width ? video.Right + 3 + width : Math.Min(screen.Width, video.Right);
        SetWheelBounds(new Rectangle(Math.Max(0, right - width), top, width, height), true);
    }

    private void SetWheelBounds(Rectangle next, bool projected)
    {
        if (wheelBounds != next) screen.Invalidate(Rectangle.Union(wheelBounds, next));
        wheelBounds = next;
        wheelProjected = projected;
    }

    private void DrawWheel(object sender, PaintEventArgs e)
    {
        if (wheelPetals == null || wheelBounds.IsEmpty || wheel == null || paused) return;
        var state = e.Graphics.Save();
        long now = DesktopGeometry.Now;
        float progress = Math.Min(1, (now - wheelOpened) / 280f);
        float close = wheelClosing == 0 ? 0 : Math.Min(1, (now - wheelClosing) / 220f);
        float slide = (1 - progress) * (1 - progress) * 0.32f + close * close * 0.70f;
        e.Graphics.SetClip(wheelBounds);
        e.Graphics.TranslateTransform(wheelBounds.Left + wheelBounds.Width * slide, wheelBounds.Top);
        e.Graphics.ScaleTransform(wheelBounds.Width / (float)wheelPetals.Width, wheelBounds.Height / (float)wheelPetals.Height);
        float fade = Math.Min(1, (now - wheelScrolled) / 190f);
        if (wheelPrevious != null && fade < 1)
            wheelPetals.Paint(e.Graphics, wheelPrevious, _ => 0, 1 - fade);
        wheelPetals.Paint(e.Graphics, wheel.Labels, index => wheelGlow[index], fade);
        e.Graphics.Restore(state);
    }

    private void DrawPointer(object sender, PaintEventArgs e)
    {
        pointerBounds = RemotePointerBounds();
        if (!pointerBounds.IsEmpty) Cursors.Default.Draw(e.Graphics, pointerBounds);
    }

    private Rectangle RemotePointerBounds()
    {
        long point = Interlocked.Read(ref cursor);
        if (!overlay || paused || point == 0 || (control && screen.ClientRectangle.Contains(screen.PointToClient(Cursor.Position))))
            return Rectangle.Empty;
        var video = DisplayBounds();
        if (video.IsEmpty) return Rectangle.Empty;
        int x = video.Left + (ushort)(point >> 16) * (video.Width - 1) / DesktopGeometry.Units;
        int y = video.Top + (ushort)point * (video.Height - 1) / DesktopGeometry.Units;
        return new Rectangle(x, y, 16, 20);
    }

    public void SetCapabilities(bool extended) => Post(() =>
    {
        overlay = extended;
        LayoutOverlay();
    });

    public void DisplayPointer(long point)
    {
        Interlocked.Exchange(ref cursor, point);
        if (Interlocked.Exchange(ref pointerPosted, 1) == 0) Post(() =>
        {
            Interlocked.Exchange(ref pointerPosted, 0);
            var next = RemotePointerBounds();
            if (next == pointerBounds) return;
            if (!pointerBounds.IsEmpty) screen.Invalidate(pointerBounds);
            if (!next.IsEmpty) screen.Invalidate(next);
        });
    }

    public void DisplayWheel(DesktopWheelView update) => Post(() =>
    {
        var decoded = DesktopGeometry.Unpack(update.Geometry);
        if (decoded.Width <= 0 || decoded.Height <= 0 || update.Width is < 100 or > 320 ||
            update.Height != update.Width * 2 || update.Labels?.Length is not (>= 1 and <= 4))
        {
            ClearWheel();
            return;
        }
        if (wheelPetals == null || wheel.Width != update.Width || wheel.Height != update.Height ||
            wheel.Labels.Length != update.Labels.Length)
        {
            wheelPetals?.Dispose();
            wheelPetals = new DesktopPetals(update.Width, update.Height, update.Labels.Length);
            wheelPrevious = null;
            wheelScrolled = 0;
        }
        else if (!wheel.Labels.SequenceEqual(update.Labels))
        {
            wheelPrevious = wheel.Labels;
            wheelScrolled = DesktopGeometry.Now;
        }
        if (wheel == null || wheelClosing != 0)
        {
            wheelOpened = DesktopGeometry.Now;
            Array.Clear(wheelGlow, 0, wheelGlow.Length);
        }
        wheelClosing = 0;
        wheel = update;
        remoteArea = decoded;
        LayoutExtension();
        if (!wheelBounds.IsEmpty) screen.Invalidate(wheelBounds);
        fileWheelTimer.Start();
    });

    private void ClearWheel()
    {
        remoteArea = Rectangle.Empty;
        wheelProjected = false;
        if (wheel == null || wheelBounds.IsEmpty || paused) { ResetWheel(); return; }
        if (wheelClosing == 0) wheelClosing = DesktopGeometry.Now;
        fileWheelTimer.Start();
    }

    private void ResetWheel()
    {
        fileWheelTimer.Stop();
        wheelClosing = 0;
        wheel = null;
        wheelPrevious = null;
        wheelPetals?.Dispose();
        wheelPetals = null;
        remoteArea = Rectangle.Empty;
        SetWheelBounds(Rectangle.Empty, false);
    }

    public void SetRemoteStatus(int code) => Post(() =>
    {
        paused = code == -1;
        if (code != 0) ReleaseRemoteInput();
        if (paused) ScreenReset();
        SetStatus(code == -1 ? "На паузе · защищённый экран Windows" :
            code == -2 ? "Windows отклонила ввод" : SessionStatus());
    });

    private string SessionStatus() => control ? "●  Управление" : "●  Только просмотр";

    public void Display(Bitmap frame)
    {
        lock (gate)
        {
            if (closing) { frame.Dispose(); return; }
            pendingFrame?.Dispose();
            pendingFrame = frame;
            if (framePosted) return;
            framePosted = true;
        }
        try
        {
            BeginInvoke((Action)(() =>
            {
                Bitmap next;
                lock (gate)
                {
                    next = pendingFrame;
                    pendingFrame = null;
                    framePosted = false;
                }
                if (next == null) return;
                if (IsDisposed || paused) { next.Dispose(); return; }
                var previous = screen.Image;
                bool geometryChanged = previous?.Size != next.Size;
                screen.Image = next;
                previous?.Dispose();
                if (!remoteArea.IsEmpty || geometryChanged || !ready)
                {
                    if (!ready)
                    {
                        ready = true;
                        SetStatus(SessionStatus());
                        if (control) screen.Focus();
                    }
                    LayoutOverlay();
                }
            }));
        }
        catch (InvalidOperationException)
        {
            lock (gate) { pendingFrame?.Dispose(); pendingFrame = null; framePosted = false; }
        }
    }

    public void Post(Action action)
    {
        try { if (!IsDisposed) BeginInvoke(action); } catch (InvalidOperationException) { }
    }

    public void ShowFailure(string message)
    {
        ready = false;
        ScreenReset();
        SetStatus(message);
    }

    private void ScreenReset()
    {
        var old = screen.Image;
        screen.Image = null;
        old?.Dispose();
        ClearWheel();
        Interlocked.Exchange(ref cursor, 0);
        ResetInput();
    }

    protected override bool ProcessCmdKey(ref System.Windows.Forms.Message message, Keys keys)
    {
        if (keys == (Keys.Control | Keys.Shift | Keys.F12)) { Close(); return true; }
        if (keys == Keys.F11) { ToggleFullScreen(); return true; }
        if (keys == Keys.F10)
        {
            controlsUntil = DesktopGeometry.Now + 4500;
            UpdateControls();
            return true;
        }
        if (CanUseKeyboard() && (keys & Keys.KeyCode) is Keys.Tab or Keys.Enter or Keys.Left or Keys.Right or Keys.Up or Keys.Down or
            Keys.Home or Keys.End or Keys.PageUp or Keys.PageDown or Keys.Escape)
        {
            Queue(new DesktopGesture { kind = "keyDown", code = (int)(keys & Keys.KeyCode) });
            return true;
        }
        return base.ProcessCmdKey(ref message, keys);
    }

    private void Keyboard(string kind, KeyEventArgs e)
    {
        if (!CanUseKeyboard()) return;
        Queue(new DesktopGesture { kind = kind, code = (int)e.KeyCode });
        e.Handled = true;
    }

    protected override void OnKeyPress(KeyPressEventArgs e)
    {
        if (CanUseKeyboard()) e.Handled = true;
        base.OnKeyPress(e);
    }

    private bool CanUseKeyboard() => control && ready && !paused && !toolbar.ContainsFocus;

    private bool Pointer(string kind, Point position, int code = 0)
    {
        if (!ready || paused || ((kind == "down" || kind == "up") && code == 0)) return false;
        var bounds = DisplayBounds();
        if (bounds.IsEmpty) return false;
        var fullPoint = new Point(screen.Left + position.X, screen.Top + position.Y);
        bool inVideo = bounds.Contains(position) && (!toolbar.Visible || !toolbar.Bounds.Contains(fullPoint));
        bool dragging = (heldButtons & MouseButtons.Left) != 0;
        if (!inVideo && heldButtons == MouseButtons.None) return false;
        if (kind == "up" && !surface.ClientRectangle.Contains(fullPoint)) return false;

        if (overlay && dragging && wheelProjected && wheelBounds.Contains(position))
        {
            int dx = position.X - wheelBounds.Left, dy = position.Y - wheelBounds.Top;
            lastPosition = new Point(remoteArea.Left + (int)((long)remoteArea.Width * dx / Math.Max(1, wheelBounds.Width - 1)),
                remoteArea.Top + (int)((long)remoteArea.Height * dy / Math.Max(1, wheelBounds.Height - 1)));
        }
        else
        {
            if (kind == "up" && wheelProjected && !inVideo) return false;
            lastPosition = new Point(DesktopGeometry.Normalize(position.X - bounds.Left, bounds.Width - 1),
                DesktopGeometry.Normalize(position.Y - bounds.Top, bounds.Height - 1));
        }
        Queue(new DesktopGesture { kind = kind, x = lastPosition.X, y = lastPosition.Y, code = code });
        return true;
    }

    private Rectangle DisplayBounds()
    {
        var image = screen.Image;
        if (image == null || screen.Width == 0 || screen.Height == 0) return Rectangle.Empty;
        double scale = Math.Min((double)screen.Width / image.Width, (double)screen.Height / image.Height);
        int width = Math.Max(1, (int)Math.Round(image.Width * scale));
        int height = Math.Max(1, (int)Math.Round(image.Height * scale));
        return new Rectangle((screen.Width - width) / 2, (screen.Height - height) / 2, width, height);
    }

    private static int Button(MouseButtons b) => b == MouseButtons.Left ? 1 : b == MouseButtons.Right ? 2 : b == MouseButtons.Middle ? 3 : 0;

    private void Queue(DesktopGesture item)
    {
        lock (gate)
        {
            if (inputDisposed) return;
            if (item.kind == "move") { movement = item; return; }
            if (events.Count >= 64)
            {
                events.Clear();
                movement = null;
                events.Enqueue(new DesktopGesture { kind = "release" });
            }
            if (movement != null) { events.Enqueue(movement); movement = null; }
            events.Enqueue(item);
            pendingInput.Set();
        }
    }

    private void ReleaseRemoteInput()
    {
        heldButtons = MouseButtons.None;
        if (screen.Capture) screen.Capture = false;
        ResetInput();
    }

    private void ResetInput()
    {
        lock (gate)
        {
            events.Clear();
            movement = null;
            if (inputDisposed) return;
            events.Enqueue(new DesktopGesture { kind = "release" });
            pendingInput.Set();
        }
    }

    public DesktopGesture[] Drain(int limit)
    {
        lock (gate)
        {
            int count = Math.Min(limit, events.Count + (movement != null ? 1 : 0));
            if (count == 0) return Array.Empty<DesktopGesture>();
            var result = new DesktopGesture[count];
            for (int i = 0; i < count; i++)
            {
                if (events.Count != 0) result[i] = events.Dequeue();
                else { result[i] = movement; movement = null; }
            }
            return result;
        }
    }

    public WaitHandle InputAvailable => pendingInput;

    public void DisposeInput()
    {
        lock (gate)
        {
            inputDisposed = true;
            pendingInput.Dispose();
        }
    }

    private sealed class VideoPicture : PictureBox
    {
        public VideoPicture()
        {
            SizeMode = PictureBoxSizeMode.Zoom;
            BackColor = Color.Black;
            SetStyle(ControlStyles.Selectable | ControlStyles.OptimizedDoubleBuffer, true);
            TabStop = false;
        }
    }
}
