using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DiskAnalyzer.Services;
using DiskAnalyzer.Services.Ai;
using DiskAnalyzer.Localization;

namespace DiskAnalyzer.ViewModels;

/// <summary>对话消息角色（决定 UI 气泡样式）。</summary>
public enum ChatMessageRole
{
    User,
    Assistant,
    System,
    Error,
    ToolActivity,
}

/// <summary>一条可见的聊天消息（纯展示模型，不可变）。</summary>
public sealed class ChatMessage
{
    public ChatMessage(ChatMessageRole role, string text, string? badge = null)
    {
        Role = role;
        Text = text ?? "";
        Badge = badge;
        Timestamp = DateTime.Now;
    }

    public ChatMessageRole Role { get; }
    public string Text { get; }
    /// <summary>可选徽标，例如「本地体检」。</summary>
    public string? Badge { get; }
    public DateTime Timestamp { get; }

    public bool IsUser => Role == ChatMessageRole.User;
    public bool IsAssistant => Role == ChatMessageRole.Assistant;
    public bool IsSystem => Role == ChatMessageRole.System;
    public bool IsError => Role == ChatMessageRole.Error;
    public bool IsToolActivity => Role == ChatMessageRole.ToolActivity;
    public bool HasBadge => !string.IsNullOrWhiteSpace(Badge);
    public string TimeText => Timestamp.ToString("HH:mm");
}

/// <summary>空状态里的建议问题 chip（携带文本与命令，便于 DataTemplate 直接绑定）。</summary>
public sealed class SuggestionChip
{
    public SuggestionChip(string text, ICommand command)
    {
        Text = text;
        Command = command;
    }

    public string Text { get; }
    public ICommand Command { get; }
}

/// <summary>
/// 「AI 诊断助手」页面 ViewModel（只读 copilot，不是通用 agent）。
/// 职责：
///   - 管理对话消息与工具活动展示；
///   - 读取/保存 OpenAI 兼容端点配置（Endpoint / Model / API Key，存本机 JSON）；
///   - 本地体检（不联网、不调用模型）：分析当前路径 + 扫描可清理项 → 确定性中文体检摘要；
///   - 把对话交给 <see cref="IAiChatClient"/>（真实实现只带 3 个只读工具，没有任何删除工具）。
/// 安全边界：本类不提供任何删除/清理命令；删除只在「清理」页由用户确认执行。
/// </summary>
public partial class AssistantViewModel : ObservableObject
{
    private readonly AiSettingsStore _settingsStore;
    private readonly IAiChatClient _chatClient;
    private readonly List<AiChatMessage> _history = new();
    private CancellationTokenSource? _cts;

    /// <summary>可见消息列表（User / Assistant / System / Error / ToolActivity）。</summary>
    public ObservableCollection<ChatMessage> Messages { get; } = new();

    /// <summary>空状态建议问题。</summary>
    public IReadOnlyList<SuggestionChip> Suggestions { get; }

    [ObservableProperty] private string _inputText = "";
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private string _busyText = Loc.T("思考中…");
    [ObservableProperty] private bool _isSettingsOpen;
    [ObservableProperty] private string _endpoint = AiSettings.DefaultEndpoint;
    [ObservableProperty] private string _model = AiSettings.DefaultModel;
    [ObservableProperty] private string _apiKey = "";
    [ObservableProperty] private string _settingsStatus = "";
    [ObservableProperty] private bool _isEmpty = true;

    /// <summary>当前磁盘分析的路径上下文（由主窗口同步；为空时本地体检自动选择默认磁盘）。</summary>
    private string _currentPath = "";
    public string CurrentPath
    {
        get => _currentPath;
        set
        {
            var v = (value ?? "").Trim();
            if (SetProperty(ref _currentPath, v))
            {
                OnPropertyChanged(nameof(ContextText));
            }
        }
    }

    /// <summary>当前路径上下文提示文案。</summary>
    public string ContextText => string.IsNullOrWhiteSpace(CurrentPath)
        ? Loc.T("未指定当前路径 · 本地体检会自动检查第一个可用磁盘")
        : Loc.F("当前路径：{0}", CurrentPath);

