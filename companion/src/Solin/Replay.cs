using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using Avalonia;

namespace Solin.Companion
{
    // Her replay, like a console's last-few-minutes recording: a small picture of each screen every few seconds while you're
    // at the Mac, kept for five minutes and then deleted. A picture that hardly differs from the one before it is thrown away
    // at once. Nothing leaves the Mac from here; a glance sends one earlier picture along with the current ones, so she can
    // tell what changed. No picture is taken while a password field has the keyboard or a password manager (or a window
    // titled like a bank or a password page) is in front. The folder is emptied when she starts and when she quits.
    internal static class Replay
    {
        internal sealed class Frame
        {
            internal DateTime At;
            internal string Path;
            internal PixelRect Area;
            internal int W, H;
            internal byte[] Look;
            internal string App;
        }

        internal static readonly string Folder = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "solin-replay");
        internal static TimeSpan Keep = TimeSpan.FromMinutes(5);
        // How wide each kept picture is: enough to make out what's on a screen, small enough that five minutes of two
        // screens stays around 20 MB.
        private const int Wide = 960;
        // The thumbnail compared between pictures, and how different (0 to 1) one must be to be kept.
        private const int ThumbW = 48, ThumbH = 30;
        private const double Same = 0.012;

        private static readonly List<Frame> frames = new List<Frame>();
        private static readonly Dictionary<PixelRect, byte[]> last = new Dictionary<PixelRect, byte[]>();
        private static bool busy;
        internal static bool Debug = Environment.GetEnvironmentVariable("SOLIN_DEBUG_REPLAY") == "1";

        // How many pictures are kept, and their size on disk, for the settings and debugging.
        internal static int Count => frames.Count;
        internal static long Bytes { get { long n = 0; foreach (Frame f in frames) try { n += new FileInfo(f.Path).Length; } catch (Exception) { } return n; } }

        // Empties the folder (at start and quit, or when the replay is turned off).
        internal static void Clear()
        {
            frames.Clear();
            last.Clear();
            try { if (Directory.Exists(Folder)) Directory.Delete(Folder, true); } catch (Exception) { }
        }

        // One round: a picture of each screen (areas in window-position pixels; scaling maps them to points). Called every few
        // seconds by Program while you're active; skips if the last round is still going. changed: told how much each screen
        // changed since its last kept picture.
        internal static async Task Take(IReadOnlyList<PixelRect> areas, double scaling, string app, Action<double, PixelRect> changed = null)
        {
            if (busy || !OperatingSystem.IsMacOS()) return;
            busy = true;
            Stopwatch watch = Stopwatch.StartNew();
            int kept = 0, dropped = 0;
            try
            {
                Directory.CreateDirectory(Folder);
                string stamp = DateTime.Now.ToString("HHmmssfff");
                for (int i = 0; i < areas.Count && i < 4; i++)
                {
                    PixelRect area = areas[i];
                    string file = System.IO.Path.Combine(Folder, "r-" + stamp + "-" + i + ".jpg");
                    double s = scaling <= 0 ? 1 : scaling;
                    string rect = (int)Math.Round(area.X / s) + "," + (int)Math.Round(area.Y / s) + "," + (int)Math.Round(area.Width / s) + "," + (int)Math.Round(area.Height / s);
                    await Run("/usr/sbin/screencapture", "-x -t jpg -R" + rect + " \"" + file + "\"");
                    if (!File.Exists(file) || new FileInfo(file).Length == 0) { Forget(file); continue; }
                    await Run("/usr/bin/sips", "-Z " + Wide + " -s formatOptions 60 \"" + file + "\"");
                    byte[] look = Thumb(file);
                    if (look == null) { Forget(file); continue; }
                    // sips makes the longer side this wide.
                    int w = area.Width >= area.Height ? Wide : (int)Math.Round(Wide * area.Width / (double)area.Height);
                    int h = area.Width >= area.Height ? (int)Math.Round(Wide * area.Height / (double)area.Width) : Wide;
                    double change = last.TryGetValue(area, out byte[] before) ? Differ(before, look) : 1;
                    if (change < Same) { Forget(file); dropped++; continue; }
                    last[area] = look;
                    frames.Add(new Frame { At = DateTime.Now, Path = file, Area = area, W = w, H = h, Look = look, App = app });
                    kept++;
                    if (frames.Count > 1) changed?.Invoke(change, area);
                }
                Prune();
            }
            catch (Exception e) { if (Debug) Console.WriteLine("[replay] failed: " + e.Message); }
            finally
            {
                busy = false;
                if (Debug) Console.WriteLine("[replay] " + DateTime.Now.ToString("HH:mm:ss") + " kept " + kept + " dropped " + dropped + " in " + watch.ElapsedMilliseconds + " ms; " + frames.Count + " pictures, " + (Bytes / 1024) + " KB");
            }
        }

