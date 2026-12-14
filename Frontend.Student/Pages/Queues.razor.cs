using Frontend.Shared.UI;
using Frontend.Shared.Api;
using Frontend.Shared.Models;
using Frontend.Shared.Resources;
using Frontend.Shared.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.Localization;
using Microsoft.JSInterop;
using MudBlazor;
using System.Net;

namespace Frontend.Student.Pages;

public partial class Queues : IAsyncDisposable
{
    [Inject] private MeApi Me { get; set; } = null!;
    [Inject] private QueuesApi QueuesApi { get; set; } = null!;
    [Inject] private AuthService Auth { get; set; } = null!;
    [Inject] private NavigationManager Nav { get; set; } = null!;
    [Inject] private ISnackbar Snackbar { get; set; } = null!;
    [Inject] private ConfirmService Confirm { get; set; } = null!;
    [Inject] private IStringLocalizer<AppStrings> Loc { get; set; } = null!;
    [Inject] private Microsoft.AspNetCore.Components.Authorization.AuthenticationStateProvider Authentication { get; set; } = null!;
    [Inject] private Frontend.Shared.Seasons.SeasonalThemes Seasons { get; set; } = null!;
    [Inject] private DashboardAppearanceService Appearance { get; set; } = null!;
    [Inject] private IJSRuntime JS { get; set; } = null!;

    /// <summary>Открытая очередь — в адресе: «назад» в браузере и обновление страницы её не теряют.</summary>
    [Parameter] public int? EventId { get; set; }
    /// <summary>Вкладка списка: archive — «Архив», иначе «Текущие». Сохраняется и в адресе открытой очереди.</summary>
    [SupplyParameterFromQuery(Name = "view")] public string? View { get; set; }
    private bool Archive => string.Equals(View, "archive", StringComparison.OrdinalIgnoreCase);
    private string ViewQuery => Archive ? "?view=archive" : "";
    private Guid? _myId;

    /// <summary>Своя запись — последний круг; прошлые круги остаются в списке историей.</summary>
    private QueueParticipantDto? MyEntry => _participants.Where(p => p.StudentId == _myId).MaxBy(p => p.Round);

    /// <summary>
    /// Ожидающие в порядке вызова: первый круг — больше баллов раньше, при равенстве — кто раньше записался;
    /// повторно вставшие — после всех, по времени повторного вступления.
    /// </summary>
    private List<QueueParticipantDto> Waiting => QueueStyles.ByStatusThenRejoin(_participants.Where(p => p.Status == QueueEntryStatus.Waiting))
        .ThenByDescending(p => p.TotalPoints).ThenBy(p => p.JoinedAt).ToList();

    private int? MyPosition => Waiting.FindIndex(p => p.StudentId == _myId) is var index and >= 0 ? index + 1 : null;

    private IEnumerable<QueueParticipantDto> Ordered => QueueStyles.ByStatusThenRejoin(_participants)
        .ThenByDescending(x => x.TotalPoints).ThenBy(x => x.JoinedAt).ThenBy(x => x.Round);

    private List<QueueEventDto> _myEvents = [];
    private List<QueueEventDto> _availableEvents = [];
    private List<QueueEventDto> _archiveEvents = [];
    private QueueDetailsDto? _details;
    private List<QueueParticipantDto> _participants = [];
    private bool _loading = true;
    private bool _loadFailed;

    private HubConnection? _listHub;
    private readonly List<IDisposable> _listHubHandlers = [];
    // Обработчики открытой очереди: снимаются при уходе к списку или в другую очередь.
    private readonly List<IDisposable> _detailHandlers = [];
    private readonly SemaphoreSlim _listHubLock = new(1, 1);
    private readonly QueueStyles.RoundIndex _rounds = new();
    private int? _viewedEventId;
    private (int EntryId, QueueEntryStatus Status)? _observedMyEntry;
    private bool _disposed;
    private long _colorRevision;
    private readonly Dictionary<Guid, (long Revision, string? Color)> _latestColorChanges = [];
    private DotNetObjectReference<Queues>? _resumeRef;
    private int _resumeWatcherId;

