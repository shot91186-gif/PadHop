using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;

namespace PadHop
{
    internal static class Program
    {
        [STAThread]
        private static void Main(string[] args)
        {
            using (var mutex = new Mutex(true, "Local\\PadHop.Single", out bool first))
            using (var show = new EventWaitHandle(false, EventResetMode.AutoReset, "Local\\PadHop.Show"))
            {
                if (Application.ExecutablePath.StartsWith(System.IO.Path.GetTempPath(), StringComparison.OrdinalIgnoreCase))
                {
                    MessageBox.Show("압축을 먼저 풀어 주세요.\n\nPadHop.zip에서 마우스 오른쪽 버튼 → ‘압축 풀기’를 한 뒤, 풀린 폴더의 PadHop을 열면 돼요.", "PadHop");
                    return;
                }
                if (!first) { show.Set(); return; } // 이미 켜져 있으면 그 창을 앞으로
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.ThreadException += (_, e) => Log.Write("[오류] " + e.Exception);
                AppDomain.CurrentDomain.UnhandledException += (_, e) => Log.Write("[오류] " + e.ExceptionObject);
                TaskScheduler.UnobservedTaskException += (_, e) => { Log.Write("[오류] " + e.Exception.GetBaseException().Message); e.SetObserved(); };
                Application.Run(new App(show, Array.IndexOf(args, "/quiet") >= 0));
            }
        }
    }

    /// <summary>트레이 아이콘과 각 부분을 잇는 곳.</summary>
    internal sealed class App : ApplicationContext
    {
        private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

        public readonly Settings Cfg = Settings.Load();
        public readonly Peripheral Link = new Peripheral();
        public readonly Icon AppIcon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);

        private readonly Control _ui = new Control();
        private readonly Sender _send;
        private readonly Engine _engine;
        private readonly NotifyIcon _tray;
        private readonly MainForm _form;
        private readonly ToolStripMenuItem _status, _hop, _edge, _keyboard;
        private readonly Icon _waiting, _ready, _active;
        private bool _hinted;

