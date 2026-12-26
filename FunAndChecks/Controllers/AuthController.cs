using FunAndChecks.Application.Auth;
using FunAndChecks.Common;
using FunAndChecks.Monitoring;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using System.Security.Claims;

namespace FunAndChecks.Controllers;

[ApiController]
[Route("api/auth")]
[EnableRateLimiting(RateLimitPolicies.Auth)]
public class AuthController(IAuthService authService) : ControllerBase
{
    /// <summary>Регистрация студента. На указанную почту отправляется код подтверждения.</summary>
    [HttpPost("register")]
    [ProducesResponseType(StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> Register(RegisterStudentRequest request, CancellationToken cancellationToken)
    {
        await authService.RegisterStudentAsync(request, cancellationToken);
        // A neutral body avoids disclosing whether this address already had an account.
        return StatusCode(StatusCodes.Status201Created);
    }

    /// <summary>Подтверждение почты по коду из письма.</summary>
    [HttpPost("confirm-email")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> ConfirmEmail(ConfirmEmailRequest request, CancellationToken cancellationToken)
    {
        await authService.ConfirmEmailAsync(request, cancellationToken);
        return NoContent();
    }

    /// <summary>Повторно отправить код подтверждения почты.</summary>
    [HttpPost("resend-confirmation")]
    [ProducesResponseType(StatusCodes.Status202Accepted)]
    public async Task<IActionResult> ResendConfirmation(ResendConfirmationRequest request, CancellationToken cancellationToken)
    {
        await authService.ResendConfirmationAsync(request, cancellationToken);
        return Accepted();
    }

    /// <summary>Схема проверки пароля (v0/v1 и соль) перед входом.</summary>
    [HttpPost("login-scheme")]
    [ProducesResponseType(typeof(LoginSchemeResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<LoginSchemeResponse>> LoginScheme(LoginSchemeRequest request, CancellationToken cancellationToken) =>
        Ok(await authService.GetLoginSchemeAsync(request, cancellationToken));

    /// <summary>
    /// Тестовый расчёт клиентского PBKDF2-хеша (v1) по паролю для Swagger/Scalar.
    /// </summary>
    /// <remarks>
    /// ВНИМАНИЕ: эта ручка предназначена ТОЛЬКО для ручного тестирования API в Swagger/Scalar и сверки сторонних клиентов.
    /// Боевые клиенты НЕ должны отправлять исходный пароль на сервер — они обязаны вычислять хеш локально по следующему алгоритму:
    ///
    /// 1. Подготовка соли (`16` байт):
    ///    - Для `register`, `reset-password` и смены пароля сгенерируйте криптостойкие случайные `16` байт и закодируйте их в Base64 — это `clientSalt` (именно её передавайте в поле `clientSalt`).
    ///    - Для `login` сначала вызовите `POST /api/auth/login-scheme` с `email` и декодируйте полученную Base64-строку `salt` (16 байт).
    /// 2. Доменная соль: соедините UTF-8 байты префикса `"FunAndChecks:v1:"` и `16` байт `salt`:
    ///    `fullSalt = UTF8("FunAndChecks:v1:") || Base64Decode(salt)`
    /// 3. Деривация ключа:
    ///    `key = PBKDF2-HMAC-SHA256(passwordBytes = UTF8(rawPassword), salt = fullSalt, iterations = 100000, dkLen = 32)`
    /// 4. Кодирование:
    ///    `verifier = Base64Encode(key)` (строка длиной 44 символа).
    /// 5. Отправка:
    ///    - Если `login-scheme` вернул `version = 1`: отправьте в `POST /api/auth/login` только `password = verifier`.
    ///    - Если `login-scheme` вернул `version = 0` (legacy-аккаунт): отправьте `password = rawPassword`, `migratedPassword = verifier`, `migratedSalt = salt` — сервер однократно переведёт учётку на `v1`.
    ///
    /// Пример на JavaScript (WebCrypto):
    /// ```js
    /// const enc = new TextEncoder();
    /// const saltBytes = Uint8Array.from(atob(saltBase64), c => c.charCodeAt(0));
    /// const prefix = enc.encode("FunAndChecks:v1:");
    /// const fullSalt = new Uint8Array(prefix.length + saltBytes.length);
    /// fullSalt.set(prefix, 0);
    /// fullSalt.set(saltBytes, prefix.length);
    /// const baseKey = await crypto.subtle.importKey("raw", enc.encode(password), "PBKDF2", false, ["deriveBits"]);
    /// const bits = await crypto.subtle.deriveBits({ name: "PBKDF2", hash: "SHA-256", salt: fullSalt, iterations: 100000 }, baseKey, 256);
    /// const verifier = btoa(String.fromCharCode(...new Uint8Array(bits)));
    /// ```
    /// </remarks>
    [HttpPost("derive-verifier")]
    [ProducesResponseType(typeof(DerivePasswordVerifierResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public ActionResult<DerivePasswordVerifierResponse> DeriveVerifier(DerivePasswordVerifierRequest request) =>
        Ok(authService.DeriveVerifier(request));

    /// <summary>Вход по email и паролю. Требует подтверждённую почту.</summary>
    [HttpPost("login")]
    [ProducesResponseType(typeof(AuthResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<AuthResponse>> Login(LoginRequest request, CancellationToken cancellationToken) =>
        Ok(await authService.LoginAsync(request, cancellationToken));

    /// <summary>Обновить access-токен по refresh-токену (с ротацией refresh).</summary>
    [HttpPost("refresh")]
    [EnableRateLimiting(RateLimitPolicies.Refresh)]
    [ProducesResponseType(typeof(AuthResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<AuthResponse>> Refresh(RefreshRequest request, CancellationToken cancellationToken) =>
        Ok(await authService.RefreshAsync(request, cancellationToken));

    /// <summary>Выход: отзывает refresh-токен.</summary>
    [HttpPost("logout")]
    [DisableRateLimiting]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> Logout(RefreshRequest request, CancellationToken cancellationToken)
    {
        // The cookie is scoped to /metrics, so it is not sent to this API path.
        // Signing out still expires that exact cookie in the browser.
        await HttpContext.SignOutAsync(MonitoringAuthentication.Scheme);
        await authService.LogoutAsync(request, cancellationToken);
        return NoContent();
    }

    /// <summary>Запросить код для сброса пароля (отправляется на почту).</summary>
    [HttpPost("forgot-password")]
    [ProducesResponseType(StatusCodes.Status202Accepted)]
    public async Task<IActionResult> ForgotPassword(ForgotPasswordRequest request, CancellationToken cancellationToken)
    {
        await authService.ForgotPasswordAsync(request, cancellationToken);
        return Accepted();
    }

    /// <summary>Сбросить пароль по коду из письма.</summary>
    [HttpPost("reset-password")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> ResetPassword(ResetPasswordRequest request, CancellationToken cancellationToken)
    {
        await authService.ResetPasswordAsync(request, cancellationToken);
        return NoContent();
    }

    /// <summary>Получить статус согласия с политикой конфиденциальности и Пользовательским соглашением текущего пользователя.</summary>
    [HttpGet("privacy-policy-status")]
    // Только для вошедших: перебирать нечего, а общий лимит входа по IP задевал бы аудиторию за одним NAT.
    [DisableRateLimiting]
    [Authorize]
    [ProducesResponseType(typeof(PrivacyPolicyStatusDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<ActionResult<PrivacyPolicyStatusDto>> GetPrivacyPolicyStatus(CancellationToken cancellationToken)
    {
        var userId = GetCurrentUserId();
        var status = await authService.GetPrivacyPolicyStatusAsync(userId, cancellationToken);
        return Ok(status);
    }

    /// <summary>Принять политику конфиденциальности и/или Пользовательское соглашение от имени текущего пользователя.</summary>
    [HttpPost("accept-privacy-policy")]
    // Только для вошедших: перебирать нечего, а общий лимит входа по IP задевал бы аудиторию за одним NAT.
    [DisableRateLimiting]
    [Authorize]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> AcceptPrivacyPolicy(AcceptLegalRequest request, CancellationToken cancellationToken)
    {
        var userId = GetCurrentUserId();
        await authService.AcceptLegalAsync(userId, request, cancellationToken);
        return NoContent();
    }

    private Guid GetCurrentUserId()
    {
        var userIdClaim = User.FindFirst(ClaimTypes.NameIdentifier)?.Value
            ?? User.FindFirst("sub")?.Value;
        return Guid.Parse(userIdClaim!);
    }
}
