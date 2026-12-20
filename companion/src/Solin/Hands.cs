// Solin-owned; not derived from upstream.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Threading;

namespace Solin.Companion
{
    // Her hands on the Mac: opening things, clicking, and running commands. Nothing here decides to act; Program does. She has
    // full control (Kaelen's call): commands run straight away, except the few that Risky catches, which wait for Run on RunCard.
    internal static class Hands
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct CGPoint { public double X, Y; }

        private const string CoreGraphics = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics";
        private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
        [DllImport(CoreGraphics)] private static extern bool CGPreflightPostEventAccess();
        [DllImport(CoreGraphics)] private static extern bool CGRequestPostEventAccess();
        [DllImport(CoreGraphics)] private static extern IntPtr CGEventCreateMouseEvent(IntPtr source, uint type, CGPoint at, uint button);
        [DllImport(CoreGraphics)] private static extern void CGEventPost(uint tap, IntPtr evt);
        [DllImport(CoreGraphics)] private static extern IntPtr CGEventCreateKeyboardEvent(IntPtr source, ushort key, [MarshalAs(UnmanagedType.I1)] bool down);
        [DllImport(CoreGraphics)] private static extern void CGEventKeyboardSetUnicodeString(IntPtr evt, nuint length, ushort[] text);
        [DllImport(CoreGraphics)] private static extern void CGEventPostToPid(int pid, IntPtr evt);

        [DllImport(CoreFoundation)] private static extern void CFRelease(IntPtr cf);
        // Moving other apps' windows (her shove) goes through Accessibility, the same permission as clicking.
        private const string AppServices = "/System/Library/Frameworks/ApplicationServices.framework/ApplicationServices";
        [DllImport(AppServices)] [return: MarshalAs(UnmanagedType.I1)] private static extern bool AXIsProcessTrusted();
        [DllImport(AppServices)] private static extern IntPtr AXUIElementCreateApplication(int pid);
        [DllImport(AppServices)] private static extern int AXUIElementCopyAttributeValue(IntPtr element, IntPtr attribute, out IntPtr value);
        [DllImport(AppServices)] private static extern int AXUIElementSetAttributeValue(IntPtr element, IntPtr attribute, IntPtr value);
        [DllImport(AppServices)] private static extern int AXUIElementSetMessagingTimeout(IntPtr element, float seconds);
        [DllImport(AppServices)] private static extern IntPtr AXValueCreate(int type, ref CGPoint value);
        [DllImport(AppServices)] [return: MarshalAs(UnmanagedType.I1)] private static extern bool AXValueGetValue(IntPtr value, int type, out CGPoint point);
        [DllImport(CoreFoundation)] private static extern IntPtr CFStringCreateWithCString(IntPtr alloc, string text, uint encoding);
        [DllImport(CoreFoundation)] private static extern long CFArrayGetCount(IntPtr array);
        [DllImport(CoreFoundation)] private static extern IntPtr CFArrayGetValueAtIndex(IntPtr array, long index);
        private const int PointValue = 1, SizeValue = 2;

        internal static bool CanMove() { try { return OperatingSystem.IsMacOS() && AXIsProcessTrusted(); } catch (Exception) { return false; } }

