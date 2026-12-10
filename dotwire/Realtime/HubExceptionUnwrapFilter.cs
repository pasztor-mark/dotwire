using System.Reflection;
using System.Runtime.ExceptionServices;
using Microsoft.AspNetCore.SignalR;

namespace Dotwire.Realtime;

public sealed class HubExceptionUnwrapFilter(ILogger<HubExceptionUnwrapFilter> logger) : IHubFilter
{
    public async ValueTask<object?> InvokeMethodAsync(
        HubInvocationContext invocationContext, Func<HubInvocationContext, ValueTask<object?>> next)
    {
        try
        {
            return await next(invocationContext);
        }
        catch (Exception ex)
        {
            var actual = ex is TargetInvocationException { InnerException: { } inner } ? inner : ex;
            if (actual is not (HubException or OperationCanceledException))
                logger.LogError("Hub method {Method} failed ({ErrorType}): {Error}",
                    invocationContext.HubMethodName, actual.GetType().Name, actual.Message);

            if (ReferenceEquals(actual, ex))
                throw;
            ExceptionDispatchInfo.Throw(actual);
            return null;
        }
    }
}
