using System.Globalization;
using Frontend.Admin.Dialogs;
using Frontend.Shared.Api;
using Frontend.Shared.Models;
using Frontend.Shared.Services;
using Frontend.Shared.UI;
using Microsoft.AspNetCore.Components;
using MudBlazor;

namespace Frontend.Admin.Pages;

public partial class SlotPoolDetails
{
    [Parameter] public int PoolId { get; set; }

    [Inject] private SlotsApi Slots { get; set; } = null!;
    [Inject] private SubjectsApi Subjects { get; set; } = null!;
    [Inject] private IDialogService DialogService { get; set; } = null!;
    [Inject] private ConfirmService Confirm { get; set; } = null!;
    [Inject] private NavigationManager Nav { get; set; } = null!;
    [Inject] private ISnackbar Snackbar { get; set; } = null!;

    private SlotPoolDetailsDto? _pool;
    private List<SlotPoolMemberDto> _members = [];
    private List<TaskDto> _subjectTasks = [];
    private bool _loading = true;
    private bool _savingRules;
    private int _tab;
    private string _memberSearch = "";

    // Live-editable pool properties
    private string _editName = "";
    private string? _editDescription;
    private double? _editMinPoints;
    private int? _editCooldownMinutes;
    private SlotRepeatPolicy _editRepeatPolicy;
    private int? _editMaxAttempts;
    private int _editFreezeMinutes;
    private string _editOpensLocal = "";
    private string _editClosesLocal = "";
    private IReadOnlyCollection<int> _editRequiredTaskIds = [];

    private List<SlotPoolMemberDto> FilteredMembers => _members
        .Where(m => string.IsNullOrWhiteSpace(_memberSearch)
                    || $"{m.LastName} {m.FirstName}".Contains(_memberSearch.Trim(), StringComparison.CurrentCultureIgnoreCase)
                    || m.GroupName.Contains(_memberSearch.Trim(), StringComparison.CurrentCultureIgnoreCase))
        .ToList();

    protected override async Task OnParametersSetAsync() => await LoadAsync();

    private async Task LoadAsync()
    {
        _loading = true;
        try
        {
            _pool = await Slots.GetPoolAsync(PoolId);
            _members = await Slots.GetMembersAsync(PoolId);
            try { _subjectTasks = await Subjects.GetTasksAsync(_pool.SubjectId); }
            catch (ApiException) { _subjectTasks = []; }
            SyncEditFields();
        }
        catch (ApiException ex) { Snackbar.Add(SlotText.Error(ex), Severity.Error); }
        finally { _loading = false; }
    }

    private void SyncEditFields()
    {
        if (_pool is null) return;
        _editName = _pool.Name;
        _editDescription = _pool.Description;
        _editMinPoints = _pool.MinPoints;
        _editCooldownMinutes = _pool.CooldownMinutes;
        _editRepeatPolicy = _pool.RepeatPolicy;
        _editMaxAttempts = _pool.MaxAttempts;
        _editFreezeMinutes = _pool.ChangeFreezeMinutes;
        _editOpensLocal = ToLocalInput(_pool.RegistrationOpensAtUtc);
        _editClosesLocal = ToLocalInput(_pool.RegistrationClosesAtUtc);
        _editRequiredTaskIds = _pool.RequiredTasks.Select(t => t.TaskId).ToList();
    }

    private async Task ToggleRegistrationOpenAsync(bool open)
    {
        if (_pool is null) return;
        try
        {
            var req = BuildSaveRequest(open);
            _pool = await Slots.UpdatePoolAsync(PoolId, req);
            SyncEditFields();
            _members = await Slots.GetMembersAsync(PoolId);
        }
        catch (ApiException ex) { Snackbar.Add(SlotText.Error(ex), Severity.Error); }
    }

