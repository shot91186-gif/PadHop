using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace PadHop
{
    /// <summary>
    /// 블루투스로 보내는 일만 하는 스레드. 무선이 막혀도 마우스 훅은 기다리지 않는다.
    /// 이동은 최신 자리로 합쳐서 보내고, 키와 클릭은 하나도 빠뜨리지 않고 순서대로 보낸다.
    /// </summary>
    internal sealed class Sender : IDisposable
    {
        private enum Kind { Absolute, Relative, Packet }
        private sealed class Item { public Kind Kind; public Report Report; public byte[] Data = new byte[0]; public int X, Y; public byte Buttons; }

        /// <summary>누르자마자 떼면 아이패드가 클릭으로 치지 않을 수 있어 이만큼은 눌러 둔다.</summary>
        private const int MinClickMs = 60;
        private const int MaxQueue = 400;

        private readonly Peripheral _link;
        private readonly LinkedList<Item> _queue = new LinkedList<Item>();
        private readonly AutoResetEvent _wake = new AutoResetEvent(false);
        private readonly Thread _thread;
        private readonly IntPtr _timer;
        private volatile bool _closing;
        private long _lastMove, _lastPress;
        private byte _sentButtons;

        /// <summary>보내기가 연달아 실패할 때 한 번 부른다(보내기 스레드).</summary>
        public event Action? Stuck;

        public Sender(Peripheral link)
        {
            _link = link;
            _timer = CreateWaitableTimerEx(IntPtr.Zero, null, 2, 0x1F0003); // 고해상도 타이머(윈도우 10 1803부터)
            _thread = new Thread(Run) { IsBackground = true, Name = "PadHop-Send", Priority = ThreadPriority.AboveNormal };
            _thread.Start();
        }

        /// <summary>0~32767 자리로 옮긴다.</summary>
        public void MoveTo(int x, int y) => Add(new Item { Kind = Kind.Absolute, X = x, Y = y });
        public void MoveBy(int dx, int dy, byte buttons) => Add(new Item { Kind = Kind.Relative, X = dx, Y = dy, Buttons = buttons });
        public void Buttons(byte buttons) => Add(new Item { Kind = Kind.Packet, Report = Report.Mouse, Data = Mouse(buttons, 0, 0, 0), Buttons = buttons });
        public void Wheel(byte buttons, int notches) => Add(new Item { Kind = Kind.Packet, Report = Report.Mouse, Data = Mouse(buttons, 0, 0, notches), Buttons = buttons });
        public void Consumer(int usage) => Add(new Item { Kind = Kind.Packet, Report = Report.Consumer, Data = new[] { (byte)usage, (byte)(usage >> 8) } });

        public void Keys(byte mods, IList<byte> keys)
        {
            var data = new byte[8];
            data[0] = mods;
            for (int i = 0; i < keys.Count && i < 6; i++) data[2 + i] = keys[i];
            Add(new Item { Kind = Kind.Packet, Report = Report.Keyboard, Data = data });
        }

        /// <summary>넘어가고 돌아올 때 부른다. 아이패드에 눌린 채 남는 것이 없게 모두 뗀다.</summary>
        public void ReleaseAll(bool consumer)
        {
            Keys(0, new byte[0]);
            Buttons(0);
            if (consumer) Consumer(0);
        }

        public void Clear() { lock (_queue) _queue.Clear(); }

        private byte[] Mouse(byte buttons, int dx, int dy, int wheel)
        {
            byte b = (byte)(buttons & 7), w = (byte)(sbyte)Math.Max(-127, Math.Min(127, wheel));
            return _link.Basic
                ? new[] { b, (byte)dx, (byte)(dx >> 8), (byte)dy, (byte)(dy >> 8), w }
                : new[] { b, (byte)(sbyte)dx, (byte)(sbyte)dy, w };
        }

        private void Add(Item item)
        {
            lock (_queue)
            {
                var last = _queue.Last?.Value;
                if (last != null && last.Kind == item.Kind && item.Kind != Kind.Packet && last.Buttons == item.Buttons)
                {
                    if (item.Kind == Kind.Absolute) { last.X = item.X; last.Y = item.Y; }
                    else { last.X += item.X; last.Y += item.Y; }
                }
                else if (_queue.Count < MaxQueue) _queue.AddLast(item);
            }
            _wake.Set();
        }

        private static long Now => Stopwatch.GetTimestamp() * 1000 / Stopwatch.Frequency;

        private void Run()
        {
            int failures = 0;
            while (!_closing)
            {
                Item? item = null;
                int wait = 0;
                lock (_queue)
                {
                    var first = _queue.First;
                    if (first != null)
                    {
                        // 이동은 무선이 실어 나르는 간격에 맞춘다. 더 자주 보내면 밀려서 오히려 늦어진다.
                        // 뒤에 키나 클릭이 기다리면 바로 보낸다.
                        if (first.Value.Kind != Kind.Packet && first.Next == null)
                            wait = (int)(_lastMove + Math.Max(8, Math.Min(50, _link.IntervalMs == 0 ? 12 : _link.IntervalMs)) - Now);
                        if (wait <= 0) { item = first.Value; _queue.RemoveFirst(); }
                    }
                }
                if (item == null)
                {
                    if (wait > 0) Pause(wait, true); else _wake.WaitOne();
                    continue;
                }

                bool ok = SendItem(item);
                if (ok) { failures = 0; continue; }
                if (++failures == 3 && !_closing)
                {
                    Log.Write("[보내기] 연달아 실패 → PC로 돌아옵니다");
                    Clear();
                    Stuck?.Invoke();
                }
            }
        }

        private bool SendItem(Item item)
        {
            if (item.Kind == Kind.Absolute)
            {
                _lastMove = Now;
                return _link.Send(Report.Absolute, new[] { (byte)0, (byte)item.X, (byte)(item.X >> 8), (byte)item.Y, (byte)(item.Y >> 8) });
            }
            if (item.Kind == Kind.Relative)
            {
                int max = _link.Basic ? 32767 : 127;
                while (item.X != 0 || item.Y != 0)
                {
                    // 한 번에 못 싣는 큰 움직임은 방향을 지키며 나눠 보낸다.
                    int steps = (Math.Max(Math.Abs(item.X), Math.Abs(item.Y)) + max - 1) / max;
                    int dx = item.X / steps, dy = item.Y / steps;
                    item.X -= dx;
                    item.Y -= dy;
                    _lastMove = Now;
                    if (!_link.Send(Report.Mouse, Mouse(item.Buttons, dx, dy, 0))) return false;
                }
                return true;
            }
            if (item.Report == Report.Mouse)
            {
                if ((item.Buttons & ~_sentButtons) != 0) _lastPress = Now;
                else if ((_sentButtons & ~item.Buttons) != 0)
                {
                    int left = (int)(_lastPress + MinClickMs - Now);
                    if (left > 0) Pause(left, false);
                }
                _sentButtons = item.Buttons;
            }
            return _link.Send(item.Report, item.Data) || (item.Report == Report.Consumer && _link.Basic);
        }

        /// <summary>윈도우 기본 대기는 최대 15ms까지 늦어진다. 고해상도 타이머로 제때 깬다.</summary>
        private void Pause(int ms, bool wakeable)
        {
            long due = -ms * 10000L;
            if (_timer == IntPtr.Zero || !SetWaitableTimer(_timer, ref due, 0, IntPtr.Zero, IntPtr.Zero, false)) { Thread.Sleep(ms); return; }
            var handles = new[] { _timer, _wake.SafeWaitHandle.DangerousGetHandle() };
            WaitForMultipleObjects(wakeable ? 2u : 1u, handles, false, 1000);
        }

        public void Dispose()
        {
            // 떼는 신호가 나갈 시간을 준다.
            for (int i = 0; i < 20; i++) { lock (_queue) if (_queue.Count == 0) break; Thread.Sleep(10); }
            _closing = true;
            _wake.Set();
            _thread.Join(1200);
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr CreateWaitableTimerEx(IntPtr attributes, string? name, uint flags, uint access);
        [DllImport("kernel32.dll")] private static extern bool SetWaitableTimer(IntPtr timer, ref long due, int period, IntPtr routine, IntPtr arg, bool resume);
        [DllImport("kernel32.dll")] private static extern uint WaitForMultipleObjects(uint count, IntPtr[] handles, bool all, uint ms);
    }
}