        // Slides the window of process pid that is at `from` (screen pixels) to `to` in a few quick steps, off the UI thread.
        // Where it ended up (macOS may stop it short), or null when that window could not be found or moved.
        internal static Task<PixelRect?> MoveWindow(int pid, PixelRect from, PixelPoint to, double scaling)
        {
            return Task.Run<PixelRect?>(async () =>
            {
                if (!OperatingSystem.IsMacOS() || scaling <= 0) return null;
                IntPtr keyWindows = Key("AXWindows"), keyPos = Key("AXPosition"), keySize = Key("AXSize"), app = IntPtr.Zero, windows = IntPtr.Zero;
                try
                {
                    app = AXUIElementCreateApplication(pid);
                    if (app == IntPtr.Zero) return null;
                    AXUIElementSetMessagingTimeout(app, 0.5f);
                    if (AXUIElementCopyAttributeValue(app, keyWindows, out windows) != 0 || windows == IntPtr.Zero) return null;
                    double x0 = from.X / scaling, y0 = from.Y / scaling, w0 = from.Width / scaling, h0 = from.Height / scaling;
                    IntPtr window = IntPtr.Zero;
                    for (long i = 0; i < CFArrayGetCount(windows) && window == IntPtr.Zero; i++)
                    {
                        IntPtr w = CFArrayGetValueAtIndex(windows, i);
                        CGPoint p = Read(w, keyPos, PointValue), s = Read(w, keySize, SizeValue);
                        if (Math.Abs(p.X - x0) <= 6 && Math.Abs(p.Y - y0) <= 6 && Math.Abs(s.X - w0) <= 6 && Math.Abs(s.Y - h0) <= 6) window = w;
                    }
                    if (window == IntPtr.Zero) return null;
                    const int steps = 7;
                    for (int k = 1; k <= steps; k++)
                    {
                        double t = 1 - Math.Pow(1 - k / (double)steps, 2);
                        CGPoint at = new CGPoint { X = x0 + (to.X / scaling - x0) * t, Y = y0 + (to.Y / scaling - y0) * t };
                        IntPtr v = AXValueCreate(PointValue, ref at);
                        int err = AXUIElementSetAttributeValue(window, keyPos, v);
                        CFRelease(v);
                        if (err != 0) { if (k == 1) return null; break; }
                        await Task.Delay(22);
                    }
                    CGPoint end = Read(window, keyPos, PointValue);
                    if (double.IsNaN(end.X)) return null;
                    return new PixelRect((int)Math.Round(end.X * scaling), (int)Math.Round(end.Y * scaling), from.Width, from.Height);
                }
                catch (Exception) { return null; }
                finally
                {
                    if (windows != IntPtr.Zero) CFRelease(windows);
                    if (app != IntPtr.Zero) CFRelease(app);
                    CFRelease(keyWindows); CFRelease(keyPos); CFRelease(keySize);
                }
            });
        }

        private static CGPoint Read(IntPtr element, IntPtr key, int type)
        {
            CGPoint p = new CGPoint { X = double.NaN, Y = double.NaN };
            if (AXUIElementCopyAttributeValue(element, key, out IntPtr v) == 0 && v != IntPtr.Zero) { if (!AXValueGetValue(v, type, out p)) p = new CGPoint { X = double.NaN, Y = double.NaN }; CFRelease(v); }
            return p;
        }

        private static IntPtr Key(string name) { return CFStringCreateWithCString(IntPtr.Zero, name, 0x08000100); }
        private const uint LeftDown = 1, LeftUp = 2, Moved = 5, LeftDragged = 6, HidTap = 0;

        // Whether macOS lets her click for you (System Settings › Privacy & Security › Accessibility).
        // Types a letter (or a few) straight into one app's process, not wherever the focus happens to be, so it can't land
        // in another app if you switch while she's typing.
        internal static void TypeInto(int pid, string text)
        {
            if (!OperatingSystem.IsMacOS() || string.IsNullOrEmpty(text)) return;
            ushort[] units = new ushort[text.Length];
            for (int i = 0; i < text.Length; i++) units[i] = text[i];
            foreach (bool down in new[] { true, false })
            {
                IntPtr e = CGEventCreateKeyboardEvent(IntPtr.Zero, 0, down);
                if (e == IntPtr.Zero) return;
                CGEventKeyboardSetUnicodeString(e, (nuint)units.Length, units);
                Mouse.Own(key: true);
                CGEventPostToPid(pid, e);
                CFRelease(e);
            }
        }

        // A key by its code into one app's process: 36 is Return, 51 Delete.
        internal static void KeyInto(int pid, ushort key)
        {
            if (!OperatingSystem.IsMacOS()) return;
            foreach (bool down in new[] { true, false })
            {
                IntPtr e = CGEventCreateKeyboardEvent(IntPtr.Zero, key, down);
                if (e == IntPtr.Zero) return;
                Mouse.Own(key: true);
                CGEventPostToPid(pid, e);
                CFRelease(e);
            }
        }

        internal static bool CanClick() { try { return OperatingSystem.IsMacOS() && CGPreflightPostEventAccess(); } catch (Exception) { return false; } }

        // Asks macOS in her own name, which also lists her under Accessibility; you turn her on there.
        internal static void AskToClick() { try { if (OperatingSystem.IsMacOS()) CGRequestPostEventAccess(); } catch (Exception) { } }

        // The Accessibility pane, so allowing her is one click away.
        internal static void OpenClickPermission() { Launch("/usr/bin/open", "x-apple.systempreferences:com.apple.preference.security?Privacy_Accessibility"); }

