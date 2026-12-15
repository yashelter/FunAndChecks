using System.Security.Claims;
using Frontend.Shared.Api;
using Frontend.Shared.Community;
using Frontend.Shared.Models;
using Frontend.Shared.Resources;
using Frontend.Shared.Seasons;
using Frontend.Shared.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Routing;
using Microsoft.Extensions.Localization;
using Microsoft.JSInterop;
using MudBlazor;

namespace Frontend.Admin.Mobile;

public partial class MobileAdminWorkspace : IAsyncDisposable
{
    [CascadingParameter] public MobileWorkspaceState State { get; set; } = default!;
    [Parameter] public RenderFragment? HubContent { get; set; }
    [Parameter] public EventCallback RequestNavDrawer { get; set; }
    [Parameter] public Func<bool>? TryCloseNavDrawer { get; set; }
    [Parameter] public Func<bool>? IsNavDrawerOpen { get; set; }

    [Inject] private NavigationManager Nav { get; set; } = default!;
    [Inject] private AuthenticationStateProvider AuthState { get; set; } = default!;
    [Inject] private QueuesApi Queues { get; set; } = default!;
    [Inject] private StudentsApi Students { get; set; } = default!;
    [Inject] private SubjectsApi Subjects { get; set; } = default!;
    [Inject] private SubmissionsApi Submissions { get; set; } = default!;
    [Inject] private GradesApi Grades { get; set; } = default!;
    [Inject] private ForumApi Forum { get; set; } = default!;
    [Inject] private UnsavedChangesTracker Dirty { get; set; } = default!;
    [Inject] private SeasonalThemes Seasons { get; set; } = default!;
    [Inject] private ISnackbar Snackbar { get; set; } = default!;
    [Inject] private IStringLocalizer<AppStrings> Loc { get; set; } = default!;
    [Inject] private IJSRuntime JS { get; set; } = default!;

    private ElementReference _rootRef;
    private ElementReference _viewportRef;
    private ElementReference _trackRef;
    private MobileQueuesPane? _queuesPane;
    private ChatsView? _chatsView;
    private IJSObjectReference? _jsModule;
    private DotNetObjectReference<MobileAdminWorkspace>? _dotNetRef;
    private Guid _currentAdminId;
    private bool _isInterceptedRoute;
    private bool _jsAttached;
    private string _lastLocation = "";

    private int TotalBackDepth => (IsNavDrawerOpen?.Invoke() == true ? 1 : 0) + State.BackDepth;

    protected override async Task OnInitializedAsync()
    {
        var auth = await AuthState.GetAuthenticationStateAsync();
        Guid.TryParse(auth.User.FindFirst(ClaimTypes.NameIdentifier)?.Value, out _currentAdminId);
        State.Changed += OnStateChanged;
        Nav.LocationChanged += OnLocationChanged;
        _lastLocation = StripFragment(Nav.Uri);
        _isInterceptedRoute = State.ApplyRoute(Nav.Uri, recordHistory: false);
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (!_jsAttached)
        {
            _jsAttached = true;
            try
            {
                _jsModule = await JS.InvokeAsync<IJSObjectReference>("import", "./_content/Frontend.Admin/mobile-workspace.js?v=3");
                _dotNetRef = DotNetObjectReference.Create(this);
                await _jsModule.InvokeVoidAsync("init", _rootRef, _viewportRef, _trackRef, _dotNetRef, State.GetActiveIndex(), State.GetOrderedPanes().Count, TotalBackDepth);
            }
            catch (JSException) { }
        }
        else if (_jsModule is not null)
        {
            try { await _jsModule.InvokeVoidAsync("sync", _viewportRef, _trackRef, State.GetActiveIndex(), State.GetOrderedPanes().Count, TotalBackDepth); }
            catch (JSException) { }
        }
    }

    private void OnStateChanged() => InvokeAsync(StateHasChanged);

    private void OnLocationChanged(object? sender, LocationChangedEventArgs args)
    {
        // Смена только #fc-m-* хэша при перехвате кнопки «Назад» не должна сбрасывать активную вкладку.
        var clean = StripFragment(args.Location);
        if (string.Equals(clean, _lastLocation, StringComparison.Ordinal)) return;
        _lastLocation = clean;
        _isInterceptedRoute = State.ApplyRoute(args.Location, recordHistory: true);
        InvokeAsync(StateHasChanged);
    }

