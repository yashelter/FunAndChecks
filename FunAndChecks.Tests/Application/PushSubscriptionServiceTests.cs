using System.Text.Json;
using FluentAssertions;
using FluentValidation;
using FunAndChecks.Application.Common.Interfaces;
using FunAndChecks.Application.Notifications;
using FunAndChecks.Domain.Entities;
using FunAndChecks.Domain.Enums;
using FunAndChecks.Tests.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Xunit;

namespace FunAndChecks.Tests.Application;

public class PushSubscriptionServiceTests : IDisposable
{
    private readonly TestDatabase _db = new();

    [Fact]
    public void GetConfig_ReflectsSenderConfiguration()
    {
        using var ctx = _db.NewContext();
        var disabledSender = Substitute.For<IWebPushSender>();
        disabledSender.IsEnabled.Returns(false);
        disabledSender.PublicKey.Returns("ignored");

        var disabledService = CreateService(ctx, disabledSender);
        disabledService.GetConfig().Should().Be(new PushConfigDto(false, null));

        var enabledSender = Substitute.For<IWebPushSender>();
        enabledSender.IsEnabled.Returns(true);
        enabledSender.PublicKey.Returns("BEl62iUYgUivxIkv69yViEuiBIa-Ib9-SkvMeAtA3LFgDzkrxZJjSgSnfckjBJuBkr3qBUYIHBQFLXYp5Nksh8");

        var enabledService = CreateService(ctx, enabledSender);
        enabledService.GetConfig().Should().Be(new PushConfigDto(true, enabledSender.PublicKey));
    }

    [Theory]
    [InlineData("", "p256", "auth", "push.invalid_endpoint")]
    [InlineData("http://push.example.com/sub/1", "p256", "auth", "push.invalid_endpoint")]
    [InlineData("not-a-url", "p256", "auth", "push.invalid_endpoint")]
    [InlineData("https://push.example.com/sub/1", "", "auth", "push.invalid_keys")]
    [InlineData("https://push.example.com/sub/1", "p256", "   ", "push.invalid_keys")]
    public async Task Subscribe_InvalidInput_ThrowsValidationExceptionWithDottedCode(
        string endpoint, string p256dh, string auth, string expectedCode)
    {
        await using var ctx = _db.NewContext();
        var group = ctx.Group();
        await ctx.SaveChangesAsync();
        var student = ctx.Student(group);
        await ctx.SaveChangesAsync();

        var sut = CreateService(ctx, EnabledSender());

        var ex = await FluentActions.Awaiting(() =>
                sut.SubscribeAsync(student.Id, new PushSubscribeRequest(endpoint, p256dh, auth), "TestBrowser/1.0"))
            .Should().ThrowAsync<ValidationException>();

        ex.Which.Errors.Should().Contain(e => e.ErrorCode == expectedCode);
    }

    [Fact]
    public async Task Subscribe_UpsertsAndReassignsEndpointOnSharedDevice()
    {
        await using var ctx = _db.NewContext();
        var group = ctx.Group();
        await ctx.SaveChangesAsync();
        var studentA = ctx.Student(group, "First");
        var studentB = ctx.Student(group, "Second");
        await ctx.SaveChangesAsync();

        var sut = CreateService(ctx, EnabledSender());
        const string endpoint = "https://push.example.com/sub/shared-device";

        await sut.SubscribeAsync(studentA.Id, new PushSubscribeRequest(endpoint, "p256-1", "auth-1"), "Chrome/120");
        await sut.SubscribeAsync(studentA.Id, new PushSubscribeRequest(endpoint, "p256-2", "auth-2"), "Chrome/121");

        var rows = await ctx.PushSubscriptions.AsNoTracking().ToListAsync();
        rows.Should().ContainSingle();
        rows[0].UserId.Should().Be(studentA.Id);
        rows[0].P256dh.Should().Be("p256-2");
        rows[0].Auth.Should().Be("auth-2");
        rows[0].UserAgent.Should().Be("Chrome/121");

        // Switch account in the same browser -> endpoint is reassigned to studentB.
        await sut.SubscribeAsync(studentB.Id, new PushSubscribeRequest(endpoint, "p256-3", "auth-3"), "Chrome/121");

        rows = await ctx.PushSubscriptions.AsNoTracking().ToListAsync();
        rows.Should().ContainSingle();
        rows[0].UserId.Should().Be(studentB.Id);
        rows[0].P256dh.Should().Be("p256-3");
        rows[0].Auth.Should().Be("auth-3");
    }

