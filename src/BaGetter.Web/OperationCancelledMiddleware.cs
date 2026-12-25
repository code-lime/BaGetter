using System;
using System.Net;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Serilog;

namespace BaGetter.Web;

/// <summary>
/// Captures <see cref="OperationCanceledException" /> and converts to HTTP 409 response.
/// </summary>
/// <remarks>Based off: <see href="https://github.com/aspnet/AspNetCore/blob/28157e62597bf0e043bc7e937e44c5ec81946b83/src/Middleware/Diagnostics/src/DeveloperExceptionPage/DeveloperExceptionPageMiddleware.cs"/></remarks>
public class OperationCancelledMiddleware(RequestDelegate next, ILogger logger)
{
    public async Task Invoke(HttpContext context)
    {
        try
        {
            await next(context);
        }
        catch (Exception e) when (ShouldHandleException(context, e))
        {
            try
            {
                logger.InterpolatedWarning($"Request cancelled");

                context.Response.Clear();
                context.Response.StatusCode = (int)HttpStatusCode.Conflict;
                return;
            }
            catch (Exception)
            {
                // If there's an exception, rethrow the original exception.
            }

            throw;
        }

        bool ShouldHandleException(HttpContext ctx, Exception e)
        {
            if (ctx.Response.HasStarted) return false;

            if (e is OperationCanceledException) return true;
            if (e.InnerException is OperationCanceledException) return true;

            return false;
        }
    }
}
