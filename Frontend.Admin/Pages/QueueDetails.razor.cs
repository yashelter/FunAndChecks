using System.Text.Json;
using Frontend.Admin.Dialogs;
using Frontend.Shared.Api;
using Frontend.Shared.Community;
using Frontend.Shared.Models;
using Frontend.Shared.Resources;
using Frontend.Shared.Services;
using Frontend.Shared.UI;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.Localization;
using Microsoft.JSInterop;
using MudBlazor;
using System.Security.Claims;

namespace Frontend.Admin.Pages;

public partial class QueueDetails : IAsyncDisposable
{
    /// <summary>Пачка событий очереди склеивается в одно перечитывание.</summary>
    private static readonly TimeSpan ReloadDelay = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(5);

    [Parameter] public int EventId { get; set; }

    [Inject] private QueuesApi Queues { get; set; } = null!;
    [Inject] private AuthService Auth { get; set; } = null!;
    [Inject] private AuthenticationStateProvider Authentication { get; set; } = null!;
    [Inject] private NavigationManager Nav { get; set; } = null!;
    [Inject] private IDialogService DialogService { get; set; } = null!;
    [Inject] private ISnackbar Snackbar { get; set; } = null!;
    [Inject] private IStringLocalizer<AppStrings> Loc { get; set; } = null!;
    [Inject] private IJSRuntime JS { get; set; } = null!;
    [Inject] private ConfirmService Confirm { get; set; } = null!;

    private QueueDetailsDto? _details;
    private List<QueueParticipantDto> _participants = [];
    private bool _loading = true;
    private HubConnection? _hub;
    private Guid? _currentAdminId;
    private bool _disposed;
    private long _colorRevision;
    private readonly Dictionary<Guid, (long Revision, string? Color)> _latestColorChanges = [];
    private IDisposable? _settingsChangedHandler;

    private ParticipantSort _sort = ParticipantSort.Points;
    // Группы, которые этот преподаватель смотрит в этой очереди; пусто — все. Хранится в браузере.
    private HashSet<string> _groups = new(StringComparer.Ordinal);
    private bool _dialogOpen, _reloadScheduled, _reloadPending;
    // Очередь, которую показывает страница: маршрут /admin/queues/{id} переиспользует компонент при переходе A -> B.
    private int? _shownEvent;
    private string? _loadError;
    private DotNetObjectReference<QueueDetails>? _resumeRef;
    private int _resumeWatcherId;

    public enum ParticipantSort { Group, Points, JoinedAt }

    private string GroupsKey => $"fc-queue-groups-{EventId}";
    // Прежняя настройка «скрытые группы» — удаляем, чтобы не копилась.
    private string LegacyHiddenGroupsKey => $"fc-queue-hidden-groups-{EventId}";

    protected override async Task OnInitializedAsync()
    {
        var user = (await Authentication.GetAuthenticationStateAsync()).User;
        if (Guid.TryParse(user.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? user.FindFirst("sub")?.Value ?? user.FindFirst("nameid")?.Value, out var adminId))
            _currentAdminId = adminId;
        await LoadAsync();
        await RestoreGroupsAsync();
        if (_details is not null && !_disposed)
            await InitializeSignalRAsync();
    }

    [JSInvokable]
    public async Task OnAppResumedAsync()
    {
        if (_disposed || _dialogOpen) return;
        await LoadAsync();
        if (_hub is null || _hub.State == HubConnectionState.Disconnected)
            await InitializeSignalRAsync();
    }

    private async Task RefreshAsync()
    {
        await LoadAsync();
        if (_hub is null || _hub.State == HubConnectionState.Disconnected)
            await InitializeSignalRAsync();
    }

    protected override async Task OnParametersSetAsync()
    {
        if (_shownEvent is null) { _shownEvent = EventId; return; }
        if (_shownEvent == EventId || _disposed) return;
        // Другая очередь в том же экземпляре: отписываемся от прежней и загружаем новую с нуля,
        // иначе действия ушли бы с новым EventId к участникам прежней очереди.
        var previous = _shownEvent.Value;
        _shownEvent = EventId;
        await StopHubAsync(previous);
        _details = null;
        _participants = [];
        _latestColorChanges.Clear();
        _loadError = null;
        _loading = true;
        await LoadAsync();
        await RestoreGroupsAsync();
        if (_details is not null && !_disposed)
            await InitializeSignalRAsync();
    }