    private static string StripFragment(string uri)
    {
        var idx = uri.IndexOf('#');
        return idx >= 0 ? uri[..idx] : uri;
    }

    [JSInvokable]
    public void OnHardwareBack()
    {
        if (TryCloseNavDrawer?.Invoke() == true)
        {
            InvokeAsync(StateHasChanged);
            return;
        }
        if (State.TryGoBack())
        {
            EnsureHubRouteIfNeeded();
            InvokeAsync(StateHasChanged);
        }
    }

    [JSInvokable]
    public void OnHardwareBackExitHint()
    {
        Snackbar.Add(CommunityText.T("Нажмите «Назад» ещё раз, чтобы свернуть приложение", "Press Back again to exit"), Severity.Info, cfg =>
        {
            cfg.VisibleStateDuration = 2000;
        });
    }

    [JSInvokable]
    public void OnSwipeToIndex(int nextIndex)
    {
        State.SelectIndex(nextIndex);
        EnsureHubRouteIfNeeded();
    }

    [JSInvokable]
    public async Task OnBrushStrokeCompleted(string studentIdHex, string mode, int[] taskIds)
    {
        if (!Guid.TryParse(studentIdHex, out var sid) || taskIds is null || taskIds.Length == 0) return;
        var session = State.FindSession(sid);
        if (session is null || session.ReadOnly) return;

        var status = string.Equals(mode, "rework", StringComparison.OrdinalIgnoreCase)
            ? SubmissionStatus.Rejected
            : SubmissionStatus.Accepted;
        await HandleTasksMarkedAsync((session, status, taskIds, null));
    }

    private async Task OpenParticipantAsync(QueueParticipantDto participant, QueueDetailsDto details, bool readOnly)
    {
        if (!participant.CanManage && !readOnly) return;

        string? checkingWarning = null;
        if (!readOnly && participant.Status == QueueEntryStatus.Waiting)
        {
            try
            {
                await Queues.UpdateStatusAsync(details.EventId, participant.StudentId, new UpdateQueueStatusRequest(QueueEntryStatus.Checking));
            }
            catch (ApiException ex)
            {
                Snackbar.Add(ex.Message, Severity.Error);
                return;
            }
        }
        else if (participant.Status == QueueEntryStatus.Checking && participant.CheckingByAdminId is Guid other && other != _currentAdminId)
        {
            checkingWarning = participant.CheckingByAdminName;
        }

        var session = State.OpenOrFocusStudent(
            participant, details.EventId, details.SubjectId, readOnly, checkingWarning,
            Students, Subjects, Submissions, Grades, Dirty);
        if (session is not null)
        {
            await session.EnsureLoadedAsync();
            if (_queuesPane is not null) _ = _queuesPane.RefreshDetailsAsync();
        }
    }

    private async Task HandleTasksMarkedAsync((StudentGradingSession Session, SubmissionStatus Status, int[] TaskIds, string? Comment) args)
    {
        var (session, status, taskIds, comment) = args;
        var outcome = await session.ApplyBrushBatchAsync(status, taskIds, comment);
        if (!outcome.Success)
        {
            if (!string.IsNullOrWhiteSpace(outcome.ErrorMessage))
                Snackbar.Add(outcome.ErrorMessage, Severity.Error);
            return;
        }

        if (outcome.Result is null || outcome.Result.AppliedCount == 0) return;

        if (status == SubmissionStatus.Accepted) Seasons.Celebrate();

        var count = outcome.Result.AppliedCount;
        var msg = status == SubmissionStatus.Accepted
            ? (count == 1
                ? CommunityText.T("Задача зачтена", "Task accepted")
                : CommunityText.T($"Зачтено задач: {count}", $"Accepted tasks: {count}"))
            : (count == 1
                ? CommunityText.T("Отправлено на доработку", "Marked for rework")
                : CommunityText.T($"Не сдано задач: {count}", $"Rework tasks: {count}"));

        var applied = outcome.Result;
        var version = outcome.CapturedVersion;
        Snackbar.Add(msg, Severity.Success, cfg =>
        {
            cfg.Action = Loc["Dialog_Undo"];
            cfg.ActionColor = Color.Primary;
            cfg.OnClick = async _ =>
            {
                var (ok, err) = await session.UndoBatchAsync(applied, version);
                if (ok) Snackbar.Add(Loc["Dialog_MarkUndone"], Severity.Info);
                else if (!string.IsNullOrWhiteSpace(err)) Snackbar.Add(err, Severity.Error);
            };
        });
    }

