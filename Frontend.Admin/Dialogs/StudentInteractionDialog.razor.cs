using System.Globalization;
using System.Net;
using Frontend.Shared.Api;
using Frontend.Shared.Models;
using Frontend.Shared.Resources;
using Frontend.Shared.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.Localization;
using Microsoft.JSInterop;
using MudBlazor;

namespace Frontend.Admin.Dialogs;

/// <summary>Что попросили сделать при закрытии диалога из очереди.</summary>
public static class StudentDialogResults
{
    /// <summary>Завершить и сразу открыть следующего ожидающего.</summary>
    public const string Next = "next";
}

public partial class StudentInteractionDialog : IAsyncDisposable
{
    private const string GreenColor = "#43A047";
    private const string BrownColor = "#8D6E63";

    [CascadingParameter] private IMudDialogInstance MudDialog { get; set; } = null!;

    [Parameter] public Guid StudentId { get; set; }
    [Parameter] public string StudentName { get; set; } = "";
    [Parameter] public string? GroupName { get; set; }
    /// <summary>Id события очереди; null — оценивание вне очереди (без статус-кнопок).</summary>
    [Parameter] public int? EventId { get; set; }
    [Parameter] public int SubjectId { get; set; }
    [Parameter] public bool ReadOnly { get; set; }
    /// <summary>Задача, по ячейке которой открыли диалог, — подсвечивается и прокручивается в видимую область.</summary>
    [Parameter] public int? FocusTaskId { get; set; }
    [Parameter] public string? StudentColor { get; set; }
    [Parameter] public string? CheckingWarningName { get; set; }
    [Parameter] public EventCallback<StudentColorUpdateDto> OnColorApplied { get; set; }

    [Inject] private StudentsApi Students { get; set; } = null!;
    [Inject] private SubjectsApi Subjects { get; set; } = null!;
    [Inject] private SubmissionsApi Submissions { get; set; } = null!;
    [Inject] private GradesApi Grades { get; set; } = null!;
    [Inject] private QueuesApi Queues { get; set; } = null!;
    [Inject] private IDialogService DialogService { get; set; } = null!;
    [Inject] private ISnackbar Snackbar { get; set; } = null!;
    [Inject] private IStringLocalizer<AppStrings> Loc { get; set; } = null!;
    [Inject] private UnsavedChangesTracker Dirty { get; set; } = null!;
    [Inject] private IJSRuntime JS { get; set; } = null!;
    [Inject] private Frontend.Shared.Seasons.SeasonalThemes Seasons { get; set; } = null!;

    private readonly record struct GradeEntry(int Points, bool IsAbsent);

    private List<TaskWithStatusDto> _tasks = [];
    private List<GradeComponentDto> _components = [];
    // null — оценка не выставлена: поле пустое, а не показывает минимум как будто это оценка.
    private readonly Dictionary<int, GradeEntry?> _gradeInputs = [];
    private readonly Dictionary<int, GradeEntry> _currentGrades = [];
    private readonly HashSet<int> _savingGrades = [];
    private readonly HashSet<int> _flashedGrades = [];
    private readonly HashSet<int> _openHistory = [];
    private readonly HashSet<int> _openGroups = [];
    private readonly Dictionary<int, List<SubmissionLogDto>> _history = [];
    private readonly HashSet<int> _historyErrors = [];
    private readonly HashSet<int> _savingTasks = [];

    private bool _loadingTasks = true;
    private bool _busy;
    private bool _hasChanges;
    private bool _disposed;
    private bool _focusPending;
    private int _activePanelIndex;
    private string? _pickerColor;
    private MudBlazor.Utilities.MudColor? _pickerMudColor;
    // Выбран ли цвет (включая сброс в null) — до выбора «Применить» неактивна.
    private bool _pickerTouched;
    private UnsavedChangesTracker.Registration _edits = null!;

    private ElementReference _tabsBar;
    private ElementReference _swipeViewport;
    private ElementReference _swipeTrack;
    private IJSObjectReference? _swipeModule;
    private DotNetObjectReference<StudentInteractionDialog>? _swipeSelf;

