using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Messaging;
using Serilog;
using Wino.Core.Domain.Enums;
using Wino.Core.Domain.Interfaces;
using Wino.Core.Domain.Messaging.UI;
using Wino.Platform.Windows.Services;
using Wino.NotificationHost.Contracts;

namespace Wino.Mail.BackgroundSyncHost;

/// <summary>
/// The WinUI mail-snooze scheduler turns due follow-ups into a toast. The headless process has no scheduler window,
/// so it listens for the same Woke event and asks the shared notification builder to deliver the equivalent toast.
/// </summary>
internal sealed class BackgroundFollowUpNotificationHost : IRecipient<MailSnoozeChanged>, IRecipient<MailFollowUpChanged>
{
    private readonly IMailSnoozeService _snoozeService;
    private readonly INotificationBuilder _notificationBuilder;
    private readonly INotificationHostClient _notificationHostClient;
    private readonly IMessenger _messenger;
    private readonly object _gate = new();
    private readonly HashSet<Task> _pending = [];
    private bool _stopping;

    public BackgroundFollowUpNotificationHost(
        IMailSnoozeService snoozeService,
        INotificationBuilder notificationBuilder,
        INotificationHostClient notificationHostClient,
        IMessenger messenger)
    {
        _snoozeService = snoozeService;
        _notificationBuilder = notificationBuilder;
        _notificationHostClient = notificationHostClient;
        _messenger = messenger;
        _messenger.Register<BackgroundFollowUpNotificationHost, MailSnoozeChanged>(
            this,
            static (recipient, message) => recipient.Receive(message));
        _messenger.Register<BackgroundFollowUpNotificationHost, MailFollowUpChanged>(
            this,
            static (recipient, message) => recipient.Receive(message));
    }

    public void Receive(MailSnoozeChanged message)
    {
        if (message.Reason == MailSnoozeChangeReason.Woke)
        {
            foreach (var row in message.Rows)
            {
                if (row.Kind == MailSnoozeKind.FollowUp)
                    QueueFollowUp(row);
            }

            return;
        }

        // A reply, move, delete, unsnooze or clear can invalidate a toast Windows was handed
        // before this headless process took over. Remove the pending copy before it can go stale.
        if (message.Reason is not (
            MailSnoozeChangeReason.Unsnoozed or
            MailSnoozeChangeReason.Cleared or
            MailSnoozeChangeReason.Ended or
            MailSnoozeChangeReason.Dropped))
        {
            return;
        }

        foreach (var row in message.Rows)
        {
            if (row.Kind != MailSnoozeKind.Snooze)
                continue;

            try
            {
                _notificationHostClient.RemoveScheduled(
                    NotificationHostApplication.Mail,
                    $"mail-snooze-{row.Id:N}");
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Could not remove the stale scheduled snooze toast for reminder {ReminderId}.", row.Id);
            }
        }
    }

    public void Receive(MailFollowUpChanged message)
    {
        // Due follows MailSnoozeChanged.Woke in the same service pass, so the new toast must remain.
        // Other state changes invalidate any previously displayed reminder for the same follow-up row.
        if (message.Reason is not (
            MailFollowUpChangeReason.Set or
            MailFollowUpChangeReason.Cancelled or
            MailFollowUpChangeReason.Replied or
            MailFollowUpChangeReason.Dropped))
        {
            return;
        }

        foreach (var row in message.Rows)
            QueueFollowUpRemoval(row.Id);
    }

    private void QueueFollowUpRemoval(Guid reminderId)
    {
        lock (_gate)
        {
            if (_stopping)
                return;

            var task = RemoveFollowUpAsync(reminderId);
            _pending.Add(task);
            _ = RemoveWhenCompleteAsync(task);
        }
    }

    private async Task RemoveFollowUpAsync(Guid reminderId)
    {
        try
        {
            await _notificationHostClient.RemoveByTagAsync(
                NotificationHostApplication.Mail,
                $"mail-followup-{reminderId:N}").ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Could not remove the stale follow-up notification for reminder {ReminderId}.", reminderId);
        }
    }

    private void QueueFollowUp(Wino.Core.Domain.Entities.Mail.MailSnooze row)
    {
        lock (_gate)
        {
            if (_stopping)
                return;

            var task = ShowFollowUpAsync(row);
            _pending.Add(task);
            _ = RemoveWhenCompleteAsync(task);
        }
    }

    private async Task RemoveWhenCompleteAsync(Task task)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        finally
        {
            lock (_gate)
                _pending.Remove(task);
        }
    }

    private async Task ShowFollowUpAsync(Wino.Core.Domain.Entities.Mail.MailSnooze row)
    {
        try
        {
            if (await _snoozeService.GetRepresentativeMailIdAsync(row).ConfigureAwait(false) is { } mailUniqueId)
            {
                await _notificationBuilder.CreateMailFollowUpNotificationAsync(
                    mailUniqueId,
                    $"mail-followup-{row.Id:N}").ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Could not show the headless follow-up notification for reminder {ReminderId}.", row.Id);
        }
    }

    public async Task StopAsync()
    {
        Task[] pending;
        lock (_gate)
            _stopping = true;

        _messenger.Unregister<MailSnoozeChanged>(this);
        _messenger.Unregister<MailFollowUpChanged>(this);

        lock (_gate)
            pending = _pending.ToArray();

        await Task.WhenAll(pending).ConfigureAwait(false);
    }
}
