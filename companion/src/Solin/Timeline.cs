using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Avalonia.Threading;

namespace Solin.Companion
{
    // What you've been doing lately, as the Mac itself tells it: which app is in front and its window's title, when you type,
    // when you step away and come back, how long you've stayed in one app, and how much your screen changed. Kept in memory
    // for fifteen minutes, never written anywhere. Each event goes to whoever listens (her reflexes) the moment it happens;
    // Story() is the last few minutes in a few lines, for her brain. Nothing is read while a password field has the keyboard
    // (macOS secure input) or a password manager is in front: those minutes show as "something private".
    internal sealed class Timeline
    {
        internal enum Kind { App, Title, Typed, Away, Back, Switching, Error, Stretch, Change, Private, Studio }

        internal sealed class Event
        {
            internal DateTime At;
            internal Kind Kind;
            internal string App, Text;
            internal double Seconds;
        }

        private const string ObjC = "/usr/lib/libobjc.A.dylib";
        private const string Graphics = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics";
        private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
        private const string AppServices = "/System/Library/Frameworks/ApplicationServices.framework/ApplicationServices";
        private const string Carbon = "/System/Library/Frameworks/Carbon.framework/Carbon";
        [DllImport(ObjC)] private static extern IntPtr objc_getClass(string name);
        [DllImport(ObjC)] private static extern IntPtr sel_registerName(string name);
        [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern IntPtr Send(IntPtr target, IntPtr selector);
        [DllImport(ObjC, EntryPoint = "objc_msgSend")] private static extern int SendInt(IntPtr target, IntPtr selector);
        [DllImport(Carbon)] [return: MarshalAs(UnmanagedType.I1)] private static extern bool IsSecureEventInputEnabled();
        [DllImport(Graphics)] private static extern IntPtr CGSessionCopyCurrentDictionary();
        [DllImport(Graphics)] private static extern uint CGMainDisplayID();
        [DllImport(Graphics)] private static extern int CGDisplayIsAsleep(uint display);
        [DllImport(CoreFoundation)] [return: MarshalAs(UnmanagedType.I1)] private static extern bool CFDictionaryContainsKey(IntPtr dict, IntPtr key);
        [DllImport(CoreFoundation, EntryPoint = "CFStringCreateWithCString")] private static extern IntPtr MakeString(IntPtr alloc, string text, uint encoding);
        [DllImport(CoreFoundation, EntryPoint = "CFRelease")] private static extern void Release(IntPtr cf);
        [DllImport(AppServices)] [return: MarshalAs(UnmanagedType.I1)] private static extern bool AXIsProcessTrusted();
        [DllImport(AppServices)] private static extern IntPtr AXUIElementCreateApplication(int pid);
        [DllImport(AppServices)] private static extern int AXUIElementCopyAttributeValue(IntPtr element, IntPtr attribute, out IntPtr value);
        [DllImport(AppServices)] private static extern int AXUIElementSetMessagingTimeout(IntPtr element, float seconds);
        [DllImport(CoreFoundation)] private static extern IntPtr CFStringCreateWithCString(IntPtr alloc, string text, uint encoding);
        [DllImport(CoreFoundation)] [return: MarshalAs(UnmanagedType.I1)] private static extern bool CFStringGetCString(IntPtr text, byte[] buffer, long size, uint encoding);
        [DllImport(CoreFoundation)] private static extern IntPtr CFGetTypeID(IntPtr value);
        [DllImport(CoreFoundation)] private static extern IntPtr CFStringGetTypeID();
        [DllImport(CoreFoundation)] private static extern void CFRelease(IntPtr value);
        private const uint Utf8 = 0x08000100;

        // Password managers: nothing of theirs is read or pictured. Matched against the app's name, case ignored.
        internal static readonly string[] PrivateApps = { "1password", "bitwarden", "keychain access", "passwords", "lastpass", "dashlane", "keepass", "enpass", "proton pass", "nordpass" };
        // Window titles that mean money or passwords: treated the same.
        private static readonly string[] PrivateTitles = { "password", "bank", "credit card", "card number", "sign in to", "log in to" };
        // Words in a window title that say something went wrong.
        private static readonly System.Text.RegularExpressions.Regex Trouble = new System.Text.RegularExpressions.Regex(
            @"\b(error|errors|failed|failure|exception|crash(ed)?|not responding|traceback|segfault|fatal)\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        internal event Action<Event> Happened;
        internal bool Debug = Environment.GetEnvironmentVariable("SOLIN_DEBUG_TIMELINE") == "1";

        private readonly List<Event> events = new List<Event>();
        private readonly DispatcherTimer tick = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        private readonly Queue<DateTime> switches = new Queue<DateTime>();
        private readonly HashSet<int> stretchSaid = new HashSet<int>();
        private string app, title, titleSeen;
        private int pid;
        private DateTime appSince = DateTime.Now, titleSeenAt = DateTime.Now, lastSwitching = DateTime.MinValue, lastTrouble = DateTime.MinValue;
        private string troubleTitle;
        private DateTime? typingSince, awaySince;
        private bool privateNow, readingTitle;

        // Who's in front and whether it's private right now, for the replay.
        internal string App => app;
        internal string Title => privateNow ? null : title;
        internal bool Private => privateNow;
        // Seconds you've been in the app in front.
        internal double InApp => (DateTime.Now - appSince).TotalSeconds;
        // Whether you're typing this moment, and away (no input for two minutes).
        internal bool Typing => typingSince.HasValue;
        internal bool Away => awaySince.HasValue;

        internal Timeline()
        {
            tick.Tick += delegate { Poll(); };
        }

        internal void Start() { if (OperatingSystem.IsMacOS()) tick.Start(); }
        internal void Stop() { tick.Stop(); }

        // From the backend's connection to Roblox Studio: something happened in a place (kind: open, close, play, stop, error,
        // warning). The event's App is the place, its Text "kind: what".
        internal void Studio(string kind, string place, string text)
        {
            Emit(Kind.Studio, place, kind + (string.IsNullOrEmpty(text) ? "" : ": " + text), 0);
        }

        // From her replay: how much one screen changed since its last picture (0 to 1). A big change counts at most every
        // twenty seconds (text streaming in a window changes it every few), a near-total one (a new app full screen) always.
        private DateTime lastChange = DateTime.MinValue;
        internal void ScreenChanged(double amount, Avalonia.PixelRect screen)
        {
            if (amount < 0.3 || (amount < 0.6 && (DateTime.Now - lastChange).TotalSeconds < 20)) return;
            lastChange = DateTime.Now;
            Emit(Kind.Change, app, "screen " + screen.Width + "x" + screen.Height, amount);
        }

        private void Poll()
        {
            DateTime now = DateTime.Now;
            bool secure = false;
            try { secure = IsSecureEventInputEnabled(); } catch (Exception) { }
            (string name, int id) = Front();
            // Her own windows coming forward (her chat, a card) isn't you switching apps.
            if (name != null && id != Environment.ProcessId && name != app)
            {
                string from = app;
                app = name;
                pid = id;
                appSince = now;
                title = null;
                titleSeen = null;
                stretchSaid.Clear();
                if (from != null)
                {
                    Emit(Kind.App, name, "from " + from, 0);
                    switches.Enqueue(now);
                }
            }
            while (switches.Count > 0 && (now - switches.Peek()).TotalSeconds > 30) switches.Dequeue();
            if (switches.Count >= 6 && (now - lastSwitching).TotalSeconds > 60)
            {
                lastSwitching = now;
                Emit(Kind.Switching, app, switches.Count + " apps in half a minute", 0);
            }
            bool wasPrivate = privateNow;
            privateNow = secure || IsPrivateApp(app) || IsPrivateTitle(title);
            if (privateNow && !wasPrivate) Emit(Kind.Private, null, secure ? "a password field" : "a private window", 0);
            if (!privateNow && !secure) ReadTitle(now);
            Keys(now);
            Presence(now);
            // A long stretch in one app: twenty minutes, forty-five, ninety.
            int minutes = (int)InApp / 60;
            foreach (int mark in new[] { 20, 45, 90 })
                if (minutes >= mark && stretchSaid.Add(mark) && !Away) Emit(Kind.Stretch, app, mark + " minutes in it", InApp);
            while (events.Count > 0 && (now - events[0].At).TotalMinutes > 15) events.RemoveAt(0);
        }

        // The front window's title, through Accessibility, off the UI thread (a stuck app can take a while to answer). A new
        // title counts once it has held for two seconds, so a terminal's title flickering as it works isn't a stream of events.
        private void ReadTitle(DateTime now)
        {
            if (readingTitle || pid <= 0 || !Trusted()) return;
            readingTitle = true;
            int of = pid;
            string forApp = app;
            Task.Run(() => WindowTitle(of)).ContinueWith(t =>
            {
                Dispatcher.UIThread.Post(() =>
                {
                    readingTitle = false;
                    string got = t.IsCompletedSuccessfully ? t.Result : null;
                    if (forApp != app || string.IsNullOrWhiteSpace(got)) return;
                    got = got.Trim();
                    if (got.Length > 90) got = got.Substring(0, 90) + "…";
                    if (got != titleSeen) { titleSeen = got; titleSeenAt = DateTime.Now; return; }
                    if (got == title || (DateTime.Now - titleSeenAt).TotalSeconds < 2) return;
                    bool first = title == null;
                    title = got;
                    if (IsPrivateTitle(got)) { privateNow = true; return; }
                    if (!first || InApp > 3) Emit(Kind.Title, app, got, 0);
                    if (Trouble.IsMatch(got) && (got != troubleTitle || (DateTime.Now - lastTrouble).TotalMinutes > 5))
                    {
                        troubleTitle = got;
                        lastTrouble = DateTime.Now;
                        Emit(Kind.Error, app, got, 0);
                    }
                });
            });
        }

        // Typing: a burst starts at the first key and ends four seconds after the last; one of eight seconds or more counts.
        private void Keys(DateTime now)
        {
            // Your keys only: the ones she types into her notes are left out.
            double? keyIdle = Mouse.KeyIdleSeconds();
            if (!keyIdle.HasValue) return;
            double sinceKey = keyIdle.Value;
            if (sinceKey < 1.2 && !typingSince.HasValue) typingSince = now.AddSeconds(-sinceKey);
            else if (sinceKey > 4 && typingSince.HasValue)
            {
                double burst = (now.AddSeconds(-sinceKey) - typingSince.Value).TotalSeconds;
                typingSince = null;
                if (burst >= 8 && !privateNow) Emit(Kind.Typed, app, "typed for " + Math.Round(burst) + "s", burst);
            }
        }

        // Away after two minutes with no key, click or move; back at the first one after.
        private void Presence(DateTime now)
        {
            double? idle = Mouse.IdleSeconds();
            if (!idle.HasValue) return;
            if (!awaySince.HasValue && idle.Value >= 120)
            {
                awaySince = now.AddSeconds(-idle.Value);
                Emit(Kind.Away, app, "", idle.Value);
            }
            else if (awaySince.HasValue && idle.Value < 2)
            {
                double gone = (now - awaySince.Value).TotalSeconds;
                awaySince = null;
                Emit(Kind.Back, app, "after " + Span(gone), gone);
            }
        }

        private void Emit(Kind kind, string what, string text, double seconds)
        {
            Event e = new Event { At = DateTime.Now, Kind = kind, App = what, Text = text ?? "", Seconds = seconds };
            events.Add(e);
            if (Debug) Console.WriteLine("[timeline] " + e.At.ToString("HH:mm:ss") + " " + kind + " " + what + " | " + e.Text);
            try { Happened?.Invoke(e); } catch (Exception failure) { if (Debug) Console.WriteLine("[timeline] listener failed: " + failure.Message); }
        }

        // The last few minutes, oldest first, as short lines, then where things stand now. Window titles are quoted: they are
        // other apps' text, only data. At most about 1400 characters.
        internal string Story(double minutes = 8)
        {
            DateTime now = DateTime.Now;
            List<string> lines = new List<string>();
            foreach (Event e in events)
            {
                if ((now - e.At).TotalMinutes > minutes) continue;
                string ago = Span((now - e.At).TotalSeconds) + " ago: ";
                string line = e.Kind switch
                {
                    Kind.App => "switched to " + e.App + " (" + e.Text + ")",
                    Kind.Title => "in " + e.App + ", window \"" + e.Text + "\"",
                    Kind.Typed => "typed for " + Span(e.Seconds) + " in " + e.App,
                    Kind.Away => "stepped away from the Mac",
                    Kind.Back => "came back " + e.Text,
                    Kind.Switching => "flicking between apps (" + e.Text + ")",
                    Kind.Error => "a window title in " + e.App + " looked like trouble: \"" + e.Text + "\"",
                    Kind.Stretch => "been in " + e.App + " for " + Span(e.Seconds) + " straight",
                    Kind.Change => "the screen changed a lot",
                    Kind.Private => "something private came up (" + e.Text + "); you didn't look",
                    Kind.Studio => StudioLine(e),
                    _ => null,
                };
                if (line == null) continue;
                // Several screen changes in a row read as one.
                if (lines.Count > 0 && e.Kind == Kind.Change && lines[lines.Count - 1].EndsWith("the screen changed a lot")) continue;
                lines.Add(ago + line);
            }
            if (lines.Count > 14) lines.RemoveRange(0, lines.Count - 14);
            string state = app == null ? "" : "Now: in " + app + (Title != null ? " (\"" + Title + "\")" : privateNow ? " (private, not read)" : "") + " for " + Span(InApp)
                + (Typing ? ", typing" : "") + (Away ? ", away from the Mac for " + Span((now - awaySince.Value).TotalSeconds) : "") + ".";
            string text = (lines.Count > 0 ? string.Join("\n", lines) + "\n" : "") + state;
            return text.Length > 1400 ? text.Substring(text.Length - 1400) : text;
        }

        private static string StudioLine(Event e)
        {
            string kind = e.Text.Split(':')[0], what = e.Text.Length > kind.Length + 2 ? e.Text.Substring(kind.Length + 2) : "";
            if (what.Length > 120) what = what.Substring(0, 120) + "…";
            return kind switch
            {
                "open" => "opened " + e.App + " in Roblox Studio",
                "close" => "closed " + e.App + " in Roblox Studio",
                "play" => "started a playtest of " + e.App + " in Roblox Studio",
                "stop" => "stopped playtesting " + e.App,
                "error" => "Roblox Studio's Output in " + e.App + " showed an error: \"" + what + "\"",
                "again" => "the usual error came up again in " + e.App + ": \"" + what + "\"",
                "warning" => "a warning in " + e.App + "'s Output: \"" + what + "\"",
                _ => "something in Roblox Studio (" + e.Text + ")",
            };
        }

        // The kind of a Studio event: open, close, play, stop, error, again (an error they've had before) or warning.
        internal static string StudioKind(Event e) { return e.Kind == Kind.Studio ? e.Text.Split(':')[0] : null; }

        internal static string Span(double seconds)
        {
            if (seconds < 90) return Math.Max(1, (int)Math.Round(seconds)) + "s";
            if (seconds < 3600) return (int)Math.Round(seconds / 60) + " min";
            double hours = seconds / 3600;
            return (hours < 10 ? hours.ToString("0.#") : ((int)hours).ToString()) + " h";
        }

        internal static bool IsPrivateApp(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            string lower = name.ToLowerInvariant();
            foreach (string p in PrivateApps) if (lower.Contains(p)) return true;
            return false;
        }

        private static bool IsPrivateTitle(string text)
        {
            if (string.IsNullOrEmpty(text)) return false;
            string lower = text.ToLowerInvariant();
            foreach (string p in PrivateTitles) if (lower.Contains(p)) return true;
            return false;
        }

        // The app in front, its name and process id (null and 0 if it can't be read).
        internal static (string name, int pid) FrontApp() { return Front(); }

        // Whether the Mac's screen is locked or its display asleep: nothing to play with then.
        internal static bool Locked()
        {
            if (!OperatingSystem.IsMacOS()) return false;
            try
            {
                if (CGDisplayIsAsleep(CGMainDisplayID()) != 0) return true;
                IntPtr session = CGSessionCopyCurrentDictionary();
                if (session == IntPtr.Zero) return true;
                IntPtr key = MakeString(IntPtr.Zero, "CGSSessionScreenIsLocked", 0x08000100);
                bool locked = CFDictionaryContainsKey(session, key);
                Release(key);
                Release(session);
                return locked;
            }
            catch (Exception) { return false; }
        }

        // The app in front: its name and process id.
        private static (string, int) Front()
        {
            try
            {
                IntPtr workspace = Send(objc_getClass("NSWorkspace"), sel_registerName("sharedWorkspace"));
                IntPtr front = Send(workspace, sel_registerName("frontmostApplication"));
                if (front == IntPtr.Zero) return (null, 0);
                IntPtr name = Send(front, sel_registerName("localizedName"));
                string text = name == IntPtr.Zero ? null : Marshal.PtrToStringUTF8(Send(name, sel_registerName("UTF8String")));
                return (text, SendInt(front, sel_registerName("processIdentifier")));
            }
            catch (Exception) { return (null, 0); }
        }

        private static bool? trusted;
        private static DateTime trustedAt;
        private static bool Trusted()
        {
            if (!trusted.HasValue || (DateTime.Now - trustedAt).TotalSeconds > 30)
            {
                try { trusted = OperatingSystem.IsMacOS() && AXIsProcessTrusted(); } catch (Exception) { trusted = false; }
                trustedAt = DateTime.Now;
            }
            return trusted.Value;
        }

        private static string WindowTitle(int pid)
        {
            IntPtr app = IntPtr.Zero, window = IntPtr.Zero, title = IntPtr.Zero;
            IntPtr focused = CFStringCreateWithCString(IntPtr.Zero, "AXFocusedWindow", Utf8), titleKey = CFStringCreateWithCString(IntPtr.Zero, "AXTitle", Utf8);
            try
            {
                app = AXUIElementCreateApplication(pid);
                if (app == IntPtr.Zero) return null;
                AXUIElementSetMessagingTimeout(app, 0.4f);
                if (AXUIElementCopyAttributeValue(app, focused, out window) != 0 || window == IntPtr.Zero) return null;
                if (AXUIElementCopyAttributeValue(window, titleKey, out title) != 0 || title == IntPtr.Zero) return null;
                if (CFGetTypeID(title) != CFStringGetTypeID()) return null;
                byte[] buffer = new byte[1024];
                return CFStringGetCString(title, buffer, buffer.Length, Utf8) ? System.Text.Encoding.UTF8.GetString(buffer).TrimEnd('\0') : null;
            }
            catch (Exception) { return null; }
            finally
            {
                if (title != IntPtr.Zero) CFRelease(title);
                if (window != IntPtr.Zero) CFRelease(window);
                if (app != IntPtr.Zero) CFRelease(app);
                CFRelease(focused);
                CFRelease(titleKey);
            }
        }
    }
}
