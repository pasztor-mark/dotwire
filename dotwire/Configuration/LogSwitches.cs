using Microsoft.Extensions.Logging.Console;

namespace Dotwire.Configuration;

public static class LogSwitches
{
    public const string AspNetCoreCategory = "Microsoft.AspNetCore";
    public const string HubDispatcherCategory = "Microsoft.AspNetCore.SignalR.Internal.DefaultHubDispatcher";
    public const string RequestUrlCategory = "Microsoft.AspNetCore.Hosting.Diagnostics";

    public static void Apply(ILoggingBuilder logging, DotwireOptions options, IConfiguration configuration)
    {
        if (options.DisableAllLogging)
        {
            logging.ClearProviders();
            logging.SetMinimumLevel(LogLevel.None);
            logging.AddFilter(null, LogLevel.None);
            return;
        }

        if (configuration[$"Logging:LogLevel:{AspNetCoreCategory}"] is null)
            logging.AddFilter(AspNetCoreCategory, LogLevel.Warning);

        if (configuration[$"Logging:LogLevel:{HubDispatcherCategory}"] is null)
            logging.AddFilter(HubDispatcherCategory, LogLevel.None);

        NeverLogRequestUrls(logging);

        if (options.DisableDebugLogging)
        {
            logging.SetMinimumLevel(LogLevel.Warning);
            logging.AddFilter(null, LogLevel.Warning);
        }
    }

    private static void NeverLogRequestUrls(ILoggingBuilder logging)
    {
        logging.AddFilter(RequestUrlCategory, LogLevel.Warning);
        logging.AddFilter<ConsoleLoggerProvider>(RequestUrlCategory, LogLevel.Warning);
    }
}
