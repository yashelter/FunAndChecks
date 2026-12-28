using Frontend.Shared.Api;
using Frontend.Shared.Models;
using Frontend.Shared.Services;

namespace Frontend.Admin.Mobile;

/// <summary>
/// Состояние одного открытого под-окна проверки студента.
/// Разделяется между полным экраном <c>MobileStudentPane</c> и выдвижной мини-шторкой <c>MobilePeekGradingSheet</c>.
/// Все мутации (кисть, одиночные отметки, оценки) сериализуются через FIFO-очередь с барьером перед закрытием.
/// </summary>
public sealed class StudentGradingSession : IDisposable
{
    private readonly StudentsApi _students;
    private readonly SubjectsApi _subjects;
    private readonly SubmissionsApi _submissions;
    private readonly GradesApi _grades;
    private readonly UnsavedChangesTracker.Registration _dirtyReg;
    private readonly SemaphoreSlim _mutationLock = new(1, 1);

    private bool _disposed;
    private int _inFlightCount;
    private long _mutationVersion;

    public Guid StudentId { get; }
    public string FullName { get; }
    public string ShortName { get; }
    public string GroupName { get; }
    public int SubjectId { get; }
    public int? EventId { get; private set; }
    public string? StudentColor { get; private set; }
    public bool ReadOnly { get; private set; }
    public string? CheckingWarningName { get; private set; }
    public string? ExternalQueueNotice { get; private set; }

    public bool Loading { get; private set; } = true;
    public bool Loaded { get; private set; }
    public bool HasChanges { get; private set; }
    public bool HasPendingMutations => _inFlightCount > 0;
    public long MutationVersion => _mutationVersion;
    public int ActiveSubTab { get; set; }

    public readonly record struct GradeSelection(int Points, bool IsAbsent);

    public List<TaskWithStatusDto> Tasks { get; private set; } = [];
    public List<GradeComponentDto> Components { get; private set; } = [];
    public Dictionary<int, GradeSelection> CurrentGrades { get; } = [];
    public Dictionary<int, GradeSelection?> GradeInputs { get; } = [];
    public HashSet<int> OpenGroups { get; } = [];
    public HashSet<int> OpenHistory { get; } = [];
    public Dictionary<int, List<SubmissionLogDto>> History { get; } = [];
    public HashSet<int> SavingTasks { get; } = [];
    private bool _historiesLoaded;

    public int AcceptedCount => Tasks.Count(t => t.Status == SubmissionStatus.Accepted);
    public int TotalTaskCount => Tasks.Count;
    public int TotalPoints => Tasks.Where(t => t.Status == SubmissionStatus.Accepted).Sum(t => t.MaxPoints);

    public event Action? Changed;

    public StudentGradingSession(
        Guid studentId,
        string fullName,
        string groupName,
        int subjectId,
        int? eventId,
        string? studentColor,
        bool readOnly,
        string? checkingWarningName,
        StudentsApi students,
        SubjectsApi subjects,
        SubmissionsApi submissions,
        GradesApi grades,
        UnsavedChangesTracker dirty)
    {
        StudentId = studentId;
        FullName = fullName;
        ShortName = BuildShortName(fullName);
        GroupName = groupName;
        SubjectId = subjectId;
        EventId = eventId;
        StudentColor = studentColor;
        ReadOnly = readOnly;
        CheckingWarningName = checkingWarningName;
        _students = students;
        _subjects = subjects;
        _submissions = submissions;
        _grades = grades;
        _dirtyReg = dirty.Register();
    }

    public void UpdateQueueContext(int eventId, bool readOnly, string? checkingWarning)
    {
        EventId = eventId;
        ReadOnly = readOnly;
        CheckingWarningName = checkingWarning;
        Notify();
    }

    public bool SetExternalQueueNotice(string? notice, bool forceReadOnly)
    {
        var nextReadOnly = ReadOnly || forceReadOnly;
        if (ExternalQueueNotice == notice && ReadOnly == nextReadOnly) return false;
        ExternalQueueNotice = notice;
        ReadOnly = nextReadOnly;
        return true;
    }

    public async Task EnsureLoadedAsync()
    {
        if (Loaded || _disposed) return;
        Loading = true;
        Notify();
        try
        {
            var tasksTask = _students.GetTasksWithStatusAsync(StudentId, SubjectId);
            var componentsTask = _subjects.GetGradeComponentsAsync(SubjectId);
            var gradesTask = _students.GetGradesAsync(StudentId, SubjectId);
            await Task.WhenAll(tasksTask, componentsTask, gradesTask);

            Tasks = tasksTask.Result;
            Components = componentsTask.Result;
            CurrentGrades.Clear();
            GradeInputs.Clear();
            foreach (var g in gradesTask.Result)
            {
                var entry = new GradeSelection(g.IsAbsent ? 0 : g.Points, g.IsAbsent);
                CurrentGrades[g.ComponentId] = entry;
                GradeInputs[g.ComponentId] = entry;
            }
            foreach (var c in Components)
                GradeInputs.TryAdd(c.Id, null);

            // По умолчанию раскрываем группы с незачтёнными задачами, но не более 2, чтобы список оставался компактным.
            var defaultGroups = Tasks
                .Where(t => t.TaskGroupId is not null)
                .GroupBy(t => t.TaskGroupId!.Value)
                .Where(g => g.Any(t => t.Status != SubmissionStatus.Accepted))
                .Take(2)
                .Select(g => g.Key);
            foreach (var gid in defaultGroups) OpenGroups.Add(gid);

            Loaded = true;
        }
        finally
        {
            Loading = false;
            Notify();
        }
    }

