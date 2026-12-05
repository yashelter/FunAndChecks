using Frontend.Shared.Api;
using Frontend.Shared.Models;
using Frontend.Shared.Profiles;
using Frontend.Shared.Resources;
using Frontend.Shared.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Localization;
using MudBlazor;

namespace Frontend.Admin.UI;

public sealed partial class ReviewerIconEditor : IDisposable
{
    [Inject] private AdminsApi Admins { get; set; } = null!;
    [Inject] private ConfirmService Confirm { get; set; } = null!;
    [Inject] private ISnackbar Snackbar { get; set; } = null!;
    [Inject] private IStringLocalizer<AppStrings> Loc { get; set; } = null!;

    [Parameter, EditorRequired] public Guid AdminId { get; set; }
    [Parameter] public Guid? IconId { get; set; }
    [Parameter] public bool CanEdit { get; set; }
    [Parameter] public EventCallback<(Guid AdminId, Guid? IconId)> OnChanged { get; set; }

    private readonly CancellationTokenSource _lifetime = new();
    private bool _editing;
    private bool _removing;

    private async Task<bool> SaveAsync(MediaSelection selection)
    {
        if (!CanEdit || _lifetime.IsCancellationRequested)
        {
            return false;
        }

        try
        {
            ReviewerIconDto icon = await Admins.SetReviewerIconAsync(AdminId, selection, _lifetime.Token);
            await OnChanged.InvokeAsync((icon.ReviewerId, icon.IconId));
            Snackbar.Add(Loc["Common_Saved"], Severity.Success);
            return true;
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
            return false;
        }
    }

    private async Task RemoveAsync()
    {
        if (!CanEdit || _removing || IconId is null)
        {
            return;
        }

        _removing = true;
        try
        {
            if (await Confirm.ConfirmDeleteAsync(Loc["AdminMgmt_ReviewerIconDeleteName"]) && !_lifetime.IsCancellationRequested)
            {
                await Admins.RemoveReviewerIconAsync(AdminId, _lifetime.Token);
                await OnChanged.InvokeAsync((AdminId, null));
                Snackbar.Add(Loc["Common_Saved"], Severity.Success);
            }
        }
        catch (ApiException ex)
        {
            Snackbar.Add(ex.Message, Severity.Error);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        finally
        {
            _removing = false;
        }
    }

    public void Dispose()
    {
        _lifetime.Cancel();
        _lifetime.Dispose();
    }
}
