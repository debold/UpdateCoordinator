using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Http.Resilience;
using Microsoft.Extensions.Options;
using Microsoft.Win32;

using SUSyphos.Agent.Actions;
using SUSyphos.Agent.Communication;
using SUSyphos.Agent.Configuration;
using SUSyphos.Agent.Identity;
using SUSyphos.Agent.Installation;
using SUSyphos.Agent.Inventory;
using SUSyphos.Agent.Trust;
using SUSyphos.Agent.Updates;
using SUSyphos.Common;
using SUSyphos.Common.Logging;

namespace SUSyphos.Agent;

/// <summary>
/// Builds the agent host. Kept separate from Program so the composition can be tested.
/// </summary>
internal static class AgentHostBuilder
{
    public const string ServiceName = "SUSyphos.Agent";

    public static HostApplicationBuilder Create(string[] args)
    {
        var builder = Host.CreateApplicationBuilder(args);

        // Central agent settings: above the agent's own files, below the registry (installer and policy keys).
        var settingsFile = new ProtectedJsonFile<Dictionary<string, string>>(
            new ProtectedFile(CentralSettings.DefaultPath, "SUSyphos.Agent.CentralSettings.v1", Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance),
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
        var centralSettings = new CentralSettingsSource(CentralSettings.LoadSaved(settingsFile));
        ((IConfigurationBuilder)builder.Configuration).Add(centralSettings);
        builder.Services.AddSingleton(centralSettings.Provider);
        builder.Services.AddSingleton(settingsFile);
        builder.Configuration.AddAgentRegistry(Registry.LocalMachine);
        builder.Services.AddWindowsService(options => options.ServiceName = ServiceName);
        var logDirectory = builder.Configuration[$"{FileLoggingOptions.SectionName}:Directory"] is { Length: > 0 } configured ? configured : Path.Combine(DataPaths.Agent, "Logs");
        builder.Services.AddRollingFileLogging(builder.Configuration, Path.Combine(DataPaths.Agent, "Logs"), "agent");
        builder.Services.AddSingleton<ILogCollector>(services => new LogCollector(logDirectory, services.GetRequiredService<TimeProvider>(), LogCollector.ServerParts(logDirectory, services.GetRequiredService<TimeProvider>()), () => services.GetRequiredService<Diagnostics.AgentDebugMode>().IsActive));
        builder.Services.AddAgent(builder.Configuration);
        return builder;
    }

    public static IServiceCollection AddAgent(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<CentralServerOptions>()
            .Bind(configuration.GetSection(CentralServerOptions.SectionName))
            .ValidateDataAnnotations()
            .ValidateOnStart();

        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<Status.ActivityTracker>();
        services.TryAddSingleton(_ => new CentralSettingsProvider(null));
        services.AddSingleton(provider => new CentralSettings(
            provider.GetRequiredService<CentralSettingsProvider>(),
            provider.GetService<ProtectedJsonFile<Dictionary<string, string>>>(),
            provider.GetService<IServiceRestarter>(),
            provider.GetRequiredService<ILogger<CentralSettings>>()));
        services.AddSingleton(provider => new AppliedSettingsReport(configuration, provider.GetRequiredService<CentralSettingsProvider>()));
        services.AddSingleton<ISystemProbe, WindowsSystemProbe>();
        services.AddSingleton<IAgentEnvironment, AgentEnvironment>();

        services.AddOptions<InventoryOptions>()
            .Bind(configuration.GetSection(InventoryOptions.SectionName))
            .ValidateDataAnnotations()
            .ValidateOnStart();
        services.AddSingleton<IInstalledUpdateSource, WuaInstalledUpdateSource>();
        services.AddSingleton<RoleDetector>();
        services.AddSingleton<IEsuProbe, WmiEsuProbe>();
        services.AddSingleton<Diagnostics.AgentDebugMode>();
        services.AddSingleton<IWinGetHelperRunner, WinGetHelperRunner>();
        services.AddSingleton<ISoftwareInventorySource, WinGetHelperInventory>();
        services.AddSingleton<InventoryCollector>();
        services.AddSingleton<InventoryScheduler>();
        services.AddSingleton<IInventoryReporter, InventoryReporter>();
        services.AddSingleton<IRegistryWriter, WindowsRegistryWriter>();
        services.AddSingleton<AutomaticUpdatesManager>();
        services.AddOptions<Trust.SoftwareAgentOptions>().Bind(configuration.GetSection(Trust.SoftwareAgentOptions.SectionName));
        services.AddSingleton<Trust.ICentralCertificateStore, Trust.MachineRootCertificateStore>();
        services.AddSingleton<Trust.IAcceptedCertificateSource>(provider => provider.GetRequiredService<ServerTrust>());
        services.AddSingleton<Trust.CentralCertificateTrust>();
        services.AddSingleton<Trust.ISystemZoneMap, Trust.SystemZoneMap>();
        services.AddSingleton<Trust.CentralZoneTrust>();
        services.AddSingleton<UpdateServiceSelection>();
        services.AddSingleton<IUpdateServiceRegistry, WuaUpdateServiceRegistry>();
        services.AddSingleton<MicrosoftUpdateManager>();

        services.AddOptions<UpdateOptions>()
            .Bind(configuration.GetSection(UpdateOptions.SectionName))
            .ValidateDataAnnotations()
            .ValidateOnStart();
        services.AddSingleton<IDiskSpace, DiskSpace>();
        services.AddSingleton<PreFlightCheck>();
        services.AddSingleton<IAvailableUpdateSearch, WuaAvailableUpdateSearch>();
        services.AddSingleton<IUpdateReporter, UpdateReporter>();
        services.AddSingleton<IReleaseSync, ReleaseSync>();

        services.AddOptions<InstallationOptions>()
            .Bind(configuration.GetSection(InstallationOptions.SectionName))
            .ValidateDataAnnotations()
            .ValidateOnStart();
        services.AddSingleton<WuaUpdateInstaller>();
        // Signed scripts of WinGet packages (Marc, 2026-11-13): verified and run in a job object, the highest revision per
        // package and phase kept DPAPI-protected so an older one never runs again.
        services.AddSingleton<Scripts.IScriptProcess, Scripts.PowerShellScriptProcess>();
        services.AddSingleton<Scripts.IScriptRunner>(provider => new Scripts.ScriptRunner(
            provider.GetRequiredService<Scripts.IScriptClient>(),
            provider.GetRequiredService<Scripts.IScriptProcess>(),
            provider.GetRequiredService<IAgentIdentityStore>(),
            provider.GetRequiredService<ITrustStateStore>(),
            new ProtectedJsonFile<Scripts.ScriptState>(new ProtectedFile(Path.Combine(DataPaths.Agent, "scripts.dat"), "SUSyphos.Agent.Scripts.v1", provider.GetRequiredService<ILogger<Scripts.ScriptRunner>>()), provider.GetRequiredService<ILogger<Scripts.ScriptRunner>>()),
            provider.GetRequiredService<TimeProvider>(),
            provider.GetRequiredService<ILogger<Scripts.ScriptRunner>>()));
        services.AddSingleton<SoftwareInstaller>();
        services.AddSingleton<ISoftwareUninstaller>(provider => provider.GetRequiredService<SoftwareInstaller>());
        services.AddSingleton<IUpdateInstaller, RoutingUpdateInstaller>();
        services.AddSingleton<IWuaUninstall, WuaUninstall>();
        services.AddSingleton<IProcessRunner, ProcessRunner>();
        services.AddSingleton<IDismUninstall, DismUninstall>();
        services.AddSingleton<IUpdateUninstaller, UpdateUninstaller>();
        services.AddSingleton<IInstallationStateStore>(provider => new ProtectedInstallationStateStore(
            ProtectedInstallationStateStore.DefaultPath,
            provider.GetRequiredService<ILogger<ProtectedInstallationStateStore>>()));
        services.AddSingleton<ISystemRestart, ShutdownToolRestart>();
        services.AddSingleton<IServiceRestarter, HostServiceRestarter>();
        services.AddSingleton<IAgentUninstaller>(new MsiAgentUninstaller(Path.Combine(DataPaths.Agent, "uninstall.log")));
        services.AddOptions<ResourceOptions>()
            .Bind(configuration.GetSection(ResourceOptions.SectionName))
            .ValidateDataAnnotations()
            .ValidateOnStart();
        services.AddSingleton<IProcessResources, CurrentProcessResources>();
        services.AddSingleton<ResourceGuard>();
        services.AddSingleton<IActionRunner, ActionRunner>();
        services.AddSingleton<IInstallationRunner, InstallationRunner>();
        services.AddSingleton<IAgentIdentityStore>(provider => new DpapiAgentIdentityStore(
            DpapiAgentIdentityStore.DefaultPath,
            provider.GetRequiredService<ILogger<DpapiAgentIdentityStore>>()));

        services.AddOptions<TrustOptions>().Bind(configuration.GetSection(TrustOptions.SectionName));
        services.AddSingleton<ITrustStateStore>(provider => new ProtectedTrustStateStore(
            ProtectedTrustStateStore.DefaultPath,
            provider.GetRequiredService<ILogger<ProtectedTrustStateStore>>()));
        services.AddSingleton<ITrustBindingFetcher, TrustBindingFetcher>();
        services.AddSingleton<ServerTrust>();
        services.AddSingleton<IServerTrust>(provider => provider.GetRequiredService<ServerTrust>());
        services.AddSingleton<IAgentAddressStore, RegistryAgentAddressStore>();
        services.AddSingleton<IMoveTargetProbe, MoveTargetProbe>();
        services.AddSingleton<ServerMover>();

        services.AddHttpClient<ICentralServerClient, CentralServerClient>((provider, http) =>
                http.BaseAddress = provider.GetRequiredService<IOptions<CentralServerOptions>>().Value.BaseAddress)
            .ConfigurePrimaryHttpMessageHandler(provider => provider.GetRequiredService<ServerTrust>().CreateValidatingHandler())
            .AddStandardResilienceHandler(resilience =>
            {
                // Register is not idempotent and heartbeats repeat anyway, so the main loop handles retries
                // with its own back-off; this handler contributes timeouts and the circuit breaker.
                resilience.Retry.DisableForUnsafeHttpMethods();
            });

        services.AddHttpClient<Scripts.IScriptClient, Scripts.ScriptClient>((provider, http) =>
                http.BaseAddress = provider.GetRequiredService<IOptions<CentralServerOptions>>().Value.BaseAddress)
            .ConfigurePrimaryHttpMessageHandler(provider => provider.GetRequiredService<ServerTrust>().CreateValidatingHandler());

        services.AddOptions<SelfUpdate.AgentUpdateOptions>()
            .Bind(configuration.GetSection(SelfUpdate.AgentUpdateOptions.SectionName))
            .ValidateDataAnnotations()
            .ValidateOnStart();
        services.AddSingleton<SelfUpdate.IAgentUpdateStateStore>(_ => new SelfUpdate.JsonAgentUpdateStateStore(SelfUpdate.JsonAgentUpdateStateStore.DefaultPath));
        services.AddSingleton<SelfUpdate.IPackageInstaller, SelfUpdate.MsiexecInstaller>();
        services.AddSingleton<SelfUpdate.AgentSelfUpdater>();
        // Same trust check as every message, but streamed and with a timeout long enough for a package over a slow link.
        services.AddHttpClient<SelfUpdate.IAgentPackageClient, SelfUpdate.AgentPackageClient>((provider, http) =>
            {
                http.BaseAddress = provider.GetRequiredService<IOptions<CentralServerOptions>>().Value.BaseAddress;
                http.Timeout = TimeSpan.FromMinutes(30);
            })
            .ConfigurePrimaryHttpMessageHandler(provider => provider.GetRequiredService<ServerTrust>().CreateValidatingHandler());

        // Options that central settings change are read live (IOptions.Value returns the current value).
        services.AddSingleton<IOptions<CentralServerOptions>>(provider => new LiveOptions<CentralServerOptions>(provider.GetRequiredService<IOptionsMonitor<CentralServerOptions>>()));
        services.AddSingleton<IOptions<InventoryOptions>>(provider => new LiveOptions<InventoryOptions>(provider.GetRequiredService<IOptionsMonitor<InventoryOptions>>()));
        services.AddSingleton<IOptions<UpdateOptions>>(provider => new LiveOptions<UpdateOptions>(provider.GetRequiredService<IOptionsMonitor<UpdateOptions>>()));
        services.AddSingleton<IOptions<InstallationOptions>>(provider => new LiveOptions<InstallationOptions>(provider.GetRequiredService<IOptionsMonitor<InstallationOptions>>()));
        services.AddSingleton<IOptions<ResourceOptions>>(provider => new LiveOptions<ResourceOptions>(provider.GetRequiredService<IOptionsMonitor<ResourceOptions>>()));

        // First, so it is registered before a background service can fail.
        services.AddHostedService<BackgroundServiceFailure>();
        services.AddHostedService<AgentWorker>();
        services.AddHostedService<Status.ActivityPulse>();
        return services;
    }
}
