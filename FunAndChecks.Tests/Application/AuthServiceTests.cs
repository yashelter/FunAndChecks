using FluentAssertions;
using FluentValidation;
using FunAndChecks.Application.Auth;
using FunAndChecks.Application.Common;
using FunAndChecks.Application.Common.Exceptions;
using FunAndChecks.Application.Common.Interfaces;
using FunAndChecks.Tests.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace FunAndChecks.Tests.Application;

public class AuthServiceTests : IDisposable
{
    private readonly TestDatabase _db = new();
    private readonly IIdentityService _identity = Substitute.For<IIdentityService>();
    private readonly ITokenService _token = Substitute.For<ITokenService>();
    private readonly IRefreshTokenService _refresh = Substitute.For<IRefreshTokenService>();
    private readonly IEmailSender _email = Substitute.For<IEmailSender>();
    private readonly IEmailTemplateRenderer _templates = Substitute.For<IEmailTemplateRenderer>();
    private readonly IEmailThrottle _throttle = Substitute.For<IEmailThrottle>();
    private readonly IResultsCacheService _cache = Substitute.For<IResultsCacheService>();

    public AuthServiceTests()
    {
        _templates.Render(Arg.Any<EmailTemplateKind>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<string?>())
            .Returns(call => new EmailTemplate("subject", $"body {call.ArgAt<string?>(2)}"));
        // По умолчанию троттлинг пропускает.
        _throttle.TryAcquire(Arg.Any<string>(), out Arg.Any<TimeSpan>())
            .Returns(ci => { ci[1] = TimeSpan.Zero; return true; });

        _refresh.IssueAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns("refresh-token");
    }

    private AuthService CreateSut(Infrastructure.Persistence.ApplicationDbContext ctx) =>
        new(ctx, _identity, _token, _refresh, _email, _templates, _throttle, _cache,
            new RegisterStudentRequestValidator(),
            new ResetPasswordRequestValidator(),
            NullLogger<AuthService>.Instance);

    private async Task<int> SeedGroupAsync()
    {
        await using var ctx = _db.NewContext();
        var group = ctx.Group();
        await ctx.SaveChangesAsync();
        return group.Id;
    }

