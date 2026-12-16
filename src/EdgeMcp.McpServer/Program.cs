using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace EdgeMcp.McpServer;

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        if (args.Length > 0 && args[0] is "--version" or "-v" or "version")
        {
            Console.WriteLine(typeof(Program).Assembly.GetName().Version?.ToString(3) ?? "0.1.0");
            return 0;
        }

        var builder = Host.CreateApplicationBuilder(args);
        builder.Logging.ClearProviders();
        builder.Logging.AddConsole(options => options.LogToStandardErrorThreshold = LogLevel.Trace);
        builder.Logging.SetMinimumLevel(LogLevel.Warning);

        builder.Services
            .AddMcpServer(options =>
            {
                options.ServerInfo = new()
                {
                    Name = "edge-mcp",
                    Version = typeof(Program).Assembly.GetName().Version?.ToString() ?? "0.1.0"
                };
                options.ServerInstructions = """
                    Fast Microsoft Edge automation in the agent's own Edge session (separate profile, never the user's browser).

                    For a multi-step task on a page, write a short plan (one control action per step, using visible labels)
                    and call edge_run once; a fast decision model maps each step to a control and the server acts. Text to type
                    goes into values and never reaches the model. Use edge_observe/edge_act for single actions or when a run stops.
                    The session is headless unless edge_mode visible or edge_start visible is used. When a sign-in, captcha or an
                    unclear page needs a human, call edge_handover and tell the user what to do; observe again afterwards.
                    Never grant allowCloud without permission to send the goal, steps and page labels. Do not drive banking,
                    payment or admin pages without explicit instruction.
                    """;
            })
            .WithToolsFromAssembly()
            .WithStdioServerTransport();

        using var host = builder.Build();
        await host.RunAsync();
        return 0;
    }
}
