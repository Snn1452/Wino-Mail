using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Wino.Core.Domain.Enums;
using Wino.Core.Domain.Interfaces;
using Wino.Core.Domain.Models.Personalization;
using Wino.Mail.ViewModels.Lifecycle;

namespace Wino.Mail.BackgroundSyncHost;

internal sealed class BackgroundHostLifecycle : IApplicationLifecycleHost
{
    private readonly IServiceProvider _services;
    private readonly BackgroundFollowUpNotificationHost _followUpNotifications;
    private bool _calendarRemindersStarted;
    private bool _taskRemindersStarted;

    public BackgroundHostLifecycle(IServiceProvider services)
    {
        _services = services;
        _followUpNotifications = _services.GetRequiredService<BackgroundFollowUpNotificationHost>();
    }
    public async Task ServicesReadyAsync()
    {
        try
        {
            await _services.GetRequiredService<ICalendarReminderServer>().StartAsync().ConfigureAwait(false);
            _calendarRemindersStarted = true;
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "Background calendar reminder polling could not start.");
        }

        try
        {
            await _services.GetRequiredService<ITaskReminderServer>().StartAsync().ConfigureAwait(false);
            _taskRemindersStarted = true;
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "Background task reminder polling could not start.");
        }
    }

    public Task ShowStartupAsync(ApplicationStartupTarget target) => Task.CompletedTask;

    public async Task StoppingAsync(bool runtimeStarted)
    {
        if (_taskRemindersStarted)
        {
            _taskRemindersStarted = false;
            try
            {
                await _services.GetRequiredService<ITaskReminderServer>().StopAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Serilog.Log.Warning(ex, "Background task reminder polling did not stop cleanly.");
            }
        }

        if (_calendarRemindersStarted)
        {
            _calendarRemindersStarted = false;
            try
            {
                await _services.GetRequiredService<ICalendarReminderServer>().StopAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Serilog.Log.Warning(ex, "Background calendar reminder polling did not stop cleanly.");
            }
        }

        try
        {
            await _followUpNotifications.StopAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "Pending background follow-up notifications did not drain cleanly.");
        }
    }

    public Task StopNavigationAsync() => Task.CompletedTask;
}

internal sealed class BackgroundThemeService : INewThemeService
{
    private Guid? _themeId;

    public event EventHandler<ApplicationElementTheme>? ElementThemeChanged;
    public event EventHandler<string>? AccentColorChanged;
    public event EventHandler<WindowBackdropType>? BackdropChanged;

    public WindowBackdropType CurrentBackdropType { get; set; } = WindowBackdropType.None;
    public ApplicationElementTheme RootTheme { get; set; } = ApplicationElementTheme.Default;
    public Guid? CurrentApplicationThemeId { get => _themeId; set => _themeId = value; }
    public string AccentColor { get; set; } = string.Empty;
    public bool IsCustomTheme => _themeId is { } id && !WinoThemeCatalog.IsPredefined(id);

    public Task InitializeAsync() => Task.CompletedTask;
    public Task<List<AppThemeBase>> GetAvailableThemesAsync() => Task.FromResult(new List<AppThemeBase>());
    public Task<CustomThemeMetadata?> GetCustomThemeAsync(Guid themeId) => Task.FromResult<CustomThemeMetadata?>(null);
    public Task<CustomThemeMetadata> SaveCustomThemeAsync(CustomThemeSaveRequest request)
        => Task.FromException<CustomThemeMetadata>(new NotSupportedException("Custom themes require the WinUI application."));
    public Task<List<CustomThemeMetadata>> GetCurrentCustomThemesAsync() => Task.FromResult(new List<CustomThemeMetadata>());
    public Task<bool> DeleteCustomThemeAsync(Guid themeId) => Task.FromResult(false);

    public Task SelectThemeAsync(Guid themeId, bool forceReapply = false)
    {
        _themeId = themeId;
        return Task.CompletedTask;
    }

    public ThemeRuntimeState CaptureRuntimeState()
        => new(_themeId, _themeId ?? WinoThemeCatalog.DefaultThemeId, AccentColor, RootTheme);

    public Task PreviewCustomThemeAsync(CustomThemeMetadata metadata, byte[]? wallpaperData, ApplicationElementTheme elementTheme)
        => Task.CompletedTask;

    public Task RestoreRuntimeStateAsync(ThemeRuntimeState state)
    {
        _themeId = state.ThemeId;
        AccentColor = state.AccentColor ?? string.Empty;
        RootTheme = state.ElementTheme;
        return Task.CompletedTask;
    }

    public List<string> GetAvailableAccountColors() => [];
    public Task ApplyCustomThemeAsync(bool isInitializing) => Task.CompletedTask;
    public void ApplyIconStyle() { }

    public void ApplyBackdrop(WindowBackdropType backdropType)
    {
        CurrentBackdropType = backdropType;
        BackdropChanged?.Invoke(this, backdropType);
    }

    public string GetSystemAccentColorHex() => string.Empty;
    public Task SetAccentColorAsync(string hexColor, bool preserveTheme = true)
    {
        AccentColor = hexColor ?? string.Empty;
        AccentColorChanged?.Invoke(this, AccentColor);
        return Task.CompletedTask;
    }

    public void UpdateSystemCaptionButtonColors() { }
    public List<BackdropTypeWrapper> GetAvailableBackdropTypes() => [];
    public Task ApplyThemeToActiveWindowAsync()
    {
        ElementThemeChanged?.Invoke(this, RootTheme);
        return Task.CompletedTask;
    }
}