        // Deletes pictures older than five minutes; the newest of each screen stays as the one to compare against.
        private static void Prune()
        {
            DateTime cut = DateTime.Now - Keep;
            for (int i = frames.Count - 1; i >= 0; i--)
                if (frames[i].At < cut) { Forget(frames[i].Path); frames.RemoveAt(i); }
        }

        // The earlier picture worth showing her for this screen: of those at least `atLeast` old, the one most unlike what's
        // there now (or null when nothing kept differs enough to be worth it).
        internal static Frame Earlier(PixelRect area, TimeSpan atLeast, out double unlike)
        {
            unlike = 0;
            if (!last.TryGetValue(area, out byte[] now)) return null;
            Frame best = null;
            DateTime before = DateTime.Now - atLeast;
            foreach (Frame f in frames)
            {
                if (f.Area != area || f.At > before || !File.Exists(f.Path)) continue;
                double d = Differ(f.Look, now);
                if (d > unlike) { unlike = d; best = f; }
            }
            return unlike >= 0.05 ? best : null;
        }

        // A small grey thumbnail of a picture.
        private static byte[] Thumb(string file)
        {
            try
            {
                using (FileStream stream = File.OpenRead(file))
                using (Avalonia.Media.Imaging.Bitmap small = Avalonia.Media.Imaging.Bitmap.DecodeToWidth(stream, ThumbW, Avalonia.Media.Imaging.BitmapInterpolationMode.MediumQuality))
                {
                    int tw = small.PixelSize.Width, th = Math.Min(small.PixelSize.Height, ThumbH * 2);
                    int stride = tw * 4;
                    byte[] pixels = new byte[stride * th];
                    System.Runtime.InteropServices.GCHandle pin = System.Runtime.InteropServices.GCHandle.Alloc(pixels, System.Runtime.InteropServices.GCHandleType.Pinned);
                    try { small.CopyPixels(new PixelRect(0, 0, tw, th), pin.AddrOfPinnedObject(), pixels.Length, stride); }
                    finally { pin.Free(); }
                    byte[] grey = new byte[tw * th];
                    for (int p = 0; p < grey.Length; p++) grey[p] = (byte)((pixels[p * 4] + pixels[p * 4 + 1] + pixels[p * 4 + 2]) / 3);
                    return grey;
                }
            }
            catch (Exception e) { if (Debug) Console.WriteLine("[replay] thumbnail: " + e.Message); return null; }
        }

        // How different two thumbnails are, 0 to 1: the share of their cells that changed noticeably, so a cursor or a clock
        // ticking barely counts and a new window counts a lot.
        private static double Differ(byte[] a, byte[] b)
        {
            if (a == null || b == null || a.Length != b.Length || a.Length == 0) return 1;
            int changed = 0;
            for (int i = 0; i < a.Length; i++) if (Math.Abs(a[i] - b[i]) > 18) changed++;
            return changed / (double)a.Length;
        }

        private static void Forget(string file) { try { if (file != null && File.Exists(file)) File.Delete(file); } catch (Exception) { } }

        private static async Task Run(string exe, string args)
        {
            ProcessStartInfo info = new ProcessStartInfo(exe, args) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true };
            using (Process p = Process.Start(info))
            {
                await p.StandardError.ReadToEndAsync();
                await p.StandardOutput.ReadToEndAsync();
                await p.WaitForExitAsync();
            }
        }
    }
}
