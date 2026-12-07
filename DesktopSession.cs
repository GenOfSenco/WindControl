using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace WindControl;

internal sealed class DesktopSession : IDisposable
{
    private const int FrameLimit = 3 * 1024 * 1024;
    private const int InputLimit = 24;
    private const int PointerRecord = -4;
    private const int DropAreaRecord = -5;
    private const int WheelRecord = -6;
    private static readonly DesktopWheelView ClosedWheel = new DesktopWheelView();
    private readonly Form owner;
    private readonly Node node;
    private readonly string grantsPath;
    private readonly Func<string, bool> managedGrant;
    private readonly bool allowUnattended;
    private readonly CancellationTokenSource lifetime = new CancellationTokenSource();
    private volatile DesktopViewerForm viewer;
    private int serving;

    public bool Active => Volatile.Read(ref serving) != 0 || viewer != null;
    public bool Hosting => Volatile.Read(ref serving) != 0;

    public DesktopSession(Form owner, Node node, string root, Func<string, bool> managedGrant = null, bool allowUnattended = true)
    {
        this.owner = owner;
        this.node = node;
        this.managedGrant = managedGrant;
        this.allowUnattended = allowUnattended;
        grantsPath = Path.Combine(root, "desktop-grants.json");
        node.ShareDesktop = Serve;
    }

    public void Open(Peer device, bool control, bool unattended = false)
    {
        var self = node.View.Self ?? throw new IOException("Сеть ещё подключается.");
        if (unattended && (!allowUnattended || !self.IsAdmin)) throw new UnauthorizedAccessException("Доступ без запроса недоступен.");
        if (Active) throw new InvalidOperationException("Сначала завершите текущий сеанс рабочего стола.");
        var window = new DesktopViewerForm(device.Name, control, node.Inbox, async paths =>
            await Task.Run(() => node.QueueFiles(device, paths)));
        viewer = window;
        var cancel = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        var token = cancel.Token;
        window.FormClosed += (_, __) =>
        {
            viewer = null;
            try { cancel.Cancel(); } catch (ObjectDisposedException) { }
        };
        window.Show(owner);
        node.Emit("screen-request", device.Id, "viewer");
        Task.Run(() =>
        {
            try
            {
                node.WithPeer(self, device, 38_000, stream =>
                {
                    using (token.Register(stream.Dispose))
                    {
                        Wire.Write(stream, new Request { Action = "desktop-v2", Target = device.Id, DesktopControl = control,
                            DesktopUnattended = unattended, DesktopDuplex = true, DesktopOverlay = true, DesktopDetachedWheel = true, DesktopPixelDelta = true });
                        var reply = Wire.Read<Reply>(stream);
                        if (reply.Status != "ok")
                            throw new IOException(reply.Status == "denied" ? "Запрос отклонён или истекло время подтверждения." :
                                reply.Status == "consent-required" ? "На устройстве ещё не разрешён доступ без запроса. Выберите сеанс с подтверждением." :
                                reply.Status == "busy" ? "На том устройстве уже идёт сеанс." : "Обновите клиент на том устройстве для доступа к экрану.");
                        node.Emit("screen-active", device.Id, "viewer");
                        View(stream, window, reply.DesktopDuplex, reply.DesktopOverlay && reply.DesktopDuplex,
                            reply.DesktopDetachedWheel, reply.DesktopPixelDelta && reply.DesktopDuplex, token);
                    }
                });
            }
            catch (Exception ex) when (ex is IOException || ex is InvalidOperationException || ex is System.Net.Sockets.SocketException ||
                ex is System.Security.Authentication.AuthenticationException || ex is AggregateException || ex is ArgumentException || ex is ExternalException)
            {
                if (!token.IsCancellationRequested)
                {
                    window.Post(() => window.ShowFailure(ex.GetBaseException().Message));
                    node.Emit("screen-denied", device.Id);
                }
            }
            finally
            {
                cancel.Dispose();
                window.DisposeInput();
                node.Emit("screen-ended", device.Id);
            }
        });
    }

