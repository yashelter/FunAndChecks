using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Frontend.Admin.Mobile;
using Frontend.Shared.Api;
using Frontend.Shared.Models;
using Frontend.Shared.Resources;
using Frontend.Shared.Services;
using Microsoft.Extensions.Localization;
using NSubstitute;
using Xunit;

namespace FunAndChecks.Tests;

public class FrontendMobileWorkspaceTests
{
    [Theory]
    [InlineData("https://localhost/admin/queues", MobilePaneKind.Queue, null, null, null)]
    [InlineData("https://localhost/admin/queues/42", MobilePaneKind.Queue, 42, null, null)]
    [InlineData("https://localhost/admin/forum", MobilePaneKind.Chats, null, null, null)]
    [InlineData("https://localhost/admin/forum/15?post=99", MobilePaneKind.Chats, null, 15, 99L)]
    [InlineData("https://localhost/admin/forum/moderation", MobilePaneKind.Hub, null, null, null)]
    [InlineData("https://localhost/admin/forum/stickers", MobilePaneKind.Hub, null, null, null)]
    [InlineData("https://localhost/admin", MobilePaneKind.Hub, null, null, null)]
    [InlineData("https://localhost/admin/attendance", MobilePaneKind.Hub, null, null, null)]
    public void ClassifyUri_InterceptsOnlyQueuesAndChats_NotModerationOrStickers(
        string uri, MobilePaneKind expectedKind, int? eventId, int? topicId, long? postId)
    {
        var match = MobileWorkspaceState.ClassifyUri(uri);
        match.Kind.Should().Be(expectedKind);
        match.EventId.Should().Be(eventId);
        match.TopicId.Should().Be(topicId);
        match.PostId.Should().Be(postId);
    }

    [Fact]
    public void OpenStudents_Ordering_Remove_And_CanManageGuard()
    {
        using var state = new MobileWorkspaceState();
        var (studentsApi, subjectsApi, submissionsApi, gradesApi, dirty) = CreateApis();

        var restricted = MakeParticipant(Guid.NewGuid(), "Иван", "Смирнов", canManage: false);
        state.OpenOrFocusStudent(restricted, 10, 1, readOnly: false, null, studentsApi, subjectsApi, submissionsApi, gradesApi, dirty)
            .Should().BeNull();

        var s1 = MakeParticipant(Guid.NewGuid(), "Мария", "Петрова", canManage: true);
        var s2 = MakeParticipant(Guid.NewGuid(), "Алексей", "Иванов", canManage: true);

        state.OpenOrFocusStudent(s1, 10, 1, false, null, studentsApi, subjectsApi, submissionsApi, gradesApi, dirty).Should().NotBeNull();
        state.OpenOrFocusStudent(s2, 10, 1, false, null, studentsApi, subjectsApi, submissionsApi, gradesApi, dirty).Should().NotBeNull();

        state.GetOrderedPanes().Should().Equal(
            MobilePaneKey.Hub,
            MobilePaneKey.Queue,
            MobilePaneKey.ForStudent(s1.StudentId),
            MobilePaneKey.ForStudent(s2.StudentId),
            MobilePaneKey.Chats);
        state.ActivePane.Should().Be(MobilePaneKey.ForStudent(s2.StudentId));

        // Переключение в Чаты и включение мини-шторки
        state.SelectPane(MobilePaneKey.Chats);
        state.TogglePeek(s1.StudentId);
        state.PeekStudentId.Should().Be(s1.StudentId);

        // Удаление s1 автоматически закрывает его мини-шторку
        state.RemoveStudent(s1.StudentId);
        state.PeekStudentId.Should().BeNull();
        state.OpenStudents.Should().HaveCount(1);
    }

    [Fact]
    public void SyncFromQueue_SetsExternalNoticeWhenOtherTeacherTakesStudent()
    {
        using var state = new MobileWorkspaceState();
        var (studentsApi, subjectsApi, submissionsApi, gradesApi, dirty) = CreateApis();
        var s1 = MakeParticipant(Guid.NewGuid(), "Мария", "Петрова", canManage: true);
        var session = state.OpenOrFocusStudent(s1, 10, 1, false, null, studentsApi, subjectsApi, submissionsApi, gradesApi, dirty)!;

        var me = Guid.NewGuid();
        var other = Guid.NewGuid();
        var updated = s1 with { Status = QueueEntryStatus.Checking, CheckingByAdminId = other, CheckingByAdminName = "Смирнов П." };

        state.SyncFromQueue(10, isArchived: false, [updated], me);

        session.ExternalQueueNotice.Should().NotBeNullOrWhiteSpace();
        session.ExternalQueueNotice.Should().Contain("Смирнов П.");
    }

