using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using FluentAssertions;
using FunAndChecks.Application.Common.Interfaces;
using FunAndChecks.Application.Slots;
using FunAndChecks.Domain.Constants;
using FunAndChecks.Domain.Enums;
using FunAndChecks.Infrastructure.Identity;
using FunAndChecks.Infrastructure.Persistence;
using FunAndChecks.Tests.Common;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FunAndChecks.Tests.Integration;

[Collection("Integration")]
public class SlotsFlowTests : IDisposable
{
    private readonly TestWebAppFactory _factory = new();

    [Fact]
    public async Task EndToEnd_PoolSessionBookingMoveCallPushAndRoleGuards()
    {
        var data = await SeedAsync();
        using var anonymous = _factory.CreateClient();
        using var admin = Client(data.AdminToken);
        using var unprivilegedAdmin = Client(data.UnprivilegedAdminToken);
        using var student = Client(data.StudentToken);

        // Role & special-permission guards
        (await anonymous.GetAsync("/api/admin/slots/pools")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await anonymous.GetAsync("/api/me/slots/visibility")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await student.GetAsync("/api/admin/slots/pools")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await unprivilegedAdmin.GetAsync("/api/admin/slots/pools")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await admin.GetAsync("/api/me/slots/visibility")).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        // Initially student menu is hidden
        var vis0 = (await student.GetFromJsonAsync<StudentSlotsVisibilityDto>("/api/me/slots/visibility"))!;
        vis0.HasVisiblePools.Should().BeFalse();

        // Admin creates pool, adds student, creates session
        var createPool = await admin.PostAsJsonAsync("/api/admin/slots/pools", new SaveSlotPoolRequest(
            "Defense Pool", "Bring notebook", data.SubjectId, true, null, null, null, null, SlotRepeatPolicy.OnSkipOnly, null, 0, null));
        createPool.StatusCode.Should().Be(HttpStatusCode.Created);
        var pool = (await createPool.Content.ReadFromJsonAsync<SlotPoolDetailsDto>())!;

        var addMembers = await admin.PostAsJsonAsync($"/api/admin/slots/pools/{pool.Id}/members/bulk",
            new BulkAddSlotPoolMembersRequest(StudentIds: [data.StudentId]));
        addMembers.StatusCode.Should().Be(HttpStatusCode.OK);
        (await addMembers.Content.ReadFromJsonAsync<BulkAddSlotPoolMembersResultDto>())!.AddedCount.Should().Be(1);

        var start = DateTime.UtcNow.AddHours(1);
        var createSession = await admin.PostAsJsonAsync($"/api/admin/slots/pools/{pool.Id}/sessions",
            new CreateSlotSessionRequest("Day 1", "Room 304", start, start.AddHours(1), 30, 0, 2));
        createSession.StatusCode.Should().Be(HttpStatusCode.Created);
        var session = (await createSession.Content.ReadFromJsonAsync<SlotSessionDetailsDto>())!;
        session.Slots.Should().HaveCount(2);

        // Student menu now visible
        var vis1 = (await student.GetFromJsonAsync<StudentSlotsVisibilityDto>("/api/me/slots/visibility"))!;
        vis1.HasVisiblePools.Should().BeTrue();
        vis1.ActivePoolsCount.Should().Be(1);

        // Student books slot 0, then moves to slot 1
        var bookRes = await student.PostAsJsonAsync($"/api/me/slots/slots/{session.Slots[0].Id}/book", new { });
        bookRes.StatusCode.Should().Be(HttpStatusCode.OK);
        var booking = (await bookRes.Content.ReadFromJsonAsync<StudentActiveBookingSummaryDto>())!;

        var moveRes = await student.PostAsJsonAsync($"/api/me/slots/bookings/{booking.BookingId}/move",
            new MoveSlotBookingRequest(session.Slots[1].Id));
        moveRes.StatusCode.Should().Be(HttpStatusCode.OK);
        var moved = (await moveRes.Content.ReadFromJsonAsync<StudentActiveBookingSummaryDto>())!;
        moved.TimeSlotId.Should().Be(session.Slots[1].Id);

        // Admin calls next -> triggers NotificationType.SlotCalled for student
        var callRes = await admin.PostAsJsonAsync($"/api/admin/slots/sessions/{session.Id}/call-next", new CallNextSlotRequest());
        callRes.StatusCode.Should().Be(HttpStatusCode.OK);
        var called = (await callRes.Content.ReadFromJsonAsync<SlotBookingDto>())!;
        called.StudentId.Should().Be(data.StudentId);
        called.Status.Should().Be(SlotBookingStatus.Checking);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var notification = await db.Notifications.SingleAsync(n => n.UserId == data.StudentId && n.Type == NotificationType.SlotCalled);
        notification.Link.Should().Be($"slots/sessions/{session.Id}");
    }

    private HttpClient Client(string token)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private async Task<(int SubjectId, Guid StudentId, string AdminToken, string UnprivilegedAdminToken, string StudentToken)> SeedAsync()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var admin = db.Admin();
        var plainAdmin = db.Admin("Plain", "Teacher");
        var subject = db.Subject("Algorithms");
        var group = db.Group();
        await db.SaveChangesAsync();
        db.LinkGroupSubject(group, subject);
        var student = db.Student(group, "Alpha");
        db.AdminPermissionGrants.Add(new FunAndChecks.Domain.Entities.AdminPermissionGrant
        {
            AdminId = admin.Id,
            Key = AdminPermissions.SLOTS_MANAGE,
        });
        await db.SaveChangesAsync();

        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        (await users.AddToRoleAsync((await users.FindByIdAsync(admin.Id.ToString()))!, Roles.Admin)).Succeeded.Should().BeTrue();
        (await users.AddToRoleAsync((await users.FindByIdAsync(plainAdmin.Id.ToString()))!, Roles.Admin)).Succeeded.Should().BeTrue();
        (await users.AddToRoleAsync((await users.FindByIdAsync(student.Id.ToString()))!, Roles.Student)).Succeeded.Should().BeTrue();
        var access = scope.ServiceProvider.GetRequiredService<FunAndChecks.Application.Admins.IAdminAccessService>();
        await access.SetSubjectRestrictedAsync(admin.Id, subject.Id, false);
        await access.SetSubjectRestrictedAsync(plainAdmin.Id, subject.Id, false);
        var tokens = scope.ServiceProvider.GetRequiredService<ITokenService>();
        return (subject.Id, student.Id,
            await tokens.CreateTokenAsync(admin.Id),
            await tokens.CreateTokenAsync(plainAdmin.Id),
            await tokens.CreateTokenAsync(student.Id));
    }

    public void Dispose() => _factory.Dispose();
}
