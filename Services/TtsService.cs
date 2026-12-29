using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Windows.Media;
using QuickLensTranslator.Models;
using Windows.Media.SpeechSynthesis;

namespace QuickLensTranslator.Services;

internal sealed class TtsService : IDisposable
{
    private readonly ConcurrentDictionary<string, string> _audioFileCache = new();
    private readonly string _cacheDir;
    private HttpClient _httpClient;
    private string _activeProxyKey = string.Empty;
    private MediaPlayer? _player;
    private CancellationTokenSource? _speakCts;

    public event Action<bool>? PlaybackStateChanged;

    public TtsService()
    {
        _cacheDir = Path.Combine(Path.GetTempPath(), "QuickLensTranslator_Audio");
        Directory.CreateDirectory(_cacheDir);
        _httpClient = CreateHttpClient(string.Empty);
    }

    public void UpdateProxy(string proxyUrl)
    {
        var normalized = (proxyUrl ?? string.Empty).Trim();
        if (string.Equals(_activeProxyKey, normalized, StringComparison.Ordinal))
        {
            return;
        }

        var old = _httpClient;
        _httpClient = CreateHttpClient(normalized);
        _activeProxyKey = normalized;
        old.Dispose();
    }

    private static HttpClient CreateHttpClient(string proxyUrl)
    {
        var handler = new HttpClientHandler
        {
            UseProxy = true,
            Proxy = string.IsNullOrWhiteSpace(proxyUrl)
                ? WebRequest.DefaultWebProxy
                : new WebProxy(proxyUrl)
        };

        var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(8)
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
        return client;
    }

    /// <summary>
    /// Chooses the best text to pronounce: prioritizes foreign (non-Chinese) text so both
    /// Foreign->Chinese and Chinese->English translations speak the foreign pronunciation.
    /// </summary>
    public static string SelectBestTextToSpeak(string sourceText, string translatedText)
    {
        var sourceIsMostlyChinese = IsPredominantlyChinese(sourceText);
        if (sourceIsMostlyChinese && !string.IsNullOrWhiteSpace(translatedText))
        {
            return translatedText.Trim();
        }

        return !string.IsNullOrWhiteSpace(sourceText) ? sourceText.Trim() : translatedText.Trim();
    }

    public async Task SpeakAsync(string text, AppSettings settings)
    {
        var cleaned = CleanTextForSpeech(text);
        if (string.IsNullOrWhiteSpace(cleaned))
        {
            return;
        }

        Stop();
        _speakCts = new CancellationTokenSource();
        var ct = _speakCts.Token;

        UpdateProxy(settings.ProxyUrl);
        PlaybackStateChanged?.Invoke(true);

        try
        {
            var lang = DetectSpeechLanguage(cleaned);
            var cacheKey = $"{lang}|{settings.EnglishAccent}|{cleaned}";

            if (!_audioFileCache.TryGetValue(cacheKey, out var audioPath) || !File.Exists(audioPath))
            {
                audioPath = await FetchOrSynthesizeAudioAsync(cleaned, lang, settings.EnglishAccent, ct);
                if (!string.IsNullOrEmpty(audioPath))
                {
                    _audioFileCache[cacheKey] = audioPath;
                }
            }

            if (ct.IsCancellationRequested || string.IsNullOrEmpty(audioPath) || !File.Exists(audioPath))
            {
                PlaybackStateChanged?.Invoke(false);
                return;
            }

            await PlayFileOnDispatcherAsync(audioPath);
        }
        catch (OperationCanceledException)
        {
            PlaybackStateChanged?.Invoke(false);
        }
        catch
        {
            PlaybackStateChanged?.Invoke(false);
        }
    }

