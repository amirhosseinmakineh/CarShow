using Microsoft.AspNetCore.Mvc;

namespace CarShow.Diagnostics;

public sealed class ApiExceptionMiddleware(RequestDelegate next, ILogger<ApiExceptionMiddleware> logger)
{
    public async Task InvokeAsync(HttpContext context)
    {
        try
        {
            await next(context);
        }
        catch (Exception exception) when (context.Request.Path.StartsWithSegments("/api")
            && !context.Response.HasStarted && !context.RequestAborted.IsCancellationRequested)
        {
            var status = exception is BadHttpRequestException badRequest
                ? badRequest.StatusCode : StatusCodes.Status500InternalServerError;
            logger.Log(status >= 500 ? LogLevel.Error : LogLevel.Warning,
                "Unhandled API exception {ExceptionType}, status {StatusCode}, trace {TraceId}",
                exception.GetType().Name, status, context.TraceIdentifier);

            context.Response.Clear();
            context.Response.StatusCode = status;
            context.Response.Headers["Cache-Control"] = "no-store";
            var problem = new ProblemDetails
            {
                Status = status,
                Title = status >= 500 ? "An unexpected server error occurred." : "The request could not be processed."
            };
            problem.Extensions["traceId"] = context.TraceIdentifier;
            await context.Response.WriteAsJsonAsync(problem, options: null,
                contentType: "application/problem+json", cancellationToken: context.RequestAborted);
        }
    }
}
