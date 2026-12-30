using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Windows.AppNotifications;
using Serilog;
using Windows.ApplicationModel;
using Windows.Data.Xml.Dom;
using Windows.UI.Notifications;
using Wino.Core.Domain;
using Wino.Core.Domain.Entities.Calendar;
using Wino.Core.Domain.Entities.Mail;
using Wino.Core.Domain.Entities.Shared;
using Wino.Core.Domain.Enums;
using Wino.Core.Domain.Extensions;
using Wino.Core.Domain.Interfaces;
using Wino.Core.Domain.Models.Calendar;
using Wino.Core.Domain.Models.Notifications;
using Wino.NotificationHost.Contracts;
using Wino.Platform.Windows.Services;
using Wino.Services.Interfaces;

namespace Wino.Mail.BackgroundSyncHost;

internal sealed class HeadlessNotificationBuilder(
    IAccountService accountService,
    IMailService mailService,
    IUnreadBadgeService unreadBadgeService,
    IPreferencesService preferencesService,
    INotificationPolicyService notificationPolicyService,
    IAppLockService appLockService,
    INotificationHostClient notificationHostClient,
    IApplicationConfiguration applicationConfiguration) : INotificationBuilder
{
    private static readonly TimeSpan CalendarReminderDeliveryTolerance = TimeSpan.FromMinutes(5);
    private readonly string _calendarReminderToastPlanPath = Path.Combine(
        applicationConfiguration.ApplicationDataFolderPath,
        "calendar-reminder-toasts.txt");

    public async Task CreateNotificationsAsync(IEnumerable<MailCopy> downloadedMailItems)
    {
        try
        {
            var accounts = await accountService.GetAccountsAsync().ConfigureAwait(false);
            var notifications = new List<(MailCopy Mail, MailAccountPreferences? Preferences)>();
            var downloadedCount = 0;
            var missingMailCount = 0;
            var disabledCount = 0;
            var outsideScopeCount = 0;

            foreach (var downloadedMail in downloadedMailItems ?? [])
            {
                downloadedCount++;
                try
                {
                    var mail = await mailService.GetSingleMailItemAsync(downloadedMail.UniqueId).ConfigureAwait(false);
                    if (mail is null)
                    {
                        missingMailCount++;
                        continue;
                    }

                    var account = accounts.FirstOrDefault(candidate => candidate.Id == mail.AssignedFolder?.MailAccountId);
                    var settings = NotificationSettingsResolver.ResolveMail(preferencesService, account?.Preferences);
                    if (!settings.IsEnabled)
                    {
                        disabledCount++;
                        continue;
                    }

                    if (!NotificationContentRules.IsWithinNotificationScope(mail, settings))
                    {
                        outsideScopeCount++;
                        continue;
                    }

                    notifications.Add((mail, account?.Preferences));
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "Background notification preparation failed for mail {MailUniqueId}", downloadedMail.UniqueId);
                }
            }

            if (downloadedCount > 0)
                Log.Information("Background mail notification evaluation: {DownloadedCount} downloaded, {EligibleCount} eligible, {MissingMailCount} unavailable, {DisabledCount} disabled, {OutsideScopeCount} outside notification scope.",
                    downloadedCount, notifications.Count, missingMailCount, disabledCount, outsideScopeCount);

            if (notifications.Count == 0)
                return;

            var visibleMailItems = notifications
                .Where(item => !NotificationSettingsResolver.HidesNotificationContent(item.Preferences))
                .ToList();
            var hiddenMailGroups = notifications
                .Where(item => NotificationSettingsResolver.HidesNotificationContent(item.Preferences))
                .GroupBy(item => item.Preferences?.AccountId ?? Guid.Empty)
                .ToList();

            if (visibleMailItems.Count > NotificationContentRules.MaxIndividualMailNotifications)
            {
                var summary = NotificationContentRules.ComposeSummaryText(visibleMailItems.Count);
                var payload = HeadlessNotificationPayloadBuilder.Build(
                    new[] { summary.Title, summary.Body ?? string.Empty },
                    HeadlessNotificationPayloadBuilder.Arguments((Constants.ToastModeKey, Constants.ToastModeMail)),
                    new[]
                    {
                        (Translator.Buttons_Dismiss, HeadlessNotificationPayloadBuilder.Arguments(
                            (Constants.ToastDismissActionKey, bool.TrueString)))
                    },
                    audioEvent: HeadlessNotificationPayloadBuilder.GetAudioEvent(
                        NotificationSettingsResolver.ResolveMail(preferencesService, null).Sound));

                await ShowAsync(NotificationHostApplication.Mail, payload, accountPreferences: null).ConfigureAwait(false);
            }
            else
            {
                foreach (var (mail, accountPreferences) in visibleMailItems)
                    await CreateMailNotificationAsync(mail, accountPreferences).ConfigureAwait(false);
            }

            foreach (var hiddenGroup in hiddenMailGroups)
            {
                var group = hiddenGroup.ToList();
                var accountPreferences = group[0].Preferences;

                if (group.Count == 1)
                {
                    await CreateMailNotificationAsync(group[0].Mail, accountPreferences).ConfigureAwait(false);
                }
                else
                {
                    await CreateHiddenMailSummaryNotificationAsync(group.Count, accountPreferences).ConfigureAwait(false);
                }
            }

            await UpdateTaskbarIconBadgeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Background mail notification creation failed.");
        }
    }

    private async Task CreateHiddenMailSummaryNotificationAsync(int count, MailAccountPreferences? accountPreferences)
    {
        var payload = HeadlessNotificationPayloadBuilder.Build(
            new[] { NotificationContentRules.HiddenMailTitle, NotificationContentRules.ComposeHiddenMailText(count) },
            HeadlessNotificationPayloadBuilder.Arguments((Constants.ToastModeKey, Constants.ToastModeMail)),
            new[]
            {
                (Translator.Buttons_Dismiss, HeadlessNotificationPayloadBuilder.Arguments(
                    (Constants.ToastDismissActionKey, bool.TrueString)))
            },
            audioEvent: HeadlessNotificationPayloadBuilder.GetAudioEvent(
                NotificationSettingsResolver.ResolveMail(preferencesService, accountPreferences).Sound));

        await ShowAsync(
            NotificationHostApplication.Mail,
            payload,
            $"hidden-{Guid.NewGuid():N}",
            accountPreferences).ConfigureAwait(false);
    }

    private async Task CreateMailNotificationAsync(MailCopy mail, MailAccountPreferences? accountPreferences)
    {
        try
        {
            var settings = NotificationSettingsResolver.ResolveMail(preferencesService, accountPreferences);
            var hidesContent = NotificationSettingsResolver.HidesNotificationContent(accountPreferences);
            var texts = new List<string>();

            if (hidesContent)
            {
                texts.Add(NotificationContentRules.HiddenMailTitle);
                texts.Add(NotificationContentRules.ComposeHiddenMailText(1));
            }
            else
            {
                var text = NotificationContentRules.ComposeMailText(mail, settings.Content);
                texts.Add(text.Title);
                if (text.Subtitle is not null)
                    texts.Add(text.Subtitle);
                if (text.Body is not null)
                    texts.Add(text.Body);
            }

            var arguments = HeadlessNotificationPayloadBuilder.Arguments(
                (Constants.ToastMailUniqueIdKey, mail.UniqueId.ToString()),
                (Constants.ToastActionKey, MailOperation.Navigate.ToString()),
                (Constants.ToastModeKey, Constants.ToastModeMail));
            var buttons = new List<(string Content, IReadOnlyDictionary<string, string> Arguments)>();

            if (!appLockService.AreNotificationsReadOnly)
            {
                var (firstAction, secondAction) = NotificationContentRules.ResolveMailActions(
                    preferencesService.FirstMailNotificationAction,
                    preferencesService.SecondMailNotificationAction);

                foreach (var action in new[] { firstAction, secondAction })
                {
                    if (hidesContent && NotificationContentRules.IsReplyAction(action))
                        continue;

                    buttons.Add((
                        NotificationContentRules.MailActionTitle(action),
                        HeadlessNotificationPayloadBuilder.Arguments(
                            (Constants.ToastMailUniqueIdKey, mail.UniqueId.ToString()),
                            (Constants.ToastActionKey, action.ToString()),
                            (Constants.ToastModeKey, Constants.ToastModeMail))));
                }
            }

            buttons.Add((
                Translator.Buttons_Dismiss,
                HeadlessNotificationPayloadBuilder.Arguments((Constants.ToastDismissActionKey, bool.TrueString))));

            var payload = HeadlessNotificationPayloadBuilder.Build(
                texts,
                arguments,
                buttons,
                audioEvent: HeadlessNotificationPayloadBuilder.GetAudioEvent(settings.Sound));

            await ShowAsync(
                NotificationHostApplication.Mail,
                payload,
                mail.UniqueId.ToString(),
                accountPreferences).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Background mail notification failed for mail {MailUniqueId}", mail.UniqueId);
        }
    }

    public Task UpdateTaskbarIconBadgeAsync() => UpdateBadgeAsync();

    public Task AddCalendarTaskbarBadgeCountAsync(int count)
    {
        if (count > 0)
            UpdateBadge("CalendarApp", count);

        return Task.CompletedTask;
    }

    public Task ClearCalendarTaskbarBadgeAsync()
    {
        UpdateBadge("CalendarApp", null);
        return Task.CompletedTask;
    }

    public void RemoveNotification(Guid mailUniqueId)
    {
        _ = notificationHostClient.RemoveByTagAsync(NotificationHostApplication.Mail, mailUniqueId.ToString());
    }

    public void CreateAttentionRequiredNotification(MailAccount account)
        => _ = ShowAttentionSafeAsync(account);

    public void CreateReaderRuntimeMissingNotification()
    {
    }

    public Task CreateTestNotificationsAsync(IEnumerable<MailCopy> mailItems) => Task.CompletedTask;
    public Task CreateTestCalendarReminderNotificationAsync(CalendarItem calendarItem) => Task.CompletedTask;
    public Task CreateTestPeopleNotificationAsync(AccountContact contact) => Task.CompletedTask;
    public Task CreateTestTaskReminderNotificationAsync(AccountTask task) => Task.CompletedTask;
    public Task UpdateJumpListOptionsAsync() => Task.CompletedTask;

    public async Task CreateCalendarReminderNotificationAsync(CalendarItem calendarItem, long duration)
    {
        if (calendarItem is null)
            return;

        try
        {
            var tag = $"calendar-reminder-{calendarItem.Id:N}-{duration}";
            if (WasCalendarReminderHandedToWindows(tag, DateTimeOffset.Now))
            {
                Log.Debug("Skipping calendar reminder {Tag}; Windows already owns its scheduled toast.", tag);
                return;
            }

            var accountPreferences = calendarItem.AssignedCalendar?.AccountId is { } accountId
                ? (await accountService.GetAccountAsync(accountId).ConfigureAwait(false))?.Preferences
                : null;
            var hidesContent = NotificationSettingsResolver.HidesNotificationContent(accountPreferences);
            var isReadOnly = appLockService.AreNotificationsReadOnly;
            var texts = new List<string>();

            if (hidesContent)
            {
                texts.Add(NotificationContentRules.HiddenCalendarReminderTitle);
                texts.Add(NotificationContentRules.ComposeHiddenCalendarReminderText());
            }
            else
            {
                var localStart = calendarItem.GetLocalStartDate();
                texts.Add(calendarItem.Title);
                texts.Add($"{NotificationContentRules.GetCalendarReminderContext(localStart, DateTime.Now)} - {localStart:g}");
                if (!string.IsNullOrWhiteSpace(calendarItem.Location))
                    texts.Add(calendarItem.Location);
            }

            var arguments = HeadlessNotificationPayloadBuilder.Arguments(
                (Constants.ToastCalendarActionKey, Constants.ToastCalendarNavigateAction),
                (Constants.ToastCalendarItemIdKey, calendarItem.Id.ToString()),
                (Constants.ToastModeKey, Constants.ToastModeCalendar));

            var buttons = new List<(string Content, IReadOnlyDictionary<string, string> Arguments)>();
            (string Id, string DefaultInput, IReadOnlyDictionary<string, string> Options)? selection = null;
            var allowedSnoozeMinutes = CalendarReminderSnoozeOptions.GetAllowedSnoozeMinutes(
                duration,
                preferencesService.DefaultReminderDurationInSeconds);

            if (allowedSnoozeMinutes.Count > 0 && !isReadOnly)
            {
                var preferredSnoozeMinutes = preferencesService.DefaultSnoozeDurationInMinutes;
                var defaultSnoozeMinutes = allowedSnoozeMinutes.Contains(preferredSnoozeMinutes)
                    ? preferredSnoozeMinutes
                    : allowedSnoozeMinutes[0];

                selection = (
                    Constants.ToastCalendarSnoozeDurationInputId,
                    defaultSnoozeMinutes.ToString(),
                    allowedSnoozeMinutes.ToDictionary(
                        minutes => minutes.ToString(),
                        minutes => string.Format(Translator.CalendarReminder_SnoozeMinutesOption, minutes),
                        StringComparer.Ordinal));

                buttons.Add((
                    Translator.CalendarReminder_SnoozeAction,
                    HeadlessNotificationPayloadBuilder.Arguments(
                        (Constants.ToastCalendarActionKey, Constants.ToastCalendarSnoozeAction),
                        (Constants.ToastCalendarItemIdKey, calendarItem.Id.ToString()),
                        (Constants.ToastModeKey, Constants.ToastModeCalendar))));
            }

            buttons.Add((
                Translator.Buttons_Open,
                HeadlessNotificationPayloadBuilder.Arguments(
                    (Constants.ToastCalendarActionKey, Constants.ToastCalendarNavigateAction),
                    (Constants.ToastCalendarItemIdKey, calendarItem.Id.ToString()),
                    (Constants.ToastModeKey, Constants.ToastModeCalendar))));

            if (!hidesContent && !isReadOnly && CalendarJoinLinkResolver.TryGetEffectiveJoinUri(calendarItem, out _))
            {
                buttons.Add((
                    Translator.CalendarEventDetails_JoinOnline,
                    HeadlessNotificationPayloadBuilder.Arguments(
                        (Constants.ToastCalendarActionKey, Constants.ToastCalendarJoinOnlineAction),
                        (Constants.ToastCalendarItemIdKey, calendarItem.Id.ToString()),
                        (Constants.ToastModeKey, Constants.ToastModeCalendar))));
            }

            buttons.Add((
                Translator.Buttons_Dismiss,
                HeadlessNotificationPayloadBuilder.Arguments((Constants.ToastDismissActionKey, bool.TrueString))));

            var payload = HeadlessNotificationPayloadBuilder.Build(
                texts,
                arguments,
                buttons,
                scenario: "reminder",
                audioEvent: HeadlessNotificationPayloadBuilder.GetAudioEvent(preferencesService.CalendarNotificationSoundEvent),
                selection: selection);

            await ShowAsync(
                NotificationHostApplication.Calendar,
                payload,
                tag,
                accountPreferences).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Background calendar reminder notification failed for event {CalendarItemId}", calendarItem.Id);
        }
    }

    public async Task CreateTaskReminderNotificationAsync(AccountTask task)
    {
        if (task is null || !preferencesService.AreTaskRemindersEnabled)
            return;

        try
        {
            var accountPreferences = (await accountService.GetAccountAsync(task.MailAccountId).ConfigureAwait(false))?.Preferences;
            var texts = new List<string>();

            if (NotificationSettingsResolver.HidesNotificationContent(accountPreferences))
            {
                texts.Add(Translator.TaskReminder_HiddenTitle);
            }
            else
            {
                texts.Add(string.IsNullOrWhiteSpace(task.Title) ? Translator.ToDoPage_NewTask : task.Title);
                if (task.DueDate is { } dueDate)
                    texts.Add(string.Format(Translator.ToDoPage_DueOn, dueDate.ToString("D")));
            }

            var taskId = task.Id.ToString();
            var arguments = HeadlessNotificationPayloadBuilder.Arguments(
                (Constants.ToastModeKey, Constants.ToastModeTasks),
                (Constants.ToastTaskIdKey, taskId),
                (Constants.ToastTaskActionKey, Constants.ToastTaskOpenAction));
            var buttons = new List<(string Content, IReadOnlyDictionary<string, string> Arguments)>();

            if (!appLockService.AreNotificationsReadOnly)
            {
                buttons.Add((
                    Translator.ToDoPage_MarkCompleted,
                    HeadlessNotificationPayloadBuilder.Arguments(
                        (Constants.ToastTaskActionKey, Constants.ToastTaskCompleteAction),
                        (Constants.ToastTaskIdKey, taskId),
                        (Constants.ToastModeKey, Constants.ToastModeTasks))));
                buttons.Add((
                    Translator.CalendarReminder_SnoozeAction,
                    HeadlessNotificationPayloadBuilder.Arguments(
                        (Constants.ToastTaskActionKey, Constants.ToastTaskSnoozeAction),
                        (Constants.ToastTaskIdKey, taskId),
                        (Constants.ToastModeKey, Constants.ToastModeTasks))));
            }

            buttons.Add((
                Translator.Buttons_Open,
                HeadlessNotificationPayloadBuilder.Arguments(
                    (Constants.ToastTaskActionKey, Constants.ToastTaskOpenAction),
                    (Constants.ToastTaskIdKey, taskId),
                    (Constants.ToastModeKey, Constants.ToastModeTasks))));
            buttons.Add((
                Translator.Buttons_Dismiss,
                HeadlessNotificationPayloadBuilder.Arguments((Constants.ToastDismissActionKey, bool.TrueString))));

            var payload = HeadlessNotificationPayloadBuilder.Build(
                texts,
                arguments,
                buttons,
                scenario: "reminder",
                audioEvent: HeadlessNotificationPayloadBuilder.GetAudioEvent(preferencesService.TaskNotificationSoundEvent));

            await ShowAsync(
                NotificationHostApplication.Tasks,
                payload,
                $"task-reminder-{task.Id:N}",
                accountPreferences,
                NotificationKind.TaskReminder).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Background task reminder notification failed for task {TaskId}", task.Id);
        }
    }

    public async Task CreateMailFollowUpNotificationAsync(Guid mailUniqueId, string tag)
    {
        try
        {
            var mail = await mailService.GetSingleMailItemAsync(mailUniqueId).ConfigureAwait(false);
            if (mail?.AssignedFolder == null)
                return;

            var account = await accountService.GetAccountAsync(mail.AssignedFolder.MailAccountId).ConfigureAwait(false);
            var accountPreferences = account?.Preferences;
            var settings = NotificationSettingsResolver.ResolveMail(preferencesService, accountPreferences);
            if (!settings.IsEnabled)
                return;

            var texts = new List<string> { Translator.MailFollowUp_NoReplyYet };
            if (NotificationSettingsResolver.HidesNotificationContent(accountPreferences) ||
                settings.Content == MailNotificationContent.Nothing)
            {
                texts.Add(NotificationContentRules.ComposeHiddenMailText(1));
            }
            else
            {
                texts.Add(string.IsNullOrWhiteSpace(mail.Subject) ? Translator.MailItemNoSubject : mail.Subject);
            }

            var arguments = HeadlessNotificationPayloadBuilder.Arguments(
                (Constants.ToastMailUniqueIdKey, mail.UniqueId.ToString()),
                (Constants.ToastActionKey, MailOperation.Navigate.ToString()),
                (Constants.ToastModeKey, Constants.ToastModeMail));
            var buttons = new List<(string Content, IReadOnlyDictionary<string, string> Arguments)>
            {
                (
                    Translator.Buttons_Dismiss,
                    HeadlessNotificationPayloadBuilder.Arguments((Constants.ToastDismissActionKey, bool.TrueString))
                )
            };
            var payload = HeadlessNotificationPayloadBuilder.Build(
                texts,
                arguments,
                buttons,
                audioEvent: HeadlessNotificationPayloadBuilder.GetAudioEvent(settings.Sound));

            await ShowAsync(
                NotificationHostApplication.Mail,
                payload,
                tag,
                accountPreferences).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Background follow-up notification failed for mail {MailUniqueId}", mailUniqueId);
        }
    }

    /// <summary>
    /// The foreground calendar scheduler persists every toast handed to Windows. The same plan is
    /// read here so the headless reminder poll does not issue a duplicate when Windows has already
    /// displayed (or is still about to display) that reminder.
    /// </summary>
    private bool WasCalendarReminderHandedToWindows(string tag, DateTimeOffset now)
    {
        try
        {
            if (!File.Exists(_calendarReminderToastPlanPath))
                return false;

            foreach (var line in File.ReadLines(_calendarReminderToastPlanPath))
            {
                var parts = line.Split('\t');
                if (parts.Length != 2 ||
                    !string.Equals(parts[0], tag, StringComparison.Ordinal) ||
                    !long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var milliseconds))
                {
                    continue;
                }

                var delivery = DateTimeOffset.FromUnixTimeMilliseconds(milliseconds);
                return (delivery - now).Duration() <= CalendarReminderDeliveryTolerance;
            }

            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or ArgumentOutOfRangeException)
        {
            // When the foreground plan cannot be read, prefer not to risk duplicate user-facing reminders.
            Log.Warning(ex, "Could not read the foreground calendar reminder plan; suppressing reminder {Tag}.", tag);
            return true;
        }
    }

    private async Task ShowAttentionSafeAsync(MailAccount account)
    {
        try
        {
            if (account?.Preferences?.IsNotificationsEnabled != true)
                return;

            var arguments = HeadlessNotificationPayloadBuilder.Arguments(
                (Constants.ToastMailAccountIdKey, account.Id.ToString()),
                (Constants.ToastModeKey, Constants.ToastModeMail));

            var buttons = new[]
            {
                (
                    Translator.Buttons_FixAccount,
                    HeadlessNotificationPayloadBuilder.Arguments(
                        (Constants.ToastMailAccountIdKey, account.Id.ToString()),
                        (Constants.ToastModeKey, Constants.ToastModeMail))
                ),
                (
                    Translator.Buttons_Dismiss,
                    HeadlessNotificationPayloadBuilder.Arguments(
                        (Constants.ToastDismissActionKey, bool.TrueString))
                )
            };

            var payload = HeadlessNotificationPayloadBuilder.Build(
                new[]
                {
                    Translator.Exception_AccountNeedsAttention_Title,
                    string.Format(Translator.Exception_AccountNeedsAttention_Message, account.Name)
                },
                arguments,
                buttons,
                audioEvent: HeadlessNotificationPayloadBuilder.GetAudioEvent(NotificationSoundEvent.Default));

            await ShowAsync(
                NotificationHostApplication.Mail,
                payload,
                kindOverride: NotificationKind.Other).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Background account-attention notification failed for account {AccountId}", account?.Id);
        }
    }

    private async Task ShowAsync(
        NotificationHostApplication application,
        string payload,
        string? tag = null,
        MailAccountPreferences? accountPreferences = null,
        NotificationKind? kindOverride = null)
    {
        var decision = notificationPolicyService.Evaluate(
            kindOverride ?? (application == NotificationHostApplication.Mail
                ? NotificationKind.Mail
                : NotificationKind.CalendarReminder),
            accountPreferences,
            DateTimeOffset.Now);

        if (!decision.ShouldDeliver)
            return;

        var notification = new AppNotification(payload) { Group = "wino" };
        if (!string.IsNullOrWhiteSpace(tag))
            notification.Tag = tag;

        await notificationHostClient
            .ShowAsync(application, notification)
            .ConfigureAwait(false);

        Log.Information("Background {NotificationApplication} toast submitted to Windows.", application);
    }

    private async Task UpdateBadgeAsync()
    {
        try
        {
            var snapshot = await unreadBadgeService.GetSnapshotAsync().ConfigureAwait(false);
            UpdateBadge("App", snapshot.TaskbarUnreadCount > 0 ? snapshot.TaskbarUnreadCount : null);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Background taskbar badge update failed.");
        }
    }

    private static void UpdateBadge(string applicationId, int? count)
    {
        var updater = BadgeUpdateManager.CreateBadgeUpdaterForApplication(
            $"{Package.Current.Id.FamilyName}!{applicationId}");

        if (!count.HasValue || count.Value <= 0)
        {
            updater.Clear();
            return;
        }

        var document = BadgeUpdateManager.GetTemplateContent(BadgeTemplateType.BadgeNumber);
        if (document.SelectSingleNode("/badge") is not XmlElement badgeElement)
        {
            updater.Clear();
            return;
        }

        badgeElement.SetAttribute("value", count.Value.ToString());
        updater.Update(new BadgeNotification(document));
    }

}
