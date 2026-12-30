using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Serilog;
using Windows.ApplicationModel;
using Windows.Storage;
using Wino.Core.Domain.Enums;
using Wino.Core.Domain.Interfaces;
using Wino.Mail.WinUI.Activation;

namespace Wino.Mail.WinUI;

public partial class App
{
    private readonly SemaphoreSlim _backgroundSyncHostLaunchSemaphore = new(1, 1);
    private FileStream? _runtimeOwnershipLock;

    internal async Task AcquireRuntimeOwnershipAsync()
    {
        if (_runtimeOwnershipLock is not null)
            return;

        var path = Path.Combine(ApplicationData.Current.LocalFolder.Path, "runtime-owner.lock");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        while (!_isExiting)
        {
            try
            {
                _runtimeOwnershipLock = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                Log.Information("WinUI acquired foreground runtime ownership.");
                return;
            }
            catch (IOException)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(250)).ConfigureAwait(true);
            }
        }

        throw new InvalidOperationException("WinUI exited before it could acquire runtime ownership.");
    }

    internal void ReleaseRuntimeOwnership()
    {
        var ownershipLock = _runtimeOwnershipLock;
        _runtimeOwnershipLock = null;

        try
        {
            ownershipLock?.Dispose();
            Log.Information("WinUI released foreground runtime ownership after a successful runtime stop.");
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "WinUI could not release the foreground runtime ownership lock cleanly.");
        }
    }

    internal async Task<bool> StartBackgroundSyncHostIfNeededAsync()
    {
        if (!_hasConfiguredAccounts)
            return true;

        var preferences = _preferencesService ?? Services.GetService<IPreferencesService>();
        if (preferences?.AppCloseBehavior != AppCloseBehavior.RunInBackgroundWithoutTrayIcon)
            return true;

        await _backgroundSyncHostLaunchSemaphore.WaitAsync().ConfigureAwait(true);

        try
        {
            if (IsBackgroundSyncHostInstanceLockHeld())
                return true;

            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
            if (!IsBackgroundSyncHostRunning())
            {
                var appUserModelId = $"{Package.Current.Id.FamilyName}!BackgroundSyncHost";
                var processId = await Task.Run(() => PackagedApplicationActivator.Activate(appUserModelId, string.Empty))
                    .WaitAsync(deadline - DateTime.UtcNow)
                    .ConfigureAwait(true);

                if (processId == 0)
                    throw new InvalidOperationException("BackgroundSyncHost activation returned process id 0.");

                Log.Information("BackgroundSyncHost activated with process id {ProcessId}; waiting for its instance lock.", processId);
            }

            if (!await WaitForBackgroundSyncHostAsync(deadline).ConfigureAwait(true))
                throw new TimeoutException("BackgroundSyncHost did not acquire its instance lock before the startup deadline.");

            Log.Information("BackgroundSyncHost acquired its instance lock and is ready to take runtime ownership.");
            return true;
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to start BackgroundSyncHost.");
            return false;
        }
        finally
        {
            _backgroundSyncHostLaunchSemaphore.Release();
        }
    }

    private static async Task<bool> WaitForBackgroundSyncHostAsync(DateTime deadline)
    {
        while (DateTime.UtcNow < deadline)
        {
            if (IsBackgroundSyncHostInstanceLockHeld())
                return true;

            if (!IsBackgroundSyncHostRunning())
                return false;

            await Task.Delay(TimeSpan.FromMilliseconds(100)).ConfigureAwait(false);
        }

        return IsBackgroundSyncHostInstanceLockHeld();
    }

    private static bool IsBackgroundSyncHostInstanceLockHeld()
    {
        var path = Path.Combine(ApplicationData.Current.LocalFolder.Path, "background-sync-host.lock");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        try
        {
            using var instanceLock = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            return false;
        }
        catch (IOException)
        {
            // Program holds this exclusive file for the entire background host process lifetime.
            return true;
        }
    }

    private static bool IsBackgroundSyncHostRunning()
    {
        try
        {
            var processes = Process.GetProcessesByName("Wino.Mail.BackgroundSyncHost");
            try
            {
                return processes.Length > 0;
            }
            finally
            {
                foreach (var process in processes)
                    process.Dispose();
            }
        }
        catch
        {
            return false;
        }
    }
}