    /// <summary>
    /// 设置卡片中的 API Key 明文存储提示。放在这里而不是 XAML 标记扩展参数里，
    /// 是因为文案包含 Windows 路径反斜杠，标记扩展的字符串转义会改变源文 key。
    /// </summary>
    public string ApiKeyNotice => Loc.T("注意：API Key 以明文（未加密）保存在本机 %APPDATA%\\DiskAnalyzer\\ai-settings.json，能读取你用户配置目录的程序都可以读到它；请使用专用低额度 Key（或本地模型如 Ollama），不要在共享电脑上保存高权限 Key。Endpoint 为 localhost / 127.0.0.1 时可留空 Key；对话内容会发往你填写的 Endpoint，不经过本应用的任何服务器。");

    /// <summary>是否已有可用的模型配置（合法 Endpoint + Model + 有 Key 或本机回环端点）。</summary>
    public bool IsConfigured => BuildSettingsSnapshot().IsConfigured;
    public bool IsNotConfigured => !IsConfigured;

    /// <summary>设置卡片是否显示：手动展开，或尚未配置时默认展开引导。</summary>
    public bool IsSettingsVisible => IsSettingsOpen || !IsConfigured;

    /// <summary>
    /// 标题栏状态胶囊文案。表单合法 ≠ 已连通：本地不做联网探测，因此只如实显示
    /// “已配置 · 未验证”，首次请求成功/失败后由对话结果体现真实连通性。
    /// </summary>
    public string StatusPillText => IsConfigured
        ? Loc.F("已配置 {0} · 未验证", Model.Trim())
        : Loc.T("未配置模型 · 仅本地体检可用");

    public bool HasSettingsStatus => !string.IsNullOrWhiteSpace(SettingsStatus);

    public AssistantViewModel() : this(null, null) { }

    /// <param name="settingsStore">设置存储（测试可注入临时文件路径）。</param>
    /// <param name="chatClient">对话客户端（测试可注入假实现；默认使用真实 OpenAI 兼容客户端）。</param>
    public AssistantViewModel(AiSettingsStore? settingsStore, IAiChatClient? chatClient)
    {
        _settingsStore = settingsStore ?? new AiSettingsStore();
        _chatClient = chatClient ?? new AiChatService(
            () => BuildSettingsSnapshot(),
            contextProvider: () => CurrentPath);

        LoadSettings();

        Suggestions = new List<SuggestionChip>
        {
            new(Loc.T("C 盘为什么越来越满？"), SendSuggestionCommand),
            new(Loc.T("现在能安全清理什么？"), SendSuggestionCommand),
            new(Loc.T("哪些清理规则是实测验证过的？"), SendSuggestionCommand),
        };

        NotifyConfigChanged();
    }

    // ───────────────────────────── 属性联动 ─────────────────────────────

    partial void OnEndpointChanged(string value) => NotifyConfigChanged();
    partial void OnModelChanged(string value) => NotifyConfigChanged();
    partial void OnApiKeyChanged(string value) => NotifyConfigChanged();

    partial void OnInputTextChanged(string value) => SendCommand.NotifyCanExecuteChanged();

    partial void OnIsBusyChanged(bool value)
    {
        SendCommand.NotifyCanExecuteChanged();
        QuickCheckCommand.NotifyCanExecuteChanged();
        ClearChatCommand.NotifyCanExecuteChanged();
    }

    partial void OnIsEmptyChanged(bool value) => ClearChatCommand.NotifyCanExecuteChanged();
    partial void OnIsSettingsOpenChanged(bool value) => OnPropertyChanged(nameof(IsSettingsVisible));
    partial void OnSettingsStatusChanged(string value) => OnPropertyChanged(nameof(HasSettingsStatus));

    private void NotifyConfigChanged()
    {
        OnPropertyChanged(nameof(IsConfigured));
        OnPropertyChanged(nameof(IsNotConfigured));
        OnPropertyChanged(nameof(IsSettingsVisible));
        OnPropertyChanged(nameof(StatusPillText));
        SendCommand.NotifyCanExecuteChanged();
    }

    private void LoadSettings()
    {
        var settings = _settingsStore.Load();
        Endpoint = settings.Endpoint;
        Model = settings.Model;
        ApiKey = settings.ApiKey;
        SettingsStatus = "";
    }

    /// <summary>当前表单值快照（不自动补默认值：清空 Endpoint 应视为未配置，而不是悄悄回退默认值）。</summary>
    private AiSettings BuildSettingsSnapshot() => new()
    {
        Endpoint = (Endpoint ?? "").Trim().TrimEnd('/'),
        Model = (Model ?? "").Trim(),
        ApiKey = (ApiKey ?? "").Trim(),
    };

