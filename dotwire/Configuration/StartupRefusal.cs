using System.Security.Authentication;

namespace Dotwire.Configuration;

public static class StartupRefusal
{
    public const string PostgresTlsHint =
        "Postgres TLS handshake failed. dotwire requires PostgreSQL 18+ with ssl_groups=X25519MLKEM768.";

    public static T Guard<T>(ILoggerFactory loggers, Func<T> check)
    {
        try
        {
            return check();
        }
        catch (InvalidOperationException ex)
        {
            Log(loggers, ex.Message);
            throw;
        }
    }
    
    public static void Guard(ILoggerFactory loggers, Action check) => Guard(loggers, () => { check(); return true; });

    public static void Log(ILoggerFactory loggers, string reason)
    {
        loggers.CreateLogger("Dotwire.Startup").LogCritical("dotwire refused to start. Reason: {Reason}", reason);
        loggers.Dispose();
    }
    public static bool IsTlsHandshakeFailure(Exception? ex)
    {
        for (; ex is not null; ex = ex.InnerException)
            if (ex is AuthenticationException)
                return true;
        return false;
    }
}

public sealed class StartupRefusedException(string reason) : InvalidOperationException(reason);
