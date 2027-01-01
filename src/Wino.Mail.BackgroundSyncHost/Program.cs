using System.IO;
using System.Reflection;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Windows.ApplicationModel;
using Windows.Storage;
using WinRT;
using Wino.Authentication;
using Wino.Authentication.OAuth;
using Wino.Core;
using Wino.Core.Domain.Enums;
using Wino.Core.Domain.Interfaces;
using Wino.Core.Domain.Models.Platform;
using Wino.Mail.ViewModels.Lifecycle;
using Wino.NotificationHost.Contracts;
using Wino.Platform.Windows;
using Wino.PushRelay.Socket;
using Wino.PushRelay.Socket.KeyStores;
using Wino.Platform.Windows.Services;
using Wino.Providers.Dav.Providers;
using Wino.Providers.Exchange.Providers;
using Wino.Providers.Gmail.Providers;
using Wino.Providers.Imap.Providers;
using Wino.Providers.Outlook.Providers;
using Wino.Services;
using Wino.Services.Platform;
using Wino.Services.Security;
using Wino.Services.Interfaces;

namespace Wino.Mail.BackgroundSyncHost;

internal static class Program
{
    private static readonly TimeSpan ProcessPollInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan StartupRetryDelay = TimeSpan.FromSeconds(10);
    private static string? _packageSmokeTestFailureDetails;

    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            WinRT.ComWrappersSupport.InitializeComWrappers();

            var package = Package.Current;
            ReleaseIdentity.Initialize(
                package.InstalledLocation.Path,
                package.Id.Name,
                package.Id.Publisher,
                package.Id.FamilyName);

            if (TryRunPackageSmokeTest(package, args) is { } smokeExitCode)
                return smokeExitCode;

            using var instanceLock = AcquireInstanceLock();
            if (instanceLock is null)
            {
                Serilog.Log.Information("A background synchronization host instance is already running.");
                return 0;
            }