    private int GradesTabIndex => 1;
    private int ColorTabIndex => ReadOnly ? -1 : 2;
    private int AchievementsTabIndex => ReadOnly ? 2 : 3;
    private int VariantsTabIndex => ReadOnly ? 3 : 4;
    private int TabCount => ReadOnly ? 4 : 5;
    private int DirtyGradesCount => _components.Count(c => IsGradeDirty(c.Id));

    private void SetPickerColor(string? hex)
    {
        _pickerColor = hex;
        _pickerMudColor = hex is null ? null : new MudBlazor.Utilities.MudColor(hex);
        _pickerTouched = true;
    }

    private void OnColorPickerChanged(MudBlazor.Utilities.MudColor? color)
    {
        _pickerMudColor = color;
        _pickerColor = color?.ToString(MudBlazor.Utilities.MudColorOutputFormats.Hex);
        _pickerTouched = true;
    }

    protected override async Task OnInitializedAsync()
    {
        _edits = Dirty.Register();
        _pickerColor = StudentColor;
        _pickerMudColor = StudentColor is null ? null : new MudBlazor.Utilities.MudColor(StudentColor);
        // Задачи и оценки независимы — грузим параллельно, а не цепочкой.
        await Task.WhenAll(LoadTasksAsync(), LoadGradesAsync());

        // Группы задач свёрнуты; раскрываем только группу задачи, к которой нужно прокрутить.
        if (FocusTaskId is int focusTask && _tasks.FirstOrDefault(t => t.Id == focusTask)?.TaskGroupId is int focusGroup)
            _openGroups.Add(focusGroup);

        // Видимые несданные и задачи на доработке раскрыты сразу: история нужна преподавателю перед приёмом.
        var open = _tasks.Where(t => IsTaskVisible(t) && t.Status != SubmissionStatus.Accepted).Select(t => t.Id).ToList();
        if (FocusTaskId is int focus && !open.Contains(focus)) open.Add(focus);
        foreach (var id in open) _openHistory.Add(id);
        _focusPending = FocusTaskId is not null;
        await LoadHistoriesAsync(open);
    }

    private bool IsTaskVisible(TaskWithStatusDto task) => task.TaskGroupId is not int group || _openGroups.Contains(group);

    private async Task ToggleGroupAsync(int groupId)
    {
        if (!_openGroups.Add(groupId))
        {
            _openGroups.Remove(groupId);
            return;
        }

        // Как при открытии окна: у несданных задач раскрытой группы сразу видна история.
        var load = new List<int>();
        foreach (var task in _tasks.Where(t => t.TaskGroupId == groupId && t.Status != SubmissionStatus.Accepted))
        {
            if (_openHistory.Add(task.Id)) load.Add(task.Id);
        }
        await LoadHistoriesAsync(load);
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (firstRender && !_disposed)
        {
            try
            {
                _swipeModule = await JS.InvokeAsync<IJSObjectReference>("import", "./_content/Frontend.Admin/dialog-swipe.js?v=1");
                if (_disposed)
                {
                    await _swipeModule.DisposeAsync();
                    _swipeModule = null;
                    return;
                }
                _swipeSelf = DotNetObjectReference.Create(this);
                await _swipeModule.InvokeVoidAsync("attach", _swipeViewport, _swipeTrack, _tabsBar, _swipeSelf, TabCount, _activePanelIndex);
            }
            catch (JSException) { /* Жесты — удобство, не ошибка. */ }
        }

        if (!_focusPending || _loadingTasks || FocusTaskId is not int focus) return;
        _focusPending = false;
        try
        {
            await using var module = await JS.InvokeAsync<IJSObjectReference>("import", "./_content/Frontend.Shared/community.js");
            await module.InvokeAsync<bool>("scrollToElement", $"task-{focus}");
        }
        catch (JSException) { /* Прокрутка — удобство, не ошибка. */ }
    }

