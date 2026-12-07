using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace WindControl;

internal sealed class DesktopVideoWindow
{
    private readonly object gate = new object();
    private readonly Queue<(int Sequence, long Time)> pending = new Queue<(int, long)>(3);
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private int sent;
    private int fullFrame;
    private int refreshAfter;
    private double delay;

    internal bool CanSend
    {
        get
        {
            lock (gate) return pending.Count < 2 || pending.Count == 2 && clock.ElapsedMilliseconds - pending.Peek().Time < 130;
        }
    }

    internal bool NeedsFullFrame
    {
        get { lock (gate) return refreshAfter > fullFrame; }
    }

    internal int Sent(bool full = false)
    {
        lock (gate)
        {
            pending.Enqueue((++sent, clock.ElapsedMilliseconds));
            if (full) fullFrame = sent;
            return sent;
        }
    }

    internal void Acknowledge(int sequence, int refresh = 0)
    {
        lock (gate)
        {
            if (sequence > sent) return;
            if (refresh <= sequence) refreshAfter = Math.Max(refreshAfter, refresh);
            while (pending.Count != 0 && pending.Peek().Sequence <= sequence)
            {
                var elapsed = clock.ElapsedMilliseconds - pending.Dequeue().Time;
                delay += (elapsed - delay) * (delay == 0 ? 1 : 0.24);
            }
        }
    }

    internal bool Pressure(int imageBytes)
    {
        lock (gate) return imageBytes >= 18_000 && (delay > 150 ||
            pending.Count >= 2 && clock.ElapsedMilliseconds - pending.Peek().Time > 135);
    }
}

internal static class DesktopVideoPatch
{
    internal const int Record = -7;
    internal const int DescriptorSize = 16;