    private async Task HandleCompleteStudentAsync((StudentGradingSession Session, QueueEntryStatus Status, bool OpenNext) args)
    {
        var (session, status, openNext) = args;
        if (session.EventId is not int eventId)
        {
            State.RemoveStudent(session.StudentId);
            return;
        }

        var (ok, err) = await session.PrepareCloseAsync();
        if (!ok)
        {
            Snackbar.Add(err ?? CommunityText.T("Не удалось сохранить изменения перед закрытием.", "Could not save changes before closing."), Severity.Error);
            return;
        }

        try
        {
            await Queues.UpdateStatusAsync(eventId, session.StudentId, new UpdateQueueStatusRequest(status));
            if (status == QueueEntryStatus.Finished) Seasons.Celebrate(SeasonalCelebration.Milestone);
            Snackbar.Add(Loc["Dialog_StatusUpdated"], Severity.Success);
            State.RemoveStudent(session.StudentId);
            if (_queuesPane is not null)
            {
                await _queuesPane.RefreshDetailsAsync();
                if (openNext) await _queuesPane.TakeNextAsync();
            }
        }
        catch (ApiException ex)
        {
            Snackbar.Add(ex.Message, Severity.Error);
        }
    }

    private async Task HandleJumpToChatAsync(Guid studentId)
    {
        try
        {
            await State.JumpToStudentChatAsync(studentId, Forum);
        }
        catch (ApiException ex)
        {
            Snackbar.Add(CommunityText.Error(ex), Severity.Error);
        }
    }

    private void OpenPdfFromChat(AttachmentDto file)
    {
        var ownerId = State.OpenPdfStudentId;
        if (ownerId is null && State.OpenStudents.Count == 1)
            ownerId = State.OpenStudents[0].StudentId;
        State.OpenPdf(file, ownerId);
    }

    private Task<string?> RefreshPdfUrlAsync(Guid attachmentId) =>
        _chatsView?.RefreshAttachmentUrlAsync(attachmentId) ?? Task.FromResult<string?>(null);

    private void OnDockStudentClick(Guid studentId)
    {
        if (State.ActivePane.Kind == MobilePaneKind.Chats) State.TogglePeek(studentId);
        else State.SelectPane(MobilePaneKey.ForStudent(studentId));
    }

    private async Task TakeNextFromDockAsync()
    {
        if (_queuesPane is null || !await _queuesPane.TakeNextAsync())
            Snackbar.Add(CommunityText.T("В очереди больше нет ожидающих.", "No waiting students left in the queue."), Severity.Info);
    }

    private void OnBottomHubClick()
    {
        if (State.ActivePane.Kind == MobilePaneKind.Hub)
        {
            _ = RequestNavDrawer.InvokeAsync();
            return;
        }
        State.SelectPane(MobilePaneKey.Hub);
        EnsureHubRouteIfNeeded();
    }

    private void OnBottomQueuesClick()
    {
        if (State.ActivePane.Kind == MobilePaneKind.Student)
            State.SelectPane(MobilePaneKey.Queue);
        else if (State.ActivePane.Kind == MobilePaneKind.Queue && State.OpenStudents.Count > 0)
            State.SelectPane(MobilePaneKey.ForStudent(State.OpenStudents[0].StudentId));
        else
            State.SelectPane(State.LastQueueAreaPane);
    }

    private void EnsureHubRouteIfNeeded()
    {
        if (State.ActivePane.Kind == MobilePaneKind.Hub && _isInterceptedRoute)
            Nav.NavigateTo(State.LastHubUrl ?? "/admin", replace: true);
    }

    private static string ShortLastName(string shortName)
    {
        var idx = shortName.IndexOf(' ');
        return idx > 0 ? shortName[..idx] : shortName;
    }

    public async ValueTask DisposeAsync()
    {
        State.Changed -= OnStateChanged;
        Nav.LocationChanged -= OnLocationChanged;
        if (_jsModule is not null)
        {
            try { await _jsModule.InvokeVoidAsync("dispose", _rootRef, _viewportRef); } catch (JSException) { }
            try { await _jsModule.DisposeAsync(); } catch (JSException) { }
        }
        _dotNetRef?.Dispose();
    }
}
