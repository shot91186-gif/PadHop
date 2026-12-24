using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace PadHop
{
    internal static class Look
    {
        public static readonly Color Ink = Color.FromArgb(0x1d, 0x1d, 0x1f), Sub = Color.FromArgb(0x62, 0x66, 0x70), Line = Color.FromArgb(0xd5, 0xd9, 0xe0);
        public static readonly Color Soft = Color.FromArgb(0xf3, 0xf5, 0xf9), Accent = Color.FromArgb(0x2a, 0x5a, 0xf5), Tint = Color.FromArgb(0xe9, 0xef, 0xff);

        public static Font Font(float px, bool bold = false) => new Font("맑은 고딕", px, bold ? FontStyle.Bold : FontStyle.Regular, GraphicsUnit.Pixel);

        public static GraphicsPath Round(RectangleF r, float radius)
        {
            float d = Math.Max(0.1f, Math.Min(radius * 2, Math.Min(r.Width, r.Height)));
            var p = new GraphicsPath();
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        public static void Box(Graphics g, RectangleF r, float radius, Color fill, Color? line = null, float width = 1)
        {
            using (var path = Round(r, radius))
            {
                using (var b = new SolidBrush(fill)) g.FillPath(b, path);
                if (line.HasValue) using (var p = new Pen(line.Value, width)) g.DrawPath(p, path);
            }
        }

        public static void Text(Graphics g, string text, Font font, Color color, RectangleF r, TextFormatFlags flags) =>
            TextRenderer.DrawText(g, text, font, Rectangle.Round(r), color, flags | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);

        /// <summary>화살표 커서. (x, y)는 뾰족한 끝.</summary>
        public static void Pointer(Graphics g, float x, float y, float size)
        {
            float u = size / 16f;
            var pts = new[] { new PointF(0, 0), new PointF(0, 15), new PointF(3.6f, 11.6f), new PointF(6.2f, 17), new PointF(8.6f, 15.9f), new PointF(6.1f, 10.6f), new PointF(11, 10.6f) };
            for (int i = 0; i < pts.Length; i++) pts[i] = new PointF(x + pts[i].X * u, y + pts[i].Y * u);
            using (var pen = new Pen(Color.White, 2.4f * u) { LineJoin = LineJoin.Round }) g.DrawPolygon(pen, pts);
            using (var b = new SolidBrush(Ink)) g.FillPolygon(b, pts);
        }

        public static void Smooth(Graphics g) { g.SmoothingMode = SmoothingMode.AntiAlias; g.PixelOffsetMode = PixelOffsetMode.HighQuality; }
    }

    /// <summary>그림만 그리는 판.</summary>
    internal sealed class Canvas : Control
    {
        private readonly Action<Graphics, RectangleF> _paint;
        public Canvas(Action<Graphics, RectangleF> paint, string name) { _paint = paint; DoubleBuffered = true; TabStop = false; AccessibleName = name; AccessibleRole = AccessibleRole.Graphic; }
        protected override void OnPaint(PaintEventArgs e) { Look.Smooth(e.Graphics); _paint(e.Graphics, new RectangleF(0, 0, Width, Height)); }
    }

    internal enum Tone { Primary, Plain, Link }

    internal sealed class FlatButton : Button
    {
        private readonly Tone _tone;
        private readonly float _k;
        private bool _hover, _down;

        public FlatButton(string text, Tone tone, float k)
        {
            Text = text; _tone = tone; _k = k;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
            Font = Look.Font((tone == Tone.Link ? 14 : 16) * k, tone != Tone.Link);
            Cursor = Cursors.Hand;
        }

        protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { _hover = _down = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnMouseDown(MouseEventArgs e) { _down = true; Invalidate(); base.OnMouseDown(e); }
        protected override void OnMouseUp(MouseEventArgs e) { _down = false; Invalidate(); base.OnMouseUp(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            Look.Smooth(g);
            g.Clear(Parent?.BackColor ?? Color.White);
            var r = new RectangleF(1.5f * _k, 1.5f * _k, Width - 3 * _k, Height - 3 * _k);
            Color text = Look.Sub;
            if (_tone == Tone.Primary)
            {
                var c = !Enabled ? Color.FromArgb(0xb4, 0xbd, 0xd0) : _down ? Color.FromArgb(0x18, 0x3f, 0xc4) : _hover ? Color.FromArgb(0x1f, 0x4d, 0xe0) : Look.Accent;
                Look.Box(g, r, 10 * _k, c);
                text = Color.White;
            }
            else if (_tone == Tone.Plain)
            {
                Look.Box(g, r, 10 * _k, _down ? Look.Line : _hover ? Look.Soft : Color.White, Look.Line, _k);
                text = Look.Ink;
            }
            else if (_hover) text = Look.Ink;
            Look.Text(g, Text, Font, text, new RectangleF(0, 0, Width, Height), TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            if (_tone == Tone.Link)
            {
                var size = TextRenderer.MeasureText(g, Text, Font, Size, TextFormatFlags.NoPadding);
                using (var p = new Pen(text, _k)) g.DrawLine(p, (Width - size.Width) / 2f, (Height + size.Height) / 2f, (Width + size.Width) / 2f, (Height + size.Height) / 2f);
            }
            if (Focused && ShowFocusCues)
                using (var path = Look.Round(r, 10 * _k)) using (var p = new Pen(Look.Ink, 2 * _k)) g.DrawPath(p, path);
        }
    }

    /// <summary>나란히 놓인 선택지. 키보드 방향키로도 고를 수 있게 라디오 단추로 만든다.</summary>
    internal sealed class Segments : Panel
    {
        public event Action<int>? Picked;

        public Segments(string name, string[] items, int selected, float k)
        {
            AccessibleName = name;
            DoubleBuffered = true;
            BackColor = Color.White;
            for (int i = 0; i < items.Length; i++)
            {
                int index = i;
                var item = new Segment(items[i], k) { Checked = i == selected, AccessibleName = name + " " + items[i] };
                item.CheckedChanged += (_, __) => { if (item.Checked) Picked?.Invoke(index); };
                Controls.Add(item);
            }
        }

        protected override void OnLayout(LayoutEventArgs e)
        {
            base.OnLayout(e);
            for (int i = 0; i < Controls.Count; i++)
            {
                int left = Width * i / Controls.Count, right = Width * (i + 1) / Controls.Count;
                Controls[i].SetBounds(left, 0, right - left, Height);
            }
        }

        private sealed class Segment : RadioButton
        {
            private readonly float _k;
            private bool _hover;
            public Segment(string text, float k)
            {
                Text = text; _k = k; Appearance = Appearance.Button; Cursor = Cursors.Hand;
                Font = Look.Font(14 * k);
                SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
            }
            protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
            protected override void OnMouseLeave(EventArgs e) { _hover = false; Invalidate(); base.OnMouseLeave(e); }
            protected override void OnPaint(PaintEventArgs e)
            {
                var g = e.Graphics;
                Look.Smooth(g);
                g.Clear(Color.White);
                var r = new RectangleF(2 * _k, 1.5f * _k, Width - 4 * _k, Height - 3 * _k);
                Look.Box(g, r, 8 * _k, Checked ? Look.Tint : _hover ? Look.Soft : Color.White, Checked ? Look.Accent : Look.Line, Checked ? 1.6f * _k : _k);
                Look.Text(g, Text, Font, Checked ? Look.Accent : Look.Ink, new RectangleF(0, 0, Width, Height), TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
                if (Focused && ShowFocusCues) using (var path = Look.Round(r, 8 * _k)) using (var p = new Pen(Look.Ink, 2 * _k)) g.DrawPath(p, path);
            }
        }
    }

    internal sealed class Toggle : CheckBox
    {
        private readonly float _k;
        public Toggle(string text, bool on, float k)
        {
            Text = text; Checked = on; _k = k; Cursor = Cursors.Hand; AutoSize = false;
            Font = Look.Font(15 * k);
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            Look.Smooth(g);
            g.Clear(Color.White);
            Look.Text(g, Text, Font, Look.Ink, new RectangleF(0, 0, Width - 56 * _k, Height), TextFormatFlags.Left | TextFormatFlags.VerticalCenter);
            var r = new RectangleF(Width - 46 * _k, (Height - 26 * _k) / 2, 44 * _k, 26 * _k);
            Look.Box(g, r, 13 * _k, Checked ? Look.Accent : Color.FromArgb(0xb9, 0xc0, 0xcc));
            float d = 20 * _k, x = Checked ? r.Right - d - 3 * _k : r.X + 3 * _k;
            using (var b = new SolidBrush(Color.White)) g.FillEllipse(b, x, r.Y + 3 * _k, d, d);
            if (Focused && ShowFocusCues) using (var path = Look.Round(new RectangleF(r.X - _k, r.Y - _k, r.Width + 2 * _k, r.Height + 2 * _k), 14 * _k)) using (var p = new Pen(Look.Ink, 2 * _k)) g.DrawPath(p, path);
        }
    }

    /// <summary>모니터 둘레 네 자리 중 아이패드가 놓인 곳을 누른다.</summary>
    internal sealed class PlacePicker : Panel
    {
        private readonly float _k;
        private readonly Func<bool> _portrait;
        public event Action<Side>? Picked;
        public Side Value;

        public PlacePicker(Side value, Func<bool> portrait, float k)
        {
            Value = value; _portrait = portrait; _k = k;
            DoubleBuffered = true;
            BackColor = Color.White;
            foreach (Side side in new[] { Side.Left, Side.Top, Side.Bottom, Side.Right })
            {
                string name = side == Side.Left ? "왼쪽" : side == Side.Top ? "위" : side == Side.Bottom ? "아래" : "오른쪽";
                var spot = new Spot(this, side, name) { Checked = side == value };
                spot.CheckedChanged += (_, __) => { if (!spot.Checked) return; Value = side; Picked?.Invoke(side); };
                Controls.Add(spot);
            }
        }

        private RectangleF Monitor => new RectangleF(Width / 2f - 84 * _k, Height / 2f - 50 * _k, 168 * _k, 100 * _k);

        protected override void OnLayout(LayoutEventArgs e)
        {
            base.OnLayout(e);
            var m = Monitor;
            foreach (Control c in Controls)
            {
                var side = ((Spot)c).Side;
                bool tall = _portrait();
                float w = (tall ? 54 : 74) * _k, h = (tall ? 74 : 54) * _k, gap = 14 * _k;
                float x = side == Side.Left ? m.X - gap - w : side == Side.Right ? m.Right + gap : m.X + (m.Width - w) / 2;
                float y = side == Side.Top ? m.Y - gap - h : side == Side.Bottom ? m.Bottom + gap : m.Y + (m.Height - h) / 2;
                c.SetBounds((int)x, (int)y, (int)w, (int)h);
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Look.Smooth(e.Graphics);
            var m = Monitor;
            Look.Box(e.Graphics, m, 6 * _k, Look.Soft, Look.Ink, 1.6f * _k);
            using (var f = Look.Font(14 * _k)) Look.Text(e.Graphics, "PC 모니터", f, Look.Ink, m, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        }

        private sealed class Spot : RadioButton
        {
            private readonly PlacePicker _owner;
            private bool _hover;
            public readonly Side Side;
            public Spot(PlacePicker owner, Side side, string name)
            {
                _owner = owner; Side = side; Text = name; AccessibleName = "아이패드 자리 " + name;
                Appearance = Appearance.Button; Cursor = Cursors.Hand;
                Font = Look.Font(14 * owner._k);
                SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
            }
            protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
            protected override void OnMouseLeave(EventArgs e) { _hover = false; Invalidate(); base.OnMouseLeave(e); }
            protected override void OnPaint(PaintEventArgs e)
            {
                float k = _owner._k;
                var g = e.Graphics;
                Look.Smooth(g);
                g.Clear(Color.White);
                var r = new RectangleF(2 * k, 2 * k, Width - 4 * k, Height - 4 * k);
                if (Checked) Look.Box(g, r, 8 * k, Look.Accent);
                else
                    using (var path = Look.Round(r, 8 * k)) using (var pen = new Pen(_hover ? Look.Accent : Color.FromArgb(0x9a, 0xa2, 0xb1), 1.4f * k) { DashStyle = DashStyle.Dash }) g.DrawPath(pen, path);
                Look.Text(g, Text, Font, Checked ? Color.White : Look.Sub, new RectangleF(0, 0, Width, Height), TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
                if (Focused && ShowFocusCues) using (var path = Look.Round(r, 8 * k)) using (var p = new Pen(Look.Ink, 2 * k)) g.DrawPath(p, path);
            }
        }
    }
}
