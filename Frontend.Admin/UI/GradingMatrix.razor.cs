using Frontend.Shared.Api;
using Frontend.Shared.Models;
using Frontend.Shared.Resources;
using Frontend.Shared.UI;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Localization;
using Microsoft.JSInterop;
using MudBlazor;

namespace Frontend.Admin.UI;

public partial class GradingMatrix : IAsyncDisposable
{
    [Inject] private SubmissionsApi Submissions { get; set; } = null!;
    [Inject] private ISnackbar Snackbar { get; set; } = null!;
    [Inject] private IStringLocalizer<AppStrings> Loc { get; set; } = null!;
    [Inject] private IJSRuntime JS { get; set; } = null!;

    [Parameter, EditorRequired] public int SubjectId { get; set; }
    [Parameter, EditorRequired] public IReadOnlyList<StudentDetailsDto> Students { get; set; } = [];
    [Parameter] public SubjectResultsDto? Results { get; set; }
    [Parameter] public IReadOnlySet<int> RestrictedGroups { get; set; } = new HashSet<int>();
    [Parameter] public EventCallback<(StudentDetailsDto Student, int? FocusTaskId)> OnOpenStudent { get; set; }
    [Parameter] public EventCallback OnSubmissionsChanged { get; set; }

    private ElementReference _host;
    private DotNetObjectReference<GradingMatrix>? _dotnetRef;
    private List<StudentGroupBucket> _groups = [];
    private Dictionary<Guid, StudentResultRowDto> _rowsByStudent = [];
    private Dictionary<Guid, StudentDetailsDto> _studentsById = [];
    private int _totalStudents;
    private int _attachedSubjectId;
    private List<StudentTaskKey> _selection = [];
    private List<StudentTaskKey> _lastAppliedBatch = [];
    private bool _busy;
    private bool _disposed;

    protected override void OnParametersSet()
    {
        if (_attachedSubjectId != SubjectId)
        {
            _attachedSubjectId = SubjectId;
            _selection.Clear();
            _lastAppliedBatch.Clear();
        }

        _rowsByStudent = Results?.UserResults.ToDictionary(r => r.StudentId) ?? [];
        _studentsById = Students.ToDictionary(s => s.Id);
        _totalStudents = Students.Count;

        string noGroupLabel = Loc["EditStudent_NoGroup"].Value;
        _groups = Students
            .GroupBy(s => s.GroupId)
            .Select(g =>
            {
                string name = g.First().GroupName ?? noGroupLabel;
                bool hasGroup = g.Key.HasValue && !string.IsNullOrWhiteSpace(g.First().GroupName);
                bool restricted = g.Key is int gid && RestrictedGroups.Contains(gid);
                var ordered = g
                    .OrderBy(s => s.LastName, StringComparer.CurrentCultureIgnoreCase)
                    .ThenBy(s => s.FirstName, StringComparer.CurrentCultureIgnoreCase)
                    .ToList();
                return new StudentGroupBucket(g.Key?.ToString() ?? "none", name, hasGroup, restricted, ordered);
            })
            .OrderBy(g => g.HasGroup ? 0 : 1)
            .ThenBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (_disposed || Results is null || Results.TaskHeaders.Count == 0 || _groups.Count == 0)
            return;

        _dotnetRef ??= DotNetObjectReference.Create(this);
        try
        {
            await JS.InvokeVoidAsync("gradingMatrix.attach", _host, _dotnetRef);
        }
        catch (JSException) { }
        catch (JSDisconnectedException) { }
    }

    [JSInvokable]
    public void OnSelectionChangedFromJs(List<JsCellSelection>? cells)
    {
        if (_disposed || _busy) return;
        _selection = cells is null
            ? []
            : cells
                .Select(c => Guid.TryParse(c.StudentId, out var sid) ? new StudentTaskKey(sid, c.TaskId) : null)
                .Where(k => k is not null)
                .Select(k => k!)
                .Distinct()
                .ToList();
        StateHasChanged();
    }

    [JSInvokable]
    public void OnClearSelectionFromJs()
    {
        if (_disposed || _selection.Count == 0) return;
        _selection.Clear();
        StateHasChanged();
    }

    [JSInvokable]
    public async Task OnCellContextFromJs(string studentId, int taskId)
    {
        if (_disposed || !Guid.TryParse(studentId, out var sid)) return;
        if (!_studentsById.TryGetValue(sid, out var student) || IsRestricted(student)) return;
        await ClearSelectionAsync();
        await OpenStudentAsync(student, taskId);
    }

    [JSInvokable]
    public async Task OnUndoShortcutFromJs()
    {
        if (_disposed || _busy || _lastAppliedBatch.Count == 0) return;
        await UndoLastBatchAsync();
    }

    private Task OpenStudentAsync(StudentDetailsDto student, int? focusTaskId) =>
        OnOpenStudent.InvokeAsync((student, focusTaskId));

    private const int BatchChunkSize = 500;