    private void Serve(Stream stream, Peer peer, Request request)
    {
        if (managedGrant != null && !peer.IsAdmin) { Respond(stream, "denied"); return; }
        bool control = request.DesktopControl, unattended = request.DesktopUnattended, duplex = request.DesktopDuplex;
        bool overlay = duplex && request.DesktopOverlay;
        bool detachedWheel = control && overlay && request.DesktopDetachedWheel;
        bool pixelDelta = duplex && request.DesktopPixelDelta;
        // Legacy viewers accepted full images and numbered acknowledgements even when they asked for patches.
        bool legacyAck = duplex && request.DesktopDelta;
        if (viewer != null || Interlocked.CompareExchange(ref serving, 1, 0) != 0) { Respond(stream, "busy"); return; }
        var decision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using (var stop = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token))
        {
            Form consent = null;
            DesktopSessionBadge badge = null;
            DesktopDropWheel wheel = null;
            bool accepted = false;
            try
            {
                node.Emit("screen-request", peer.Id, "host");
                if (unattended && (!allowUnattended || !peer.IsAdmin || !(managedGrant?.Invoke(peer.Id) ?? ReadGrants().Contains(peer.Id))))
                {
                    Respond(stream, "consent-required");
                    node.Emit("screen-denied", peer.Id);
                    return;
                }
                owner.BeginInvoke((Action)(() =>
                {
                    if (stop.IsCancellationRequested || decision.Task.IsCompleted) return;
                    void Accept()
                    {
                        if (stop.IsCancellationRequested || decision.Task.IsCompleted) return;
                        if (detachedWheel) wheel = new DesktopDropWheel(node, stop.Token);
                        badge = new DesktopSessionBadge(peer.Name, control, () =>
                        {
                            try { stop.Cancel(); } catch (ObjectDisposedException) { }
                        });
                        badge.Show();
                        decision.TrySetResult(true);
                    }
                    if (unattended) Accept();
                    else
                    {
                        consent = Consent(peer, control, decision, Accept);
                        consent.Show();
                        consent.Activate();
                    }
                }));
                if (!decision.Task.Wait(25_000, stop.Token) || !decision.Task.Result)
                {
                    decision.TrySetResult(false);
                    Respond(stream, "denied");
                    node.Emit("screen-denied", peer.Id);
                    return;
                }
                using (stop.Token.Register(stream.Dispose))
                {
                    stop.Token.ThrowIfCancellationRequested();
                    stream.ReadTimeout = 8000;
                    stream.WriteTimeout = 8000;
                    Wire.Write(stream, new Reply { Status = "ok", DesktopDuplex = duplex, DesktopOverlay = overlay,
                        DesktopDetachedWheel = detachedWheel, DesktopPixelDelta = pixelDelta, DesktopDelta = legacyAck });
                    accepted = true;
                    activeCapture = stop;
                    node.Emit("screen-active", peer.Id, "host");
                    Capture(stream, control, duplex, overlay, pixelDelta, legacyAck, wheel, badge, stop);
                }
            }
            catch (Exception ex) when (ex is IOException || ex is InvalidOperationException || ex is OperationCanceledException ||
                ex is ExternalException || ex is System.Net.Sockets.SocketException) { }
            finally
            {
                decision.TrySetResult(false);
                activeCapture = null;
                if (!owner.IsDisposed)
                    try
                    {
                        owner.BeginInvoke((Action)(() =>
                        {
                            if (consent?.IsDisposed == false) consent.Close();
                            if (badge?.IsDisposed == false) badge.Close();
                            wheel?.Dispose();
                        }));
                    }
                    catch (InvalidOperationException) { }
                if (accepted) node.Emit("screen-ended", peer.Id);
                Interlocked.Exchange(ref serving, 0);
            }
        }
    }

    private string[] ReadGrants() => File.Exists(grantsPath) ? Storage.Load<string[]>(grantsPath) : Array.Empty<string>();

    internal void ClearGrants()
    {
        Storage.Save(grantsPath, Array.Empty<string>(), true);
        try { activeCapture?.Cancel(); } catch (ObjectDisposedException) { }
    }

    private volatile CancellationTokenSource activeCapture;

    private void ChooseFiles(CancellationToken stop)
    {
        if (owner.IsDisposed || Interlocked.Exchange(ref filePickerOpen, 1) != 0) return;
        try
        {
            owner.BeginInvoke((Action)(async () =>
            {
                try
                {
                    if (stop.IsCancellationRequested || owner.IsDisposed) return;
                    using (var dialog = new OpenFileDialog { Title = "Файлы на этом устройстве", CheckFileExists = true, Multiselect = true })
                    {
                        if (dialog.ShowDialog() != DialogResult.OK || stop.IsCancellationRequested) return;
                        var peers = node.View.Peers.Where(p => p.Id != Portable.UpdatePeer).ToArray();
                        var choice = ClientDialogs.Choose(null, "Кому отправить файлы", peers.Select(p => p.Name).ToArray());
                        if (choice == null || stop.IsCancellationRequested) return;
                        var selected = peers[int.Parse(choice)];
                        var target = node.View.Peers.FirstOrDefault(p => p.Id == selected.Id);
                        if (target == null) throw new IOException("Получатель больше не доступен.");
                        var paths = dialog.FileNames;
                        await Task.Run(() => node.QueueFiles(target, paths));
                    }
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is InvalidOperationException)
                { if (!stop.IsCancellationRequested) MessageBox.Show(ex.Message, "WindControl · Отправка"); }
                finally { Interlocked.Exchange(ref filePickerOpen, 0); }
            }));
        }
        catch (InvalidOperationException) { Interlocked.Exchange(ref filePickerOpen, 0); }
    }

    private int filePickerOpen;

    private Form Consent(Peer peer, bool control, TaskCompletionSource<bool> decision, Action accept)
    {
        string name = peer.Name;
        var window = new Form
        {
            Text = "WindControl · Доступ к рабочему столу", TopMost = true,
            StartPosition = FormStartPosition.Manual, FormBorderStyle = FormBorderStyle.FixedToolWindow, ClientSize = new Size(420, 144),
            BackColor = Color.FromArgb(22, 26, 34), ForeColor = Color.WhiteSmoke, Font = new Font("Segoe UI", 10),
            Location = new Point(Screen.PrimaryScreen.WorkingArea.Right - 445, Screen.PrimaryScreen.WorkingArea.Top + 35)
        };
        var label = new Label
        {
            Text = name + (control ? " запрашивает просмотр и управление основным экраном." : " запрашивает просмотр основного экрана."),
            Location = new Point(16, 13), Size = new Size(388, 46)
        };
        var trust = new CheckBox { Text = "Разрешать этому владельцу доступ без запроса", Location = new Point(16, 62),
            Size = new Size(391, 24), Visible = allowUnattended && peer.IsAdmin && managedGrant == null };
        var approve = new Button { Text = "Разрешить", Location = new Point(16, 94), Size = new Size(133, 34), FlatStyle = FlatStyle.Flat };
        var reject = new Button { Text = "Отклонить", Location = new Point(159, 94), Size = new Size(156, 34), FlatStyle = FlatStyle.Flat };
        approve.Click += (_, __) =>
        {
            if (trust.Visible && trust.Checked)
                try { Storage.Save(grantsPath, ReadGrants().Concat(new[] { peer.Id }).Distinct(StringComparer.Ordinal).ToArray(), true); }
                catch (Exception ex) { label.Text = ex.GetBaseException().Message; return; }
            accept();
            window.Close();
        };
        reject.Click += (_, __) => window.Close();
        window.CancelButton = reject;
        window.FormClosed += (_, __) => decision.TrySetResult(false);
        window.Controls.AddRange(new Control[] { label, trust, approve, reject });
        return window;
    }

    private void Capture(Stream stream, bool control, bool duplex, bool overlay, bool pixelDelta, bool legacyAck, DesktopDropWheel wheel,
        DesktopSessionBadge badge, CancellationTokenSource session)
    {
        var stop = session.Token;
        using var display = new DesktopDisplayScope();
        var bounds = DesktopDisplayScope.Bounds(pixelDelta);
        using (var input = new DesktopInput(badge.BlocksRemotePress))
        {
            if (!duplex)
            {
                CaptureFrames(stream, input, bounds, control, false, false, false, null, null, stop);
                return;
            }

            var video = pixelDelta || legacyAck ? new DesktopVideoWindow() : null;
            var receiver = Task.Run(() =>
            {
                using var inputDisplay = new DesktopDisplayScope();
                try
                {
                    while (!stop.IsCancellationRequested)
                        ApplyPoll(stream, input, bounds, control, true, wheel, stop, video);
                }
                finally { session.Cancel(); }
            });
            try { CaptureFrames(stream, input, bounds, control, true, overlay, pixelDelta, wheel, video, stop); }
            finally
            {
                session.Cancel();
                WaitForPump(receiver);
                if (wheel != null && wheel.Geometry != 0) input.CancelDrag();
            }
        }
    }

    private void ApplyPoll(Stream stream, DesktopInput input, Rectangle bounds, bool control, bool duplex, DesktopDropWheel wheel, CancellationToken stop,
        DesktopVideoWindow video = null)
    {
        var request = Wire.Read<DesktopPoll>(stream);
        if (request?.events == null || request.events.Length > InputLimit)
            throw new InvalidDataException("Недопустимый кадр управления.");
        video?.Acknowledge(request.frame, request.refresh);
        if (!control) return;
        if (!DesktopInput.HasInputDesktop())
        {
            input.Pause();
            return;
        }
        input.Resume();
        if (request.events.Length == 0) return;

        foreach (var item in request.events)
        {
            stop.ThrowIfCancellationRequested();
            if (duplex && item?.kind == "files") ChooseFiles(stop);
            else if (item?.kind == "file-wheel") wheel?.ScrollRecipients(item.code);
            else
            {
                if (item?.kind == "release" && wheel != null && wheel.Geometry != 0) input.CancelDrag();
                input.Apply(item, bounds);
                wheel?.TrackRemoteDrag(input.LeftHeld);
                if (wheel != null && item?.kind == "move" && input.LeftHeld && item.x is >= 65150 and <= 65535 &&
                    item.y is >= 0 and <= 65535)
                {
                    int y = bounds.Top + (int)((long)(bounds.Height - 1) * item.y / 65535);
                    if (Screen.FromPoint(new Point(bounds.Right - 1, y)).Bounds.Contains(bounds.Right - 1, y))
                        wheel.OpenAtEdge(owner, bounds, y);
                }
            }
        }
    }

    private void CaptureFrames(Stream stream, DesktopInput input, Rectangle bounds, bool control, bool duplex, bool overlay, bool pixelDelta, DesktopDropWheel wheel,
        DesktopVideoWindow video, CancellationToken stop)
    {
        int[] widths = duplex ? new[] { 1920, 1600, 1280, 1152 } : new[] { 1280 };
        int detail = duplex ? 1 : 0;
        var jpeg = ImageCodecInfo.GetImageEncoders().First(x => x.FormatID == ImageFormat.Jpeg.Guid);
        using (var raw = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format24bppRgb))
        using (var capture = Graphics.FromImage(raw))
        using (var surface = new DesktopFrameSurface(raw))
        using (var output = new MemoryStream(120_000))
        using (var quality = new EncoderParameters(1))
        {
            quality.Param[0] = new EncoderParameter(Encoder.Quality, 82L);
            bool first = true;
            var header = new byte[4];
            var metadata = new byte[12];
            var patchHeader = new byte[4 + DesktopVideoPatch.DescriptorSize];
            var clock = System.Diagnostics.Stopwatch.StartNew();
            long lastSent = -500, lastChange = 0, nextCapture = 0, lastFullFrame = 0;
            long lastPointer = -1, lastDrop = 0;
            DesktopWheelView lastWheel = null;
            int currentStatus = 0;
            double load = 0;
            int slowFrames = 0, quickFrames = 0;
            long lastQualityChange = 0;
            while (!stop.IsCancellationRequested)
            {
                long started = clock.ElapsedMilliseconds;
                if (!duplex) ApplyPoll(stream, input, bounds, control, false, null, stop);
                bool available = DesktopInput.HasInputDesktop();
                bool captureDue = (!duplex || started >= nextCapture) && (video == null || video.CanSend);
                if (available && captureDue)
                {
                    try
                    {
                        first |= surface.Resize(widths[detail]);
                        available = DesktopScreenBlit.Copy(capture, bounds);
                        if (available)
                            surface.Render?.DrawImage(raw, new Rectangle(Point.Empty, surface.Bitmap.Size),
                                0, 0, raw.Width, raw.Height, GraphicsUnit.Pixel);
                    }
                    catch (System.ComponentModel.Win32Exception) { available = false; }
                }

                int status = available ? control && input.RecentlyBlocked ? -2 : 0 : -1;
                if (duplex && status != currentStatus)
                {
                    WriteFrameHeader(stream, header, status == 0 ? -3 : status);
                    lastSent = clock.ElapsedMilliseconds;
                }
                currentStatus = status;
                if (!available)
                {
                    first = true;
                    nextCapture = 0;
                    lastPointer = -1;
                    lastDrop = 0;
                    lastWheel = null;
                    if (!duplex || clock.ElapsedMilliseconds - lastSent >= 500)
                    {
                        WriteFrameHeader(stream, header, 0);
                        lastSent = clock.ElapsedMilliseconds;
                    }
                    if (duplex) stop.WaitHandle.WaitOne(120);
                    continue;
                }

                if (overlay)
                {
                    long cursor = DesktopInput.Pointer(bounds);
                    if (cursor != lastPointer)
                    {
                        WriteMetadata(stream, metadata, PointerRecord, cursor);
                        lastPointer = cursor;
                        lastSent = clock.ElapsedMilliseconds;
                    }
                    var wheelView = wheel?.Snapshot;
                    if (wheelView != lastWheel)
                    {
                        WriteFrameHeader(stream, header, WheelRecord);
                        Wire.Write(stream, wheelView ?? ClosedWheel);
                        lastWheel = wheelView;
                        lastSent = clock.ElapsedMilliseconds;
                    }
                    long drop = wheelView == null ? wheel?.Geometry ?? 0 : 0;
                    if (drop != lastDrop)
                    {
                        WriteMetadata(stream, metadata, DropAreaRecord, drop);
                        lastDrop = drop;
                        lastSent = clock.ElapsedMilliseconds;
                        nextCapture = 0;
                    }
                }
                if (!captureDue)
                {
                    if (clock.ElapsedMilliseconds - lastSent >= 500)
                    {
                        WriteFrameHeader(stream, header, 0);
                        lastSent = clock.ElapsedMilliseconds;
                    }
                    stop.WaitHandle.WaitOne(6);
                    continue;
                }

                var bitmap = surface.Bitmap;
                int width = bitmap.Width, height = bitmap.Height;
                var render = surface.Render;
                if (!overlay)
                {
                    var pointer = Cursor.Position;
                    if (bounds.Contains(pointer))
                        Cursors.Default.Draw(render ?? capture, new Rectangle((pointer.X - bounds.X) * width / bounds.Width,
                            (pointer.Y - bounds.Y) * height / bounds.Height, 16, 19));
                }
                bool forceFull = first || video?.NeedsFullFrame == true;
                var changed = surface.Changes(forceFull, pixelDelta);
                if (!changed.IsEmpty)
                {
                    first = false;
                    output.SetLength(0);
                    bool patch = pixelDelta && !forceFull && started - lastFullFrame < 2300 &&
                        changed.Width * changed.Height * 100 < width * height * 65;
                    if (patch)
                    {
                        using (var part = bitmap.Clone(changed, PixelFormat.Format24bppRgb))
                            part.Save(output, jpeg, quality);
                    }
                    else
                    {
                        bitmap.Save(output, jpeg, quality);
                        lastFullFrame = started;
                    }
                    int size = checked((int)output.Length);
                    if (size > FrameLimit) throw new InvalidDataException("Кадр экрана превышает лимит.");
                    int sequence = video?.Sent(full: !patch) ?? 0;
                    if (patch) DesktopVideoPatch.WriteHeader(stream, patchHeader, changed, size, sequence - 1);
                    else WriteFrameHeader(stream, header, size);
                    stream.Write(output.GetBuffer(), 0, size);
                    lastSent = lastChange = clock.ElapsedMilliseconds;
                    long cycle = lastSent - started;
                    load += (cycle - load) * 0.21;
                    if (duplex)
                    {
                        bool backedUp = video != null && video.Pressure(size);
                        slowFrames = backedUp || cycle > 85 || load > 54 ? Math.Min(slowFrames + 1, 120) : 0;
                        quickFrames = !backedUp && cycle < 32 && load < 25 ? Math.Min(quickFrames + 1, 120) : 0;
                        int next = slowFrames >= 5 && detail < widths.Length - 1 && lastSent - lastQualityChange > 1800 ? detail + 1 :
                            quickFrames >= 35 && detail > 0 && lastSent - lastQualityChange > 3500 ? detail - 1 : detail;
                        if (next != detail)
                        {
                            detail = next;
                            slowFrames = quickFrames = 0;
                            lastQualityChange = lastSent;
                            quality.Param[0].Dispose();
                            quality.Param[0] = new EncoderParameter(Encoder.Quality, detail >= 3 ? 76L : 82L);
                        }
                    }
                }
                else if (!duplex || clock.ElapsedMilliseconds - lastSent >= 500)
                {
                    WriteFrameHeader(stream, header, 0);
                    lastSent = clock.ElapsedMilliseconds;
                }
                if (duplex)
                {
                    int interval = clock.ElapsedMilliseconds - lastChange >= 850 ? 68 :
                        slowFrames >= 5 && detail == widths.Length - 1 ? 50 : overlay && load < 18 ? 26 : 33;
                    nextCapture = started + interval;
                    int delay = Math.Max(0, (int)(nextCapture - clock.ElapsedMilliseconds));
                    stop.WaitHandle.WaitOne(overlay ? Math.Min(delay, 10) : delay);
                }
            }
        }
    }

    internal sealed class DesktopFrameSurface : IDisposable
    {
        private readonly Bitmap raw;
        private Bitmap scaled;
        private int width;
        internal Bitmap Bitmap => scaled ?? raw;
        internal Graphics Render { get; private set; }
        private byte[] previous;

        internal DesktopFrameSurface(Bitmap raw) { this.raw = raw; }

        internal bool Resize(int maximum)
        {
            int target = Math.Min(raw.Width, Math.Min(maximum, Math.Max(1, (int)((long)maximum * raw.Width / raw.Height))));
            if (target == width) return false;
            Dispose();
            width = target;
            int height = Math.Max(1, (int)Math.Round(raw.Height * (double)width / raw.Width));
            if (width != raw.Width)
            {
                scaled = new Bitmap(width, height, PixelFormat.Format24bppRgb);
                Render = Graphics.FromImage(scaled);
                Render.InterpolationMode = InterpolationMode.Bilinear;
            }
            previous = new byte[((width * 3 + 3) & ~3) * height];
            return true;
        }

        internal Rectangle Changes(bool force, bool allowPatch)
        {
            var bitmap = Bitmap;
            var bounds = new Rectangle(Point.Empty, bitmap.Size);
            var bits = bitmap.LockBits(bounds, ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
            try
            {
                int count = Math.Abs(bits.Stride) * bits.Height;
                if (!force && memcmp(bits.Scan0, previous, new UIntPtr((uint)count)) == 0) return Rectangle.Empty;
                var changed = allowPatch && !force ? DesktopVideoPatch.Difference(bits, previous) : bounds;
                Marshal.Copy(bits.Scan0, previous, 0, count);
                return changed;
            }
            finally { bitmap.UnlockBits(bits); }
        }

        public void Dispose()
        {
            Render?.Dispose();
            scaled?.Dispose();
            Render = null;
            scaled = null;
        }
    }

    private static void WriteMetadata(Stream stream, byte[] buffer, int kind, long value)
    {
        for (int i = 0; i < 4; i++) buffer[i] = (byte)(kind >> ((3 - i) * 8));
        for (int i = 0; i < 8; i++) buffer[i + 4] = (byte)(value >> ((7 - i) * 8));
        stream.Write(buffer, 0, 12);
    }

    private static void View(Stream stream, DesktopViewerForm viewer, bool duplex, bool overlay, bool detachedWheel, bool pixelDelta, CancellationToken stop)
    {
        stream.ReadTimeout = 8000;
        stream.WriteTimeout = 8000;
        viewer.SetCapabilities(overlay);
        if (!duplex)
        {
            ReadFrames(stream, viewer, false, false, false, false, stop, null);
            return;
        }

        using (var session = CancellationTokenSource.CreateLinkedTokenSource(stop))
        using (session.Token.Register(stream.Dispose))
        {
            int decoded = 0;
            int refreshAfter = 0;
            var sender = Task.Run(() =>
            {
                try
                {
                    var wake = new[] { session.Token.WaitHandle, viewer.InputAvailable };
                    var clock = System.Diagnostics.Stopwatch.StartNew();
                    long lastSent = -400;
                    int acknowledged = 0;
                    while (!session.IsCancellationRequested)
                    {
                        var events = viewer.Drain(InputLimit);
                        int frame = Volatile.Read(ref decoded);
                        if (events.Length != 0 || frame != acknowledged || clock.ElapsedMilliseconds - lastSent >= 400)
                        {
                            Wire.Write(stream, new DesktopPoll { events = events, frame = frame, refresh = Volatile.Read(ref refreshAfter) });
                            acknowledged = frame;
                            lastSent = clock.ElapsedMilliseconds;
                        }
                        WaitHandle.WaitAny(wake, overlay ? 8 : 16);
                    }
                }
                finally { session.Cancel(); }
            });
            try
            {
                ReadFrames(stream, viewer, true, overlay, detachedWheel, pixelDelta, session.Token, (sequence, refresh) =>
                {
                    if (refresh) Volatile.Write(ref refreshAfter, sequence);
                    Volatile.Write(ref decoded, sequence);
                });
            }
            finally
            {
                session.Cancel();
                WaitForPump(sender);
            }
        }
    }

    private static void ReadFrames(Stream stream, DesktopViewerForm viewer, bool duplex, bool overlay, bool detachedWheel,
        bool pixelDelta, CancellationToken stop, Action<int, bool> acknowledge)
    {
        var header = new byte[4];
        var metadata = new byte[8];
        var patchHeader = new byte[DesktopVideoPatch.DescriptorSize];
        var buffer = new byte[128 * 1024];
        var clock = System.Diagnostics.Stopwatch.StartNew();
        using var video = pixelDelta ? new DesktopVideoCanvas() : null;
        int sequence = 0;
        while (!stop.IsCancellationRequested)
        {
            long started = clock.ElapsedMilliseconds;
            if (!duplex) Wire.Write(stream, new DesktopPoll { events = viewer.Drain(InputLimit) });
            ReadExactly(stream, header, 4);
            int size = header[0] << 24 | header[1] << 16 | header[2] << 8 | header[3];
            if (overlay && detachedWheel && size == WheelRecord)
            {
                viewer.DisplayWheel(Wire.Read<DesktopWheelView>(stream));
                continue;
            }
            if (overlay && (size == PointerRecord || size == DropAreaRecord))
            {
                ReadExactly(stream, metadata, metadata.Length);
                long payload = System.Net.IPAddress.NetworkToHostOrder(BitConverter.ToInt64(metadata, 0));
                if (size == PointerRecord) viewer.DisplayPointer(payload);
                continue;
            }
            if (duplex && size is >= -3 and < 0)
            {
                viewer.SetRemoteStatus(size == -3 ? 0 : size);
                continue;
            }
            var patch = Rectangle.Empty;
            int baseFrame = 0;
            if (pixelDelta && size == DesktopVideoPatch.Record)
            {
                ReadExactly(stream, patchHeader, patchHeader.Length);
                patch = DesktopVideoPatch.ReadHeader(patchHeader, out size, out baseFrame);
            }
            if (size < 0 || size > FrameLimit) throw new InvalidDataException("Некорректный размер кадра.");
            if (size > 0)
            {
                if (size > buffer.Length) buffer = new byte[Math.Min(FrameLimit, Math.Max(size, 2 * buffer.Length))];
                ReadExactly(stream, buffer, size);
                Bitmap frame;
                using (var bytes = new MemoryStream(buffer, 0, size, false))
                using (var decoded = Image.FromStream(bytes, false, false))
                {
                    if (decoded.Width > 2048 || decoded.Height > 4096 || (long)decoded.Width * decoded.Height > 5_000_000)
                        throw new InvalidDataException("Размер изображения превышает лимит рабочего стола.");
                    sequence++;
                    frame = video == null ? new Bitmap(decoded) : video.Apply(decoded, sequence, patch, baseFrame);
                }
                if (frame != null) viewer.Display(frame);
                acknowledge?.Invoke(sequence, frame == null);
            }
            if (!duplex) stop.WaitHandle.WaitOne(Math.Max(0, 45 - (int)(clock.ElapsedMilliseconds - started)));
        }
    }

    private static void WriteFrameHeader(Stream stream, byte[] header, int value)
    {
        header[0] = (byte)(value >> 24);
        header[1] = (byte)(value >> 16);
        header[2] = (byte)(value >> 8);
        header[3] = (byte)value;
        stream.Write(header, 0, 4);
    }

    private static void WaitForPump(Task pump)
    {
        try { pump.GetAwaiter().GetResult(); }
        catch (Exception ex) when (ex is IOException || ex is InvalidOperationException || ex is OperationCanceledException ||
            ex is System.Net.Sockets.SocketException) { }
    }

    private static void ReadExactly(Stream stream, byte[] buffer, int size)
    {
        for (int offset = 0; offset < size;)
        {
            int count = stream.Read(buffer, offset, size - offset);
            if (count == 0) throw new EndOfStreamException("Сеанс рабочего стола завершён.");
            offset += count;
        }
    }

    [DllImport("msvcrt.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int memcmp(IntPtr first, [In] byte[] second, UIntPtr count);

    private static void Respond(Stream stream, string status) => Wire.Write(stream, new Reply { Status = status });

    public void Dispose()
    {
        node.ShareDesktop = null;
        lifetime.Cancel();
        viewer?.Close();
        lifetime.Dispose();
    }
}

internal sealed class DesktopPoll
{
    public DesktopGesture[] events { get; set; }
    public int frame { get; set; }
    public int refresh { get; set; }
}

internal sealed class DesktopGesture
{
    public string kind { get; set; }
    public int x { get; set; }
    public int y { get; set; }
    public int code { get; set; }
    public string text { get; set; }
}

internal sealed class DesktopInput : IDisposable
{
    private readonly HashSet<int> keys = new HashSet<int>();
    private readonly HashSet<int> buttons = new HashSet<int>();
    private readonly Func<Point, bool> isLocalControl;
    private long blockedAt;
    private bool paused;

    public DesktopInput(Func<Point, bool> isLocalControl = null) => this.isLocalControl = isLocalControl;

    public bool RecentlyBlocked => DateTime.UtcNow.Ticks - Interlocked.Read(ref blockedAt) < TimeSpan.TicksPerSecond * 3;
    public bool LeftHeld => buttons.Contains(1);

    public void CancelDrag()
    {
        if (!LeftHeld || !HasInputDesktop()) return;
        SendKey(27, false);
        SendKey(27, true);
    }

    public static bool HasInputDesktop() =>
        GetUserObjectInformation(GetThreadDesktop(GetCurrentThreadId()), 6, out var active, 4, out _) && active != 0;

    public static long Pointer(Rectangle bounds)
    {
        var info = new CursorInfo { size = Marshal.SizeOf(typeof(CursorInfo)) };
        if (!GetCursorInfo(ref info) || (info.flags & 1) == 0 || !bounds.Contains(info.position)) return 0;
        int x = DesktopGeometry.Normalize(info.position.X - bounds.Left, bounds.Width - 1);
        int y = DesktopGeometry.Normalize(info.position.Y - bounds.Top, bounds.Height - 1);
        return (1L << 32) | ((long)x << 16) | (uint)y;
    }

    public void Pause() => paused = true;

    public void Resume()
    {
        if (!paused) return;
        paused = false;
        Dispose();
    }

    public void Apply(DesktopGesture item, Rectangle screen)
    {
        if (item == null) return;
        if (item.kind == "release") { Dispose(); return; }
        if (item.kind == "text")
        {
            if (item.text == null || item.text.Length > 2048) return;
            foreach (char character in item.text)
            {
                if (character == '\r') continue;
                if (character == '\n') { SendKey(13, false); SendKey(13, true); continue; }
                if (!char.IsControl(character))
                {
                    SendUnicode(character, false);
                    SendUnicode(character, true);
                }
            }
            return;
        }
        if (item.kind == "keyDown" || item.kind == "keyUp")
        {
            int key = item.code;
            if (key < 8 || key > 254 || key == 91 || key == 92) return;
            bool down = item.kind == "keyDown";
            if (!down && !keys.Contains(key)) return;
            if (SendKey(key, !down))
            {
                if (down) keys.Add(key);
                else keys.Remove(key);
            }
            return;
        }
        if (item.kind != "move" && item.kind != "down" && item.kind != "up" && item.kind != "wheel") return;
        if (item.x < 0 || item.x > 65535 || item.y < 0 || item.y > 65535) return;
        var target = new Point(screen.X + (int)((long)(screen.Width - 1) * item.x / 65535),
            screen.Y + (int)((long)(screen.Height - 1) * item.y / 65535));
        if (item.kind == "down" && isLocalControl?.Invoke(target) == true) return;
        if (!SetCursorPos(target.X, target.Y)) return;
        if (item.kind == "wheel") SendMouse(0x0800, Math.Max(-480, Math.Min(480, item.code)));
        else if (item.kind == "down" && ButtonFlag(item.code, false) != 0 && !buttons.Contains(item.code) &&
            SendMouse(ButtonFlag(item.code, false))) buttons.Add(item.code);
        else if (item.kind == "up" && buttons.Contains(item.code) && SendMouse(ButtonFlag(item.code, true))) buttons.Remove(item.code);
    }

    private static uint ButtonFlag(int button, bool up) => button == 1 ? (up ? 4u : 2u) :
        button == 2 ? (up ? 16u : 8u) : button == 3 ? (up ? 64u : 32u) : 0u;

    public void Dispose()
    {
        if ((keys.Count > 0 || buttons.Count > 0) && HasInputDesktop())
        {
            foreach (int key in keys) SendKey(key, true);
            foreach (int button in buttons) SendMouse(ButtonFlag(button, true));
        }
        keys.Clear();
        buttons.Clear();
    }

    private bool SendKey(int key, bool up)
    {
        bool extended = key >= 33 && key <= 46 || key == 111 || key == 163 || key == 165;
        var input = new Input { type = 1, data = new InputData { keyboard = new KeyboardInput
        {
            key = (ushort)key, flags = (extended ? 1u : 0u) | (up ? 2u : 0u)
        } } };
        return Insert(ref input);
    }

    private bool SendMouse(uint flags, int data = 0)
    {
        var input = new Input { type = 0, data = new InputData { mouse = new MouseInput { flags = flags, data = data } } };
        return Insert(ref input);
    }

    private void SendUnicode(char character, bool up)
    {
        var input = new Input { type = 1, data = new InputData { keyboard = new KeyboardInput
        { scan = character, flags = 4u | (up ? 2u : 0u) } } };
        Insert(ref input);
    }

    private bool Insert(ref Input input)
    {
        bool ok = SendInput(1, ref input, Marshal.SizeOf(typeof(Input))) == 1;
        Interlocked.Exchange(ref blockedAt, ok ? 0 : DateTime.UtcNow.Ticks);
        return ok;
    }

    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] private static extern IntPtr GetThreadDesktop(uint thread);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetUserObjectInformation(IntPtr handle, int index, out int info, uint size, out uint needed);
    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] private static extern bool GetCursorInfo(ref CursorInfo info);
    [DllImport("user32.dll")] private static extern uint SendInput(uint count, ref Input input, int size);
    [StructLayout(LayoutKind.Sequential)] private struct CursorInfo { public int size, flags; public IntPtr handle; public Point position; }
    [StructLayout(LayoutKind.Sequential)] private struct Input { public uint type; public InputData data; }
    [StructLayout(LayoutKind.Explicit)] private struct InputData
    {
        [FieldOffset(0)] public MouseInput mouse;
        [FieldOffset(0)] public KeyboardInput keyboard;
    }
    [StructLayout(LayoutKind.Sequential)] private struct MouseInput { public int x, y, data; public uint flags, time; public UIntPtr info; }
    [StructLayout(LayoutKind.Sequential)] private struct KeyboardInput { public ushort key, scan; public uint flags, time; public UIntPtr info; }
}