        public App(EventWaitHandle show, bool quiet)
        {
            _ = _ui.Handle;
            var os = Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion", "CurrentBuildNumber", "?");
            Log.Write($"=== PadHop {Assembly.GetExecutingAssembly().GetName().Version.ToString(3)} 시작 (Windows {os}) 방식={Cfg.Pointer} 자리={Cfg.Side} ===");

            _waiting = Dot(Color.FromArgb(0xf5, 0x9e, 0x0b));
            _ready = Dot(Color.FromArgb(0x22, 0xb4, 0x73));
            _active = Dot(Color.White);

            Link.PreferredId = Cfg.HostId;
            _send = new Sender(Link);
            _engine = new Engine(Link, _send, _ui, Cfg);
            _engine.Switched += Refresh;
            _engine.Refused += () => _form!.Open(Page.Connect); // 단축키를 눌렀는데 이어져 있지 않으면 방법을 알려 준다

            _status = new ToolStripMenuItem("") { Enabled = false };
            _hop = new ToolStripMenuItem("", null, (_, __) => _engine.Toggle()) { ShortcutKeyDisplayString = "Ctrl+Alt+S" };
            _edge = new ToolStripMenuItem("화면 끝에서 넘어가기") { Checked = Cfg.EdgeEnabled, CheckOnClick = true };
            _edge.CheckedChanged += (_, __) => { Cfg.EdgeEnabled = _edge.Checked; SaveSettings(); };
            _keyboard = new ToolStripMenuItem("아이패드 화상 키보드 보이기/숨기기", null, (_, __) => { _send.Consumer(0xB8); _send.Consumer(0); });
            var menu = new ContextMenuStrip();
            menu.Items.AddRange(new ToolStripItem[]
            {
                _status, new ToolStripSeparator(), _hop, _edge, _keyboard, new ToolStripSeparator(),
                new ToolStripMenuItem("설정", null, (_, __) => _form!.Open(Page.Settings)),
                new ToolStripMenuItem("처음부터 다시 안내", null, (_, __) => _form!.OpenGuide()),
                new ToolStripMenuItem("기록 파일 열기", null, (_, __) => OpenLog()),
                new ToolStripSeparator(), new ToolStripMenuItem("끝내기", null, (_, __) => Quit())
            });
            _tray = new NotifyIcon { Icon = _waiting, ContextMenuStrip = menu, Visible = true };
            _tray.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) ShowWindow(); };

            _form = new MainForm(this);
            Link.Changed += () => _ui.BeginInvoke((Action)OnLink);
            SystemEvents.PowerModeChanged += OnPower;
            SystemEvents.SessionSwitch += OnSession;
            SystemEvents.DisplaySettingsChanged += OnDisplay;
            ThreadPool.RegisterWaitForSingleObject(show, (_, __) => _ui.BeginInvoke((Action)ShowWindow), null, Timeout.Infinite, false);

            if (AutoStart) AutoStart = true; // 파일을 옮겼으면 새 자리로 고쳐 둔다
            Refresh();
            _ = Link.StartAsync(Cfg.Pointer == Pointer.Basic);
            if (!Cfg.SetupDone) _form.OpenGuide();
            else if (!quiet) _form.Open(Page.Settings);
        }

        private void ShowWindow() { if (Cfg.SetupDone) _form.Open(Page.Settings); else _form.OpenGuide(); }

        private void OnLink()
        {
            if (!Link.Ready) _engine.ForceExit();
            else if (Link.HostId != Cfg.HostId) { Cfg.HostId = Link.PreferredId = Link.HostId; Cfg.Save(); }
            Refresh();
            _form.OnLinkChanged();
        }

        private void Refresh()
        {
            string text = Link.Ready ? Link.HostName + "에 연결됨"
                : Link.State == LinkState.BluetoothOff ? "PC 블루투스가 꺼져 있음"
                : Link.State == LinkState.Waiting || Link.State == LinkState.Starting ? "아이패드를 기다리는 중" : "블루투스를 쓸 수 없음";
            _status.Text = text;
            _hop.Text = _engine.OnPad ? "PC로 돌아오기" : "아이패드로 넘어가기";
            _hop.Enabled = Link.Ready;
            _keyboard.Enabled = Link.Ready && !Link.Basic;
            _tray.Icon = _engine.OnPad ? _active : Link.Ready ? _ready : _waiting;
            text = "PadHop · " + (_engine.OnPad ? "아이패드를 쓰는 중" : text);
            _tray.Text = text.Length > 63 ? text.Substring(0, 63) : text;
        }

        public void SaveSettings() { Cfg.Save(); _engine.Apply(Cfg); }
        /// <summary>이 PC에 남은 짝짓기 기록을 지우고 처음 상태로 기다린다.</summary>
        public async Task ForgetHostAsync()
        {
            await Link.ForgetAsync();
            Cfg.HostId = Link.PreferredId = "";
            Cfg.Save();
            await Link.StartAsync(Cfg.Pointer == Pointer.Basic);
        }

        public void Republish() => _ = Link.StartAsync(Cfg.Pointer == Pointer.Basic);

        /// <summary>창을 처음 닫을 때 어디로 갔는지 한 번 알려 준다.</summary>
        public void OnWindowHidden()
        {
            if (_hinted) return;
            _hinted = true;
            _tray.ShowBalloonTip(4000, "PadHop은 켜져 있어요", "작업표시줄 오른쪽의 PadHop 아이콘에서 설정을 열거나 끌 수 있어요.", ToolTipIcon.None);
        }

        /// <summary>아이패드에서 커서로 네모를 그린다.</summary>
        public Task DemoAsync()
        {
            bool absolute = Cfg.Pointer == Pointer.Absolute;
            return Task.Run(async () =>
            {
                var corners = new[] { (0.35, 0.3), (0.65, 0.3), (0.65, 0.7), (0.35, 0.7), (0.35, 0.3) };
                // 네 변을 두 바퀴. 컴퓨터가 느려도 3초에 끝나게 지난 시간으로 자리를 정한다.
                var clock = Stopwatch.StartNew();
                int sentX = 0, sentY = 0;
                for (double t = 0; t < 8;)
                {
                    t = Math.Min(8, clock.ElapsedMilliseconds / 375.0);
                    int c = (int)t % 4;
                    double part = t - (int)t;
                    double x = corners[c].Item1 + (corners[c + 1].Item1 - corners[c].Item1) * part, y = corners[c].Item2 + (corners[c + 1].Item2 - corners[c].Item2) * part;
                    if (absolute) _send.MoveTo((int)(x * 32767), (int)(y * 32767));
                    else
                    {
                        int px = (int)((x - corners[0].Item1) * 700), py = (int)((y - corners[0].Item2) * 500);
                        _send.MoveBy(px - sentX, py - sentY, 0);
                        sentX = px;
                        sentY = py;
                    }
                    await Task.Delay(10);
                }
                await Task.Delay(300);
            });
        }

        private void OnPower(object sender, PowerModeChangedEventArgs e)
        {
            if (e.Mode == PowerModes.Suspend) _engine.ForceExit();
            if (e.Mode != PowerModes.Resume) return;
            _engine.Rehook();
            Link.Recheck();
        }

        private void OnSession(object sender, SessionSwitchEventArgs e)
        {
            // 잠금 화면에서는 키를 떼는 신호가 오지 않는다.
            if (e.Reason == SessionSwitchReason.SessionLock) _engine.ForceExit();
            else if (e.Reason == SessionSwitchReason.SessionUnlock) _engine.Rehook();
        }

        private void OnDisplay(object sender, EventArgs e) => _ui.BeginInvoke((Action)(() => { _engine.ForceExit(); _engine.RefreshScreens(); }));

        public static void OpenBluetoothSettings() => Shell("ms-settings:bluetooth");
        public void OpenLog() => Shell("notepad.exe", "\"" + Log.FilePath + "\"");
        private static void Shell(string file, string args = "")
        {
            try { Process.Start(new ProcessStartInfo(file, args) { UseShellExecute = true }); } catch (Exception ex) { Log.Write("[열기] " + ex.Message); }
        }

        public static bool AutoStart
        {
            get { using (var k = Registry.CurrentUser.OpenSubKey(RunKey)) return k?.GetValue("PadHop") != null; }
            set
            {
                using (var k = Registry.CurrentUser.CreateSubKey(RunKey))
                    if (value) k.SetValue("PadHop", $"\"{Application.ExecutablePath}\" /quiet"); else k.DeleteValue("PadHop", false);
            }
        }

        private void Quit()
        {
            SystemEvents.PowerModeChanged -= OnPower;
            SystemEvents.SessionSwitch -= OnSession;
            SystemEvents.DisplaySettingsChanged -= OnDisplay;
            _tray.Visible = false;
            _engine.Dispose();
            _send.Dispose();
            Task.Run(Link.Stop).Wait(2000);
            Log.Write("=== 끝 ===");
            ExitThread();
        }

        /// <summary>앱 아이콘 + 상태 점. 주황: 기다림, 초록: 연결됨, 흰색 테두리 파랑: 아이패드를 쓰는 중.</summary>
        private Icon Dot(Color color)
        {
            using (var bmp = new Bitmap(32, 32))
            {
                using (var g = Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    bool active = color == Color.White;
                    using (var b = new SolidBrush(active ? Look.Accent : Color.FromArgb(0x33, 0x38, 0x44)))
                    using (var body = Look.Round(new RectangleF(1, 4, 30, 24), 6)) g.FillPath(b, body);
                    using (var b = new SolidBrush(color)) g.FillEllipse(b, 10, 10, 12, 12);
                }
                IntPtr h = bmp.GetHicon();
                try { return (Icon)Icon.FromHandle(h).Clone(); } finally { DestroyIcon(h); }
            }
        }

        [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr icon);
    }
}