    private List<QueueParticipantDto> Visible => VisibleParticipants();

    /// <summary>Группы, которые есть в этой очереди, с числом участников — варианты фильтра.</summary>
    private List<(string Group, int Count)> Groups => _participants.GroupBy(p => p.GroupName)
        .OrderBy(g => g.Key, StringComparer.CurrentCultureIgnoreCase).Select(g => (g.Key, g.Count())).ToList();

    private IEnumerable<QueueParticipantDto> InVisibleGroups => _groups.Count == 0
        ? _participants
        : _participants.Where(p => _groups.Contains(p.GroupName));

    private List<QueueParticipantDto> VisibleParticipants()
    {
        var items = InVisibleGroups;

        // Статус — всегда первичный ключ (сдают → в очереди → пропущенные → завершившие); повторно вставшие
        // ждут после всех первых кругов при любой сортировке. Выбранное поле — дальше, время записи — при равенстве.
        var ordered = QueueStyles.ByStatusThenRejoin(items);
        ordered = _sort switch
        {
            ParticipantSort.Group => ordered.ThenBy(p => p.GroupName).ThenBy(p => p.LastName),
            ParticipantSort.JoinedAt => ordered.ThenBy(p => p.JoinedAt),
            _ => ordered.ThenByDescending(p => p.TotalPoints).ThenBy(p => p.JoinedAt),
        };

        return ordered.ThenBy(p => p.Round).ToList();
    }

    /// <summary>
    /// Следующий ожидающий в видимых группах: первый круг — больше баллов раньше, при равенстве — кто раньше записался;
    /// повторно вставшие — только после всех первых кругов.
    /// </summary>
    private QueueParticipantDto? NextWaiting() => QueueStyles.ByStatusThenRejoin(InVisibleGroups
            .Where(p => p.Status == QueueEntryStatus.Waiting && p.CanManage))
        .ThenByDescending(p => p.TotalPoints).ThenBy(p => p.JoinedAt)
        .FirstOrDefault();

    // Проверяется для каждой строки по нескольку раз за рендер: поиск по всему списку давал O(N²).
    private readonly QueueStyles.RoundIndex _rounds = new();
    private bool IsPastRound(QueueParticipantDto participant) => _rounds.IsPastRound(participant, _participants);

    /// <summary>
    /// Самозапись меняется прямо из очереди: студенты сразу видят или теряют кнопку «Встать».
    /// </summary>
    private async Task SetSelfJoinAsync(bool allow)
    {
        if (_details is null) return;
        try
        {
            await Queues.UpdateAsync(EventId, new UpdateQueueEventRequest(_details.EventName, _details.EventDateTime, allow));
            _details = _details with { AllowSelfJoin = allow };
        }
        catch (ApiException ex) { Snackbar.Add(ex.Message, Severity.Error); }
    }

    private bool _archiving;

    /// <summary>
    /// «Завершить и архивировать»: очередь уходит из текущих списков, записи остаются в истории.
    /// Если кто-то ждёт — подтверждение называет их число. Начатую проверку сервер не даст оборвать.
    /// </summary>
    private async Task ArchiveAsync()
    {
        if (_details is null || _details.IsArchived || _archiving) return;
        var waiting = Count(QueueEntryStatus.Waiting);
        var text = waiting > 0 ? Loc["QueueArchive_ConfirmWaiting", waiting] : Loc["QueueArchive_ConfirmText"];
        if (!await Confirm.ConfirmAsync(Loc["QueueArchive_ConfirmTitle"], text, Loc["QueueArchive_Action"])) return;
        _archiving = true;
        try
        {
            await Queues.ArchiveAsync(EventId);
            Snackbar.Add(Loc["QueueArchive_Done"], Severity.Success);
        }
        catch (ApiException ex) { Snackbar.Add(ex.Message, Severity.Error); }
        finally
        {
            _archiving = false;
            // И при успехе, и при отказе (кто-то успел начать проверку) — показать актуальное состояние.
            await LoadAsync();
        }
    }

