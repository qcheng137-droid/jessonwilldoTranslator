using System.Drawing;
using System.Text;
using QuickLensTranslator.Models;
using QuickLensTranslator.Native;
using QuickLensTranslator.UI;

namespace QuickLensTranslator.Services;

internal sealed class TranslationCoordinator : IDisposable
{
    private readonly SettingsService _settingsService;
    private readonly GlobalInputHook _inputHook;
    private readonly TextCaptureService _captureService;
    private readonly TranslationService _translationService;
    private readonly TtsService _ttsService;
    private readonly TranslationBubbleWindow _bubbleWindow;
    private readonly SelectionOverlayWindow _overlayWindow;
    private readonly Action _openSettingsAction;

    private CancellationTokenSource? _activeTranslationCts;
    private string _currentSourceText = string.Empty;
    private string _currentTranslatedText = string.Empty;

    public TranslationCoordinator(
        SettingsService settingsService,
        GlobalInputHook inputHook,
        TextCaptureService captureService,
        TranslationService translationService,
        TtsService ttsService,
        TranslationBubbleWindow bubbleWindow,
        SelectionOverlayWindow overlayWindow,
        Action openSettingsAction)
    {
        _settingsService = settingsService;
        _inputHook = inputHook;
        _captureService = captureService;
        _translationService = translationService;
        _ttsService = ttsService;
        _bubbleWindow = bubbleWindow;
        _overlayWindow = overlayWindow;
        _openSettingsAction = openSettingsAction;

        WireEvents();
        ApplySettings(_settingsService.Current);
    }

    private void WireEvents()
    {
        _settingsService.SettingsChanged += ApplySettings;

        _inputHook.IsPointInsideBubble = pt => _bubbleWindow.ContainsScreenPointPx(pt);
        _inputHook.IsBubbleVisible = () => _bubbleWindow.IsBubbleShowing;

        _inputHook.HoverTriggerRequested += (pt, selRect) => _ = HandleHoverTriggerAsync(pt, selRect);
        _inputHook.TapTriggerRequested += (pt, selRect) => _ = HandleTapTriggerAsync(pt, selRect);
        _inputHook.DirectSelectionRequested += selRect => _ = HandleDirectSelectionAsync(selRect);

        _inputHook.BoxSelectionStarted += startPt =>
            System.Windows.Application.Current.Dispatcher.BeginInvoke(() =>
            {
                _bubbleWindow.HideImmediate();
                _overlayWindow.BeginSelection(startPt);
            });

        _inputHook.BoxSelectionUpdated += rect =>
            System.Windows.Application.Current.Dispatcher.BeginInvoke(() => _overlayWindow.UpdateSelection(rect));

        _inputHook.BoxSelectionCancelled += () =>
            System.Windows.Application.Current.Dispatcher.BeginInvoke(() => _overlayWindow.CancelSelection());

        _inputHook.BoxSelectionCompleted += rect =>
        {
            System.Windows.Application.Current.Dispatcher.BeginInvoke(() => _overlayWindow.CancelSelection());
            _ = HandleBoxOcrAsync(rect);
        };

        _inputHook.EscapePressed += () =>
            System.Windows.Application.Current.Dispatcher.BeginInvoke(() =>
            {
                CancelActiveTranslation();
                _ttsService.Stop();
                _bubbleWindow.HideImmediate();
            });

        _inputHook.MouseDownAnywhere += pt =>
            System.Windows.Application.Current.Dispatcher.BeginInvoke(() =>
            {
                if (_bubbleWindow.IsBubbleShowing && !_bubbleWindow.ContainsScreenPointPx(pt))
                {
                    _bubbleWindow.HideImmediate();
                }
            });

        _inputHook.SpeakShortcutPressed += () => _ = SpeakCurrentAsync();

        _bubbleWindow.SpeakRequested += () => _ = SpeakCurrentAsync();
        _bubbleWindow.OpenSettingsRequested += () =>
            System.Windows.Application.Current.Dispatcher.BeginInvoke(() =>
            {
                _bubbleWindow.HideImmediate();
                _openSettingsAction();
            });

        _ttsService.PlaybackStateChanged += playing =>
            System.Windows.Application.Current.Dispatcher.BeginInvoke(() => _bubbleWindow.SetSpeakingState(playing));
    }

    private void ApplySettings(AppSettings settings)
    {
        _inputHook.UpdateSettings(settings);
        _translationService.UpdateProxy(settings.ProxyUrl);
        _ttsService.UpdateProxy(settings.ProxyUrl);
    }