    protected override async Task OnInitializedAsync()
    {
        Appearance.Changed += OnAppearanceChanged;
        var user = (await Authentication.GetAuthenticationStateAsync()).User;
        if (Guid.TryParse(user.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value, out var id)) _myId = id;
        await LoadAllAsync();
        // Список уже загружен: первый OnParametersSetAsync без открытой очереди не должен читать его второй раз.
        if (EventId is null) (_shownEvent, _shownArchive) = (null, Archive);
        await InitializeListHubAsync();
    }

    private int? _shownEvent = -1;
    private bool? _shownArchive;

    protected override async Task OnParametersSetAsync()
    {
        // Вкладка важна только для списка: у открытой очереди она лишь запоминает, куда вернуться.
        if (_shownEvent == EventId && (EventId is not null || _shownArchive == Archive)) return;
        _shownEvent = EventId;
        _shownArchive = Archive;
        if (EventId is int eventId)
        {
            _loading = true;
            await ViewQueueAsync(eventId);
            // Очередь по ссылке не открылась (удалена, нет доступа) — показываем список, а не пустую страницу.
            if (_details is null) await LoadAllAsync();
            _loading = false;
        }
        else
        {
            CloseDetails();
            await LoadAllAsync();
            await SubscribeToAllQueueGroupsAsync();
        }
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (!firstRender || _disposed) return;
        try
        {
            _resumeRef = DotNetObjectReference.Create(this);
            _resumeWatcherId = await JS.InvokeAsync<int>("fcPwa.watchResume", _resumeRef);
        }
        catch (JSException) { }
    }

    /// <summary>Возврат в PWA/вкладку после сна телефона или восстановление сети: тихо обновляем очереди.</summary>
    [JSInvokable]
    public async Task OnAppResumedAsync()
    {
        if (_disposed) return;
        if (_viewedEventId is int eventId)
            await LoadDetailsAsync(eventId);
        else
        {
            await LoadAllAsync(quiet: true);
            await SubscribeToAllQueueGroupsAsync();
            StateHasChanged();
        }
        if (_listHub is null || _listHub.State == HubConnectionState.Disconnected)
            await InitializeListHubAsync();
    }

    private void OnTabChanged(int index) => Nav.NavigateTo(index == 1 ? "/student/queues?view=archive" : "/student/queues");

    private async Task LoadAllAsync(bool quiet = false)
    {
        if (!quiet) _loading = true;
        var maxAttempts = quiet ? 1 : 2;
        try
        {
            for (var attempt = 1; attempt <= maxAttempts; attempt++)
            {
                try
                {
                    if (Archive)
                    {
                        _archiveEvents = await Me.GetMyArchivedQueueEventsAsync();
                        _loadFailed = false;
                        return;
                    }
                    // Текущие: сервер уже убрал из них вручную архивированные и прошедшие.
                    var mineTask = Me.GetMyQueueEventsAsync();
                    var availableTask = Me.GetAvailableQueueEventsAsync();
                    await Task.WhenAll(mineTask, availableTask);
                    var mine = await mineTask;
                    var available = await availableTask;

                    _myEvents = mine;
                    var joinedIds = mine.Select(e => e.Id).ToHashSet();
                    _availableEvents = available.Where(e => !joinedIds.Contains(e.Id)).ToList();
                    _loadFailed = false;
                    return;
                }
                catch (ApiException ex) when (attempt < maxAttempts && ex.StatusCode == HttpStatusCode.ServiceUnavailable)
                {
                    // Мобильный радиомодуль или пробуждение PWA часто роняют первый запрос: повторяем один раз тихо.
                    await Task.Delay(700);
                    if (_disposed) return;
                }
                catch (ApiException ex)
                {
                    _loadFailed = true;
                    Snackbar.Add(string.Format(Loc["StudentQueues_LoadError"], ex.Message), Severity.Error);
                    return;
                }
            }
        }
        finally
        {
            _loading = false;
        }
    }

