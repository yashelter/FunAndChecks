using System.Security.Cryptography;
using System.Text;
using Microsoft.JSInterop;

namespace Frontend.Shared.Services;

/// <summary>
/// Клиентское хеширование пароля (PBKDF2-HMAC-SHA256, 100 000 итераций, префикс <c>FunAndChecks:v1:</c>),
/// чтобы исходный пароль не отправлялся на сервер при регистрации, входе, сбросе и смене почты.
/// </summary>
public interface IClientPasswordHasher
{
    string GenerateSalt();
    Task<string> DeriveVerifierAsync(string rawPassword, string saltBase64, CancellationToken cancellationToken = default);
}

public sealed class ClientPasswordHasher(IJSRuntime js) : IClientPasswordHasher, IAsyncDisposable
{
    private const int SaltBytes = 16;
    private const int KeyBytes = 32;
    private const int Iterations = 100_000;
    private static readonly byte[] DomainPrefix = Encoding.UTF8.GetBytes("FunAndChecks:v1:");

    private IJSObjectReference? _module;

    public string GenerateSalt() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(SaltBytes));

    public async Task<string> DeriveVerifierAsync(string rawPassword, string saltBase64, CancellationToken cancellationToken = default)
    {
        try
        {
            _module ??= await js.InvokeAsync<IJSObjectReference>("import", cancellationToken, "./_content/Frontend.Shared/auth-crypto.js");
            var derived = await _module.InvokeAsync<string?>("deriveVerifier", cancellationToken, rawPassword, saltBase64);
            if (!string.IsNullOrEmpty(derived))
                return derived;
        }
        catch (JSException)
        {
            // HTTP вне localhost отключает crypto.subtle — считаем идентичный PBKDF2 средствами .NET WASM.
        }

        return DeriveManaged(rawPassword, saltBase64);
    }

    public static string DeriveManaged(string rawPassword, string saltBase64)
    {
        var saltBytes = Convert.FromBase64String(saltBase64);
        var fullSalt = new byte[DomainPrefix.Length + saltBytes.Length];
        Buffer.BlockCopy(DomainPrefix, 0, fullSalt, 0, DomainPrefix.Length);
        Buffer.BlockCopy(saltBytes, 0, fullSalt, DomainPrefix.Length, saltBytes.Length);

        var derived = Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(rawPassword),
            fullSalt,
            Iterations,
            HashAlgorithmName.SHA256,
            KeyBytes);
        return Convert.ToBase64String(derived);
    }

    public async ValueTask DisposeAsync()
    {
        if (_module is not null)
        {
            try { await _module.DisposeAsync(); }
            catch (JSDisconnectedException) { }
        }
    }
}
