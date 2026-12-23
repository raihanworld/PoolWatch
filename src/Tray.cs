// The notification-area icon (spec 5.18): the app icon with a dot while tokens leak, a short
// tooltip, a menu, and notifications. It never activates the window: creating, updating and
// notifying go through Shell_NotifyIcon only; the menu and "Open" are the person's own actions.
using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace PoolWatch
{
    internal sealed class Tray : IDisposable
    {
        public const int MaxTooltip = 63;      // Windows' limit for a notification-area tooltip
        public const double TooltipEvery = 5;  // seconds

        readonly NotifyIcon icon = new NotifyIcon();
        readonly ContextMenuStrip menu = new ContextMenuStrip();
        readonly ToolStripMenuItem moveItem;
        readonly Icon baseIcon;
        readonly IntPtr baseHandle;
        IntPtr dotHandle;
        Icon dotIcon;
        int level = -1;
        string text;
        double textTime = -1e9;

        public string Notice = "";
        public event Action OpenRequested, MoveRequested, ExitRequested, MenuOpening;
        public Func<bool> MovePending;

        public Tray()
        {
            baseHandle = SmallAppIcon();
            baseIcon = baseHandle != IntPtr.Zero ? Icon.FromHandle(baseHandle) : SystemIcons.Application;
            icon.Icon = baseIcon;
            icon.Text = Title;
            menu.Items.Add("Open", null, delegate { Raise(OpenRequested); });
            moveItem = new ToolStripMenuItem("Move out of RAM", null, delegate { Raise(MoveRequested); });
            menu.Items.Add(moveItem);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Exit", null, delegate { Raise(ExitRequested); });
            menu.Opening += delegate
            {
                moveItem.Enabled = MovePending == null || !MovePending();
                // The menu has just brought this process to the front: a moment it may make calls
                // that need the foreground right.
                Raise(MenuOpening);
            };
            icon.ContextMenuStrip = menu;
            icon.MouseClick += delegate(object sender, MouseEventArgs e) { if (e.Button == MouseButtons.Left) Raise(OpenRequested); };
            icon.MouseDoubleClick += delegate(object sender, MouseEventArgs e) { if (e.Button == MouseButtons.Left) Raise(OpenRequested); };
            // A click on a notification is the person's own action too ("Open PoolWatch and it will
            // switch it on").
            icon.BalloonTipClicked += delegate { Raise(OpenRequested); };
        }

        static void Raise(Action a)
        {
            if (a != null) a();
        }

        public static string Title { get { return AppMode.Test ? "PoolWatch test" : "PoolWatch"; } }

        public bool Shown { get { return icon.Visible; } }

        public string Text { get { return text ?? Title; } }

        public int Level { get { return level; } }

        public void Show()
        {
            icon.Visible = true;
        }

        // `PoolWatch: pool 17.2 GB, 2.66 GB of paged pool in RAM` (`PoolWatch test:` in test mode).
        public static string TooltipText(bool test, double kernel, double pagedResident)
        {
            return TooltipText(test, kernel, pagedResident, false);
        }

        public const string OffSuffix = ", workaround off";

        // With Keep it on set and the workaround off, the text ends with ", workaround off"; the pool
        // part gets shorter as needed to stay within 63 characters.
        public static string TooltipText(bool test, double kernel, double pagedResident, bool workaroundOff)
        {
            string title = test ? "PoolWatch test" : "PoolWatch";
            string suffix = workaroundOff ? OffSuffix : "";
            if (double.IsNaN(kernel)) return workaroundOff ? title + ": workaround off" : title;
            string head = title + ": pool " + Fmt.Bytes(kernel);
            string s = head + suffix;
            if (!double.IsNaN(pagedResident))
            {
                string ram = Fmt.Bytes(pagedResident);
                string[] tails = { ", " + ram + " of paged pool in RAM", ", " + ram + " paged in RAM", ", " + ram + " in RAM" };
                foreach (string t in tails)
                {
                    if ((head + t + suffix).Length <= MaxTooltip)
                    {
                        s = head + t + suffix;
                        break;
                    }
                }
            }
            return s.Length <= MaxTooltip ? s : s.Substring(0, MaxTooltip);
        }

        // The dot: the token leak mark's (1 warn, 2 bad), or the warn dot while Keep it on is set and
        // the workaround is off; a bad leak dot wins.
        public static int DotLevel(int leakLevel, bool workaroundHeldOff)
        {
            if (leakLevel == 2) return 2;
            if (workaroundHeldOff) return 1;
            return leakLevel == 1 ? 1 : 0;
        }

        // At most every 5 s, and only when the text changed.
        public void SetText(string s, double now)
        {
            if (s == text || now - textTime < TooltipEvery) return;
            text = s;
            textTime = now;
            icon.Text = s;
        }

        // The dot follows the token leak mark: 1 warn, 2 bad, anything else no dot. The icon is only
        // rebuilt when the dot changes, and the one it replaces is released.
        public void SetLevel(int newLevel, Ui ui)
        {
            int l = newLevel == 1 || newLevel == 2 ? newLevel : 0;
            if (l == level) return;
            level = l;
            IntPtr oldHandle = dotHandle;
            Icon oldIcon = dotIcon;
            if (l == 0)
            {
                icon.Icon = baseIcon;
                dotHandle = IntPtr.Zero;
                dotIcon = null;
            }
            else
            {
                using (Bitmap b = Compose(baseIcon, l, l == 2 ? ui.P.Bad : ui.P.Warn))
                {
                    dotHandle = b.GetHicon();
                    dotIcon = Icon.FromHandle(dotHandle);
                    icon.Icon = dotIcon;
                }
            }
            if (oldIcon != null) oldIcon.Dispose();
            if (oldHandle != IntPtr.Zero) DestroyIcon(oldHandle);
        }

        // The app icon with a filled dot in the lower right corner, ringed in white so it reads on
        // a dark or light taskbar.
        public static Bitmap Compose(Icon app, int lvl, Color dot)
        {
            int s = app.Width;
            Bitmap b = new Bitmap(s, s, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            using (Graphics g = Graphics.FromImage(b))
            {
                g.Clear(Color.Transparent);
                g.DrawIcon(app, new Rectangle(0, 0, s, s));
                if (lvl == 1 || lvl == 2)
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    float d = (float)Math.Round(s * 0.5);
                    float ring = Math.Max(1f, s / 16f);
                    RectangleF outer = new RectangleF(s - d, s - d, d, d);
                    g.FillEllipse(Brushes.White, outer);
                    RectangleF inner = RectangleF.Inflate(outer, -ring, -ring);
                    using (SolidBrush br = new SolidBrush(dot)) g.FillEllipse(br, inner);
                }
            }
            return b;
        }

        // A notification from the icon (never activates anything).
        public void Notify(string message)
        {
            Notice = message ?? "";
            // A test keeps the text (Describe) and shows nothing on the owner's screen (7.7).
            if (!icon.Visible || AppMode.OffScreen) return;
            try { icon.ShowBalloonTip(8000, Title, Notice, ToolTipIcon.None); }
            catch (Exception) { }
        }

        public void Dispose()
        {
            icon.Visible = false;
            icon.Dispose();
            menu.Dispose();
            if (dotIcon != null) dotIcon.Dispose();
            if (dotHandle != IntPtr.Zero) DestroyIcon(dotHandle);
            dotHandle = IntPtr.Zero;
            if (baseHandle != IntPtr.Zero)
            {
                baseIcon.Dispose();
                DestroyIcon(baseHandle);
            }
        }

        // The exe's own icon at the small-icon size (the notification area's size).
        static IntPtr SmallAppIcon()
        {
            try
            {
                IntPtr[] large = new IntPtr[1], small = new IntPtr[1];
                if (ExtractIconExW(Program.ExePath, 0, large, small, 1) == 0) return IntPtr.Zero;
                if (large[0] != IntPtr.Zero) DestroyIcon(large[0]);
                return small[0];
            }
            catch (Exception)
            {
                return IntPtr.Zero;
            }
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        static extern uint ExtractIconExW(string file, int index, IntPtr[] large, IntPtr[] small, uint count);

        [DllImport("user32.dll")]
        public static extern bool DestroyIcon(IntPtr icon);
    }
}
