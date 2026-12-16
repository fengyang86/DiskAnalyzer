using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace DiskAnalyzer.Mcp;

/// <summary>
/// MCP Server 入口（stdio 传输）。以 "DiskAnalyzer.exe --mcp" 启动，
/// 供 Claude Desktop / Cursor 等 AI 客户端通过 MCP 协议调用本机磁盘能力。
/// 注意：stdout 是协议通道，任何日志必须走 stderr 或不输出。
/// </summary>
public static class McpHost
{
    public static async Task RunAsync(string[] args)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
        {
            Args = args,
            DisableDefaults = true,
        });

        // 关键：清空所有日志提供者，避免污染 stdout（MCP 协议流）。
        builder.Logging.ClearProviders();

        builder.Services
            .AddMcpServer()
            .WithStdioServerTransport()
            .WithToolsFromAssembly(typeof(McpHost).Assembly);

        await builder.Build().RunAsync();
    }
}