    [Fact]
    public async Task StudentGradingSession_BrushBatch_SafeUndoOnlyApplied_AndVersionGuard()
    {
        var sId = Guid.NewGuid();
        BatchSubmissionRequest? lastBatch = null;
        BatchUndoSubmissionRequest? lastUndo = null;
        var undoCalls = 0;

        var handler = new StubHttpHandler(async req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/tasks", StringComparison.Ordinal))
            {
                return JsonResponse(new List<TaskWithStatusDto>
                {
                    new(1, "1.1", "", 5, SubmissionStatus.NotSubmitted, null, null),
                    new(2, "1.2", "", 5, SubmissionStatus.Accepted, null, null),
                    new(3, "1.3", "", 8, SubmissionStatus.NotSubmitted, null, null),
                });
            }
            if (path.EndsWith("/grade-components", StringComparison.Ordinal))
                return JsonResponse(new List<GradeComponentDto>());
            if (path.Contains("/grades", StringComparison.Ordinal))
                return JsonResponse(new List<StudentGradeDto>());
            if (path.EndsWith("/api/submissions/batch", StringComparison.Ordinal))
            {
                lastBatch = await req.Content!.ReadFromJsonAsync<BatchSubmissionRequest>();
                var applied = lastBatch!.Items.Select(i => new BatchSubmissionAppliedItem(i.StudentId, i.TaskId, i.Status)).ToList();
                return JsonResponse(new BatchSubmissionResultDto(applied.Count, 0, applied));
            }
            if (path.EndsWith("/api/submissions/batch-undo", StringComparison.Ordinal))
            {
                undoCalls++;
                lastUndo = await req.Content!.ReadFromJsonAsync<BatchUndoSubmissionRequest>();
                var undone = lastUndo!.Items.Select(k => new BatchUndoItemResult(k.StudentId, k.TaskId, SubmissionStatus.NotSubmitted)).ToList();
                return JsonResponse(new BatchUndoSubmissionResultDto(undone.Count, 0, undone));
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var (studentsApi, subjectsApi, submissionsApi, gradesApi, dirty) = CreateApis(handler);
        using var session = new StudentGradingSession(sId, "Петрова Мария", "М3202", 1, 10, null, false, null,
            studentsApi, subjectsApi, submissionsApi, gradesApi, dirty);
        await session.EnsureLoadedAsync();

        // Кисть «Не сдано» (пустая причина) по задачам 1, 2, 3
        var first = await session.ApplyBrushBatchAsync(SubmissionStatus.Rejected, [1, 2, 3]);
        first.Success.Should().BeTrue();
        lastBatch!.Items.Should().OnlyContain(i => i.Status == SubmissionStatus.Rejected && i.Comment == null);
        session.Tasks.Should().OnlyContain(t => t.Status == SubmissionStatus.Rejected);

        // Вторая отметка по задаче 3 инкрементирует версию — отмена ПЕРВОЙ пачки должна быть заблокирована!
        var second = await session.ApplyBrushBatchAsync(SubmissionStatus.Accepted, [3]);
        second.Success.Should().BeTrue();

        var staleUndo = await session.UndoBatchAsync(first.Result!, first.CapturedVersion);
        staleUndo.Ok.Should().BeFalse();
        undoCalls.Should().Be(0);

        // Отмена ПОСЛЕДНЕЙ (актуальной) пачки проходит и отправляет только result.Applied ([3])
        var freshUndo = await session.UndoBatchAsync(second.Result!, second.CapturedVersion);
        freshUndo.Ok.Should().BeTrue();
        undoCalls.Should().Be(1);
        lastUndo!.Items.Select(i => i.TaskId).Should().Equal(3);
        session.Tasks.Single(t => t.Id == 3).Status.Should().Be(SubmissionStatus.NotSubmitted);
    }

    [Fact]
    public async Task StudentGradingSession_AbsentGrade_SavesWithIsAbsent_RegardlessOfRange()
    {
        var sId = Guid.NewGuid();
        SetGradeRequest? savedRequest = null;

        var handler = new StubHttpHandler(async req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/tasks", StringComparison.Ordinal))
                return JsonResponse(new List<TaskWithStatusDto>());
            if (path.EndsWith("/grade-components", StringComparison.Ordinal))
                return JsonResponse(new List<GradeComponentDto> { new(7, 1, "Экзамен", 2, 5) });
            if (path.Contains("/grades", StringComparison.Ordinal))
                return JsonResponse(new List<StudentGradeDto>());
            if (path.EndsWith($"/api/grade-components/7/students/{sId}", StringComparison.Ordinal))
            {
                savedRequest = await req.Content!.ReadFromJsonAsync<SetGradeRequest>();
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var (studentsApi, subjectsApi, submissionsApi, gradesApi, dirty) = CreateApis(handler);
        using var session = new StudentGradingSession(sId, "Иванов Иван", "М3201", 1, 10, null, false, null,
            studentsApi, subjectsApi, submissionsApi, gradesApi, dirty);
        await session.EnsureLoadedAsync();

        session.UpdateGradeAbsent(7);
        session.IsGradeDirty(7).Should().BeTrue();

        var err = await session.SaveGradeAsync(7);
        err.Should().BeNull();
        savedRequest.Should().NotBeNull();
        savedRequest!.IsAbsent.Should().BeTrue();
        savedRequest.Points.Should().Be(0);
        session.IsGradeDirty(7).Should().BeFalse();
        session.CurrentGrades[7].Should().Be(new StudentGradingSession.GradeSelection(0, IsAbsent: true));
    }

    [Fact]
    public void PdfStaysOpenAcrossTabSwitches_AndBackStackUnwindsCleanly()
    {
        using var state = new MobileWorkspaceState();
        var (studentsApi, subjectsApi, submissionsApi, gradesApi, dirty) = CreateApis();
        var s1 = MakeParticipant(Guid.NewGuid(), "Мария", "Петрова", canManage: true);
        var pdf = new Frontend.Shared.Community.AttachmentDto(Guid.NewGuid(), "report.pdf", "application/pdf", 1234, false, "/api/attachments/1/content");

        // Hub -> Queue -> Student -> Chats -> OpenPdf -> back to Student -> back to Chats
        state.SelectPane(MobilePaneKey.Queue);
        state.OpenOrFocusStudent(s1, 10, 1, false, null, studentsApi, subjectsApi, submissionsApi, gradesApi, dirty);
        state.SelectPane(MobilePaneKey.Chats);
        state.OpenPdf(pdf, s1.StudentId);

        // Переключение на студента НЕ закрывает PDF
        state.SelectPane(MobilePaneKey.ForStudent(s1.StudentId));
        state.OpenPdfAttachment.Should().Be(pdf);

        // Возврат в Чаты — PDF всё ещё открыт; включаем мини-шторку
        state.SelectPane(MobilePaneKey.Chats);
        state.OpenPdfAttachment.Should().Be(pdf);
        state.TogglePeek(s1.StudentId);

        // Назад #1: закрывает мини-шторку
        state.TryGoBack().Should().BeTrue();
        state.PeekStudentId.Should().BeNull();
        state.OpenPdfAttachment.Should().Be(pdf);

        // Назад #2: закрывает PDF
        state.TryGoBack().Should().BeTrue();
        state.OpenPdfAttachment.Should().BeNull();

        // Назад #3: возвращает на предыдущую вкладку (Student)
        state.TryGoBack().Should().BeTrue();
        state.ActivePane.Should().Be(MobilePaneKey.ForStudent(s1.StudentId));

        // Откатываем весь стек до пустого
        while (state.TryGoBack()) { }
        state.HasBackHistory.Should().BeFalse();
        state.TryGoBack().Should().BeFalse();
    }

    private static QueueParticipantDto MakeParticipant(Guid id, string first, string last, bool canManage) =>
        new(id, first, last, "М3201", 10, QueueEntryStatus.Waiting, null, DateTime.UtcNow, null, CanManage: canManage, EntryId: 1);

    private static (StudentsApi, SubjectsApi, SubmissionsApi, GradesApi, UnsavedChangesTracker) CreateApis(HttpMessageHandler? handler = null)
    {
        var http = new HttpClient(handler ?? new StubHttpHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK))))
        {
            BaseAddress = new Uri("https://localhost/"),
        };
        var loc = Substitute.For<IStringLocalizer<AppStrings>>();
        loc[Arg.Any<string>()].Returns(ci => new LocalizedString(ci.Arg<string>(), ci.Arg<string>()));
        return (new StudentsApi(http, loc), new SubjectsApi(http, loc), new SubmissionsApi(http, loc), new GradesApi(http, loc), new UnsavedChangesTracker());
    }

    private static HttpResponseMessage JsonResponse<T>(T value) =>
        new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(value), System.Text.Encoding.UTF8, "application/json") };

    private sealed class StubHttpHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> fn) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => fn(request);
    }
}