    private async Task UnarchiveAsync()
    {
        if (_details is null || !_details.IsArchived || _archiving) return;
        _archiving = true;
        try
        {
            await Queues.UnarchiveAsync(EventId);
            Snackbar.Add(CommunityText.T("Очередь восстановлена на 24 часа.", "Queue restored for 24 hours."), Severity.Success);
        }
        catch (ApiException ex) { Snackbar.Add(ex.Message, Severity.Error); }
        finally
        {
            _archiving = false;
            await LoadAsync();
        }
    }

    private const int QueueLateMax = 240;

    /// <summary>Порог опоздания: записавшиеся позже ждут после пришедших вовремя. Пусто — не отмечать.</summary>
    private async Task SetLateRuleAsync(int? minutes)
    {
        if (_details is null || minutes == _details.LateAfterMinutes) return;
        try
        {
            await Queues.SetLateRuleAsync(EventId, minutes);
            Snackbar.Add(Loc[minutes is null ? "QueueDetails_LateRuleOff" : "QueueDetails_LateRuleSaved"], Severity.Success);
            // Опоздания считает сервер: порядок мог измениться.
            await LoadAsync();
        }
        catch (ApiException ex) { Snackbar.Add(ex.Message, Severity.Error); }
    }

    /// <summary>Уважительная причина: опоздание снимается, студент возвращается на обычное место. Можно вернуть.</summary>
    private async Task SetLateExcusedAsync(QueueParticipantDto participant, bool excused)
    {
        try
        {
            await Queues.SetLateExcusedAsync(EventId, participant.EntryId, excused);
            await LoadAsync();
        }
        catch (ApiException ex) { Snackbar.Add(ex.Message, Severity.Error); }
    }

    private async Task LoadAsync()
    {
        if (_disposed)
            return;
        try
        {
            var eventId = EventId;
            var colorRevision = _colorRevision;
            var details = await Queues.GetDetailsAsync(eventId);
            if (_disposed || EventId != eventId)
                return;
            _participants = details.Participants.Select(participant =>
                _latestColorChanges.TryGetValue(participant.StudentId, out var change) && change.Revision > colorRevision
                    ? participant with { StudentColor = change.Color }
                    : participant).ToList();
            _details = details with { Participants = _participants };
            _loadError = null;
        }
        catch (ApiException ex)
        {
            if (_details is null)
            {
                _participants = [];
                Snackbar.Add(string.Format(Loc["QueueDetails_LoadErrorPrefix"], ex.Message), Severity.Error);
            }
            else
            {
                // Не стираем очередь из-за одной ошибки: показываем последний список и пробуем снова.
                _loadError = ex.Message;
                _ = RetryLaterAsync();
            }
        }
        finally
        {
            if (!_disposed)
            {
                _loading = false;
                StateHasChanged();
            }
        }
    }

    // Одна цепочка повторов на страницу: ошибки от событий и от самих повторов её не множат.
    private bool _retryScheduled;

    private async Task RetryLaterAsync()
    {
        if (_retryScheduled) return;
        _retryScheduled = true;
        try { await Task.Delay(RetryDelay); }
        finally { _retryScheduled = false; }
        if (!_disposed && _loadError is not null && !_dialogOpen)
            await InvokeAsync(LoadAsync);
    }

    /// <summary>
    /// Реакция на событие очереди. Пока открыт диалог студента, список под ним не трогаем —
    /// он перечитается целиком при возврате; иначе склеиваем пачку событий в одно перечитывание.
    /// </summary>
    private async Task OnQueueChangedAsync()
    {
        if (_disposed || _dialogOpen) return;
        // Событие во время уже запланированного перечитывания не теряется: после него будет ещё одно.
        if (_reloadScheduled) { _reloadPending = true; return; }
        _reloadScheduled = true;
        try
        {
            do
            {
                _reloadPending = false;
                await Task.Delay(ReloadDelay);
                if (!_dialogOpen) await LoadAsync();
            }
            while (_reloadPending && !_disposed && !_dialogOpen);
        }
        finally { _reloadScheduled = false; }
    }

