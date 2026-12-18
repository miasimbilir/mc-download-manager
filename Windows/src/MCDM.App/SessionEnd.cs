using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Platform;

namespace MCDM.App;

/// Windows asks every app whether it may end the session (WM_QUERYENDSESSION), and another app can still stop it
/// ("This app is preventing shutdown" ▸ Cancel). Avalonia's own answer ends the app right at the question, so after a
/// cancelled shutdown the download manager was gone (Victus, round 9). Here the question only saves the list and pauses
/// the downloads; the app ends when the session really ends (WM_ENDSESSION, TRUE) and carries on when it does not.
internal static class SessionEnd
{
    private const uint WM_ENDSESSION = 0x0016;

    /// False where this cannot be set up (not Windows, another Avalonia): the caller keeps the old way.
    public static bool Watch(IClassicDesktopStyleApplicationLifetime lifetime, Window window, Action asked, Action<bool> ended)
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            // What the lifetime listens to, once it has (it subscribes when the app starts running: call this after).
            var platform = lifetime.GetType().GetField("_platformLifetimeEventsImpl", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.GetValue(lifetime) as IPlatformLifetimeEventsImpl;
            var own = lifetime.GetType().GetMethod("OnShutdownRequested", BindingFlags.Instance | BindingFlags.NonPublic);
            if (platform == null || own == null) return false;
            var shutdownRequested = typeof(IPlatformLifetimeEventsImpl).GetEvent("ShutdownRequested", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (shutdownRequested?.GetAddMethod(true) is not { } add || shutdownRequested.GetRemoveMethod(true) is not { } remove) return false;
            // The window gets WM_ENDSESSION even while it is hidden in the notification area.
            Win32Properties.AddWndProcHookCallback(window, (IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam, ref bool handled) =>
            {
                if (msg == WM_ENDSESSION) ended(wParam != IntPtr.Zero);
                return IntPtr.Zero;
            });
            remove.Invoke(platform, [own.CreateDelegate(typeof(EventHandler<ShutdownRequestedEventArgs>), lifetime)]);
            // Never cancelled: the app does not hold the session up.
            add.Invoke(platform, [new EventHandler<ShutdownRequestedEventArgs>((_, _) => asked())]);
            return true;
        }
        catch (Exception e)
        {
            CrashLog.Write(e);
            return false;
        }
    }
}
