using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using HardwareTest.Core.Crash;
using HardwareTest.Core.Diagnostics;
using HardwareTest.Core.Engine;
using HardwareTest.Core.Runs;
using HardwareTest.Core.Settings;
using HardwareTest.Core.Time;
using HardwareTest.Crash;
using HardwareTest.Features;
using HardwareTest.Features.RunTest;
using HardwareTest.Features.Shell;
using HardwareTest.OpenTap.Host;
using HardwareTest.Shell;
using Microsoft.Extensions.DependencyInjection;
using Serilog;

namespace HardwareTest;

public partial class App : Application
{
#pragma warning disable S2930 // Process-lifetime CTS; Application is not disposed.
    private readonly CancellationTokenSource _startupCts = new();
#pragma warning restore S2930
    private ServiceProvider? _services;

    /// Optional factory used by the parameterless ctor (headless / designer hooks).
    public static Func<ISettingsStore>? SettingsStoreFactory { get; set; }

    public App()
        : this(SettingsStoreFactory?.Invoke() ?? new SettingsStore())
    {
    }

    public App(ISettingsStore settingsStore)
    {
        Name = "HardwareTest Operator";
        SettingsStore = settingsStore;
    }

    public ISettingsStore SettingsStore { get; }

    public ServiceProvider Services =>
        _services ?? throw new InvalidOperationException("DI container is not built yet.");

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
        ThemeApplier.Apply(SettingsStore.AppSettings);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        _services = Composition.Build(SettingsStore);
        ThemeApplier.Apply(SettingsStore.AppSettings);

        var buildInfo = _services.GetRequiredService<BuildInfo>();
        CrashHandler.Configure(
            SettingsStore,
            buildInfo,
            safeStopWithEvidence: observation =>
            {
                try
                {
                    var safety = _services.GetRequiredService<ISafetyController>();
                    if (safety is not NoOpSafetyController) observation.MarkUnverified();
                    try { safety.SafeIdle(); }
                    catch { if (safety is not NoOpSafetyController) observation.MarkFailed(); }
                }
                catch { /* No adapter was obtained; retain NotAttempted. */ }
                // Attempt logical stops independently even if the hardware adapter failed.
                try { _services.GetRequiredService<IRunControl>().RequestSafetyStop(); } catch { }
                try { _services.GetRequiredService<IOpenTapRunSession>().Abort(safetyStop: false); } catch { }
                return observation.Status == SafetyAttemptStatus.NotAttempted ? SafeStopOutcome.NotAttempted : SafeStopOutcome.Failed;
            },
            sessionSnapshot: () =>
            {
                var runTest = _services.GetRequiredService<RunTestViewModel>();
                var session = _services.GetRequiredService<OperatorSession>();
                return (
                    runTest.LastRunId,
                    session.ProgramId,
                    session.DutSerial,
                    session.OperatorName,
                    !string.IsNullOrWhiteSpace(session.DutSerial),
                    session.ProgramId,
                    SettingsStore.AppSettings.IsEngineerDebugMode,
                    session.OperatorCredentialSerial);
            });
        CrashHandler.InstallUiHooks();