    private async Task InitializeSignalRAsync()
    {
        if (_disposed)
            return;
        _hub = new HubConnectionBuilder()
            .WithUrl(Nav.ToAbsoluteUri("/apiHub/queueHub"), options =>
                options.AccessTokenProvider = async () => await Auth.GetTokenAsync())
            .WithAutomaticReconnect()
            .Build();

        var hub = _hub;
        var eventId = EventId;

        // Обработчик не ждёт перечитывания: клиент SignalR вызывает обработчики по одному и ждёт их Task,
        // и пачка событий иначе выстроилась бы в очередь полных загрузок вместо одной склеенной.
        _hub.On<QueueEntryUpdateDto>("QueueEntryUpdated", _update => { _ = InvokeAsync(OnQueueChangedAsync); return Task.CompletedTask; });
        _hub.On<int>("QueueChanged", _eventId => { _ = InvokeAsync(OnQueueChangedAsync); return Task.CompletedTask; });
        _hub.On<StudentColorUpdateDto>("StudentColorUpdated", update => InvokeAsync(() => UpdateStudentColor(update)));

        // Handler for queue settings changes (AllowSelfJoin toggle)
        _settingsChangedHandler = _hub.On<QueueSettingsUpdateDto>("QueueSettingsChanged", dto =>
            InvokeAsync(() => OnQueueSettingsChangedAsync(dto)));

        _hub.Reconnecting += _ => InvokeAsync(() => { if (!_disposed) StateHasChanged(); });
        _hub.Closed += _ => InvokeAsync(() => { if (!_disposed) StateHasChanged(); });

        // После переподключения переподписываемся, иначе обновления перестают приходить.
        _hub.Reconnected += async _ =>
        {
            try
            {
                if (_disposed || !ReferenceEquals(_hub, hub) || EventId != eventId)
                    return;
                await hub.InvokeAsync("SubscribeToQueue", eventId);
                await InvokeAsync(OnQueueChangedAsync);
            }
            catch (Exception ex)
            {
                if (!_disposed)
                    Snackbar.Add(string.Format(Loc["Common_SignalRReconnectError"], ex.Message), Severity.Error);
            }
        };

        try
        {
            await hub.StartAsync();
            if (_disposed)
                return;
            await hub.InvokeAsync("SubscribeToQueue", eventId);
            // Изменения между первой загрузкой и подпиской не должны потеряться.
            await LoadAsync();
        }
        catch (Exception ex)
        {
            if (!_disposed)
                Snackbar.Add(string.Format(Loc["Common_SignalRConnectError"], ex.Message), Severity.Warning);
        }
    }

    private async Task OnQueueSettingsChangedAsync(QueueSettingsUpdateDto dto)
    {
        if (_details is not null && dto.EventId == EventId)
        {
            var oldValue = _details.AllowSelfJoin;
            _details = _details with { AllowSelfJoin = dto.AllowSelfJoin };
            StateHasChanged();

            // Сообщаем только о чужом переключении: своё преподаватель видит по переключателю,
            // а событие может прийти раньше ответа на его же запрос.
            if (oldValue != dto.AllowSelfJoin && dto.AdminId != _currentAdminId && !string.IsNullOrEmpty(dto.AdminName))
            {
                var message = string.Format(Loc["QueueDetails_SettingsChangedBy"], dto.AdminName) + " — " +
                    (dto.AllowSelfJoin ? Loc["QueueDetails_RegistrationNowOpen"] : Loc["QueueDetails_RegistrationNowClosed"]);

                Snackbar.Add(message, Severity.Info, config =>
                {
                    config.ShowCloseIcon = true;
                    config.VisibleStateDuration = 8000;
                    config.SnackbarVariant = Variant.Filled;
                });
            }
        }
    }

    private async Task TakeNextAsync()
    {
        // Перед выбором — свежий список: «следующий» должен быть актуальным, а не из устаревшей картинки.
        await LoadAsync();
        var next = NextWaiting();
        if (next is null)
        {
            Snackbar.Add(Loc["QueueDetails_NoNext"], Severity.Info);
            return;
        }
        await OpenStudentAsync(next);
    }

