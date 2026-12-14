using System.Security.Claims;
using Frontend.Shared.Api;
using Frontend.Shared.Models;
using Frontend.Shared.Services;
using Frontend.Shared.UI;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.SignalR.Client;
using MudBlazor;

namespace Frontend.Student.Pages;

public partial class Slots : IAsyncDisposable
{
    private static readonly TimeSpan ReloadDelay = TimeSpan.FromMilliseconds(250);

    [Parameter] public int? SessionId { get; set; }

    [Inject] private SlotsApi SlotsApi { get; set; } = null!;
    [Inject] private AuthService Auth { get; set; } = null!;
    [Inject] private AuthenticationStateProvider Authentication { get; set; } = null!;
    [Inject] private NavigationManager Nav { get; set; } = null!;
    [Inject] private ConfirmService Confirm { get; set; } = null!;
    [Inject] private ISnackbar Snackbar { get; set; } = null!;

    private List<StudentSlotPoolDto> _pools = [];
    private int? _selectedPoolId;
    private int? _selectedSessionId;
    private SlotSessionDetailsDto? _sessionDetails;
    private Guid _myId;
    private bool _loading = true;
    private bool _loadingSession;
    private bool _busy;
    private HubConnection? _hub;
    private int? _subscribedSessionId;
    private bool _disposed;
    private bool _reloadScheduled;

    private StudentSlotPoolDto? SelectedPool => _pools.FirstOrDefault(p => p.Id == _selectedPoolId) ?? _pools.FirstOrDefault();

    private static List<SlotSessionSummaryDto> ActiveSessions(StudentSlotPoolDto pool) =>
        pool.Sessions.Where(s => !s.IsEnded).ToList();

    protected override async Task OnInitializedAsync()
    {
        var user = (await Authentication.GetAuthenticationStateAsync()).User;
        if (Guid.TryParse(user.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? user.FindFirst("sub")?.Value, out var id))
            _myId = id;
        await LoadAllAsync();
    }

    protected override async Task OnParametersSetAsync()
    {
        if (SessionId is int routeSid && routeSid != _selectedSessionId && !_loading)
        {
            var matchingPool = _pools.FirstOrDefault(p => p.Sessions.Any(s => s.Id == routeSid));
            if (matchingPool is not null)
            {
                _selectedPoolId = matchingPool.Id;
                await SelectSessionAsync(routeSid);
            }
        }
    }

    private async Task RefreshAsync() => await LoadAllAsync();

    private async Task LoadAllAsync()
    {
        if (_pools.Count == 0) _loading = true;
        try
        {
            _pools = await SlotsApi.GetMyPoolsAsync();

            if (_pools.Count == 0)
            {
                _selectedPoolId = null;
                _selectedSessionId = null;
                _sessionDetails = null;
                await StopHubAsync();
                return;
            }

            if (SessionId is int routeSid && _pools.FirstOrDefault(p => p.Sessions.Any(s => s.Id == routeSid)) is { } routePool)
            {
                _selectedPoolId = routePool.Id;
                _selectedSessionId = routeSid;
            }
            else if (_selectedPoolId is null || _pools.All(p => p.Id != _selectedPoolId))
            {
                _selectedPoolId = _pools[0].Id;
            }

            if (SelectedPool is { } pool)
            {
                var sessions = ActiveSessions(pool);
                if (_selectedSessionId is null || pool.Sessions.All(s => s.Id != _selectedSessionId))
                    _selectedSessionId = pool.ActiveBooking?.SessionId ?? sessions.FirstOrDefault()?.Id;

                if (_selectedSessionId is int sid)
                    await LoadSessionAsync(sid);
            }
        }
        catch (ApiException ex) { Snackbar.Add(SlotText.Error(ex), Severity.Error); }
        finally { _loading = false; }
    }

    private async Task SelectPoolAsync(int poolId)
    {
        if (_selectedPoolId == poolId) return;
        _selectedPoolId = poolId;
        var pool = SelectedPool;
        var nextSid = pool?.ActiveBooking?.SessionId ?? pool?.Sessions.FirstOrDefault(s => !s.IsEnded)?.Id;
        if (nextSid is int sid)
            await SelectSessionAsync(sid);
        else
            _sessionDetails = null;
    }

    private async Task SelectSessionAsync(int sessionId)
    {
        _selectedSessionId = sessionId;
        await LoadSessionAsync(sessionId);
    }

    private async Task LoadSessionAsync(int sessionId)
    {
        if (_sessionDetails?.Id != sessionId) _loadingSession = true;
        try
        {
            _sessionDetails = await SlotsApi.GetStudentSessionAsync(sessionId);
            if (!_disposed && _subscribedSessionId != sessionId)
                await SwitchHubSessionAsync(sessionId);
        }
        catch (ApiException ex) { Snackbar.Add(SlotText.Error(ex), Severity.Error); }
        finally { _loadingSession = false; }
    }