    private async Task SelectTabAsync(int index)
    {
        index = Math.Clamp(index, 0, TabCount - 1);
        _activePanelIndex = index;
        if (_swipeModule is not null)
        {
            try { await _swipeModule.InvokeVoidAsync("setIndex", _swipeViewport, index, true); }
            catch (JSException) { }
        }
    }

    [JSInvokable]
    public Task OnSwipeTabChangedAsync(int index)
    {
        if (_disposed) return Task.CompletedTask;
        var next = Math.Clamp(index, 0, TabCount - 1);
        if (next == _activePanelIndex) return Task.CompletedTask;
        _activePanelIndex = next;
        StateHasChanged();
        return Task.CompletedTask;
    }

    private async Task ToggleHistoryAsync(int taskId)
    {
        if (!_openHistory.Add(taskId))
        {
            _openHistory.Remove(taskId);
            return;
        }

        await LoadHistoryAsync(taskId);
    }

    /// <summary>
    /// История нескольких задач — одним запросом по предмету, а не запросом на каждую задачу
    /// (у студента может быть сотня несданных задач).
    /// </summary>
    private async Task LoadHistoriesAsync(IReadOnlyCollection<int> taskIds)
    {
        if (taskIds.Count == 0) return;
        if (taskIds.Count == 1) { await LoadHistoryAsync(taskIds.First()); return; }
        foreach (var id in taskIds) _historyErrors.Remove(id);
        try
        {
            var logs = await Submissions.GetSubjectLogsAsync(StudentId, SubjectId);
            // Задачи без попыток в ответе нет — это пустая история, а не ошибка.
            foreach (var id in taskIds) _history[id] = logs.GetValueOrDefault(id) ?? [];
        }
        catch (ApiException)
        {
            foreach (var id in taskIds)
            {
                _history.Remove(id);
                _historyErrors.Add(id);
            }
        }
    }

    private async Task LoadHistoryAsync(int taskId)
    {
        _historyErrors.Remove(taskId);
        try
        {
            _history[taskId] = await Submissions.GetLogAsync(StudentId, taskId);
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            // Сервер отвечает 404, когда попыток ещё не было, — это пустая история, а не ошибка.
            _history[taskId] = [];
        }
        catch (ApiException)
        {
            _history.Remove(taskId);
            _historyErrors.Add(taskId);
        }
    }

    private async Task LoadTasksAsync()
    {
        _loadingTasks = true;
        try
        {
            _tasks = await Students.GetTasksWithStatusAsync(StudentId, SubjectId);
        }
        catch (ApiException ex)
        {
            Snackbar.Add(string.Format(Loc["Dialog_LoadTasksError"], ex.Message), Severity.Error);
        }
        finally
        {
            _loadingTasks = false;
        }
    }

    private async Task LoadGradesAsync()
    {
        try
        {
            var componentsTask = Subjects.GetGradeComponentsAsync(SubjectId);
            var gradesTask = Students.GetGradesAsync(StudentId, SubjectId);
            _components = await componentsTask;
            var grades = await gradesTask;
            _gradeInputs.Clear();
            _currentGrades.Clear();
            foreach (var c in _components)
            {
                var existing = grades.FirstOrDefault(g => g.ComponentId == c.Id);
                var entry = existing is null ? (GradeEntry?)null : new GradeEntry(existing.IsAbsent ? 0 : existing.Points, existing.IsAbsent);
                _gradeInputs[c.Id] = entry;
                if (entry is { } saved)
                    _currentGrades[c.Id] = saved;
            }
        }
        catch (ApiException ex)
        {
            Snackbar.Add(string.Format(Loc["Dialog_LoadGradesError"], ex.Message), Severity.Error);
        }
    }

