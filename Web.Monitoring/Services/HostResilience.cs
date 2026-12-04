namespace Web.Monitoring.Services;

/// <summary>
/// The nets under everything else: a request that throws answers with a JSON error instead of a
/// stack trace, and a fault nobody caught is logged rather than swallowed.
/// <para>
/// A monitor is the last thing standing when something else has already fallen over, so the
/// failure mode to design against is not "an exception escapes" but "an exception escapes and
/// takes the process with it". Neither of these prevents a crash; they make sure that when one
/// happens there is a record of it, and that a broken request cannot be mistaken for a broken host.
/// </para>
/// </summary>
public static class HostResilience
{
    /// <summary>
    /// Logs faults that would otherwise end the process without a trace. Neither handler can
    /// prevent a termination - the runtime is explicit about that - but a monitor that dies
    /// silently is indistinguishable from one that was never installed, and on shared hosting
    /// there is no console to have seen it.
    /// </summary>
    public static void RegisterCrashHandlers(ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(logger);

        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            logger.LogCritical(
                args.ExceptionObject as Exception,
                "An unhandled fault reached the top of the host and it is going down. IsRunningTerminating: {Terminating}.",
                args.IsTerminating);

        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            logger.LogError(args.Exception, "A task faulted and nobody was awaiting it; the exception is recorded and the host carries on.");

            // Marking it observed is what stops the finaliser from turning it into a crash. The
            // fault has already been logged, so nothing is lost by carrying on.
            args.SetObserved();
        };
    }

    /// <summary>
    /// Puts the safety net in front of every request. Registered first, so it wraps everything
    /// that follows it in the pipeline.
    /// </summary>
    public static IApplicationBuilder UseRequestSafety(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        return app.UseMiddleware<SafeRequestMiddleware>();
    }
}

/// <summary>
/// Turns an exception from any downstream component into a 500 with a JSON body, and leaves a
/// client that hung up alone.
/// </summary>
public sealed class SafeRequestMiddleware
{
    private readonly RequestDelegate _next;
    private readonly ILogger<SafeRequestMiddleware> _logger;

    public SafeRequestMiddleware(RequestDelegate next, ILogger<SafeRequestMiddleware> logger)
    {
        _next = next;
        _logger = logger;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        try
        {
            await _next(context);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            // The client went away mid-request. Nothing failed and nothing should be reported:
            // logging every hung-up probe as an error would fill the log with non-events.
        }
        catch (Exception exception)
        {
            _logger.LogError(
                exception,
                "Unhandled error while handling {Method} {Path}.",
                context.Request.Method, context.Request.Path);

            if (context.Response.HasStarted)
            {
                // Too late to change the answer; the log is all that is left.
                return;
            }

            context.Response.Clear();
            context.Response.StatusCode = StatusCodes.Status500InternalServerError;
            context.Response.ContentType = "application/json; charset=utf-8";

            await context.Response.WriteAsync(
                """{"status":"error","message":"the monitor could not handle this request; see its log"}""");
        }
    }
}