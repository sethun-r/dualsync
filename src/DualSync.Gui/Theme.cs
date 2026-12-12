using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace DualSync.Gui
{
    public static class Theme
    {
        public static readonly Color Bg = Color.FromArgb(24, 26, 32);
        public static readonly Color Side = Color.FromArgb(17, 18, 23);
        public static readonly Color Card = Color.FromArgb(34, 37, 46);
        public static readonly Color Input = Color.FromArgb(46, 50, 62);
        public static readonly Color Border = Color.FromArgb(66, 71, 86);
        public static readonly Color Text = Color.FromArgb(232, 234, 240);
        public static readonly Color Muted = Color.FromArgb(152, 158, 172);
        public static readonly Color Accent = Color.FromArgb(79, 140, 255);
        public static readonly Color AccentHover = Color.FromArgb(104, 157, 255);
        public static readonly Color Danger = Color.FromArgb(214, 76, 76);
        public static readonly Color Good = Color.FromArgb(62, 207, 142);
        public static readonly Color Warn = Color.FromArgb(245, 165, 36);
        public static readonly Color Bad = Color.FromArgb(239, 83, 80);

        public static readonly Font Base = new Font("Segoe UI", 9.5f);
        public static readonly Font Small = new Font("Segoe UI", 8.5f);
        public static readonly Font Sub = new Font("Segoe UI Semibold", 10.5f);
        public static readonly Font Big = new Font("Segoe UI Semibold", 11.5f);
        public static readonly Font Title = new Font("Segoe UI Semibold", 18f);
        public static readonly Font Mono = new Font("Consolas", 9.5f);

        // WinForms scales control bounds. Only custom drawing and runtime measurements need pixels.
        public static int Pixels(Control control, int logical)
        {
            return (int)Math.Round(logical * control.DeviceDpi / 96.0);
        }

        public static Label Label(string text, Font font, Color color)
        {
            var l = new Label();
            l.Text = text;
            l.Font = font ?? Base;
            l.ForeColor = color;
            l.AutoSize = true;
            l.UseMnemonic = false;   // show '&' literally (e.g. "Network & internet")
            return l;
        }

        public static Button Button(string text, bool primary, int width, int height)
        {
            var b = new Button();
            b.Text = text;
            b.Font = Sub;
            b.MinimumSize = new Size(width, height);
            b.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            b.AutoSize = true;
            b.UseMnemonic = false;
            b.FlatStyle = FlatStyle.Flat;
            b.FlatAppearance.BorderSize = primary ? 0 : 1;
            b.FlatAppearance.BorderColor = Border;
            b.ForeColor = Text;
            b.BackColor = primary ? Accent : Input;
            b.FlatAppearance.MouseOverBackColor = primary ? AccentHover : Color.FromArgb(58, 63, 78);
            b.FlatAppearance.MouseDownBackColor = primary ? Color.FromArgb(60, 115, 220) : Color.FromArgb(40, 44, 56);
            b.Cursor = Cursors.Hand;
            b.UseVisualStyleBackColor = false;
            return b;
        }

        public static void StyleInput(Control c)
        {
            c.BackColor = Input;
            c.ForeColor = Text;
            c.Font = Base;
        }

        public static NumericUpDown Number(int min, int max, int value, int width)
        {
            var n = new NumericUpDown();
            n.Minimum = min;
            n.Maximum = max;
            n.Value = Math.Max(min, Math.Min(max, value));
            n.Width = width;
            n.BorderStyle = BorderStyle.FixedSingle;
            StyleInput(n);
            return n;
        }

        public static ComboBox Combo(int width)
        {
            var c = new ComboBox();
            c.DropDownStyle = ComboBoxStyle.DropDownList;
            c.FlatStyle = FlatStyle.Flat;
            c.Width = width;
            StyleInput(c);
            return c;
        }

        public static CheckBox Check(string text)
        {
            var c = new TickBox();
            c.Text = text;
            c.Font = Base;
            c.ForeColor = Text;
            c.Padding = new Padding(3);
            return c;
        }

        /// <summary>Constrain long text to the actual row, including after a scrollbar or DPI change.</summary>
        public static void Wrap(Control row, Control container, Control after = null)
        {
            void Apply(object sender, EventArgs e)
            {
                int left = after == null ? container.Padding.Left : after.Right + after.Margin.Right;
                int width = container.ClientSize.Width - left - container.Padding.Right - row.Margin.Horizontal;
                if (width > 0 && row.MaximumSize.Width != width)
                    row.MaximumSize = new Size(width, 0);
            }
            container.ClientSizeChanged += Apply;
            container.PaddingChanged += Apply;
            row.MarginChanged += Apply;
            container.DpiChangedAfterParent += Apply;
            if (after != null)
            {
                after.LocationChanged += Apply;
                after.SizeChanged += Apply;
                after.MarginChanged += Apply;
            }
            Apply(null, EventArgs.Empty);
        }
    }

    /// <summary>
    /// Check box drawn by hand so the tick is exactly the colour we want (black) whatever Windows theme or contrast setting is active:
    /// dark rounded box when empty, accent-coloured box with a black tick when checked.
    /// </summary>
    public class TickBox : CheckBox
    {
        public Color TickColor = Color.Black;
        const TextFormatFlags CaptionFlags = TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding |
                                             TextFormatFlags.WordBreak | TextFormatFlags.PreserveGraphicsClipping;
        int BoxSize { get { return Theme.Pixels(this, 18); } }
        int Gap { get { return Theme.Pixels(this, 10); } }
        bool _hot;

        public TickBox()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.ResizeRedraw | ControlStyles.Opaque, true);
            BackColor = Theme.Card;
            AutoSize = true;
            Cursor = Cursors.Hand;
        }

        Size MeasureCaption(int width)
        {
            return TextRenderer.MeasureText(Text ?? "", Font, new Size(Math.Max(1, width), int.MaxValue), CaptionFlags);
        }

        public override Size GetPreferredSize(Size proposedSize)
        {
            int reserved = Padding.Horizontal + BoxSize + Gap;
            int width = proposedSize.Width > 1 ? proposedSize.Width : int.MaxValue;
            if (MaximumSize.Width > 0) width = Math.Min(width, MaximumSize.Width);
            Size t = MeasureCaption(width - reserved);
            return new Size(Math.Min(width, reserved + t.Width), Math.Max(BoxSize, t.Height) + Padding.Vertical);
        }

        protected override void OnMouseEnter(EventArgs e) { _hot = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { _hot = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnEnabledChanged(EventArgs e) { Invalidate(); base.OnEnabledChanged(e); }
        protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
        protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            // A scroll can reuse pixels from another row. Always repaint the entire invalid region.
            g.Clear(BackColor);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            int size = BoxSize;
            int radius = Theme.Pixels(this, 4);
            float scale = size / 18f;
            var box = new Rectangle(Padding.Left, (Height - size) / 2, size, size);

            Color fill = Checked ? Theme.Accent : (_hot ? Color.FromArgb(58, 63, 78) : Theme.Input);
            Color border = Checked ? Theme.AccentHover : (_hot ? Theme.Muted : Theme.Border);
            if (!Enabled)
            {
                fill = Checked ? Color.FromArgb(70, 92, 140) : Color.FromArgb(38, 41, 52);
                border = Color.FromArgb(52, 56, 70);
            }

            using (var path = RoundedRect(box, radius))
            {
                using (var br = new SolidBrush(fill)) g.FillPath(br, path);
                using (var pen = new Pen(border, 1.4f * scale)) g.DrawPath(pen, path);
            }

            if (Checked)
            {
                using (var pen = new Pen(Enabled ? TickColor : Color.FromArgb(30, 30, 30), 2.4f * scale))
                {
                    pen.StartCap = LineCap.Round;
                    pen.EndCap = LineCap.Round;
                    pen.LineJoin = LineJoin.Round;
                    float x = box.X, yy = box.Y, sz = size;
                    g.DrawLines(pen, new[]
                    {
                        new PointF(x + sz * 0.24f, yy + sz * 0.54f),
                        new PointF(x + sz * 0.43f, yy + sz * 0.73f),
                        new PointF(x + sz * 0.78f, yy + sz * 0.29f)
                    });
                }
            }

            int left = box.Right + Gap;
            int width = Math.Max(1, ClientSize.Width - left - Padding.Right);
            int height = MeasureCaption(width).Height;
            var textRect = new Rectangle(left, Math.Max(Padding.Top, (Height - height) / 2), width, height);
            TextRenderer.DrawText(g, Text ?? "", Font, textRect, Enabled ? ForeColor : Theme.Muted, CaptionFlags);

            if (Focused && ShowFocusCues)
            {
                int inset = Theme.Pixels(this, 2);
                using (var pen = new Pen(Theme.AccentHover, scale))
                using (var outline = RoundedRect(Rectangle.Inflate(box, inset, inset), radius + inset))
                    g.DrawPath(pen, outline);
            }
        }

        static GraphicsPath RoundedRect(Rectangle r, int radius)
        {
            var path = new GraphicsPath();
            int d = radius * 2;
            path.AddArc(r.X, r.Y, d, d, 180, 90);
            path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }
    }

    /// <summary>A vertical stack of rows on a card-coloured background.</summary>
    public class Card : TableLayoutPanel
    {
        public Card(string title)
        {
            DoubleBuffered = true;
            ColumnCount = 1;
            ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            Dock = DockStyle.Fill;
            BackColor = Theme.Card;
            Padding = new Padding(18, 14, 18, 14);
            Margin = new Padding(0, 0, 0, 14);
            if (!string.IsNullOrEmpty(title))
            {
                var t = Theme.Label(title, Theme.Sub, Theme.Text);
                t.Margin = new Padding(0, 0, 0, 8);
                Add(t, false);
            }
        }

        public void Add(Control c, bool stretch)
        {
            RowStyles.Add(new RowStyle(SizeType.AutoSize));
            RowCount = RowStyles.Count;
            if (stretch || c is TickBox || c is FlowLayoutPanel) c.Dock = DockStyle.Fill;
            else c.Anchor = AnchorStyles.Left | AnchorStyles.Top;
            if (c.Margin == new Padding(3)) c.Margin = new Padding(0, 0, 0, 8);
            Controls.Add(c, 0, RowStyles.Count - 1);
            if (c is Label || c is TickBox || c is FlowLayoutPanel) Theme.Wrap(c, this);
            if (c is FlowLayoutPanel)
                foreach (Control child in c.Controls)
                    if (child is Label && child.AutoSize) Theme.Wrap(child, this);
        }
    }

    public class StatTile : Panel
    {
        readonly Label _cap;
        readonly Label _val;

        public StatTile(string caption)
        {
            Size = new Size(148, 60);
            Padding = new Padding(10, 6, 10, 6);
            Margin = new Padding(0, 0, 10, 10);
            BackColor = Theme.Input;
            _cap = Theme.Label(caption, Theme.Small, Theme.Muted);
            _cap.AutoSize = false;
            _cap.AutoEllipsis = true;
            _cap.Dock = DockStyle.Top;
            _cap.Height = 20;
            _val = Theme.Label("-", Theme.Big, Theme.Text);
            _val.AutoSize = false;
            _val.AutoEllipsis = true;
            _val.Dock = DockStyle.Fill;
            _val.TextAlign = ContentAlignment.MiddleLeft;
            Controls.Add(_val);
            Controls.Add(_cap);
        }

        public void Set(string text, Color color)
        {
            if (_val.Text != text) _val.Text = text;
            if (_val.ForeColor != color) _val.ForeColor = color;
        }
    }

    /// <summary>Segmented peak meter, -60 dB .. 0 dB, fast attack, slow release, peak-hold marker.</summary>
    public class LevelMeter : Control
    {
        float _level;
        float _hold;
        DateTime _holdSince = DateTime.UtcNow;

        public LevelMeter()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            Height = 20;
            BackColor = Theme.Input;
        }

        public void SetPeak(float linear)
        {
            float v = 0f;
            if (linear > 0.00001f)
            {
                float db = 20f * (float)Math.Log10(linear);
                v = Math.Max(0f, Math.Min(1f, (db + 60f) / 60f));
            }
            float before = _level, beforeHold = _hold;
            if (v > _level) _level = v; else _level = Math.Max(v, _level - 0.04f);
            if (v >= _hold) { _hold = v; _holdSince = DateTime.UtcNow; }
            else if ((DateTime.UtcNow - _holdSince).TotalMilliseconds > 900) _hold = Math.Max(v, _hold - 0.02f);
            if (before != _level || beforeHold != _hold) Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(BackColor);
            const int segs = 36;
            float gap = 2f;
            float w = (Width - 8 - gap * (segs - 1)) / segs;
            float h = Height - 8;
            if (w < 1f) return;
            int lit = (int)Math.Round(_level * segs);
            for (int i = 0; i < segs; i++)
            {
                float x = 4 + i * (w + gap);
                Color c = i < 24 ? Theme.Good : (i < 31 ? Theme.Warn : Theme.Bad);
                if (i >= lit) c = Color.FromArgb(58, 63, 78);
                using (var br = new SolidBrush(c)) g.FillRectangle(br, x, 4, w, h);
            }
            int hi = Math.Min(segs - 1, (int)Math.Round(_hold * segs) - 1);
            if (hi >= 0 && hi >= lit)
            {
                float x = 4 + hi * (w + gap);
                using (var br = new SolidBrush(Theme.Text)) g.FillRectangle(br, x, 4, w, h);
            }
        }
    }

    public class DarkColors : ProfessionalColorTable
    {
        static readonly Color Back = Color.FromArgb(34, 37, 46);
        static readonly Color Hot = Color.FromArgb(60, 66, 84);
        public override Color ToolStripDropDownBackground { get { return Back; } }
        public override Color MenuBorder { get { return Theme.Border; } }
        public override Color MenuItemBorder { get { return Hot; } }
        public override Color MenuItemSelected { get { return Hot; } }
        public override Color MenuItemSelectedGradientBegin { get { return Hot; } }
        public override Color MenuItemSelectedGradientEnd { get { return Hot; } }
        public override Color ImageMarginGradientBegin { get { return Back; } }
        public override Color ImageMarginGradientMiddle { get { return Back; } }
        public override Color ImageMarginGradientEnd { get { return Back; } }
        public override Color SeparatorDark { get { return Theme.Border; } }
        public override Color SeparatorLight { get { return Theme.Border; } }
    }

    public static class IconFactory
    {
        /// <summary>Blue rounded square with five white "sound wave" bars. Used for the window and tray icon.</summary>
        public static Bitmap Create(int size)
        {
            var bmp = new Bitmap(size, size);
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(Color.Transparent);
                float r = size * 0.22f;
                using (var path = new GraphicsPath())
                {
                    float d = r * 2;
                    path.AddArc(0, 0, d, d, 180, 90);
                    path.AddArc(size - d - 1, 0, d, d, 270, 90);
                    path.AddArc(size - d - 1, size - d - 1, d, d, 0, 90);
                    path.AddArc(0, size - d - 1, d, d, 90, 90);
                    path.CloseFigure();
                    using (var br = new LinearGradientBrush(new Rectangle(0, 0, size, size), Color.FromArgb(104, 157, 255), Color.FromArgb(60, 100, 220), 90f))
                        g.FillPath(br, path);
                }
                float[] hs = { 0.30f, 0.55f, 0.80f, 0.55f, 0.30f };
                float bw = size * 0.10f;
                float step = size * 0.16f;
                float x0 = size / 2f - step * 2 - bw / 2f;
                using (var br = new SolidBrush(Color.White))
                    for (int i = 0; i < 5; i++)
                    {
                        float h = size * hs[i];
                        g.FillRectangle(br, x0 + i * step, (size - h) / 2f, bw, h);
                    }
            }
            return bmp;
        }
    }
}
