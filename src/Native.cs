// Native calls. Structures that are only ever filled by Windows are read from raw buffers at
// fixed offsets instead of being declared as structs, which keeps the marshaller out of the
// sampling path.
using System;
using System.Drawing;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;

namespace PoolWatch
{
    internal static unsafe partial class Native
    {
        public const int StatusInfoLengthMismatch = unchecked((int)0xC0000004);
        public const int StatusPrivilegeNotHeld = unchecked((int)0xC0000061);

        public const int SystemPerformanceInformation = 2;
        public const int SystemProcessInformation = 5;
        public const int SystemPoolTagInformation = 22;
        public const int SystemMemoryListInformation = 80;

        [DllImport("ntdll.dll")]
        public static extern int NtQuerySystemInformation(int infoClass, IntPtr buffer, int length, out int returnLength);

        [DllImport("ntdll.dll")]
        public static extern int NtSetSystemInformation(int infoClass, ref int info, int length);

        // PERFORMANCE_INFORMATION on x64: DWORD cb, then SIZE_T fields from offset 8.
        public const int PerfInfoSize = 104;
        public const int PiCommitTotal = 8, PiCommitLimit = 16, PiPhysicalTotal = 32, PiPhysicalAvailable = 40,
                         PiKernelPaged = 64, PiKernelNonpaged = 72, PiPageSize = 80;

        [DllImport("psapi.dll", SetLastError = true)]
        public static extern bool GetPerformanceInfo(IntPtr info, int size);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool GetSystemTimes(out long idle, out long kernel, out long user);

        public const uint SpiGetForegroundLockTimeout = 0x2000;
        public const uint SpiSetForegroundLockTimeout = 0x2001;

        [DllImport("user32.dll", SetLastError = true, EntryPoint = "SystemParametersInfoW")]
        public static extern bool SpiGetUInt(uint action, uint param, ref uint value, uint winIni);

        [DllImport("user32.dll", SetLastError = true, EntryPoint = "SystemParametersInfoW")]
        public static extern bool SpiSetPtr(uint action, uint param, IntPtr value, uint winIni);

        [DllImport("user32.dll")]
        public static extern uint GetDpiForWindow(IntPtr hwnd);

        [DllImport("dwmapi.dll")]
        public static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

        [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
        public static extern int SetWindowTheme(IntPtr hwnd, string subAppName, string subIdList);

        public const uint SwpNoZOrder = 0x0004, SwpNoActivate = 0x0010;

        [DllImport("user32.dll")]
        public static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter, int x, int y, int cx, int cy, uint flags);

        [DllImport("user32.dll")]
        public static extern bool AllowSetForegroundWindow(int processId);

        [DllImport("user32.dll")]
        public static extern bool SetForegroundWindow(IntPtr hwnd);

        // Token and privilege calls for the elevated trim helper.
        public const uint TokenQuery = 0x0008, TokenAdjustPrivileges = 0x0020;
        public const int TokenElevationClass = 20;
        public const int SePrivilegeEnabled = 0x00000002;

        [StructLayout(LayoutKind.Sequential, Pack = 4)]
        public struct TokenPrivileges
        {
            public int Count;
            public long Luid;
            public int Attributes;
        }

        [DllImport("kernel32.dll")]
        public static extern IntPtr GetCurrentProcess();

        [DllImport("advapi32.dll", SetLastError = true)]
        public static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        public static extern bool LookupPrivilegeValueW(string systemName, string name, out long luid);

        [DllImport("advapi32.dll", SetLastError = true)]
        public static extern bool AdjustTokenPrivileges(IntPtr token, bool disableAll, ref TokenPrivileges newState,
            int length, IntPtr previous, IntPtr returnLength);

        [DllImport("advapi32.dll", SetLastError = true)]
        public static extern bool GetTokenInformation(IntPtr token, int infoClass, out int info, int length, out int returnLength);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool CloseHandle(IntPtr handle);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        public static extern uint GetFinalPathNameByHandleW(Microsoft.Win32.SafeHandles.SafeFileHandle file, StringBuilder path, uint length, uint flags);

        [DllImport("kernel32.dll", EntryPoint = "SetLastError")]
        public static extern void SetLastErrorCode(uint code);

        // Debugged child for the focus-timeout fallback. STARTUPINFOW is 104 bytes on x64 and
        // PROCESS_INFORMATION 24; both are passed as zeroed buffers.
        public const int StartupInfoSize = 104, ProcessInfoSize = 24, DebugEventSize = 256;
        public const uint DebugOnlyThisProcess = 0x00000002;
        public const uint DbgContinue = 0x00010002, DbgExceptionNotHandled = 0x80010001;

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        public static extern bool CreateProcessW(string application, StringBuilder commandLine, IntPtr processAttributes,
            IntPtr threadAttributes, bool inheritHandles, uint flags, IntPtr environment, string currentDirectory,
            IntPtr startupInfo, IntPtr processInformation);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool WaitForDebugEvent(IntPtr debugEvent, uint milliseconds);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool ContinueDebugEvent(int processId, int threadId, uint status);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool DebugActiveProcessStop(int processId);

