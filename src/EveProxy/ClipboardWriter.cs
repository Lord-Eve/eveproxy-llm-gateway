using System;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace EveProxy;

public static class ClipboardWriter
{
    internal const int Attempts = 20;
    internal static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(50);

    // Places plain Unicode text directly with the Win32 clipboard API instead of WPF's Clipboard.SetDataObject.
    // The WPF path goes through OLE: it Thread.Sleeps on the UI thread between its own internal retries and
    // publishes a COM data object that clipboard monitors (Win+V history, clipboard managers, remote desktop)
    // must call back into while that same thread sleeps. A busy clipboard therefore froze the window for
    // seconds and the copy usually still failed. Here the clipboard is held only for the few calls that put
    // already-rendered text on it, and contention is retried with non-blocking awaits.
    public static async Task<bool> CopyAsync(string text, IntPtr owner, Func<string, IntPtr, bool>? tryWrite = null)
    {
        tryWrite ??= TryWrite;
        for (int attempt = 1; ; attempt++)
        {
            if (tryWrite(text, owner)) return true;
            if (attempt >= Attempts) return false;
            await Task.Delay(RetryDelay);
        }
    }

    internal static bool TryWrite(string text, IntPtr owner)
    {
        // A null owner would make SetClipboardData fail after EmptyClipboard has already discarded the old content.
        if (owner == IntPtr.Zero) return false;
        // Fails immediately when another process holds the clipboard open; the caller retries shortly.
        if (!OpenClipboard(owner)) return false;
        try
        {
            if (!EmptyClipboard()) return false;
            IntPtr memory = GlobalAlloc(GmemMoveable, (UIntPtr)((text.Length + 1) * sizeof(char)));
            if (memory == IntPtr.Zero) return false;
            bool owned = false;
            try
            {
                IntPtr target = GlobalLock(memory);
                if (target == IntPtr.Zero) return false;
                try
                {
                    Marshal.Copy(text.ToCharArray(), 0, target, text.Length);
                    Marshal.WriteInt16(target, text.Length * sizeof(char), 0);
                }
                finally { GlobalUnlock(memory); }
                // On success the system owns the memory, and the text stays available after this process exits.
                owned = SetClipboardData(CfUnicodeText, memory) != IntPtr.Zero;
                return owned;
            }
            finally { if (!owned) GlobalFree(memory); }
        }
        finally { CloseClipboard(); }
    }

    private const uint CfUnicodeText = 13;
    private const uint GmemMoveable = 0x0002;

    [DllImport("user32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool OpenClipboard(IntPtr owner);
    [DllImport("user32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CloseClipboard();
    [DllImport("user32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool EmptyClipboard();
    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr SetClipboardData(uint format, IntPtr memory);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr GlobalAlloc(uint flags, UIntPtr bytes);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr GlobalLock(IntPtr memory);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GlobalUnlock(IntPtr memory);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr GlobalFree(IntPtr memory);
}
