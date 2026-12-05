namespace FunAndChecks.Domain.Entities;

public sealed class ReviewerIcon
{
    public Guid AdminId { get; set; }
    public Guid Id { get; set; }
    public byte[] Data { get; set; } = [];
    public string ContentType { get; set; } = string.Empty;
}