        var shell = _services.GetRequiredService<MainWindowViewModel>();
        shell.BeginStartup("Starting Hardware Test…");

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var mainWindow = _services.GetRequiredService<MainWindow>();
            desktop.MainWindow = mainWindow;
            desktop.ShutdownRequested += async (_, _) =>
            {
                await _startupCts.CancelAsync();
                try
                {
                    await SettingsStore.SaveUiStateAsync();
                    await SettingsStore.SaveAppSettingsAsync();
                }
                catch
                {
                    // best effort on shutdown
                }
            };
        }

        // First paint (or headless E2E) before OpenTAP plugin search / plan load / retention.
        _ = DeferredStartup.RunProtectedAsync(
            token => RunDeferredStartupWorkAsync(shell, token),
            _startupCts.Token,
            async () =>
            {
                await Dispatcher.UIThread.InvokeAsync(shell.CompleteStartup);
            },
            async ex =>
            {
                Log.Warning(ex, "Deferred startup work failed");
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    shell.StartupStatus = $"Startup warning: {ex.Message}";
                });
            });

        base.OnFrameworkInitializationCompleted();
    }

    private async Task RunDeferredStartupWorkAsync(MainWindowViewModel shell, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await SetStartupStatusAsync(shell, "Checking clock…");
        await Task.Run(() => CheckClockSkew(shell), cancellationToken).ConfigureAwait(false);

        cancellationToken.ThrowIfCancellationRequested();
        await SetStartupStatusAsync(shell, "Checking prior runs…");
        await Task.Run(ReconcileDanglingRuns, cancellationToken).ConfigureAwait(false);

        cancellationToken.ThrowIfCancellationRequested();
        await SetStartupStatusAsync(shell, "Applying retention…");
        await Task.Run(PruneRetentionAndLogHealth, cancellationToken).ConfigureAwait(false);

        cancellationToken.ThrowIfCancellationRequested();
        await SetStartupStatusAsync(shell, "Loading programs…");
        cancellationToken.ThrowIfCancellationRequested();
        // Bind collections on the UI thread while the startup overlay is visible.
        await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            await shell.RunTest.WarmProgramsAsync(cancellationToken).ConfigureAwait(true);
        });

        cancellationToken.ThrowIfCancellationRequested();
        await SetStartupStatusAsync(shell, "Starting shell apps…");
        var services = Services;
        await Task.Run(
            async () =>
            {
                await ShellApplicationWarmup.RunAsync(
                    services.GetServices<IShellApplication>(),
                    services,
                    cancellationToken,
                    (app, ex) => Log.Warning(ex, "Shell app {AppId} WarmAsync failed", app.Id)).ConfigureAwait(false);
            },
            cancellationToken).ConfigureAwait(false);
    }

    private static Task SetStartupStatusAsync(MainWindowViewModel shell, string status)
        => Dispatcher.UIThread.InvokeAsync(() => shell.StartupStatus = status).GetTask();

    private void ReconcileDanglingRuns()
    {
        try
        {
            var crashRoot = string.IsNullOrWhiteSpace(SettingsStore.AppSettings.CrashDirectory)
                ? Path.Combine(SettingsStore.RootDirectory, "crashes")
                : SettingsStore.AppSettings.CrashDirectory;
            var dossierId = DanglingRunReconciler.TryCorrelateNewestDossierId(
                crashRoot,
                TimeSpan.FromHours(24),
                Services.GetRequiredService<IClock>());
            var reconciler = new DanglingRunReconciler(
                Services.GetRequiredService<IRunStore>(),
                Services.GetRequiredService<IClock>());
            var n = reconciler.ReconcileAsync(dossierId).GetAwaiter().GetResult();
            if (n > 0)
            {
                Log.Information("Reconciled {Count} dangling run(s) on startup", n);
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Dangling run reconciliation failed");
        }
    }

    private void PruneRetentionAndLogHealth()
    {
        try
        {
            var retention = Services.GetRequiredService<Core.Storage.IRunRetentionService>();
            var pruned = retention.Prune();
            if (pruned.DeletedCount > 0)
            {
                Log.Information("Run retention removed {Count} folder(s)", pruned.DeletedCount);
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Run retention pass failed");
        }

        try
        {
            var health = Services.GetRequiredService<Core.Storage.IStorageHealthService>()
                .GetDataVolumeHealth();
            if (health.Level != HardwareTest.Core.Storage.StorageHealthLevel.Ok)
            {
                Log.Warning("Storage health {Level}: {Message}", health.Level, health.Message);
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Storage health snapshot failed");
        }
    }

    private void CheckClockSkew(MainWindowViewModel shell)
    {
        try
        {
            var result = Services.GetRequiredService<IClockSkewDetector>().Check();
            if (!result.ExceedsThreshold)
            {
                return;
            }

            Dispatcher.UIThread.Post(() => ClockSkewNotification.Apply(shell.ShellNotification, result));
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Clock skew check failed");
        }
    }
}