    private async Task RefreshAsync()
    {
        if (_viewedEventId is int eventId)
        {
            _loading = true;
            try { await LoadDetailsAsync(eventId); }
            finally { _loading = false; }
        }
        else
        {
            await LoadAllAsync(quiet: false);
            await SubscribeToAllQueueGroupsAsync();
        }
        if (_listHub is null || _listHub.State == HubConnectionState.Disconnected)
            await InitializeListHubAsync();
    }

    private async Task JoinAsync(int eventId)
    {
        try
        {
            await QueuesApi.JoinAsync(eventId);
            Seasons.Celebrate();
            Snackbar.Add(Loc["StudentQueues_Joined"], Severity.Success);
            // Сразу в очередь: студенту важно видеть своё место, а не список событий.
            Nav.NavigateTo($"/student/queues/{eventId}");
        }
        catch (ApiException ex)
        {
            Snackbar.Add(ex.Message, Severity.Error);
        }
    }

    /// <summary>Сдавший или пропущенный встаёт снова — новым кругом в конец ожидающих.</summary>
    private async Task RejoinAsync()
    {
        if (_viewedEventId is not int eventId) return;
        if (!await Confirm.ConfirmAsync(Loc["StudentQueues_RejoinTitle"], Loc["StudentQueues_RejoinText"], Loc["StudentQueues_Rejoin"])) return;
        try
        {
            await QueuesApi.JoinAsync(eventId);
            Seasons.Celebrate();
            Snackbar.Add(Loc["StudentQueues_Joined"], Severity.Success);
            await LoadDetailsAsync(eventId);
        }
        catch (ApiException ex)
        {
            Snackbar.Add(ex.Message, Severity.Error);
            await LoadDetailsAsync(eventId);
        }
    }

    private async Task ViewQueueAsync(int eventId)
    {
        if (_disposed)
            return;
        if (_viewedEventId != eventId)
        {
            _latestColorChanges.Clear();
            _observedMyEntry = null;
        }
        _viewedEventId = eventId;
        await AttachDetailsAsync(eventId);

        try
        {
            await LoadDetailsAsync(eventId);
        }
        catch (ApiException ex)
        {
            Snackbar.Add(ex.Message, Severity.Error);
        }
    }

    // Вызывается в том числе из SignalR-колбэков — любые сбои гасим здесь,
    // иначе необработанное исключение уронит весь компонент.
    private async Task LoadDetailsAsync(int eventId)
    {
        try
        {
            if (_disposed || _viewedEventId != eventId)
                return;
            var colorRevision = _colorRevision;
            var details = await QueuesApi.GetDetailsAsync(eventId);
            if (_disposed || _viewedEventId != eventId)
                return;
            _participants = details.Participants
                .Select(participant => _latestColorChanges.TryGetValue(participant.StudentId, out var change) && change.Revision > colorRevision
                    ? participant with { StudentColor = change.Color }
                    : participant)
                .ToList();
            _details = details with { Participants = _participants };
            var mine = MyEntry;
            if (mine is not null)
            {
                if (_observedMyEntry is { } prev && prev.EntryId == mine.EntryId &&
                    prev.Status != QueueEntryStatus.Finished && mine.Status == QueueEntryStatus.Finished)
                {
                    Seasons.Celebrate(Frontend.Shared.Seasons.SeasonalCelebration.Milestone);
                }
                _observedMyEntry = (mine.EntryId, mine.Status);
            }
            else
            {
                _observedMyEntry = null;
            }
            StateHasChanged();
        }
        catch (ApiException ex)
        {
            Snackbar.Add(ex.Message, Severity.Error);
        }
    }