    private async Task ApplyStatusAsync(SubmissionStatus status)
    {
        if (_busy || _selection.Count == 0) return;
        _busy = true;
        try
        {
            var items = _selection.Select(k => new BatchSubmissionItem(k.StudentId, k.TaskId, status)).ToList();
            int appliedCount = 0, skippedCount = 0;
            var appliedKeys = new List<StudentTaskKey>();
            foreach (var chunk in items.Chunk(BatchChunkSize))
            {
                var result = await Submissions.CreateBatchAsync(new BatchSubmissionRequest(SubjectId, [.. chunk]));
                appliedCount += result.AppliedCount;
                skippedCount += result.SkippedCount;
                appliedKeys.AddRange(result.Applied.Select(a => new StudentTaskKey(a.StudentId, a.TaskId)));
            }
            await ClearSelectionAsync();

            if (appliedCount == 0)
            {
                Snackbar.Add(Loc["GradingMatrix_AllAlreadySet"], Severity.Info);
                return;
            }

            _lastAppliedBatch = appliedKeys;
            string message = status == SubmissionStatus.Accepted
                ? (skippedCount > 0
                    ? Loc["GradingMatrix_AcceptedWithSkipped", appliedCount, skippedCount]
                    : Loc["GradingMatrix_Accepted", appliedCount])
                : (skippedCount > 0
                    ? Loc["GradingMatrix_RejectedWithSkipped", appliedCount, skippedCount]
                    : Loc["GradingMatrix_Rejected", appliedCount]);
            Snackbar.Add(message, Severity.Success);

            await OnSubmissionsChanged.InvokeAsync();
        }
        catch (ApiException ex)
        {
            Snackbar.Add(ex.Message, Severity.Error);
        }
        finally
        {
            _busy = false;
        }
    }

    private async Task UndoSelectionAsync()
    {
        if (_busy || _selection.Count == 0) return;
        var keys = _selection.ToList();
        await ClearSelectionAsync();
        await RunUndoAsync(keys, clearLastBatch: false);
    }

    private async Task UndoLastBatchAsync()
    {
        if (_busy || _lastAppliedBatch.Count == 0) return;
        var keys = _lastAppliedBatch.ToList();
        await RunUndoAsync(keys, clearLastBatch: true);
    }

    private async Task RunUndoAsync(List<StudentTaskKey> keys, bool clearLastBatch)
    {
        _busy = true;
        try
        {
            int undoneCount = 0, skippedCount = 0;
            foreach (var chunk in keys.Chunk(BatchChunkSize))
            {
                var result = await Submissions.UndoBatchAsync(new BatchUndoSubmissionRequest(SubjectId, [.. chunk]));
                undoneCount += result.UndoneCount;
                skippedCount += result.SkippedCount;
            }
            if (clearLastBatch) _lastAppliedBatch.Clear();

            if (undoneCount == 0)
            {
                Snackbar.Add(Loc["GradingMatrix_NothingToUndo"], Severity.Info);
                return;
            }

            string message = skippedCount > 0
                ? Loc["GradingMatrix_UndoneWithSkipped", undoneCount, skippedCount]
                : Loc["GradingMatrix_Undone", undoneCount];
            Snackbar.Add(message, Severity.Success);

            await OnSubmissionsChanged.InvokeAsync();
        }
        catch (ApiException ex)
        {
            Snackbar.Add(ex.Message, Severity.Error);
        }
        finally
        {
            _busy = false;
        }
    }

    private async Task ClearSelectionAsync()
    {
        _selection.Clear();
        try
        {
            await JS.InvokeVoidAsync("gradingMatrix.clearSelection", _host);
        }
        catch (JSException) { }
        catch (JSDisconnectedException) { }
    }

    private bool IsRestricted(StudentDetailsDto student) =>
        student.GroupId is int gid && RestrictedGroups.Contains(gid);

    private static string CellText(ResultCellDto? cell) => cell?.Status switch
    {
        SubmissionStatus.Accepted => "+",
        SubmissionStatus.Rejected => string.IsNullOrWhiteSpace(cell.DisplayValue) ? "!" : cell.DisplayValue,
        _ => "·"
    };

    private static string CellClass(ResultCellDto? cell) => cell?.Status switch
    {
        SubmissionStatus.Accepted => "fc-gm-cell is-accepted",
        SubmissionStatus.Rejected => "fc-gm-cell is-rejected",
        _ => "fc-gm-cell is-empty"
    };

    private static string? CellStyle(ResultCellDto? cell)
    {
        if (cell?.Status == SubmissionStatus.Rejected && !string.IsNullOrWhiteSpace(cell.AdminColor))
            return $"background-color:{cell.AdminColor};color:{ColorUtils.ContrastText(cell.AdminColor)};border-color:{cell.AdminColor};";
        return null;
    }

    private string CellTitle(string studentName, string taskName, ResultCellDto? cell)
    {
        string status = cell?.Status switch
        {
            SubmissionStatus.Accepted => Loc["GradingMatrix_StatusAccepted"],
            SubmissionStatus.Rejected => Loc["GradingMatrix_StatusRejected"],
            _ => Loc["GradingMatrix_StatusNone"]
        };
        return $"{studentName} — {taskName}: {status}";
    }

    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        try
        {
            await JS.InvokeVoidAsync("gradingMatrix.detach", _host);
        }
        catch (JSException) { }
        catch (JSDisconnectedException) { }
        _dotnetRef?.Dispose();
    }

    public sealed record JsCellSelection(string StudentId, int TaskId);

    private sealed record StudentGroupBucket(string Key, string Name, bool HasGroup, bool Restricted, List<StudentDetailsDto> Students);
}
