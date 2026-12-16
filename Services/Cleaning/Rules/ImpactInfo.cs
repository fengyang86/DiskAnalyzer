using System.Collections.Generic;

namespace DiskAnalyzer.Services.Cleaning.Rules;

/// <summary>
/// 清理影响的结构化说明，用于清理前确认页：
/// 告诉用户"删什么、影响什么、是否可恢复"，与 RiskLevel 一起驱动确认强度。
/// </summary>
public sealed class ImpactInfo
{
    /// <summary>删除后会发生什么（一句话）。</summary>
    public string After { get; init; } = "";

    /// <summary>警告列表（逐条展示）。</summary>
    public List<string> Warnings { get; init; } = new();

    /// <summary>是否不可恢复（如回收站永久删除）。</summary>
    public bool Irreversible { get; init; }

    /// <summary>是否受运行中进程影响（如浏览器缓存需先关闭浏览器）。</summary>
    public bool AffectsRunningApps { get; init; }
}