    [DllImport("msvcrt.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int memcmp(IntPtr first, IntPtr second, UIntPtr count);

    internal static Rectangle Difference(BitmapData pixels, byte[] previous)
    {
        if (pixels.Stride <= 0) return new Rectangle(0, 0, pixels.Width, pixels.Height);
        const int block = 16;
        int width = pixels.Width, height = pixels.Height;
        int left = width, right = 0, top = height, bottom = 0;
        var saved = GCHandle.Alloc(previous, GCHandleType.Pinned);
        try
        {
            var old = saved.AddrOfPinnedObject();
            for (int y = 0; y < height; y++)
            {
                int start = y * pixels.Stride;
                var now = IntPtr.Add(pixels.Scan0, start);
                var before = IntPtr.Add(old, start);
                if (!Changed(now, before, 0, width)) continue;
                top = Math.Min(top, y);
                bottom = y + 1;
                if (left > 0 && Changed(now, before, 0, left))
                    for (int x = 0; x < left; x += block)
                        if (Changed(now, before, x, Math.Min(block, width - x))) { left = x; break; }
                if (right < width && Changed(now, before, right, width - right))
                    for (int x = (width - 1) / block * block; x >= right; x -= block)
                        if (Changed(now, before, x, Math.Min(block, width - x))) { right = Math.Min(width, x + block); break; }
            }
        }
        finally { saved.Free(); }
        if (bottom == 0 || right <= left) return Rectangle.Empty;
        return Rectangle.FromLTRB(left, top / block * block, right, Math.Min(height, (bottom + block - 1) / block * block));
    }

    private static bool Changed(IntPtr now, IntPtr previous, int start, int count) =>
        memcmp(IntPtr.Add(now, start * 3), IntPtr.Add(previous, start * 3), new UIntPtr((uint)(count * 3))) != 0;

    internal static void WriteHeader(Stream stream, byte[] buffer, Rectangle area, int length, int baseFrame)
    {
        PutInt(buffer, 0, Record);
        PutInt(buffer, 4, length);
        PutShort(buffer, 8, area.X);
        PutShort(buffer, 10, area.Y);
        PutShort(buffer, 12, area.Width);
        PutShort(buffer, 14, area.Height);
        PutInt(buffer, 16, baseFrame);
        stream.Write(buffer, 0, 4 + DescriptorSize);
    }

    internal static Rectangle ReadHeader(byte[] header, out int length, out int baseFrame)
    {
        length = GetInt(header, 0);
        baseFrame = GetInt(header, 12);
        var region = new Rectangle(GetShort(header, 4), GetShort(header, 6), GetShort(header, 8), GetShort(header, 10));
        if (length <= 0 || region.Width == 0 || region.Height == 0) throw new InvalidDataException("Пустая область кадра.");
        return region;
    }

    private static int GetInt(byte[] buffer, int at) => GetShort(buffer, at) << 16 | GetShort(buffer, at + 2);
    private static int GetShort(byte[] buffer, int at) => buffer[at] << 8 | buffer[at + 1];
    private static void PutShort(byte[] buffer, int at, int value)
    {
        buffer[at] = (byte)(value >> 8);
        buffer[at + 1] = (byte)value;
    }

    private static void PutInt(byte[] buffer, int at, int value)
    {
        PutShort(buffer, at, value >> 16);
        PutShort(buffer, at + 2, value);
    }
}

internal sealed class DesktopVideoCanvas : IDisposable
{
    private Bitmap frame;
    private int version;

    internal Bitmap Apply(Image image, int sequence, Rectangle patch, int baseFrame)
    {
        if (patch.IsEmpty)
        {
            if (frame?.Size != image.Size)
            {
                frame?.Dispose();
                frame = new Bitmap(image.Width, image.Height, PixelFormat.Format24bppRgb);
            }
            patch = new Rectangle(Point.Empty, image.Size);
        }
        else if (frame == null || version != baseFrame || baseFrame != sequence - 1 || patch.Size != image.Size ||
                 patch.X < 0 || patch.Y < 0 || patch.Right > frame.Width || patch.Bottom > frame.Height)
            return null;

        using (var draw = Graphics.FromImage(frame))
        {
            // DrawImageUnscaled can still use the image DPI. Both rectangles are expressed in exact pixels.
            draw.PageUnit = GraphicsUnit.Pixel;
            draw.CompositingMode = CompositingMode.SourceCopy;
            draw.InterpolationMode = InterpolationMode.NearestNeighbor;
            draw.PixelOffsetMode = PixelOffsetMode.Half;
            draw.DrawImage(image, patch, 0, 0, image.Width, image.Height, GraphicsUnit.Pixel);
        }
        version = sequence;
        return frame.Clone(new Rectangle(Point.Empty, frame.Size), frame.PixelFormat);
    }

    public void Dispose() => frame?.Dispose();
}

internal static class DesktopScreenBlit
{
    internal static bool Copy(Graphics output, Rectangle source)
    {
        const uint sourceCopy = 0x00CC0020;
        const uint captureLayeredWindows = 0x40000000;
        var screen = GetDC(IntPtr.Zero);
        if (screen == IntPtr.Zero) return false;
        try
        {
            var destination = output.GetHdc();
            try
            {
                return BitBlt(destination, 0, 0, source.Width, source.Height, screen,
                    source.X, source.Y, sourceCopy | captureLayeredWindows);
            }
            finally { output.ReleaseHdc(destination); }
        }
        finally { ReleaseDC(IntPtr.Zero, screen); }
    }

    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr window);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr window, IntPtr context);
    [DllImport("gdi32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool BitBlt(IntPtr target, int x, int y, int width, int height, IntPtr source,
        int sourceX, int sourceY, uint operation);
}

internal sealed class DesktopDisplayScope : IDisposable
{
    private readonly IntPtr previous;

    internal DesktopDisplayScope()
    {
        try { previous = SetThreadDpiAwarenessContext(new IntPtr(-4)); }
        catch (EntryPointNotFoundException) { }
    }

    internal static Rectangle Bounds(bool allDisplays)
    {
        if (allDisplays)
        {
            var desktop = SystemInformation.VirtualScreen;
            if (desktop.Width > 0 && desktop.Height > 0 && (long)desktop.Width * desktop.Height <= 40_000_000L)
                return desktop;
        }
        return Screen.PrimaryScreen.Bounds;
    }

    public void Dispose()
    {
        if (previous != IntPtr.Zero) SetThreadDpiAwarenessContext(previous);
    }

    [DllImport("user32.dll")] private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
}
