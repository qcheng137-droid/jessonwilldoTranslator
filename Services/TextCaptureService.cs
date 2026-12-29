using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation;
using QuickLensTranslator.Models;
using QuickLensTranslator.Native;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using DrawingPoint = System.Drawing.Point;
using DrawingRectangle = System.Drawing.Rectangle;

namespace QuickLensTranslator.Services;

internal sealed class TextCaptureService
{
    private readonly OcrEngine? _zhEngine;
    private readonly OcrEngine? _enEngine;
    private readonly SemaphoreSlim _clipboardLock = new(1, 1);

    public TextCaptureService()
    {
        _zhEngine = TryCreateOcrEngine("zh-Hans-CN") ?? TryCreateOcrEngine("zh-CN");
        _enEngine = TryCreateOcrEngine("en-US") ?? OcrEngine.TryCreateFromUserProfileLanguages();
    }

    public bool IsOcrAvailable => _zhEngine is not null || _enEngine is not null;

    private static OcrEngine? TryCreateOcrEngine(string languageTag)
    {
        try
        {
            var lang = new Language(languageTag);
            if (OcrEngine.IsLanguageSupported(lang))
            {
                return OcrEngine.TryCreateFromLanguage(lang);
            }
        }
        catch
        {
            // Ignore unsupported language
        }

        return null;
    }

    public async Task<CaptureResult?> TryCaptureSelectedTextAsync(
        DrawingPoint fallbackCursorPx,
        DrawingRectangle? recentSelectionRectPx,
        bool allowClipboardFallback)
    {
        // 1. Fast non-invasive UI Automation attempt (works in WPF, Win32, Office, Edge, etc.)
        var uiaResult = TryGetSelectionViaUia(fallbackCursorPx, recentSelectionRectPx);
        if (uiaResult is not null)
        {
            return uiaResult;
        }

        if (!allowClipboardFallback)
        {
            return null;
        }

        // 2. Safe clipboard snapshot + Ctrl+C + restore (for Chrome/Electron/PDF viewers)
        var text = await TryGetSelectionViaClipboardAsync();
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var anchor = recentSelectionRectPx
                     ?? new DrawingRectangle(fallbackCursorPx.X - 40, fallbackCursorPx.Y - 14, 80, 28);
        return new CaptureResult(NormalizeCapturedText(text), anchor, CaptureSourceMode.SelectedText);
    }

    private static CaptureResult? TryGetSelectionViaUia(
        DrawingPoint fallbackCursorPx,
        DrawingRectangle? recentSelectionRectPx)
    {
        try
        {
            var focused = AutomationElement.FocusedElement;
            if (focused is null) return null;

            if (focused.TryGetCurrentPattern(TextPattern.Pattern, out var patternObj) &&
                patternObj is TextPattern textPattern)
            {
                var ranges = textPattern.GetSelection();
                if (ranges is { Length: > 0 })
                {
                    var text = ranges[0].GetText(4000);
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        var anchor = recentSelectionRectPx
                                     ?? new DrawingRectangle(fallbackCursorPx.X - 40, fallbackCursorPx.Y - 14, 80, 28);

                        try
                        {
                            var rects = ranges[0].GetBoundingRectangles();
                            if (rects is { Length: > 0 })
                            {
                                var left = rects.Min(r => r.Left);
                                var top = rects.Min(r => r.Top);
                                var right = rects.Max(r => r.Right);
                                var bottom = rects.Max(r => r.Bottom);
                                if (right > left && bottom > top)
                                {
                                    anchor = DrawingRectangle.FromLTRB(
                                        (int)Math.Floor(left),
                                        (int)Math.Floor(top),
                                        (int)Math.Ceiling(right),
                                        (int)Math.Ceiling(bottom));
                                }
                            }
                        }
                        catch
                        {
                            // Keep fallback anchor rect
                        }

                        return new CaptureResult(NormalizeCapturedText(text), anchor, CaptureSourceMode.SelectedText);
                    }
                }
            }
        }
        catch
        {
            // UIA can throw ElementNotAvailableException on transient windows
        }