    private async Task ChangeStatusAsync(QueueEntryStatus status, string? next = null)
    {
        if (ReadOnly || _busy || EventId is null) return;
        if (!await EnsureNoDirtyGradesAsync()) return;
        _busy = true;
        try
        {
            await Queues.UpdateStatusAsync(EventId!.Value, StudentId, new UpdateQueueStatusRequest(status));
            if (status == QueueEntryStatus.Finished)
                Seasons.Celebrate(Frontend.Shared.Seasons.SeasonalCelebration.Milestone);
            Snackbar.Add(Loc["Dialog_StatusUpdated"], Severity.Success);
            _edits.MarkClean();
            MudDialog.Close(DialogResult.Ok<object>(next ?? (object)true));
        }
        catch (ApiException ex)
        {
            Snackbar.Add(ex.Message, Severity.Error);
        }
        finally { _busy = false; }
    }

    private Task FinishAndNextAsync() => ChangeStatusAsync(QueueEntryStatus.Finished, StudentDialogResults.Next);

    private async Task ReworkAsync(TaskWithStatusDto task)
    {
        if (ReadOnly || _savingTasks.Contains(task.Id)) return;
        var dialog = await DialogService.ShowAsync<CommentDialog>(Loc["CommentDialog_Title"]);
        var result = await dialog.Result;
        if (result is { Canceled: false, Data: string comment })
            await SubmitAsync(task, SubmissionStatus.Rejected, comment);
    }

    /// <summary>
    /// Отметка задачи. Статус меняется сразу в карточке — без перезагрузки списка и прыжка вверх;
    /// блокируется только эта задача, остальные можно отмечать подряд.
    /// </summary>
    private async Task SubmitAsync(TaskWithStatusDto task, SubmissionStatus status, string? comment = null)
    {
        if (ReadOnly || !_savingTasks.Add(task.Id)) return;
        try
        {
            await Submissions.CreateAsync(new CreateSubmissionRequest(StudentId, task.Id, status, comment));
            ReplaceStatus(task.Id, status);
            _hasChanges = true;
            if (DirtyGradesCount == 0) _edits.MarkClean();
            if (status == SubmissionStatus.Rejected) _openHistory.Add(task.Id);
            if (status == SubmissionStatus.Accepted) Seasons.Celebrate();
            if (_openHistory.Contains(task.Id)) await LoadHistoryAsync(task.Id);
            Snackbar.Add(string.Format(Loc[status == SubmissionStatus.Accepted ? "Dialog_TaskAccepted" : "Dialog_TaskRework"], task.Name),
                Severity.Success, config =>
                {
                    config.Action = Loc["Dialog_Undo"];
                    config.ActionColor = Color.Primary;
                    config.OnClick = _ => UndoAsync(task.Id);
                });
        }
        catch (ApiException ex)
        {
            Snackbar.Add(ex.Message, Severity.Error);
        }
        finally { _savingTasks.Remove(task.Id); }
    }

    private async Task UndoAsync(int taskId)
    {
        try
        {
            var status = await Submissions.UndoLatestAsync(StudentId, taskId);
            _hasChanges = true;
            if (_disposed) return;
            ReplaceStatus(taskId, status);
            if (_openHistory.Contains(taskId)) await LoadHistoryAsync(taskId);
            Snackbar.Add(Loc["Dialog_MarkUndone"], Severity.Info);
            await InvokeAsync(StateHasChanged);
        }
        catch (ApiException ex)
        {
            Snackbar.Add(ex.Message, Severity.Error);
        }
    }

    private void ReplaceStatus(int taskId, SubmissionStatus status) =>
        _tasks = _tasks.Select(t => t.Id == taskId ? t with { Status = status } : t).ToList();

    // ── Оценки: только явное подтверждение (без автосохранения по blur) ──

    private void SetGradeDraft(GradeComponentDto component, int value)
    {
        if (ReadOnly) return;
        _gradeInputs[component.Id] = new GradeEntry(Math.Clamp(value, component.MinPoints, component.MaxPoints), IsAbsent: false);
        if (DirtyGradesCount > 0) _edits.MarkDirty();
        else _edits.MarkClean();
    }

