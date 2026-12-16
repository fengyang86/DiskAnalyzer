using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DiskAnalyzer.Services.Ai;

/// <summary>
/// AI 诊断助手的模型连接配置（OpenAI 兼容接口）。
/// 默认指向 DeepSeek；也可以填 OpenAI、Ollama、LM Studio、vLLM 等任意 OpenAI 兼容端点。
/// 安全约定：ApiKey 只保存在本机设置文件里，不写日志、不在 UI 中回显完整值。
/// </summary>
public sealed class AiSettings
{
    public const string DefaultEndpoint = "https://api.deepseek.com";
    public const string DefaultModel = "deepseek-chat";

    /// <summary>端点基地址。DeepSeek 用 https://api.deepseek.com；OpenAI 用 https://api.openai.com/v1；
    /// Ollama 用 http://localhost:11434/v1。请求路径统一为 {Endpoint 去尾斜杠}/chat/completions。</summary>
    [JsonPropertyName("endpoint")]
    public string Endpoint { get; set; } = DefaultEndpoint;

    /// <summary>模型名称，例如 deepseek-chat / gpt-4o-mini / qwen2.5:7b。</summary>
    [JsonPropertyName("model")]
    public string Model { get; set; } = DefaultModel;

    /// <summary>API Key。本地回环端点（localhost / 127.0.0.1 / ::1）允许留空。</summary>
    [JsonPropertyName("apiKey")]
    public string ApiKey { get; set; } = "";

    /// <summary>Endpoint 是否为合法 http(s) 绝对地址。</summary>
    [JsonIgnore]
    public bool IsEndpointValid => TryParseEndpoint(Endpoint, out _);

    /// <summary>Endpoint 是否指向本机回环地址（本地模型不需要 API Key）。</summary>
    [JsonIgnore]
    public bool IsLocalEndpoint => TryParseEndpoint(Endpoint, out var uri) && uri.IsLoopback;

    /// <summary>当前配置是否需要 API Key（非回环端点需要）。</summary>
    [JsonIgnore]
    public bool RequiresApiKey => !IsLocalEndpoint;

    /// <summary>是否已可发起对话：Endpoint 合法、Model 非空，且（有 Key 或为本机回环端点）。</summary>
    [JsonIgnore]
    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(Model)
        && IsEndpointValid
        && (!RequiresApiKey || !string.IsNullOrWhiteSpace(ApiKey));

    /// <summary>Chat Completions 完整请求地址（去尾斜杠后追加 /chat/completions）。</summary>
    [JsonIgnore]
    public string ChatCompletionsUrl => BuildChatCompletionsUrl(Endpoint);

    /// <summary>把缺省/空白字段归一化为默认值，并去掉首尾空白（容错：JSON 里可能有 null）。</summary>
    public AiSettings Normalize()
    {
        Endpoint = string.IsNullOrWhiteSpace(Endpoint) ? DefaultEndpoint : Endpoint.Trim().TrimEnd('/');
        Model = string.IsNullOrWhiteSpace(Model) ? DefaultModel : Model.Trim();
        ApiKey = (ApiKey ?? "").Trim();
        return this;
    }

    /// <summary>
    /// 归一化地址并拼接 /chat/completions：
    ///   https://api.deepseek.com        → https://api.deepseek.com/chat/completions
    ///   https://api.deepseek.com/       → https://api.deepseek.com/chat/completions
    ///   https://api.deepseek.com/v1     → https://api.deepseek.com/v1/chat/completions
    ///   https://api.openai.com/v1/      → https://api.openai.com/v1/chat/completions
    ///   http://localhost:11434/v1       → http://localhost:11434/v1/chat/completions
    /// 如果用户已经填了完整的 .../chat/completions，则原样返回，避免重复拼接。
    /// </summary>
    public static string BuildChatCompletionsUrl(string? endpoint)
    {
        var trimmed = (endpoint ?? "").Trim().TrimEnd('/');
        if (trimmed.Length == 0) return "";
        if (trimmed.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase)) return trimmed;
        return trimmed + "/chat/completions";
    }

    private static bool TryParseEndpoint(string? endpoint, out Uri uri)
    {
        uri = null!;
        if (string.IsNullOrWhiteSpace(endpoint)) return false;
        if (!Uri.TryCreate(endpoint.Trim(), UriKind.Absolute, out var parsed)) return false;
        if (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps) return false;
        uri = parsed;
        return true;
    }

    /// <summary>诊断字符串绝不包含 Key 明文。</summary>
    public override string ToString()
        => $"AiSettings(Endpoint={Endpoint}, Model={Model}, ApiKey={(string.IsNullOrEmpty(ApiKey) ? "<empty>" : "***")})";
}

/// <summary>
/// 把 <see cref="AiSettings"/> 读写到本机 JSON 文件（默认 %APPDATA%\DiskAnalyzer\ai-settings.json）。
/// 读取时对缺失文件、损坏 JSON、类型错误全部容错，回退为默认配置，不影响应用启动。
/// </summary>
public sealed class AiSettingsStore
{
    public const string FileName = "ai-settings.json";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
    };

    /// <summary>设置文件完整路径（构造时可注入临时路径用于测试）。</summary>
    public string FilePath { get; }

    /// <summary>默认设置文件位置：%APPDATA%\DiskAnalyzer\ai-settings.json。</summary>
    public static string DefaultPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "DiskAnalyzer", FileName);

    public AiSettingsStore(string? filePath = null)
        => FilePath = string.IsNullOrWhiteSpace(filePath) ? DefaultPath : filePath;

    /// <summary>读取配置；文件不存在或内容损坏时返回默认配置（不抛异常）。</summary>
    public AiSettings Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return new AiSettings();
            var json = File.ReadAllText(FilePath);
            if (string.IsNullOrWhiteSpace(json)) return new AiSettings();
            var loaded = JsonSerializer.Deserialize<AiSettings>(json, JsonOptions);
            return (loaded ?? new AiSettings()).Normalize();
        }
        catch
        {
            // 损坏/无权限/IO 错误一律回退默认配置；应用与本地体检仍可用。
            return new AiSettings();
        }
    }

    /// <summary>保存配置（自动创建目录、覆盖写入）。写失败会抛出异常，由调用方给出提示。</summary>
    public void Save(AiSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var snapshot = new AiSettings
        {
            Endpoint = settings.Endpoint,
            Model = settings.Model,
            ApiKey = settings.ApiKey,
        }.Normalize();

        var fullPath = Path.GetFullPath(FilePath);
        var dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        var json = JsonSerializer.Serialize(snapshot, JsonOptions);
        File.WriteAllText(fullPath, json);
    }
}
