using Frontend.Admin.Dialogs;
using Frontend.Shared.Api;
using Frontend.Shared.Models;
using Frontend.Shared.Services;
using Frontend.Shared.UI;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.SignalR.Client;
using MudBlazor;

namespace Frontend.Admin.Pages;

public partial class SlotSessionDetails : IAsyncDisposable
{
    private static readonly TimeSpan ReloadDelay = TimeSpan.FromMilliseconds(250);

    [Parameter] public int SessionId { get; set; }

    [Inject] private SlotsApi Slots { get; set; } = null!;
    [Inject] private AuthService Auth { get; set; } = null!;
    [Inject] private NavigationManager Nav { get; set; } = null!;
    [Inject] private IDialogService DialogService { get; set; } = null!;
    [Inject] private ConfirmService Confirm { get; set; } = null!;
    [Inject] private ISnackbar Snackbar { get; set; } = null!;

    private SlotSessionDetailsDto? _session;
    private bool _loading = true;
    private bool _busy;
    private int _viewTab;
    private bool _hideEmptySlots;
    private IReadOnlyCollection<string> _selectedGroups = [];
    private HubConnection? _hub;
    private int? _subscribedSessionId;
    private bool _disposed;
    private bool _reloadScheduled;

    private List<(TimeSlotDto Slot, SlotBookingDto Booking)> AllBookings =>
        _session?.Slots.SelectMany(s => s.Bookings.Select(b => (s, b))).ToList() ?? [];

    private List<(TimeSlotDto Slot, SlotBookingDto Booking)> CheckingBookings =>
        AllBookings.Where(x => x.Booking.Status == SlotBookingStatus.Checking).ToList();

    private int WaitingCount => AllBookings.Count(x => x.Booking.Status == SlotBookingStatus.Booked);
    private int FinishedCount => AllBookings.Count(x => x.Booking.Status == SlotBookingStatus.Finished);
    private int SkippedCount => AllBookings.Count(x => x.Booking.Status == SlotBookingStatus.Skipped);

    private List<string> AllGroups => AllBookings
        .Select(x => x.Booking.GroupName)
        .Distinct(StringComparer.CurrentCultureIgnoreCase)
        .OrderBy(g => g, StringComparer.CurrentCultureIgnoreCase)
        .ToList();

    private List<TimeSlotDto> VisibleQueueSlots => _session?.Slots
        .Where(s => !_hideEmptySlots || FilteredBookings(s).Count > 0)
        .ToList() ?? [];

    private List<SlotBookingDto> FilteredBookings(TimeSlotDto slot)
    {
        var groups = _selectedGroups.ToHashSet(StringComparer.CurrentCultureIgnoreCase);
        return groups.Count == 0
            ? slot.Bookings
            : slot.Bookings.Where(b => groups.Contains(b.GroupName)).ToList();
    }

    private static bool IsCurrentSlot(TimeSlotDto slot)
    {
        var now = DateTime.UtcNow;
        return now >= slot.StartsAtUtc && now < slot.EndsAtUtc;
    }

    protected override async Task OnParametersSetAsync()
    {
        if (_subscribedSessionId is int prev && prev != SessionId)
            await StopHubAsync(prev);

        await LoadAsync();
        if (_session is not null && !_disposed && _subscribedSessionId != SessionId)
            await StartHubAsync();
    }

    private async Task LoadAsync()
    {
        if (_session is null) _loading = true;
        try { _session = await Slots.GetSessionAsync(SessionId); }
        catch (ApiException ex) { Snackbar.Add(SlotText.Error(ex), Severity.Error); }
        finally { _loading = false; }
    }

    private async Task StartHubAsync()
    {
        try
        {
            var hub = new HubConnectionBuilder()
                .WithUrl(Nav.ToAbsoluteUri("/apiHub/slotHub"), o => o.AccessTokenProvider = () => Auth.GetTokenAsync())
                .WithAutomaticReconnect()
                .Build();
            hub.On<int>("SessionChanged", _ => ScheduleReload());
            hub.Reconnected += async _ =>
            {
                try { await hub.InvokeAsync("SubscribeToSession", SessionId); }
                catch { }
                ScheduleReload();
            };
            await hub.StartAsync();
            await hub.InvokeAsync("SubscribeToSession", SessionId);
            _hub = hub;
            _subscribedSessionId = SessionId;
        }
        catch { /* Деградируем до ручного обновления, не роняем страницу. */ }
    }

    private void ScheduleReload()
    {
        if (_disposed || _reloadScheduled) return;
        _reloadScheduled = true;
        _ = InvokeAsync(async () =>
        {
            await Task.Delay(ReloadDelay);
            _reloadScheduled = false;
            if (_disposed) return;
            await LoadAsync();
            StateHasChanged();
        });
    }

    private async Task CallNextAsync()
    {
        _busy = true;
        try
        {
            var groups = _selectedGroups.ToList();
            var called = await Slots.CallNextAsync(SessionId, groups.Count > 0 ? groups : null);
            Snackbar.Add(SlotText.T($"Вызван: {called.LastName} {called.FirstName} (Push отправлен)", $"Called: {called.LastName} {called.FirstName} (Push sent)"), Severity.Info);
            await LoadAsync();
        }
        catch (ApiException ex) { Snackbar.Add(SlotText.Error(ex), Severity.Error); }
        finally { _busy = false; }
    }

