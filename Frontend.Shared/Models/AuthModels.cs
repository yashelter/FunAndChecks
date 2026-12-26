namespace Frontend.Shared.Models;

public record RegisterStudentRequest(
    string FirstName,
    string LastName,
    string Email,
    string Password,
    int GroupId,
    bool AcceptedPrivacyPolicy,
    bool AcceptedTerms,
    string? ClientSalt = null);

public record LoginSchemeRequest(string Email);

public record LoginSchemeResponse(int Version, string Salt);

public record LoginRequest(
    string Email,
    string Password,
    string? MigratedPassword = null,
    string? MigratedSalt = null);

public record AuthResponse(string AccessToken, string RefreshToken);

public record RefreshRequest(string RefreshToken, string? RetrySecret = null);

public record ConfirmEmailRequest(string Email, string Code);

public record ResendConfirmationRequest(string Email);

public record ForgotPasswordRequest(string Email);

public record ResetPasswordRequest(string Email, string Code, string NewPassword, string? ClientSalt = null);

public record PrivacyPolicyStatus(bool Accepted, DateTime? AcceptedAt, bool TermsAccepted, DateTime? TermsAcceptedAt);

public record AcceptLegalRequest(bool AcceptedPrivacyPolicy, bool AcceptedTerms);
