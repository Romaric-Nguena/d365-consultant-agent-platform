using D365ConsultantAgent.Mcp;
using Serilog;
using Serilog.Events;

// Logs always go to stderr: in stdio mode, stdout carries the MCP protocol and must stay clean.
Log.Logger = new LoggerConfiguration()
    .MinimumLevel.Information()
    .MinimumLevel.Override("Microsoft.AspNetCore", LogEventLevel.Warning)
    .WriteTo.Console(standardErrorFromLevel: LogEventLevel.Verbose)
    .CreateLogger();

try
{
    if (args.Contains("--stdio"))
    {
        await McpAppFactory.RunStdioAsync(args);
    }
    else
    {
        await McpAppFactory.BuildHttpApp(args).RunAsync();
    }

    return 0;
}
catch (Exception ex)
{
    Log.Fatal(ex, "D365ConsultantAgent.Mcp terminated unexpectedly");
    return 1;
}
finally
{
    Log.CloseAndFlush();
}

/// <summary>Exposes the entry point to integration tests.</summary>
public partial class Program
{
}