    private void SetGradeAbsentDraft(GradeComponentDto component)
    {
        if (ReadOnly) return;
        _gradeInputs[component.Id] = new GradeEntry(0, IsAbsent: true);
        if (DirtyGradesCount > 0) _edits.MarkDirty();
        else _edits.MarkClean();
    }

    private void StepGradeDraft(GradeComponentDto component, int delta)
    {
        if (ReadOnly) return;
        var current = _gradeInputs.GetValueOrDefault(component.Id) is { IsAbsent: false } draft
            ? draft.Points
            : (_currentGrades.TryGetValue(component.Id, out var saved) && !saved.IsAbsent ? saved.Points : component.MinPoints);
        SetGradeDraft(component, current + delta);
    }

    private void OnGradeInputChanged(GradeComponentDto component, ChangeEventArgs e)
    {
        if (ReadOnly) return;
        var raw = e.Value?.ToString();
        if (string.IsNullOrWhiteSpace(raw))
        {
            _gradeInputs[component.Id] = null;
        }
        else if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
        {
            _gradeInputs[component.Id] = new GradeEntry(Math.Clamp(parsed, component.MinPoints, component.MaxPoints), IsAbsent: false);
        }
        if (DirtyGradesCount > 0) _edits.MarkDirty();
        else _edits.MarkClean();
    }

    private async Task OnGradeKeyDownAsync(GradeComponentDto component, KeyboardEventArgs e)
    {
        if (ReadOnly) return;
        if (e.Key == "Enter" && IsGradeDirty(component.Id))
        {
            await ConfirmGradeAsync(component.Id);
        }
        else if (e.Key == "Escape")
        {
            ResetGradeDraft(component.Id);
        }
    }

    private void ResetGradeDraft(int componentId)
    {
        _gradeInputs[componentId] = _currentGrades.TryGetValue(componentId, out var current) ? current : null;
        if (DirtyGradesCount == 0) _edits.MarkClean();
    }

    private void ResetAllGradeDrafts()
    {
        foreach (var c in _components)
        {
            _gradeInputs[c.Id] = _currentGrades.TryGetValue(c.Id, out var current) ? current : null;
        }
        _edits.MarkClean();
    }

    private async Task ConfirmGradeAsync(int componentId, bool showToast = true)
    {
        if (ReadOnly || !IsGradeDirty(componentId) || _gradeInputs.GetValueOrDefault(componentId) is not { } draft) return;
        if (!_savingGrades.Add(componentId)) return;
        try
        {
            await Grades.SetGradeAsync(componentId, StudentId, new SetGradeRequest(draft.IsAbsent ? 0 : draft.Points, null, draft.IsAbsent));
            var saved = new GradeEntry(draft.IsAbsent ? 0 : draft.Points, draft.IsAbsent);
            _currentGrades[componentId] = saved;
            _gradeInputs[componentId] = saved;
            _hasChanges = true;
            if (DirtyGradesCount == 0) _edits.MarkClean();
            if (showToast) Snackbar.Add(Loc["Dialog_GradeSaved"], Severity.Success);
            _ = FlashGradeCardAsync(componentId);
        }
        catch (ApiException ex)
        {
            Snackbar.Add(ex.Message, Severity.Error);
        }
        finally
        {
            _savingGrades.Remove(componentId);
        }
    }

    private async Task ConfirmAllDirtyGradesAsync()
    {
        if (ReadOnly || _busy) return;
        var dirtyIds = _components.Select(c => c.Id).Where(IsGradeDirty).ToList();
        if (dirtyIds.Count == 0) return;

        _busy = true;
        var saved = 0;
        try
        {
            foreach (var id in dirtyIds)
            {
                await ConfirmGradeAsync(id, showToast: false);
                if (!IsGradeDirty(id)) saved++;
            }
            if (saved > 0)
            {
                Snackbar.Add(string.Format(Loc["Dialog_GradesBatchSaved"], saved), Severity.Success);
            }
        }
        finally
        {
            _busy = false;
        }
    }

