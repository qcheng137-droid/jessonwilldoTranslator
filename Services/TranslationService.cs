using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using QuickLensTranslator.Models;

namespace QuickLensTranslator.Services;

internal sealed class TranslationService : IDisposable
{
    private const string SystemPrompt =
        "You are a concise, accurate desktop translator. " +
        "If the input is predominantly Simplified or Traditional Chinese, translate it into natural, idiomatic English. " +
        "Otherwise, translate it into natural, idiomatic Simplified Chinese. " +
        "For a single word or short phrase, output only the most common concise meanings separated by '；'. " +
        "Output ONLY the translation itself. No explanations, no phonetic transcription, no quotes, no markdown.";

    private readonly ConcurrentDictionary<string, string> _cache = new();
    private HttpClient _httpClient;
    private string _activeProxyKey = string.Empty;

    public TranslationService()
    {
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
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            UseProxy = true
        };

        if (!string.IsNullOrWhiteSpace(proxyUrl))
        {
            handler.Proxy = new WebProxy(proxyUrl);
        }
        else
        {
            handler.Proxy = WebRequest.DefaultWebProxy;
        }

        return new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(30)
        };
    }

    public async IAsyncEnumerable<string> TranslateStreamAsync(
        string text,
        AppSettings settings,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            yield break;
        }

        if (!settings.HasApiKey)
        {
            throw new InvalidOperationException("尚未配置 API Key，请先在托盘右键「设置」中填入 Gemini 或 DeepSeek API Key。");
        }

        UpdateProxy(settings.ProxyUrl);

        var cacheKey = $"{settings.ProviderKind}|{settings.BaseUrl}|{settings.Model}|{text}";
        if (_cache.TryGetValue(cacheKey, out var cached))
        {
            yield return cached;
            yield break;
        }

        var accumulated = new StringBuilder();
        var stream = settings.ProviderKind == ProviderKind.GeminiNative
            ? StreamGeminiNativeAsync(text, settings, ct)
            : StreamOpenAiCompatibleAsync(text, settings, ct);

        await foreach (var delta in stream.WithCancellation(ct))
        {
            if (string.IsNullOrEmpty(delta)) continue;
            accumulated.Append(delta);
            yield return delta;
        }

        var finalText = accumulated.ToString().Trim();
        if (!string.IsNullOrWhiteSpace(finalText))
        {
            if (_cache.Count > 300)
            {
                _cache.Clear();
            }
            _cache[cacheKey] = finalText;
        }
    }

    public async Task<string> TestConnectionAsync(AppSettings candidate, CancellationToken ct = default)
    {
        using var testClient = CreateHttpClient(candidate.ProxyUrl);
        var sb = new StringBuilder();

        if (candidate.ProviderKind == ProviderKind.GeminiNative)
        {
            await foreach (var chunk in StreamGeminiNativeInternalAsync(testClient, "Hello", candidate, ct))
            {
                sb.Append(chunk);
            }
        }
        else
        {
            await foreach (var chunk in StreamOpenAiCompatibleInternalAsync(testClient, "Hello", candidate, ct))
            {
                sb.Append(chunk);
            }
        }

        var result = sb.ToString().Trim();
        if (string.IsNullOrWhiteSpace(result))
        {
            throw new InvalidOperationException("接口返回为空，请检查模型名称和 API Key。");
        }

        return result;
    }

    private IAsyncEnumerable<string> StreamGeminiNativeAsync(string text, AppSettings settings, CancellationToken ct)
        => StreamGeminiNativeInternalAsync(_httpClient, text, settings, ct);

    private IAsyncEnumerable<string> StreamOpenAiCompatibleAsync(string text, AppSettings settings, CancellationToken ct)
        => StreamOpenAiCompatibleInternalAsync(_httpClient, text, settings, ct);

    private static async IAsyncEnumerable<string> StreamGeminiNativeInternalAsync(
        HttpClient client,
        string text,
        AppSettings settings,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var baseUrl = string.IsNullOrWhiteSpace(settings.BaseUrl)
            ? "https://generativelanguage.googleapis.com/v1beta"
            : settings.BaseUrl.TrimEnd('/');
        var model = string.IsNullOrWhiteSpace(settings.Model) ? "gemini-3.5-flash-lite" : settings.Model.Trim();
        var endpoint = $"{baseUrl}/models/{Uri.EscapeDataString(model)}:streamGenerateContent?alt=sse";

        var includeThinkingBudgetZero = model.Contains("2.5", StringComparison.OrdinalIgnoreCase);

        using var response = await SendGeminiRequestAsync(client, endpoint, settings.ApiKey.Trim(), text, includeThinkingBudgetZero, ct);

        HttpResponseMessage activeResponse = response;
        HttpResponseMessage? retryResponse = null;

        try
        {
            if (!activeResponse.IsSuccessStatusCode && includeThinkingBudgetZero && activeResponse.StatusCode == HttpStatusCode.BadRequest)
            {
                retryResponse = await SendGeminiRequestAsync(client, endpoint, settings.ApiKey.Trim(), text, false, ct);
                activeResponse = retryResponse;
            }

            if (!activeResponse.IsSuccessStatusCode)
            {
                var errBody = await activeResponse.Content.ReadAsStringAsync(ct);
                throw new HttpRequestException(FormatApiError(activeResponse.StatusCode, errBody));
            }

            await using var stream = await activeResponse.Content.ReadAsStreamAsync(ct);
            using var reader = new StreamReader(stream, Encoding.UTF8);

            while (!ct.IsCancellationRequested)
            {
                var line = await reader.ReadLineAsync(ct);
                if (line is null) break;
                if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;

                var payload = line[5..].Trim();
                if (string.IsNullOrEmpty(payload) || payload == "[DONE]") continue;

                string? chunk = ExtractGeminiDelta(payload);
                if (!string.IsNullOrEmpty(chunk))
                {
                    yield return chunk;
                }
            }
        }
        finally
        {
            retryResponse?.Dispose();
        }
    }

    private static Task<HttpResponseMessage> SendGeminiRequestAsync(
        HttpClient client,
        string endpoint,
        string apiKey,
        string text,
        bool disableThinking,
        CancellationToken ct)
    {
        var generationConfig = new JsonObject
        {
            ["temperature"] = 0.1,
            ["maxOutputTokens"] = 1024
        };

        if (disableThinking)
        {
            generationConfig["thinkingConfig"] = new JsonObject
            {
                ["thinkingBudget"] = 0
            };
        }

        var body = new JsonObject
        {
            ["systemInstruction"] = new JsonObject
            {
                ["parts"] = new JsonArray
                {
                    new JsonObject { ["text"] = SystemPrompt }
                }
            },
            ["contents"] = new JsonArray
            {
                new JsonObject
                {
                    ["role"] = "user",
                    ["parts"] = new JsonArray
                    {
                        new JsonObject { ["text"] = text }
                    }
                }
            },
            ["generationConfig"] = generationConfig
        };

        var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json")
        };
        request.Headers.Add("x-goog-api-key", apiKey);

        return client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
    }

    private static async IAsyncEnumerable<string> StreamOpenAiCompatibleInternalAsync(
        HttpClient client,
        string text,
        AppSettings settings,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var baseUrl = settings.BaseUrl.TrimEnd('/');
        var endpoint = baseUrl.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase)
            ? baseUrl
            : $"{baseUrl}/chat/completions";

        var body = new JsonObject
        {
            ["model"] = settings.Model.Trim(),
            ["stream"] = true,
            ["temperature"] = 0.1,
            ["messages"] = new JsonArray
            {
                new JsonObject { ["role"] = "system", ["content"] = SystemPrompt },
                new JsonObject { ["role"] = "user", ["content"] = text }
            }
        };

        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json")
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.ApiKey.Trim());

        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode)
        {
            var errBody = await response.Content.ReadAsStringAsync(ct);
            throw new HttpRequestException(FormatApiError(response.StatusCode, errBody));
        }

        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream, Encoding.UTF8);

        while (!ct.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(ct);
            if (line is null) break;
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;

            var payload = line[5..].Trim();
            if (string.IsNullOrEmpty(payload) || payload == "[DONE]") continue;

            string? chunk = ExtractOpenAiDelta(payload);
            if (!string.IsNullOrEmpty(chunk))
            {
                yield return chunk;
            }
        }
    }

    private static string? ExtractGeminiDelta(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("candidates", out var candidates) ||
                candidates.GetArrayLength() == 0)
            {
                return null;
            }

            var content = candidates[0].GetProperty("content");
            if (!content.TryGetProperty("parts", out var parts)) return null;

            var sb = new StringBuilder();
            foreach (var part in parts.EnumerateArray())
            {
                // Skip thought parts if any model still emits them
                if (part.TryGetProperty("thought", out var isThought) && isThought.ValueKind == JsonValueKind.True)
                {
                    continue;
                }

                if (part.TryGetProperty("text", out var textElem) && textElem.ValueKind == JsonValueKind.String)
                {
                    sb.Append(textElem.GetString());
                }
            }

            return sb.Length > 0 ? sb.ToString() : null;
        }
        catch
        {
            return null;
        }
    }

    private static string? ExtractOpenAiDelta(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("choices", out var choices) ||
                choices.GetArrayLength() == 0)
            {
                return null;
            }

            if (choices[0].TryGetProperty("delta", out var delta) &&
                delta.TryGetProperty("content", out var content) &&
                content.ValueKind == JsonValueKind.String)
            {
                return content.GetString();
            }

            return null;
        }
        catch
        {
            return null;
        }
    }

    private static string FormatApiError(HttpStatusCode code, string rawBody)
    {
        var shortMsg = rawBody;
        try
        {
            using var doc = JsonDocument.Parse(rawBody);
            if (doc.RootElement.TryGetProperty("error", out var err) &&
                err.TryGetProperty("message", out var msg))
            {
                shortMsg = msg.GetString() ?? rawBody;
            }
        }
        catch
        {
            // Keep raw body
        }

        if (shortMsg.Length > 180)
        {
            shortMsg = shortMsg[..180] + "...";
        }

        return code switch
        {
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => $"API Key 无效或无权限 ({(int)code})：{shortMsg}",
            HttpStatusCode.TooManyRequests => $"触发免费层速率限制 (429)，请稍候几秒再试。",
            _ => $"翻译请求失败 ({(int)code})：{shortMsg}"
        };
    }

    public void Dispose()
    {
        _httpClient.Dispose();
    }
}