        [DllImport("kernel32.dll")]
        public static extern bool DebugSetProcessKillOnExit(bool killOnExit);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool GetExitCodeProcess(IntPtr process, out int exitCode);

        // 0 when the object is signalled (the process has exited) within the time.
        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

        [DllImport("kernel32.dll")]
        public static extern bool IsDebuggerPresent();

        // GDI for the plot cache: a DIB section that GDI+ draws into, scrolled with a row move and
        // copied to the window with BitBlt.
        public const uint SrcCopy = 0x00CC0020;

        [DllImport("gdi32.dll", SetLastError = true)]
        public static extern IntPtr CreateCompatibleDC(IntPtr hdc);

        [DllImport("gdi32.dll", SetLastError = true)]
        public static extern IntPtr CreateDIBSection(IntPtr hdc, IntPtr bitmapInfo, uint usage, out IntPtr bits, IntPtr section, uint offset);

        [DllImport("gdi32.dll")]
        public static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);

        [DllImport("gdi32.dll")]
        public static extern bool DeleteObject(IntPtr obj);

        [DllImport("gdi32.dll")]
        public static extern bool DeleteDC(IntPtr hdc);

        [DllImport("gdi32.dll")]
        public static extern bool BitBlt(IntPtr dest, int x, int y, int w, int h, IntPtr src, int sx, int sy, uint rop);

        [DllImport("gdi32.dll")]
        public static extern bool GdiFlush();

        // Text through one device context per paint (see TextBatch).
        [StructLayout(LayoutKind.Sequential)]
        public struct Rect
        {
            public int Left, Top, Right, Bottom;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct DrawTextParams
        {
            public int Size, TabLength, LeftMargin, RightMargin, LengthDrawn;
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern int DrawTextExW(IntPtr hdc, string text, int length, ref Rect rect, int format, ref DrawTextParams p);

        [DllImport("gdi32.dll")]
        public static extern int SetTextColor(IntPtr hdc, int color);

        [DllImport("gdi32.dll")]
        public static extern int SetBkMode(IntPtr hdc, int mode);

        // GDI+ flat API. System.Drawing only offers DrawLines/FillPolygon over a whole array, which
        // would force a new array per frame; these take a count, so one preallocated array serves.
        [DllImport("gdiplus.dll")]
        public static extern int GdipDrawLines(IntPtr graphics, IntPtr pen, PointF* points, int count);

        [DllImport("gdiplus.dll")]
        public static extern int GdipFillPolygon(IntPtr graphics, IntPtr brush, PointF* points, int count, int fillMode);
    }

    // Reaches the native GDI+ handles behind System.Drawing objects (internal properties present in
    // every .NET Framework 4.x build). If they are ever missing, drawing falls back to copying the
    // points into an exact-size array, which allocates but stays correct.
    internal static class GdiPlus
    {
        static readonly Func<Graphics, IntPtr> graphicsHandle = Getter<Graphics>("NativeGraphics");
        static readonly Func<Pen, IntPtr> penHandle = Getter<Pen>("NativePen");
        static readonly Func<Brush, IntPtr> brushHandle = Getter<Brush>("NativeBrush");

        public static bool FastPathAvailable
        {
            get { return graphicsHandle != null && penHandle != null && brushHandle != null; }
        }

        static Func<T, IntPtr> Getter<T>(string name)
        {
            try
            {
                PropertyInfo p = typeof(T).GetProperty(name, BindingFlags.Instance | BindingFlags.NonPublic);
                if (p == null || p.PropertyType != typeof(IntPtr)) return null;
                MethodInfo m = p.GetGetMethod(true);
                if (m == null) return null;
                return (Func<T, IntPtr>)Delegate.CreateDelegate(typeof(Func<T, IntPtr>), m, false);
            }
            catch (Exception)
            {
                return null;
            }
        }

        public static unsafe void DrawLines(Graphics g, Pen pen, PointF[] pts, int count)
        {
            if (count < 2) return;
            if (FastPathAvailable)
            {
                fixed (PointF* p = pts) Native.GdipDrawLines(graphicsHandle(g), penHandle(pen), p, count);
                return;
            }
            PointF[] exact = new PointF[count];
            Array.Copy(pts, exact, count);
            g.DrawLines(pen, exact);
        }

        public static unsafe void FillPolygon(Graphics g, Brush brush, PointF[] pts, int count)
        {
            if (count < 3) return;
            if (FastPathAvailable)
            {
                fixed (PointF* p = pts) Native.GdipFillPolygon(graphicsHandle(g), brushHandle(brush), p, count, 0);
                return;
            }
            PointF[] exact = new PointF[count];
            Array.Copy(pts, exact, count);
            g.FillPolygon(brush, exact);
        }
    }
}