        return null;
    }

    private async Task<string?> TryGetSelectionViaClipboardAsync()
    {
        await _clipboardLock.WaitAsync();
        try
        {
            string? backupText = null;
            bool hadText = false;

            await System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
            {
                try
                {
                    if (System.Windows.Clipboard.ContainsText())
                    {
                        backupText = System.Windows.Clipboard.GetText();
                        hadText = true;
                    }
                }
                catch
                {
                    // Ignore busy clipboard
                }
            });

            var seqBefore = Win32Interop.GetClipboardSequenceNumber();
            Win32Interop.SendCtrlC();

            bool changed = false;
            for (int i = 0; i < 10; i++)
            {
                await Task.Delay(18);
                if (Win32Interop.GetClipboardSequenceNumber() != seqBefore)
                {
                    changed = true;
                    break;
                }
            }

            if (!changed)
            {
                return null;
            }

            string? copied = null;
            await System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
            {
                try
                {
                    if (System.Windows.Clipboard.ContainsText())
                    {
                        copied = System.Windows.Clipboard.GetText();
                    }

                    // Restore original clipboard text so user's clipboard isn't polluted
                    if (hadText && backupText is not null)
                    {
                        System.Windows.Clipboard.SetText(backupText);
                    }
                    else
                    {
                        System.Windows.Clipboard.Clear();
                    }
                }
                catch
                {
                    // Ignore clipboard contention
                }
            });

            return string.IsNullOrWhiteSpace(copied) ? null : copied;
        }
        finally
        {
            _clipboardLock.Release();
        }
    }

    public async Task<CaptureResult?> CaptureHoverLineAsync(DrawingPoint cursorPx)
    {
        if (!IsOcrAvailable) return null;

        var (monitorBounds, _) = Win32Interop.GetMonitorBoundsAtPx(cursorPx);
        const int halfWidth = 440;
        const int halfHeight = 85;

        var left = Math.Max(monitorBounds.Left, cursorPx.X - halfWidth);
        var top = Math.Max(monitorBounds.Top, cursorPx.Y - halfHeight);
        var right = Math.Min(monitorBounds.Right, cursorPx.X + halfWidth);
        var bottom = Math.Min(monitorBounds.Bottom, cursorPx.Y + halfHeight);
        var captureRect = DrawingRectangle.FromLTRB(left, top, right, bottom);

        if (captureRect.Width < 20 || captureRect.Height < 16)
        {
            return null;
        }

        const double scale = 2.0;
        using var bmp = CaptureScreenBitmap(captureRect, scale);
        using var softwareBitmap = ConvertToSoftwareBitmap(bmp);

        var localCursorX = (cursorPx.X - captureRect.Left) * scale;
        var localCursorY = (cursorPx.Y - captureRect.Top) * scale;

        var primaryEngine = _zhEngine ?? _enEngine!;
        var primaryResult = await primaryEngine.RecognizeAsync(softwareBitmap);
        var matched = FindLineAtPoint(primaryResult, localCursorX, localCursorY);

        // If the recognized line is pure Latin/English and we have an en-US engine, re-run en-US for cleaner spacing
        if (matched is not null && !ContainsCjk(matched.Value.Text) && _enEngine is not null && primaryEngine != _enEngine)
        {
            var enResult = await _enEngine.RecognizeAsync(softwareBitmap);
            var enMatched = FindLineAtPoint(enResult, localCursorX, localCursorY);
            if (enMatched is not null && !string.IsNullOrWhiteSpace(enMatched.Value.Text))
            {
                matched = enMatched;
            }
        }
        else if (matched is null && _enEngine is not null && primaryEngine != _enEngine)
        {
            var enResult = await _enEngine.RecognizeAsync(softwareBitmap);
            matched = FindLineAtPoint(enResult, localCursorX, localCursorY);
        }

        if (matched is null || string.IsNullOrWhiteSpace(matched.Value.Text))
        {
            return null;
        }

        var lineRectInBitmap = matched.Value.Bounds;
        var screenAnchor = new DrawingRectangle(
            captureRect.Left + (int)Math.Floor(lineRectInBitmap.X / scale),
            captureRect.Top + (int)Math.Floor(lineRectInBitmap.Y / scale),
            Math.Max(20, (int)Math.Ceiling(lineRectInBitmap.Width / scale)),
            Math.Max(18, (int)Math.Ceiling(lineRectInBitmap.Height / scale)));

        return new CaptureResult(
            NormalizeOcrLine(matched.Value.Text),
            screenAnchor,
            CaptureSourceMode.HoverOcrLine);
    }

    public async Task<CaptureResult?> CaptureRegionOcrAsync(DrawingRectangle regionRectPx)
    {
        if (!IsOcrAvailable || regionRectPx.Width < 8 || regionRectPx.Height < 8)
        {
            return null;
        }

        // Scale smaller regions 2x for sharp small-font recognition; keep huge regions capped
        var scale = (regionRectPx.Width * regionRectPx.Height) > 800_000 ? 1.5 : 2.0;
        using var bmp = CaptureScreenBitmap(regionRectPx, scale);
        using var softwareBitmap = ConvertToSoftwareBitmap(bmp);

        var primaryEngine = _zhEngine ?? _enEngine!;
        var primaryResult = await primaryEngine.RecognizeAsync(softwareBitmap);
        var text = JoinOcrLines(primaryResult);

        if (!string.IsNullOrWhiteSpace(text) && !ContainsCjk(text) && _enEngine is not null && primaryEngine != _enEngine)
        {
            var enResult = await _enEngine.RecognizeAsync(softwareBitmap);
            var enText = JoinOcrLines(enResult);
            if (!string.IsNullOrWhiteSpace(enText))
            {
                text = enText;
            }
        }
        else if (string.IsNullOrWhiteSpace(text) && _enEngine is not null && primaryEngine != _enEngine)
        {
            var enResult = await _enEngine.RecognizeAsync(softwareBitmap);
            text = JoinOcrLines(enResult);
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        return new CaptureResult(text, regionRectPx, CaptureSourceMode.DragBoxOcr);
    }

    private static (string Text, Rect Bounds)? FindLineAtPoint(OcrResult ocr, double x, double y)
    {
        if (ocr.Lines.Count == 0) return null;

        (string Text, Rect Bounds)? best = null;
        double bestScore = double.MaxValue;

        foreach (var line in ocr.Lines)
        {
            if (line.Words.Count == 0) continue;

            var minX = line.Words.Min(w => w.BoundingRect.X);
            var minY = line.Words.Min(w => w.BoundingRect.Y);
            var maxX = line.Words.Max(w => w.BoundingRect.X + w.BoundingRect.Width);
            var maxY = line.Words.Max(w => w.BoundingRect.Y + w.BoundingRect.Height);
            var rect = new Rect(minX, minY, maxX - minX, maxY - minY);

            // Distance from cursor to line bounding box (0 if inside)
            var dx = x < rect.Left ? rect.Left - x : (x > rect.Right ? x - rect.Right : 0);
            var dy = y < rect.Top ? rect.Top - y : (y > rect.Bottom ? y - rect.Bottom : 0);

            // Only consider lines that cursor is actually pointing at (within ~36 scaled px = 18 physical px)
            if (dy > 44 || dx > 72) continue;

            // Strongly prefer vertical match, then horizontal match
            var score = dy * 3.0 + dx;
            if (score < bestScore)
            {
                bestScore = score;
                best = (line.Text, rect);
            }
        }

        return best;
    }

    private static string JoinOcrLines(OcrResult result)
    {
        if (result.Lines.Count == 0) return string.Empty;

        var sb = new StringBuilder();
        foreach (var line in result.Lines)
        {
            var cleaned = NormalizeOcrLine(line.Text);
            if (string.IsNullOrWhiteSpace(cleaned)) continue;

            if (sb.Length > 0)
            {
                var prevChar = sb[^1];
                var nextChar = cleaned[0];
                // Join CJK lines tightly, Latin lines with a space
                if (IsCjkChar(prevChar) && IsCjkChar(nextChar))
                {
                    sb.Append(cleaned);
                }
                else
                {
                    sb.Append(' ').Append(cleaned);
                }
            }
            else
            {
                sb.Append(cleaned);
            }
        }

        return sb.ToString().Trim();
    }

    private static Bitmap CaptureScreenBitmap(DrawingRectangle rectPx, double scale)
    {
        using var raw = new Bitmap(rectPx.Width, rectPx.Height, PixelFormat.Format32bppPArgb);
        using (var g = Graphics.FromImage(raw))
        {
            g.CopyFromScreen(rectPx.Left, rectPx.Top, 0, 0, rectPx.Size, CopyPixelOperation.SourceCopy);
        }

        if (Math.Abs(scale - 1.0) < 0.01)
        {
            return (Bitmap)raw.Clone();
        }

        var scaledWidth = Math.Max(1, (int)Math.Round(rectPx.Width * scale));
        var scaledHeight = Math.Max(1, (int)Math.Round(rectPx.Height * scale));
        var scaled = new Bitmap(scaledWidth, scaledHeight, PixelFormat.Format32bppPArgb);
        using (var g = Graphics.FromImage(scaled))
        {
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.SmoothingMode = SmoothingMode.HighQuality;
            g.DrawImage(raw, 0, 0, scaledWidth, scaledHeight);
        }

        return scaled;
    }

    private static SoftwareBitmap ConvertToSoftwareBitmap(Bitmap bitmap)
    {
        var rect = new DrawingRectangle(0, 0, bitmap.Width, bitmap.Height);
        var data = bitmap.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
        try
        {
            var byteCount = Math.Abs(data.Stride) * bitmap.Height;
            var pixels = new byte[byteCount];
            Marshal.Copy(data.Scan0, pixels, 0, byteCount);
            return SoftwareBitmap.CreateCopyFromBuffer(
                pixels.AsBuffer(),
                BitmapPixelFormat.Bgra8,
                bitmap.Width,
                bitmap.Height,
                BitmapAlphaMode.Premultiplied);
        }
        finally
        {
            bitmap.UnlockBits(data);
        }
    }

    private static string NormalizeCapturedText(string text)
    {
        var trimmed = text.Replace("\r\n", "\n").Trim();
        return trimmed.Length > 3500 ? trimmed[..3500] : trimmed;
    }

    private static string NormalizeOcrLine(string text)
    {
        // Windows zh-Hans OCR inserts spaces between every Chinese character; remove spaces strictly between CJK chars
        var cleaned = Regex.Replace(text.Trim(), @"(?<=[\u4e00-\u9fff])\s+(?=[\u4e00-\u9fff])", string.Empty);
        cleaned = Regex.Replace(cleaned, @"\s{2,}", " ");
        return cleaned;
    }

    private static bool ContainsCjk(string text) => text.Any(IsCjkChar);

    private static bool IsCjkChar(char c) =>
        (c >= '\u4E00' && c <= '\u9FFF') ||
        (c >= '\u3400' && c <= '\u4DBF') ||
        (c >= '\u3040' && c <= '\u30FF') ||
        (c >= '\uAC00' && c <= '\uD7AF');
}
