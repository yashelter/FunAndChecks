using System.Security.Claims;
using Microsoft.AspNetCore.Components.Authorization;

namespace Frontend.Shared.Services;

/// <summary>
/// Строит <see cref="AuthenticationState"/> из access-токена в localStorage.
/// Если access истёк — пытается обновить его по refresh-токену.
/// </summary>
public class JwtAuthenticationStateProvider(TokenStore tokenStore, TokenRefresher refresher) : AuthenticationStateProvider
{
    private static readonly ClaimsPrincipal Anonymous = new(new ClaimsIdentity());
    private static readonly ClaimsPrincipal Pending = new(new ClaimsIdentity());

    public static bool IsRefreshPending(ClaimsPrincipal user) => ReferenceEquals(user, Pending);

    public override async Task<AuthenticationState> GetAuthenticationStateAsync()
    {
        try
        {
            var token = await tokenStore.GetTokenAsync();
            if (string.IsNullOrEmpty(token) && string.IsNullOrEmpty(await tokenStore.GetRefreshTokenAsync()))
            {
                return new AuthenticationState(Anonymous);
            }

            if (!JwtPayloadParser.TryParse(token, out var jwt) || jwt!.ValidTo < DateTime.UtcNow)
            {
                token = await refresher.RefreshAsync();
                if (string.IsNullOrEmpty(token) || !JwtPayloadParser.TryParse(token, out jwt))
                {
                    string? refresh = await tokenStore.GetRefreshTokenAsync();
                    return new AuthenticationState(string.IsNullOrEmpty(refresh) ? Anonymous : Pending);
                }
            }

            return new AuthenticationState(new ClaimsPrincipal(CreateIdentity(jwt!.Claims)));
        }
        catch (Exception ex) when (ex is Microsoft.JSInterop.JSException or System.Text.Json.JsonException)
        {
            return new AuthenticationState(Pending);
        }
    }

    /// <summary>Сообщить Blazor, что состояние аутентификации изменилось (после входа/выхода).</summary>
    public void NotifyAuthenticationStateChanged() =>
        NotifyAuthenticationStateChanged(GetAuthenticationStateAsync());

    /// <summary>
    /// JwtPayloadParser не переименовывает короткие типы claim'ов, а сервер кладёт id пользователя в «nameid».
    /// Интерфейс ищет его как <see cref="ClaimTypes.NameIdentifier"/> — добавляем стандартный claim,
    /// иначе «я» не определяется: своя строка, место в очереди, текущий предмет.
    /// </summary>
    public static ClaimsIdentity CreateIdentity(IEnumerable<Claim> claims)
    {
        var identity = new ClaimsIdentity(claims, "jwt", ClaimsIdentity.DefaultNameClaimType, ClaimTypes.Role);
        if (identity.FindFirst(ClaimTypes.NameIdentifier) is null &&
            (identity.FindFirst("nameid") ?? identity.FindFirst("sub")) is { } id)
            identity.AddClaim(new Claim(ClaimTypes.NameIdentifier, id.Value));
        return identity;
    }
}
