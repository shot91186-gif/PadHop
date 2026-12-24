using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace PadHop;

/// <summary>
/// 아이패드를 쓰는 동안 PC 커서를 투명한 12px 창 위에 세워 둔다. UI 스레드 전용.
/// 작업표시줄 미리보기를 막는 규칙:
///  1. SendInput으로 옮긴다. SetCursorPos는 이동 이벤트를 만들지 않아 작업표시줄이 커서가 떠난 줄 모른다.
///  2. 작업표시줄에서 이 창으로 곧장 옮기지 않는다. 그래도 모른다(12번 중 10번 떴다). 방금 지나온 그 위쪽 화면을 거친다.
///     그사이 들어온 마우스 신호는 거쳐 간 자리(Via)를 기준으로 올 수 있어 훅이 이 값을 함께 본다.
///  3. 천천히 지나와 이미 열린 미리보기는 1초쯤 남으므로 숨긴다.
/// </summary>
internal sealed class CursorPark : IDisposable
{
    /// <summary>훅이 그대로 통과시켜야 하는 합성 이동 표시("PADH").</summary>
    public static readonly IntPtr Tag = new(0x50414448);

    private readonly ShieldForm _shield = new();
    private readonly System.Windows.Forms.Timer _recheck = new() { Interval = 60 };
    private Func<bool> _stillParked = () => false;
    private Point _spot;
    private static long _via = ((long)-100000 << 32) | unchecked((uint)-100000);

    /// <summary>마지막으로 거쳐 간 자리. 훅 스레드도 읽는다.</summary>
    public static Point Via { get { long v = Volatile.Read(ref _via); return new((int)(v >> 32), (int)v); } }

    public CursorPark()
    {
        _ = _shield.Handle;
        // 작업표시줄이 첫 신호를 놓쳤을 때를 위한 1회 확인
        _recheck.Tick += (_, _) =>
        {
            _recheck.Stop();
            if (!_stillParked()) return;
            MoveCursor(_spot);
            HidePreviews();
        };
    }

    /// <summary>커서를 세워 두는 자리.</summary>
    public static Point SpotOn(Rectangle monitor) => new(monitor.Left + monitor.Width / 2, monitor.Top + Math.Min(420, monitor.Height / 4));

    public void Park(Rectangle monitor, Func<bool> stillParked)
    {
        _stillParked = stillParked;
        _spot = SpotOn(monitor);
        _shield.Location = new Point(_spot.X - 6, _spot.Y - 6);
        _shield.Show();
        _shield.Update();
        HidePreviews(); // 거쳐 가는 자리를 미리보기가 덮고 있지 않게 먼저 숨긴다
        if (AboveTaskbar(monitor.Height / 5) is { } via)
        {
            Volatile.Write(ref _via, ((long)via.X << 32) | (uint)via.Y);
            MoveCursor(via, _spot);
        }
        else MoveCursor(new Point(_spot.X + 1, _spot.Y), _spot);
        _recheck.Stop();
        _recheck.Start();
    }

    public void Release(int x, int y)
    {
        _recheck.Stop();
        _shield.Hide();
        MoveCursor(new Point(x, y));
    }

    /// <summary>여러 자리를 한 번에 보낸다. 사이에 실제 마우스 신호가 끼어들지 못한다.</summary>
    private static void MoveCursor(params Point[] path)
    {
        int vx = GetSystemMetrics(76), vy = GetSystemMetrics(77), vw = GetSystemMetrics(78), vh = GetSystemMetrics(79);
        var inp = new INPUT[path.Length];
        for (int i = 0; i < path.Length; i++)
        {
            inp[i].mi.dx = (int)Math.Round((path[i].X - vx) * 65535.0 / Math.Max(1, vw - 1));
            inp[i].mi.dy = (int)Math.Round((path[i].Y - vy) * 65535.0 / Math.Max(1, vh - 1));
            inp[i].mi.dwFlags = 0x0001 | 0x8000 | 0x4000 | 0x2000; // MOVE | ABSOLUTE | VIRTUALDESK | MOVE_NOCOALESCE
            inp[i].mi.dwExtraInfo = Tag;
        }
        if (SendInput((uint)inp.Length, inp, Marshal.SizeOf<INPUT>()) != inp.Length) SetCursorPos(path[path.Length - 1].X, path[path.Length - 1].Y);
    }

    /// <summary>커서가 작업표시줄 위에 있으면 그 위쪽 자리. 방금 지나온 곳이라 다른 창을 건드리지 않는다. 작업표시줄과 멀어야 훅이 두 자리를 헷갈리지 않는다.</summary>
    private static Point? AboveTaskbar(int gap)
    {
        if (!GetCursorPos(out var p)) return null;
        foreach (var cls in new[] { "Shell_TrayWnd", "Shell_SecondaryTrayWnd" })
            for (IntPtr bar = IntPtr.Zero; (bar = FindWindowEx(IntPtr.Zero, bar, cls, null)) != IntPtr.Zero;)
                if (IsWindowVisible(bar) && GetWindowRect(bar, out var r) && p.X >= r.Left && p.X < r.Right && p.Y >= r.Top && p.Y < r.Bottom)
                    return new Point(p.X, r.Top - gap);
        return null;
    }

    /// <summary>작업표시줄이 띄운 미리보기(Windows 11은 XAML 팝업)를 숨긴다. 다음에 올리면 다시 정상으로 뜬다.</summary>
    private static void HidePreviews()
    {
        IntPtr tray = FindWindow("Shell_TrayWnd", null);
        if (tray == IntPtr.Zero) return;
        GetWindowThreadProcessId(tray, out uint shell);
        for (IntPtr w = IntPtr.Zero; (w = FindWindowEx(IntPtr.Zero, w, "Xaml_WindowedPopupClass", null)) != IntPtr.Zero;)
        {
            GetWindowThreadProcessId(w, out uint pid);
            if (pid == shell && IsWindowVisible(w)) ShowWindowAsync(w, 0);
        }
    }

    public void Dispose()
    {
        _recheck.Dispose();
        _shield.Dispose();
    }

    private sealed class ShieldForm : Form
    {
        private readonly Cursor _blank;

        public ShieldForm()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            Bounds = new Rectangle(0, 0, 12, 12);
            TopMost = true;
            Opacity = 0.01;
            BackColor = Color.Black;
            using var bmp = new Bitmap(1, 1, PixelFormat.Format32bppArgb);
            bmp.SetPixel(0, 0, Color.Transparent);
            _blank = new Cursor(bmp.GetHicon());
            Cursor = _blank;
        }

        protected override bool ShowWithoutActivation => true;

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= 0x00000080 | 0x08000000 | 0x00000008; // TOOLWINDOW | NOACTIVATE | TOPMOST
                return cp;
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _blank.Dispose();
            base.Dispose(disposing);
        }
    }

    [StructLayout(LayoutKind.Sequential)] private struct MOUSEINPUT { public int dx; public int dy; public uint mouseData; public uint dwFlags; public uint time; public IntPtr dwExtraInfo; }
    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct INPUT { public uint type; public MOUSEINPUT mi; }

    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll", SetLastError = true)] private static extern uint SendInput(uint n, INPUT[] inputs, int size);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindow(string? cls, string? name);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string? cls, string? name);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hWnd, out RECT r);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out Point p);
    [DllImport("user32.dll")] private static extern bool ShowWindowAsync(IntPtr hWnd, int cmd);
}
