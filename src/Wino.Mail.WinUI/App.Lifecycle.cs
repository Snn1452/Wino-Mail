using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Wino.Core.Domain.Enums;
using Wino.Core.Domain.Interfaces;
using Wino.Core.Domain.Models.Notifications;
using Wino.Mail.ViewModels.Activation;
using Wino.Mail.ViewModels.Lifecycle;
using Wino.Mail.ViewModels.Companion;
using Wino.Mail.WinUI.Services;

namespace Wino.Mail.WinUI;

/// <summary>
/// The Windows side of the shared startup and shutdown order (<see cref="ApplicationLifecycleCoordinator"/>) and the
/// shell host the shared notification and activation services navigate through. Startup runs once per process with
/// <see cref="ApplicationRuntimeStart.AfterFirstWindow"/>; launch, redirected and post-migration activations all wait
/// for that one run, and each then shows its window from its own activation route.
/// </summary>
public partial class App : IApplicationLifecycleHost, IApplicationShellHost
{
    private readonly Lock _startupLock = new();
    private Task? _startup;

    private INotificationResponseService NotificationResponses => Services.GetRequiredService<INotificationResponseService>();

    private Task EnsureCoreActivationInfrastructureAsync()
    {
        if (_activationInfrastructureInitialized)
            return Task.CompletedTask;

        lock (_startupLock)
        {
            if (_startup is { } running)
                return running;

            var startup = StartLifecycleAsync();
            _startup = startup;

            // A failed start is retried by the next activation. The continuation can run inline when the start failed
            // before its first await, so it clears the field only while it still holds this start.
            startup.ContinueWith(
                failed =>
                {
                    lock (_startupLock)
                    {
                        if (ReferenceEquals(_startup, failed))
                            _startup = null;
                    }
                },
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);

            return startup;
        }
    }

    private async Task StartLifecycleAsync()
    {
        await AcquireRuntimeOwnershipAsync();
        _applicationRuntime = Services.GetRequiredService<IApplicationRuntime>();
        await Lifecycle.StartAsync(this, ApplicationRuntimeStart.AfterFirstWindow);
    }

    async Task IApplicationLifecycleHook.ServicesReadyAsync()
    {
        _preferencesService = Services.GetRequiredService<IPreferencesService>();
        _accountService = Services.GetRequiredService<IAccountService>();

        // Reminder polling must also run for a hidden session-start activation that never creates ShellWindow.
        await StartReminderServersAsync();

        // Snooze wake toasts are handed to Windows, so they also fire while Wino is closed.
        _ = Services.GetRequiredService<MailSnoozeToastScheduler>().StartAsync();
    }

    private async Task StartReminderServersAsync()
    {
        try
        {
            await Services.GetRequiredService<ICalendarReminderServer>().StartAsync();
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "Failed to start the calendar reminder server from the application lifecycle.");
        }

        try
        {
            await Services.GetRequiredService<ITaskReminderServer>().StartAsync();
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "Failed to start the task reminder server from the application lifecycle.");
        }
    }

    async Task IApplicationLifecycleHost.ShowStartupAsync(ApplicationStartupTarget target)
    {
        _hasConfiguredAccounts = target == ApplicationStartupTarget.Shell;

        if (_companionIntegration != null)
        {
            await _companionIntegration.SetReadinessAsync(_hasConfiguredAccounts
                ? CompanionReadinessState.Ready
                : CompanionReadinessState.NoAccounts);
        }

        _activationInfrastructureInitialized = true;
    }

    // Flush the final calendar reminder plan, then stop the window-less polling loops before the runtime shuts down.
    async Task IApplicationLifecycleHook.StoppingAsync(bool runtimeStarted)
    {
        try
        {
            if (Services.GetService<CalendarReminderToastScheduler>() is { } scheduler)
                await scheduler.FlushPendingAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "Pending calendar reminders could not be flushed during application shutdown.");
        }

        try
        {
            await Services.GetRequiredService<ICalendarReminderServer>().StopAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "Calendar reminder polling did not stop cleanly.");
        }

        try
        {
            await Services.GetRequiredService<ITaskReminderServer>().StopAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "Task reminder polling did not stop cleanly.");
        }
    }

    Task IApplicationLifecycleHost.StopNavigationAsync() => Task.CompletedTask;

    private Task HandleNotificationResponseAsync(NotificationResponse response)
        => NotificationResponses.HandleAsync(response with { RunsWithoutWindow = !HasShellWindow() });

    // A locked shell window has not shown its shell yet, so a message opens through the launch parameter as in a new window.
    bool IApplicationShellHost.IsShellActive(WinoApplicationMode mode)
        => HasShellWindow() && !IsShellWindowLocked() && Services.GetRequiredService<IStatePersistanceService>().ApplicationMode == mode;

    async Task<bool> IApplicationShellHost.EnsureShellAsync(WinoApplicationMode mode, object? parameter)
        => (await EnsureShellWindowAsync(mode, activateWindow: true, activationParameter: parameter)).ShellWindow != null;

    async Task<bool> IApplicationShellHost.EnsureShellForMessageAsync()
        => (await EnsureShellWindowAsync(WinoApplicationMode.Mail, activateWindow: true, applyThemeToExistingWindow: false)).ShellWindow != null;

    // The Windows Settings shell opens a page; it takes no page parameter.
    Task IApplicationShellHost.ShowSettingsAsync(WinoPage page, object? parameter) => OpenSettingsPageAsync(page);

    // Windows opens message files through its own file activation, not through the shared ActivationRouter.
    Task<bool> IApplicationShellHost.OpenMailFileAsync(string path, byte[] content) => Task.FromResult(false);
}
