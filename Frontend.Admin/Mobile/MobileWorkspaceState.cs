using System.Globalization;
using System.Text.RegularExpressions;
using Frontend.Shared.Api;
using Frontend.Shared.Community;
using Frontend.Shared.Models;
using Frontend.Shared.Services;

namespace Frontend.Admin.Mobile;

public enum MobilePaneKind { Hub, Queue, Student, Chats }

public readonly record struct MobilePaneKey(MobilePaneKind Kind, Guid StudentId = default)
{
    public static MobilePaneKey Hub => new(MobilePaneKind.Hub);
    public static MobilePaneKey Queue => new(MobilePaneKind.Queue);
    public static MobilePaneKey Chats => new(MobilePaneKind.Chats);
    public static MobilePaneKey ForStudent(Guid studentId) => new(MobilePaneKind.Student, studentId);

    public string Id => Kind switch
    {
        MobilePaneKind.Hub => "hub",
        MobilePaneKind.Queue => "queue",
        MobilePaneKind.Chats => "chats",
        MobilePaneKind.Student => $"s:{StudentId:N}",
        _ => "hub",
    };
}

public sealed record MobileRouteMatch(MobilePaneKind Kind, int? EventId = null, int? TopicId = null, long? PostId = null);

/// <summary>
/// Состояние альтернативного мобильного рабочего пространства преподавателя (Вариант B).
/// Создаётся и хранится в <c>AdminLayout</c>, чтобы не нарушать ленивую загрузку <c>Frontend.Admin.wasm</c>
/// и сохранять открытые под-окна при случайном повороте экрана.
/// </summary>
public sealed partial class MobileWorkspaceState : IDisposable
{
    private const int MaxBackStack = 50;
    private readonly List<StudentGradingSession> _openStudents = [];
    private readonly List<MobileNavSnapshot> _backStack = [];

    public readonly record struct MobileNavSnapshot(MobilePaneKey Pane, int? QueueEventId, int? ChatTopicId, bool PdfOpen);

    public int BackDepth =>
        (PeekStudentId is not null ? 1 : 0)
        + (ActivePane.Kind == MobilePaneKind.Chats && OpenPdfAttachment is not null ? 1 : 0)
        + _backStack.Count;

    public bool HasBackHistory => BackDepth > 0;

    public MobilePaneKey ActivePane { get; private set; } = MobilePaneKey.Hub;
    public MobilePaneKey LastQueueAreaPane { get; private set; } = MobilePaneKey.Queue;
    public int? ActiveQueueEventId { get; private set; }
    public string? ActiveQueueName { get; private set; }
    public int? ActiveChatTopicId { get; private set; }
    public long? ActiveChatPostId { get; private set; }
    public int UnreadChatCount { get; private set; }
    public AttachmentDto? OpenPdfAttachment { get; private set; }
    public Guid? OpenPdfStudentId { get; private set; }
    public Guid? PeekStudentId { get; private set; }
    public bool MatrixMode { get; private set; }
    public SubmissionStatus TileBrushMode { get; private set; } = SubmissionStatus.Accepted;
    public string? LastHubUrl { get; set; }
    public bool QueuePaneMounted { get; private set; }
    public bool ChatsPaneMounted { get; private set; }
    public int? PendingNextEventId { get; private set; }

    public IReadOnlyList<StudentGradingSession> OpenStudents => _openStudents;
    public event Action? Changed;

    /// <summary>Линейный порядок экранов в горизонтальной свайп-ленте: Кабинет ↔ Очереди ↔ [Студенты...] ↔ Чаты.</summary>
    public IReadOnlyList<MobilePaneKey> GetOrderedPanes()
    {
        var list = new List<MobilePaneKey>(_openStudents.Count + 3) { MobilePaneKey.Hub, MobilePaneKey.Queue };
        foreach (var s in _openStudents) list.Add(MobilePaneKey.ForStudent(s.StudentId));
        list.Add(MobilePaneKey.Chats);
        return list;
    }

    public int GetActiveIndex()
    {
        var panes = GetOrderedPanes();
        for (var i = 0; i < panes.Count; i++)
            if (panes[i] == ActivePane) return i;
        return 0;
    }

    public StudentGradingSession? FindSession(Guid studentId) =>
        _openStudents.FirstOrDefault(s => s.StudentId == studentId);

