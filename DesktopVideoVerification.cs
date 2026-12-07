using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;

namespace WindControl;

internal static class DesktopVideoVerification
{
    internal static int Run(string root)
    {
        Directory.CreateDirectory(root);
        using var report = new StreamWriter(Path.Combine(root, "desktop-video-test.txt"));
        try
        {
            var size = new Size(1152, 648);
            var bounds = new Rectangle(Point.Empty, size);
            using var image = new Bitmap(size.Width, size.Height, PixelFormat.Format24bppRgb);
            image.SetResolution(96, 96);
            using var surface = new DesktopSession.DesktopFrameSurface(image);
            surface.Resize(size.Width * 2);
            using var paint = Graphics.FromImage(image);
            using var font = new Font("Segoe UI", 10);
            using var bright = new SolidBrush(Color.FromArgb(229, 231, 236));
            using var dark = new SolidBrush(Color.FromArgb(28, 33, 47));
            paint.Clear(dark.Color);
            for (int line = 0; line < 28; line++)
                for (int col = 0; col < 4; col++)
                    paint.DrawString("WindControl  ·  Documents / Photos / Network " + line, font, bright, col * 287, 6 + line * 20);
            var jpeg = ImageCodecInfo.GetImageEncoders().Single(item => item.FormatID == ImageFormat.Jpeg.Guid);
            using var quality = new EncoderParameters(1);
            quality.Param[0] = new EncoderParameter(Encoder.Quality, 68L);
            using var canvas = new DesktopVideoCanvas();
            using var initial = canvas.Apply(image, 1, Rectangle.Empty, 0);
            using var wire = new MemoryStream();
            using var full = new MemoryStream();
            Require(surface.Changes(true, true) == bounds, "A session did not begin with a full frame.");
            long wholeBytes = 0, patchBytes = 0;
            var originalClock = new Stopwatch();
            var changedClock = new Stopwatch();
            byte[] header = new byte[4 + DesktopVideoPatch.DescriptorSize];
            for (int i = 0; i < 50; i++)
            {
                var change = new Rectangle(24 + (i % 7) * 2, 585, 92, 26);
                paint.FillRectangle(dark, 22, 581, 112, 42);
                paint.FillRectangle(Brushes.CornflowerBlue, change);
                paint.DrawString("Выбрано " + i, font, bright, change.Location);
                originalClock.Start();
                full.SetLength(0);
                image.Save(full, jpeg, quality);
                originalClock.Stop();
                wholeBytes += full.Length + 4;

                changedClock.Start();
                Rectangle patch = surface.Changes(false, true);
                Require(!patch.IsEmpty && Rectangle.Intersect(patch, new Rectangle(16, 576, 144, 48)) == patch,
                    "A localized change was not localized: " + patch + ".");
                using var part = image.Clone(patch, PixelFormat.Format24bppRgb);
                part.SetResolution(i % 2 == 0 ? 48 : 192, i % 2 == 0 ? 192 : 48);
                using var encoded = new MemoryStream();
                part.Save(encoded, jpeg, quality);
                wire.SetLength(0);
                int sequence = i + 2;
                DesktopVideoPatch.WriteHeader(wire, header, patch, (int)encoded.Length, sequence - 1);
                var descriptor = header.Skip(4).ToArray();
                var received = DesktopVideoPatch.ReadHeader(descriptor, out int length, out int baseFrame);
                Require(received == patch && length == encoded.Length && baseFrame == sequence - 1,
                    "Patch coordinates or base frame could not round-trip.");
                patchBytes += length + wire.Length;
                changedClock.Stop();
                encoded.Position = 0;
                using var parsed = Image.FromStream(encoded, false, false);
                using var current = canvas.Apply(parsed, sequence, received, baseFrame);
                Require(current.GetPixel(400, 400) == initial.GetPixel(400, 400), "Patching changed an unchanged area.");
                Require(current.GetPixel(75, 607).B > 130, "Patching did not display the updated region.");
                Require(current.GetPixel(patch.Right, 610) == initial.GetPixel(patch.Right, 610),
                    "Part of the cropped image spilled outside its destination.");
                Require(surface.Changes(false, true).IsEmpty, "A static frame produced a patch.");
            }
            Require(patchBytes * 8 < wholeBytes, "Localized changes exceeded the video bandwidth budget.");
            var flow = new DesktopVideoWindow();
            flow.Sent(full: true); flow.Sent(); flow.Sent();
            Require(!flow.CanSend, "An unresponsive viewer could accumulate frames.");
            flow.Acknowledge(4);
            Require(!flow.CanSend, "An acknowledgement beyond all sent frames changed the window.");
            flow.Acknowledge(3, refresh: 2);
            Require(flow.CanSend, "Video did not resume after acknowledgement.");
            Require(flow.NeedsFullFrame, "A rejected patch did not request a full frame.");
            Require(surface.Changes(flow.NeedsFullFrame, true) == bounds, "A recovery frame was skipped on an idle desktop.");
            flow.Sent(full: true);
            flow.Acknowledge(4, refresh: 2);
            Require(!flow.NeedsFullFrame, "A recovered stream kept requesting full frames.");

            var oldWindow = new Rectangle(55, 75, 180, 95);
            var movedWindow = new Rectangle(306, 119, 180, 95);
            paint.Clear(dark.Color);
            paint.FillRectangle(Brushes.Red, oldWindow);
            paint.FillRectangle(Brushes.Goldenrod, 0, size.Height - 28, size.Width, 28);
            int currentFrame = 52;
            using var beforeMove = canvas.Apply(image, currentFrame, Rectangle.Empty, 0);
            surface.Changes(true, true);
            paint.FillRectangle(dark, oldWindow);
            paint.FillRectangle(Brushes.Cyan, movedWindow);
            var damage = surface.Changes(false, true);
            Require(damage.Contains(oldWindow) && damage.Contains(movedWindow) && damage.Bottom < size.Height - 28,
                "The change bounds did not isolate the vacated and new window positions.");
            using var movedPart = image.Clone(damage, PixelFormat.Format24bppRgb);
            movedPart.SetResolution(48, 192);
            using var wrongBase = canvas.Apply(movedPart, currentFrame + 2, damage, currentFrame + 1);
            Require(wrongBase == null, "A fragment was applied to the wrong visual state.");
            using var moved = canvas.Apply(movedPart, currentFrame + 1, damage, currentFrame);
            Require(moved.GetPixel(80, 90) == dark.Color && moved.GetPixel(340, 143).ToArgb() == Color.Cyan.ToArgb(),
                "The window moved to the wrong position or left its old pixels behind.");
            Require(moved.GetPixel(20, size.Height - 12) == beforeMove.GetPixel(20, size.Height - 12),
                "The partial update damaged the taskbar outside the patch.");

            paint.Clear(Color.DarkSlateBlue);
            Require(surface.Changes(false, true) == bounds, "A full-screen change must produce a keyframe.");
            report.WriteLine("PASS: 50 desktop updates, patch bytes " + patchBytes + ", full JPEG bytes " + wholeBytes + ".");
            report.WriteLine("PASS: encode prep " + changedClock.ElapsedMilliseconds + " ms vs full JPEG " + originalClock.ElapsedMilliseconds + " ms.");
            report.WriteLine("PASS: moved window, mixed DPI, stable taskbar, stale patch rejection, full refresh and backpressure.");
            return 0;
        }
        catch (Exception ex) { report.WriteLine(ex); return 1; }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
