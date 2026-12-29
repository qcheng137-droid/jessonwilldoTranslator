using System.Text.Json.Serialization;

namespace QuickLensTranslator.Models;

public enum ProviderKind
{
    GeminiNative,
    OpenAiCompatible
}

public enum TriggerKeyOption
{
    Alt,
    RightAlt,
    Ctrl,
    Shift,
    MouseXButton1,
    MouseXButton2
}

public enum AccentOption
{
    UsEnglish,
    UkEnglish
}

public sealed class AppSettings
{
    public string PresetId { get; set; } = "gemini-flash-lite";
    public ProviderKind ProviderKind { get; set; } = ProviderKind.GeminiNative;
    public string BaseUrl { get; set; } = "https://generativelanguage.googleapis.com/v1beta";
    public string Model { get; set; } = "gemini-3.5-flash-lite";
    public string ApiKey { get; set; } = string.Empty;
    public string ProxyUrl { get; set; } = string.Empty;

    public TriggerKeyOption TriggerKey { get; set; } = TriggerKeyOption.Alt;
    public bool AutoTranslateOnMouseSelect { get; set; } = false;
    public int HoverDelayMs { get; set; } = 260;

    public AccentOption EnglishAccent { get; set; } = AccentOption.UsEnglish;
    public bool AutoStartWithWindows { get; set; } = false;
    public bool IsFirstRun { get; set; } = true;

    [JsonIgnore]
    public bool HasApiKey => !string.IsNullOrWhiteSpace(ApiKey);

    public AppSettings Clone() => new()
    {
        PresetId = PresetId,
        ProviderKind = ProviderKind,
        BaseUrl = BaseUrl,
        Model = Model,
        ApiKey = ApiKey,
        ProxyUrl = ProxyUrl,
        TriggerKey = TriggerKey,
        AutoTranslateOnMouseSelect = AutoTranslateOnMouseSelect,
        HoverDelayMs = HoverDelayMs,
        EnglishAccent = EnglishAccent,
        AutoStartWithWindows = AutoStartWithWindows,
        IsFirstRun = IsFirstRun
    };
}

public sealed record ProviderPreset(
    string Id,
    string DisplayName,
    ProviderKind Kind,
    string BaseUrl,
    string DefaultModel,
    string HintText)
{
    public static readonly IReadOnlyList<ProviderPreset> All =
    [
        new(
            "gemini-flash-lite",
            "Gemini 3.5 Flash-Lite（推荐 · 免费额度/极速）",
            ProviderKind.GeminiNative,
            "https://generativelanguage.googleapis.com/v1beta",
            "gemini-3.5-flash-lite",
            "在 aistudio.google.com 免费获取 API Key，国内使用需开启系统代理"),
        new(
            "gemini-flash",
            "Gemini 3.5 Flash（均衡高准确度）",
            ProviderKind.GeminiNative,
            "https://generativelanguage.googleapis.com/v1beta",
            "gemini-3.5-flash",
            "在 aistudio.google.com 免费获取 API Key，国内使用需开启系统代理"),
        new(
            "deepseek",
            "DeepSeek（国内直连 · 免代理）",
            ProviderKind.OpenAiCompatible,
            "https://api.deepseek.com/v1",
            "deepseek-chat",
            "在 platform.deepseek.com 获取 API Key，国内无需代理"),
        new(
            "openai",
            "OpenAI（GPT-4o-mini）",
            ProviderKind.OpenAiCompatible,
            "https://api.openai.com/v1",
            "gpt-4o-mini",
            "在 platform.openai.com 获取 API Key"),
        new(
            "custom",
            "自定义 OpenAI 兼容接口",
            ProviderKind.OpenAiCompatible,
            "https://api.siliconflow.cn/v1",
            "Qwen/Qwen2.5-7B-Instruct",
            "支持硅基流动、火山方舟、Ollama 等任意 /chat/completions 接口")
    ];
}
