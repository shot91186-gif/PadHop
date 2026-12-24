using System;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace PadHop
{
    internal enum Page { Connect, Place, Try, Done, Settings }

    /// <summary>첫 안내(연결 → 자리 → 확인 → 끝)와 설정이 한 창을 쓴다. 한 화면에 할 일은 하나.</summary>
    internal sealed class MainForm : Form
    {
        private const int W = 520, H = 640, M = 40;
        private readonly App _app;
        private float _k = 1;
        private Page _page;
        private bool _asked;      // 커서를 움직여 본 뒤인지
        private bool _moving, _repair, _fromSettings;
        private Point _origin;

        public MainForm(App app)
        {
            _app = app;
            Text = "PadHop";
            Icon = app.AppIcon;
            BackColor = Color.White;
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            AutoScaleMode = AutoScaleMode.None;
            StartPosition = FormStartPosition.Manual;
            _ = Handle;
            _k = GetDpiForWindow(Handle) / 96f;
            ClientSize = new Size(S(W), S(H));
            var area = Screen.PrimaryScreen.WorkingArea;
            Location = new Point(area.X + (area.Width - Width) / 2, area.Y + Math.Max(0, (area.Height - Height) / 2));
        }

        private int S(float v) => (int)Math.Round(v * _k);

        public void Open(Page page)
        {
            if (page == Page.Settings) _fromSettings = true;
            Go(page);
            if (!Visible) Show();
            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
            Activate();
        }

        /// <summary>처음부터 다시 안내한다.</summary>
        public void OpenGuide()
        {
            _fromSettings = _repair = false;
            Open(_app.Link.Ready ? Page.Place : Page.Connect);
        }

        public void OnLinkChanged()
        {
            if (!Visible) return;
            if (_page == Page.Connect && _app.Link.Ready)
            {
                bool repaired = _repair;
                _repair = false;
                Go(repaired ? Page.Try : Page.Place);
            }
            else if (_page == Page.Try && !_app.Link.Ready) Go(Page.Connect);
            else Go(_page);
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; Hide(); _app.OnWindowHidden(); }
            base.OnFormClosing(e);
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x02E0) // WM_DPICHANGED: 배율이 다른 모니터로 옮겼다
            {
                _k = (m.WParam.ToInt64() & 0xFFFF) / 96f;
                var r = Marshal.PtrToStructure<RECT>(m.LParam);
                Location = new Point(r.Left, r.Top);
                ClientSize = new Size(S(W), S(H));
                Go(_page);
                return;
            }
            base.WndProc(ref m);
        }

        // ------------------------------------------------------------------ 화면 만들기

        private void Go(Page page)
        {
            if (page != _page) _asked = false;
            _page = page;
            SuspendLayout();
            while (Controls.Count > 0) Controls[0].Dispose();
            _origin = new Point(M, 36);
            switch (page)
            {
                case Page.Connect: BuildConnect(); break;
                case Page.Place: BuildPlace(); break;
                case Page.Try: BuildTry(); break;
                case Page.Done: BuildDone(); break;
                default: BuildSettings(); break;
            }
            ResumeLayout();
        }

        private T Put<T>(T c, float x, float y, float w, float h) where T : Control
        {
            c.SetBounds(S(x), S(y), S(w), S(h));
            Controls.Add(c);
            return c;
        }

        private Label Words(string text, float x, float y, float w, float h, float px, bool bold = false, Color? color = null) =>
            Put(new Label { Text = text, Font = Look.Font(px * _k, bold), ForeColor = color ?? Look.Ink, UseMnemonic = false, BackColor = Color.White }, x - 3, y, w + 6, h); // 라벨은 글자 앞에 3px쯤 여백을 둔다

        private void Head(string title, string body, int bodyLines = 2)
        {
            Words(title, _origin.X, _origin.Y, W - M * 2, 40, 26, true);
            if (body != "") Words(body, _origin.X, _origin.Y + 48, W - M * 2, 26 * bodyLines, 15.5f, false, Look.Sub);
        }

        private FlatButton Press(string text, Tone tone, float x, float y, float w, float h, Action click)
        {
            var b = Put(new FlatButton(text, tone, _k), x, y, w, h);
            b.Click += (_, __) => click();
            return b;
        }

        private void Main(string text, Action click, bool enabled = true)
        {
            var b = Press(text, Tone.Primary, M, H - 116, W - M * 2, 54, click);
            b.Enabled = enabled;
            if (enabled) ActiveControl = b;
        }

        private void Aside(string text, Action click) => Press(text, Tone.Link, M, H - 52, W - M * 2, 30, click);

        private void BuildConnect()
        {
            var link = _app.Link;
            void Trouble(string title, string body, string button, Action click)
            {
                Head(title, body, 4);
                Main(button, click);
                Aside("기록 파일 열기", _app.OpenLog);
            }
            switch (link.State)
            {
                case LinkState.NoAdapter:
                    Trouble("이 PC에는 블루투스가 없어요", "USB 블루투스 어댑터(5.0 이상)를 꽂으면 쓸 수 있어요.\n꽂은 다음 다시 확인을 눌러 주세요.", "다시 확인", _app.Republish);
                    return;
                case LinkState.BluetoothOff:
                    Trouble("PC 블루투스를 켜 주세요", "켜면 이 창이 알아서 다음으로 넘어가요.", "윈도우 블루투스 설정 열기", App.OpenBluetoothSettings);
                    return;
                case LinkState.NotSupported:
                    Trouble("이 PC 블루투스로는 안 돼요", "PC를 키보드·마우스로 내보내는 기능이 없는 블루투스예요. 제조사 드라이버를 새로 깔아 보거나, 블루투스 5.0 이상 USB 어댑터를 꽂아 주세요.", "다시 확인", _app.Republish);
                    return;
                case LinkState.Failed:
                    Trouble("블루투스를 열지 못했어요", "블루투스를 껐다 켜거나 PC를 다시 시작한 뒤 다시 확인해 주세요. 다른 블루투스 공유 프로그램이 켜져 있으면 꺼 주세요.", "다시 확인", _app.Republish);
                    return;
            }

            string pc = Environment.MachineName; // 블루투스에는 이 이름으로 보인다
            if (_repair)
                Head("한 번만 다시 연결해 주세요", "더 단순한 방식으로 바꿨어요. 아이패드 설정 → Bluetooth에서\n이 PC 옆의 ⓘ를 눌러 ‘이 기기 지우기’를 한 뒤, 다시 눌러 주세요.", 2);
            else if (_app.Cfg.HostId != "")
            {
                Head("아이패드를 기다리고 있어요", "보통은 알아서 이어져요. 안 되면 아이패드 설정 →\nBluetooth의 ‘나의 기기’에서 이 PC를 눌러 주세요.", 2);
                Put(new Canvas((g, r) => DrawPadList(g, r, pc, "나의 기기"), "아이패드 블루투스 목록에서 " + pc + "을(를) 누르는 그림"), M, 164, W - M * 2, 150);
                Main("닫기", () => { Hide(); _app.OnWindowHidden(); });
                Aside("그래도 안 되면 처음부터 다시 연결", async () =>
                {
                    MessageBox.Show(this, "양쪽에 남은 옛 연결 기록을 지우면 새로 연결할 수 있어요.\n\n1. 아이패드 설정 → Bluetooth → 이 PC 옆 ⓘ → 이 기기 지우기\n2. 윈도우 설정 → Bluetooth 및 장치 → 아이패드 옆 ⋯ → 장치 제거\n\n둘 다 지운 뒤 확인을 눌러 주세요.", "PadHop");
                    await _app.ForgetHostAsync();
                    Go(Page.Connect);
                });
                return;
            }
            else
                Head("아이패드에서 이 PC를 눌러 주세요", "아이패드 설정 → Bluetooth를 켜면 ‘기타 기기’에\n이 PC 이름이 보여요.", 2);

            Put(new Canvas((g, r) => DrawPadList(g, r, pc, "기타 기기"), "아이패드 블루투스 목록에서 " + pc + "을(를) 누르는 그림"), M, 148, W - M * 2, 150);

            Words("그러면 PC 오른쪽 아래에 이 알림이 떠요. 바로 눌러 주세요.", M, 322, W - M * 2, 28, 15.5f, true);
            Put(new Canvas(DrawToast, "PC 오른쪽 아래에 뜨는 장치 추가 알림 그림"), M, 356, W - M * 2, 82);
            Words("이어서 뜨는 창에서 ‘예’를 누르면 끝나요.\n아이패드에도 창이 뜨면 ‘쌍으로 연결’을 눌러 주세요.", M, 448, W - M * 2, 52, 15);
            Words(link.State == LinkState.Starting ? "블루투스를 준비하고 있어요…" : "아이패드를 기다리고 있어요…", M, 498, W - M * 2, 24, 15, true, Look.Accent);
            Main("알림이 안 뜨면 블루투스 설정 열기", App.OpenBluetoothSettings);
            if (_fromSettings) Aside("설정으로 돌아가기", () => Go(Page.Settings));
        }

        private void BuildPlace()
        {
            var cfg = _app.Cfg;
            Head("아이패드는 어디에 있나요?", "그쪽 모니터 끝으로 마우스를 밀면 넘어가요.", 1);
            var picker = Put(new PlacePicker(cfg.Side, () => cfg.Portrait, _k), M, 110, W - M * 2, 284);
            picker.Picked += side => { cfg.Side = side; _app.SaveSettings(); };
            ModelRows(408, () => picker.PerformLayout());
            Main("다음", () => Go(Page.Try));
        }

        private void ModelRows(float y, Action? turned = null)
        {
            var cfg = _app.Cfg;
            Words("아이패드 종류", M, y + 6, 110, 26, 15);
            var combo = Put(new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Font = Look.Font(14.5f * _k), AccessibleName = "아이패드 종류" }, M + 116, y + 2, W - M * 2 - 116, 32);
            combo.Items.AddRange(Settings.ModelNames);
            combo.SelectedIndex = Math.Max(0, Math.Min(Settings.ModelNames.Length - 1, cfg.Model));
            combo.SelectedIndexChanged += (_, __) => { cfg.Model = combo.SelectedIndex; _app.SaveSettings(); };
            Words("놓은 방향", M, y + 52, 110, 26, 15);
            var turn = Put(new Segments("놓은 방향", new[] { "가로", "세로" }, cfg.Portrait ? 1 : 0, _k), M + 114, y + 45, W - M * 2 - 112, 38);
            turn.Picked += i => { cfg.Portrait = i == 1; _app.SaveSettings(); turned?.Invoke(); };
        }

        private void BuildTry()
        {
            bool relative = _app.Cfg.Pointer != Pointer.Absolute;
            if (!_asked)
            {
                Head("아이패드 화면을 봐 주세요", "아이패드 잠금을 풀고 홈 화면을 켜 두세요.\n버튼을 누르면 동그란 커서가 네모를 그려요.", 2);
                Put(new Canvas((g, r) => DrawPadSquare(g, r), "아이패드에서 커서가 네모를 그리는 그림"), M, 156, W - M * 2, 250);
                Main(_moving ? "움직이는 중…" : "커서 움직여 보기", RunDemo, !_moving);
                return;
            }
            Head("커서가 네모를 그렸나요?", "", 1);
            Put(new Canvas((g, r) => DrawPadSquare(g, r), "아이패드에서 커서가 네모를 그리는 그림"), M, 116, W - M * 2, 250);
            Press("네, 그렸어요", Tone.Primary, M, 400, W - M * 2, 54, () => { _app.Cfg.SetupDone = true; _app.SaveSettings(); Go(_fromSettings ? Page.Settings : Page.Done); });
            Press("아니요", Tone.Plain, M, 464, W - M * 2, 54, NextWay);
            Aside("한 번 더 보기", RunDemo);
        }

        private async void RunDemo()
        {
            if (_moving) return;
            _moving = true;
            _asked = false;
            Go(Page.Try);
            await _app.DemoAsync();
            _moving = false;
            if (IsDisposed || _page != Page.Try) return;
            _asked = true;
            Go(Page.Try);
        }

        /// <summary>안 움직였으면 다음 방식으로. 위치 지정 → 움직인 만큼 → 단순 구성(다시 연결).</summary>
        private async void NextWay()
        {
            var cfg = _app.Cfg;
            if (cfg.Pointer == Pointer.Absolute)
            {
                cfg.Pointer = Pointer.Relative;
                _app.SaveSettings();
                _asked = false;
                Go(Page.Try);
                MessageBox.Show(this, "다른 방식으로 바꿨어요. 한 번 더 움직여 볼게요.", "PadHop");
                RunDemo();
            }
            else if (cfg.Pointer == Pointer.Relative)
            {
                cfg.Pointer = Pointer.Basic;
                _app.SaveSettings();
                _repair = true;
                await _app.ForgetHostAsync();
                Go(Page.Connect);
            }
            else
            {
                cfg.Pointer = Pointer.Absolute;
                _app.SaveSettings();
                MessageBox.Show(this, "이 아이패드와 PC 블루투스 조합에서는 아직 안 되네요.\n\n아이패드 설정 → 일반 → 소프트웨어 업데이트와 PC 블루투스 드라이버를 최신으로 올린 뒤 다시 해 보세요. 그래도 안 되면 곧 열리는 기록 파일을 만든 사람에게 보내 주세요.", "PadHop");
                _app.OpenLog();
                await _app.ForgetHostAsync();
                Go(Page.Connect);
            }
        }

        private void BuildDone()
        {
            string side = SideName(_app.Cfg.Side);
            Head("다 됐어요", "", 1);
            Put(new Canvas((g, r) => DrawHop(g, r), "모니터 끝에서 아이패드로 커서가 넘어가는 그림"), M, 96, W - M * 2, 190);
            void Row(float y, string title, string body)
            {
                Words(title, M, y, 128, 26, 15, true);
                Words(body, M + 132, y, W - M * 2 - 132, 28, 15, false, Look.Sub);
            }
            Row(308, "넘어가기", side + " 끝에서 조금 더 밀기");
            Row(342, "돌아오기", "아이패드에서 반대로 밀기");
            Row(376, "단축키로 오가기", "Ctrl + Alt + S");
            Row(410, "한/영 · 단축키", "윈도우에서 쓰던 그대로");
            var auto = Put(new Toggle("PC를 켤 때 같이 켜기", App.AutoStart, _k), M, 456, W - M * 2, 40);
            auto.CheckedChanged += (_, __) => App.AutoStart = auto.Checked;
            Main("쓰기 시작", () => { Hide(); _app.OnWindowHidden(); });
        }

        private void BuildSettings()
        {
            var cfg = _app.Cfg;
            var link = _app.Link;
            Words(link.Ready ? link.HostName + "에 연결됨" : "아이패드와 연결되지 않음", M, 28, W - M * 2 - 112, 34, 20, true);
            Press(link.Ready ? "확인하기" : "연결하기", Tone.Plain, W - M - 104, 26, 104, 38, () => Go(link.Ready ? Page.Try : Page.Connect));

            float y = 84;
            Segments Row(string name, string[] items, int selected, Action<int> picked)
            {
                Words(name, M, y + 7, 112, 26, 15);
                var s = Put(new Segments(name, items, selected, _k), M + 114, y, W - M * 2 - 112, 38);
                s.Picked += i => { picked(i); _app.SaveSettings(); };
                y += 46;
                return s;
            }
            Row("아이패드 자리", new[] { "왼쪽", "오른쪽", "위", "아래" }, new[] { 1, 0, 2, 3 }[(int)cfg.Side], i => cfg.Side = new[] { Side.Left, Side.Right, Side.Top, Side.Bottom }[i]);
            ModelRows(y);
            y += 91;
            var speeds = new[] { 0.7, 1.0, 1.4, 1.9 };
            Row("커서 속도", new[] { "느리게", "PC와 같게", "빠르게", "더 빠르게" }, Array.FindIndex(speeds, v => Math.Abs(v - cfg.Speed) < 0.05), i => cfg.Speed = speeds[i]);
            var pushes = new[] { 20, 60, 160 };
            Row("넘어가는 힘", new[] { "살짝", "보통", "세게" }, Array.IndexOf(pushes, cfg.Push), i => cfg.Push = pushes[i]);
            Row("한/영 키", new[] { "Ctrl+Space", "Caps Lock", "지구본" }, (int)cfg.LangKey, i => cfg.LangKey = (LangKey)i);

            Toggle Switch(string text, bool on, Action<bool> set)
            {
                var t = Put(new Toggle(text, on, _k), M, y, W - M * 2, 40);
                t.CheckedChanged += (_, __) => { set(t.Checked); _app.SaveSettings(); };
                y += 41;
                return t;
            }
            y += 4;
            Switch("Ctrl 키를 아이패드의 Command로 쓰기", cfg.CtrlIsCmd, v => cfg.CtrlIsCmd = v);
            Switch("휠을 윈도우 방향으로 굴리기", cfg.WindowsScroll, v => cfg.WindowsScroll = v);
            Switch("PC를 켤 때 같이 켜기", App.AutoStart, v => App.AutoStart = v);

            Press("닫기", Tone.Primary, M, H - 82, W - M * 2, 50, () => { Hide(); _app.OnWindowHidden(); });
        }

        // ------------------------------------------------------------------ 그림

        private static string SideName(Side s) => s == Side.Left ? "모니터 왼쪽" : s == Side.Right ? "모니터 오른쪽" : s == Side.Top ? "모니터 위쪽" : "모니터 아래쪽";

        private void DrawPadList(Graphics g, RectangleF r, string pc, string group)
        {
            float k = _k;
            Look.Box(g, new RectangleF(k, k, r.Width - 2 * k, r.Height - 2 * k), 18 * k, Look.Soft, Look.Line, 1.4f * k);
            using (var small = Look.Font(13 * k))
            using (var bold = Look.Font(16 * k, true))
            {
                float x = 24 * k, w = r.Width - 48 * k;
                const TextFormatFlags left = TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis, right = TextFormatFlags.Right | TextFormatFlags.VerticalCenter;
                Look.Text(g, "Bluetooth", bold, Look.Ink, new RectangleF(x + 16 * k, 14 * k, w, 28 * k), left);
                var sw = new RectangleF(x + w - 58 * k, 15 * k, 44 * k, 26 * k);
                Look.Box(g, sw, 13 * k, Color.FromArgb(0x34, 0xc7, 0x59));
                using (var b = new SolidBrush(Color.White)) g.FillEllipse(b, sw.Right - 23 * k, sw.Y + 3 * k, 20 * k, 20 * k);
                Look.Text(g, group, small, Look.Sub, new RectangleF(x + 16 * k, 52 * k, w, 22 * k), left);
                var c = new RectangleF(x, 78 * k, w, 52 * k);
                Look.Box(g, c, 12 * k, Color.White, Look.Accent, 2.4f * k);
                Look.Text(g, pc, bold, Look.Ink, new RectangleF(c.X + 16 * k, c.Y, c.Width - 120 * k, c.Height), left);
                Look.Text(g, "여기를 누르기", small, Look.Accent, new RectangleF(c.X, c.Y, c.Width - 16 * k, c.Height), right);
            }
        }

        private void DrawToast(Graphics g, RectangleF r)
        {
            float k = _k;
            var c = new RectangleF(1.5f * k, 1.5f * k, r.Width - 3 * k, r.Height - 3 * k);
            Look.Box(g, c, 10 * k, Look.Soft, Look.Accent, 2.4f * k);
            using (var small = Look.Font(13 * k))
            using (var bold = Look.Font(16 * k, true))
            using (var f = Look.Font(15 * k))
            {
                const TextFormatFlags left = TextFormatFlags.Left | TextFormatFlags.VerticalCenter, right = TextFormatFlags.Right | TextFormatFlags.VerticalCenter;
                Look.Text(g, "장치 추가", bold, Look.Ink, new RectangleF(c.X + 20 * k, c.Y + 12 * k, c.Width, 28 * k), left);
                Look.Text(g, "탭하여 설정", f, Look.Sub, new RectangleF(c.X + 20 * k, c.Y + 40 * k, c.Width, 26 * k), left);
                Look.Text(g, "여기를 누르기", small, Look.Accent, new RectangleF(c.X, c.Y, c.Width - 20 * k, c.Height), right);
            }
        }

        private void DrawPadSquare(Graphics g, RectangleF r)
        {
            float k = _k, h = r.Height - 8 * k, w = h * 1.4f;
            var pad = new RectangleF((r.Width - w) / 2, 4 * k, w, h);
            Look.Box(g, pad, 20 * k, Look.Ink);
            var glass = RectangleF.Inflate(pad, -11 * k, -11 * k);
            Look.Box(g, glass, 10 * k, Look.Tint);
            var sq = new RectangleF(glass.X + glass.Width * 0.27f, glass.Y + glass.Height * 0.2f, glass.Width * 0.46f, glass.Height * 0.6f);
            using (var pen = new Pen(Look.Accent, 2.4f * k) { DashStyle = System.Drawing.Drawing2D.DashStyle.Dash }) g.DrawRectangle(pen, sq.X, sq.Y, sq.Width, sq.Height);
            using (var b = new SolidBrush(Color.FromArgb(0x6b, 0x72, 0x80))) g.FillEllipse(b, sq.Right - 9 * k, sq.Y - 9 * k, 18 * k, 18 * k);
        }

        private void DrawHop(Graphics g, RectangleF r)
        {
            float k = _k;
            var side = _app.Cfg.Side;
            bool flat = side == Side.Left || side == Side.Right, tall = _app.Cfg.Portrait;
            float mw = (flat ? 190 : 124) * k, mh = mw * 0.58f, pw = (tall ? 66 : 92) * k, ph = (tall ? 92 : 66) * k, gap = 22 * k;
            if (!flat && tall) { pw = 46 * k; ph = 64 * k; }
            float cx = r.Width / 2, cy = r.Height / 2;
            RectangleF m, p;
            if (flat)
            {
                float x0 = cx - (mw + gap + pw) / 2;
                m = side == Side.Right ? new RectangleF(x0, cy - mh / 2, mw, mh) : new RectangleF(x0 + pw + gap, cy - mh / 2, mw, mh);
                p = side == Side.Right ? new RectangleF(m.Right + gap, cy - ph / 2, pw, ph) : new RectangleF(x0, cy - ph / 2, pw, ph);
            }
            else
            {
                float y0 = cy - (mh + gap + ph) / 2;
                m = side == Side.Bottom ? new RectangleF(cx - mw / 2, y0, mw, mh) : new RectangleF(cx - mw / 2, y0 + ph + gap, mw, mh);
                p = side == Side.Bottom ? new RectangleF(cx - pw / 2, m.Bottom + gap, pw, ph) : new RectangleF(cx - pw / 2, y0, pw, ph);
            }
            Look.Box(g, m, 7 * k, Look.Soft, Look.Ink, 1.6f * k);
            Look.Box(g, p, 9 * k, Look.Tint, Look.Accent, 2 * k);
            var from = new PointF(m.X + m.Width / 2, m.Y + m.Height / 2);
            var to = new PointF(p.X + p.Width / 2, p.Y + p.Height / 2);
            using (var pen = new Pen(Look.Accent, 2.4f * k) { DashStyle = System.Drawing.Drawing2D.DashStyle.Dash }) g.DrawLine(pen, from, to);
            Look.Pointer(g, to.X - 4 * k, to.Y - 6 * k, 22 * k);
        }

        [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }
        [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr hWnd);
    }
}
