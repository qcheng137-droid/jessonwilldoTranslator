using System.Drawing;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using QuickLensTranslator.Native;
using Color = System.Windows.Media.Color;
using DrawingPoint = System.Drawing.Point;
using DrawingRectangle = System.Drawing.Rectangle;
using SolidColorBrush = System.Windows.Media.SolidColorBrush;

namespace QuickLensTranslator.UI;

public partial class TranslationBubbleWindow : Window
{
    private const double OuterShadowMarginDip = 10.0;
    private const int InitialGraceMs = 450;
    private const int LeaveHideDelayMs = 220;

    private const string CopyIconGeometry =
        "M19,21H8V7H19M19,5H8A2,2 0 0,0 6,7V21A2,2 0 0,0 8,23H19A2,2 0 0,0 21,21V7A2,2 0 0,0 19,5M16,1H4A2,2 0 0,0 2,3V17H4V3H16V1Z";
    private const string CheckIconGeometry =
        "M21,7L9,19L3.5,13.5L4.91,12.09L9,16.17L19.59,5.59L21,7Z";

    private readonly DispatcherTimer _mouseWatchTimer;
    private readonly DispatcherTimer _copyResetTimer;
    private readonly object _boundsLock = new();

    private DrawingRectangle _anchorRectPx;
    private DrawingRectangle _cachedBubbleRectPx;
    private volatile bool _isBubbleShowing;
    private bool _isFadingOut;
    private long _shownAtTick;
    private long _leftSafeZoneTick;
    private string _latestTranslation = string.Empty;

    public event Action? SpeakRequested;
    public event Action? OpenSettingsRequested;

    public bool IsBubbleShowing => _isBubbleShowing;

    public TranslationBubbleWindow()
    {
        InitializeComponent();

        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            Win32Interop.MakeWindowNoActivate(hwnd);
        };

        SizeChanged += (_, _) =>
        {
            if (_isBubbleShowing)
            {
                RepositionNearAnchor();
            }
        };

