using Avalonia;
using System;
using System.IO;
using System.Linq;
using DiskAnalyzer.Cli;
using DiskAnalyzer.Localization;
using DiskAnalyzer.Mcp;

namespace DiskAnalyzer;

sealed class Program
{
    // Initialization code. Don't use any Avalonia, third-party APIs or any
    // SynchronizationContext-reliant code before AppMain is called: things aren't initialized
    // yet and stuff might break.
    [STAThread]
    public static void Main(string[] args)
    {
        // Resolve the UI language before any CLI / MCP / GUI text is produced.
        Loc.Initialize();

        // MCP 模式：以 stdio 提供磁盘能力给 AI 客户端（无 UI）。
        if (args.Any(a => string.Equals(a, "--mcp", StringComparison.OrdinalIgnoreCase)))
        {
            McpHost.RunAsync(args).GetAwaiter().GetResult();
            return;
        }

        // CLI 模式：--scan / --scan-garbage / --list-rules / --clean / --help 等（无 UI）。
        if (CliCommands.IsCliInvocation(args))
        {
            ConsoleBridge.EnsureAttached();
            var code = CliCommands.RunAsync(args, Console.Out, Console.Error).GetAwaiter().GetResult();
            Environment.ExitCode = code;
            return;
        }

        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    // Avalonia configuration, don't remove; also used by visual designer.
    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
#if DEBUG
            .WithDeveloperTools()
#endif
            .WithInterFont()
            .LogToTrace();
}