        // One left click at a point in screen pixels (the space of window positions); scaling maps them to CoreGraphics points.
        internal static async Task Click(PixelPoint at, double scaling)
        {
            if (!OperatingSystem.IsMacOS() || scaling <= 0) return;
            CGPoint p = new CGPoint { X = at.X / scaling, Y = at.Y / scaling };
            foreach (uint type in new[] { Moved, LeftDown, LeftUp })
            {
                IntPtr e = CGEventCreateMouseEvent(IntPtr.Zero, type, p, 0);
                if (e == IntPtr.Zero) return;
                Mouse.Own(key: false);
                CGEventPost(HidTap, e);
                CFRelease(e);
                await Task.Delay(type == Moved ? 60 : 40);
            }
        }

        // A left-button drag from one point to another in screen pixels, in even steps over about `seconds`.
        internal static async Task Drag(PixelPoint from, PixelPoint to, double scaling, double seconds = 1.2)
        {
            if (!OperatingSystem.IsMacOS() || scaling <= 0) return;
            void Post(uint type, double x, double y)
            {
                IntPtr e = CGEventCreateMouseEvent(IntPtr.Zero, type, new CGPoint { X = x / scaling, Y = y / scaling }, 0);
                if (e == IntPtr.Zero) return;
                Mouse.Own(key: false);
                CGEventPost(HidTap, e);
                CFRelease(e);
            }
            Post(Moved, from.X, from.Y);
            await Task.Delay(80);
            Post(LeftDown, from.X, from.Y);
            await Task.Delay(120);
            int steps = Math.Max(4, (int)(seconds * 50));
            for (int i = 1; i <= steps; i++)
            {
                Post(LeftDragged, from.X + (to.X - from.X) * (double)i / steps, from.Y + (to.Y - from.Y) * (double)i / steps);
                await Task.Delay((int)(seconds * 1000 / steps));
            }
            await Task.Delay(120);
            Post(LeftUp, to.X, to.Y);
        }

        // How she would open something: what to show you, the arguments for /usr/bin/open, and whether it would run code
        // (a script, an installer, an app from outside your Applications folders, an unusual link), which she says as she
        // opens it.
        internal sealed class OpenPlan
        {
            internal string Shown;
            internal string[] Args;
            internal bool RunsCode;
        }

