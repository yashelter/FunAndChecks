using FluentAssertions;
using FunAndChecks.Application.Common.Exceptions;
using FunAndChecks.Application.Common.Interfaces;
using FunAndChecks.Application.Notifications;
using FunAndChecks.Domain.Entities;
using FunAndChecks.Domain.Enums;
using FunAndChecks.Tests.Common;
using FunAndChecks.Application.Backups;
using FunAndChecks.Infrastructure.Workers;
using FunAndChecks.Infrastructure.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace FunAndChecks.Tests.Application;

/// <summary>Прочитанные уведомления можно убрать из колокольчика — по одному или все разом.</summary>
public class NotificationDismissTests : IDisposable
{
    private readonly TestDatabase _db = new();

    [Fact]
    public async Task ReadNotification_CanBeRemoved_UnreadAndForeignCannot()
    {
        await using var ctx = _db.NewContext();
        var group = ctx.Group();
        await ctx.SaveChangesAsync();
        var me = ctx.Student(group, "Me");
        var other = ctx.Student(group, "Other");
        await ctx.SaveChangesAsync();
        var read = Add(ctx, me.Id, read: true);
        var unread = Add(ctx, me.Id, read: false);
        var foreign = Add(ctx, other.Id, read: true);
        await ctx.SaveChangesAsync();
        var sut = Service(ctx);

        await sut.DeleteAsync(me.Id, read.Id);
        (await FluentActions.Awaiting(() => sut.DeleteAsync(me.Id, unread.Id)).Should().ThrowAsync<ConflictException>())
            .Which.Code.Should().Be("notification.unread");
        await FluentActions.Awaiting(() => sut.DeleteAsync(me.Id, foreign.Id)).Should().ThrowAsync<NotFoundException>();

        (await ctx.Notifications.Select(n => n.Id).ToListAsync()).Should().BeEquivalentTo([unread.Id, foreign.Id]);
    }

    [Fact]
    public async Task ClearingRead_KeepsUnreadAndOtherUsers()
    {
        await using var ctx = _db.NewContext();
        var group = ctx.Group();
        await ctx.SaveChangesAsync();
        var me = ctx.Student(group, "Me");
        var other = ctx.Student(group, "Other");
        await ctx.SaveChangesAsync();
        Add(ctx, me.Id, read: true);
        Add(ctx, me.Id, read: true);
        var unread = Add(ctx, me.Id, read: false);
        var foreign = Add(ctx, other.Id, read: true);
        await ctx.SaveChangesAsync();

        (await Service(ctx).DeleteReadAsync(me.Id)).Should().Be(2);

        (await ctx.Notifications.Select(n => n.Id).ToListAsync()).Should().BeEquivalentTo([unread.Id, foreign.Id]);
    }

    [Fact]
    public async Task Cleanup_KeepsLatestIdsPerMailboxWhenTimestampsTie()
    {
        await using ApplicationDbContext db = _db.NewContext();
        Group group = db.Group();
        await db.SaveChangesAsync();
        Student first = db.Student(group, "First");
        Student second = db.Student(group, "Second");
        await db.SaveChangesAsync();
        DateTime sameTime = DateTime.UtcNow;
        foreach (Student student in new[] { first, second })
        {
            for (int index = 0; index <= NotificationService.KeepPerUser; index++)
            {
                Add(db, student.Id, false).CreatedAtUtc = sameTime;
            }
        }
        await db.SaveChangesAsync();
        List<long> oldest = await db.Notifications.GroupBy(n => n.UserId).Select(g => g.Min(n => n.Id)).ToListAsync();
        await using ServiceProvider provider = new ServiceCollection().AddScoped(_ => _db.NewContext()).BuildServiceProvider();
        using RetentionCleanupService cleanup = new(provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<RetentionCleanupService>.Instance);
        await cleanup.CleanupAsync(CancellationToken.None);
        (await db.Notifications.CountAsync()).Should().Be(2 * NotificationService.KeepPerUser);
        (await db.Notifications.AnyAsync(n => oldest.Contains(n.Id))).Should().BeFalse();
    }

    [Fact]
    public async Task Delivery_RunsAfterSaveInIndependentScope()
    {
        await using ApplicationDbContext db = _db.NewContext();
        Group group = db.Group();
        await db.SaveChangesAsync();
        Student student = db.Student(group);
        await db.SaveChangesAsync();
        IUserNotifier notifier = Substitute.For<IUserNotifier>();
        NotificationDeliveryQueue queue = new(NullLogger<NotificationDeliveryQueue>.Instance);
        NotificationService service = new(db, notifier, NullLogger<NotificationService>.Instance, delivery: queue);
        await service.SendAsync([student.Id], new NotificationRequest(NotificationType.ForumReply, "Topic", null, null));
        long id = await db.Notifications.Select(n => n.Id).SingleAsync();
        TaskCompletionSource<long> received = new(TaskCreationOptions.RunContinuationsAsynchronously);
        notifier.NotificationCreatedAsync(student.Id, Arg.Any<NotificationDto>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                received.TrySetResult(call.ArgAt<NotificationDto>(1).Id);
                return Task.CompletedTask;
            });
        await using ServiceProvider provider = new ServiceCollection()
            .AddScoped(_ => _db.NewContext())
            .AddScoped(scope => Service(scope.GetRequiredService<ApplicationDbContext>(), notifier))
            .BuildServiceProvider();
        using NotificationDeliveryService worker = new(queue, provider.GetRequiredService<IServiceScopeFactory>(),
            new MaintenanceModeState(), NullLogger<NotificationDeliveryService>.Instance);
        await worker.StartAsync(CancellationToken.None);
        try
        {
            (await received.Task.WaitAsync(TimeSpan.FromSeconds(5))).Should().Be(id);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    private static NotificationService Service(ApplicationDbContext ctx, IUserNotifier? notifier = null) =>
        new(ctx, notifier ?? Substitute.For<IUserNotifier>(), NullLogger<NotificationService>.Instance);

    private static Notification Add(Infrastructure.Persistence.ApplicationDbContext ctx, Guid userId, bool read)
    {
        var notification = new Notification
        {
            UserId = userId, Type = NotificationType.ForumReply, Subject = "Тема", CreatedAtUtc = DateTime.UtcNow,
            ReadAtUtc = read ? DateTime.UtcNow : null,
        };
        ctx.Notifications.Add(notification);
        return notification;
    }

    public void Dispose() => _db.Dispose();
}