    /// <summary>
    /// Живые обновления открытой очереди. Обработчики прошлой открытой очереди снимаются, а события других очередей
    /// пропускаются: страница подписана на все очереди списка. Обработчики можно навесить и до подключения —
    /// подписку на группу тогда сделает переподключение.
    /// </summary>
    private async Task AttachDetailsAsync(int eventId)
    {
        DetachDetails();
        if (_listHub is not { } hub)
            return;
        // Обработчики не ждут загрузку (клиент SignalR вызывает их по одному), а пачку событий склеивает
        // ScheduleDetailsReload — одно перечитывание вместо очереди полных загрузок.
        _detailHandlers.Add(hub.On<QueueEntryUpdateDto>("QueueEntryUpdated", update =>
        {
            if (update.EventId == eventId) _ = InvokeAsync(() => ScheduleDetailsReloadAsync(eventId));
            return Task.CompletedTask;
        }));
        // Изменилось само событие (название, время, порог опоздания) — порядок мог поменяться.
        _detailHandlers.Add(hub.On<int>("QueueChanged", changed =>
        {
            if (changed == eventId) _ = InvokeAsync(() => ScheduleDetailsReloadAsync(eventId));
            return Task.CompletedTask;
        }));
        _detailHandlers.Add(hub.On<StudentColorUpdateDto>("StudentColorUpdated", update =>
            InvokeAsync(() => UpdateStudentColor(eventId, update))));
        await SubscribeAsync(eventId);
    }

    private bool _listReloadScheduled, _listReloadPending;

    /// <summary>Пачка событий — одно тихое перечитывание списка.</summary>
    private async Task ScheduleListReloadAsync()
    {
        if (_disposed) return;
        if (_listReloadScheduled) { _listReloadPending = true; return; }
        _listReloadScheduled = true;
        try
        {
            do
            {
                _listReloadPending = false;
                // Небольшой разброс (200–650 мс), чтобы при создании очереди 50+ студентов не ударили в API одновременно.
                await Task.Delay(Random.Shared.Next(200, 650));
                if (_disposed || _viewedEventId is not null) return;
                await LoadAllAsync(quiet: true);
                await SubscribeToAllQueueGroupsAsync();
                StateHasChanged();
            }
            while (_listReloadPending && !_disposed);
        }
        finally { _listReloadScheduled = false; }
    }

    private bool _detailsReloadScheduled, _detailsReloadPending;

    private async Task ScheduleDetailsReloadAsync(int eventId)
    {
        if (_disposed) return;
        if (_detailsReloadScheduled) { _detailsReloadPending = true; return; }
        _detailsReloadScheduled = true;
        try
        {
            do
            {
                _detailsReloadPending = false;
                await Task.Delay(Random.Shared.Next(200, 650));
                await LoadDetailsAsync(eventId);
            }
            while (_detailsReloadPending && !_disposed && _viewedEventId == eventId);
        }
        finally { _detailsReloadScheduled = false; }
    }

    private void DetachDetails()
    {
        foreach (var handler in _detailHandlers)
            handler.Dispose();
        _detailHandlers.Clear();
    }

    /// <summary>Подписка на группу очереди; сбой не страшен — переподключение подпишет заново.</summary>
    private async Task SubscribeAsync(int eventId)
    {
        if (_listHub?.State != HubConnectionState.Connected)
            return;
        try
        {
            await _listHub.InvokeAsync("SubscribeToQueue", eventId);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Failed to subscribe to queue {eventId}: {ex.Message}");
        }
    }