            return RunAsync().GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            try { Serilog.Log.Error(ex, "Background synchronization host failed during startup."); }
            catch { }
            return 1;
        }
        finally
        {
            try { Serilog.Log.CloseAndFlush(); }
            catch { }
        }
    }

    private static async Task<int> RunAsync()
    {
        while (true)
        {
            if (ReadAppCloseBehavior() != AppCloseBehavior.RunInBackgroundWithoutTrayIcon)
                return 0;

            // The WinUI process owns the database while it exists. The host waits without composing
            // the runtime, so no second database connection or synchronization loop is started.
            if (IsWinUiProcessRunning())
            {
                await Task.Delay(ProcessPollInterval).ConfigureAwait(false);
                continue;
            }

            var result = await RunRuntimeSessionAsync().ConfigureAwait(false);
            if (result is RuntimeSessionResult.Terminate or RuntimeSessionResult.NoAccounts)
                return 0;

            if (result == RuntimeSessionResult.Failed)
                await Task.Delay(StartupRetryDelay).ConfigureAwait(false);
            else if (result == RuntimeSessionResult.OwnershipUnavailable)
                await Task.Delay(ProcessPollInterval).ConfigureAwait(false);
        }
    }

    private static int? TryRunPackageSmokeTest(Package package, string[] args)
    {
        for (var index = 0; index < args.Length; index++)
        {
            var argument = args[index];
            int? result = argument switch
            {
                "--identity-smoke-test" =>
                    string.Equals(ReleaseIdentity.Current.Distribution, "Sideload", StringComparison.Ordinal) &&
                    string.Equals(ReleaseIdentity.Current.PackageFamilyName, package.Id.FamilyName, StringComparison.OrdinalIgnoreCase) ? 0 : 10,
                "--foreground-ownership-smoke-test" => CheckForegroundOwnership(),
                "--released-ownership-smoke-test" => CheckReleasedOwnership(),
                "--initialization-smoke-test" => RunInitializationSmokeTestAsync().GetAwaiter().GetResult(),
                "--notification-smoke-test" => RunNotificationSmokeTestAsync().GetAwaiter().GetResult(),
                _ => null
            };

            if (result is { } exitCode)
            {
                if (index + 1 >= args.Length)
                    return 11;

                try
                {
                    var resultPath = Path.GetFullPath(args[index + 1]);
                    var temporaryRoot = Path.GetFullPath(Path.GetTempPath());
                    if (!temporaryRoot.EndsWith(Path.DirectorySeparatorChar))
                        temporaryRoot += Path.DirectorySeparatorChar;

                    var resultName = Path.GetFileName(resultPath);
                    if (!resultPath.StartsWith(temporaryRoot, StringComparison.OrdinalIgnoreCase) ||
                        !resultName.StartsWith("wino-background-sync-ci-", StringComparison.OrdinalIgnoreCase) ||
                        !resultName.EndsWith(".txt", StringComparison.OrdinalIgnoreCase))
                    {
                        return 13;
                    }

                    using var resultFile = new FileStream(resultPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
                    using var writer = new StreamWriter(resultFile);
                    var failureDetails = string.Equals(argument, "--notification-smoke-test", StringComparison.OrdinalIgnoreCase)
                        ? _packageSmokeTestFailureDetails
                        : null;
                    var encodedFailureDetails = string.IsNullOrWhiteSpace(failureDetails)
                        ? null
                        : Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(failureDetails));
                    writer.Write(encodedFailureDetails is null
                        ? $"{Environment.ProcessId}|{exitCode}"
                        : $"{Environment.ProcessId}|{exitCode}|{encodedFailureDetails}");
                }
                catch (Exception ex)
                {
                    try { Serilog.Log.Error(ex, "Could not write the package smoke-test result."); }
                    catch { }
                    return 12;
                }

                return exitCode;
            }
        }

        return null;
    }

    private static async Task<int> RunNotificationSmokeTestAsync()
    {
        ServiceProvider? services = null;
        var exitCode = 0;

        try
        {
            services = CreateServiceProvider();
            var tag = $"wbg-{Guid.NewGuid():N}";
            const string payload = "<toast><visual><binding template=\"ToastGeneric\"><text>Wino Mail</text><text>Background notification smoke test</text></binding></visual></toast>";

            Console.WriteLine($"Dispatching packaged toast smoke test. Tag={tag}");
            await services.GetRequiredService<BackgroundNotificationHostClient>()
                .ShowAndWaitForSmokeAsync(NotificationHostApplication.Mail, payload, tag)
                .ConfigureAwait(false);
            Console.WriteLine($"Packaged toast was found in Notification Center. Tag={tag}");
        }
        catch (Exception ex)
        {
            _packageSmokeTestFailureDetails = ex.ToString();
            Console.Error.WriteLine(ex);
            try { Serilog.Log.Error(ex, "Packaged background notification smoke test failed."); }
            catch { }
            exitCode = 14;
        }
        finally
        {
            if (services is not null)
            {
                try { await services.DisposeAsync().ConfigureAwait(false); }
                catch (Exception ex)
                {
                    _packageSmokeTestFailureDetails ??= ex.ToString();
                    Console.Error.WriteLine(ex);
                    exitCode = 14;
                }
            }
        }

        return exitCode;
    }

    private static async Task<int> RunInitializationSmokeTestAsync()
    {
        if (IsWinUiProcessRunning())
            return 2;

        using var runtimeOwnership = TryAcquireRuntimeOwnership();
        if (runtimeOwnership is null)
            return 3;

        ServiceProvider? services = null;
        ApplicationLifecycleCoordinator? lifecycle = null;
        BackgroundHostLifecycle? host = null;

        try
        {
            services = CreateServiceProvider();
            lifecycle = services.GetRequiredService<ApplicationLifecycleCoordinator>();
            host = new BackgroundHostLifecycle(services);

            await lifecycle.StartAsync(host).ConfigureAwait(false);
            var accounts = await services.GetRequiredService<IAccountService>().GetAccountsAsync().ConfigureAwait(false);
            return accounts.Count == 0 ? 0 : 4;
        }
        catch (Exception ex)
        {
            try { Serilog.Log.Error(ex, "Background runtime initialization smoke test failed."); }
            catch { }
            return 5;
        }
        finally
        {
            if (lifecycle is not null && host is not null)
            {
                try { await lifecycle.StopAsync(host).ConfigureAwait(false); }
                catch (Exception ex)
                {
                    try { Serilog.Log.Warning(ex, "Background runtime smoke-test shutdown failed."); }
                    catch { }
                }
            }

            if (services is not null)
            {
                try { await services.DisposeAsync().ConfigureAwait(false); }
                catch (Exception ex)
                {
                    try { Serilog.Log.Warning(ex, "Background runtime smoke-test services did not dispose cleanly."); }
                    catch { }
                }
            }

            try { SQLite.SQLiteAsyncConnection.ResetPool(); }
            catch (Exception ex)
            {
                try { Serilog.Log.Warning(ex, "SQLite connection pool reset after the runtime smoke test failed."); }
                catch { }
            }
        }
    }

    private static int CheckForegroundOwnership()
    {
        if (!IsWinUiProcessRunning())
            return 2;

        using var ownership = TryAcquireRuntimeOwnership();
        return ownership is null ? 0 : 3;
    }

    private static int CheckReleasedOwnership()
    {
        if (IsWinUiProcessRunning())
            return 2;

        using var ownership = TryAcquireRuntimeOwnership();
        return ownership is null ? 3 : 0;
    }
    private static async Task<RuntimeSessionResult> RunRuntimeSessionAsync()
    {
        using var runtimeOwnership = TryAcquireRuntimeOwnership();
        if (runtimeOwnership is null)
            return RuntimeSessionResult.OwnershipUnavailable;

        if (IsWinUiProcessRunning())
            return RuntimeSessionResult.ForegroundStarted;

        ServiceProvider? services = null;
        ApplicationLifecycleCoordinator? lifecycle = null;
        BackgroundHostLifecycle? host = null;

        try
        {
            services = CreateServiceProvider();
            lifecycle = services.GetRequiredService<ApplicationLifecycleCoordinator>();
            host = new BackgroundHostLifecycle(services);

            // Re-check after composing services: the user may have launched WinUI during DI setup.
            if (ReadAppCloseBehavior() != AppCloseBehavior.RunInBackgroundWithoutTrayIcon)
                return RuntimeSessionResult.Terminate;

            if (IsWinUiProcessRunning())
                return RuntimeSessionResult.ForegroundStarted;

            await lifecycle.StartAsync(host).ConfigureAwait(false);

            var accounts = await services.GetRequiredService<IAccountService>().GetAccountsAsync().ConfigureAwait(false);
            if (accounts.Count == 0)
            {
                Serilog.Log.Information("No configured accounts remain; the background host is exiting.");
                return RuntimeSessionResult.NoAccounts;
            }

            Serilog.Log.Information("Background synchronization runtime started.");

            while (true)
            {
                if (ReadAppCloseBehavior() != AppCloseBehavior.RunInBackgroundWithoutTrayIcon)
                    return RuntimeSessionResult.Terminate;

                if (IsWinUiProcessRunning())
                {
                    Serilog.Log.Information("WinUI started; yielding background runtime ownership.");
                    return RuntimeSessionResult.ForegroundStarted;
                }

                await Task.Delay(ProcessPollInterval).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            try { Serilog.Log.Error(ex, "Background synchronization runtime failed to start or run."); }
            catch { }
            return RuntimeSessionResult.Failed;
        }
        finally
        {
            if (lifecycle != null && host != null)
            {
                try
                {
                    await lifecycle.StopAsync(host).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    try { Serilog.Log.Warning(ex, "Background runtime shutdown reported an error."); }
                    catch { }
                }
            }

            if (services != null)
            {
                try { await services.DisposeAsync().ConfigureAwait(false); }
                catch (Exception ex)
                {
                    try { Serilog.Log.Warning(ex, "Background services could not be disposed cleanly."); }
                    catch { }
                }
            }

            try { SQLite.SQLiteAsyncConnection.ResetPool(); }
            catch (Exception ex)
            {
                try { Serilog.Log.Warning(ex, "SQLite connection pool could not be reset after background shutdown."); }
                catch { }
            }

        }
    }

    private static ServiceProvider CreateServiceProvider()
    {
        var dataFolder = ApplicationData.Current.LocalFolder;
        var temporaryFolder = ApplicationData.Current.TemporaryFolder;
        Directory.CreateDirectory(dataFolder.Path);
        Directory.CreateDirectory(temporaryFolder.Path);

        var configuration = new ApplicationConfiguration
        {
            ApplicationDataFolderPath = dataFolder.Path,
            ApplicationTempFolderPath = temporaryFolder.Path,
            ApplicationDisplayName = "Wino Mail"
        };

        var services = new ServiceCollection();
        services.AddLogging();
        services.RegisterSharedServices();
        services.Replace(ServiceDescriptor.Singleton<IMessenger>(new WeakReferenceMessenger()));
        services.Replace(ServiceDescriptor.Singleton<IApplicationConfiguration>(configuration));
        services.RegisterCoreServices();

        // The Windows headless runtime has no Intelligence setup surface. Do not retain the regular
        // coordinator's per-mail pending queue while its quota or account eligibility prevents work.
        services.Replace(ServiceDescriptor.Singleton<IMailIntelligenceCoordinator, BackgroundMailIntelligenceCoordinator>());

        // Register providers in the same order as the foreground app. The background host intentionally
        // omits UI view models and app-shell services; synchronization uses the shared runtime directly.
        services.AddGmailProvider();
        services.AddOutlookProvider();
        services.AddImapProvider();
        services.AddExchangeProvider();
        services.AddDavProvider();

        // The headless host has neither LocalSearch nor Wino Intelligence setup. Do not construct their
        // startup workers or let MIME writes eagerly instantiate the local AI analysis service.
        services.RemoveAll<IStartupInitializer>();
        services.Replace(ServiceDescriptor.Singleton<Func<ILocalMailAnalysisService>>(_ => static () => null!));

        services.AddWindowsPlatformServices(new NativeAppService(null, static () => Task.CompletedTask));
        services.AddSingleton<BackgroundNotificationHostClient>();
        services.Replace(ServiceDescriptor.Singleton<IStartupIntegrationService, UnavailableStartupIntegrationService>());
        services.Replace(ServiceDescriptor.Singleton<IMicrosoftStoreService, BackgroundMicrosoftStoreService>());
        services.AddProtectedFileCredentialStorage();
        services.AddSingleton(provider => new WindowsMigratingGoogleTokenStore(
            provider.GetRequiredService<ISecureItemStore>(),
            provider.GetRequiredService<ProtectedFileSecureItemStore>().ItemPath,
            new WindowsGoogleTokenStore(provider.GetRequiredService<IApplicationConfiguration>())));
        services.AddSingleton<IGoogleTokenStore>(provider => provider.GetRequiredService<WindowsMigratingGoogleTokenStore>());
        services.AddSingleton<ILegacyCredentialFileMigration>(provider => provider.GetRequiredService<WindowsMigratingGoogleTokenStore>());
        services.AddSingleton<IOAuthTokenStore, SecureItemOAuthTokenStore>();

        // Match the Windows head's desktop relay socket registration so the headless runtime can keep
        // relay-selected accounts current while WinUI is closed.
        services.AddSingleton<IPushRelaySocketKeyStore, ProtectedFilePushRelaySocketKeyStore>();
        services.AddWinoRelaySocketClient();
        services.AddSingleton<IAuthenticatorConfig, MailAuthenticatorConfiguration>();
        services.AddSingleton<IStatePersistanceService, ConfigurationStatePersistenceService>();
        // The host cannot show a PIN or Windows Hello prompt, but AppLockService must still read
        // the protected configuration to preserve the notification-read-only preference.
        services.Replace(ServiceDescriptor.Singleton<IAppLockPlatform, BackgroundAppLockPlatform>());

        services.AddSingleton<IPreferencesService, PreferencesService>();
        services.AddSingleton<INewThemeService, BackgroundThemeService>();
        services.AddSingleton<IMailDialogService>(_ => DispatchProxy.Create<IMailDialogService, HeadlessMailDialogServiceProxy>());
        services.AddSingleton<IDialogServiceBase>(provider => provider.GetRequiredService<IMailDialogService>());

        services.Replace(ServiceDescriptor.Singleton<IPlatformCapabilities>(
            new PlatformCapabilities(
                Smime: true,
                Notifications: true,
                NotificationActions: true,
                ConfigurableSyncIntervals: true,
                RemoteNotifications: false,
                OAuthLoopbackRedirect: false,
                LocalAi: false)));
        services.Replace(ServiceDescriptor.Singleton<INotificationBuilder, HeadlessNotificationBuilder>());
        services.AddSingleton<BackgroundFollowUpNotificationHost>();
        services.AddSingleton<ApplicationLifecycleCoordinator>();

        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    private static FileStream? TryAcquireRuntimeOwnership()
    {
        var path = Path.Combine(ApplicationData.Current.LocalFolder.Path, "runtime-owner.lock");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        try
        {
            return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException)
        {
            return null;
        }
    }

    private static FileStream? AcquireInstanceLock()
    {
        var path = Path.Combine(ApplicationData.Current.LocalFolder.Path, "background-sync-host.lock");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        try
        {
            return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException)
        {
            return null;
        }
    }

    private static bool IsWinUiProcessRunning()
    {
        try
        {
            return PackagedProcessLocator.IsRunning("Wino.Mail.WinUI", Package.Current.Id.FamilyName);
        }
        catch (Exception ex)
        {
            try { Serilog.Log.Warning(ex, "Could not inspect the WinUI process; background synchronization will remain paused."); }
            catch { }
            return true;
        }
    }

    private static AppCloseBehavior ReadAppCloseBehavior()
    {
        var values = ApplicationData.Current.LocalSettings.Values;

        if (!values.TryGetValue(nameof(IPreferencesService.AppCloseBehavior), out var rawBehavior))
        {
            var trayEnabled = !values.TryGetValue(nameof(IPreferencesService.IsSystemTrayIconEnabled), out var rawTray)
                || !bool.TryParse(rawTray?.ToString(), out var enabled)
                || enabled;

            return trayEnabled
                ? AppCloseBehavior.RunInBackgroundWithTrayIcon
                : AppCloseBehavior.Terminate;
        }

        return Enum.TryParse(rawBehavior?.ToString(), out AppCloseBehavior behavior) && Enum.IsDefined(behavior)
            ? behavior
            : AppCloseBehavior.RunInBackgroundWithTrayIcon;
    }

    private enum RuntimeSessionResult
    {
        ForegroundStarted,
        OwnershipUnavailable,
        NoAccounts,
        Terminate,
        Failed
    }
}
