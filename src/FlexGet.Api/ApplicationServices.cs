using FlexGet.Api.Configuration;
using FlexGet.Api.Execution;
using FlexGet.Api.Management;
using FlexGet.Api.Series;
using FlexGet.Api.Simulation;
using FlexGet.Api.State;
using FlexGet.Notifications;

namespace FlexGet.Api
{
    public static class ApplicationServices
    {
        public static IServiceCollection AddSourceAndSimulationServices(this IServiceCollection services)
        {
            services.AddSingleton<ManagementLogs>();
            services.AddSingleton<ImportedSources>();
            services.AddSingleton<RssSimulations>();
            services.AddSingleton<ConfiguredRssFetcher>();
            services.AddSingleton<IConfiguredRssFetcher>(services => services.GetRequiredService<ConfiguredRssFetcher>());
            services.AddSingleton<IImdbWatchlistSource, ImdbWatchlistSource>();
            services.AddSingleton<ConfiguredTaskReader>();
            services.AddSingleton<TaskReadinessEvaluator>();
            services.AddSingleton<TmdbSeriesArtwork>();
            services.AddSingleton<ISeriesArtworkLookup>(services => services.GetRequiredService<TmdbSeriesArtwork>());
            services.AddSingleton<SeriesReader>();
            return services;
        }

        public static IServiceCollection AddTorrentExecutionServices(this IServiceCollection services)
        {
            services.AddSingleton<ExecutionGate>();
            services.AddSingleton(TimeProvider.System);
            services.AddSingleton<TorrentClassifier>();
            services.AddSingleton<Trackers.PrivateTrackerStore>();
            services.AddSingleton<ManualTorrentCoordinator>();
            services.AddSingleton<TransmissionSubmissionService>();
            services.AddSingleton<ExecutionReconciliationService>();
            services.AddSingleton<ITorrentAcquirer, TorrentAcquirer>();
            services.AddSingleton<ITransmissionClient, TransmissionClient>();
            // The identity is required, never optional: only the installation this process was started for is opened (S4B.2).
            services.AddSingleton(provider => new Authority.StorePairing(provider.GetRequiredService<IExecutionHistoryStore>(),
                provider.GetRequiredService<NativeStateStore>(), provider.GetRequiredService<TimeProvider>(),
                provider.GetRequiredService<ILogger<Authority.StorePairing>>(), provider.GetRequiredService<Authority.InstallationIdentity>()));
            services.AddSingleton<IExecutionHistoryStore>(provider =>
            {
                var store = new ExecutionHistoryStore(provider.GetRequiredService<IConfiguration>(), timeProvider: provider.GetRequiredService<TimeProvider>(),
                    established: provider.GetRequiredService<Authority.InstallationIdentity>());
                // The pairing reads the ledger, so it is reached for only when something is sent.
                store.Safety = new DeferredSafety(() => provider.GetRequiredService<Authority.StorePairing>());
                return store;
            });
            services.AddSingleton<FlexGet.Scheduling.IScheduleRepository>(services =>
                (FlexGet.Scheduling.IScheduleRepository)services.GetRequiredService<IExecutionHistoryStore>());
            services.AddSingleton<IScheduledExecutionStore>(services =>
                (IScheduledExecutionStore)services.GetRequiredService<IExecutionHistoryStore>());
            services.AddSingleton<FlexGet.Scheduling.IScheduleGrantRepository>(services =>
                (FlexGet.Scheduling.IScheduleGrantRepository)services.GetRequiredService<IExecutionHistoryStore>());
            services.AddSingleton<IScheduleRecoveryRepository>(services =>
                (IScheduleRecoveryRepository)services.GetRequiredService<IExecutionHistoryStore>());
            services.AddSingleton<ISeriesImportAudit>(services =>
                (ISeriesImportAudit)services.GetRequiredService<IExecutionHistoryStore>());
            services.AddSingleton(provider => new NativeStateStore(provider.GetRequiredService<IConfiguration>(), provider.GetRequiredService<TimeProvider>(),
                provider.GetRequiredService<ImportedSources>(), provider.GetRequiredService<Authority.InstallationIdentity>()));
            // Beside the executions: records native release events that decide nothing.
            services.AddSingleton<ReleaseEvents>();
            // Explicitly invoked by an operator only: nothing starts or schedules an import.
            services.AddSingleton<Import.SeriesImportService>();
            services.AddSingleton<Series.NativeSeriesRegistration>();
            services.AddSingleton<Recovery.RecoveryService>();
            services.AddSingleton<Recovery.IHistoricalTechnicalCoverage, Recovery.NoAdditionalHistoricalCoverage>();
            services.AddSingleton<Recovery.HistoricalBaselines>();
            services.AddSingleton<Recovery.HistoricalFacts>();
            services.AddSingleton<Recovery.HistoricalAssessmentBoundary>();
            services.AddSingleton<Series.NativeSeriesOverview>();
            services.AddSingleton<Recovery.ExternalEvidenceService>();
            services.AddSingleton<Recovery.HistoricalReconciliationService>();
            // Ordinary diagnostic events and bounded filesystem availability checks.
            services.AddSingleton<Operations.OperationalRecorder>();
            services.AddSingleton<Operations.FilesystemDependencies>();
            services.AddHostedService<Operations.FilesystemDependencyStartup>();
            services.AddSingleton<INotificationTransportFactory, NotificationTransportFactory>();
            services.AddSingleton<NotificationService>();
            services.AddSingleton<ITaskExecutionCoordinator, TaskExecutionCoordinator>();
            services.AddSingleton<IScheduledExecutionAuthorization, ScheduledExecutionAuthorization>();
            services.AddSingleton<IScheduleDiscovery>(services =>
                (IScheduleDiscovery)services.GetRequiredService<IExecutionHistoryStore>());
            services.AddSingleton<FlexGet.Scheduling.IScheduleEvaluator, FlexGet.Scheduling.ScheduleEvaluator>();
            services.AddSingleton<ScheduleDispatcher>();
            services.AddHostedService<HostedScheduler>();
            return services;
        }

        private sealed class DeferredSafety(Func<ISubmissionSafety> pairing) : ISubmissionSafety
        {
            public string? Refusal() => pairing().Refusal();
            public void BeforeSend() => pairing().BeforeSend();
        }
    }
}
