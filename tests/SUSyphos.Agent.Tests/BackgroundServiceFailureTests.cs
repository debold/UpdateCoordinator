using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace SUSyphos.Agent.Tests;

/// <summary>
/// A failed background service ends the agent with exit code 1, so the service recovery of Windows restarts it (lab,
/// 2026-11-30: four agents stopped with exit code 0 and stayed down).
/// </summary>
public sealed class BackgroundServiceFailureTests
{
    private sealed class Failing : BackgroundService
    {
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            await Task.Yield();
            throw new InvalidOperationException("failed on purpose");
        }
    }

    private sealed class Healthy : BackgroundService
    {
        protected override Task ExecuteAsync(CancellationToken stoppingToken) => Task.Delay(Timeout.Infinite, stoppingToken);
    }

    private static IHost Build(bool failing)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddHostedService<BackgroundServiceFailure>();
        builder.Services.AddHostedService<Healthy>();
        if (failing)
        {
            builder.Services.AddHostedService<Failing>();
        }

        return builder.Build();
    }

    [Fact]
    public async Task FailedBackgroundService_StopsTheHost_WithExitCode1()
    {
        var before = Environment.ExitCode;
        try
        {
            Environment.ExitCode = 0;
            using var host = Build(failing: true);

            await host.RunAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

            Assert.Equal(1, Environment.ExitCode);
        }
        finally
        {
            Environment.ExitCode = before;
        }
    }

    [Fact]
    public async Task NormalStop_KeepsExitCode0()
    {
        var before = Environment.ExitCode;
        try
        {
            Environment.ExitCode = 0;
            using var host = Build(failing: false);
            await host.StartAsync(TestContext.Current.CancellationToken);

            await host.StopAsync(TestContext.Current.CancellationToken);

            Assert.Equal(0, Environment.ExitCode);
            Assert.False(host.Services.GetServices<IHostedService>().OfType<BackgroundServiceFailure>().Single().MarkIfFailed());
        }
        finally
        {
            Environment.ExitCode = before;
        }
    }

    [Fact]
    public void Recoverable_IsEverythingButProcessCorruption()
    {
        Assert.True(Recoverable.Is(new Polly.Timeout.TimeoutRejectedException()));
        Assert.True(Recoverable.Is(new InvalidCastException()));
#pragma warning disable CA2201 // Only checked, never thrown.
        Assert.False(Recoverable.Is(new OutOfMemoryException()));
#pragma warning restore CA2201
    }
}