    private async Task HandleHoverTriggerAsync(Point cursorPx, Rectangle? recentSelectionRectPx)
    {
        var cursorNearSelection = recentSelectionRectPx.HasValue &&
                                  Rectangle.Inflate(recentSelectionRectPx.Value, 90, 60).Contains(cursorPx);

        // 1. If cursor is near a fresh selection, translate the selected text directly
        CaptureResult? capture = null;
        if (cursorNearSelection)
        {
            capture = await _captureService.TryCaptureSelectedTextAsync(
                cursorPx,
                recentSelectionRectPx,
                allowClipboardFallback: true);
        }

        // 2. Otherwise run native OCR at cursor line (works on images, videos, PDFs, any UI)
        capture ??= await _captureService.CaptureHoverLineAsync(cursorPx);

        if (capture is null || string.IsNullOrWhiteSpace(capture.Text))
        {
            return;
        }

        await StartTranslationAsync(capture);
    }

    private async Task HandleTapTriggerAsync(Point cursorPx, Rectangle? recentSelectionRectPx)
    {
        var cursorNearSelection = recentSelectionRectPx.HasValue &&
                                  Rectangle.Inflate(recentSelectionRectPx.Value, 140, 90).Contains(cursorPx);

        // Quick tap of trigger key: prioritize selected text if cursor is near the fresh selection
        // or UIA reports an active selection; otherwise OCR the line under cursor.
        var capture = await _captureService.TryCaptureSelectedTextAsync(
            cursorPx,
            cursorNearSelection ? recentSelectionRectPx : null,
            allowClipboardFallback: cursorNearSelection);

        capture ??= await _captureService.CaptureHoverLineAsync(cursorPx);

        if (capture is null || string.IsNullOrWhiteSpace(capture.Text))
        {
            return;
        }

        await StartTranslationAsync(capture);
    }

    private async Task HandleDirectSelectionAsync(Rectangle selectionRectPx)
    {
        // Slight pause so target app finishes committing mouse-up selection
        await Task.Delay(50);

        var cursorPx = Win32Interop.GetCursorPositionPx();
        var capture = await _captureService.TryCaptureSelectedTextAsync(
            cursorPx,
            selectionRectPx,
            allowClipboardFallback: true);

        if (capture is null || string.IsNullOrWhiteSpace(capture.Text))
        {
            return;
        }

        await StartTranslationAsync(capture);
    }

    private async Task HandleBoxOcrAsync(Rectangle regionRectPx)
    {
        // Wait briefly for translucent overlay window to fully hide before grabbing screen pixels
        await Task.Delay(55);

        var capture = await _captureService.CaptureRegionOcrAsync(regionRectPx);
        if (capture is null || string.IsNullOrWhiteSpace(capture.Text))
        {
            return;
        }

        await StartTranslationAsync(capture);
    }

    private async Task StartTranslationAsync(CaptureResult capture)
    {
        CancelActiveTranslation();
        _ttsService.Stop();

        var cts = new CancellationTokenSource();
        _activeTranslationCts = cts;
        var ct = cts.Token;

        _currentSourceText = capture.Text;
        _currentTranslatedText = string.Empty;

        var settings = _settingsService.Current;

        await System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
        {
            if (!settings.HasApiKey)
            {
                _bubbleWindow.ShowMissingApiKey(capture.AnchorRectPx);
            }
            else
            {
                _bubbleWindow.ShowLoading(capture.AnchorRectPx);
            }
        });

        if (!settings.HasApiKey)
        {
            return;
        }

        var sb = new StringBuilder();
        try
        {
            await foreach (var delta in _translationService.TranslateStreamAsync(capture.Text, settings, ct))
            {
                sb.Append(delta);
                var partial = sb.ToString();
                _currentTranslatedText = partial;

                await System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
                {
                    if (!ct.IsCancellationRequested)
                    {
                        _bubbleWindow.UpdateTranslationText(partial, isStreaming: true);
                    }
                });
            }

            var finalResult = sb.ToString().Trim();
            _currentTranslatedText = finalResult;

            await System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
            {
                if (!ct.IsCancellationRequested)
                {
                    _bubbleWindow.UpdateTranslationText(
                        string.IsNullOrWhiteSpace(finalResult) ? "（未获取到译文）" : finalResult,
                        isStreaming: false);
                }
            });
        }
        catch (OperationCanceledException)
        {
            // Superseded by newer translation request
        }
        catch (Exception ex)
        {
            await System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
            {
                if (!ct.IsCancellationRequested)
                {
                    _bubbleWindow.ShowError(ex.Message);
                }
            });
        }
    }

    private async Task SpeakCurrentAsync()
    {
        var textToSpeak = TtsService.SelectBestTextToSpeak(_currentSourceText, _currentTranslatedText);
        if (string.IsNullOrWhiteSpace(textToSpeak))
        {
            return;
        }

        await _ttsService.SpeakAsync(textToSpeak, _settingsService.Current);
    }

    private void CancelActiveTranslation()
    {
        _activeTranslationCts?.Cancel();
        _activeTranslationCts?.Dispose();
        _activeTranslationCts = null;
    }

    public void Dispose()
    {
        CancelActiveTranslation();
        _settingsService.SettingsChanged -= ApplySettings;
    }
}