    public void SelectPane(MobilePaneKey pane, bool recordHistory = true)
    {
        if (pane.Kind == MobilePaneKind.Student && FindSession(pane.StudentId) is null)
            pane = MobilePaneKey.Queue;

        if (recordHistory && pane != ActivePane)
            PushCurrentSnapshot();

        ActivePane = pane;
        if (pane.Kind is MobilePaneKind.Queue or MobilePaneKind.Student)
            LastQueueAreaPane = pane;
        if (pane.Kind == MobilePaneKind.Queue) QueuePaneMounted = true;
        if (pane.Kind == MobilePaneKind.Chats) ChatsPaneMounted = true;
        // PDF остаётся открытым во вкладке «Чаты» при переходе на другие вкладки, чтобы удобно сверять отчёт.
        if (pane.Kind != MobilePaneKind.Chats)
            PeekStudentId = null;
        Notify();
    }

    public void SelectIndex(int index)
    {
        var panes = GetOrderedPanes();
        if (panes.Count == 0) return;
        SelectPane(panes[Math.Clamp(index, 0, panes.Count - 1)]);
    }

    public void SelectQueueEvent(int? eventId, string? eventName = null, bool recordHistory = false)
    {
        if (recordHistory && ActiveQueueEventId != eventId)
            PushCurrentSnapshot();
        ActiveQueueEventId = eventId;
        ActiveQueueName = eventName;
        QueuePaneMounted = true;
        Notify();
    }

    public void SetChatTopic(int? topicId, long? postId = null, bool recordHistory = true)
    {
        if (recordHistory && (ActiveChatTopicId != topicId || OpenPdfAttachment is not null))
            PushCurrentSnapshot();
        ActiveChatTopicId = topicId;
        ActiveChatPostId = postId;
        OpenPdfAttachment = null;
        ChatsPaneMounted = true;
        Notify();
    }

    public void SetUnreadChatCount(int count)
    {
        if (UnreadChatCount == count) return;
        UnreadChatCount = Math.Max(0, count);
        Notify();
    }

    public void OpenPdf(AttachmentDto attachment, Guid? studentId = null)
    {
        OpenPdfAttachment = attachment;
        OpenPdfStudentId = studentId;
        Notify();
    }

    public void ClosePdf()
    {
        if (OpenPdfAttachment is null) return;
        OpenPdfAttachment = null;
        Notify();
    }

    public void TogglePeek(Guid studentId)
    {
        if (FindSession(studentId) is null) return;
        PeekStudentId = PeekStudentId == studentId ? null : studentId;
        Notify();
    }

    public void ClosePeek()
    {
        if (PeekStudentId is null) return;
        PeekStudentId = null;
        Notify();
    }

    public void SetMatrixMode(bool matrix)
    {
        if (MatrixMode == matrix) return;
        MatrixMode = matrix;
        Notify();
    }

    public void SetTileBrushMode(SubmissionStatus status)
    {
        if (status is not (SubmissionStatus.Accepted or SubmissionStatus.Rejected)) return;
        if (TileBrushMode == status) return;
        TileBrushMode = status;
        Notify();
    }

    public StudentGradingSession? OpenOrFocusStudent(
        QueueParticipantDto participant,
        int eventId,
        int subjectId,
        bool readOnly,
        string? checkingWarning,
        StudentsApi studentsApi,
        SubjectsApi subjectsApi,
        SubmissionsApi submissionsApi,
        GradesApi gradesApi,
        UnsavedChangesTracker dirty,
        int? insertAtIndex = null)
    {
        if (!participant.CanManage && !readOnly) return null;

        var existing = FindSession(participant.StudentId);
        if (existing is not null)
        {
            existing.UpdateQueueContext(eventId, readOnly, checkingWarning);
            SelectPane(MobilePaneKey.ForStudent(existing.StudentId));
            return existing;
        }

        var session = new StudentGradingSession(
            participant.StudentId,
            $"{participant.LastName} {participant.FirstName}".Trim(),
            participant.GroupName,
            subjectId,
            eventId,
            participant.StudentColor,
            readOnly,
            checkingWarning,
            studentsApi,
            subjectsApi,
            submissionsApi,
            gradesApi,
            dirty);

        session.Changed += Notify;
        if (insertAtIndex is int idx && idx >= 0 && idx <= _openStudents.Count)
            _openStudents.Insert(idx, session);
        else
            _openStudents.Add(session);

        SelectPane(MobilePaneKey.ForStudent(session.StudentId));
        return session;
    }

