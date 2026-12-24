using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace PadHop
{
    /// <summary>
    /// PC와 아이패드 사이를 오가는 판단을 모두 맡는다. 스레드 셋이 서로 기다리지 않는다.
    ///  - 훅 스레드: 마우스·키보드를 가로채고 지금 어느 쪽인지 정한다. 블루투스나 창을 직접 건드리지 않는다.
    ///  - 보내기 스레드(Sender): 블루투스. 막혀도 여기만 멈춘다.
    ///  - UI 스레드: 세워 둔 커서(CursorPark), 트레이, 설정 창.
    /// </summary>
    internal sealed class Engine : IDisposable
    {
        private const int WM_KEYDOWN = 0x100, WM_KEYUP = 0x101, WM_SYSKEYDOWN = 0x104, WM_SYSKEYUP = 0x105;
        private const int WM_MOUSEMOVE = 0x200, WM_LBUTTONDOWN = 0x201, WM_LBUTTONUP = 0x202, WM_RBUTTONDOWN = 0x204, WM_RBUTTONUP = 0x205;
        private const int WM_MBUTTONDOWN = 0x207, WM_MBUTTONUP = 0x208, WM_MOUSEWHEEL = 0x20A, WM_XBUTTONDOWN = 0x20B, WM_XBUTTONUP = 0x20C, WM_MOUSEHWHEEL = 0x20E;
        private const uint WM_QUIT = 0x12, WM_TIMER = 0x113, CMD_TOGGLE = 0x8001, CMD_EXIT = 0x8002, CMD_REHOOK = 0x8003;

        private enum Owner : byte { None, Pc, Pad }

        /// <summary>자리를 어림으로만 아는 방식에서, 끝에 닿은 뒤 이만큼 더 밀어야 PC로 돌아온다.</summary>
        private const double RelativeReturnPush = 200;
        private const double AbsoluteReturnPush = 30;

        private readonly Peripheral _link;
        private readonly Sender _send;
        private readonly Control _ui;
        private readonly CursorPark _park;
        private readonly HookProc _mouseProc, _keyProc;
        private readonly Thread _thread;
        private readonly ManualResetEventSlim _started = new ManualResetEventSlim(false);
        private uint _threadId;

        // ---- 훅 스레드만 쓰는 상태 ----
        private IntPtr _mouseHook, _keyHook;
        private readonly Owner[] _keyOwner = new Owner[256];
        private readonly Owner[] _btnOwner = new Owner[5];
        private readonly List<byte> _keys = new List<byte>(8);
        private byte _mods, _buttons;
        private int _media;
        private bool _altTab;
        private POINT _last, _returnTo;
        private bool _returning;
        private double _x, _y, _remX, _remY, _push, _scale = 1;
        private int _enterPush, _wheelRem;
        private long _enterTick, _exitTick;
        private uint _lastHook, _lastRehook;
        private Rectangle _home; // 넘어올 때 있던 모니터
        private double _slowest;

        // ---- 여러 스레드가 읽는 상태 ----
        private volatile bool _onPad, _disposed;
        private volatile Rectangle[] _screens = new Rectangle[0];
        private volatile Settings _cfg;
        private Rectangle _primary;

        public bool OnPad => _onPad;
        /// <summary>넘어가고 돌아올 때 UI 스레드에서 부른다.</summary>
        public event Action? Switched;
        /// <summary>단축키로 넘어가려 했는데 이어진 아이패드가 없을 때 UI 스레드에서 부른다.</summary>
        public event Action? Refused;

        public Engine(Peripheral link, Sender send, Control ui, Settings cfg)
        {
            _link = link;
            _send = send;
            _ui = ui;
            _cfg = cfg;
            RefreshScreens();
            _park = new CursorPark();
            _mouseProc = MouseHook;
            _keyProc = KeyHook;
            _send.Stuck += ForceExit;

            // 처음 넘어갈 때 준비하느라 멈칫하지 않게 미리 컴파일해 둔다.
            const BindingFlags all = BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            foreach (var type in new[] { typeof(Engine), typeof(Sender), typeof(KeyMap), typeof(CursorPark), typeof(Peripheral) })
                foreach (var m in type.GetMethods(all))
                    if (!m.IsAbstract && !m.ContainsGenericParameters && m.GetMethodBody() != null && !m.Name.EndsWith("11"))
                        try { RuntimeHelpers.PrepareMethod(m.MethodHandle); } catch { }

            _thread = new Thread(Run) { IsBackground = true, Name = "PadHop-Hook", Priority = ThreadPriority.Highest };
            _thread.Start();
            _started.Wait(5000);
        }

        /// <summary>UI 스레드에서 부른다.</summary>
        public void Apply(Settings cfg) { ForceExit(); _cfg = cfg; }
        public void RefreshScreens()
        {
            _primary = (Screen.PrimaryScreen ?? Screen.AllScreens[0]).Bounds;
            _screens = Screen.AllScreens.Select(s => s.Bounds).ToArray();
        }

        public void Toggle() => Post(CMD_TOGGLE);
        public void ForceExit() => Post(CMD_EXIT);
        public void Rehook() => Post(CMD_REHOOK);
        private void Post(uint msg) { if (_threadId != 0) PostThreadMessage(_threadId, msg, IntPtr.Zero, IntPtr.Zero); }

        // ------------------------------------------------------------------ 훅 스레드

        private static long Now => Stopwatch.GetTimestamp() * 1000 / Stopwatch.Frequency;

        private void Run()
        {
            _threadId = GetCurrentThreadId();
            Hook();
            SetTimer(IntPtr.Zero, IntPtr.Zero, 1000, IntPtr.Zero);
            _started.Set();
            while (GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
                try
                {
                    switch (msg.message)
                    {
                        case CMD_TOGGLE: if (_onPad) Exit("메뉴"); else Enter(null, default); break;
                        case CMD_EXIT:
                            Exit("강제");
                            Array.Clear(_keyOwner, 0, 256);
                            Array.Clear(_btnOwner, 0, 5);
                            break;
                        case CMD_REHOOK: Hook(); break;
                        case WM_TIMER: Check(); break;
                    }
                }
                catch (Exception ex) { Log.Write("[훅] " + ex); }
            Unhook();
        }

        private void Hook()
        {
            Unhook();
            var mod = GetModuleHandle(null);
            _mouseHook = SetWindowsHookEx(14, _mouseProc, mod, 0);
            _keyHook = SetWindowsHookEx(13, _keyProc, mod, 0);
            _lastHook = (uint)Environment.TickCount;
            GetCursorPos(out _last);
            if (_mouseHook == IntPtr.Zero || _keyHook == IntPtr.Zero) Log.Write("[훅] 걸지 못했습니다 " + Marshal.GetLastWin32Error());
        }

        private void Unhook()
        {
            if (_mouseHook != IntPtr.Zero) UnhookWindowsHookEx(_mouseHook);
            if (_keyHook != IntPtr.Zero) UnhookWindowsHookEx(_keyHook);
            _mouseHook = _keyHook = IntPtr.Zero;
        }

        /// <summary>1초마다. 연결이 끊겼으면 돌아오고, 윈도우가 훅을 말없이 떼어 냈으면 다시 건다.</summary>
        private void Check()
        {
            if (_onPad && !_link.Ready) Exit("연결 끊김");
            var li = new LASTINPUTINFO { cbSize = 8 };
            if (!GetLastInputInfo(ref li) || (int)(li.dwTime - _lastHook) <= 2000 || li.dwTime == _lastRehook) return;
            _lastRehook = li.dwTime;
            Hook();
        }

        private bool Vertical => _cfg.Side == Side.Top || _cfg.Side == Side.Bottom;

        /// <summary>mon의 넘어가는 쪽 끝에서 바깥으로 벗어난 거리.</summary>
        private int Over(Rectangle mon, POINT p)
        {
            switch (_cfg.Side)
            {
                case Side.Left: return mon.Left - p.x;
                case Side.Top: return mon.Top - p.y;
                case Side.Bottom: return p.y - (mon.Bottom - 1);
                default: return p.x - (mon.Right - 1);
            }
        }

        /// <summary>그 끝 너머에 다른 모니터가 있으면 원래대로 모니터끼리 넘어가게 둔다.</summary>
        private bool HasNeighbor(Rectangle mon, POINT p)
        {
            int x = p.x, y = p.y;
            switch (_cfg.Side)
            {
                case Side.Left: x = mon.Left - 2; break;
                case Side.Top: y = mon.Top - 2; break;
                case Side.Bottom: y = mon.Bottom + 1; break;
                default: x = mon.Right + 1; break;
            }
            return Array.Exists(_screens, s => s.Contains(x, y));
        }

        private void Enter(POINT? at, Rectangle mon)
        {
            if (_onPad) return;
            if (!_link.Ready)
            {
                if (!at.HasValue) _ui.BeginInvoke((Action)(() => Refused?.Invoke()));
                return;
            }
            POINT p;
            if (at.HasValue) p = at.Value;
            else
            {
                GetCursorPos(out p);
                mon = Array.Find(_screens, s => s.Contains(p.x, p.y));
                if (mon.IsEmpty) mon = _primary;
            }
            _home = mon;
            var size = _cfg.Screen;
            double along = Vertical ? (p.x - mon.Left) / (double)mon.Width : (p.y - mon.Top) / (double)mon.Height;
            along = Math.Max(0.02, Math.Min(0.98, along));
            bool shortcut = !at.HasValue;
            const double inset = 4;
            switch (_cfg.Side)
            {
                case Side.Left: _x = size.Width - inset; _y = along * size.Height; break;
                case Side.Top: _x = along * size.Width; _y = size.Height - inset; break;
                case Side.Bottom: _x = along * size.Width; _y = inset; break;
                default: _x = inset; _y = along * size.Height; break;
            }
            if (shortcut) { _x = size.Width / 2.0; _y = size.Height / 2.0; }

            // PC 화면에서 손이 움직인 거리와 아이패드 화면에서 커서가 움직인 거리가 같아지게 맞춘다.
            _scale = _cfg.Speed * _cfg.PointsPerInch / PixelsPerInch(mon);
            _remX = _remY = _push = _slowest = 0;
            _wheelRem = 0;
            _mods = _buttons = 0;
            _keys.Clear();
            _altTab = false;
            _enterTick = Now;
            _send.Clear();
            _send.ReleaseAll(!_link.Basic);
            if (_cfg.Pointer == Pointer.Absolute) SendPlace();
            _onPad = true;
            _ui.BeginInvoke((Action)(() =>
            {
                if (!_onPad || _disposed) return;
                _park.Park(_primary, () => _onPad);
                Switched?.Invoke();
            }));
        }

        private void Exit(string why)
        {
            if (!_onPad) return;
            _onPad = false;
            _exitTick = Now;
            _enterPush = 0;
            _mods = _buttons = 0;
            _keys.Clear();
            _send.ReleaseAll(!_link.Basic);

            var size = _cfg.Screen;
            var mon = Array.IndexOf(_screens, _home) >= 0 ? _home : _primary;
            double along = Vertical ? _x / size.Width : _y / size.Height;
            int x = mon.Left + (int)(along * mon.Width), y = mon.Top + (int)(along * mon.Height);
            switch (_cfg.Side)
            {
                case Side.Left: x = mon.Left + 40; break;
                case Side.Top: y = mon.Top + 40; break;
                case Side.Bottom: y = mon.Bottom - 60; break;
                default: x = mon.Right - 40; break;
            }
            x = Math.Max(mon.Left + 20, Math.Min(mon.Right - 20, x));
            y = Math.Max(mon.Top + 20, Math.Min(mon.Bottom - 20, y));
            _returnTo = new POINT { x = x, y = y };
            _returning = true;
            Log.Write($"[전환] {why}, 아이패드 {(_exitTick - _enterTick) / 1000.0:F1}초, 가장 느린 처리 {_slowest:F2}ms");
            _ui.BeginInvoke((Action)(() =>
            {
                if (_onPad || _disposed) return;
                _park.Release(x, y);
                Switched?.Invoke();
            }));
        }

        private POINT PadPlace()
        {
            var size = _cfg.Screen;
            return new POINT { x = (int)Math.Round(_x / (size.Width - 1) * 32767), y = (int)Math.Round(_y / (size.Height - 1) * 32767) };
        }

        private void SendPlace()
        {
            var at = PadPlace();
            _send.MoveTo(at.x, at.y);
        }

        private IntPtr MouseHook(int code, IntPtr wParam, IntPtr lParam)
        {
            bool swallow = false;
            long t0 = Stopwatch.GetTimestamp();
            if (code >= 0)
            {
                _lastHook = (uint)Environment.TickCount;
                try
                {
                    var info = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
                    if (info.dwExtraInfo != CursorPark.Tag) swallow = OnMouse((int)wParam, info);
                }
                catch (Exception ex) { Log.Write("[마우스] " + ex.Message); }
            }
            double ms = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
            if (ms > _slowest) _slowest = ms;
            return swallow ? (IntPtr)1 : CallNextHookEx(IntPtr.Zero, code, wParam, lParam);
        }

        private bool OnMouse(int msg, MSLLHOOKSTRUCT info)
        {
            switch (msg)
            {
                case WM_MOUSEMOVE: return _onPad ? MoveOnPad(info.pt) : MoveOnPc(info.pt);
                case WM_LBUTTONDOWN: return Button(0, true);
                case WM_LBUTTONUP: return Button(0, false);
                case WM_RBUTTONDOWN: return Button(1, true);
                case WM_RBUTTONUP: return Button(1, false);
                case WM_MBUTTONDOWN: return Button(2, true);
                case WM_MBUTTONUP: return Button(2, false);
                case WM_XBUTTONDOWN:
                case WM_XBUTTONUP: return Button((info.mouseData >> 16) == 1 ? 3 : 4, msg == WM_XBUTTONDOWN);
                case WM_MOUSEHWHEEL: return _onPad;
                case WM_MOUSEWHEEL:
                    if (!_onPad) return false;
                    int delta = (short)(info.mouseData >> 16);
                    if (Math.Sign(delta) != Math.Sign(_wheelRem)) _wheelRem = 0;
                    _wheelRem += delta;
                    int notches = _wheelRem / 120;
                    _wheelRem -= notches * 120;
                    if (notches != 0) _send.Wheel(_buttons, notches * _cfg.ScrollStep * (_cfg.WindowsScroll ? -1 : 1));
                    return true;
            }
            return false;
        }

        private bool MoveOnPc(POINT pt)
        {
            if (_returning)
            {
                // 커서를 옮기는 중에 끼어든 옛 자리 기준 이동을 통과시키면 커서가 되돌아간다.
                bool arrived = Math.Abs(pt.x - _returnTo.x) + Math.Abs(pt.y - _returnTo.y) < 400;
                if (!arrived && Now - _exitTick < 300) return true;
                _returning = false;
            }
            GetCursorPos(out _last);
            if (!_cfg.EdgeEnabled || !_cfg.SetupDone || !_link.Ready) return false; // 안내를 마치기 전에는 화면 끝에서 넘어가지 않는다
            var at = _last;
            var mon = Array.Find(_screens, s => s.Contains(at.x, at.y));
            if (mon.IsEmpty) return false;
            int over = Over(mon, pt);
            if (over < 0 || HasNeighbor(mon, at)) { _enterPush = 0; return false; }
            // 끌기 도중에 넘기면 PC에 단추가 눌린 채 남는다. 게임이 커서를 가두거나 숨긴 동안에도 넘기지 않는다.
            if ((over > 0 && CursorTaken()) || AnyPcButton() || Now - _exitTick < 150) return false;
            _enterPush = over > 0 ? _enterPush + over : Math.Max(0, _enterPush - 1);
            if (_enterPush < _cfg.Push) return false;
            _enterPush = 0;
            Enter(new POINT { x = Math.Max(mon.Left, Math.Min(mon.Right - 1, pt.x)), y = Math.Max(mon.Top, Math.Min(mon.Bottom - 1, pt.y)) }, mon);
            return _onPad;
        }

        private bool MoveOnPad(POINT pt)
        {
            // 훅이 주는 좌표는 '직전 커서 + 이동량'이다. 커서를 세워 두는 순간에는 직전 자리가 넷 중 무엇인지
            // 섞여 들어오므로, 가장 가까운 것을 기준으로 이동량을 구해 커서가 튀지 않게 한다.
            GetCursorPos(out var cur);
            var spot = CursorPark.SpotOn(_primary);
            var via = CursorPark.Via;
            int dx = pt.x - cur.x, dy = pt.y - cur.y;
            var from = cur;
            void Try(int x, int y)
            {
                if (Math.Abs(pt.x - x) + Math.Abs(pt.y - y) >= Math.Abs(dx) + Math.Abs(dy)) return;
                dx = pt.x - x;
                dy = pt.y - y;
                from = new POINT { x = x, y = y };
            }
            Try(_last.x, _last.y);
            Try(spot.X, spot.Y);
            if (!(from.x == _last.x && from.y == _last.y)) _last = from;
            Try(via.X, via.Y);
            if (dx == 0 && dy == 0) return true;

            var size = _cfg.Screen;
            bool absolute = _cfg.Pointer == Pointer.Absolute;
            double mx = dx * (absolute ? _scale : _cfg.Speed), my = dy * (absolute ? _scale : _cfg.Speed);
            double wantX = _x + mx, wantY = _y + my;
            _x = Math.Max(0, Math.Min(size.Width - 1, wantX));
            _y = Math.Max(0, Math.Min(size.Height - 1, wantY));

            // 아이패드는 절대 위치 쪽의 단추를 무시한다. 그래서 끄는 동안은 상대 마우스로 움직인다.
            if (absolute && _buttons == 0) SendPlace();
            else
            {
                _remX += mx;
                _remY += my;
                int cx = (int)_remX, cy = (int)_remY;
                _remX -= cx;
                _remY -= cy;
                if (cx != 0 || cy != 0) _send.MoveBy(cx, cy, _buttons);
            }

            if (_buttons != 0 || Now - _enterTick < 120) { _push = 0; return true; }
            double back, edge;
            switch (_cfg.Side)
            {
                case Side.Left: back = wantX - (size.Width - 1); edge = size.Width - 1 - _x; break;
                case Side.Top: back = wantY - (size.Height - 1); edge = size.Height - 1 - _y; break;
                case Side.Bottom: back = -wantY; edge = _y; break;
                default: back = -wantX; edge = _x; break;
            }
            if (back > 0) _push += back;
            else if (edge > 0) _push = 0;
            if (_push >= (absolute ? AbsoluteReturnPush : RelativeReturnPush)) Exit("화면 끝");
            return true;
        }

        /// <summary>전체 화면 게임처럼 다른 프로그램이 커서를 가두거나 숨겼는지.</summary>
        private static bool CursorTaken()
        {
            var ci = new CURSORINFO { cbSize = Marshal.SizeOf<CURSORINFO>() };
            if (GetCursorInfo(ref ci) && ci.flags == 0) return true;
            return GetClipCursor(out var r) && (r.right - r.left < GetSystemMetrics(78) || r.bottom - r.top < GetSystemMetrics(79));
        }

        private bool AnyPcButton()
        {
            for (int i = 0; i < 5; i++)
            {
                if (_btnOwner[i] != Owner.Pc) continue;
                if (IsDown(i < 2 ? i + 1 : i + 2)) return true;
                _btnOwner[i] = Owner.None; // 보안 화면 등에서 뗀 신호를 놓친 경우
            }
            return false;
        }

        /// <summary>누른 쪽(PC·아이패드)이 뗀 신호도 받는다. 그래야 넘어가는 사이에 눌린 채 남지 않는다.</summary>
        private bool Button(int i, bool down)
        {
            if (down) _btnOwner[i] = _onPad ? Owner.Pad : Owner.Pc;
            var owner = _btnOwner[i];
            if (!down) _btnOwner[i] = Owner.None;
            if (owner == Owner.Pc || (owner == Owner.None && !_onPad)) return false;
            if (!_onPad) return true;
            if (i >= 3)
            {
                if (down) Tap(KeyMap.LGui, i == 3 ? (byte)0x2F : (byte)0x30); // 옆 단추 → Cmd+[ , Cmd+] (뒤로·앞으로)
                return true;
            }
            byte bit = (byte)(1 << i);
            _buttons = down ? (byte)(_buttons | bit) : (byte)(_buttons & ~bit);
            _remX = _remY = 0;
            if (_cfg.Pointer == Pointer.Absolute) { var at = PadPlace(); _send.Buttons(_buttons, at.x, at.y); }
            else _send.Buttons(_buttons);
            return true;
        }

        private IntPtr KeyHook(int code, IntPtr wParam, IntPtr lParam)
        {
            bool swallow = false;
            if (code >= 0)
            {
                _lastHook = (uint)Environment.TickCount;
                try
                {
                    int msg = (int)wParam;
                    var info = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
                    if (msg == WM_KEYDOWN || msg == WM_SYSKEYDOWN) swallow = OnKey(info, true);
                    else if (msg == WM_KEYUP || msg == WM_SYSKEYUP) swallow = OnKey(info, false);
                }
                catch (Exception ex) { Log.Write("[키] " + ex.Message); }
            }
            return swallow ? (IntPtr)1 : CallNextHookEx(IntPtr.Zero, code, wParam, lParam);
        }

        private bool OnKey(KBDLLHOOKSTRUCT info, bool down)
        {
            int vk = (int)(info.vkCode & 0xFF);
            var owner = _keyOwner[vk];
            if (!down)
            {
                _keyOwner[vk] = Owner.None;
                if (owner == Owner.Pc || (owner == Owner.None && !_onPad)) return false;
                if (_onPad) Key(info, false);
                return true;
            }
            if (owner == Owner.Pc && _onPad && !IsDown(vk)) owner = Owner.None; // 뗀 신호를 놓친 키
            if (owner == Owner.None)
            {
                if (Held(0xA2, 0xA3, 0x11) && Held(0xA4, 0xA5, 0x12) && (vk == 0x53 || (vk == 0x08 && _onPad)))
                {
                    _keyOwner[vk] = Owner.Pad; // Ctrl+Alt+S: 떼는 신호까지 삼킨다
                    if (_onPad) Exit("단축키"); else Enter(null, default);
                    return true;
                }
                owner = _onPad ? Owner.Pad : Owner.Pc;
                _keyOwner[vk] = owner;
            }
            if (owner == Owner.Pc) return _onPad; // PC에서 누른 채 넘어온 키의 반복 입력은 버린다
            if (_onPad) Key(info, true);
            return true;
        }

        private bool Held(int left, int right, int any) => _keyOwner[left] != Owner.None || _keyOwner[right] != Owner.None || IsDown(any);
        private static bool IsDown(int vk) => (GetAsyncKeyState(vk) & 0x8000) != 0;

        private void Tap(byte mods, byte key)
        {
            _send.Keys(mods, _keys);
            _send.Keys(mods, new[] { key });
            _send.Keys(mods, _keys);
            _send.Keys(Mods, _keys);
        }

        /// <summary>윈도우 손버릇 그대로 쓰게 바꾼 보조 키. Ctrl→Command, Win→Control, Alt→Option.</summary>
        private byte Mods
        {
            get
            {
                int m = _mods;
                if (_cfg.CtrlIsCmd) m = (m & 0x66) | ((m & 0x11) << 3) | ((m & 0x88) >> 3);
                if (_altTab) m = (m & ~(KeyMap.LAlt | KeyMap.RAlt)) | KeyMap.LGui;
                return (byte)m;
            }
        }

        private void Key(KBDLLHOOKSTRUCT info, bool down)
        {
            int key = KeyMap.Map((int)info.vkCode, (int)info.scanCode, (info.flags & 1) != 0);
            if (key < 0) return;
            if (key == KeyMap.Lang)
            {
                if (!down) return;
                if (_cfg.LangKey == LangKey.Globe && !_link.Basic) { _send.Consumer(0x29D); _send.Consumer(0); }
                else if (_cfg.LangKey == LangKey.CapsLock) Tap(0, 0x39);
                else Tap(KeyMap.LCtrl, 0x2C);
                return;
            }
            if (key >= KeyMap.Media)
            {
                int usage = key & 0xFFFF;
                if (_link.Basic) return;
                if (down) { if (_media != usage) _send.Consumer(_media = usage); }
                else if (_media == usage) _send.Consumer(_media = 0);
                return;
            }
            if (key >= 0xE0)
            {
                byte bit = (byte)(1 << (key - 0xE0));
                byte next = down ? (byte)(_mods | bit) : (byte)(_mods & ~bit);
                if (next == _mods) return;
                _mods = next;
                if ((_mods & (KeyMap.LAlt | KeyMap.RAlt)) == 0) _altTab = false;
            }
            else if (!down) { if (!_keys.Remove((byte)key)) return; }
            else if (_keys.Contains((byte)key)) return; // 길게 누름 반복은 아이패드가 스스로 만든다
            else if (_keys.Count < 6)
            {
                // Alt+Tab은 아이패드의 앱 바꾸기(Command+Tab)로
                if (key == 0x2B && (_mods & (KeyMap.LAlt | KeyMap.RAlt)) != 0) _altTab = true;
                _keys.Add((byte)key);
            }
            _send.Keys(Mods, _keys);
        }

        /// <summary>모니터가 알려 준 실제 크기로 1인치당 픽셀을 구한다. 엉뚱한 값이면 흔한 모니터로 본다.</summary>
        private static double PixelsPerInch(Rectangle mon)
        {
            try
            {
                var screen = Array.Find(Screen.AllScreens, s => s.Bounds == mon);
                IntPtr dc = CreateDC("DISPLAY", screen?.DeviceName, null, IntPtr.Zero);
                int mm = GetDeviceCaps(dc, 4);
                DeleteDC(dc);
                double ppi = mm > 0 ? mon.Width / (mm / 25.4) : 0;
                if (ppi >= 50 && ppi <= 400) return ppi;
            }
            catch { }
            return 96;
        }

        public void Dispose()
        {
            Post(CMD_EXIT);
            Post(WM_QUIT);
            _thread.Join(1000);
            _disposed = true;
            _park.Dispose();
        }

        // ------------------------------------------------------------------ Win32

        private delegate IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam);
        [StructLayout(LayoutKind.Sequential)] private struct POINT { public int x, y; }
        [StructLayout(LayoutKind.Sequential)] private struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam, lParam; public uint time; public POINT pt; }
        [StructLayout(LayoutKind.Sequential)] private struct LASTINPUTINFO { public uint cbSize, dwTime; }
        [StructLayout(LayoutKind.Sequential)] private struct MSLLHOOKSTRUCT { public POINT pt; public uint mouseData, flags, time; public IntPtr dwExtraInfo; }
        [StructLayout(LayoutKind.Sequential)] private struct KBDLLHOOKSTRUCT { public uint vkCode, scanCode, flags, time; public IntPtr dwExtraInfo; }

        [StructLayout(LayoutKind.Sequential)] private struct RECT { public int left, top, right, bottom; }
        [StructLayout(LayoutKind.Sequential)] private struct CURSORINFO { public int cbSize, flags; public IntPtr cursor; public POINT pt; }

        [DllImport("user32.dll")] private static extern bool GetCursorInfo(ref CURSORINFO info);
        [DllImport("user32.dll")] private static extern bool GetClipCursor(out RECT r);
        [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
        [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr SetWindowsHookEx(int id, HookProc proc, IntPtr mod, uint thread);
        [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(IntPtr hook);
        [DllImport("user32.dll")] private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string? name);
        [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
        [DllImport("user32.dll")] private static extern int GetMessage(out MSG msg, IntPtr hWnd, uint min, uint max);
        [DllImport("user32.dll")] private static extern bool PostThreadMessage(uint thread, uint msg, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")] private static extern IntPtr SetTimer(IntPtr hWnd, IntPtr id, uint ms, IntPtr proc);
        [DllImport("user32.dll")] private static extern bool GetLastInputInfo(ref LASTINPUTINFO info);
        [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT p);
        [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int vk);
        [DllImport("gdi32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr CreateDC(string driver, string? device, string? output, IntPtr mode);
        [DllImport("gdi32.dll")] private static extern int GetDeviceCaps(IntPtr dc, int index);
        [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);
    }
}