    public void ToggleGroup(int groupId)
    {
        if (!OpenGroups.Add(groupId)) OpenGroups.Remove(groupId);
        Notify();
    }

    public void ExpandAllGroups()
    {
        foreach (var gid in Tasks.Where(t => t.TaskGroupId is not null).Select(t => t.TaskGroupId!.Value).Distinct())
            OpenGroups.Add(gid);
        Notify();
    }

    public async Task ToggleHistoryAsync(int taskId)
    {
        if (!OpenHistory.Add(taskId))
        {
            OpenHistory.Remove(taskId);
            Notify();
            return;
        }
        Notify();
        if (!_historiesLoaded)
        {
            await LoadAllHistoriesAsync();
        }
        else if (!History.ContainsKey(taskId))
        {
            await ReloadTaskHistoryAsync(taskId);
        }
    }

    private async Task LoadAllHistoriesAsync()
    {
        try
        {
            var all = await _submissions.GetSubjectLogsAsync(StudentId, SubjectId);
            foreach (var kv in all) History[kv.Key] = kv.Value;
            foreach (var t in Tasks) History.TryAdd(t.Id, []);
            _historiesLoaded = true;
        }
        catch (ApiException) { }
        finally { Notify(); }
    }

    private async Task ReloadTaskHistoryAsync(int taskId)
    {
        try { History[taskId] = await _submissions.GetLogAsync(StudentId, taskId); }
        catch (ApiException) { }
        finally { Notify(); }
    }

    public sealed record BrushOutcome(
        bool Success,
        BatchSubmissionResultDto? Result,
        long CapturedVersion,
        string? ErrorMessage);

    /// <summary>
    /// Пакетная отметка задач (1 или N задач за один жест кисти) с оптимистичным UI,
    /// FIFO-сериализацией и откатом при ошибке API.
    /// </summary>
    public Task<BrushOutcome> ApplyBrushBatchAsync(SubmissionStatus status, IReadOnlyList<int> rawTaskIds, string? comment = null)
    {
        if (ReadOnly || _disposed || rawTaskIds.Count == 0)
            return Task.FromResult(new BrushOutcome(false, null, _mutationVersion, null));

        var distinctIds = rawTaskIds.Distinct().Take(500).ToList();
        return EnqueueMutationAsync(async () =>
        {
            var snapshots = new Dictionary<int, SubmissionStatus>();
            var items = new List<BatchSubmissionItem>();
            foreach (var tid in distinctIds)
            {
                var task = Tasks.FirstOrDefault(t => t.Id == tid);
                if (task is null) continue;
                // Если комментарий пустой и статус уже совпадает — пропускаем лишний элемент.
                if (string.IsNullOrWhiteSpace(comment) && task.Status == status) continue;
                snapshots[tid] = task.Status;
                SavingTasks.Add(tid);
                items.Add(new BatchSubmissionItem(StudentId, tid, status, string.IsNullOrWhiteSpace(comment) ? null : comment.Trim()));
            }

            if (items.Count == 0)
                return new BrushOutcome(true, new BatchSubmissionResultDto(0, distinctIds.Count, []), _mutationVersion, null);

            foreach (var tid in snapshots.Keys) ReplaceStatus(tid, status);
            Notify();

            try
            {
                var result = await _submissions.CreateBatchAsync(new BatchSubmissionRequest(SubjectId, items));
                HasChanges = true;
                var version = Interlocked.Increment(ref _mutationVersion);
                foreach (var tid in snapshots.Keys)
                {
                    if (OpenHistory.Contains(tid)) await ReloadTaskHistoryAsync(tid);
                }
                return new BrushOutcome(true, result, version, null);
            }
            catch (ApiException ex)
            {
                foreach (var (tid, prev) in snapshots) ReplaceStatus(tid, prev);
                return new BrushOutcome(false, null, _mutationVersion, ex.Message);
            }
            finally
            {
                foreach (var tid in snapshots.Keys) SavingTasks.Remove(tid);
                Notify();
            }
        });
    }

