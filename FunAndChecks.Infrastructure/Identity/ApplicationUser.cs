using Microsoft.AspNetCore.Identity;

namespace FunAndChecks.Infrastructure.Identity;

/// <summary>
/// Учётная запись (логин, email, пароль, роли). Только аутентификация —
/// доменные данные лежат в профилях Student/Admin с тем же Id.
/// </summary>
public class ApplicationUser : IdentityUser<Guid>
{
    public string PreferredCulture { get; set; } = "en-US";

    /// <summary>0 — legacy исходный пароль на сервере, 1 — клиентский PBKDF2-SHA256 pre-hash.</summary>
    public int PasswordVersion { get; set; }

    /// <summary>Соль клиента (16 байт в Base64) для версии 1; не зависит от email.</summary>
    public string? ClientSalt { get; set; }
}
