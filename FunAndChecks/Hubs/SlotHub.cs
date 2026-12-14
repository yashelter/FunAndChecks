using FunAndChecks.Application.Admins.Interfaces;
using FunAndChecks.Application.Slots;
using FunAndChecks.Common;
using FunAndChecks.Domain.Constants;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;

namespace FunAndChecks.Hubs;

[Authorize]
public class SlotHub(
    ISlotPoolService poolService,
    ISlotSessionService sessionService,
    IStudentSlotService studentSlotService,
    IAdminPermissionService adminPermissions) : Hub
{
    public static string SessionGroup(int sessionId) => $"slot-session-{sessionId}";
    public static string PoolGroup(int poolId) => $"slot-pool-{poolId}";

    public async Task SubscribeToSession(int sessionId)
    {
        var userId = Context.User!.GetUserId();
        if (Context.User?.IsInRole(Roles.Admin) == true)
        {
            await adminPermissions.EnsureAsync(userId, AdminPermissions.SLOTS_MANAGE, Context.ConnectionAborted);
            await sessionService.EnsureSessionAllowedAsync(userId, sessionId, Context.ConnectionAborted);
        }
        else
            await studentSlotService.EnsureSessionVisibleToStudentAsync(userId, sessionId, Context.ConnectionAborted);

        await Groups.AddToGroupAsync(Context.ConnectionId, SessionGroup(sessionId));
    }

    public Task UnsubscribeFromSession(int sessionId) =>
        Groups.RemoveFromGroupAsync(Context.ConnectionId, SessionGroup(sessionId));

    public async Task SubscribeToPool(int poolId)
    {
        var userId = Context.User!.GetUserId();
        if (Context.User?.IsInRole(Roles.Admin) == true)
        {
            await adminPermissions.EnsureAsync(userId, AdminPermissions.SLOTS_MANAGE, Context.ConnectionAborted);
            await poolService.EnsurePoolAllowedAsync(userId, poolId, Context.ConnectionAborted);
        }

        await Groups.AddToGroupAsync(Context.ConnectionId, PoolGroup(poolId));
    }

    public Task UnsubscribeFromPool(int poolId) =>
        Groups.RemoveFromGroupAsync(Context.ConnectionId, PoolGroup(poolId));
}