    private async Task ClearGradeAsync(int componentId)
    {
        if (ReadOnly || !_currentGrades.ContainsKey(componentId) || !_savingGrades.Add(componentId)) return;
        try
        {
            await Grades.DeleteGradeAsync(componentId, StudentId);
            _currentGrades.Remove(componentId);
            _gradeInputs[componentId] = null;
            _hasChanges = true;
            if (DirtyGradesCount == 0) _edits.MarkClean();
            Snackbar.Add(Loc["Dialog_GradeCleared"], Severity.Info);
        }
        catch (ApiException ex)
        {
            Snackbar.Add(ex.Message, Severity.Error);
        }
        finally
        {
            _savingGrades.Remove(componentId);
        }
    }

    private async Task FlashGradeCardAsync(int componentId)
    {
        _flashedGrades.Add(componentId);
        StateHasChanged();
        await Task.Delay(700);
        if (_disposed) return;
        _flashedGrades.Remove(componentId);
        await InvokeAsync(StateHasChanged);
    }

    private bool IsGradeDirty(int componentId) =>
        _gradeInputs.GetValueOrDefault(componentId) is { } value &&
        (!_currentGrades.TryGetValue(componentId, out var current) || current != value);

    private string FormatGrade(GradeEntry entry) =>
        entry.IsAbsent ? Loc["Grade_Absent"].Value : entry.Points.ToString(CultureInfo.InvariantCulture);

    /// <summary>Не даёт закрыть окно или сменить статус очереди, пока есть неподтверждённые черновики оценок.</summary>
    private async Task<bool> EnsureNoDirtyGradesAsync()
    {
        if (ReadOnly) return true;
        var count = DirtyGradesCount;
        if (count == 0) return true;
        await SelectTabAsync(GradesTabIndex);
        Snackbar.Add(string.Format(Loc["Dialog_GradeUnconfirmedWarn"], count), Severity.Warning);
        return false;
    }

    private async Task ApplyColorAsync(string? color)
    {
        if (ReadOnly || _busy) return;
        _busy = true;
        try
        {
            await Students.SetColorAsync(StudentId, new SetStudentColorRequest(color));
            StudentColor = color;
            _hasChanges = true;
            _pickerTouched = false;
            await OnColorApplied.InvokeAsync(new StudentColorUpdateDto(StudentId, color));
            Snackbar.Add(color is null ? Loc["Dialog_FillRemoved"] : Loc["Dialog_ColorApplied"], Severity.Success);
            if (DirtyGradesCount == 0) _edits.MarkClean();
        }
        catch (ApiException ex)
        {
            Snackbar.Add(ex.Message, Severity.Error);
        }
        finally { _busy = false; }
    }

    private async Task Cancel()
    {
        if (!await EnsureNoDirtyGradesAsync()) return;
        _edits.MarkClean();
        MudDialog.Close(_hasChanges ? DialogResult.Ok(true) : DialogResult.Cancel());
    }

    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        _edits?.Dispose();
        if (_swipeModule is not null)
        {
            try { await _swipeModule.InvokeVoidAsync("detach", _swipeViewport); }
            catch (JSDisconnectedException) { }
            catch (JSException) { }
            await _swipeModule.DisposeAsync();
        }
        _swipeSelf?.Dispose();
    }

    private string StatusText(SubmissionStatus status) => status switch
    {
        SubmissionStatus.Rejected => Loc["Task_StatusRejected"],
        SubmissionStatus.Accepted => Loc["Task_StatusAccepted"],
        _ => Loc["Task_StatusNotSubmitted"],
    };

    private static Color StatusColor(SubmissionStatus status) => status switch
    {
        SubmissionStatus.Rejected => Color.Warning,
        SubmissionStatus.Accepted => Color.Success,
        _ => Color.Error,
    };

    private static string TaskStatusClass(SubmissionStatus status) => status switch
    {
        SubmissionStatus.Accepted => "fc-task-accepted",
        SubmissionStatus.Rejected => "fc-task-rework",
        _ => "fc-task-unsubmitted",
    };
}
