using System;
using System.Reflection;
using System.Threading.Tasks;
using Wino.Core.Domain.Interfaces;

namespace Wino.Mail.BackgroundSyncHost;

internal class HeadlessMailDialogServiceProxy : DispatchProxy
{
    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        // A background synchronization retry must never accept a certificate that has not been
        // explicitly trusted by the user in the foreground UI. Treat a missing prompt as a denial.
        if (targetMethod?.Name == nameof(IMailDialogService.ShowServerCertificateTrustDialogAsync))
            return Task.FromResult(false);

        throw new NotSupportedException(
            $"The dialog service method '{targetMethod?.Name ?? "<unknown>"}' is not available in the background synchronization host.");
    }
}
