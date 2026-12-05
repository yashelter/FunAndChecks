using Frontend.Shared.Models;
using Frontend.Shared.Resources;
using Frontend.Shared.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Localization;
using MudBlazor;

namespace Frontend.Shared.Pages;

public partial class ResetPassword
{
    [Inject] private AuthService Auth { get; set; } = null!;
    [Inject] private NavigationManager Nav { get; set; } = null!;
    [Inject] private IStringLocalizer<AppStrings> Loc { get; set; } = null!;

    [Parameter, SupplyParameterFromQuery(Name = "email")]
    public string? EmailFromQuery { get; set; }

    private MudForm _form = null!;
    private string _email = string.Empty;
    private string _code = string.Empty;
    private string _newPassword = string.Empty;
    private string? _error;
    private string? _info;
    private bool _busy, _showPassword;

    private string? ValidatePassword(string value) =>
        !string.IsNullOrEmpty(value) && value.Length < 6 ? Loc["AdminMgmt_PasswordTooShort", 6].Value : null;

    protected override void OnInitialized()
    {
        _email = EmailFromQuery ?? string.Empty;
        EmailCodeLink.Fill(Nav, ref _email, ref _code);
    }

    protected override void OnAfterRender(bool firstRender)
    {
        if (firstRender)
        {
            EmailCodeLink.Clear(Nav);
        }
    }

    private async Task SubmitAsync()
    {
        if (_busy) return; // защита от двойного Enter/клика, пока идёт запрос

        _busy = true;
        try
        {
            await _form.ValidateAsync();
            if (!_form.IsValid)
                return;

            _error = null;
            _info = null;
            var result = await Auth.ResetPasswordAsync(new ResetPasswordRequest(_email.Trim(), _code.Trim(), _newPassword));
            if (!result.Success)
            {
                _error = result.Error;
                return;
            }

            Nav.NavigateTo("/login");
        }
        finally
        {
            _busy = false;
        }
    }

    private async Task ResendAsync()
    {
        if (_busy) return; // повторная отправка не должна совмещаться со сбросом

        _busy = true;
        try
        {
            _error = null;
            _info = null;

            if (string.IsNullOrWhiteSpace(_email))
            {
                _error = Loc["ResetPassword_ResendNoEmail"];
                return;
            }

            var result = await Auth.ForgotPasswordAsync(_email.Trim());
            if (!result.Success)
            {
                _error = result.Error;
                return;
            }

            _info = Loc["ResetPassword_ResendSuccess"];
        }
        finally
        {
            _busy = false;
        }
    }
}
