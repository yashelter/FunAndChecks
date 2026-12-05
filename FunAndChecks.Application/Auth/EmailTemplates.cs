using System.Globalization;
using System.Resources;
using System.Net;
using Microsoft.Extensions.Configuration;

namespace FunAndChecks.Application.Auth;

public enum EmailTemplateKind { Confirmation, PasswordReset, ExistingAccount, EmailChange, EmailChanged }

public sealed record EmailTemplate(string Subject, string HtmlBody);

public interface IEmailTemplateRenderer
{
    EmailTemplate Render(EmailTemplateKind kind, string culture, string? code = null, string? recipientEmail = null);
}

internal sealed class EmailTemplateRenderer(IConfiguration? configuration = null) : IEmailTemplateRenderer
{
    private static readonly ResourceManager Resources = new(
        "FunAndChecks.Application.Auth.EmailTemplateResources", typeof(EmailTemplateRenderer).Assembly);

    public EmailTemplate Render(EmailTemplateKind kind, string culture, string? code = null, string? recipientEmail = null)
    {
        CultureInfo selected = culture == "ru-RU" ? CultureInfo.GetCultureInfo("ru-RU") : CultureInfo.GetCultureInfo("en-US");
        string prefix = kind switch
        {
            EmailTemplateKind.Confirmation => "Confirmation",
            EmailTemplateKind.PasswordReset => "PasswordReset",
            EmailTemplateKind.ExistingAccount => "ExistingAccount",
            EmailTemplateKind.EmailChange => "EmailChange",
            EmailTemplateKind.EmailChanged => "EmailChanged",
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };
        string subject = Resources.GetString($"{prefix}Subject", selected)
                      ?? throw new InvalidOperationException($"Missing email resource {prefix}Subject.");
        string body = Resources.GetString($"{prefix}Body", selected)
                   ?? throw new InvalidOperationException($"Missing email resource {prefix}Body.");
        string? route = kind switch
        {
            EmailTemplateKind.Confirmation => CONFIRM_ROUTE,
            EmailTemplateKind.PasswordReset => RESET_ROUTE,
            _ => null,
        };

        if (route is null || code is null)
        {
            return new EmailTemplate(subject, code is null ? body : string.Format(selected, body, code));
        }

        string action = string.Empty;
        if (recipientEmail is not null &&
            Uri.TryCreate(configuration?[PUBLIC_URL_KEY], UriKind.Absolute, out Uri? origin) &&
            (origin.Scheme == Uri.UriSchemeHttps || (origin.IsLoopback && origin.Scheme == Uri.UriSchemeHttp)))
        {
            string target = new Uri(origin, route).AbsoluteUri;
            string href = WebUtility.HtmlEncode($"{target}#code={Uri.EscapeDataString(code)}&email={Uri.EscapeDataString(recipientEmail)}");
            string label = Resources.GetString($"{prefix}Action", selected)!;
            string hint = Resources.GetString($"{prefix}Hint", selected)!;
            action = $"""
                <p style="margin:0 0 8px"><a href="{href}" style="display:inline-block;background:#174887;color:#ffffff;padding:12px 16px;border-radius:8px;text-decoration:none;font-weight:bold">{label}</a></p>
                <p style="margin:0 0 16px;color:#535e72">{hint}</p>
                """;
        }

        string title = Resources.GetString($"{prefix}Title", selected)!;
        string content = string.Format(selected, body, WebUtility.HtmlEncode(code));
        string styledBody = $"""
            <table role="presentation" width="100%" cellspacing="0" cellpadding="0" style="background:#edf5ff;font-family:Arial,sans-serif;color:#181f31">
                <tr><td align="center" style="padding:16px">
                    <table role="presentation" width="100%" cellspacing="0" cellpadding="0" style="max-width:480px;background:#ffffff">
                        <tr><td bgcolor="#193763" style="padding:20px;color:#ffffff">
                            <strong>FunAndChecks</strong>
                            <h1 style="font-size:24px;margin:8px 0 0">{title}</h1>
                        </td></tr>
                        <tr><td style="padding:20px">{action}{content}</td></tr>
                    </table>
                </td></tr>
            </table>
            """;
        return new EmailTemplate(subject, styledBody);
    }

    private const string PUBLIC_URL_KEY = "Email:PublicUrl";
    private const string CONFIRM_ROUTE = "/confirm-email";
    private const string RESET_ROUTE = "/reset-password";
}
