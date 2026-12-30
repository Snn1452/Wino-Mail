# Wino.Mail.BackgroundSyncHost

The packaged full-trust Windows process that owns the shared application runtime when the user selects `RunInBackgroundWithoutTrayIcon`. It shares the WinUI app's packaged data folder and database; it is not a separate account store or an independent synchronization implementation.

## Read first

- [Windows development and build safety](../../docs/harness/development-windows.md).
- [Windows head guidance](../Wino.Mail.WinUI/AGENTS.md).
- [Application architecture decisions](../../docs/decisions.md).

## Hard stops

- **One runtime owner.** Do not compose the service provider or open the database while `Wino.Mail.WinUI` is running. The host waits for the foreground process and acquires the exclusive `runtime-owner.lock`; WinUI uses the same lock when it starts. Keep both sides of that handoff in sync.
- **Use the shared lifecycle.** Start and stop through `ApplicationLifecycleCoordinator` and `IApplicationLifecycleHost`. This process has no first window; its default `BeforeFirstWindow` startup starts the shared runtime before the head's services-ready hooks.
- **Share the real backend.** Use the same `ApplicationData.Current.LocalFolder`, account services, providers, database and protected credential stores as WinUI. Do not introduce a second database, unprotected credential path, fake server response or alternate synchronization loop.
- **Headless means platform/UI seams only.** Replace only services that require a window, prompt, navigation or another unavailable UI surface. Unsupported interactive operations must fail explicitly; never report a successful sign-in, trust decision or data operation that did not happen.
- **Respect feature capabilities.** The host intentionally omits features that require local search, local AI setup or interactive UI. Keep `IPlatformCapabilities`, service registrations and startup initializers consistent; do not disable unrelated startup work as a shortcut.
- **Keep package activation in sync.** WinUI activates `PackageFamilyName!BackgroundSyncHost`. Keep that AUMID registered by the hidden `BackgroundSyncHost` application entry and its `windows.fullTrustProcess` extension in `src/Wino.Mail.WinUI/Package.appxmanifest`, together with the package's `runFullTrust` capability.
- **Keep lifetime bounded.** Yield to WinUI when it starts, stop the lifecycle before disposing services, and reset the SQLite connection pool after the runtime stops. Do not leave a second process holding the database.

## Build and verification

This is a Windows-only packaged process targeting the same Windows TFM and runtime identifiers as WinUI. It currently publishes self-contained without Native AOT or trimming; change those settings only after validating Windows APIs, source-generated serialization and runtime activation under the Release build.

On Windows, build the host and WinUI package in Debug x64, then verify packaged AUMID activation and the no-tray handoff with the foreground app. A successful compile alone does not prove that Windows can activate this process or that runtime ownership transfers correctly.
