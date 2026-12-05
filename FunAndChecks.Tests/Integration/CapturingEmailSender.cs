using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using FunAndChecks.Application.Common.Exceptions;
using FunAndChecks.Application.Common.Interfaces;

namespace FunAndChecks.Tests.Integration;

/// <summary>Перехватывает письма и достаёт из них GUID-код для проверок флоу.</summary>
public class CapturingEmailSender : IEmailSender
{
    public record SentEmail(string To, string Subject, string Body);

    private readonly ConcurrentQueue<SentEmail> _sent = new();

    public IReadOnlyCollection<SentEmail> Sent => _sent.ToArray();

    /// <summary>Адреса, которые «почтовый сервер» отвергает навсегда (как nullMX-домен).</summary>
    public ConcurrentDictionary<string, bool> RejectedRecipients { get; } = new(StringComparer.OrdinalIgnoreCase);

    public Task SendAsync(string to, string subject, string htmlBody, CancellationToken cancellationToken = default)
    {
        if (RejectedRecipients.ContainsKey(to))
            throw new EmailDeliveryException("The mail server does not accept email for this address.");

        _sent.Enqueue(new SentEmail(to, subject, htmlBody));
        return Task.CompletedTask;
    }

    public string? LastCodeFor(string email)
    {
        var last = _sent.LastOrDefault(e => e.To == email);
        if (last == null)
            return null;

        var match = Regex.Match(last.Body, @"\b([0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12})\b");
        return match.Success ? match.Groups[1].Value : null;
    }
}
