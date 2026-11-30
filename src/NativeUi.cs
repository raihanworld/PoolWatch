// Native calls used by the window only: text layout with exact advances (tabular figures), window
// placement for --background, the Describe message and Windows' animation setting.
using System;
using System.Runtime.InteropServices;

namespace PoolWatch
{
    internal static unsafe partial class Native
    {
        public const int TaLeft = 0, TaBaseline = 24;
        public const uint EtoClipped = 0x0004, EtoOpaque = 0x0002;

        [DllImport("gdi32.dll")]
        public static extern int SetBkColor(IntPtr hdc, int color);

        [StructLayout(LayoutKind.Sequential)]
        public struct TextMetric
        {
            public int Height, Ascent, Descent, InternalLeading, ExternalLeading, AveCharWidth, MaxCharWidth,
                       Weight, Overhang, DigitizedAspectX, DigitizedAspectY;
            public char FirstChar, LastChar, DefaultChar, BreakChar;
            public byte Italic, Underlined, StruckOut, PitchAndFamily, CharSet;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct SizeI
        {
            public int Cx, Cy;
        }

        [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
        public static extern bool GetTextMetricsW(IntPtr hdc, out TextMetric tm);

        [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
        public static extern bool GetCharWidth32W(IntPtr hdc, uint first, uint last, int* widths);

        [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
        public static extern bool GetTextExtentPoint32W(IntPtr hdc, string text, int length, out SizeI size);

        [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
        public static extern bool ExtTextOutW(IntPtr hdc, int x, int y, uint options, IntPtr rect, string text, int count, int* dx);

        [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
        public static extern bool ExtTextOutW(IntPtr hdc, int x, int y, uint options, ref Rect rect, string text, int count, int* dx);

        [DllImport("gdi32.dll")]
        public static extern uint SetTextAlign(IntPtr hdc, uint align);

        [DllImport("gdi32.dll")]
        public static extern IntPtr CreateRectRgn(int left, int top, int right, int bottom);

        [DllImport("user32.dll")]
        public static extern int GetUpdateRgn(IntPtr hwnd, IntPtr rgn, bool erase);

        [DllImport("gdi32.dll")]
        public static extern int SaveDC(IntPtr hdc);

        [DllImport("gdi32.dll")]
        public static extern bool RestoreDC(IntPtr hdc, int saved);

        [DllImport("gdi32.dll")]
        public static extern int IntersectClipRect(IntPtr hdc, int left, int top, int right, int bottom);

        [DllImport("gdi32.dll")]
        public static extern int ExcludeClipRect(IntPtr hdc, int left, int top, int right, int bottom);

        [DllImport("user32.dll")]
        public static extern IntPtr GetDC(IntPtr hwnd);

        [DllImport("user32.dll")]
        public static extern int ReleaseDC(IntPtr hwnd, IntPtr hdc);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern int RegisterWindowMessageW(string name);

        [DllImport("user32.dll")]
        public static extern bool ShowWindow(IntPtr hwnd, int command);

        public const int SwShowNoActivate = 4;
        public static readonly IntPtr HwndBottom = new IntPtr(1);
        public const uint SwpNoSize = 0x0001, SwpNoMove = 0x0002;

        [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW")]
        public static extern bool SpiGetBool(uint action, uint param, out int value, uint winIni);

        public const uint SpiGetClientAreaAnimation = 0x1042;

        // Windows' "Animation effects" switch (Settings > Accessibility > Visual effects).
        public static bool AnimationsWanted()
        {
            int v;
            try
            {
                if (SpiGetBool(SpiGetClientAreaAnimation, 0, out v, 0)) return v != 0;
            }
            catch (Exception)
            {
            }
            return true;
        }
    }
}