    [Fact]
    public async Task Unsubscribe_RemovesOnlyMatchingUsersSubscription()
    {
        await using var ctx = _db.NewContext();
        var group = ctx.Group();
        await ctx.SaveChangesAsync();
        var studentA = ctx.Student(group, "First");
        var studentB = ctx.Student(group, "Second");
        await ctx.SaveChangesAsync();

        var sut = CreateService(ctx, EnabledSender());
        const string endpointA = "https://push.example.com/sub/a";
        const string endpointB = "https://push.example.com/sub/b";

        await sut.SubscribeAsync(studentA.Id, new PushSubscribeRequest(endpointA, "p1", "a1"), null);
        await sut.SubscribeAsync(studentB.Id, new PushSubscribeRequest(endpointB, "p2", "a2"), null);

        // Trying to remove another user's endpoint is a no-op.
        await sut.UnsubscribeAsync(studentA.Id, endpointB);
        (await ctx.PushSubscriptions.CountAsync()).Should().Be(2);

        await sut.UnsubscribeAsync(studentA.Id, endpointA);
        var remaining = await ctx.PushSubscriptions.AsNoTracking().ToListAsync();
        remaining.Should().ContainSingle();
        remaining[0].UserId.Should().Be(studentB.Id);
    }

    [Fact]
    public async Task SendToUsers_DispatchesPayloadsAndPrunesExpiredSubscriptions()
    {
        await using var ctx = _db.NewContext();
        var group = ctx.Group();
        await ctx.SaveChangesAsync();
        var admin = ctx.Admin();
        var student = ctx.Student(group);
        await ctx.SaveChangesAsync();

        var initialTimestamp = DateTime.UtcNow.AddDays(-2);
        ctx.PushSubscriptions.AddRange(
            new PushSubscription
            {
                UserId = admin.Id,
                Endpoint = "https://push.example.com/admin-valid",
                P256dh = "p1",
                Auth = "a1",
                CreatedAtUtc = initialTimestamp,
                LastUsedAtUtc = initialTimestamp,
            },
            new PushSubscription
            {
                UserId = admin.Id,
                Endpoint = "https://push.example.com/admin-expired",
                P256dh = "p2",
                Auth = "a2",
                CreatedAtUtc = initialTimestamp,
                LastUsedAtUtc = initialTimestamp,
            },
            new PushSubscription
            {
                UserId = student.Id,
                Endpoint = "https://push.example.com/student-valid",
                P256dh = "p3",
                Auth = "a3",
                CreatedAtUtc = initialTimestamp,
                LastUsedAtUtc = initialTimestamp,
            });
        await ctx.SaveChangesAsync();

        var capturedPayloads = new Dictionary<string, string>();
        var sender = EnabledSender();
        sender.SendAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var endpoint = call.ArgAt<string>(0);
                capturedPayloads[endpoint] = call.ArgAt<string>(3);
                return endpoint.EndsWith("expired", StringComparison.Ordinal)
                    ? WebPushSendResult.Expired
                    : WebPushSendResult.Sent;
            });

        var sut = CreateService(ctx, sender);
        await sut.SendToUsersAsync(
        [
            new Notification
            {
                Id = 10,
                UserId = admin.Id,
                Type = NotificationType.ForumReply,
                Subject = "Lab 1",
                ActorName = "Ivanov",
                Link = "forum/42?post=99",
                CreatedAtUtc = DateTime.UtcNow,
            },
            new Notification
            {
                Id = 11,
                UserId = student.Id,
                Type = NotificationType.VariantAssigned,
                Subject = "Var 3",
                ActorName = "Admin A",
                Link = "variants",
                CreatedAtUtc = DateTime.UtcNow,
            }
        ]);

        var remainingEndpoints = await ctx.PushSubscriptions.AsNoTracking()
            .Select(s => s.Endpoint)
            .ToListAsync();
        remainingEndpoints.Should().BeEquivalentTo(
        [
            "https://push.example.com/admin-valid",
            "https://push.example.com/student-valid"
        ]);

        var adminSub = await ctx.PushSubscriptions.AsNoTracking()
            .SingleAsync(s => s.Endpoint == "https://push.example.com/admin-valid");
        adminSub.LastUsedAtUtc.Should().BeAfter(initialTimestamp);

        using var adminJson = JsonDocument.Parse(capturedPayloads["https://push.example.com/admin-valid"]);
        adminJson.RootElement.GetProperty("title").GetString().Should().NotBeNullOrWhiteSpace();
        adminJson.RootElement.GetProperty("body").GetString().Should().Contain("Lab 1");
        adminJson.RootElement.GetProperty("url").GetString().Should().Be("/admin/forum/42?post=99");
        adminJson.RootElement.GetProperty("tag").GetString().Should().Be("fc-ForumReply-10");

        using var studentJson = JsonDocument.Parse(capturedPayloads["https://push.example.com/student-valid"]);
        studentJson.RootElement.GetProperty("url").GetString().Should().Be("/student/variants");
        studentJson.RootElement.GetProperty("tag").GetString().Should().Be("fc-VariantAssigned-11");
    }

    [Fact]
    public async Task SendToUsers_WhenSenderThrows_IsBestEffortAndDoesNotThrow()
    {
        await using var ctx = _db.NewContext();
        var group = ctx.Group();
        await ctx.SaveChangesAsync();
        var student = ctx.Student(group);
        await ctx.SaveChangesAsync();

        var sender = EnabledSender();
        sender.SendAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("boom"));

        var sut = CreateService(ctx, sender);
        await sut.SubscribeAsync(student.Id, new PushSubscribeRequest("https://push.example.com/sub/err", "p", "a"), null);

        await FluentActions.Awaiting(() => sut.SendToUsersAsync(
        [
            new Notification
            {
                Id = 1,
                UserId = student.Id,
                Type = NotificationType.SurveyAvailable,
                Subject = "Feedback",
                CreatedAtUtc = DateTime.UtcNow,
            }
        ])).Should().NotThrowAsync();
    }

    [Fact]
    public async Task NotificationService_SendAsync_DispatchesWebPushAndSwallowsErrors()
    {
        await using var ctx = _db.NewContext();
        var group = ctx.Group();
        await ctx.SaveChangesAsync();
        var student = ctx.Student(group);
        await ctx.SaveChangesAsync();

        var sender = EnabledSender();
        sender.SendAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(WebPushSendResult.Sent);
        var pushService = CreateService(ctx, sender);
        await pushService.SubscribeAsync(student.Id, new PushSubscribeRequest("https://push.example.com/sub/live", "p", "a"), null);

        var notifier = Substitute.For<IUserNotifier>();
        var notificationService = new NotificationService(ctx, notifier, NullLogger<NotificationService>.Instance, pushService);

        await notificationService.SendAsync(
            [student.Id],
            new NotificationRequest(NotificationType.AchievementGranted, "First Blood", "Admin", "profile"));

        await sender.Received(1).SendAsync(
            "https://push.example.com/sub/live",
            "p",
            "a",
            Arg.Is<string>(json => json.Contains("/student/profile") && json.Contains("First Blood")),
            Arg.Any<CancellationToken>());

        // Even if IPushSubscriptionService throws, NotificationService.SendAsync does not fail.
        var failingPush = Substitute.For<IPushSubscriptionService>();
        failingPush.SendToUsersAsync(Arg.Any<IReadOnlyCollection<Notification>>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("push boom"));
        var resilientService = new NotificationService(ctx, notifier, NullLogger<NotificationService>.Instance, failingPush);

        await FluentActions.Awaiting(() => resilientService.SendAsync(
                [student.Id],
                new NotificationRequest(NotificationType.SurveyAvailable, "Survey", null, "surveys/1")))
            .Should().NotThrowAsync();

        (await ctx.Notifications.CountAsync()).Should().Be(2);
    }

    private static PushSubscriptionService CreateService(Infrastructure.Persistence.ApplicationDbContext ctx, IWebPushSender sender) =>
        new(ctx, sender, NullLogger<PushSubscriptionService>.Instance);

    private static IWebPushSender EnabledSender()
    {
        var sender = Substitute.For<IWebPushSender>();
        sender.IsEnabled.Returns(true);
        sender.PublicKey.Returns("test-public-key");
        return sender;
    }

    public void Dispose() => _db.Dispose();
}