    private async Task BookSlotAsync(TimeSlotDto slot)
    {
        _busy = true;
        try
        {
            await SlotsApi.BookSlotAsync(slot.Id);
            Snackbar.Add(SlotText.T($"Вы записаны на {SlotText.FormatSlotRange(slot.StartsAtUtc, slot.EndsAtUtc)}!", $"Booked for {SlotText.FormatSlotRange(slot.StartsAtUtc, slot.EndsAtUtc)}!"), Severity.Success);
            await LoadAllAsync();
        }
        catch (ApiException ex) { Snackbar.Add(SlotText.Error(ex), Severity.Error); }
        finally { _busy = false; }
    }

    private async Task MoveBookingAsync(int bookingId, TimeSlotDto targetSlot)
    {
        _busy = true;
        try
        {
            await SlotsApi.MoveBookingAsync(bookingId, targetSlot.Id);
            Snackbar.Add(SlotText.T($"Запись перенесена на {SlotText.FormatSlotRange(targetSlot.StartsAtUtc, targetSlot.EndsAtUtc)}.", $"Moved to {SlotText.FormatSlotRange(targetSlot.StartsAtUtc, targetSlot.EndsAtUtc)}."), Severity.Success);
            await LoadAllAsync();
        }
        catch (ApiException ex) { Snackbar.Add(SlotText.Error(ex), Severity.Error); }
        finally { _busy = false; }
    }

    private async Task CancelBookingAsync(StudentActiveBookingSummaryDto booking)
    {
        var ok = await Confirm.ConfirmAsync(
            SlotText.T("Отменить запись?", "Cancel booking?"),
            SlotText.T($"Освободить слот {SlotText.FormatSlotRange(booking.StartsAtUtc, booking.EndsAtUtc)}?", $"Release slot {SlotText.FormatSlotRange(booking.StartsAtUtc, booking.EndsAtUtc)}?"));
        if (!ok) return;

        _busy = true;
        try
        {
            await SlotsApi.CancelBookingAsync(booking.BookingId);
            Snackbar.Add(SlotText.T("Запись отменена.", "Booking cancelled."), Severity.Info);
            await LoadAllAsync();
        }
        catch (ApiException ex) { Snackbar.Add(SlotText.Error(ex), Severity.Error); }
        finally { _busy = false; }
    }

    private async Task SwitchHubSessionAsync(int sessionId)
    {
        if (_hub is null)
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
                    if (_subscribedSessionId is int sid)
                    {
                        try { await hub.InvokeAsync("SubscribeToSession", sid); } catch { }
                    }
                    ScheduleReload();
                };
                await hub.StartAsync();
                _hub = hub;
            }
            catch { return; }
        }

        if (_subscribedSessionId is int prev && prev != sessionId)
        {
            try { await _hub.InvokeAsync("UnsubscribeFromSession", prev); } catch { }
        }

        try
        {
            await _hub.InvokeAsync("SubscribeToSession", sessionId);
            _subscribedSessionId = sessionId;
        }
        catch { }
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
            await LoadAllAsync();
            StateHasChanged();
        });
    }

    private static string EligibilityHeadline(StudentEligibilityDto e) => e.BlockingReasonCode switch
    {
        "slots.cooldown_active" when e.UnlockAtUtc is DateTime u =>
            SlotText.T($"Период охлаждения: запись откроется через {SlotText.FormatRemaining(u)}", $"Cooldown active: opens in {SlotText.FormatRemaining(u)}"),
        "slots.min_points_not_met" =>
            SlotText.T("Недостаточно баллов по предмету для записи", "Not enough points in this subject yet"),
        "slots.required_tasks_not_met" =>
            SlotText.T("Нужно сдать обязательные задачи по предмету", "Required subject tasks are not accepted yet"),
        "slots.repeat_not_allowed" or "slots.max_attempts_reached" =>
            SlotText.T("Лимит записей в этом пуле исчерпан", "No attempts left in this pool"),
        "slots.registration_not_started" when e.WindowOpensAtUtc is DateTime o =>
            SlotText.T($"Запись откроется {o.ToLocalTime():g}", $"Registration opens {o.ToLocalTime():g}"),
        _ => SlotText.T("Условия записи пока не выполнены", "Registration conditions are not met"),
    };

    private async Task StopHubAsync()
    {
        if (_hub is null) return;
        if (_subscribedSessionId is int sid)
        {
            try { await _hub.InvokeAsync("UnsubscribeFromSession", sid); } catch { }
        }
        try { await _hub.DisposeAsync(); } catch { }
        _hub = null;
        _subscribedSessionId = null;
    }

    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        await StopHubAsync();
    }
}