    [Fact]
    public async Task RegisterStudent_Valid_CreatesProfileAndSendsConfirmation()
    {
        var groupId = await SeedGroupAsync();
        // Замокан identity — но FK требует строку аккаунта; создаём её при «создании учётки».
        _identity.CreateAccountAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<IEnumerable<string>>(), false, Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                using var c = _db.NewContext();
                Seed.AddAccount(c, ci.ArgAt<Guid>(0));
                c.SaveChanges();
                return AccountResult.Success();
            });
        _identity.GenerateEmailConfirmationCodeAsync("stud@example.com").Returns("123456");

        await using var ctx = _db.NewContext();
        var sut = CreateSut(ctx);

        var request = new RegisterStudentRequest("Ann", "Smith", "stud@example.com", "secret", groupId, true, true);
        var id = await sut.RegisterStudentAsync(request);

        (await ctx.Students.FindAsync(id)).Should().NotBeNull();
        await _email.Received(1).SendAsync("stud@example.com", Arg.Any<string>(), Arg.Is<string>(b => b.Contains("123456")), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RegisterStudent_WithoutConsent_FailsValidation()
    {
        var groupId = await SeedGroupAsync();
        await using var ctx = _db.NewContext();
        var sut = CreateSut(ctx);

        // Ни согласия на обработку ПДн, ни оферты — валидатор отклоняет.
        var request = new RegisterStudentRequest("Ann", "Smith", "stud@example.com", "secret", groupId, false, false);
        var act = () => sut.RegisterStudentAsync(request);
        await act.Should().ThrowAsync<ValidationException>();
    }

    [Fact]
    public async Task RegisterStudent_UnknownGroup_ThrowsNotFound()
    {
        await using var ctx = _db.NewContext();
        var sut = CreateSut(ctx);

        var request = new RegisterStudentRequest("Ann", "Smith", "stud@example.com", "secret", 999, true, true);
        var act = () => sut.RegisterStudentAsync(request);
        await act.Should().ThrowAsync<NotFoundException>();
    }

    [Fact]
    public async Task RegisterStudent_BlankEmail_FailsValidation()
    {
        var groupId = await SeedGroupAsync();
        await using var ctx = _db.NewContext();
        var sut = CreateSut(ctx);

        var request = new RegisterStudentRequest("Ann", "Smith", "", "secret", groupId, true, true);
        var act = () => sut.RegisterStudentAsync(request);
        await act.Should().ThrowAsync<ValidationException>();
    }

    [Fact]
    public async Task RegisterStudent_WhenAccountFails_ThrowsAndCreatesNoProfile()
    {
        var groupId = await SeedGroupAsync();
        _identity.CreateAccountAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<IEnumerable<string>>(), false, Arg.Any<CancellationToken>())
            .Returns(AccountResult.Failure(["Email already taken."]));

        await using var ctx = _db.NewContext();
        var sut = CreateSut(ctx);

        var request = new RegisterStudentRequest("Ann", "Smith", "dup@example.com", "secret", groupId, true, true);
        var act = () => sut.RegisterStudentAsync(request);
        await act.Should().ThrowAsync<ValidationException>();
        (await ctx.Students.AnyAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task RegisterStudent_ConfirmedEmailExists_ReturnsEmptyGuid_AndSendsEmail()
    {
        var groupId = await SeedGroupAsync();
        _identity.FindByEmailAsync("taken@example.com").Returns(new AccountInfo(Guid.NewGuid(), EmailConfirmed: true));

        await using var ctx = _db.NewContext();
        var sut = CreateSut(ctx);

        var request = new RegisterStudentRequest("Ann", "Smith", "taken@example.com", "secret", groupId, true, true);
        var result = await sut.RegisterStudentAsync(request);

        result.Should().Be(Guid.Empty);
        await _email.Received(1).SendAsync("taken@example.com", Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ForgotPassword_Throttled_ThrowsRateLimit()
    {
        _throttle.TryAcquire(Arg.Any<string>(), out Arg.Any<TimeSpan>())
            .Returns(ci => { ci[1] = TimeSpan.FromSeconds(30); return false; });

        await using var ctx = _db.NewContext();
        var sut = CreateSut(ctx);

        var act = () => sut.ForgotPasswordAsync(new ForgotPasswordRequest("a@b.c"));
        await act.Should().ThrowAsync<RateLimitException>();
    }

    [Fact]
    public async Task Login_Success_ReturnsAccessAndRefresh()
    {
        _identity.ValidateCredentialsAsync("a@b.c", "pwd")
            .Returns(new LoginResult(LoginStatus.Success, Guid.NewGuid()));
        _token.CreateTokenAsync(Arg.Any<Guid>()).Returns("jwt-token");

        await using var ctx = _db.NewContext();
        var sut = CreateSut(ctx);

        var response = await sut.LoginAsync(new LoginRequest("a@b.c", "pwd"));
        response.AccessToken.Should().Be("jwt-token");
        response.RefreshToken.Should().Be("refresh-token");
    }

    [Fact]
    public async Task Refresh_RotatesAndReturnsNewPair()
    {
        var userId = Guid.NewGuid();
        _refresh.RotateAsync("old-refresh", null, Arg.Any<CancellationToken>())
            .Returns(new RefreshRotation(userId, "new-refresh"));
        _token.CreateTokenAsync(userId).Returns("new-access");

        await using var ctx = _db.NewContext();
        var sut = CreateSut(ctx);

        var response = await sut.RefreshAsync(new RefreshRequest("old-refresh"));
        response.AccessToken.Should().Be("new-access");
        response.RefreshToken.Should().Be("new-refresh");
    }

    [Fact]
    public async Task Refresh_InvalidToken_Throws()
    {
        _refresh.RotateAsync(Arg.Any<string>(), null, Arg.Any<CancellationToken>()).Returns((RefreshRotation?)null);

        await using var ctx = _db.NewContext();
        var sut = CreateSut(ctx);

        var act = () => sut.RefreshAsync(new RefreshRequest("bad"));
        await act.Should().ThrowAsync<ForbiddenException>();
    }

    [Fact]
    public async Task ResetPassword_RevocationFailureRollsBackIdentityWrite()
    {
        await using var ctx = _db.NewContext();
        Guid id = Guid.NewGuid();
        _identity.FindByEmailAsync("a@b.c").Returns(new AccountInfo(id, EmailConfirmed: true));
        _identity.ResetPasswordAsync("a@b.c", "000000", "newpass").Returns(async _ =>
        {
            ctx.Group();
            await ctx.SaveChangesAsync();
            return AccountResult.Success();
        });
        _refresh.RevokeAllAsync(id, Arg.Any<CancellationToken>()).Returns(Task.FromException(new IOException()));
        Func<Task> reset = () => CreateSut(ctx).ResetPasswordAsync(new ResetPasswordRequest("a@b.c", "000000", "newpass"));
        await reset.Should().ThrowAsync<IOException>();
        await using var check = _db.NewContext();
        (await check.Groups.AnyAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task ResetPassword_RevokesAllRefreshTokens()
    {
        var userId = Guid.NewGuid();
        _identity.ResetPasswordAsync("a@b.c", "000000", "newpass").Returns(AccountResult.Success());
        _identity.FindByEmailAsync("a@b.c").Returns(new AccountInfo(userId, EmailConfirmed: true));

        await using var ctx = _db.NewContext();
        var sut = CreateSut(ctx);

        await sut.ResetPasswordAsync(new ResetPasswordRequest("a@b.c", "000000", "newpass"));

        await _refresh.Received(1).RevokeAllAsync(userId, Arg.Any<CancellationToken>());
    }

    // REV-06: reset by an email code confirms the address and must activate the student like confirmation does.
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task ResetPassword_ActivatesOnlyPreviouslyUnconfirmedStudent(bool confirmedBefore, bool expectedActive)
    {
        var groupId = await SeedGroupAsync();
        Guid studentId;
        await using (var setup = _db.NewContext())
        {
            var student = setup.Student(await setup.Groups.SingleAsync(g => g.Id == groupId));
            student.IsActive = false;
            await setup.SaveChangesAsync();
            studentId = student.Id;
        }
        _identity.FindByEmailAsync("a@b.c").Returns(
            new AccountInfo(studentId, EmailConfirmed: confirmedBefore),
            new AccountInfo(studentId, EmailConfirmed: true));
        _identity.ResetPasswordAsync("a@b.c", "000000", "newpass").Returns(AccountResult.Success());

        await using (var ctx = _db.NewContext())
            await CreateSut(ctx).ResetPasswordAsync(new ResetPasswordRequest("a@b.c", "000000", "newpass"));

        await using var check = _db.NewContext();
        (await check.Students.SingleAsync(s => s.Id == studentId)).IsActive.Should().Be(expectedActive);
    }

    [Theory]
    [InlineData(LoginStatus.EmailNotConfirmed, "auth.email_not_confirmed")]
    [InlineData(LoginStatus.LockedOut, "auth.account_locked")]
    [InlineData(LoginStatus.InvalidCredentials, "auth.invalid_credentials")]
    public async Task Login_Failure_ThrowsCodedForbidden(LoginStatus status, string expectedCode)
    {
        _identity.ValidateCredentialsAsync(Arg.Any<string>(), Arg.Any<string>())
            .Returns(new LoginResult(status, null));

        await using var ctx = _db.NewContext();
        var sut = CreateSut(ctx);

        var act = () => sut.LoginAsync(new LoginRequest("a@b.c", "pwd"));
        var thrown = await act.Should().ThrowAsync<ForbiddenException>();
        thrown.Which.Code.Should().Be(expectedCode);
    }

    [Fact]
    public async Task ForgotPassword_UnknownEmail_DoesNotSend()
    {
        _identity.GeneratePasswordResetCodeAsync("ghost@example.com").Returns((string?)null);

        await using var ctx = _db.NewContext();
        var sut = CreateSut(ctx);

        await sut.ForgotPasswordAsync(new ForgotPasswordRequest("ghost@example.com"));
        await _email.DidNotReceive().SendAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ResetPassword_InvalidCode_Throws()
    {
        _identity.ResetPasswordAsync("a@b.c", "000000", "newpass")
            .Returns(AccountResult.Failure(["Invalid or expired reset code."]));

        await using var ctx = _db.NewContext();
        var sut = CreateSut(ctx);

        var act = () => sut.ResetPasswordAsync(new ResetPasswordRequest("a@b.c", "000000", "newpass"));
        await act.Should().ThrowAsync<ForbiddenException>();
    }

    public void Dispose() => _db.Dispose();
}
