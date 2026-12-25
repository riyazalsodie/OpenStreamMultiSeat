// Tiny notice shown when a blocked application is launched.
// Compiled with the .NET Framework csc (always present on Windows 10/11) so the exe has no
// runtime prerequisites:
//   csc /nologo /target:winexe /optimize+ /out:Tools\OsmsBlock.exe Tools\OsmsBlock.cs
//
// Used in two ways:
//  - Image File Execution Options Debugger (whole-PC mode): called as OsmsBlock.exe <target.exe> ...
//  - Seat watcher (seats-only mode): called as OsmsBlock.exe --notify <name.exe>
// It only shows the notice; it never launches the target.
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
            if (args.Length >= 2 && string.Equals(args[0], "--notify", StringComparison.OrdinalIgnoreCase))
                name = Path.GetFileName(args[1]);
            else if (args.Length >= 1 && !string.IsNullOrWhiteSpace(args[0]) &&
                     !string.Equals(args[0], "--notify", StringComparison.OrdinalIgnoreCase))
                name = Path.GetFileName(args[0]);
            if (string.IsNullOrWhiteSpace(name)) name = "This program";
        }
        catch { }

        const uint MB_OK = 0x00000000;
        const uint MB_ICONWARNING = 0x00000030;
        const uint MB_TOPMOST = 0x00040000;
        const uint MB_SYSTEMMODAL = 0x00001000;

        string text = name + " is blocked by OpenStreamMS.\r\n\r\nOpen the OpenStreamMS dashboard -> Control to unblock it.";
        // Background thread: the box closes by itself after a few seconds so a stubborn app
        // cannot flood the screen with dialogs.
        var t = new Thread(() => MessageBoxW(IntPtr.Zero, text, "Blocked by OpenStreamMS", MB_OK | MB_ICONWARNING | MB_TOPMOST | MB_SYSTEMMODAL));
        t.IsBackground = true;
        t.Start();
        Thread.Sleep(3500);
    }
}
