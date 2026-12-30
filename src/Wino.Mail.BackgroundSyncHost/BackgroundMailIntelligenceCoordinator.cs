using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Wino.Core.Domain.Interfaces;
using Wino.Core.Domain.Models.Intelligence;
using Wino.Core.Domain.Models.SemanticIndexing;

namespace Wino.Mail.BackgroundSyncHost;

/// <summary>
/// Wino Intelligence setup and its management UI are not available in the headless Windows host.
/// Avoid retaining the normal coordinator's per-message pending queue while the user cannot act on it.
/// The foreground WinUI process keeps the regular coordinator and all of its behavior.
/// </summary>
internal sealed class BackgroundMailIntelligenceCoordinator : IMailIntelligenceCoordinator
{
    public Task InitializeAsync() => Task.CompletedTask;

    public Task ResumeAsync(CancellationToken cancellationToken = default)
        => Task.CompletedTask;

    public Task CancelAllAsync(CancellationToken cancellationToken = default)
        => Task.CompletedTask;

    public Task StartProcessingAsync(
        Guid localMailAccountId,
        IReadOnlyCollection<string> remoteMessageIds,
        CancellationToken cancellationToken = default)
        => Task.CompletedTask;

    public Task<IReadOnlySet<string>> GetAutomaticallyProcessedAsync(
        Guid localMailAccountId,
        IReadOnlyCollection<SynchronizedMailCapture> captures,
        CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlySet<string>>(new HashSet<string>(StringComparer.Ordinal));

    public Task ProcessMessageAsync(
        Guid localMailAccountId,
        string mailUniqueId,
        CancellationToken cancellationToken = default)
        => Task.CompletedTask;

    public Task CancelAsync(Guid localMailAccountId, CancellationToken cancellationToken = default)
        => Task.CompletedTask;

    public MailIntelligenceJobSnapshot GetJobSnapshot(Guid localMailAccountId)
        => MailIntelligenceJobSnapshot.Idle(localMailAccountId);

    public Task<MailIntelligenceAccountState> GetStateAsync(
        Guid localMailAccountId,
        CancellationToken cancellationToken = default)
        => Task.FromResult(MailIntelligenceAccountState.Empty);

    public Task<MailMessageIntelligenceState> GetMessageStateAsync(
        Guid localMailAccountId,
        string mailUniqueId,
        CancellationToken cancellationToken = default)
        => Task.FromResult(MailMessageIntelligenceState.NotProcessed);

    public Task DeleteLocalIntelligenceAsync(Guid localMailAccountId, CancellationToken cancellationToken = default)
        => Task.CompletedTask;

    public Task ResetLocalStateAsync(CancellationToken cancellationToken = default)
        => Task.CompletedTask;
}