    private async Task InitializeListHubAsync()
    {
        if (_disposed)
            return;
        await _listHubLock.WaitAsync();
        try
        {
            // Страницу закрыли, пока грузился список: соединение уже не нужно.
            if (_disposed)
                return;
            await DisposeListHubAsync();

            _listHub = new HubConnectionBuilder()
                .WithUrl(Nav.ToAbsoluteUri("/apiHub/queueHub"), options =>
                    options.AccessTokenProvider = async () => await Auth.GetTokenAsync())
                .WithAutomaticReconnect()
                .Build();

            _listHubHandlers.Add(_listHub.On<QueueSettingsUpdateDto>("QueueSettingsChanged", dto =>
                InvokeAsync(() => OnQueueSettingsChanged(dto))));
            // Очередь изменили или архивировали: перечитать список (открытую очередь перечитывает свой обработчик).
            _listHubHandlers.Add(_listHub.On<int>("QueueChanged", changed =>
            {
                if (_viewedEventId is null) _ = InvokeAsync(ScheduleListReloadAsync);
                return Task.CompletedTask;
            }));
            // Создана новая очередь, удалена или архивирована — перечитываем список даже если раньше он был пустым.
            _listHubHandlers.Add(_listHub.On("QueueListChanged", () =>
            {
                if (_viewedEventId is null) _ = InvokeAsync(ScheduleListReloadAsync);
                return Task.CompletedTask;
            }));

            // После переподключения подписки на группы теряются: подписываемся заново (и на открытую очередь,
            // даже если её нет в списке) и перечитываем то, что на экране, иначе очередь «зависает».
            _listHub.Reconnected += async _ =>
            {
                try
                {
                    if (_disposed)
                        return;
                    await SubscribeToAllQueueGroupsAsync();
                    if (_viewedEventId is int viewed)
                        await SubscribeAsync(viewed);
                    // Разброс, чтобы после сбоя сети все студенты не перечитывали очередь одновременно.
                    await Task.Delay(Random.Shared.Next(500, 3000));
                    if (_disposed)
                        return;
                    await InvokeAsync(() => _viewedEventId is int id ? LoadDetailsAsync(id) : LoadAllAsync());
                }
                catch (Exception ex)
                {
                    if (!_disposed)
                        Snackbar.Add(string.Format(Loc["Common_SignalRReconnectError"], ex.Message), Severity.Error);
                }
            };

            await _listHub.StartAsync();
            if (_loadFailed && _viewedEventId is null)
            {
                await LoadAllAsync(quiet: true);
                StateHasChanged();
            }
            await SubscribeToAllQueueGroupsAsync();
        }
        catch (Exception ex)
        {
            Snackbar.Add(string.Format(Loc["Common_SignalRConnectError"], ex.Message), Severity.Warning);
        }
        finally
        {
            _listHubLock.Release();
        }
    }

    private async Task SubscribeToAllQueueGroupsAsync()
    {
        if (_listHub?.State != HubConnectionState.Connected) return;

        var allQueueIds = _myEvents.Select(e => e.Id)
            .Concat(_availableEvents.Select(e => e.Id))
            .Distinct()
            .ToList();

        foreach (var eventId in allQueueIds)
            await SubscribeAsync(eventId);
    }

    /// <summary>Запись в очередь открыли или закрыли: обновляем кнопки и сообщаем, только если флаг правда сменился.</summary>
    private void OnQueueSettingsChanged(QueueSettingsUpdateDto dto)
    {
        if (_disposed)
            return;
        var known = _myEvents.Concat(_availableEvents).FirstOrDefault(q => q.Id == dto.EventId);
        var listChanged = known is not null && known.AllowSelfJoin != dto.AllowSelfJoin;
        var detailsChanged = _details is { } shown && shown.EventId == dto.EventId && shown.AllowSelfJoin != dto.AllowSelfJoin;
        if (!listChanged && !detailsChanged)
            return;

        _myEvents = _myEvents.Select(q => q.Id == dto.EventId ? q with { AllowSelfJoin = dto.AllowSelfJoin } : q).ToList();
        _availableEvents = _availableEvents.Select(q => q.Id == dto.EventId ? q with { AllowSelfJoin = dto.AllowSelfJoin } : q).ToList();
        if (detailsChanged)
            _details = _details! with { AllowSelfJoin = dto.AllowSelfJoin };
        StateHasChanged();

        // Открытая очередь перечитывается при переименовании, а список — нет: её название свежее.
        var queueName = _details?.EventId == dto.EventId ? _details.EventName : known?.Name;
        Snackbar.Add(string.Format(Loc[dto.AllowSelfJoin ? "StudentQueues_RegistrationNowOpen" : "StudentQueues_RegistrationNowClosed"], queueName),
            Severity.Warning, config =>
            {
                config.ShowCloseIcon = true;
                config.VisibleStateDuration = 10000;
                config.SnackbarVariant = Variant.Filled;
            });
    }