    private async Task SetStatusAsync(SlotBookingDto booking, SlotBookingStatus status)
    {
        _busy = true;
        try
        {
            await Slots.UpdateBookingStatusAsync(SessionId, booking.Id, status);
            if (status == SlotBookingStatus.Checking)
                Snackbar.Add(SlotText.T($"Студент {booking.LastName} {booking.FirstName} вызван (Push отправлен)", $"Called {booking.LastName} {booking.FirstName} (Push sent)"), Severity.Info);
            await LoadAsync();
        }
        catch (ApiException ex) { Snackbar.Add(SlotText.Error(ex), Severity.Error); }
        finally { _busy = false; }
    }

    private async Task OpenStudentCardAsync(SlotBookingDto b)
    {
        if (_session is null) return;
        var parameters = new DialogParameters<StudentInteractionDialog>
        {
            { x => x.StudentId, b.StudentId },
            { x => x.StudentName, $"{b.LastName} {b.FirstName}" },
            { x => x.GroupName, b.GroupName },
            { x => x.EventId, null },
            { x => x.SubjectId, _session.SubjectId },
            { x => x.StudentColor, b.StudentColor },
            { x => x.ReadOnly, !b.CanManage || _session.IsEnded },
        };
        var options = new DialogOptions { MaxWidth = MaxWidth.Large, FullWidth = true, CloseOnEscapeKey = true };
        var dialog = await DialogService.ShowAsync<StudentInteractionDialog>("", parameters, options);
        await dialog.Result;
        await LoadAsync();
    }

    private async Task OpenManualBookAsync(TimeSlotDto slot)
    {
        if (_session is null) return;
        var parameters = new DialogParameters<ManualBookSlotDialog>
        {
            { x => x.PoolId, _session.SlotPoolId },
            { x => x.SessionId, SessionId },
            { x => x.TimeSlotId, slot.Id },
            { x => x.SlotLabel, SlotText.FormatSlotRange(slot.StartsAtUtc, slot.EndsAtUtc) },
        };
        var dialog = await DialogService.ShowAsync<ManualBookSlotDialog>("", parameters, new DialogOptions { MaxWidth = MaxWidth.Small, FullWidth = true });
        var result = await dialog.Result;
        if (result is { Canceled: false })
        {
            Snackbar.Add(SlotText.T("Студент записан в слот.", "Student booked into slot."), Severity.Success);
            await LoadAsync();
        }
    }

    private async Task ChangeCapacityAsync(TimeSlotDto slot, int delta)
    {
        var next = slot.Capacity + delta;
        if (next < 1 || next < slot.ActiveCount) return;
        _busy = true;
        try
        {
            await Slots.UpdateTimeSlotAsync(SessionId, slot.Id, new UpdateTimeSlotRequest(next, slot.IsBlocked, slot.Label));
            await LoadAsync();
        }
        catch (ApiException ex) { Snackbar.Add(SlotText.Error(ex), Severity.Error); }
        finally { _busy = false; }
    }

    private async Task ToggleBlockAsync(TimeSlotDto slot)
    {
        _busy = true;
        try
        {
            var nextBlocked = !slot.IsBlocked;
            var label = nextBlocked ? (slot.Label ?? SlotText.T("Перерыв", "Break")) : null;
            await Slots.UpdateTimeSlotAsync(SessionId, slot.Id, new UpdateTimeSlotRequest(slot.Capacity, nextBlocked, label));
            await LoadAsync();
        }
        catch (ApiException ex) { Snackbar.Add(SlotText.Error(ex), Severity.Error); }
        finally { _busy = false; }
    }

    private async Task ExtendOneSlotAsync()
    {
        _busy = true;
        try
        {
            _session = await Slots.ExtendSessionAsync(SessionId, new ExtendSlotSessionRequest(1));
            Snackbar.Add(SlotText.T("Добавлен ещё 1 слот в конец события.", "Added 1 slot at the end of the session."), Severity.Success);
        }
        catch (ApiException ex) { Snackbar.Add(SlotText.Error(ex), Severity.Error); }
        finally { _busy = false; }
    }

    private async Task ArchiveSessionAsync()
    {
        var ok = await Confirm.ConfirmAsync(
            SlotText.T("Завершить и архивировать событие?", "Finish and archive session?"),
            SlotText.T("После архивации запись и изменения в этом событии закроются.", "After archiving, bookings and changes will be disabled."));
        if (!ok) return;

        _busy = true;
        try
        {
            await Slots.ArchiveSessionAsync(SessionId);
            await LoadAsync();
        }
        catch (ApiException ex) { Snackbar.Add(SlotText.Error(ex), Severity.Error); }
        finally { _busy = false; }
    }

    private async Task StopHubAsync(int sessionId)
    {
        if (_hub is null) return;
        try { await _hub.InvokeAsync("UnsubscribeFromSession", sessionId); } catch { }
        try { await _hub.DisposeAsync(); } catch { }
        _hub = null;
        _subscribedSessionId = null;
    }

    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        if (_subscribedSessionId is int sid)
            await StopHubAsync(sid);
    }
}