    // ───────────────────────────── 设置 ─────────────────────────────

    [RelayCommand]
    private void ToggleSettings()
    {
        if (!IsConfigured)
        {
            IsSettingsOpen = true;
            return;
        }
        IsSettingsOpen = !IsSettingsOpen;
    }

    [RelayCommand]
    private void SaveSettings()
    {
        var snapshot = BuildSettingsSnapshot();
        if (string.IsNullOrWhiteSpace(snapshot.Endpoint))
        {
            SettingsStatus = Loc.T("保存失败：Endpoint 不能为空（例如 https://api.deepseek.com 或 http://localhost:11434/v1）。");
            return;
        }
        if (!snapshot.IsEndpointValid)
        {
            SettingsStatus = Loc.T("保存失败：Endpoint 需为 http:// 或 https:// 开头的完整地址（例如 https://api.deepseek.com 或 http://localhost:11434/v1）。");
            return;
        }
        if (string.IsNullOrWhiteSpace(snapshot.Model))
        {
            SettingsStatus = Loc.T("保存失败：Model 不能为空（例如 deepseek-chat / gpt-4o-mini / qwen2.5:7b）。");
            return;
        }

        try
        {
            _settingsStore.Save(snapshot);
            Endpoint = snapshot.Endpoint;
            Model = snapshot.Model;
            ApiKey = snapshot.ApiKey;
            SettingsStatus = snapshot.IsConfigured
                ? Loc.T("已保存到本机（%APPDATA%\\DiskAnalyzer\\ai-settings.json），可以开始提问了。")
                : Loc.T("已保存，但还不能发起对话：远程端点需要填写 API Key；使用本地模型可填 http://localhost:11434/v1 并留空 Key。");
            if (snapshot.IsConfigured) IsSettingsOpen = false;
        }
        catch (Exception ex)
        {
            SettingsStatus = Loc.F("保存失败：{0}", ex.Message);
        }
    }

    // ───────────────────────────── 对话 ─────────────────────────────

    private bool CanSend() => !IsBusy && IsConfigured && !string.IsNullOrWhiteSpace(InputText);

