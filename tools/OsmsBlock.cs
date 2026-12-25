// Tiny stub shown when a blocked application is launched (Image File Execution Options).
// Compiled with the .NET Framework csc (always present on Windows 10/11) so the exe has no
// runtime prerequisites: csc /target:winexe /out:Tools\OsmsBlock.exe Tools\OsmsBlock.cs
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

static class OsmsBlockProgram
{
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int MessageBoxW(IntPtr hWnd, string text, string caption, uint type);

    [STAThread]
    private static void Main(string[] args)
    {
        string name = "This program";
        try
        {
            if (args.Length > 0 && !string.IsNullOrWhiteSpace(args[0]))
                name = Path.GetFileName(args[0]);
        }
        catch { }

        const uint MB_OK = 0x00000000;
        const uint MB_ICONWARNING = 0x00000030;
        const uint MB_TOPMOST = 0x00040000;
        const uint MB_SYSTEMMODAL = 0x00001000;

        string text = name + " is blocked on this PC.\r\n\r\nOpen the OpenStreamMS dashboard -> Control to unblock it.";
        // Background thread: the box closes by itself after a few seconds so a stubborn app
        // cannot flood the screen with dialogs.
        var t = new Thread(() => MessageBoxW(IntPtr.Zero, text, "Blocked by OpenStreamMS", MB_OK | MB_ICONWARNING | MB_TOPMOST | MB_SYSTEMMODAL));
        t.IsBackground = true;
        t.Start();
        Thread.Sleep(3500);
    }
}