    public void Stop()
    {
        _speakCts?.Cancel();
        _speakCts?.Dispose();
        _speakCts = null;

        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is not null)
        {
            dispatcher.BeginInvoke(() =>
            {
                if (_player is not null)
                {
                    _player.Stop();
                    _player.Close();
                }
                PlaybackStateChanged?.Invoke(false);
            });
        }
    }

    private async Task<string?> FetchOrSynthesizeAudioAsync(
        string text,
        string lang,
        AccentOption accent,
        CancellationToken ct)
    {
        // Tier 1: Youdao Dictionary real human/neural pronunciation (fast, zero auth, US/UK switch, works without proxy)
        if (text.Length <= 280)
        {
            var youdaoPath = await TryDownloadYoudaoAsync(text, lang, accent, ct);
            if (youdaoPath is not null) return youdaoPath;
        }

        // Tier 2: Google Translate TTS (supports long text and all languages via proxy)
        if (text.Length <= 200)
        {
            var googlePath = await TryDownloadGoogleTtsAsync(text, lang, accent, ct);
            if (googlePath is not null) return googlePath;
        }

        // Tier 3: Windows native offline OneCore / WinRT SpeechSynthesizer
        return await TrySynthesizeWindowsOfflineAsync(text, lang, accent, ct);
    }

    private async Task<string?> TryDownloadYoudaoAsync(string text, string lang, AccentOption accent, CancellationToken ct)
    {
        try
        {
            string url;
            if (lang == "en")
            {
                var type = accent == AccentOption.UkEnglish ? 1 : 2;
                url = $"https://dict.youdao.com/dictvoice?audio={Uri.EscapeDataString(text)}&type={type}";
            }
            else
            {
                var le = lang switch
                {
                    "ja" => "jap",
                    "ko" => "ko",
                    "fr" => "fr",
                    "zh" => "zh",
                    _ => "en"
                };
                url = $"https://dict.youdao.com/dictvoice?audio={Uri.EscapeDataString(text)}&le={le}";
            }

            using var resp = await _httpClient.GetAsync(url, ct);
            if (!resp.IsSuccessStatusCode) return null;

            var bytes = await resp.Content.ReadAsByteArrayAsync(ct);
            if (bytes.Length < 256) return null;

            var path = Path.Combine(_cacheDir, $"yd_{Guid.NewGuid():N}.mp3");
            await File.WriteAllBytesAsync(path, bytes, ct);
            return path;
        }
        catch
        {
            return null;
        }
    }

    private async Task<string?> TryDownloadGoogleTtsAsync(string text, string lang, AccentOption accent, CancellationToken ct)
    {
        try
        {
            var tl = lang switch
            {
                "en" => accent == AccentOption.UkEnglish ? "en-GB" : "en-US",
                "ja" => "ja",
                "ko" => "ko",
                "zh" => "zh-CN",
                _ => lang
            };

            var url = $"https://translate.google.com/translate_tts?ie=UTF-8&client=tw-ob&tl={tl}&q={Uri.EscapeDataString(text)}";
            using var resp = await _httpClient.GetAsync(url, ct);
            if (!resp.IsSuccessStatusCode) return null;

            var bytes = await resp.Content.ReadAsByteArrayAsync(ct);
            if (bytes.Length < 256) return null;

            var path = Path.Combine(_cacheDir, $"gt_{Guid.NewGuid():N}.mp3");
            await File.WriteAllBytesAsync(path, bytes, ct);
            return path;
        }
        catch
        {
            return null;
        }
    }

    private async Task<string?> TrySynthesizeWindowsOfflineAsync(string text, string lang, AccentOption accent, CancellationToken ct)
    {
        try
        {
            using var synth = new SpeechSynthesizer();
            var targetPrefix = lang switch
            {
                "en" => accent == AccentOption.UkEnglish ? "en-GB" : "en-US",
                "zh" => "zh",
                "ja" => "ja",
                "ko" => "ko",
                _ => "en"
            };

            var voice = SpeechSynthesizer.AllVoices
                            .FirstOrDefault(v => v.Language.StartsWith(targetPrefix, StringComparison.OrdinalIgnoreCase))
                        ?? SpeechSynthesizer.AllVoices
                            .FirstOrDefault(v => v.Language.StartsWith(lang, StringComparison.OrdinalIgnoreCase));

            if (voice is not null)
            {
                synth.Voice = voice;
            }

            using var stream = await synth.SynthesizeTextToStreamAsync(text);
            if (ct.IsCancellationRequested) return null;

            var path = Path.Combine(_cacheDir, $"win_{Guid.NewGuid():N}.wav");
            await using var outStream = File.Create(path);
            await stream.AsStreamForRead().CopyToAsync(outStream, ct);
            return path;
        }
        catch
        {
            return null;
        }
    }

    private async Task PlayFileOnDispatcherAsync(string filePath)
    {
        await System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
        {
            _player ??= CreateMediaPlayer();
            _player.Stop();
            _player.Close();
            _player.Open(new Uri(filePath, UriKind.Absolute));
            _player.Play();
        });
    }

    private MediaPlayer CreateMediaPlayer()
    {
        var player = new MediaPlayer();
        player.MediaEnded += (_, _) => PlaybackStateChanged?.Invoke(false);
        player.MediaFailed += (_, _) => PlaybackStateChanged?.Invoke(false);
        return player;
    }

    private static string CleanTextForSpeech(string text)
    {
        var trimmed = text.Replace("\r", " ").Replace("\n", " ").Trim();
        return trimmed.Length > 500 ? trimmed[..500] : trimmed;
    }

    private static string DetectSpeechLanguage(string text)
    {
        if (text.Any(c => c >= '\u3040' && c <= '\u30FF')) return "ja";
        if (text.Any(c => c >= '\uAC00' && c <= '\uD7AF')) return "ko";
        if (IsPredominantlyChinese(text)) return "zh";
        return "en";
    }

    private static bool IsPredominantlyChinese(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        int cjk = 0;
        int letters = 0;
        foreach (var c in text)
        {
            if (c >= '\u4E00' && c <= '\u9FFF')
            {
                cjk++;
                letters++;
            }
            else if (char.IsLetter(c))
            {
                letters++;
            }
        }

        return letters > 0 && (double)cjk / letters >= 0.35;
    }

    public void Dispose()
    {
        Stop();
        _httpClient.Dispose();

        try
        {
            if (Directory.Exists(_cacheDir))
            {
                Directory.Delete(_cacheDir, recursive: true);
            }
        }
        catch
        {
            // Ignore temp cleanup locks
        }
    }
}
