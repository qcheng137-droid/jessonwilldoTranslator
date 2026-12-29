using System.Drawing;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using QuickLensTranslator.Native;
using DrawingPoint = System.Drawing.Point;
using DrawingRectangle = System.Drawing.Rectangle;

namespace QuickLensTranslator.UI;

public partial class SelectionOverlayWindow : Window
{
    private DrawingRectangle _virtualBoundsPx;
    private double _dpiScale = 1.0;

    public SelectionOverlayWindow()
    {
        InitializeComponent();

        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            Win32Interop.MakeWindowNoActivate(hwnd);
        };
    }

    public void BeginSelection(DrawingPoint startPx)
    {
        _virtualBoundsPx = Win32Interop.GetVirtualScreenBoundsPx();
        _dpiScale = Win32Interop.GetDpiScaleAtPx(startPx);

        Left = _virtualBoundsPx.Left / _dpiScale;
        Top = _virtualBoundsPx.Top / _dpiScale;
        Width = _virtualBoundsPx.Width / _dpiScale;
        Height = _virtualBoundsPx.Height / _dpiScale;

        SelectionBox.Visibility = Visibility.Visible;
        UpdateSelection(new DrawingRectangle(startPx.X, startPx.Y, 1, 1));

        if (!IsVisible)
        {
            Show();
        }
    }

    public void UpdateSelection(DrawingRectangle rectPx)
    {
        if (!IsVisible) return;

        var leftDip = (rectPx.Left - _virtualBoundsPx.Left) / _dpiScale;
        var topDip = (rectPx.Top - _virtualBoundsPx.Top) / _dpiScale;
        var widthDip = Math.Max(1, rectPx.Width / _dpiScale);
        var heightDip = Math.Max(1, rectPx.Height / _dpiScale);

        Canvas.SetLeft(SelectionBox, leftDip);
        Canvas.SetTop(SelectionBox, topDip);
        SelectionBox.Width = widthDip;
        SelectionBox.Height = heightDip;
    }

    public void CancelSelection()
    {
        SelectionBox.Visibility = Visibility.Collapsed;
        if (IsVisible)
        {
            Hide();
        }
    }
}
