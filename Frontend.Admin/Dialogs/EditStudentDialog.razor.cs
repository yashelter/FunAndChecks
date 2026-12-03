using Frontend.Shared.Api;
using Frontend.Shared.Components;
using Frontend.Shared.Models;
using Frontend.Shared.Resources;
using Frontend.Shared.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Localization;
using MudBlazor;

namespace Frontend.Admin.Dialogs;

public partial class EditStudentDialog : ComponentBase, IDisposable
{
    [CascadingParameter] IMudDialogInstance MudDialog { get; set; } = null!;
    [Inject] IStringLocalizer<AppStrings> Loc { get; set; } = null!;
    [Inject] ISnackbar Snackbar { get; set; } = null!;
    [Inject] UnsavedChangesTracker Dirty { get; set; } = null!;
    [Inject] IClientPasswordHasher Hasher { get; set; } = null!;
    [Parameter] public Guid StudentId { get; set; }
    [Parameter] public StudentDetailsDto CurrentDetails { get; set; } = null!;

    private ServerValidator _serverValidator = null!;
    private EditStudentModel _model = new();
    private bool _busy;
    private List<GroupDto> _groups = new();
    private string? _loadError;
    private UnsavedChangesTracker.Registration _edits = null!;

    protected override async Task OnInitializedAsync()
    {
        _edits = Dirty.Register();
        _model.FirstName = CurrentDetails.FirstName;
        _model.LastName = CurrentDetails.LastName;
        _model.Email = CurrentDetails.Email ?? "";
        _model.GroupId = CurrentDetails.GroupId;

        try
        {
            _groups = await Groups.GetAllAsync();
        }
        catch (ApiException ex)
        {
            _loadError = ex.Message;
        }
    }

    private string? ValidatePassword(string? value) =>
        !string.IsNullOrEmpty(value) && value.Length < 6 ? Loc["AdminMgmt_PasswordTooShort", 6].Value : null;

    private async Task SubmitAsync()
    {
        _serverValidator.ClearErrors();
        if (!string.IsNullOrEmpty(_model.NewPassword) && _model.NewPassword.Length < 6)
        {
            _serverValidator.DisplayErrors(new() { [nameof(EditStudentModel.NewPassword)] = [Loc["AdminMgmt_PasswordTooShort", 6].Value] });
            return;
        }
        _busy = true;

        try
        {
            string? newPassword = null;
            string? clientSalt = null;
            if (!string.IsNullOrEmpty(_model.NewPassword))
            {
                clientSalt = Hasher.GenerateSalt();
                newPassword = await Hasher.DeriveVerifierAsync(_model.NewPassword, clientSalt);
            }
            var request = new UpdateStudentAccountRequest(
                _model.FirstName,
                _model.LastName,
                _model.GroupId,
                _model.Email,
                newPassword,
                clientSalt
            );

            await Students.UpdateAccountAsync(StudentId, request);
            _edits.MarkClean();
            MudDialog.Close(DialogResult.Ok(true));
        }
        catch (ApiException ex)
        {
            if (ex.ValidationErrors.Count > 0)
                _serverValidator.DisplayErrors(ex.ValidationErrors);
            else
                Snackbar.Add(ex.Message, Severity.Error);
        }
        finally
        {
            _busy = false;
        }
    }

    private void Cancel()
    {
        _edits.MarkClean();
        MudDialog.Cancel();
    }

    public void Dispose() => _edits?.Dispose();

    private class EditStudentModel
    {
        public string FirstName { get; set; } = "";
        public string LastName { get; set; } = "";
        public string Email { get; set; } = "";
        public string? NewPassword { get; set; }
        public int? GroupId { get; set; }
    }
}