    /// <summary>
    /// Открывает студента и сразу берёт его на проверку — в любом статусе, одним действием.
    /// Один преподаватель может проверять нескольких студентов одновременно.
    /// </summary>
    private async Task OpenStudentAsync(QueueParticipantDto participant)
    {
        if (_details is null || !participant.CanManage)
            return;

        var checkingWarning = IsOtherTeacherChecking(participant) ? participant.CheckingByAdminName : null;
        // Другой преподаватель — предупреждение, а не запрет на приём.
        if (!IsReadOnly(participant) &&
            (participant.Status != QueueEntryStatus.Checking || participant.CheckingByAdminId != _currentAdminId))
        {
            try
            {
                await Queues.UpdateStatusAsync(EventId, participant.StudentId, new UpdateQueueStatusRequest(QueueEntryStatus.Checking));
                participant = participant with { Status = QueueEntryStatus.Checking, CheckingByAdminId = _currentAdminId };
            }
            catch (ApiException ex)
            {
                Snackbar.Add(ex.Message, Severity.Error);
                await LoadAsync();
                return;
            }
        }

        var parameters = new DialogParameters<StudentInteractionDialog>
        {
            { x => x.StudentId, participant.StudentId },
            { x => x.StudentName, $"{participant.LastName} {participant.FirstName}" },
            { x => x.GroupName, participant.GroupName },
            { x => x.EventId, EventId },
            { x => x.SubjectId, _details.SubjectId },
            { x => x.ReadOnly, IsReadOnly(participant) },
            { x => x.StudentColor, participant.StudentColor },
            { x => x.CheckingWarningName, checkingWarning },
            { x => x.OnColorApplied, EventCallback.Factory.Create<StudentColorUpdateDto>(this, UpdateStudentColor) },
        };

        // Позицию запоминаем до диалога: после завершения строка студента уезжает вниз к завершённым, а фокус
        // возвращается на её кнопку — без этого страница прокручивалась к концу очереди, а нужно её начало.
        var scrollY = await PageScrollAsync();
        _dialogOpen = true;
        DialogResult? result;
        try
        {
            var dialog = await DialogService.ShowAsync<StudentInteractionDialog>(
                Loc["QueueDetails_WorkTitle"],
                parameters,
                new DialogOptions { MaxWidth = MaxWidth.Medium, FullWidth = true });
            result = await dialog.Result;
        }
        finally
        {
            _dialogOpen = false;
        }

        // Возврат к списку — всегда полное перечитывание: так надёжнее, чем собирать картину из событий.
        await LoadAsync();
        // Прокрутку возвращаем после рендера уже нового порядка строк (OnAfterRenderAsync).
        _scrollToRestore = scrollY;
        StateHasChanged();
        if (result is { Canceled: false, Data: StudentDialogResults.Next } && !_disposed)
        {
            var next = NextWaiting();
            if (next is null) Snackbar.Add(Loc["QueueDetails_NoNext"], Severity.Info);
            else await OpenStudentAsync(next);
        }
    }

    private double? _scrollToRestore;

    private async Task<double?> PageScrollAsync()
    {
        try { return await JS.InvokeAsync<double>("pageScroll.get"); }
        catch (JSException) { return null; }
    }