    private async Task SaveRulesAsync()
    {
        if (_pool is null) return;
        _savingRules = true;
        try
        {
            _pool = await Slots.UpdatePoolAsync(PoolId, BuildSaveRequest(_pool.IsRegistrationOpen));
            SyncEditFields();
            _members = await Slots.GetMembersAsync(PoolId);
            Snackbar.Add(SlotText.T("Свойства пула сохранены.", "Pool settings saved."), Severity.Success);
        }
        catch (ApiException ex) { Snackbar.Add(SlotText.Error(ex), Severity.Error); }
        finally { _savingRules = false; }
    }

    private SaveSlotPoolRequest BuildSaveRequest(bool isOpen) => new(
        _editName.Trim(),
        string.IsNullOrWhiteSpace(_editDescription) ? null : _editDescription.Trim(),
        _pool!.SubjectId,
        isOpen,
        FromLocalInput(_editOpensLocal),
        FromLocalInput(_editClosesLocal),
        _editMinPoints,
        _editCooldownMinutes is > 0 ? _editCooldownMinutes : null,
        _editRepeatPolicy,
        _editRepeatPolicy == SlotRepeatPolicy.Allowed ? _editMaxAttempts : null,
        _editFreezeMinutes,
        _editRequiredTaskIds.ToList());

    private async Task OpenAddMembersDialogAsync()
    {
        if (_pool is null) return;
        var parameters = new DialogParameters<AddSlotMembersDialog>
        {
            { x => x.PoolId, PoolId },
            { x => x.HasRequiredTasks, _pool.RequiredTasks.Count > 0 },
        };
        var dialog = await DialogService.ShowAsync<AddSlotMembersDialog>("", parameters, new DialogOptions { MaxWidth = MaxWidth.Medium, FullWidth = true });
        var result = await dialog.Result;
        if (result is { Canceled: false, Data: BulkAddSlotPoolMembersResultDto added })
        {
            Snackbar.Add(
                SlotText.T($"Добавлено студентов: {added.AddedCount}", $"Added students: {added.AddedCount}"),
                Severity.Success);
            await LoadAsync();
        }
    }

    private async Task ToggleBypassAsync(SlotPoolMemberDto member, bool bypass)
    {
        try
        {
            await Slots.UpdateMemberAsync(PoolId, member.StudentId, new UpdateSlotPoolMemberRequest(bypass, member.CustomUnlockAtUtc, member.Note));
            _members = await Slots.GetMembersAsync(PoolId);
        }
        catch (ApiException ex) { Snackbar.Add(SlotText.Error(ex), Severity.Error); }
    }

    private async Task RemoveMemberAsync(SlotPoolMemberDto member)
    {
        var msg = member.ActiveBooking is { } ab
            ? SlotText.T(
                $"У студента {member.LastName} {member.FirstName} есть активная запись ({ab.SessionName} {SlotText.FormatSlotRange(ab.StartsAtUtc, ab.EndsAtUtc)}). Удалить из пула и освободить слот?",
                $"{member.LastName} {member.FirstName} has an active booking ({ab.SessionName}). Remove from pool and release the slot?")
            : SlotText.T($"Убрать {member.LastName} {member.FirstName} из списка допущенных?", $"Remove {member.LastName} {member.FirstName} from this pool?");

        var ok = await Confirm.ConfirmAsync(SlotText.T("Удалить из пула?", "Remove from pool?"), msg);
        if (!ok) return;

        try
        {
            await Slots.RemoveMemberAsync(PoolId, member.StudentId, cancelActiveBooking: true);
            await LoadAsync();
        }
        catch (ApiException ex) { Snackbar.Add(SlotText.Error(ex), Severity.Error); }
    }

    private async Task CreateSessionAsync()
    {
        var parameters = new DialogParameters<CreateSlotSessionDialog> { { x => x.PoolId, PoolId } };
        var dialog = await DialogService.ShowAsync<CreateSlotSessionDialog>("", parameters, new DialogOptions { MaxWidth = MaxWidth.Small, FullWidth = true });
        var result = await dialog.Result;
        if (result is { Canceled: false })
        {
            Snackbar.Add(SlotText.T("Событие и слоты созданы.", "Session and slots created."), Severity.Success);
            await LoadAsync();
        }
    }