    /// <summary>
    /// Безопасная пакетная отмена: передаёт на сервер ТОЛЬКО фактически применённые ячейки (<c>result.Applied</c>)
    /// и отказывается отменять устаревший тост, если после него уже была сделана новая отметка.
    /// </summary>
    public Task<(bool Ok, string? Error)> UndoBatchAsync(BatchSubmissionResultDto appliedResult, long capturedVersion)
    {
        if (ReadOnly || _disposed || appliedResult.Applied.Count == 0)
            return Task.FromResult((false, (string?)null));
        if (capturedVersion != _mutationVersion)
            return Task.FromResult((false, (string?)null));

        return EnqueueMutationAsync(async () =>
        {
            if (capturedVersion != _mutationVersion)
                return (false, (string?)null);

            var keys = appliedResult.Applied
                .Select(a => new StudentTaskKey(a.StudentId, a.TaskId))
                .ToList();
            foreach (var k in keys) SavingTasks.Add(k.TaskId);
            Notify();

            try
            {
                var undone = await _submissions.UndoBatchAsync(new BatchUndoSubmissionRequest(SubjectId, keys));
                Interlocked.Increment(ref _mutationVersion);
                foreach (var u in undone.Undone)
                {
                    ReplaceStatus(u.TaskId, u.NewStatus);
                    if (OpenHistory.Contains(u.TaskId)) await ReloadTaskHistoryAsync(u.TaskId);
                }
                HasChanges = true;
                return (true, (string?)null);
            }
            catch (ApiException ex)
            {
                return (false, ex.Message);
            }
            finally
            {
                foreach (var k in keys) SavingTasks.Remove(k.TaskId);
                Notify();
            }
        });
    }

    public bool IsGradeDirty(int componentId) =>
        GradeInputs.TryGetValue(componentId, out var v) && v.HasValue &&
        (!CurrentGrades.TryGetValue(componentId, out var cur) || cur != v.Value);

    public void UpdateGradeInput(int componentId, int? value)
    {
        GradeInputs[componentId] = value is int points ? new GradeSelection(points, IsAbsent: false) : null;
        SyncDirtyFlag();
        Notify();
    }

    public void UpdateGradeAbsent(int componentId)
    {
        GradeInputs[componentId] = new GradeSelection(0, IsAbsent: true);
        SyncDirtyFlag();
        Notify();
    }

    public Task<string?> SaveGradeAsync(int componentId)
    {
        if (ReadOnly || _disposed || !IsGradeDirty(componentId))
            return Task.FromResult<string?>(null);

        var value = GradeInputs[componentId]!.Value;
        return EnqueueMutationAsync(async () =>
        {
            try
            {
                await _grades.SetGradeAsync(componentId, StudentId, new SetGradeRequest(value.IsAbsent ? 0 : value.Points, null, value.IsAbsent));
                CurrentGrades[componentId] = value;
                HasChanges = true;
                SyncDirtyFlag();
                Notify();
                return (string?)null;
            }
            catch (ApiException ex)
            {
                return ex.Message;
            }
        });
    }

    public async Task<(bool Ok, string? Error)> SaveDirtyGradesAsync()
    {
        foreach (var c in Components)
        {
            if (!IsGradeDirty(c.Id)) continue;
            var err = await SaveGradeAsync(c.Id);
            if (err is not null) return (false, err);
        }
        return (true, null);
    }

    /// <summary>Барьер перед завершением/пропуском студента: сохраняет грязные оценки и ждёт завершения кисти.</summary>
    public async Task<(bool Ok, string? Error)> PrepareCloseAsync()
    {
        var (gradesOk, gradeErr) = await SaveDirtyGradesAsync();
        if (!gradesOk) return (false, gradeErr);

        await _mutationLock.WaitAsync();
        _mutationLock.Release();
        return (true, null);
    }

    public async Task<string?> ApplyColorAsync(string? color)
    {
        if (ReadOnly || _disposed) return null;
        return await EnqueueMutationAsync(async () =>
        {
            try
            {
                await _students.SetColorAsync(StudentId, new SetStudentColorRequest(color));
                StudentColor = color;
                HasChanges = true;
                Notify();
                return (string?)null;
            }
            catch (ApiException ex)
            {
                return ex.Message;
            }
        });
    }

    private async Task<T> EnqueueMutationAsync<T>(Func<Task<T>> work)
    {
        Interlocked.Increment(ref _inFlightCount);
        Notify();
        await _mutationLock.WaitAsync();
        try
        {
            return await work();
        }
        finally
        {
            _mutationLock.Release();
            Interlocked.Decrement(ref _inFlightCount);
            Notify();
        }
    }

    private void ReplaceStatus(int taskId, SubmissionStatus status)
    {
        for (var i = 0; i < Tasks.Count; i++)
        {
            if (Tasks[i].Id == taskId)
            {
                Tasks[i] = Tasks[i] with { Status = status };
                break;
            }
        }
    }

    private void SyncDirtyFlag()
    {
        if (Components.Any(c => IsGradeDirty(c.Id))) _dirtyReg.MarkDirty();
        else _dirtyReg.MarkClean();
    }

    private static string BuildShortName(string fullName)
    {
        var parts = fullName.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length <= 1) return fullName;
        var initials = string.Join(" ", parts.Skip(1).Take(2).Select(p => $"{p[0]}."));
        return $"{parts[0]} {initials}";
    }

    private void Notify() => Changed?.Invoke();

    public void Dispose()
    {
        _disposed = true;
        _dirtyReg.Dispose();
        _mutationLock.Dispose();
    }
}