    private async Task DisposeListHubAsync()
    {
        if (_listHub is not null)
        {
            foreach (var handler in _listHubHandlers)
                handler.Dispose();
            _listHubHandlers.Clear();

            await _listHub.DisposeAsync();
            _listHub = null;
        }
    }

    private void BackToList() => Nav.NavigateTo($"/student/queues{ViewQuery}");

    private void Open(int eventId) => Nav.NavigateTo($"/student/queues/{eventId}{ViewQuery}");

    /// <summary>Табло: «Вы следующий», «Перед вами N человек» или текущий статус (на проверке, сдал, пропущен).</summary>
    private string BoardHeadline(QueueParticipantDto mine)
    {
        if (mine.Status != QueueEntryStatus.Waiting || MyPosition is not int place)
            return QueueStyles.StatusText(mine.Status, mine.CheckingByAdminName, Loc);
        var ahead = place - 1;
        return ahead == 0
            ? Loc["StudentQueues_YouAreNext"]
            : Loc[Frontend.Shared.Community.CommunityText.PluralKey("StudentQueues_Ahead", ahead), ahead];
    }

    private async Task LeaveAsync()
    {
        if (_viewedEventId is not int eventId) return;
        // Место в очереди при повторной записи не возвращается — уточняем, чтобы случайный клик его не стоил.
        if (!await Confirm.ConfirmAsync(Loc["StudentQueues_LeaveTitle"], Loc["StudentQueues_LeaveText"], Loc["StudentQueues_Leave"])) return;
        try
        {
            await QueuesApi.LeaveAsync(eventId);
            Snackbar.Add(Loc["StudentQueues_Left"], Severity.Success);
            BackToList();
        }
        catch (ApiException ex)
        {
            Snackbar.Add(ex.Message, Severity.Error);
        }
    }

    /// <summary>
    /// Назад к списку. От группы очереди не отписываемся: список подписан на все свои очереди и ждёт от неё
    /// уведомлений о записи. Снимаются только обработчики открытой очереди.
    /// </summary>
    private void CloseDetails()
    {
        DetachDetails();
        _viewedEventId = null;
        _observedMyEntry = null;
        _details = null;
        _latestColorChanges.Clear();
    }

    private void UpdateStudentColor(int eventId, StudentColorUpdateDto update)
    {
        if (_disposed || _viewedEventId != eventId)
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

    private static Color StatusColor(QueueEntryStatus status) => status switch
    {
        QueueEntryStatus.Checking => Color.Info,
        QueueEntryStatus.Skipped => Color.Error,
        QueueEntryStatus.Waiting => Color.Warning,
        QueueEntryStatus.Finished => Color.Success,
        _ => Color.Error,
    };

    /// <summary>Сезонное оформление кнопки записи — задаёт активная тема (например, тыква или подарок/снежинка).</summary>
    private Frontend.Shared.Seasons.SeasonalButtonStyle? SignUpButton => Seasons.PrimaryButton;

    private string? SignUpButtonClass => SignUpButton?.CssClass;

    private string? SignUpButtonIcon => SignUpButton?.Icon is null ? Icons.Material.Filled.Add : null;

    private void OnAppearanceChanged() => InvokeAsync(StateHasChanged);

    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        Appearance.Changed -= OnAppearanceChanged;
        _viewedEventId = null;
        DetachDetails();
        if (_resumeWatcherId > 0)
        {
            try { await JS.InvokeVoidAsync("fcPwa.unwatchResume", _resumeWatcherId); }
            catch (JSException) { }
            catch (JSDisconnectedException) { }
            _resumeWatcherId = 0;
        }
        _resumeRef?.Dispose();

        // Семафор не уничтожаем: InitializeListHubAsync может ещё ждать его и сам выйдет по _disposed.
        // SemaphoreSlim без AvailableWaitHandle неуправляемых ресурсов не держит.
        await _listHubLock.WaitAsync();
        try { await DisposeListHubAsync(); }
        finally { _listHubLock.Release(); }
    }
}
