using FluentValidation;

namespace FunAndChecks.Application.Notifications;

public record PushConfigDto(bool Enabled, string? PublicKey);

public record PushSubscribeRequest(string Endpoint, string P256dh, string Auth);

public record PushUnsubscribeRequest(string Endpoint);

public class PushSubscribeRequestValidator : AbstractValidator<PushSubscribeRequest>
{
    public PushSubscribeRequestValidator()
    {
        RuleFor(r => r.Endpoint)
            .Cascade(CascadeMode.Stop)
            .NotEmpty()
            .WithErrorCode("push.invalid_endpoint")
            .WithMessage("Push subscription endpoint is required.")
            .MaximumLength(2048)
            .WithErrorCode("push.invalid_endpoint")
            .WithMessage("Push subscription endpoint is too long.")
            .Must(IsHttpsUrl)
            .WithErrorCode("push.invalid_endpoint")
            .WithMessage("Push subscription endpoint must be a valid HTTPS URL.");

        RuleFor(r => r.P256dh)
            .Cascade(CascadeMode.Stop)
            .NotEmpty()
            .WithErrorCode("push.invalid_keys")
            .WithMessage("Push subscription p256dh key is required.")
            .Must(v => !string.IsNullOrWhiteSpace(v) && v.Trim().Length <= 512)
            .WithErrorCode("push.invalid_keys")
            .WithMessage("Push subscription p256dh key is invalid.");

        RuleFor(r => r.Auth)
            .Cascade(CascadeMode.Stop)
            .NotEmpty()
            .WithErrorCode("push.invalid_keys")
            .WithMessage("Push subscription auth key is required.")
            .Must(v => !string.IsNullOrWhiteSpace(v) && v.Trim().Length <= 512)
            .WithErrorCode("push.invalid_keys")
            .WithMessage("Push subscription auth key is invalid.");
    }

    private static bool IsHttpsUrl(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        return Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri)
            && uri.Scheme == Uri.UriSchemeHttps
            && !string.IsNullOrWhiteSpace(uri.Host);
    }
}