    [RelayCommand(CanExecute = nameof(CanSend))]
    private async Task SendAsync()
    {
        var text = (InputText ?? "").Trim();
        if (text.Length == 0 || IsBusy) return;

        if (!IsConfigured)
        {
            IsSettingsOpen = true;
            AddMessage(ChatMessageRole.System, Loc.T("尚未配置模型：请先在设置中填写 Endpoint / Model / API Key；只想了解本机概况可以直接点「本地体检」。"));
            return;
        }

        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        var token = _cts.Token;

        IsBusy = true;
        BusyText = Loc.T("思考中…");
        InputText = "";
        AddMessage(ChatMessageRole.User, text);
        _history.Add(AiChatMessage.User(text));

        try
        {
            var response = await _chatClient.SendAsync(_history.ToArray(), token);

            if (response.ToolTrace is { Count: > 0 })
            {
                foreach (var trace in response.ToolTrace)
                    AddMessage(ChatMessageRole.ToolActivity, FormatToolTrace(trace));
            }

            var content = (response.Content ?? "").Trim();
            if (content.Length == 0)
            {
                RemovePendingUserFromHistory();
                AddMessage(ChatMessageRole.Assistant, Loc.T("模型没有返回文字说明，请换个问法再试；也可以先点右上角「本地体检」查看本机概况。"));
            }
            else
            {
                AddMessage(ChatMessageRole.Assistant, content);
                _history.Add(AiChatMessage.Assistant(content));
            }
        }
        catch (OperationCanceledException)
        {
            RemovePendingUserFromHistory();
            AddMessage(ChatMessageRole.System, Loc.T("已取消本次提问。"));
        }
        catch (AiChatException ex)
        {
            RemovePendingUserFromHistory();
            AddMessage(ChatMessageRole.Error,
                string.IsNullOrWhiteSpace(ex.Message) ? Loc.T("AI 请求失败，请稍后再试。") : ex.Message);
        }
        catch (Exception ex)
        {
            RemovePendingUserFromHistory();
            AddMessage(ChatMessageRole.Error,
                Loc.F("发生未预期的错误：{0}。可以先用「本地体检」，或检查设置后重试。", ex.Message));
        }
        finally
        {
            _cts?.Dispose();
            _cts = null;
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void Cancel()
    {
        _cts?.Cancel();
    }

    [RelayCommand]
    private void SendSuggestion(string? suggestion)
    {
        var text = (suggestion ?? "").Trim();
        if (text.Length == 0 || IsBusy) return;

        InputText = text;
        if (!IsConfigured)
        {
            IsSettingsOpen = true;
            SettingsStatus = Loc.T("填写 Endpoint / Model / API Key 并保存后即可提问；也可以直接使用「本地体检」。");
            return;
        }
        if (SendCommand.CanExecute(null)) SendCommand.Execute(null);
    }

    private bool CanClear() => !IsBusy && !IsEmpty;

    [RelayCommand(CanExecute = nameof(CanClear))]
    private void ClearChat()
    {
        if (IsBusy) return;
        Messages.Clear();
        _history.Clear();
        IsEmpty = true;
    }

    // ───────────────────────────── 本地体检（无需模型） ─────────────────────────────

    private bool CanQuickCheck() => !IsBusy;

    /// <summary>
    /// 本地体检：不联网、不调用模型。分析当前路径（未指定/不存在时自动选择默认磁盘）并扫描可清理项，
    /// 生成确定性的中文摘要。随时可用，是未配置模型时的兜底能力。
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanQuickCheck))]
    private async Task QuickCheckAsync()
    {
        if (IsBusy) return;

        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        var token = _cts.Token;

        IsBusy = true;
        BusyText = Loc.T("正在本地体检（分析目录占用 + 扫描可清理项）…");

        try
        {
            var (path, usedFallback) = ResolveQuickCheckPath();
            var (analysis, analysisError, scan, scanError) = await Task.Run(async () =>
            {
                var (a, ae) = await DiskOperations.AnalyzeDiskAsync(path, 10, token).ConfigureAwait(false);
                var (s, se) = await DiskOperations.ScanGarbageAsync(null, token).ConfigureAwait(false);
                return (a, ae, s, se);
            }, token);

            var report = LocalHealthReport.Build(path, analysis, analysisError, scan, scanError, usedFallback);
            AddMessage(ChatMessageRole.Assistant, report, Loc.T("本地体检"));
            // 把体检摘要放进上下文：用户追问时模型可以直接引用这些本机事实，减少重复扫描。
            _history.Add(AiChatMessage.Assistant(report));
        }
        catch (OperationCanceledException)
        {
            AddMessage(ChatMessageRole.System, Loc.T("本地体检已取消。"));
        }
        catch (Exception ex)
        {
            AddMessage(ChatMessageRole.Error,
                Loc.F("本地体检失败：{0}。请稍后重试，或检查目录是否可访问。", ex.Message));
        }
        finally
        {
            _cts?.Dispose();
            _cts = null;
            IsBusy = false;
        }
    }

    /// <summary>
    /// 本地体检的路径选择：CurrentPath（存在时）→ 第一个可用固定磁盘根目录 → 用户主目录 → C:\。
    /// </summary>
    internal (string Path, bool UsedFallback) ResolveQuickCheckPath()
    {
        var current = (CurrentPath ?? "").Trim();
        if (current.Length > 0 && Directory.Exists(current)) return (current, false);

        try
        {
            var drive = DriveInfo.GetDrives()
                .Where(d => d.IsReady && d.DriveType == DriveType.Fixed)
                .OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault();
            if (drive is not null && Directory.Exists(drive.RootDirectory.FullName))
                return (drive.RootDirectory.FullName, true);
        }
        catch
        {
            // 忽略磁盘枚举失败，继续回退。
        }

        try
        {
            var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrWhiteSpace(profile) && Directory.Exists(profile))
                return (profile, true);
        }
        catch
        {
            // 忽略，最终回退到 C:\。
        }

        return (@"C:\", true);
    }

    // ───────────────────────────── 内部工具 ─────────────────────────────

    private void AddMessage(ChatMessageRole role, string text, string? badge = null)
    {
        Messages.Add(new ChatMessage(role, text, badge));
        if (IsEmpty) IsEmpty = false;
    }

    private void RemovePendingUserFromHistory()
    {
        if (_history.Count > 0 && _history[^1].Role == AiChatMessage.UserRole)
            _history.RemoveAt(_history.Count - 1);
    }

    private static string FormatToolTrace(AiToolTrace trace)
    {
        var suffix = trace.IsError ? Loc.T("（失败）") : "";
        return $"{trace.Name} · {trace.ArgumentsSummary} → {trace.ResultSummary}{suffix}";
    }
}