        // Commands that delete things for good (rm skips the Trash) or can take the Mac down: the only ones that still wait for
        // your Run. Everything else she runs straight away.
        private static readonly System.Text.RegularExpressions.Regex RiskyCommand = new System.Text.RegularExpressions.Regex(
            @"\bsudo\b|\b(rm|rmdir|unlink)\s|\b(srm|shred|mkfs\w*|diskutil|dd|fdisk|gpt|csrutil|nvram|shutdown|reboot|halt)\b"
            + @"|>\s*/dev/r?disk|\b(curl|wget)\b[^|;&]*\|\s*(sudo\s+)?(ba|z)?sh\b|\bgit\s+(reset\s+--hard|clean\s+-\w*f|push\s+(-f\b|--force))"
            + @"|:\(\)\s*\{|\bkill(all)?\s+-9\s+-1|\blaunchctl\s+(unload|remove|bootout)|\btmutil\s+delete|\bch(mod|own)\s+-R\b|\bfind\b.*\s-delete\b",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        internal static bool Risky(string command) { return RiskyCommand.IsMatch(command ?? ""); }

        private static readonly string[] Runnable = { ".command", ".sh", ".zsh", ".bash", ".tool", ".pkg", ".mpkg", ".terminal", ".workflow", ".scpt", ".applescript", ".jar", ".py", ".rb", ".pl", ".js", ".shortcut" };

        // null when there is nothing to open: a path that does not exist.
        internal static OpenPlan PlanOpen(string what)
        {
            what = (what ?? "").Trim().Trim('"', '\'', '`');
            if (what.Length == 0) return null;
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            // A web page, or a pane of System Settings: straight away.
            if (what.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || what.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                || what.StartsWith("x-apple.systempreferences:", StringComparison.OrdinalIgnoreCase))
                return new OpenPlan { Shown = what, Args = new[] { what } };
            // Any other kind of link can start anything at all.
            if (System.Text.RegularExpressions.Regex.IsMatch(what, @"^[A-Za-z][A-Za-z0-9+.\-]*:") && !what.StartsWith("/") && !what.StartsWith("~"))
                return new OpenPlan { Shown = "'" + what + "'", Args = new[] { what }, RunsCode = true };
            if (what.StartsWith("~")) what = home + what.Substring(1);
            if (what.StartsWith("/"))
            {
                string path = what.TrimEnd('/');
                if (path.Length == 0) path = "/";
                bool isDir = Directory.Exists(path), isFile = File.Exists(path);
                if (!isDir && !isFile) return null;
                bool ask;
                if (path.EndsWith(".app", StringComparison.OrdinalIgnoreCase) && isDir)
                {
                    string[] trusted = { "/Applications/", "/System/Applications/", home + "/Applications/", "/System/Library/CoreServices/" };
                    ask = Array.Find(trusted, t => path.StartsWith(t, StringComparison.Ordinal)) == null;
                }
                else if (isDir) ask = false;
                else
                {
                    string ext = Path.GetExtension(path).ToLowerInvariant();
                    ask = Array.IndexOf(Runnable, ext) >= 0 || IsExecutable(path);
                }
                return new OpenPlan { Shown = path.Replace(home, "~"), Args = new[] { path }, RunsCode = ask };
            }
            // Otherwise an app by name: straight away (open says so when there is no such app).
            return new OpenPlan { Shown = what, Args = new[] { "-a", what } };
        }

        private static bool IsExecutable(string path)
        {
            try { return OperatingSystem.IsMacOS() && (File.GetUnixFileMode(path) & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0; }
            catch (Exception) { return false; }
        }

        // Opens it; false when open failed (no such app, say).
        internal static async Task<bool> Open(OpenPlan plan)
        {
            ProcessStartInfo info = new ProcessStartInfo("/usr/bin/open") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true };
            foreach (string a in plan.Args) info.ArgumentList.Add(a);
            try
            {
                using (Process p = Process.Start(info))
                {
                    await p.StandardError.ReadToEndAsync();
                    await p.WaitForExitAsync();
                    return p.ExitCode == 0;
                }
            }
            catch (Exception) { return false; }
        }

        // Runs a command in zsh (a login shell, so your PATH is there) in your home folder, with no input, for at most the
        // limit. Returns its exit code (-1 when stopped or it could not start) and the end of what it printed.
        internal static async Task<(int code, string output)> Run(string command, TimeSpan limit)
        {
            ProcessStartInfo info = new ProcessStartInfo("/bin/zsh")
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true,
                WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            };
            info.ArgumentList.Add("-lc");
            info.ArgumentList.Add(command);
            StringBuilder printed = new StringBuilder();
            object gate = new object();
            DataReceivedEventHandler keep = (sender, e) => { if (e.Data != null) lock (gate) if (printed.Length < 200_000) printed.AppendLine(e.Data); };
            try
            {
                using (Process p = Process.Start(info))
                {
                    p.StandardInput.Close();
                    p.OutputDataReceived += keep;
                    p.ErrorDataReceived += keep;
                    p.BeginOutputReadLine();
                    p.BeginErrorReadLine();
                    using (CancellationTokenSource timer = new CancellationTokenSource(limit))
                    {
                        try { await p.WaitForExitAsync(timer.Token); }
                        catch (OperationCanceledException)
                        {
                            try { p.Kill(true); } catch (Exception) { }
                            lock (gate) printed.AppendLine("(stopped: still running after " + (int)limit.TotalSeconds + " seconds)");
                            return (-1, Tail(printed, gate));
                        }
                    }
                    p.WaitForExit();
                    return (p.ExitCode, Tail(printed, gate));
                }
            }
            catch (Exception e) { return (-1, "could not start zsh: " + e.Message); }
        }

        private static string Tail(StringBuilder text, object gate)
        {
            lock (gate)
            {
                string all = text.ToString().TrimEnd();
                return all.Length <= 4000 ? all : "…" + all.Substring(all.Length - 4000);
            }
        }

