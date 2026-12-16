using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace DiskAnalyzer.Services.Ai;

/// <summary>发给模型的对话消息（OpenAI 角色：user / assistant）。</summary>
public sealed record AiChatMessage(string Role, string Content)
{
    public const string UserRole = "user";
    public const string AssistantRole = "assistant";

    public static AiChatMessage User(string content) => new(UserRole, content ?? "");
    public static AiChatMessage Assistant(string content) => new(AssistantRole, content ?? "");
}

/// <summary>一次只读工具调用的精简轨迹（用于 UI 展示工具活动，不进入模型上下文）。</summary>
public sealed record AiToolTrace(string Name, string ArgumentsSummary, string ResultSummary, bool IsError = false);

/// <summary>一次完整提问的最终结果：助手文本 + 期间发生的只读工具调用轨迹。</summary>
public sealed record AiChatResponse(string Content, IReadOnlyList<AiToolTrace> ToolTrace);

/// <summary>
/// AI 对话客户端抽象：ViewModel 与测试都依赖这个接口。
/// 实现负责「OpenAI 兼容 Chat Completions + 只读工具循环」，调用方只关心最终文本与工具轨迹。
/// </summary>
public interface IAiChatClient
{
    /// <summary>发送对话历史（user/assistant 文本），内部完成只读工具调用循环后返回最终回答。</summary>
    Task<AiChatResponse> SendAsync(IReadOnlyList<AiChatMessage> history, CancellationToken cancellationToken);
}

/// <summary>可直接展示给用户的中文错误（未配置 Key、鉴权失败、超时、网络异常等）。</summary>
public sealed class AiChatException : Exception
{
    public AiChatException(string message) : base(message) { }
    public AiChatException(string message, Exception innerException) : base(message, innerException) { }
}

/// <summary>注册给模型的单个工具定义。</summary>
public sealed record AiToolDefinition(string Name, string Description, string ParametersJson);

/// <summary>只读工具执行结果（作为 role=tool 的内容回填给模型）。</summary>
public sealed record AiToolResult(string Content, bool IsError = false);