    public int RemoveStudent(Guid studentId, bool keepChatsIfActive = true)
    {
        var idx = _openStudents.FindIndex(s => s.StudentId == studentId);
        if (idx < 0) return -1;
        var session = _openStudents[idx];
        session.Changed -= Notify;
        session.Dispose();
        _openStudents.RemoveAt(idx);

        if (PeekStudentId == studentId) PeekStudentId = null;
        if (OpenPdfStudentId == studentId) OpenPdfStudentId = null;

        if (ActivePane == MobilePaneKey.ForStudent(studentId))
        {
            ActivePane = _openStudents.Count > 0
                ? MobilePaneKey.ForStudent(_openStudents[Math.Min(idx, _openStudents.Count - 1)].StudentId)
                : MobilePaneKey.Queue;
            LastQueueAreaPane = ActivePane;
        }
        else if (!keepChatsIfActive && ActivePane == MobilePaneKey.Chats && _openStudents.Count == 0)
        {
            ActivePane = MobilePaneKey.Queue;
            LastQueueAreaPane = ActivePane;
        }

        Notify();
        return idx;
    }

    /// <summary>Синхронизация открытых под-окон с актуальным списком очереди (SignalR).</summary>
    public void SyncFromQueue(int eventId, bool isArchived, IReadOnlyList<QueueParticipantDto> participants, Guid currentAdminId)
    {
        var changed = false;
        foreach (var session in _openStudents)
        {
            if (session.EventId != eventId) continue;
            var latest = participants.Where(p => p.StudentId == session.StudentId).OrderByDescending(p => p.Round).FirstOrDefault();
            if (latest is null) continue;

            string? notice = null;
            if (isArchived)
            {
                notice = CommunityText.T("Очередь переведена в архив — смена статуса недоступна.", "Queue was archived — status changes are disabled.");
            }
            else if (latest.Status is QueueEntryStatus.Finished or QueueEntryStatus.Skipped)
            {
                notice = latest.Status == QueueEntryStatus.Finished
                    ? CommunityText.T("Студент уже отмечен как «Завершил» в очереди.", "This student is already marked Finished in the queue.")
                    : CommunityText.T("Студент отмечен как «Пропуск» в очереди.", "This student is marked Skipped in the queue.");
            }
            else if (latest.Status == QueueEntryStatus.Checking && latest.CheckingByAdminId is Guid other && other != currentAdminId)
            {
                var who = latest.CheckingByAdminName ?? CommunityText.T("другой преподаватель", "another teacher");
                notice = CommunityText.T($"Студента сейчас проверяет {who}.", $"This student is currently checked by {who}.");
            }

            if (session.SetExternalQueueNotice(notice, isArchived))
                changed = true;
        }
        if (changed) Notify();
    }

    public async Task<bool> JumpToStudentChatAsync(Guid studentId, ForumApi forumApi, CancellationToken ct = default)
    {
        var chat = await forumApi.OpenDirectAsync(studentId, ct);
        PushCurrentSnapshot();
        ActiveChatTopicId = chat.Topic.Id;
        ActiveChatPostId = null;
        if (OpenPdfStudentId != studentId) OpenPdfAttachment = null;
        OpenPdfStudentId = studentId;
        PeekStudentId = null;
        ChatsPaneMounted = true;
        ActivePane = MobilePaneKey.Chats;
        Notify();
        return true;
    }

    /// <summary>
    /// Возврат на предыдущий экран по системной кнопке «Назад» на телефоне.
    /// Возвращает false только когда стек переходов пуст (пора предложить двойное нажатие для выхода).
    /// </summary>
    public bool TryGoBack()
    {
        if (PeekStudentId is not null)
        {
            PeekStudentId = null;
            Notify();
            return true;
        }

        if (ActivePane.Kind == MobilePaneKind.Chats && OpenPdfAttachment is not null)
        {
            OpenPdfAttachment = null;
            Notify();
            return true;
        }

        var current = CurrentSnapshot();
        while (_backStack.Count > 0)
        {
            var prev = _backStack[^1];
            _backStack.RemoveAt(_backStack.Count - 1);

            if (prev.Pane.Kind == MobilePaneKind.Student && FindSession(prev.Pane.StudentId) is null)
                continue;
            if (prev == current)
                continue;

            ActivePane = prev.Pane;
            if (prev.Pane.Kind is MobilePaneKind.Queue or MobilePaneKind.Student)
                LastQueueAreaPane = prev.Pane;
            if (prev.Pane.Kind == MobilePaneKind.Queue)
            {
                ActiveQueueEventId = prev.QueueEventId;
                QueuePaneMounted = true;
            }
            else if (prev.Pane.Kind == MobilePaneKind.Chats)
            {
                ActiveChatTopicId = prev.ChatTopicId;
                ChatsPaneMounted = true;
                if (!prev.PdfOpen) OpenPdfAttachment = null;
            }

            PeekStudentId = null;
            Notify();
            return true;
        }

        return false;
    }