        private static void Launch(string exe, string arg)
        {
            try
            {
                ProcessStartInfo info = new ProcessStartInfo(exe) { UseShellExecute = false };
                info.ArgumentList.Add(arg);
                Process.Start(info)?.Dispose();
            }
            catch (Exception) { }
        }
    }

    // Her ask before running a risky command: the exact command in her terminal plate, and RUN / NO. Says no by itself after a minute.
    // Only one at a time; a new ask answers the old one no.
    internal sealed class RunCard : Window
    {
        private readonly TextBlock heading = new TextBlock { FontFamily = TalkLook.Mono, FontSize = 10, Foreground = new SolidColorBrush(CutFrame.Red) };
        private readonly TextBlock command = new TextBlock { FontFamily = TalkLook.Mono, FontSize = 12.5, LineHeight = 18, Foreground = TalkLook.Ink, TextWrapping = TextWrapping.Wrap, MaxWidth = 330, MaxLines = 8, TextTrimming = TextTrimming.CharacterEllipsis };
        private readonly Border yes, no;
        private readonly DispatcherTimer expire = new DispatcherTimer { Interval = TimeSpan.FromSeconds(60) };
        private readonly DispatcherTimer follow = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        private TaskCompletionSource<bool> answer;
        private Func<PixelPoint> anchor;

        internal RunCard()
        {
            TalkLook.Floating(this);
            ShowActivated = false;
            yes = Choice("RUN", CutFrame.Cyan, () => Answer(true));
            no = Choice("NO", Color.FromRgb(150, 154, 166), () => Answer(false));
            StackPanel buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Margin = new Thickness(0, 6, 0, 0) };
            buttons.Children.Add(yes);
            buttons.Children.Add(no);
            StackPanel stack = new StackPanel { Margin = new Thickness(30, 12, 18, 14), Spacing = 6 };
            stack.Children.Add(heading);
            stack.Children.Add(command);
            stack.Children.Add(buttons);
            Grid layers = new Grid { MinWidth = 260 };
            layers.Children.Add(new CutFrame());
            layers.Children.Add(stack);
            Content = layers;
            expire.Tick += delegate { Answer(false); };
            // Hidden any other way (she hides, say): that is a no, so nothing is left waiting on it.
            PropertyChanged += delegate(object sender, AvaloniaPropertyChangedEventArgs e)
            {
                if (e.Property == IsVisibleProperty && !IsVisible && answer != null && !answer.Task.IsCompleted) { expire.Stop(); answer.TrySetResult(false); }
            };
            follow.Tick += delegate { if (IsVisible) Place(); else follow.Stop(); };
        }

        private static Border Choice(string label, Color colour, Action picked)
        {
            Border b = new Border
            {
                BorderBrush = new SolidColorBrush(colour), BorderThickness = new Thickness(1.5), Padding = new Thickness(14, 4), Background = Brushes.Transparent,
                Child = new TextBlock { Text = label, FontFamily = TalkLook.Mono, FontSize = 12, Foreground = new SolidColorBrush(colour) },
                Cursor = new Cursor(StandardCursorType.Hand),
            };
            b.PointerEntered += delegate { b.Background = new SolidColorBrush(Color.FromArgb(60, colour.R, colour.G, colour.B)); };
            b.PointerExited += delegate { b.Background = Brushes.Transparent; };
            b.PointerPressed += delegate(object sender, PointerPressedEventArgs e) { e.Handled = true; picked(); };
            return b;
        }

        // Where its bottom-centre goes (over her head), re-read while it shows.
        internal void Follow(Func<PixelPoint> bottomCentre) { anchor = bottomCentre; }

        // Shows the command and waits for RUN (true) or NO, or a minute of nothing (false).
        internal Task<bool> Ask(string shown, string what = "WANTS TO RUN")
        {
            answer?.TrySetResult(false);
            answer = new TaskCompletionSource<bool>();
            heading.Text = "SOLIN // " + what;
            command.Text = shown;
            Show();
            Spaces.Front(this);
            Place();
            follow.Start();
            expire.Stop();
            expire.Start();
            return answer.Task;
        }

        internal bool Waiting { get { return answer != null && !answer.Task.IsCompleted; } }

        private void Answer(bool run)
        {
            expire.Stop();
            Hide();
            answer?.TrySetResult(run);
        }

        private void Place()
        {
            if (anchor == null) return;
            PixelPoint at = anchor();
            double scale = Screens.ScreenFromPoint(at)?.Scaling ?? Screens.Primary?.Scaling ?? 1;
            int wide = (int)(Bounds.Width * scale), tall = (int)(Bounds.Height * scale);
            if (wide == 0) return;
            PixelPoint want = new PixelPoint(at.X - wide / 2, at.Y - tall);
            Screen screen = Screens.ScreenFromPoint(at) ?? Screens.Primary;
            if (screen != null)
            {
                PixelRect area = screen.WorkingArea;
                want = new PixelPoint(Math.Clamp(want.X, area.X, Math.Max(area.X, area.Right - wide)), Math.Clamp(want.Y, area.Y, Math.Max(area.Y, area.Bottom - tall)));
            }
            if (want != Position) Position = want;
        }
    }
}
