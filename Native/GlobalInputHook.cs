using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using QuickLensTranslator.Models;

namespace QuickLensTranslator.Native;

internal sealed class GlobalInputHook : IDisposable
{
    private readonly Win32Interop.LowLevelHookProc _keyboardProc;
    private readonly Win32Interop.LowLevelHookProc _mouseProc;
    private IntPtr _keyboardHookId = IntPtr.Zero;
    private IntPtr _mouseHookId = IntPtr.Zero;

    private readonly System.Threading.Timer _hoverTimer;
    private readonly object _stateLock = new();

    private TriggerKeyOption _triggerKey = TriggerKeyOption.Alt;
    private int _hoverDelayMs = 260;
    private bool _autoTranslateOnMouseSelect;

    private bool _triggerDown;
    private long _triggerDownTick;
    private bool _otherKeyPressedWhileTriggerDown;
    private bool _hoverFiredDuringCurrentHold;
    private Point _lastHoverTriggerPoint;
    private Point _hoverAnchorPoint;
    private long _hoverAnchorTick;

    private bool _isBoxSelecting;
    private Point _boxStartPx;

    private bool _normalDragActive;
    private Point _normalDragStartPx;
    private long _lastClickUpTick;
    private Point _lastClickUpPx;
    private Rectangle? _recentSelectionRectPx;
    private long _recentSelectionTick;

    public Func<Point, bool>? IsPointInsideBubble { get; set; }
    public Func<bool>? IsBubbleVisible { get; set; }

    public event Action<Point, Rectangle?>? HoverTriggerRequested;
    public event Action<Point, Rectangle?>? TapTriggerRequested;
    public event Action<Rectangle>? DirectSelectionRequested;
    public event Action<Point>? BoxSelectionStarted;
    public event Action<Rectangle>? BoxSelectionUpdated;
    public event Action<Rectangle>? BoxSelectionCompleted;
    public event Action? BoxSelectionCancelled;
    public event Action<Point>? MouseDownAnywhere;
    public event Action? EscapePressed;
    public event Action? SpeakShortcutPressed;

    public GlobalInputHook()
    {
        _keyboardProc = KeyboardHookCallback;
        _mouseProc = MouseHookCallback;
        _hoverTimer = new System.Threading.Timer(OnHoverTimerTick, null, Timeout.Infinite, Timeout.Infinite);
    }

    public void UpdateSettings(AppSettings settings)
    {
        lock (_stateLock)
        {
            _triggerKey = settings.TriggerKey;
            _hoverDelayMs = Math.Clamp(settings.HoverDelayMs, 100, 1200);
            _autoTranslateOnMouseSelect = settings.AutoTranslateOnMouseSelect;
            _triggerDown = false;
            _isBoxSelecting = false;
        }
    }

    public void Start()
    {
        using var curProcess = Process.GetCurrentProcess();
        using var curModule = curProcess.MainModule;
        var moduleHandle = Win32Interop.GetModuleHandle(curModule?.ModuleName);

        _keyboardHookId = Win32Interop.SetWindowsHookEx(Win32Interop.WH_KEYBOARD_LL, _keyboardProc, moduleHandle, 0);
        _mouseHookId = Win32Interop.SetWindowsHookEx(Win32Interop.WH_MOUSE_LL, _mouseProc, moduleHandle, 0);
        _hoverTimer.Change(40, 40);
    }

    public void Stop()
    {
        _hoverTimer.Change(Timeout.Infinite, Timeout.Infinite);

        if (_keyboardHookId != IntPtr.Zero)
        {
            Win32Interop.UnhookWindowsHookEx(_keyboardHookId);
            _keyboardHookId = IntPtr.Zero;
        }

        if (_mouseHookId != IntPtr.Zero)
        {
            Win32Interop.UnhookWindowsHookEx(_mouseHookId);
            _mouseHookId = IntPtr.Zero;
        }
    }

    public void Dispose()
    {
        Stop();
        _hoverTimer.Dispose();
    }

    private IntPtr KeyboardHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            var kb = Marshal.PtrToStructure<Win32Interop.KBDLLHOOKSTRUCT>(lParam);
            var msg = (int)wParam;
            var isKeyDown = msg == Win32Interop.WM_KEYDOWN || msg == Win32Interop.WM_SYSKEYDOWN;
            var isKeyUp = msg == Win32Interop.WM_KEYUP || msg == Win32Interop.WM_SYSKEYUP;
            var vk = (int)kb.vkCode;