        _mouseWatchTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(60)
        };
        _mouseWatchTimer.Tick += OnMouseWatchTick;

        _copyResetTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(1200)
        };
        _copyResetTimer.Tick += (_, _) =>
        {
            _copyResetTimer.Stop();
            ResetCopyIcon();
        };
    }

    public bool ContainsScreenPointPx(DrawingPoint pt)
    {
        if (!_isBubbleShowing) return false;
        lock (_boundsLock)
        {
            return _cachedBubbleRectPx.Contains(pt);
        }
    }

    public void ShowLoading(DrawingRectangle anchorRectPx)
    {
        _anchorRectPx = anchorRectPx;
        _latestTranslation = string.Empty;
        ResetCopyIcon();

        TranslationTextBlock.Foreground = new SolidColorBrush(Color.FromRgb(168, 178, 195));
        TranslationTextBlock.Text = "翻译中...";
        OpenSettingsButton.Visibility = Visibility.Collapsed;
        ActionButtonsPanel.Visibility = Visibility.Visible;
        SetSpeakingState(false);

        ShowBubbleAtAnchor();
    }

    public void ShowMissingApiKey(DrawingRectangle anchorRectPx)
    {
        _anchorRectPx = anchorRectPx;
        _latestTranslation = string.Empty;

        TranslationTextBlock.Foreground = new SolidColorBrush(Color.FromRgb(252, 211, 77));
        TranslationTextBlock.Text = "尚未配置 API Key，请先填入 Gemini 或 DeepSeek Key。";
        OpenSettingsButton.Visibility = Visibility.Visible;
        ActionButtonsPanel.Visibility = Visibility.Collapsed;

        ShowBubbleAtAnchor();
    }

    public void UpdateTranslationText(string text, bool isStreaming)
    {
        _latestTranslation = text;
        TranslationTextBlock.Foreground = new SolidColorBrush(Color.FromRgb(243, 246, 250));
        TranslationTextBlock.Text = text;
        OpenSettingsButton.Visibility = Visibility.Collapsed;
        ActionButtonsPanel.Visibility = Visibility.Visible;

        if (_isBubbleShowing)
        {
            UpdateLayout();
            RepositionNearAnchor();
        }
    }

    public void ShowError(string message)
    {
        _latestTranslation = string.Empty;
        TranslationTextBlock.Foreground = new SolidColorBrush(Color.FromRgb(248, 113, 113));
        TranslationTextBlock.Text = message;
        OpenSettingsButton.Visibility = Visibility.Collapsed;
        ActionButtonsPanel.Visibility = Visibility.Collapsed;

        if (_isBubbleShowing)
        {
            UpdateLayout();
            RepositionNearAnchor();
        }
    }

    public void SetSpeakingState(bool isSpeaking)
    {
        SpeakButton.Foreground = isSpeaking
            ? new SolidColorBrush(Color.FromRgb(96, 165, 250))
            : new SolidColorBrush(Color.FromRgb(169, 179, 196));
    }

    public void HideImmediate()
    {
        _mouseWatchTimer.Stop();
        _isBubbleShowing = false;
        _isFadingOut = false;
        BeginAnimation(OpacityProperty, null);
        Opacity = 0;
        Hide();
        lock (_boundsLock)
        {
            _cachedBubbleRectPx = DrawingRectangle.Empty;
        }
    }

    private void ShowBubbleAtAnchor()
    {
        _isFadingOut = false;
        BeginAnimation(OpacityProperty, null);
        Opacity = 1;
        _shownAtTick = Environment.TickCount64;
        _leftSafeZoneTick = 0;
        _isBubbleShowing = true;

        if (!IsVisible)
        {
            Show();
        }

        UpdateLayout();
        RepositionNearAnchor();

        var fadeIn = new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(110));
        BeginAnimation(OpacityProperty, fadeIn);

        _mouseWatchTimer.Start();
    }

    private void RepositionNearAnchor()
    {
        var anchorCenter = new DrawingPoint(
            _anchorRectPx.Left + _anchorRectPx.Width / 2,
            _anchorRectPx.Top + _anchorRectPx.Height / 2);

        var (_, workAreaPx) = Win32Interop.GetMonitorBoundsAtPx(anchorCenter);
        var dpiScale = Win32Interop.GetDpiScaleAtPx(anchorCenter);

        var totalWidthPx = (int)Math.Ceiling(ActualWidth * dpiScale);
        var totalHeightPx = (int)Math.Ceiling(ActualHeight * dpiScale);
        var marginPx = (int)Math.Round(OuterShadowMarginDip * dpiScale);

        var cardWidthPx = Math.Max(1, totalWidthPx - marginPx * 2);
        var cardHeightPx = Math.Max(1, totalHeightPx - marginPx * 2);

        // Place directly below the selection / OCR line with a slight 8px gap
        var gapPx = (int)Math.Round(8 * dpiScale);
        var cardLeftPx = _anchorRectPx.Left;
        var cardTopPx = _anchorRectPx.Bottom + gapPx;

        // Flip above if bottom edge overflows monitor work area
        if (cardTopPx + cardHeightPx > workAreaPx.Bottom - 6)
        {
            var aboveTop = _anchorRectPx.Top - cardHeightPx - gapPx;
            if (aboveTop >= workAreaPx.Top + 6)
            {
                cardTopPx = aboveTop;
            }
            else
            {
                cardTopPx = Math.Max(workAreaPx.Top + 6, workAreaPx.Bottom - cardHeightPx - 6);
            }
        }

        // Clamp horizontally within current monitor work area
        if (cardLeftPx + cardWidthPx > workAreaPx.Right - 6)
        {
            cardLeftPx = workAreaPx.Right - cardWidthPx - 6;
        }
        if (cardLeftPx < workAreaPx.Left + 6)
        {
            cardLeftPx = workAreaPx.Left + 6;
        }

        var windowLeftPx = cardLeftPx - marginPx;
        var windowTopPx = cardTopPx - marginPx;

        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
        {
            Win32Interop.SetWindowPos(
                hwnd,
                IntPtr.Zero,
                windowLeftPx,
                windowTopPx,
                0,
                0,
                Win32Interop.SWP_NOSIZE | Win32Interop.SWP_NOZORDER | Win32Interop.SWP_NOACTIVATE);

            if (Win32Interop.GetWindowRect(hwnd, out var actualWinRect))
            {
                var actualCardRect = DrawingRectangle.FromLTRB(
                    actualWinRect.Left + marginPx,
                    actualWinRect.Top + marginPx,
                    actualWinRect.Right - marginPx,
                    actualWinRect.Bottom - marginPx);
                lock (_boundsLock)
                {
                    _cachedBubbleRectPx = actualCardRect;
                }
                return;
            }
        }

        Left = windowLeftPx / dpiScale;
        Top = windowTopPx / dpiScale;

        lock (_boundsLock)
        {
            _cachedBubbleRectPx = new DrawingRectangle(cardLeftPx, cardTopPx, cardWidthPx, cardHeightPx);
        }
    }

    private void OnMouseWatchTick(object? sender, EventArgs e)
    {
        if (!_isBubbleShowing || _isFadingOut)
        {
            return;
        }

        var now = Environment.TickCount64;
        if (now - _shownAtTick < InitialGraceMs)
        {
            return;
        }

        var cursorPx = Win32Interop.GetCursorPositionPx();
        if (IsCursorInSafeZone(cursorPx))
        {
            _leftSafeZoneTick = 0;
            return;
        }

        if (_leftSafeZoneTick == 0)
        {
            _leftSafeZoneTick = now;
            return;
        }

        if (now - _leftSafeZoneTick >= LeaveHideDelayMs)
        {
            FadeOutAndHide();
        }
    }

    private bool IsCursorInSafeZone(DrawingPoint pt)
    {
        DrawingRectangle bubbleRect;
        lock (_boundsLock)
        {
            bubbleRect = _cachedBubbleRectPx;
        }

        var anchorZone = DrawingRectangle.Inflate(_anchorRectPx, 24, 20);
        if (anchorZone.Contains(pt))
        {
            return true;
        }

        var bubbleZone = DrawingRectangle.Inflate(bubbleRect, 18, 18);
        if (bubbleZone.Contains(pt))
        {
            return true;
        }

        // Corridor bridging the gap between the highlighted text and the bubble below/above it,
        // so moving the cursor smoothly from the highlighted text down into the bubble never closes it.
        var bridgeLeft = Math.Min(anchorZone.Left, bubbleZone.Left);
        var bridgeRight = Math.Max(anchorZone.Right, bubbleZone.Right);
        var bridgeTop = Math.Min(anchorZone.Bottom, bubbleZone.Bottom);
        var bridgeBottom = Math.Max(anchorZone.Top, bubbleZone.Top);

        if (bridgeBottom >= bridgeTop)
        {
            var bridgeZone = DrawingRectangle.FromLTRB(bridgeLeft, bridgeTop - 4, bridgeRight, bridgeBottom + 4);
            if (bridgeZone.Contains(pt))
            {
                return true;
            }
        }

        return false;
    }

    private void FadeOutAndHide()
    {
        _isFadingOut = true;
        _mouseWatchTimer.Stop();

        var fadeOut = new DoubleAnimation(Opacity, 0.0, TimeSpan.FromMilliseconds(120));
        fadeOut.Completed += (_, _) =>
        {
            if (_isFadingOut)
            {
                HideImmediate();
            }
        };
        BeginAnimation(OpacityProperty, fadeOut);
    }

    private void SpeakButton_Click(object sender, RoutedEventArgs e)
    {
        SpeakRequested?.Invoke();
    }

    private void CopyButton_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_latestTranslation))
        {
            return;
        }

        try
        {
            System.Windows.Clipboard.SetText(_latestTranslation);
            CopyIconPath.Data = Geometry.Parse(CheckIconGeometry);
            CopyButton.Foreground = new SolidColorBrush(Color.FromRgb(74, 222, 128));
            _copyResetTimer.Stop();
            _copyResetTimer.Start();
        }
        catch
        {
            // Ignore clipboard contention
        }
    }

    private void ResetCopyIcon()
    {
        CopyIconPath.Data = Geometry.Parse(CopyIconGeometry);
        CopyButton.Foreground = new SolidColorBrush(Color.FromRgb(169, 179, 196));
    }

    private void OpenSettingsButton_Click(object sender, RoutedEventArgs e)
    {
        OpenSettingsRequested?.Invoke();
    }
}
