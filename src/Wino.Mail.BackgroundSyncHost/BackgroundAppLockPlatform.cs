using System.Threading.Tasks;
using Wino.Core.Domain.Interfaces;

namespace Wino.Mail.BackgroundSyncHost;

/// <summary>
/// Loads the protected app-lock configuration without offering verification UI. This keeps notification actions
/// read-only when the user has enabled that option in the foreground application.
/// </summary>
internal sealed class BackgroundAppLockPlatform : IAppLockPlatform
{
    public bool IsAvailable => true;

    public Task<bool> IsBiometricAvailableAsync() => Task.FromResult(false);

    public Task<bool> VerifyBiometricAsync() => Task.FromResult(false);

    public Task<bool> PromptVerificationAsync() => Task.FromResult(false);
}
