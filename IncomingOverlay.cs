using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace WindControl;

internal sealed class IncomingOverlay : DesktopOverlay
{
    private readonly Timer timer = new Timer { Interval = 24 };
    private readonly Font heading = new Font("Segoe UI Semibold", 10);
    private readonly Font detail = new Font("Segoe UI", 9);
    private readonly Bitmap emblem = Program.WindowIcon.ToBitmap();
    private readonly Action<OrganismSignal> open;
    private OrganismSignal current;
    private int count;
    private long started, expires;

    internal IncomingOverlay(Action<OrganismSignal> open)
    {
        this.open = open;
        Text = "WindControl · Входящие";
        ClientSize = new Size(326, 66);
        Cursor = Cursors.Hand;
        using (var shape = Rounded(ClientRectangle, 16)) Region = new Region(shape);
        timer.Tick += (_, __) => Animate();
    }

    internal void Present(OrganismSignal signal)
    {
        long now = DesktopGeometry.Now;
        bool same = Visible && signal.batch != null && signal.batch == current?.batch && signal.peer == current.peer;
        count = same ? count + 1 : 1;
        if (!same) current = signal;
        AccessibleName = (signal.title ?? "WindControl") + " · " + (signal.preview ?? "");
        var area = Screen.FromPoint(Cursor.Position).WorkingArea;
        Location = new Point(Math.Max(area.Left, area.Right - Width - 16), area.Top + 16);
        expires = now + 10_000;
        if (!Visible)
        {
            started = now;
            Opacity = 0.08;
            Show();
        }
        Invalidate();
        timer.Start();
    }

    private void Animate()
    {
        long now = DesktopGeometry.Now;
        if (ClientRectangle.Contains(PointToClient(Cursor.Position))) expires = now + 1200;
        if (now >= expires)
        {
            Hide();
            timer.Stop();
            current = null;
            return;
        }
        double opacity = Math.Max(0.06, Math.Min(1, Math.Min((now - started) / 160.0, (expires - now) / 300.0)));
        if (Math.Abs(Opacity - opacity) > 0.02) Opacity = opacity;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var graphics = e.Graphics;
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        using (var shape = Rounded(new Rectangle(0, 0, Width - 1, Height - 1), 16))
        using (var fill = new LinearGradientBrush(ClientRectangle, Color.FromArgb(38, 31, 33), Color.FromArgb(17, 26, 38), 22f))
        using (var border = new Pen(Color.FromArgb(74, 87, 107)))
        {
            graphics.FillPath(fill, shape);
            graphics.DrawPath(border, shape);
        }
        graphics.DrawImage(emblem, new Rectangle(11, 14, 38, 38));
        if (current == null) return;
        const TextFormatFlags flags = TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine |
            TextFormatFlags.VerticalCenter;
        TextRenderer.DrawText(graphics, current.title ?? "WindControl", heading, new Rectangle(55, 11, Width - 69, 23), ForeColor, flags);
        string preview = count > 1 ? "Входящих файлов · " + count : current.preview ?? (current.file ? "Входящий файл" : "Новое сообщение");
        TextRenderer.DrawText(graphics, preview, detail, new Rectangle(55, 34, Width - 69, 20), Color.FromArgb(175, 193, 214), flags);
    }

    protected override void OnMouseClick(MouseEventArgs e)
    {
        base.OnMouseClick(e);
        if (e.Button != MouseButtons.Left || current == null) return;
        var target = current;
        Hide();
        timer.Stop();
        current = null;
        open(target);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { timer.Dispose(); heading.Dispose(); detail.Dispose(); emblem.Dispose(); }
        base.Dispose(disposing);
    }
}
