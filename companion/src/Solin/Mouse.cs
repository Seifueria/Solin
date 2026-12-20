// Solin-owned; not derived from upstream.
using System;
using System.Runtime.InteropServices;
using Avalonia;

namespace Solin.Companion
{
    // Where the cursor is on screen, even when it is nowhere near her window. macOS only; elsewhere returns null.
    internal static class Mouse
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct CGPoint { public double X, Y; }

        private const string CoreGraphics = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics";
        private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";

        [DllImport(CoreGraphics)] private static extern IntPtr CGEventCreate(IntPtr source);
        [DllImport(CoreGraphics)] private static extern CGPoint CGEventGetLocation(IntPtr evt);
        [DllImport(CoreFoundation)] private static extern void CFRelease(IntPtr cf);
        [DllImport(CoreGraphics)] private static extern double CGEventSourceSecondsSinceLastEventType(int stateId, uint eventType);
        private const int CombinedSessionState = 1;
        private const uint AnyInput = 0xFFFFFFFF;

        [DllImport(CoreGraphics)] private static extern int CGWarpMouseCursorPosition(CGPoint to);
        [DllImport(CoreGraphics)] private static extern bool CGEventSourceButtonState(int stateId, uint button);

        // Whether a mouse button is down right now: then she leaves the cursor alone.
        internal static bool ButtonDown()
        {
            if (!OperatingSystem.IsMacOS()) return true;
            try { return CGEventSourceButtonState(CombinedSessionState, 0) || CGEventSourceButtonState(CombinedSessionState, 1); }
            catch (Exception) { return true; }
        }

        // Moves the cursor to a point in screen pixels (the same space as Position). For her tug on it; nothing else.
        internal static void Warp(PixelPoint to, double scaling)
        {
            if (!OperatingSystem.IsMacOS() || scaling <= 0) return;
            Own(key: false);
            try { CGWarpMouseCursorPosition(new CGPoint { X = to.X / scaling, Y = to.Y / scaling }); }
            catch (Exception) { }
        }

        // Seconds since your last key, click or mouse move anywhere on the Mac; null where it cannot be read. Her own input
        // (the keys she types into her notes, her clicks and drags, her tug on the cursor) counts as input to macOS like
        // yours, so it's noted as she sends it and left out: her typing doesn't make her think you're back.
        internal static double? IdleSeconds() { return Since(all: true); }

        // The same, for key presses alone (for telling when you're typing).
        internal static double? KeyIdleSeconds() { return Since(all: false); }

        private const uint KeyDown = 10, FlagsChanged = 12;
        // Left and right down, moved, left and right dragged, scroll, other button down and dragged.
        private static readonly uint[] PointerTypes = { 1, 3, 5, 6, 7, 22, 25, 27 };
        private static readonly object ownLock = new object();
        private static readonly System.Collections.Generic.List<double> ownKeys = new System.Collections.Generic.List<double>(), ownPointer = new System.Collections.Generic.List<double>();
        private static double youLast = double.NegativeInfinity, youKeyLast = double.NegativeInfinity;

        private static double Clock() { return System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency; }

        // She's about to send a key (key) or a mouse event of her own.
        internal static void Own(bool key)
        {
            lock (ownLock)
            {
                System.Collections.Generic.List<double> list = key ? ownKeys : ownPointer;
                list.Add(Clock());
                if (list.Count > 6000) list.RemoveRange(0, 1000);
            }
        }

        // Whether one of hers was sent within a quarter second of this moment (times in order, so a binary search).
        private static bool Hers(System.Collections.Generic.List<double> own, double at)
        {
            if (own.Count == 0) return false;
            int i = own.BinarySearch(at);
            if (i >= 0) return true;
            i = ~i;
            return (i < own.Count && own[i] - at < 0.25) || (i > 0 && at - own[i - 1] < 0.25);
        }

        private static double? Since(bool all)
        {
            if (!OperatingSystem.IsMacOS()) return null;
            try
            {
                double now = Clock();
                lock (ownLock)
                {
                    double latest = all ? youLast : youKeyLast;
                    void Take(uint type, System.Collections.Generic.List<double> own)
                    {
                        double at = now - CGEventSourceSecondsSinceLastEventType(CombinedSessionState, type);
                        if (own == null || !Hers(own, at)) latest = Math.Max(latest, at);
                    }
                    Take(KeyDown, ownKeys);
                    if (all)
                    {
                        Take(FlagsChanged, null);
                        foreach (uint type in PointerTypes) Take(type, ownPointer);
                    }
                    if (all) youLast = latest; else youKeyLast = latest;
                    return double.IsNegativeInfinity(latest) ? CGEventSourceSecondsSinceLastEventType(CombinedSessionState, AnyInput) : Math.Max(0, now - latest);
                }
            }
            catch (Exception) { return null; }
        }

        // In screen pixels, the same space as a window's Position; scaling maps CoreGraphics points onto it.
        internal static PixelPoint? Position(double scaling)
        {
            if (!OperatingSystem.IsMacOS()) return null;
            IntPtr evt = IntPtr.Zero;
            try
            {
                evt = CGEventCreate(IntPtr.Zero);
                if (evt == IntPtr.Zero) return null;
                CGPoint at = CGEventGetLocation(evt);
                return new PixelPoint((int)Math.Round(at.X * scaling), (int)Math.Round(at.Y * scaling));
            }
            catch (Exception) { return null; }
            finally { if (evt != IntPtr.Zero) CFRelease(evt); }
        }
    }
}