    private async Task DeleteSessionAsync(SlotSessionSummaryDto session)
    {
        var ok = await Confirm.ConfirmAsync(
            SlotText.T("Удалить событие?", "Delete session?"),
            SlotText.T($"Удалить пустое событие «{session.Name}»?", $"Delete empty session “{session.Name}”?"));
        if (!ok) return;

        try
        {
            await Slots.DeleteSessionAsync(session.Id);
            await LoadAsync();
        }
        catch (ApiException ex) { Snackbar.Add(SlotText.Error(ex), Severity.Error); }
    }

    private async Task ToggleArchiveAsync()
    {
        if (_pool is null) return;
        var archive = !_pool.IsArchived;
        var ok = await Confirm.ConfirmAsync(
            archive ? SlotText.T("Архивировать пул?", "Archive pool?") : SlotText.T("Вернуть пул из архива?", "Restore pool?"),
            archive ? SlotText.T("Пул будет скрыт от студентов.", "The pool will be hidden from students.") : SlotText.T("Пул вернётся в текущие.", "The pool will become active again."));
        if (!ok) return;

        try
        {
            await Slots.ArchivePoolAsync(PoolId, archive);
            await LoadAsync();
        }
        catch (ApiException ex) { Snackbar.Add(SlotText.Error(ex), Severity.Error); }
    }

    private async Task DeletePoolAsync()
    {
        if (_pool is null) return;
        var ok = await Confirm.ConfirmAsync(
            SlotText.T("Удалить пул полностью?", "Delete pool permanently?"),
            SlotText.T($"Пул «{_pool.Name}», все его события и записи будут удалены без возможности восстановления.", $"Pool “{_pool.Name}” and all its sessions and bookings will be permanently deleted."));
        if (!ok) return;

        try
        {
            await Slots.DeletePoolAsync(PoolId);
            Nav.NavigateTo("/admin/slots");
        }
        catch (ApiException ex) { Snackbar.Add(SlotText.Error(ex), Severity.Error); }
    }

    private string FormatSelectedTasks(IReadOnlyList<string> selected) =>
        selected.Count == 0
            ? ""
            : selected.Count <= 3
                ? string.Join(", ", _subjectTasks.Where(t => _editRequiredTaskIds.Contains(t.Id)).Select(t => t.Name))
                : SlotText.T($"Выбрано задач: {selected.Count}", $"{selected.Count} tasks selected");

    private static string MemberBlockLabel(SlotPoolMemberDto m)
    {
        var e = m.Eligibility;
        if (!e.RepeatAllowed) return SlotText.T("Повтор закрыт", "No repeats left");
        if (!e.CooldownPassed && e.UnlockAtUtc is DateTime u)
            return SlotText.T($"Охлаждение ({SlotText.FormatRemaining(u)})", $"Cooldown ({SlotText.FormatRemaining(u)})");
        if (!e.PointsMet && e.RequiredMinPoints is double min)
            return SlotText.T($"Баллы {e.CurrentPoints}/{min}", $"Points {e.CurrentPoints}/{min}");
        if (!e.TasksMet)
            return SlotText.T($"Нет задач ({e.MissingTaskNames.Count})", $"Missing tasks ({e.MissingTaskNames.Count})");
        if (!e.WindowOpen) return SlotText.T("Окно закрыто", "Window closed");
        return SlotText.T("Ограничен", "Restricted");
    }

    private static string ToLocalInput(DateTime? utc) =>
        utc is null ? "" : utc.Value.ToLocalTime().ToString("yyyy-MM-ddTHH:mm", CultureInfo.InvariantCulture);

    private static DateTime? FromLocalInput(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (DateTime.TryParseExact(value, "yyyy-MM-ddTHH:mm", CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var local))
            return local.ToUniversalTime();
        return null;
    }
}
