namespace SUSyphos.Agent;

/// <summary>Which exceptions the agent survives: all but those that leave the process in an unknown state.</summary>
internal static class Recoverable
{
    public static bool Is(Exception exception) => exception is not (OutOfMemoryException or StackOverflowException or AccessViolationException);
}

/// <summary>
/// Safety net for the operational requirements (docs/02-guidelines.md, section 9): when a background service of the agent
/// ends with an unhandled exception, the host stops. Stopped that way the process ended with exit code 0, so the service
/// recovery of Windows (restart on failure) did not start it again and the agent stayed down (lab, 2026-11-30: four
/// agents after a timeout of the live status). When the host stops because a background service failed, the exit code
/// is set to 1, so Windows restarts the service like after the remote action "restart agent service".
/// </summary>
internal sealed partial class BackgroundServiceFailure(IHostApplicationLifetime lifetime, IServiceProvider services, ILogger<BackgroundServiceFailure> logger) : IHostedService
{
    private CancellationTokenRegistration _registration;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _registration = lifetime.ApplicationStopping.Register(() => MarkIfFailed());
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _registration.Dispose();
        return Task.CompletedTask;
    }

    /// <summary>Sets the failure exit code when a background service of the host ended with an exception; true when one did.</summary>
    internal bool MarkIfFailed()
    {
        var failed = services.GetServices<IHostedService>().OfType<BackgroundService>().FirstOrDefault(s => s.ExecuteTask is { IsFaulted: true });
        if (failed is null)
        {
            return false;
        }

        Environment.ExitCode = 1;
        LogFailed(failed.GetType().Name);
        return true;
    }

    [LoggerMessage(Level = LogLevel.Critical, Message = "Background service {Service} failed; the agent ends with an error so Windows restarts the service.")]
    private partial void LogFailed(string service);
}