    /// <summary>После перечитывания списка (уже в новом порядке) возвращаем прокрутку, бывшую до диалога.</summary>
    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (firstRender && !_disposed)
        {
            try
            {
                _resumeRef = DotNetObjectReference.Create(this);
                _resumeWatcherId = await JS.InvokeAsync<int>("fcPwa.watchResume", _resumeRef);
            }
            catch (JSException) { }
        }
        if (_dialogOpen || _scrollToRestore is not double y)
            return;
        _scrollToRestore = null;
        try { await JS.InvokeVoidAsync("pageScroll.restore", y); }
        catch (JSException) { }
    }

    /// <summary>Сколько записей в статусе во всей очереди (без учёта фильтра групп).</summary>
    private int Count(QueueEntryStatus status) => _participants.Count(p => p.Status == status);

    /// <summary>Счётчик статуса: при выбранных группах — «в выбранных / всего».</summary>
    private string StatCount(QueueEntryStatus status)
    {
        var total = _participants.Count(p => p.Status == status);
        var visible = InVisibleGroups.Count(p => p.Status == status);
        return visible == total ? total.ToString() : $"{visible} / {total}";
    }

    private string GroupsText(IReadOnlyList<string> _) =>
        _groups.Count == 0 ? Loc["AttendanceJournal_AllGroups"] : string.Join(", ", _groups.Order());

    private async Task OnGroupsChangedAsync(IEnumerable<string>? groups)
    {
        _groups = new HashSet<string>(groups ?? [], StringComparer.Ordinal);
        try
        {
            if (_groups.Count == 0) await JS.InvokeVoidAsync("localStorage.removeItem", GroupsKey);
            else await JS.InvokeVoidAsync("localStorage.setItem", GroupsKey, JsonSerializer.Serialize(_groups));
        }
        catch (JSException) { /* Выбор останется до перезагрузки страницы. */ }
    }

    /// <summary>Восстанавливает выбор групп после первой загрузки — только из групп, что есть в очереди.</summary>
    private async Task RestoreGroupsAsync()
    {
        try
        {
            await JS.InvokeVoidAsync("localStorage.removeItem", LegacyHiddenGroupsKey);
            var json = await JS.InvokeAsync<string?>("localStorage.getItem", GroupsKey);
            if (!string.IsNullOrEmpty(json) && JsonSerializer.Deserialize<string[]>(json) is { } saved)
            {
                var existing = Groups.Select(g => g.Group).ToHashSet(StringComparer.Ordinal);
                _groups = new HashSet<string>(saved.Where(existing.Contains), StringComparer.Ordinal);
            }
        }
        catch (Exception ex) when (ex is JSException or JsonException) { _groups = new(StringComparer.Ordinal); }
    }

    private void UpdateStudentColor(StudentColorUpdateDto update)
    {
        if (_disposed)
            return;
        _latestColorChanges[update.StudentId] = (++_colorRevision, update.Color);
        if (!_participants.Any(participant => participant.StudentId == update.StudentId && participant.StudentColor != update.Color))
            return;

        _participants = _participants.Select(participant => participant.StudentId == update.StudentId
            ? participant with { StudentColor = update.Color }
            : participant).ToList();
        if (_details is not null)
            _details = _details with { Participants = _participants };
        StateHasChanged();
    }

    // Прошлый круг — история: открыть можно, но без взятия на проверку и смены статуса.
    // Архивная очередь — тоже только просмотр.
    private bool IsReadOnly(QueueParticipantDto participant) =>
        _currentAdminId is null || IsPastRound(participant) || _details?.IsArchived == true;

    private bool IsOtherTeacherChecking(QueueParticipantDto participant) =>
        participant.Status == QueueEntryStatus.Checking &&
        participant.CheckingByAdminId is not null && participant.CheckingByAdminId != _currentAdminId;

    private static string QueueClass(QueueEntryStatus status) => status switch
    {
        QueueEntryStatus.Checking => "fc-queue-checking",
        QueueEntryStatus.Skipped => "fc-queue-skipped",
        QueueEntryStatus.Finished => "fc-queue-finished",
        _ => "fc-queue-waiting",
    };

    private static Color StatusColor(QueueEntryStatus status) => status switch
    {
        QueueEntryStatus.Checking => Color.Info,
        QueueEntryStatus.Skipped => Color.Error,
        QueueEntryStatus.Waiting => Color.Warning,
        QueueEntryStatus.Finished => Color.Success,
        _ => Color.Default,
    };

    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        if (_resumeWatcherId > 0)
        {
            try { await JS.InvokeVoidAsync("fcPwa.unwatchResume", _resumeWatcherId); }
            catch (JSException) { }
            catch (JSDisconnectedException) { }
            _resumeWatcherId = 0;
        }
        _resumeRef?.Dispose();
        await StopHubAsync(_shownEvent ?? EventId);
    }

    private async Task StopHubAsync(int eventId)
    {
        _settingsChangedHandler?.Dispose();
        _settingsChangedHandler = null;
        var hub = _hub;
        _hub = null;
        if (hub is null) return;
        try
        {
            if (hub.State == HubConnectionState.Connected)
                await hub.InvokeAsync("UnsubscribeFromQueue", eventId);
        }
        catch
        {
            // соединение могло уже закрыться
        }

        await hub.DisposeAsync();
    }
}
