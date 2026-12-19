using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Microsoft.Extensions.DependencyInjection;
using Serilog;
using VideoPlayer.Configuration;
using VideoPlayer.Database;
using VideoPlayer.Interfaces;
using VideoPlayer.Services;
using VideoPlayer.ViewModels;

namespace VideoPlayer;

public partial class App : Application
{
    public App()
    {
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
    }

    private static readonly TimeSpan ServiceDisposalTimeout = TimeSpan.FromSeconds(5);
    private readonly object _shutdownSync = new();
    private ServiceProvider? _services;
    private Task? _shutdownTask;

    protected override async void OnStartup(StartupEventArgs e)
    {
        try
        {
            InitializeFallbackLogger();
        }
        catch
        {
            ShowStartupFailureSafely();
            ShutdownSafely();
            return;
        }

        try
        {
            base.OnStartup(e);

            var paths = AppPaths.CreateDefault();
            paths.EnsureCoreDirectories();
            InitializeFileLogger(paths);

            _services = CompositionRoot.Create(paths, Log.Logger);
            var settings = _services.GetRequiredService<ISettingsService>();
            await settings.LoadAsync();

            await InitializeDatabaseSafelyAsync();

            var viewModel = _services.GetRequiredService<MainViewModel>();
            await viewModel.RestorePlaylistAsync();
            var window = new MainWindow(viewModel);
            MainWindow = window;
            window.Show();

            // 主窗口绑定播放视图后再打开媒体，以便暂停恢复时也能显示视频画面。
            await viewModel.OpenStartupAsync(e.Args);
            // 先处理启动参数和续播提示，更新检查不占用媒体打开流程。
            await window.CheckForUpdatesAsync();
        }
        catch (Exception exception)
        {
            LogFatalSafely(exception);
            ShowStartupFailureSafely();
            ShutdownSafely();
        }
    }

    protected override async void OnExit(ExitEventArgs e)
    {
        base.OnExit(e);
        await DisposeServicesAsync();
    }

    internal Task DisposeServicesAsync()
    {
        lock (_shutdownSync)
        {
            return _shutdownTask ??= DisposeServicesCoreAsync();
        }
    }

    private async Task InitializeDatabaseSafelyAsync()
    {
        try
        {
            var services = _services!;
            var history = services.GetRequiredService<IHistoryService>();
            var result = await services
                .GetRequiredService<DatabaseInitializer>()
                .InitializeAsync();
            history.SetAvailable(result.IsSuccess);
            if (!result.IsSuccess)
            {
                Log.Warning(
                    result.Exception,
                    "Playback history database is unavailable: {TechnicalMessage}",
                    result.TechnicalMessage);
            }
        }
        catch (Exception exception)
        {
            _services?.GetService<IHistoryService>()?.SetAvailable(false);
            Log.Warning(exception, "Playback history database initialization failed.");
        }
    }

    private async Task DisposeServicesCoreAsync()
    {
        var services = Interlocked.Exchange(ref _services, null);
        if (services is null)
        {
            CloseLoggerSafely();
            return;
        }

        if (MainWindow is not null)
        {
            await SavePlaylistSessionSafelyAsync(services).ConfigureAwait(false);
        }

        var disposed = await ServiceProviderShutdown.DisposeAsync(
            services,
            ServiceDisposalTimeout,
            exception => Log.Error(exception, "Service provider disposal failed."))
            .ConfigureAwait(false);
        if (!disposed)
        {
            Log.Warning(
                "Service provider disposal timed out after {Timeout}.",
                ServiceDisposalTimeout);
            return;
        }

        CloseLoggerSafely();
    }

    private static async Task SavePlaylistSessionSafelyAsync(ServiceProvider services)
    {
        using var timeout = new CancellationTokenSource(ServiceDisposalTimeout);
        try
        {
            var result = await services.GetRequiredService<MainViewModel>().SavePlaylistSessionAsync(timeout.Token);
            if (!result.IsSuccess)
            {
                Log.Warning(result.Exception, "Could not save playlist session: {TechnicalMessage}", result.TechnicalMessage);
            }
        }
        catch (Exception exception)
        {
            Log.Warning(exception, "Could not save playlist session.");
        }
    }

    private static void OnDispatcherUnhandledException(
        object sender,
        System.Windows.Threading.DispatcherUnhandledExceptionEventArgs e)
    {
        try
        {
            Log.Error(e.Exception, "Unhandled UI exception.");
        }
        catch
        {
        }

        e.Handled = true;
        ShowUnhandledErrorSafely();
    }

    private static void OnUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        try
        {
            if (e.ExceptionObject is Exception exception)
            {
                Log.Fatal(exception, "Unhandled application exception.");
            }
            else
            {
                Log.Fatal("Unhandled application exception: {ExceptionObject}", e.ExceptionObject);
            }
        }
        catch
        {
        }
    }

    private static void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        try
        {
            Log.Error(e.Exception, "Unobserved task exception.");
        }
        catch
        {
        }

        e.SetObserved();
    }

    private static void ShowUnhandledErrorSafely()
    {
        try
        {
            MessageBox.Show(
                "发生未处理错误，操作已中止。详细信息已写入日志。",
                "VideoPlayer",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
        catch
        {
        }
    }

    private static void CloseLoggerSafely()
    {
        try
        {
            Log.CloseAndFlush();
        }
        catch
        {
            // Shutdown must remain best-effort and non-throwing.
        }
    }

    private static void InitializeFallbackLogger()
    {
        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Information()
            .CreateLogger();
    }

    private static void InitializeFileLogger(AppPaths paths)
    {
        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Information()
            .WriteTo.File(
                Path.Combine(paths.LogDirectory, "yyyy-MM-dd.log"),
                rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: 30)
            .CreateLogger();
    }

    private static void LogFatalSafely(Exception exception)
    {
        try
        {
            Log.Fatal(exception, "Application startup failed.");
        }
        catch
        {
            // Fallback logging must never cause another startup failure.
        }
    }

    private static void ShowStartupFailureSafely()
    {
        try
        {
            MessageBox.Show("VideoPlayer 启动失败。", "VideoPlayer");
        }
        catch
        {
            // Failure presentation must not escape as an unhandled exception.
        }
    }

    private void ShutdownSafely()
    {
        try
        {
            Shutdown(1);
        }
        catch
        {
            // The application is already failing to start; do not surface another exception.
        }
    }
}
