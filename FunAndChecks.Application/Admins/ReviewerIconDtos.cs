using FunAndChecks.Application.Profiles;

namespace FunAndChecks.Application.Admins;

public sealed record ReviewerIconDto(Guid ReviewerId, Guid IconId);

public sealed record SetReviewerIconRequest(Guid MediaSessionId, MediaRenderRequest? Media);
