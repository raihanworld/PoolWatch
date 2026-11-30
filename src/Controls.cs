// The tracker's controls (spec 5.6), each its own child window whose window text is its caption,
// plus the animator (5.12). Controls paint themselves on the colour of the place they sit on;
// keyboard focus rings outside a control are painted by its parent (FocusRing).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace PoolWatch
{
    internal sealed class Skin
    {
        public Ui Ui;
        public bool KeyboardCues;
        public readonly Animator Anim = new Animator();
    }

    internal enum Kind { Tab, Segment, Switch, Button, Link, Field }

    // --background (spec 9): until the person activates the window, or a second launch shows it,
    // nothing in this process may move the keyboard focus. SetFocus on a child activates its
    // window, and with Windows' focus timeout at 0 (the token-leak workaround) that brings the
    // window to the front. While the gate is closed no control is selectable, so Windows Forms'
    // own selection logic finds nothing to focus, and no code of ours calls Focus.
    internal interface IGated
    {
        void Gate(bool open);
    }

    internal static class FocusGate
    {
        static bool open = true;

        public static bool Open { get { return open; } }

        // Closes or opens the gate and updates every control under root.
        public static void Set(bool value, Control root)
        {
            open = value;
            if (root != null) Apply(root);
        }

        static void Apply(Control parent)
        {
            foreach (Control c in parent.Controls)
            {
                IGated g = c as IGated;
                if (g != null) g.Gate(open);
                Apply(c);
            }
        }

        // Our own focus calls: only with the gate open and while this window is the active one.
        public static bool MayFocus(Control c)
        {
            if (!open) return false;
            Form f = c.FindForm();
            return f != null && Form.ActiveForm == f;
        }
    }

    // One timer, alive only while something moves (spec 5.11, 5.12).
    internal sealed class Animator
    {
        sealed class Item
        {
            public object Key;
            public double Start, Duration;
            public bool Repeat;
            public Action<double> Step;
        }

        readonly List<Item> items = new List<Item>();
        readonly Stopwatch clock = Stopwatch.StartNew();
        Timer timer;
        public bool Enabled = true;        // Windows' "Animation effects", and false for --shot
        public Func<bool> Paused;          // true while minimised

        public bool Running { get { return timer != null; } }

        double Now { get { return clock.Elapsed.TotalMilliseconds; } }

        // Runs step(p) with p eased from 0 to 1 over ms; with animations off, step(1) at once.
        public void Run(object key, double ms, Action<double> step)
        {
            Stop(key);
            if (!Enabled || (Paused != null && Paused()))
            {
                step(1);
                return;
            }
            Item it = new Item();
            it.Key = key;
            it.Start = Now;
            it.Duration = ms;
            it.Step = step;
            items.Add(it);
            step(0);
            Ensure();
        }

        // A turning ring: step(p) with p running 0..1 every ms, until Stop(key). With animations
        // off the ring stands still.
        public void Loop(object key, double ms, Action<double> step)
        {
            Stop(key);
            if (!Enabled)
            {
                step(0);
                return;
            }
            Item it = new Item();
            it.Key = key;
            it.Start = Now;
            it.Duration = ms;
            it.Repeat = true;
            it.Step = step;
            items.Add(it);
            Ensure();
        }

        public void Stop(object key)
        {
            for (int i = items.Count - 1; i >= 0; i--)
            {
                if (Equals(items[i].Key, key)) items.RemoveAt(i);
            }
            if (items.Count == 0) Release();
        }

        public bool IsRunning(object key)
        {
            foreach (Item it in items) if (Equals(it.Key, key)) return true;
            return false;
        }

        void Ensure()
        {
            if (timer != null) return;
            timer = new Timer();
            timer.Interval = 15;
            timer.Tick += OnTick;
            timer.Start();
        }

        void Release()
        {
            if (timer == null) return;
            timer.Stop();
            timer.Dispose();
            timer = null;
        }

        void OnTick(object sender, EventArgs e)
        {
            bool paused = Paused != null && Paused();
            double now = Now;
            Item[] copy = items.ToArray();
            foreach (Item it in copy)
            {
                double p = (now - it.Start) / it.Duration;
                if (it.Repeat)
                {
                    if (paused) continue;
                    it.Step(p - Math.Floor(p));
                    continue;
                }
                if (p >= 1 || paused)
                {
                    items.Remove(it);
                    it.Step(1);
                }
                else it.Step(EaseOut(p));
            }
            if (items.Count == 0 || (paused && AllRepeat())) Release();
        }

        bool AllRepeat()
        {
            foreach (Item it in items) if (!it.Repeat) return false;
            return true;
        }

        // Restarts the timer for turning rings after the window comes back from minimised.
        public void Resume()
        {
            if (items.Count > 0) Ensure();
        }

        public static double EaseOut(double p)
        {
            double q = 1 - p;
            return 1 - q * q * q;
        }
    }

    // Base of every control: caption = window text, BM_GETCHECK, accessibility, hover/press state,
    // and clicks from mouse-down + mouse-up (posted messages included).
    internal abstract class PwControl : Control, IGated
    {
        public const int BmGetCheck = 0x00F0;
        const int WmLButtonDown = 0x0201, WmLButtonUp = 0x0202, WmLButtonDblClk = 0x0203;

        protected readonly Skin skin;
        readonly Kind kind;
        public Kind Kind { get { return kind; } }
        protected bool hot, pressed;
        Color back;

        public event EventHandler Activated;

        protected PwControl(Skin skin, Kind kind, string caption)
        {
            this.skin = skin;
            this.kind = kind;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.Selectable | ControlStyles.ResizeRedraw, true);
            SetStyle(ControlStyles.StandardClick | ControlStyles.StandardDoubleClick, false);
            Text = caption;
            TabStop = true;
            Gate(FocusGate.Open);
        }

        bool selectable = true;

        // Whether this control takes the focus at all (a field's container does not).
        protected void SetSelectable(bool value)
        {
            selectable = value;
            Gate(FocusGate.Open);
        }

        public void Gate(bool open)
        {
            SetStyle(ControlStyles.Selectable, selectable && open);
        }

        protected Ui U { get { return skin.Ui; } }

        protected override void OnInvalidated(InvalidateEventArgs e)
        {
            base.OnInvalidated(e);
            Stats.Invalidated(this, e.InvalidRect);
        }

        // The colour of the place this control sits on.
        public Color Back
        {
            get { return back; }
            set { if (back != value) { back = value; Invalidate(); } }
        }

        public virtual bool Checked { get { return false; } }

        public virtual string StateText { get { return Checked ? "1" : "0"; } }

        public bool CuesShown { get { return Focused && skin.KeyboardCues; } }

        protected override void WndProc(ref Message m)
        {
            switch (m.Msg)
            {
                case BmGetCheck:
                    m.Result = (IntPtr)(Checked ? 1 : 0);
                    return;
                case WmLButtonDown:
                case WmLButtonDblClk:
                    if (Enabled)
                    {
                        skin.KeyboardCues = false;
                        pressed = true;
                        Capture = true;
                        // Only take the focus when this window is already the active one, so a click
                        // posted to a window in the background never activates it.
                        if (FocusGate.MayFocus(this) && CanFocus && GetStyle(ControlStyles.Selectable)) Focus();
                        OnPressedChanged();
                        Invalidate();
                    }
                    return;
                case WmLButtonUp:
                    if (pressed)
                    {
                        pressed = false;
                        Capture = false;
                        OnPressedChanged();
                        Invalidate();
                        int x = (short)((long)m.LParam & 0xFFFF), y = (short)(((long)m.LParam >> 16) & 0xFFFF);
                        if (Enabled && ClientRectangle.Contains(x, y)) Activate();
                    }
                    return;
            }
            base.WndProc(ref m);
        }

        protected virtual void OnPressedChanged() { }

        public void NotifyState()
        {
            AccessibilityNotifyClients(AccessibleEvents.StateChange, -1);
        }

        public void Activate()
        {
            if (!Enabled) return;
            OnActivate();
            EventHandler h = Activated;
            if (h != null) h(this, EventArgs.Empty);
        }

        protected virtual void OnActivate() { }

        protected override void OnMouseEnter(EventArgs e)
        {
            base.OnMouseEnter(e);
            hot = true;
            Invalidate();
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            hot = false;
            Invalidate();
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if ((e.KeyCode == Keys.Space || e.KeyCode == Keys.Enter) && Kind != Kind.Field && Kind != Kind.Segment && Kind != Kind.Tab)
            {
                skin.KeyboardCues = true;
                Activate();
                e.Handled = true;
                return;
            }
            base.OnKeyDown(e);
        }

        protected override void OnGotFocus(EventArgs e)
        {
            base.OnGotFocus(e);
            FocusChanged();
        }

        protected override void OnLostFocus(EventArgs e)
        {
            base.OnLostFocus(e);
            FocusChanged();
        }

        protected virtual void FocusChanged()
        {
            Invalidate();
            if (Parent != null) Parent.Invalidate(FocusRing.Around(this, U));
        }

        protected override void OnEnabledChanged(EventArgs e)
        {
            base.OnEnabledChanged(e);
            Invalidate();
        }

        protected override void OnTextChanged(EventArgs e)
        {
            base.OnTextChanged(e);
            AccessibleName = Text;
            Invalidate();
        }

        protected override AccessibleObject CreateAccessibilityInstance()
        {
            return new PwAccessible(this);
        }

        sealed class PwAccessible : ControlAccessibleObject
        {
            readonly PwControl c;

            public PwAccessible(PwControl owner) : base(owner) { c = owner; }

            public override AccessibleRole Role
            {
                get
                {
                    switch (c.Kind)
                    {
                        case Kind.Tab: return AccessibleRole.PageTab;
                        case Kind.Segment: return AccessibleRole.RadioButton;
                        case Kind.Switch: return AccessibleRole.CheckButton;
                        case Kind.Link: return AccessibleRole.Link;
                        case Kind.Field: return AccessibleRole.Text;
                        default: return AccessibleRole.PushButton;
                    }
                }
            }

            public override string Name { get { return c.Text; } set { } }

            public override AccessibleStates State
            {
                get
                {
                    AccessibleStates s = AccessibleStates.Focusable;
                    if (!c.Enabled) s |= AccessibleStates.Unavailable;
                    if (c.Focused) s |= AccessibleStates.Focused;
                    if (!c.Visible) s |= AccessibleStates.Invisible;
                    if (c.Checked)
                    {
                        if (c.Kind == Kind.Tab || c.Kind == Kind.Segment) s |= AccessibleStates.Selected | AccessibleStates.Checked;
                        else s |= AccessibleStates.Checked;
                    }
                    return s;
                }
            }

            public override string DefaultAction
            {
                get { return c.Kind == Kind.Switch ? "Toggle" : (c.Kind == Kind.Field ? null : "Press"); }
            }

            public override void DoDefaultAction()
            {
                c.Activate();
            }
        }

        // Paint helpers.
        protected void Clear(Graphics g)
        {
            g.Clear(back);
        }
    }

    // Keyboard focus: a 2 px accent outline 2 px outside the control (spec 5.6), painted by the
    // control's parent, and only while keyboard cues are on.
    internal static class FocusRing
    {
        public static Rectangle Around(Control c, Ui ui)
        {
            if (ui == null) return c.Bounds;
            Rectangle r = c.Bounds;
            int o = ui.Px(4) + 1;
            r.Inflate(o, o);
            return r;
        }

        public static void Draw(Graphics g, Ui ui, Rectangle controlBounds, float radius)
        {
            float gap = ui.Px(2), w = Math.Max(2, ui.Px(2));
            RectangleF r = new RectangleF(controlBounds.X - gap - w, controlBounds.Y - gap - w,
                                          controlBounds.Width + 2 * (gap + w), controlBounds.Height + 2 * (gap + w));
            ui.StrokeRound(g, ui.P.Accent, r, radius + gap + w, w);
        }

        // Rings for every focused control among parent's children (called at the end of a paint).
        public static void PaintChildren(Graphics g, Ui ui, Control parent, Skin skin)
        {
            if (!skin.KeyboardCues) return;
            foreach (Control c in parent.Controls)
            {
                if (!c.Visible) continue;
                PwControl pc = c as PwControl;
                if (pc != null && pc.Focused && pc.Kind != Kind.Tab) Draw(g, ui, c.Bounds, RadiusOf(pc, ui));
                SegmentGroup sg = c as SegmentGroup;
                if (sg != null && sg.ContainsFocus) Draw(g, ui, c.Bounds, ui.Px(7));
                Field f = c as Field;
                if (f != null && f.ContainsFocus) Draw(g, ui, c.Bounds, ui.Px(5));
            }
        }

        static float RadiusOf(PwControl c, Ui ui)
        {
            switch (c.Kind)
            {
                case Kind.Switch: return ui.Px(10);
                case Kind.Link: return ui.Px(2);
                default: return ui.Px(5);
            }
        }
    }

    // --- segmented control --------------------------------------------------------------------

    internal sealed class SegmentGroup : Control
    {
        readonly Skin skin;
        public readonly SegmentButton[] Items;
        int selected;
        float thumbX, thumbW;          // group coordinates, animated
        Color back;

        public event EventHandler SelectedChanged;

        public SegmentGroup(Skin skin, string name, params string[] captions)
        {
            this.skin = skin;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.ResizeRedraw, true);
            SetStyle(ControlStyles.Selectable, false);
            Text = name;
            AccessibleName = name;
            AccessibleRole = AccessibleRole.Grouping;
            TabStop = false;
            Items = new SegmentButton[captions.Length];
            for (int i = 0; i < captions.Length; i++)
            {
                Items[i] = new SegmentButton(skin, this, i, captions[i]);
                Controls.Add(Items[i]);
            }
            UpdateTabStops();
        }

        public Color Back
        {
            get { return back; }
            set
            {
                back = value;
                foreach (SegmentButton b in Items) b.Back = value;
                Invalidate();
            }
        }

        public int Selected
        {
            get { return selected; }
            set { Select(value, false, false); }
        }

        public float ThumbX { get { return thumbX; } }

        protected override void OnInvalidated(InvalidateEventArgs e)
        {
            base.OnInvalidated(e);
            Stats.Invalidated(this, e.InvalidRect);
        }
        public float ThumbW { get { return thumbW; } }

        // Size at the current scale: 1 px border, 2 px padding, segments of text + 2 x 10 px.
        public Size Preferred(Ui ui)
        {
            int w = 2 * (ui.Px(1) + ui.Px(2));
            foreach (SegmentButton b in Items) w += ui.Body.Width(b.Text) + 2 * ui.Px(10);
            return new Size(w, HeightFor(ui));
        }

        public static int HeightFor(Ui ui)
        {
            return ui.Px(28);
        }

        public void Arrange(Ui ui)
        {
            int inset = ui.Px(1) + ui.Px(2);
            int x = inset;
            int h = Height - 2 * inset;
            foreach (SegmentButton b in Items)
            {
                int w = ui.Body.Width(b.Text) + 2 * ui.Px(10);
                b.Bounds = new Rectangle(x, inset, w, h);
                x += w;
            }
            Rectangle r = Items[selected].Bounds;
            thumbX = r.X;
            thumbW = r.Width;
            Invalidate(true);
        }

        public void Select(int i, bool animate, bool raise)
        {
            if (i < 0 || i >= Items.Length) return;
            if (i == selected && !raise) return;
            bool changed = i != selected;
            int old = selected;
            selected = i;
            UpdateTabStops();
            Rectangle to = Items[i].Bounds;
            if (animate && changed && to.Width > 0)
            {
                float fx = thumbX, fw = thumbW;
                skin.Anim.Run(this, 200, delegate(double p)
                {
                    thumbX = (float)(fx + (to.X - fx) * p);
                    thumbW = (float)(fw + (to.Width - fw) * p);
                    foreach (SegmentButton b in Items) b.Invalidate();
                });
            }
            else
            {
                skin.Anim.Stop(this);
                thumbX = to.X;
                thumbW = to.Width;
                foreach (SegmentButton b in Items) b.Invalidate();
            }
            Items[old].NotifyState();
            Items[i].NotifyState();
            if (changed && raise)
            {
                EventHandler h = SelectedChanged;
                if (h != null) h(this, EventArgs.Empty);
            }
        }

        void UpdateTabStops()
        {
            for (int k = 0; k < Items.Length; k++) Items[k].TabStop = k == selected;
        }

        internal void MoveChoice(int from, int delta)
        {
            int to = from + delta;
            if (to < 0 || to >= Items.Length) return;
            skin.KeyboardCues = true;
            Select(to, true, true);
            if (FocusGate.MayFocus(this) && Items[to].CanFocus) Items[to].Focus();
        }

        internal void FocusChanged()
        {
            if (Parent != null && skin.Ui != null) Parent.Invalidate(FocusRing.Around(this, skin.Ui));
        }

        protected override void OnEnabledChanged(EventArgs e)
        {
            base.OnEnabledChanged(e);
            Invalidate(true);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Ui ui = skin.Ui;
            if (ui == null) return;
            Graphics g = e.Graphics;
            g.Clear(back);
            ui.StrokeRound(g, Enabled ? ui.P.RuleStrong : ui.P.Rule, new RectangleF(0, 0, Width, Height), ui.Px(7), ui.Hair);
        }
    }

    internal sealed class SegmentButton : PwControl
    {
        readonly SegmentGroup group;
        public readonly int Index;
        readonly Painter painter = new Painter();

        public SegmentButton(Skin skin, SegmentGroup group, int index, string caption) : base(skin, Kind.Segment, caption)
        {
            this.group = group;
            Index = index;
        }

        public override bool Checked { get { return group.Selected == Index; } }

        protected override void OnActivate()
        {
            group.Select(Index, true, true);
        }

        protected override bool IsInputKey(Keys keyData)
        {
            if (keyData == Keys.Left || keyData == Keys.Right) return true;
            return base.IsInputKey(keyData);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Left || e.KeyCode == Keys.Right)
            {
                group.MoveChoice(Index, e.KeyCode == Keys.Left ? -1 : 1);
                e.Handled = true;
                return;
            }
            if (e.KeyCode == Keys.Space || e.KeyCode == Keys.Enter)
            {
                skin.KeyboardCues = true;
                Activate();
                e.Handled = true;
                return;
            }
            base.OnKeyDown(e);
        }

        protected override void FocusChanged()
        {
            Invalidate();
            group.FocusChanged();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Ui ui = U;
            if (ui == null) return;
            Graphics g = e.Graphics;
            Clear(g);
            bool enabled = group.Enabled && Enabled;
            // The thumb may straddle two segments while it slides: each draws its own part.
            RectangleF thumb = new RectangleF(group.ThumbX - Left, 0, group.ThumbW, Height);
            Color thumbColor = enabled ? ui.P.Ink : ui.P.RuleStrong;
            if (thumb.Right > 0 && thumb.Left < Width)
            {
                using (SolidBrush b = new SolidBrush(thumbColor)) Ui.FillRound(g, b, thumb, ui.Px(5));
            }
            Face f = ui.Body;
            int tw = f.Width(Text);
            int x = (Width - tw) / 2;
            int baseline = f.BaselineIn(0, Height);
            Color outside = !enabled ? ui.P.Ink3 : (hot || pressed ? ui.P.Ink : ui.P.Ink2);
            Color inside = ui.P.Surface;
            Rectangle tr = Rectangle.FromLTRB((int)Math.Floor(thumb.Left), 0, (int)Math.Ceiling(thumb.Right), Height);
            painter.Begin(g);
            try
            {
                int s = painter.SaveClip();
                Native.ExcludeClipRect(painter.Dc, tr.Left, tr.Top, tr.Right, tr.Bottom);
                painter.Run(Text, 0, Text.Length, f, x, baseline, outside);
                painter.RestoreClip(s);
                if (tr.Right > 0 && tr.Left < Width)
                {
                    s = painter.SaveClip();
                    painter.Clip(tr);
                    painter.Run(Text, 0, Text.Length, f, x, baseline, inside);
                    painter.RestoreClip(s);
                }
            }
            finally
            {
                painter.End();
            }
        }
    }

    // --- top bar tab ----------------------------------------------------------------------------

    internal interface IUnderlineHost
    {
        RectangleF Underline { get; }   // in the host's coordinates
    }

    internal sealed class TabButton : PwControl
    {
        public readonly int Index;
        bool current;
        readonly Painter painter = new Painter();

        public TabButton(Skin skin, int index, string caption) : base(skin, Kind.Tab, caption)
        {
            Index = index;
        }

        public override bool Checked { get { return current; } }

        public bool Current
        {
            get { return current; }
            set
            {
                if (current == value) return;
                current = value;
                Invalidate();
                AccessibilityNotifyClients(AccessibleEvents.StateChange, -1);
            }
        }

        protected override bool IsInputKey(Keys keyData)
        {
            if (keyData == Keys.Left || keyData == Keys.Right) return true;
            return base.IsInputKey(keyData);
        }

        public event Action<int, int> Arrow;

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Left || e.KeyCode == Keys.Right)
            {
                skin.KeyboardCues = true;
                Action<int, int> a = Arrow;
                if (a != null) a(Index, e.KeyCode == Keys.Left ? -1 : 1);
                e.Handled = true;
                return;
            }
            if (e.KeyCode == Keys.Space || e.KeyCode == Keys.Enter)
            {
                skin.KeyboardCues = true;
                Activate();
                e.Handled = true;
                return;
            }
            base.OnKeyDown(e);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Ui ui = U;
            if (ui == null) return;
            Graphics g = e.Graphics;
            Clear(g);
            int inset = ui.Px(11);
            RectangleF wash = new RectangleF(0, inset, Width, Height - 2 * inset);
            if (hot) Ui.FillRound(g, ui.HoverWash, wash, ui.Px(6));
            IUnderlineHost host = Parent as IUnderlineHost;
            if (host != null)
            {
                RectangleF u = host.Underline;
                u.Offset(-Left, -Top);
                if (u.Right > 0 && u.Left < Width) Ui.FillRound(g, ui.Ink, u, ui.Px(1));
            }
            if (CuesShown) ui.StrokeRound(g, ui.P.Accent, wash, ui.Px(6), Math.Max(2, ui.Px(2)));
            Face f = current ? ui.Semi : ui.Body;
            int tw = f.Width(Text);
            painter.Begin(g);
            try
            {
                painter.Run(Text, 0, Text.Length, f, (Width - tw) / 2, f.BaselineIn(0, Height), current || hot ? ui.P.Ink : ui.P.Ink2);
            }
            finally
            {
                painter.End();
            }
        }
    }

    // --- switch -------------------------------------------------------------------------------

    internal sealed class Switch : PwControl
    {
        bool on;
        double pos;      // 0 off .. 1 on, animated

        public Switch(Skin skin, string caption) : base(skin, Kind.Switch, caption) { }

        public override bool Checked { get { return on; } }

        public event EventHandler Toggled;

        // Set by code (no event, no animation unless asked).
        public void SetOn(bool value, bool animate)
        {
            if (on == value) return;
            on = value;
            AccessibilityNotifyClients(AccessibleEvents.StateChange, -1);
            if (animate)
            {
                double from = pos, to = value ? 1 : 0;
                skin.Anim.Run(this, 160, delegate(double p) { pos = from + (to - from) * p; Invalidate(); });
            }
            else
            {
                skin.Anim.Stop(this);
                pos = value ? 1 : 0;
                Invalidate();
            }
        }

        public bool On { get { return on; } }

        protected override void OnActivate()
        {
            SetOn(!on, true);
            EventHandler h = Toggled;
            if (h != null) h(this, EventArgs.Empty);
        }

        public static Size Preferred(Ui ui) { return new Size(ui.Px(36), ui.Px(20)); }

        protected override void OnPaint(PaintEventArgs e)
        {
            Ui ui = U;
            if (ui == null) return;
            Graphics g = e.Graphics;
            Clear(g);
            double strength = Enabled ? 1 : 0.5;
            Color track = Palette.Mix(Palette.Mix(ui.P.Accent, ui.P.RuleStrong, pos), Back, strength);
            RectangleF r = new RectangleF(0, 0, Width, Height);
            using (SolidBrush b = new SolidBrush(track)) Ui.FillRound(g, b, r, Height / 2f);
            float d = ui.Px(16), inset = (Height - d) / 2f;
            float x = (float)(inset + (Width - d - 2 * inset) * pos);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (SolidBrush shadow = new SolidBrush(Color.FromArgb((int)(64 * strength), 16, 35, 63)))
                g.FillEllipse(shadow, x, inset + ui.Px(1), d, d);
            using (SolidBrush thumb = new SolidBrush(Palette.Mix(ui.P.Surface, Back, strength)))
                g.FillEllipse(thumb, x, inset, d, d);
            g.SmoothingMode = SmoothingMode.None;
        }
    }

    // --- push button --------------------------------------------------------------------------

    internal sealed class PushButton : PwControl
    {
        public readonly bool Primary;
        bool busy;
        double spin;
        readonly Painter painter = new Painter();

        public PushButton(Skin skin, string caption, bool primary) : base(skin, Kind.Button, caption)
        {
            Primary = primary;
        }

        public bool Busy
        {
            get { return busy; }
            set
            {
                if (busy == value) return;
                busy = value;
                Enabled = !value;
                if (value) skin.Anim.Loop(this, 700, delegate(double p) { spin = p; Invalidate(RingRect); });
                else skin.Anim.Stop(this);
                Invalidate();
            }
        }

        public Size Preferred(Ui ui)
        {
            int w = ui.Body.Width(Text) + 2 * ui.Px(12) + 2 * ui.Hair;
            if (busy) w += ui.Px(18);
            return new Size(w, ui.Body.LineHeight + 2 * ui.Px(5) + 2 * ui.Hair);
        }

        // Room for the busy ring is always kept, so the button does not change size when it turns.
        public Size PreferredWithRing(Ui ui)
        {
            Size s = Preferred(ui);
            if (!busy) s.Width += ui.Px(18);
            return s;
        }

        Rectangle RingRect
        {
            get
            {
                Ui ui = U;
                if (ui == null) return ClientRectangle;
                int d = ui.Px(10);
                return new Rectangle(Width - ui.Px(12) - d - 2, (Height - d) / 2 - 2, d + 4, d + 4);
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Ui ui = U;
            if (ui == null) return;
            Graphics g = e.Graphics;
            Clear(g);
            RectangleF r = new RectangleF(0, 0, Width, Height);
            if (pressed) r.Inflate(-ui.Px(1), -ui.Px(1));
            Color text;
            if (Primary)
            {
                using (SolidBrush b = new SolidBrush(Enabled || busy ? ui.P.Ink : ui.P.RuleStrong)) Ui.FillRound(g, b, r, ui.Px(5));
                text = ui.P.Surface;
                if (busy) text = Palette.Mix(ui.P.Surface, ui.P.Ink, 0.8);
            }
            else
            {
                using (SolidBrush b = new SolidBrush(ui.P.Surface)) Ui.FillRound(g, b, r, ui.Px(5));
                Color border = !Enabled && !busy ? ui.P.Rule : (hot ? ui.P.Ink2 : ui.P.RuleStrong);
                ui.StrokeRound(g, border, r, ui.Px(5), ui.Hair);
                text = Enabled ? ui.P.Ink : ui.P.Ink3;
            }
            if (busy)
            {
                Rectangle rr = RingRect;
                float d = ui.Px(10);
                RectangleF ring = new RectangleF(rr.X + 2, rr.Y + 2, d, d);
                using (Pen pen = new Pen(text, Math.Max(1.5f, ui.Px(2))))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.DrawArc(pen, ring, (float)(spin * 360 - 60), 300);
                    g.SmoothingMode = SmoothingMode.None;
                }
            }
            Face f = ui.Body;
            int tw = f.Width(Text);
            int x = busy ? ui.Px(12) + ui.Hair : (Width - tw) / 2;
            painter.Begin(g);
            try
            {
                painter.Run(Text, 0, Text.Length, f, x, f.BaselineIn(0, Height), text);
            }
            finally
            {
                painter.End();
            }
        }
    }

    // --- link ---------------------------------------------------------------------------------

    internal sealed class LinkButton : PwControl
    {
        readonly Painter painter = new Painter();
        public Face FaceOverride;

        public LinkButton(Skin skin, string caption) : base(skin, Kind.Link, caption)
        {
            Cursor = Cursors.Hand;
        }

        Face F { get { return FaceOverride ?? U.Body; } }

        public Size Preferred(Ui ui)
        {
            Face f = FaceOverride ?? ui.Body;
            return new Size(f.Width(Text) + 2, f.LineHeight);
        }

        // Baseline from the top of the control, so a parent can put a link on a text baseline.
        public int BaselineOffset(Ui ui)
        {
            Face f = FaceOverride ?? ui.Body;
            return f.Baseline(0);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Ui ui = U;
            if (ui == null) return;
            Graphics g = e.Graphics;
            Clear(g);
            Face f = F;
            int baseline = f.Baseline(0);
            Color c = Enabled ? ui.P.Accent : ui.P.Ink3;
            int th = hot ? Math.Max(2, ui.Px(2)) : ui.Hair;
            using (SolidBrush b = new SolidBrush(c)) g.FillRectangle(b, 0, baseline + ui.Px(2), Width - 2, th);
            painter.Begin(g);
            try
            {
                painter.Run(Text, 0, Text.Length, f, 0, baseline, c);
            }
            finally
            {
                painter.End();
            }
        }
    }

    // --- field --------------------------------------------------------------------------------

    // The edit control of a field. The standard edit control takes the focus itself on a mouse
    // click; a click that reaches a window which is not the active one (a click posted to a
    // window in the background) is dropped instead, so it cannot activate the window.
    internal sealed class FieldBox : TextBox, IGated
    {
        const int WmLButtonDown = 0x0201, WmLButtonDblClk = 0x0203, WmRButtonDown = 0x0204, WmMButtonDown = 0x0207;

        public FieldBox()
        {
            Gate(FocusGate.Open);
        }

        public void Gate(bool open)
        {
            SetStyle(ControlStyles.Selectable, open);
        }

        protected override void WndProc(ref Message m)
        {
            if ((m.Msg == WmLButtonDown || m.Msg == WmLButtonDblClk || m.Msg == WmRButtonDown || m.Msg == WmMButtonDown) &&
                !FocusGate.MayFocus(this)) return;
            base.WndProc(ref m);
        }
    }

    internal sealed class Field : PwControl
    {
        public readonly TextBox Box;
        bool invalid;
        string saved = "";
        bool boxHot;

        public event EventHandler Commit;

        public Field(Skin skin, string caption, bool rightAligned) : base(skin, Kind.Field, caption)
        {
            TabStop = false;
            SetSelectable(false);
            Box = new FieldBox();
            Box.BorderStyle = BorderStyle.None;
            Box.TextAlign = rightAligned ? HorizontalAlignment.Right : HorizontalAlignment.Left;
            Box.AccessibleName = caption;
            Box.MaxLength = 5;
            Box.KeyDown += OnBoxKey;
            Box.LostFocus += delegate { Box_Leave(); };
            Box.GotFocus += delegate { Invalidate(); if (Parent != null) Parent.Invalidate(FocusRing.Around(this, U)); };
            Box.MouseEnter += delegate { boxHot = true; Invalidate(); };
            Box.MouseLeave += delegate { boxHot = false; Invalidate(); };
            Controls.Add(Box);
        }

        public override string StateText { get { return Box.Text; } }

        public bool Invalid
        {
            get { return invalid; }
            set { if (invalid != value) { invalid = value; Invalidate(); } }
        }

        // The value last saved; Escape puts it back.
        public string Saved
        {
            get { return saved; }
            set
            {
                saved = value ?? "";
                if (!Box.Focused) Box.Text = saved;
                Invalid = false;
            }
        }

        public void ShowSaved()
        {
            Box.Text = saved;
            Invalid = false;
        }

        void OnBoxKey(object sender, KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Enter)
            {
                e.Handled = true;
                e.SuppressKeyPress = true;
                RaiseCommit();
            }
            else if (e.KeyCode == Keys.Escape)
            {
                e.Handled = true;
                e.SuppressKeyPress = true;
                ShowSaved();
            }
        }

        void Box_Leave()
        {
            Invalidate();
            if (Parent != null && U != null) Parent.Invalidate(FocusRing.Around(this, U));
            if (Box.Text != saved || invalid) RaiseCommit();
        }

        void RaiseCommit()
        {
            EventHandler h = Commit;
            if (h != null) h(this, EventArgs.Empty);
        }

        public static int HeightFor(Ui ui)
        {
            return ui.Body.LineHeight + 2 * ui.Px(5) + 2 * ui.Hair;
        }

        Font boxFont;

        public void Arrange(Ui ui)
        {
            // The edit control keeps its own copy of the font: the Ui's fonts are disposed when the
            // theme or the scale changes.
            Font f = ui.Body.Font;
            if (boxFont == null || boxFont.Size != f.Size || boxFont.Name != f.Name)
            {
                Font old = boxFont;
                boxFont = new Font(f.FontFamily, f.Size, f.Style, GraphicsUnit.Pixel);
                Box.Font = boxFont;
                if (old != null) old.Dispose();
            }
            Box.BackColor = ui.P.Surface;
            Box.ForeColor = ui.P.Ink;
            int padX = ui.Px(8) + ui.Hair;
            int bh = Box.PreferredHeight;
            Box.Bounds = new Rectangle(padX, (Height - bh) / 2, Math.Max(4, Width - 2 * padX), bh);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Ui ui = U;
            if (ui == null) return;
            Graphics g = e.Graphics;
            Clear(g);
            RectangleF r = new RectangleF(0, 0, Width, Height);
            using (SolidBrush b = new SolidBrush(ui.P.Surface)) Ui.FillRound(g, b, r, ui.Px(5));
            Color border = invalid ? ui.P.BadText : (hot || boxHot ? ui.P.Ink2 : ui.P.RuleStrong);
            if (!Enabled) border = ui.P.Rule;
            ui.StrokeRound(g, border, r, ui.Px(5), invalid ? Math.Max(1, ui.Px(1)) : ui.Hair);
        }

        protected override void OnActivate()
        {
            if (FocusGate.MayFocus(this)) Box.Focus();
        }
    }
}