            // Ignore our own injected dummy key
            if (vk == Win32Interop.VK_MENU_MASK)
            {
                return Win32Interop.CallNextHookEx(_keyboardHookId, nCode, wParam, lParam);
            }

            if (isKeyDown && vk == Win32Interop.VK_ESCAPE && IsBubbleVisible?.Invoke() == true)
            {
                ThreadPool.QueueUserWorkItem(_ => EscapePressed?.Invoke());
            }

            if (isKeyDown && IsBubbleVisible?.Invoke() == true)
            {
                if (vk == Win32Interop.VK_F2 ||
                    (vk == Win32Interop.VK_R && IsPointInsideBubble?.Invoke(Win32Interop.GetCursorPositionPx()) == true))
                {
                    ThreadPool.QueueUserWorkItem(_ => SpeakShortcutPressed?.Invoke());
                }
            }

            if (IsTriggerKeyboardKey(vk))
            {
                if (isKeyDown)
                {
                    HandleTriggerKeyDown();
                }
                else if (isKeyUp)
                {
                    HandleTriggerKeyUp();
                }
            }
            else if (isKeyDown)
            {
                lock (_stateLock)
                {
                    if (_triggerDown)
                    {
                        _otherKeyPressedWhileTriggerDown = true;
                    }
                }
            }
        }

        return Win32Interop.CallNextHookEx(_keyboardHookId, nCode, wParam, lParam);
    }

    private IntPtr MouseHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            var ms = Marshal.PtrToStructure<Win32Interop.MSLLHOOKSTRUCT>(lParam);
            var msg = (int)wParam;
            var pt = new Point(ms.pt.X, ms.pt.Y);

            // Handle mouse side button as trigger key if configured
            if (msg == Win32Interop.WM_XBUTTONDOWN || msg == Win32Interop.WM_XBUTTONUP)
            {
                var xButton = (int)((ms.mouseData >> 16) & 0xFFFF);
                if (IsTriggerMouseButton(xButton))
                {
                    if (msg == Win32Interop.WM_XBUTTONDOWN)
                    {
                        HandleTriggerKeyDown();
                    }
                    else
                    {
                        HandleTriggerKeyUp();
                    }
                    return (IntPtr)1; // Swallow side button back/forward navigation when used as trigger
                }
            }

            if (msg == Win32Interop.WM_LBUTTONDOWN || msg == Win32Interop.WM_RBUTTONDOWN)
            {
                var ptCopy = pt;
                ThreadPool.QueueUserWorkItem(_ => MouseDownAnywhere?.Invoke(ptCopy));
            }

            if (msg == Win32Interop.WM_LBUTTONDOWN)
            {
                var insideBubble = IsPointInsideBubble?.Invoke(pt) == true;
                bool startBox = false;
                lock (_stateLock)
                {
                    if (_triggerDown && !insideBubble)
                    {
                        _isBoxSelecting = true;
                        _boxStartPx = pt;
                        _hoverFiredDuringCurrentHold = true;
                        startBox = true;
                    }
                    else if (!insideBubble)
                    {
                        _normalDragActive = true;
                        _normalDragStartPx = pt;
                    }
                }

                if (startBox)
                {
                    if (_triggerKey is TriggerKeyOption.Alt or TriggerKeyOption.RightAlt)
                    {
                        ThreadPool.QueueUserWorkItem(_ => Win32Interop.SuppressAltMenuActivation());
                    }
                    var startCopy = pt;
                    ThreadPool.QueueUserWorkItem(_ => BoxSelectionStarted?.Invoke(startCopy));
                    return (IntPtr)1;
                }
            }
            else if (msg == Win32Interop.WM_MOUSEMOVE)
            {
                Rectangle? boxUpdate = null;
                lock (_stateLock)
                {
                    if (_isBoxSelecting)
                    {
                        boxUpdate = BuildRect(_boxStartPx, pt);
                    }
                    else if (_triggerDown)
                    {
                        if (Distance(_hoverAnchorPoint, pt) > 8)
                        {
                            _hoverAnchorPoint = pt;
                            _hoverAnchorTick = Environment.TickCount64;
                        }

                        if (_hoverFiredDuringCurrentHold && Distance(_lastHoverTriggerPoint, pt) > 28)
                        {
                            // Allow scanning to another line while keeping trigger key held
                            _hoverFiredDuringCurrentHold = false;
                            _hoverAnchorPoint = pt;
                            _hoverAnchorTick = Environment.TickCount64;
                        }
                    }
                }

                if (boxUpdate.HasValue)
                {
                    var rectCopy = boxUpdate.Value;
                    ThreadPool.QueueUserWorkItem(_ => BoxSelectionUpdated?.Invoke(rectCopy));
                }
            }
            else if (msg == Win32Interop.WM_LBUTTONUP)
            {
                Rectangle? completedBox = null;
                Rectangle? directSelectRect = null;

                lock (_stateLock)
                {
                    if (_isBoxSelecting)
                    {
                        _isBoxSelecting = false;
                        completedBox = BuildRect(_boxStartPx, pt);
                    }
                    else if (_normalDragActive)
                    {
                        _normalDragActive = false;
                        var now = Environment.TickCount64;
                        var dragDist = Distance(_normalDragStartPx, pt);
                        var isDoubleClick = (now - _lastClickUpTick) <= 420 && Distance(_lastClickUpPx, pt) <= 8;

                        if (dragDist >= 8)
                        {
                            var rect = BuildSelectionAnchorRect(_normalDragStartPx, pt);
                            _recentSelectionRectPx = rect;
                            _recentSelectionTick = now;
                            if (_autoTranslateOnMouseSelect && IsPointInsideBubble?.Invoke(pt) != true)
                            {
                                directSelectRect = rect;
                            }
                        }
                        else if (isDoubleClick)
                        {
                            var rect = new Rectangle(pt.X - 45, pt.Y - 14, 90, 28);
                            _recentSelectionRectPx = rect;
                            _recentSelectionTick = now;
                            if (_autoTranslateOnMouseSelect && IsPointInsideBubble?.Invoke(pt) != true)
                            {
                                directSelectRect = rect;
                            }
                        }

                        _lastClickUpTick = now;
                        _lastClickUpPx = pt;
                    }
                }

                if (completedBox.HasValue)
                {
                    var rectCopy = completedBox.Value;
                    ThreadPool.QueueUserWorkItem(_ =>
                    {
                        if (rectCopy.Width >= 8 && rectCopy.Height >= 8)
                        {
                            BoxSelectionCompleted?.Invoke(rectCopy);
                        }
                        else
                        {
                            BoxSelectionCancelled?.Invoke();
                        }
                    });
                    return (IntPtr)1;
                }

                if (directSelectRect.HasValue)
                {
                    var rectCopy = directSelectRect.Value;
                    ThreadPool.QueueUserWorkItem(_ => DirectSelectionRequested?.Invoke(rectCopy));
                }
            }
        }

        return Win32Interop.CallNextHookEx(_mouseHookId, nCode, wParam, lParam);
    }

    private void HandleTriggerKeyDown()
    {
        var now = Environment.TickCount64;
        var pt = Win32Interop.GetCursorPositionPx();

        lock (_stateLock)
        {
            if (_triggerDown) return;
            _triggerDown = true;
            _triggerDownTick = now;
            _otherKeyPressedWhileTriggerDown = false;
            _hoverFiredDuringCurrentHold = false;
            _hoverAnchorPoint = pt;
            _hoverAnchorTick = now;
        }
    }

    private void HandleTriggerKeyUp()
    {
        var now = Environment.TickCount64;
        var pt = Win32Interop.GetCursorPositionPx();
        bool fireTap = false;
        bool cancelBox = false;
        Rectangle? recentSelection = null;

        lock (_stateLock)
        {
            if (!_triggerDown) return;
            _triggerDown = false;

            if (_isBoxSelecting)
            {
                _isBoxSelecting = false;
                cancelBox = true;
            }
            else if (!_otherKeyPressedWhileTriggerDown && !_hoverFiredDuringCurrentHold)
            {
                var holdDuration = now - _triggerDownTick;
                if (holdDuration <= 600)
                {
                    fireTap = true;
                    recentSelection = GetFreshSelectionRectNoLock(now);
                }
            }
        }

        if (cancelBox)
        {
            ThreadPool.QueueUserWorkItem(_ => BoxSelectionCancelled?.Invoke());
        }
        else if (fireTap)
        {
            if (_triggerKey is TriggerKeyOption.Alt or TriggerKeyOption.RightAlt)
            {
                Win32Interop.SuppressAltMenuActivation();
            }
            var ptCopy = pt;
            var selCopy = recentSelection;
            ThreadPool.QueueUserWorkItem(_ => TapTriggerRequested?.Invoke(ptCopy, selCopy));
        }
    }

    private void OnHoverTimerTick(object? state)
    {
        Point triggerPoint = Point.Empty;
        Rectangle? recentSelection = null;
        bool shouldTrigger = false;
        bool isAlt = false;

        lock (_stateLock)
        {
            if (!_triggerDown || _isBoxSelecting || _otherKeyPressedWhileTriggerDown || _hoverFiredDuringCurrentHold)
            {
                return;
            }

            var now = Environment.TickCount64;
            if (now - _hoverAnchorTick >= _hoverDelayMs)
            {
                var currentPt = Win32Interop.GetCursorPositionPx();
                if (Distance(_hoverAnchorPoint, currentPt) <= 10)
                {
                    _hoverFiredDuringCurrentHold = true;
                    _lastHoverTriggerPoint = currentPt;
                    triggerPoint = currentPt;
                    recentSelection = GetFreshSelectionRectNoLock(now);
                    shouldTrigger = true;
                    isAlt = _triggerKey is TriggerKeyOption.Alt or TriggerKeyOption.RightAlt;
                }
                else
                {
                    _hoverAnchorPoint = currentPt;
                    _hoverAnchorTick = now;
                }
            }
        }

        if (shouldTrigger)
        {
            if (isAlt)
            {
                Win32Interop.SuppressAltMenuActivation();
            }

            HoverTriggerRequested?.Invoke(triggerPoint, recentSelection);
        }
    }

    private Rectangle? GetFreshSelectionRectNoLock(long nowTick)
    {
        if (_recentSelectionRectPx.HasValue && (nowTick - _recentSelectionTick) <= 8000)
        {
            return _recentSelectionRectPx.Value;
        }
        return null;
    }

    private bool IsTriggerKeyboardKey(int vk)
    {
        return _triggerKey switch
        {
            TriggerKeyOption.Alt => vk is Win32Interop.VK_MENU or Win32Interop.VK_LMENU or Win32Interop.VK_RMENU,
            TriggerKeyOption.RightAlt => vk == Win32Interop.VK_RMENU,
            TriggerKeyOption.Ctrl => vk is Win32Interop.VK_CONTROL or Win32Interop.VK_LCONTROL or Win32Interop.VK_RCONTROL,
            TriggerKeyOption.Shift => vk is Win32Interop.VK_SHIFT or Win32Interop.VK_LSHIFT or Win32Interop.VK_RSHIFT,
            _ => false
        };
    }

    private bool IsTriggerMouseButton(int xButton)
    {
        return _triggerKey switch
        {
            TriggerKeyOption.MouseXButton1 => xButton == Win32Interop.XBUTTON1,
            TriggerKeyOption.MouseXButton2 => xButton == Win32Interop.XBUTTON2,
            _ => false
        };
    }

    private static Rectangle BuildRect(Point a, Point b)
    {
        var left = Math.Min(a.X, b.X);
        var top = Math.Min(a.Y, b.Y);
        var width = Math.Abs(a.X - b.X);
        var height = Math.Abs(a.Y - b.Y);
        return new Rectangle(left, top, width, height);
    }

    private static Rectangle BuildSelectionAnchorRect(Point start, Point end)
    {
        var left = Math.Min(start.X, end.X);
        var right = Math.Max(start.X, end.X);
        var top = Math.Min(start.Y, end.Y);
        var bottom = Math.Max(start.Y, end.Y);

        // Give a single-line horizontal selection reasonable vertical thickness
        if (bottom - top < 24)
        {
            var midY = (top + bottom) / 2;
            top = midY - 14;
            bottom = midY + 14;
        }

        return Rectangle.FromLTRB(left, top, right, bottom);
    }

    private static double Distance(Point a, Point b)
    {
        var dx = a.X - b.X;
        var dy = a.Y - b.Y;
        return Math.Sqrt(dx * dx + dy * dy);
    }
}