    private MobileNavSnapshot CurrentSnapshot() =>
        new(ActivePane, ActiveQueueEventId, ActiveChatTopicId, ActivePane.Kind == MobilePaneKind.Chats && OpenPdfAttachment is not null);

    private void PushCurrentSnapshot()
    {
        var snap = CurrentSnapshot();
        if (_backStack.Count > 0 && _backStack[^1] == snap) return;
        _backStack.Add(snap);
        if (_backStack.Count > MaxBackStack)
            _backStack.RemoveAt(0);
    }

    public async Task FlushAllDirtyGradesAsync()
    {
        foreach (var s in _openStudents.ToArray())
            await s.SaveDirtyGradesAsync();
    }

    /// <summary>
    /// Классификация URL: перехватываем ТОЛЬКО очереди и сами чаты (/admin/forum и /admin/forum/{id}),
    /// не затрагивая /admin/forum/moderation и /admin/forum/stickers.
    /// </summary>
    public static MobileRouteMatch ClassifyUri(string uri)
    {
        var parsed = Uri.TryCreate(uri, UriKind.Absolute, out var abs) ? abs : new Uri("https://local" + (uri.StartsWith('/') ? uri : "/" + uri));
        var path = parsed.AbsolutePath.TrimEnd('/');

        if (path.Equals("/admin/queues", StringComparison.OrdinalIgnoreCase))
            return new MobileRouteMatch(MobilePaneKind.Queue);

        var qMatch = QueueDetailsRoute().Match(path);
        if (qMatch.Success && int.TryParse(qMatch.Groups[1].Value, CultureInfo.InvariantCulture, out var eventId))
            return new MobileRouteMatch(MobilePaneKind.Queue, EventId: eventId);

        if (path.Equals("/admin/forum", StringComparison.OrdinalIgnoreCase))
            return new MobileRouteMatch(MobilePaneKind.Chats);

        var fMatch = ForumTopicRoute().Match(path);
        if (fMatch.Success && int.TryParse(fMatch.Groups[1].Value, CultureInfo.InvariantCulture, out var topicId))
        {
            long? postId = null;
            if (!string.IsNullOrEmpty(parsed.Query))
            {
                foreach (var pair in parsed.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
                {
                    var kv = pair.Split('=', 2);
                    if (kv.Length == 2 && kv[0].Equals("post", StringComparison.OrdinalIgnoreCase) &&
                        long.TryParse(kv[1], CultureInfo.InvariantCulture, out var parsedPost))
                    {
                        postId = parsedPost;
                        break;
                    }
                }
            }
            return new MobileRouteMatch(MobilePaneKind.Chats, TopicId: topicId, PostId: postId);
        }

        return new MobileRouteMatch(MobilePaneKind.Hub);
    }

    public bool ApplyRoute(string uri, bool recordHistory = false)
    {
        var match = ClassifyUri(uri);
        switch (match.Kind)
        {
            case MobilePaneKind.Queue:
                if (match.EventId is int ev) ActiveQueueEventId = ev;
                SelectPane(MobilePaneKey.Queue, recordHistory);
                return true;
            case MobilePaneKind.Chats:
                if (match.TopicId is int tid)
                {
                    ActiveChatTopicId = tid;
                    ActiveChatPostId = match.PostId;
                }
                SelectPane(MobilePaneKey.Chats, recordHistory);
                return true;
            default:
                LastHubUrl = uri;
                SelectPane(MobilePaneKey.Hub, recordHistory);
                return false;
        }
    }

    private void Notify() => Changed?.Invoke();

    public void Dispose()
    {
        foreach (var s in _openStudents)
        {
            s.Changed -= Notify;
            s.Dispose();
        }
        _openStudents.Clear();
    }

    [GeneratedRegex(@"^/admin/queues/(\d+)$", RegexOptions.IgnoreCase)]
    private static partial Regex QueueDetailsRoute();

    [GeneratedRegex(@"^/admin/forum/(\d+)$", RegexOptions.IgnoreCase)]
    private static partial Regex ForumTopicRoute();
}
