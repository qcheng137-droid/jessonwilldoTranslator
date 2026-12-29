using System.Drawing;

namespace QuickLensTranslator.Models;

public enum CaptureSourceMode
{
    SelectedText,
    HoverOcrLine,
    DragBoxOcr
}

public sealed record CaptureResult(
    string Text,
    Rectangle AnchorRectPx,
    CaptureSourceMode SourceMode);
