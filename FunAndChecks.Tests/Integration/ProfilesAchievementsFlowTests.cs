using System.Net;
using FunAndChecks.Application.Admins;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using ClosedXML.Excel;
using FluentAssertions;
using FunAndChecks.Application.Common.Exceptions;
using FunAndChecks.Application.Common.Interfaces;
using FunAndChecks.Application.Profiles;
using FunAndChecks.Application.Queues;
using FunAndChecks.Application.Results;
using FunAndChecks.Domain.Constants;
using FunAndChecks.Domain.Entities;
using FunAndChecks.Domain.Enums;
using FunAndChecks.Infrastructure.Identity;
using FunAndChecks.Infrastructure.Persistence;
using FunAndChecks.Tests.Common;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace FunAndChecks.Tests.Integration;

[Collection("Integration")]
public class ProfilesAchievementsFlowTests : IDisposable
{
    private readonly ProfileFactory _factory = new();

    [Fact]
    public async Task ReviewerIcon_IsManagedBySuperAdmin_AndKeepsTheExportLetter()
    {
        const string MANIFEST_URL = "/api/results/reviewer-icons";
        const string TASK_NAME = "Reviewer icon task";
        ProfileSeed seed = await SeedAsync();
        using IServiceScope scope = _factory.Services.CreateScope();
        ApplicationDbContext db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        Subject subject = db.Subject();
        Group group = await db.Groups.SingleAsync();
        await db.SaveChangesAsync();
        db.LinkGroupSubject(group, subject);
        CourseTask task = db.Task(subject, name: TASK_NAME);
        await db.SaveChangesAsync();
        db.Submissions.Add(new Submission
        {
            StudentId = seed.StudentId,
            TaskId = task.Id,
            AdminId = seed.AdminId,
            Status = SubmissionStatus.Rejected,
            SubmittedAt = DateTime.UtcNow
        });
        await db.SaveChangesAsync();

        string resultsUrl = $"/api/results/subjects/{subject.Id}";
        string editUrl = $"/api/admins/{seed.AdminId}/reviewer-icon";
        using HttpClient anonymous = _factory.CreateClient();
        using HttpClient ordinaryAdmin = Client(seed.AdminToken);
        using HttpClient student = Client(seed.StudentToken);
        using HttpClient superAdmin = Client(seed.SuperToken);

        using HttpResponseMessage anonymousManifest = await anonymous.GetAsync(MANIFEST_URL);
        anonymousManifest.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        Guid sessionId = _factory.Media.AddSession(seed.SuperId);
        SetReviewerIconRequest request = new(sessionId, new MediaRenderRequest(0, 0, 1, 1, 0, 0, 0, "Animated"));
        using HttpResponseMessage adminEdit = await ordinaryAdmin.PutAsJsonAsync(editUrl, request);
        adminEdit.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        using HttpResponseMessage studentDelete = await student.DeleteAsync(editUrl);
        studentDelete.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        SubjectResultsDto? table = await student.GetFromJsonAsync<SubjectResultsDto>(resultsUrl);
        ResultCellDto cell = table!.UserResults.Single(row => row.StudentId == seed.StudentId).Results[task.Id];
        cell.ReviewerId.Should().Be(seed.AdminId);
        cell.DisplayValue.Should().Be("A");
        SubjectResultsDto? publicTable = await anonymous.GetFromJsonAsync<SubjectResultsDto>(resultsUrl);
        ResultCellDto publicCell = publicTable!.UserResults.Single(row => row.StudentId == seed.StudentId).Results[task.Id];
        publicCell.ReviewerId.Should().BeNull();
        publicCell.DisplayValue.Should().Be(cell.DisplayValue);

        using HttpResponseMessage save = await superAdmin.PutAsJsonAsync(editUrl, request);
        save.StatusCode.Should().Be(HttpStatusCode.OK);
        ReviewerIconDto icon = (await save.Content.ReadFromJsonAsync<ReviewerIconDto>())!;
        icon.ReviewerId.Should().Be(seed.AdminId);
        _factory.Media.LastRender.Should().Be(("Still", 256, 256));
        (await ordinaryAdmin.GetFromJsonAsync<List<ReviewerIconDto>>(MANIFEST_URL)).Should().ContainSingle().Which.Should().Be(icon);
        (await student.GetFromJsonAsync<List<ReviewerIconDto>>(MANIFEST_URL)).Should().ContainSingle().Which.Should().Be(icon);
        (await superAdmin.GetFromJsonAsync<List<AdminDetailsDto>>("/api/admins/details"))!
            .Single(admin => admin.Id == seed.AdminId).ReviewerIconId.Should().Be(icon.IconId);
        using HttpResponseMessage file = await anonymous.GetAsync($"{MANIFEST_URL}/{icon.IconId}");
        file.Content.Headers.ContentType!.MediaType.Should().Be("image/webp");
        (await file.Content.ReadAsByteArrayAsync()).Should().Equal(1, 2, 3);

        using MemoryStream spreadsheet = new(await ordinaryAdmin.GetByteArrayAsync($"{resultsUrl}/export"));
        using XLWorkbook workbook = new(spreadsheet);
        IXLWorksheet sheet = workbook.Worksheet(1);
        int taskColumn = sheet.Row(1).CellsUsed().Single(header => header.GetString() == TASK_NAME).Address.ColumnNumber;
        sheet.Column(taskColumn).CellsUsed().Skip(1).Should().ContainSingle(exported => exported.GetString() == "A");

        Guid replacementSession = _factory.Media.AddSession(seed.SuperId);
        using HttpResponseMessage replacement = await superAdmin.PutAsJsonAsync(editUrl, request with { MediaSessionId = replacementSession });
        replacement.StatusCode.Should().Be(HttpStatusCode.OK);
        ReviewerIconDto newIcon = (await replacement.Content.ReadFromJsonAsync<ReviewerIconDto>())!;
        newIcon.IconId.Should().NotBe(icon.IconId);
        using HttpResponseMessage failedReplacement = await superAdmin.PutAsJsonAsync(editUrl, request);
        failedReplacement.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await student.GetFromJsonAsync<List<ReviewerIconDto>>(MANIFEST_URL)).Should().ContainSingle().Which.Should().Be(newIcon);

        using HttpResponseMessage remove = await superAdmin.DeleteAsync(editUrl);
        remove.StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await student.GetFromJsonAsync<List<ReviewerIconDto>>(MANIFEST_URL)).Should().BeEmpty();
        using HttpResponseMessage removedFile = await anonymous.GetAsync($"{MANIFEST_URL}/{newIcon.IconId}");
        removedFile.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task ProfilesAndMedia_RequireLogin_AndNeverExposeEmail()
    {
        var seed = await SeedAsync();
        using var anonymous = _factory.CreateClient();
        foreach (var url in new[] { "/api/me/profile", $"/api/profiles/{seed.StudentId}", "/api/achievements", $"/api/media/{Guid.NewGuid()}" })
            (await anonymous.GetAsync(url)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        using var student = Client(seed.StudentToken);
        var response = await student.GetAsync($"/api/profiles/{seed.AdminId}");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var profile = (await response.Content.ReadFromJsonAsync<UserProfileDto>())!;
        profile.IsAdmin.Should().BeTrue();
        profile.UserId.Should().Be(seed.AdminId);
        (await response.Content.ReadAsStringAsync()).Should().NotContain("email");
        (await student.GetAsync($"/api/profiles/{Guid.NewGuid()}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await student.GetAsync($"/api/profiles/{seed.PendingId}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task OwnProfile_ValidatesLinksAndActiveAward_WithoutChangingAcademicIdentity()
    {
        var seed = await SeedAsync();
        using var student = Client(seed.StudentToken);
        var request = new UpdateProfileRequest(" <b>Люблю C#</b> ", "https://github.com/student", "https://portfolio.example/work");
        var updated = await student.PutAsJsonAsync("/api/me/profile", request);
        updated.StatusCode.Should().Be(HttpStatusCode.OK);
        var profile = (await updated.Content.ReadFromJsonAsync<UserProfileDto>())!;
        profile.AboutMe.Should().Be("<b>Люблю C#</b>");
        profile.FullName.Should().Be("Орлова Екатерина");
        profile.GroupName.Should().Be("Hidden group");
        (await student.PutAsJsonAsync("/api/me/profile", request with { PortfolioUrl = "javascript:alert(1)" })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await student.PutAsJsonAsync("/api/me/profile", request with { GitHubUrl = "https://github.com.evil.example/student" })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await student.PutAsJsonAsync("/api/me/profile/active-award", new SetActiveAwardRequest(999))).StatusCode.Should().Be(HttpStatusCode.Conflict);
        using var scope = _factory.Services.CreateScope();
        var original = await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().Students.SingleAsync(s => s.Id == seed.StudentId);
        original.Color.Should().Be("#aabbcc");
        original.FirstName.Should().Be("Екатерина");
        original.LastName.Should().Be("Орлова");
    }

    [Fact]
    public async Task DefinitionManagement_RequiresCurrentSuperRole_EvenWithOldToken()
    {
        var seed = await SeedAsync();
        using var super = Client(seed.SuperToken);
        using var admin = Client(seed.AdminToken);
        using var student = Client(seed.StudentToken);
        var request = new UpsertAchievementRequest("First achievement", "Description");
        (await student.PostAsJsonAsync("/api/admin/achievements", request)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await admin.PostAsJsonAsync("/api/admin/achievements", request)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        var definition = await CreateAsync(super, "First achievement");
        (await admin.PutAsJsonAsync($"/api/admin/achievements/{definition.Id}", request)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        using (var scope = _factory.Services.CreateScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            await users.RemoveFromRoleAsync((await users.FindByIdAsync(seed.SuperId.ToString()))!, Roles.SuperAdmin);
        }
        (await super.PostAsJsonAsync("/api/admin/achievements", request)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await super.PutAsJsonAsync($"/api/admin/achievements/{definition.Id}/archive", new ArchiveAchievementRequest(true)))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task AdminCanGrantAcrossRestrictions_DirectoryDeduplicatesAndPaginates()
    {
        var seed = await SeedAsync();
        using var super = Client(seed.SuperToken);
        using var admin = Client(seed.AdminToken);
        using var student = Client(seed.StudentToken);
        var definition = await CreateAsync(super);
        (await student.GetAsync("/api/admin/achievement-recipients")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        foreach (var query in new[] { "орлова", "ОРЛОВА", "ЕКАТЕРИНА ОРЛОВА", "Орлова Екатерина" })
        {
            var page = (await admin.GetFromJsonAsync<AchievementRecipientAccountPageDto>(
                $"/api/admin/achievement-recipients?query={Uri.EscapeDataString(query)}"))!;
            page.TotalCount.Should().Be(1);
            page.Items.Should().ContainSingle().Which.UserId.Should().Be(seed.StudentId);
        }
        var all = (await admin.GetFromJsonAsync<AchievementRecipientAccountPageDto>("/api/admin/achievement-recipients?pageSize=100"))!;
        all.Items.Should().HaveCount(4);
        all.Items.Should().NotContain(p => p.UserId == seed.PendingId);
        all.Items.Should().ContainSingle(p => p.UserId == seed.AdminId && p.IsAdmin);
        var first = (await admin.GetFromJsonAsync<AchievementRecipientAccountPageDto>("/api/admin/achievement-recipients?pageSize=1"))!;
        first.TotalCount.Should().Be(4);
        first.Items.Should().ContainSingle();
        (await admin.GetAsync("/api/admin/achievement-recipients?page=0")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var award = await GrantAsync(admin, definition.Id, seed.StudentId);
        award.IssuedByUserId.Should().Be(seed.AdminId);
        await GrantAsync(super, definition.Id, seed.AdminId);
        var recipients = (await student.GetFromJsonAsync<AchievementRecipientPageDto>($"/api/achievements/{definition.Id}/recipients"))!;
        recipients.TotalCount.Should().Be(2);
        recipients.Items.Select(p => p.UserId).Should().BeEquivalentTo([seed.StudentId, seed.AdminId]);
    }

    [Fact]
    public async Task RevokeClearsActiveAward_OnlyIssuerOrSuperAllowed_RegrantPreservesHistory()
    {
        var seed = await SeedAsync();
        using var super = Client(seed.SuperToken);
        using var admin = Client(seed.AdminToken);
        using var other = Client(seed.OtherAdminToken);
        using var student = Client(seed.StudentToken);
        var definition = await CreateAsync(super);
        var award = await GrantAsync(admin, definition.Id, seed.StudentId);
        (await admin.PostAsJsonAsync($"/api/admin/achievements/{definition.Id}/awards", new GrantAchievementRequest(seed.StudentId)))
            .StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await student.PutAsJsonAsync("/api/me/profile/active-award", new SetActiveAwardRequest(award.Id)))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        var wearing = (await student.GetFromJsonAsync<UserProfileDto>("/api/me/profile"))!;
        wearing.Awards.Should().ContainSingle().Which.IsActive.Should().BeTrue();
        wearing.ActiveAchievement!.AchievementId.Should().Be(definition.Id);
        (await other.PostAsync($"/api/admin/achievement-awards/{award.Id}/revoke", null)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await admin.PostAsync($"/api/admin/achievement-awards/{award.Id}/revoke", null)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        var revoked = (await student.GetFromJsonAsync<UserProfileDto>("/api/me/profile"))!;
        revoked.Awards.Should().BeEmpty();
        revoked.ActiveAchievement.Should().BeNull();
        var replacement = await GrantAsync(other, definition.Id, seed.StudentId);
        replacement.Id.Should().NotBe(award.Id);
        (await super.PostAsync($"/api/admin/achievement-awards/{replacement.Id}/revoke", null)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        (await db.AchievementAwards.CountAsync(a => a.UserId == seed.StudentId)).Should().Be(2);
        (await db.UserProfiles.AllAsync(p => p.ActiveAwardId == null)).Should().BeTrue();
        (await db.AchievementAwards.AllAsync(a => a.RevokedAtUtc != null)).Should().BeTrue();
    }

    [Fact]
    public async Task ArchivedDefinitionsRemainOnProfileAndDetail_AndEditsUpdateExistingAwards()
    {
        var seed = await SeedAsync();
        using var super = Client(seed.SuperToken);
        using var admin = Client(seed.AdminToken);
        using var student = Client(seed.StudentToken);
        var definition = await CreateAsync(super, "Old name");
        await GrantAsync(admin, definition.Id, seed.StudentId);
        (await super.PutAsJsonAsync($"/api/admin/achievements/{definition.Id}", new UpsertAchievementRequest("New name", "Changed")))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        (await super.PutAsJsonAsync($"/api/admin/achievements/{definition.Id}/archive", new ArchiveAchievementRequest(true)))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await admin.PostAsJsonAsync($"/api/admin/achievements/{definition.Id}/awards", new GrantAchievementRequest(seed.StudentId)))
            .StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await student.GetFromJsonAsync<AchievementPageDto>("/api/achievements"))!.Items.Should().BeEmpty();
        (await student.GetFromJsonAsync<AchievementPageDto>("/api/achievements?includeArchived=true"))!.Items.Should().ContainSingle().Which.IsArchived.Should().BeTrue();
        (await student.GetFromJsonAsync<UserProfileDto>("/api/me/profile"))!.Awards.Should().ContainSingle().Which.Name.Should().Be("New name");
        (await student.GetFromJsonAsync<AchievementDto>($"/api/achievements/{definition.Id}"))!.Description.Should().Be("Changed");
        (await student.GetAsync("/api/achievements?pageSize=101")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task ActiveAward_IsOneOfOwn_AndDefaultTakesOverWhenNothingIsChosen()
    {
        var seed = await SeedAsync();
        using var super = Client(seed.SuperToken);
        using var admin = Client(seed.AdminToken);
        using var student = Client(seed.StudentToken);
        var plain = await CreateAsync(super, "Plain");
        var byDefault = (await (await super.PostAsJsonAsync("/api/admin/achievements",
            new UpsertAchievementRequest("By default", "Description", ActiveByDefault: true))).Content.ReadFromJsonAsync<AchievementDto>())!;
        byDefault.ActiveByDefault.Should().BeTrue();
        var plainAward = await GrantAsync(admin, plain.Id, seed.StudentId);
        await GrantAsync(admin, byDefault.Id, seed.StudentId);
        var foreignAward = await GrantAsync(super, plain.Id, seed.AdminId);

        async Task<int?> ActiveAsync() =>
            (await student.GetFromJsonAsync<UserProfileDto>("/api/me/profile"))!.ActiveAchievement?.AchievementId;

        // Ничего не выбрано — активно достижение с пометкой «по умолчанию».
        (await ActiveAsync()).Should().Be(byDefault.Id);
        (await student.PutAsJsonAsync("/api/me/profile/active-award", new SetActiveAwardRequest(plainAward.Id))).StatusCode.Should().Be(HttpStatusCode.OK);
        (await ActiveAsync()).Should().Be(plain.Id);
        var profile = (await student.GetFromJsonAsync<UserProfileDto>("/api/me/profile"))!;
        profile.Awards.Where(a => a.IsActive).Select(a => a.Id).Should().Equal(plainAward.Id);
        // Чужую награду выбрать нельзя, и выбор при этом не меняется.
        (await student.PutAsJsonAsync("/api/me/profile/active-award", new SetActiveAwardRequest(foreignAward.Id))).StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await ActiveAsync()).Should().Be(plain.Id);
        // «Снять» возвращает к достижению по умолчанию.
        (await student.PutAsJsonAsync("/api/me/profile/active-award", new SetActiveAwardRequest(null))).StatusCode.Should().Be(HttpStatusCode.OK);
        (await ActiveAsync()).Should().Be(byDefault.Id);

        // Аватара нет, но активное достижение есть — пользователь попадает в «вид для списков».
        var looks = (await admin.GetFromJsonAsync<Dictionary<Guid, UserLookDto>>($"/api/profiles/looks?ids={seed.StudentId}&ids={seed.OtherAdminId}"))!;
        looks.Should().ContainKey(seed.StudentId).WhoseValue.Should().Be(new UserLookDto(null, byDefault.Id));
        looks.Should().NotContainKey(seed.OtherAdminId);
    }

    [Fact]
    public async Task Effects_AreCheckedScopedToTheAchievement_AndServedWithoutLogin()
    {
        var seed = await SeedAsync();
        using var super = Client(seed.SuperToken);
        using var admin = Client(seed.AdminToken);
        using var student = Client(seed.StudentToken);
        using var anonymous = _factory.CreateClient();
        var effects = new AchievementEffects(Name: new NameEffect(Color: "#ff8800", Bold: true));
        var request = new UpsertAchievementRequest("Shiny", "Description", Effects: effects, CustomCss: "row { box-shadow: inset 3px 0 0 gold; }");
        var definition = (await (await super.PostAsJsonAsync("/api/admin/achievements", request)).Content.ReadFromJsonAsync<AchievementDto>())!;
        definition.Effects!.Name!.Color.Should().Be("#ff8800");

        var sheet = await anonymous.GetAsync("/api/achievements/effects.css");
        sheet.StatusCode.Should().Be(HttpStatusCode.OK);
        sheet.Content.Headers.ContentType!.MediaType.Should().Be("text/css");
        var css = await sheet.Content.ReadAsStringAsync();
        css.Should().Contain($".fc-fx-name[data-fx=\"{definition.Id}\"]{{color:#ff8800;font-weight:700;}}");
        css.Should().Contain($"tr.fc-fx-row[data-fx=\"{definition.Id}\"]>td");
        using (var revalidate = new HttpRequestMessage(HttpMethod.Get, "/api/achievements/effects.css"))
        {
            revalidate.Headers.IfNoneMatch.Add(sheet.Headers.ETag!);
            (await anonymous.SendAsync(revalidate)).StatusCode.Should().Be(HttpStatusCode.NotModified);
        }

        // Недопустимый CSS не сохраняется: прежнее оформление остаётся.
        (await super.PutAsJsonAsync($"/api/admin/achievements/{definition.Id}", request with { CustomCss = "name { background: url(https://evil.example/x.png); }" }))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await anonymous.GetStringAsync("/api/achievements/effects.css")).Should().Be(css);

        // Предпросмотр доступен любому преподавателю (редактор открывается на просмотр), студенту — нет.
        (await student.PostAsJsonAsync("/api/admin/achievements/effects/preview", new EffectPreviewRequest(effects, null))).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        var preview = (await (await admin.PostAsJsonAsync("/api/admin/achievements/effects/preview",
            new EffectPreviewRequest(effects, "avatar { height: 10px; }", definition.Id))).Content.ReadFromJsonAsync<EffectPreviewDto>())!;
        preview.Css.Should().BeEmpty();
        preview.Errors.Should().ContainSingle().Which.Line.Should().Be(1);
        (await admin.GetFromJsonAsync<AchievementEditDto>($"/api/admin/achievements/{definition.Id}"))!.Achievement.CustomCss.Should().Be(request.CustomCss);

        // Картинки эффектов: загружает только супер-администратор, отдаются всем, аватары — нет.
        var frame = new SetAchievementMediaRequest(_factory.Media.AddSession(seed.AdminId), Crop);
        (await admin.PutAsJsonAsync($"/api/admin/achievements/{definition.Id}/media/Frame", frame)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        var saved = await super.PutAsJsonAsync($"/api/admin/achievements/{definition.Id}/media/Frame",
            new SetAchievementMediaRequest(_factory.Media.AddSession(seed.SuperId), Crop));
        saved.StatusCode.Should().Be(HttpStatusCode.OK);
        var media = (await saved.Content.ReadFromJsonAsync<MediaAssetDto>())!;
        (await anonymous.GetAsync($"/api/achievements/media/{media.Id}")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await anonymous.GetStringAsync("/api/achievements/effects.css")).Should().Contain($"--fx-img-frame:url(\"/api/achievements/media/{media.Id}\")");
        var avatar = (await (await student.PostAsJsonAsync("/api/me/avatar", new UpdateAvatarRequest(_factory.Media.AddSession(seed.StudentId), Crop)))
            .Content.ReadFromJsonAsync<MediaAssetDto>())!;
        (await anonymous.GetAsync($"/api/achievements/media/{avatar.Id}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        // Значок и рамка — разные слоты: рамка не подменяет значок достижения.
        (await student.GetFromJsonAsync<AchievementDto>($"/api/achievements/{definition.Id}"))!.Image.Should().BeNull();
        (await super.DeleteAsync($"/api/admin/achievements/{definition.Id}/media/Frame")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await anonymous.GetAsync($"/api/achievements/media/{media.Id}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task DraftImages_ArePrivateAndPublishedAtomicallyOnce()
    {
        ProfileSeed seed = await SeedAsync();
        using HttpClient super = Client(seed.SuperToken);
        using HttpClient admin = Client(seed.AdminToken);
        using HttpClient anonymous = _factory.CreateClient();
        Guid draftId = Guid.NewGuid();
        string draftPath = $"/api/admin/achievements/drafts/{draftId}/media";
        const string createPath = "/api/admin/achievements";
        Dictionary<string, Guid> slots = [];
        foreach (string slot in new[] { "badge", "frame", "pattern", "banner", "decor" })
        {
            Guid sessionId = _factory.Media.AddSession(seed.SuperId);
            using HttpResponseMessage response = await super.PutAsJsonAsync($"{draftPath}/{slot}",
                new SetAchievementMediaRequest(sessionId, Crop));
            response.EnsureSuccessStatusCode();
            MediaAssetDto media = (await response.Content.ReadFromJsonAsync<MediaAssetDto>())!;
            slots.Add(slot, media.Id);
            _factory.Media.Committed.Should().Contain(sessionId);
            (await super.GetAsync($"{draftPath}/{slot}?poster=true")).StatusCode.Should().Be(HttpStatusCode.OK);
            (await anonymous.GetAsync($"/api/achievements/media/{media.Id}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        }
        (await admin.GetAsync($"{draftPath}/frame")).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        using HttpResponseMessage replaced = await super.PutAsJsonAsync($"{draftPath}/frame",
            new SetAchievementMediaRequest(_factory.Media.AddSession(seed.SuperId), Crop));
        replaced.EnsureSuccessStatusCode();
        Guid originalFrame = slots["frame"];
        slots["frame"] = (await replaced.Content.ReadFromJsonAsync<MediaAssetDto>())!.Id;
        (await super.GetAsync($"{draftPath}/frame?uploadId={originalFrame}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await super.DeleteAsync($"{draftPath}/pattern")).EnsureSuccessStatusCode();
        slots.Remove("pattern");

        UpsertAchievementRequest request = new("Draft images", "", DraftId: draftId, DraftSlots: slots);
        Dictionary<string, Guid> stale = new(slots) { ["frame"] = originalFrame };
        (await super.PostAsJsonAsync(createPath, request with { DraftSlots = stale })).IsSuccessStatusCode.Should().BeFalse();
        (await super.GetFromJsonAsync<AchievementPageDto>("/api/achievements"))!.Items.Should().BeEmpty();

        using (IServiceScope scope = _factory.Services.CreateScope())
        {
            ApplicationDbContext db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            await db.Database.ExecuteSqlRawAsync(
                "CREATE TRIGGER fail_draft_publish BEFORE INSERT ON ProfileMediaAssets BEGIN SELECT RAISE(ABORT, 'test draft failure'); END;");
            try
            {
                (await super.PostAsJsonAsync(createPath, request)).StatusCode.Should().Be(HttpStatusCode.InternalServerError);
                (await super.GetFromJsonAsync<AchievementPageDto>("/api/achievements"))!.Items.Should().BeEmpty();
                (await super.GetAsync($"{draftPath}/frame")).StatusCode.Should().Be(HttpStatusCode.OK);
            }
            finally
            {
                await db.Database.ExecuteSqlRawAsync("DROP TRIGGER fail_draft_publish;");
            }
        }

        using HttpResponseMessage created = await super.PostAsJsonAsync(createPath, request);
        created.EnsureSuccessStatusCode();
        AchievementDto achievement = (await created.Content.ReadFromJsonAsync<AchievementDto>())!;
        using HttpResponseMessage repeated = await super.PostAsJsonAsync(createPath, request);
        repeated.EnsureSuccessStatusCode();
        (await repeated.Content.ReadFromJsonAsync<AchievementDto>())!.Id.Should().Be(achievement.Id);
        (await super.GetFromJsonAsync<AchievementPageDto>("/api/achievements"))!.Items.Should().ContainSingle();
        AchievementEditDto edit = (await super.GetFromJsonAsync<AchievementEditDto>($"{createPath}/{achievement.Id}"))!;
        edit.Media.Keys.Should().BeEquivalentTo(slots.Keys);
        foreach (MediaAssetDto media in edit.Media.Values)
        {
            (await anonymous.GetAsync($"/api/achievements/media/{media.Id}")).StatusCode.Should().Be(HttpStatusCode.OK);
        }
    }

    [Fact]
    public async Task DraftImages_ExpiredSlotsCanBeUploadedAgain()
    {
        ProfileSeed seed = await SeedAsync();
        using HttpClient super = Client(seed.SuperToken);
        Guid draftId = Guid.NewGuid();
        string framePath = $"/api/admin/achievements/drafts/{draftId}/media/frame";
        const string createPath = "/api/admin/achievements";

        using HttpResponseMessage staged = await super.PutAsJsonAsync(framePath,
            new SetAchievementMediaRequest(_factory.Media.AddSession(seed.SuperId), Crop));
        staged.EnsureSuccessStatusCode();
        MediaAssetDto original = (await staged.Content.ReadFromJsonAsync<MediaAssetDto>())!;
        using (IServiceScope scope = _factory.Services.CreateScope())
        {
            ApplicationDbContext db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            await db.AchievementDrafts.Where(draft => draft.Id == draftId).ExecuteUpdateAsync(update =>
                update.SetProperty(draft => draft.ExpiresAtUtc, DateTime.UtcNow.AddMinutes(-1)));
        }

        UpsertAchievementRequest request = new("Expired draft", "Kept description", DraftId: draftId,
            DraftSlots: new Dictionary<string, Guid> { ["frame"] = original.Id });
        (await super.GetAsync(framePath)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await super.PostAsJsonAsync(createPath, request)).StatusCode.Should().Be(HttpStatusCode.Conflict);
        using HttpResponseMessage restaged = await super.PutAsJsonAsync(framePath,
            new SetAchievementMediaRequest(_factory.Media.AddSession(seed.SuperId), Crop));
        restaged.EnsureSuccessStatusCode();
        request.DraftSlots!["frame"] = (await restaged.Content.ReadFromJsonAsync<MediaAssetDto>())!.Id;
        using HttpResponseMessage created = await super.PostAsJsonAsync(createPath, request);
        created.EnsureSuccessStatusCode();
        (await created.Content.ReadFromJsonAsync<AchievementDto>())!.Description.Should().Be(request.Description);
    }

    [Fact]
    public async Task AvatarReplacementAndDatabaseFailure_KeepRetryableSessionAndPreviousMedia()
    {
        var seed = await SeedAsync();
        using var student = Client(seed.StudentToken);
        using var admin = Client(seed.AdminToken);
        var session = _factory.Media.AddSession(seed.StudentId);
        (await admin.PostAsJsonAsync("/api/me/avatar", new UpdateAvatarRequest(session, Crop)))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);
        var response = await student.PostAsJsonAsync("/api/me/avatar", new UpdateAvatarRequest(session, Crop));
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var avatar = (await response.Content.ReadFromJsonAsync<MediaAssetDto>())!;
        avatar.Width.Should().Be(256);
        _factory.Media.Committed.Should().Contain(session);
        var mediaResponse = await student.GetAsync($"/api/media/{avatar.Id}");
        mediaResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        (await mediaResponse.Content.ReadAsByteArrayAsync()).Should().Equal([1, 2, 3]);
        mediaResponse.Headers.CacheControl!.NoStore.Should().BeTrue();
        var failedSession = _factory.Media.AddSession(seed.StudentId);
        using (var scope = _factory.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().Database.ExecuteSqlRawAsync(
                "CREATE TRIGGER fail_media_insert BEFORE INSERT ON ProfileMediaAssets BEGIN SELECT RAISE(ABORT, 'test media failure'); END;");
        (await student.PostAsJsonAsync("/api/me/avatar", new UpdateAvatarRequest(failedSession, Crop)))
            .StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        _factory.Media.Committed.Should().NotContain(failedSession);
        (await student.GetFromJsonAsync<UserProfileDto>("/api/me/profile"))!.Avatar!.Id.Should().Be(avatar.Id);
        using (var scope = _factory.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().Database.ExecuteSqlRawAsync("DROP TRIGGER fail_media_insert;");
        var replacement = (await (await student.PostAsJsonAsync("/api/me/avatar", new UpdateAvatarRequest(failedSession, Crop)))
            .Content.ReadFromJsonAsync<MediaAssetDto>())!;
        replacement.Id.Should().NotBe(avatar.Id);
        (await student.GetAsync($"/api/media/{avatar.Id}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await student.DeleteAsync("/api/me/avatar")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await student.GetAsync($"/api/media/{replacement.Id}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task AccountDeletionCascadesNewData_AndRemovingIssuerKeepsRecipientsAndSnapshots()
    {
        var seed = await SeedAsync();
        using var super = Client(seed.SuperToken);
        using var admin = Client(seed.AdminToken);
        using var student = Client(seed.StudentToken);
        var definitionSession = _factory.Media.AddSession(seed.SuperId);
        var definition = (await (await super.PostAsJsonAsync("/api/admin/achievements",
            new UpsertAchievementRequest("Retained", "", definitionSession, Crop))).Content.ReadFromJsonAsync<AchievementDto>())!;
        definition.Image!.Width.Should().Be(512);
        var award = await GrantAsync(admin, definition.Id, seed.StudentId);
        await student.PutAsJsonAsync("/api/me/profile", new UpdateProfileRequest("Bio", null, null));
        await student.PutAsJsonAsync("/api/me/profile/active-award", new SetActiveAwardRequest(award.Id));
        var avatarSession = _factory.Media.AddSession(seed.StudentId);
        var avatar = (await (await student.PostAsJsonAsync("/api/me/avatar", new UpdateAvatarRequest(avatarSession, Crop)))
            .Content.ReadFromJsonAsync<MediaAssetDto>())!;
        using (var scope = _factory.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().Users.Where(u => u.Id == seed.AdminId).ExecuteDeleteAsync();
        var profile = (await student.GetFromJsonAsync<UserProfileDto>("/api/me/profile"))!;
        profile.Awards.Should().ContainSingle().Which.IssuedByUserId.Should().BeNull();
        profile.Awards[0].IssuedByName.Should().Be("A Admin");
        (await super.DeleteAsync($"/api/students/accounts/{seed.StudentId}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        using var verify = _factory.Services.CreateScope();
        var db = verify.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        (await db.UserProfiles.AnyAsync(p => p.UserId == seed.StudentId)).Should().BeFalse();
        (await db.ProfileMediaAssets.AnyAsync(a => a.Id == avatar.Id)).Should().BeFalse();
        (await db.AchievementAwards.AnyAsync(a => a.UserId == seed.StudentId)).Should().BeFalse();
        (await db.ProfileMediaAssets.AnyAsync(a => a.Id == definition.Image.Id)).Should().BeTrue();
        (await db.AchievementDefinitions.AnyAsync(a => a.Id == definition.Id)).Should().BeTrue();
    }

    [Fact]
    public async Task DatabaseConstraintPreventsTwoActiveAwards_AndRejectsUnownedMedia()
    {
        var seed = await SeedAsync();
        using var super = Client(seed.SuperToken);
        using var admin = Client(seed.AdminToken);
        var definition = await CreateAsync(super);
        await GrantAsync(admin, definition.Id, seed.StudentId);
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            db.AchievementAwards.Add(new AchievementAward
                { AchievementId = definition.Id, UserId = seed.StudentId, IssuedByUserId = seed.AdminId, IssuedByName = "Duplicate", GrantedAtUtc = DateTime.UtcNow });
            await FluentActions.Invoking(() => db.SaveChangesAsync()).Should().ThrowAsync<DbUpdateException>();
        }
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            db.ProfileMediaAssets.Add(new ProfileMediaAsset
                { Data = [1], ContentType = "image/webp", PosterData = [1], PosterContentType = "image/webp", Width = 256, Height = 256 });
            await FluentActions.Invoking(() => db.SaveChangesAsync()).Should().ThrowAsync<DbUpdateException>();
        }
    }

    [Fact]
    public async Task ActiveBadge_InResultsAndQueue_FollowsChoiceRevokeAndRename()
    {
        var seed = await SeedAsync();
        var (subjectId, _, queueId) = await SeedSubjectsAsync(seed.StudentId);
        using var super = Client(seed.SuperToken);
        using var admin = Client(seed.AdminToken);
        using var student = Client(seed.StudentToken);
        var first = await CreateAsync(super, "Первая");
        var second = await CreateAsync(super, "Вторая");
        var firstAward = await GrantAsync(admin, first.Id, seed.StudentId);
        var secondAward = await GrantAsync(admin, second.Id, seed.StudentId);

        async Task<string?> BadgeInResults()
        {
            var results = await super.GetFromJsonAsync<SubjectResultsDto>($"/api/results/subjects/{subjectId}");
            return results!.UserResults.Single(r => r.StudentId == seed.StudentId).ActiveAchievement?.Name;
        }

        // Первый запрос заполняет кэш таблицы: дальше каждое изменение обязано его сбросить.
        (await BadgeInResults()).Should().BeNull();

        (await student.PutAsJsonAsync("/api/me/profile/active-award", new SetActiveAwardRequest(secondAward.Id)))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        (await BadgeInResults()).Should().Be("Вторая");
        using (var scope = _factory.Services.CreateScope())
        {
            var queue = await scope.ServiceProvider.GetRequiredService<IQueueService>().GetDetailsAsync(queueId, seed.SuperId);
            queue.Participants.Single(p => p.StudentId == seed.StudentId).ActiveAchievement
                .Should().Be(new ActiveAchievementDto(secondAward.Id, second.Id, "Вторая", null));
        }

        (await admin.PostAsync($"/api/admin/achievement-awards/{secondAward.Id}/revoke", null)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await BadgeInResults()).Should().BeNull();

        (await student.PutAsJsonAsync("/api/me/profile/active-award", new SetActiveAwardRequest(firstAward.Id)))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        (await super.PutAsJsonAsync($"/api/admin/achievements/{first.Id}", new UpsertAchievementRequest("Новая", "Description")))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        (await BadgeInResults()).Should().Be("Новая");

        // Публичная страница /results: таблица, диалог значка и оформление доступны без входа, список достижений — нет.
        using var anonymous = _factory.CreateClient();
        (await anonymous.GetAsync($"/api/results/subjects/{subjectId}")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await anonymous.GetAsync($"/api/achievements/{first.Id}")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await anonymous.GetAsync("/api/achievements/effects.css")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task ChoosingActiveAward_DropsCachedResults_OnlyForOwnSubjects_AndProfileTextDoesNot()
    {
        var seed = await SeedAsync();
        var (subjectId, otherSubjectId, _) = await SeedSubjectsAsync(seed.StudentId);
        using var super = Client(seed.SuperToken);
        using var admin = Client(seed.AdminToken);
        using var student = Client(seed.StudentToken);
        var award = await GrantAsync(admin, (await CreateAsync(super)).Id, seed.StudentId);
        var cache = _factory.Services.GetRequiredService<IResultsCacheService>();
        foreach (var id in new[] { subjectId, otherSubjectId })
            (await super.GetAsync($"/api/results/subjects/{id}")).StatusCode.Should().Be(HttpStatusCode.OK);

        (await student.PutAsJsonAsync("/api/me/profile", new UpdateProfileRequest("Новый текст", null, null)))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        cache.GetResults(subjectId).Should().NotBeNull("the profile text is not shown in the table");

        (await student.PutAsJsonAsync("/api/me/profile/active-award", new SetActiveAwardRequest(award.Id)))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        cache.GetResults(subjectId).Should().BeNull();
        cache.GetResults(otherSubjectId).Should().NotBeNull("the student's group does not study this subject");
    }

    /// <summary>Предмет группы студента с очередью, в которой он стоит, и предмет, не связанный с его группой.</summary>
    private async Task<(int SubjectId, int OtherSubjectId, int QueueId)> SeedSubjectsAsync(Guid studentId)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var subject = db.Subject("Математика");
        var other = db.Subject("Физика");
        await db.SaveChangesAsync();
        db.LinkGroupSubject(await db.Groups.SingleAsync(g => g.Name == "Hidden group"), subject);
        var queue = new QueueEvent { Name = "Сдача", SubjectId = subject.Id, EventDateTime = DateTime.UtcNow };
        db.QueueEvents.Add(queue);
        await db.SaveChangesAsync();
        db.QueueEntries.Add(new QueueEntry { QueueEventId = queue.Id, StudentId = studentId, Status = QueueEntryStatus.Waiting, JoinedAt = DateTime.UtcNow });
        await db.SaveChangesAsync();
        return (subject.Id, other.Id, queue.Id);
    }

    private static readonly MediaRenderRequest Crop = new(0, 0, 1, 1, 0, 0, 0, "Still");

    [Fact]
    public async Task SelfAwardRequiresIndependentPermissionAndUsesCurrentGrantAsync()
    {
        var seed = await SeedAsync();
        using HttpClient super = Client(seed.SuperToken);
        using HttpClient admin = Client(seed.AdminToken);
        AchievementDto first = await CreateAsync(super, "First self award");
        AchievementDto second = await CreateAsync(super, "Second self award");
        string url = $"/api/admins/{seed.AdminId}/access/special-permissions";
        string[] initial = [AdminPermissions.ACHIEVEMENT_CATALOG, AdminPermissions.REVOKE_OTHERS];

        (await super.PutAsJsonAsync(url, new ReplaceSpecialPermissionsRequest(initial.ToList(), [])))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);
        using HttpResponseMessage denied = await admin.PostAsJsonAsync($"/api/admin/achievements/{first.Id}/awards",
            new GrantAchievementRequest(seed.AdminId));
        denied.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await denied.Content.ReadAsStringAsync()).Should().Contain("access.permission_required").And.Contain(AdminPermissions.GRANT_SELF);
        await GrantAsync(admin, first.Id, seed.StudentId);

        (await super.PutAsJsonAsync(url, new ReplaceSpecialPermissionsRequest([.. initial, AdminPermissions.GRANT_SELF], initial.ToList())))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);
        AchievementAwardDto award = await GrantAsync(admin, first.Id, seed.AdminId);
        award.IssuedByUserId.Should().Be(seed.AdminId);

        (await super.PutAsJsonAsync(url, new ReplaceSpecialPermissionsRequest(initial.ToList(), [.. initial, AdminPermissions.GRANT_SELF])))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await admin.PostAsJsonAsync($"/api/admin/achievements/{second.Id}/awards", new GrantAchievementRequest(seed.AdminId)))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);

        using IServiceScope scope = _factory.Services.CreateScope();
        ApplicationDbContext db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        (await db.AchievementAwards.CountAsync(item => item.UserId == seed.AdminId)).Should().Be(1);
    }

    private async Task<AchievementDto> CreateAsync(HttpClient client, string name = "Achievement")
    {
        var response = await client.PostAsJsonAsync("/api/admin/achievements", new UpsertAchievementRequest(name, "Description"));
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        return (await response.Content.ReadFromJsonAsync<AchievementDto>())!;
    }

    private static async Task<AchievementAwardDto> GrantAsync(HttpClient client, int id, Guid userId)
    {
        var response = await client.PostAsJsonAsync($"/api/admin/achievements/{id}/awards", new GrantAchievementRequest(userId));
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return (await response.Content.ReadFromJsonAsync<AchievementAwardDto>())!;
    }

    [Fact]
    public async Task StudentCatalog_SupportsSortingRarityActiveStateAndRecipientPreviews()
    {
        var seed = await SeedAsync();
        using var super = Client(seed.SuperToken);
        using var student = Client(seed.StudentToken);

        var effects = new AchievementEffects { Name = new NameEffect { Color = "#66e4c1", Bold = true } };
        var a = await (await super.PostAsJsonAsync("/api/admin/achievements",
            new UpsertAchievementRequest("Alpha FX", "With effects", ActiveByDefault: true, Effects: effects)))
            .Content.ReadFromJsonAsync<AchievementDto>();
        var b = await (await super.PostAsJsonAsync("/api/admin/achievements",
            new UpsertAchievementRequest("Beta Popular", "Popular award")))
            .Content.ReadFromJsonAsync<AchievementDto>();
        var c = await (await super.PostAsJsonAsync("/api/admin/achievements",
            new UpsertAchievementRequest("Gamma Empty", "Nobody yet")))
            .Content.ReadFromJsonAsync<AchievementDto>();

        var awardA = await (await super.PostAsJsonAsync($"/api/admin/achievements/{a!.Id}/awards",
            new GrantAchievementRequest(seed.StudentId))).Content.ReadFromJsonAsync<AchievementAwardDto>();
        var awardB = await (await super.PostAsJsonAsync($"/api/admin/achievements/{b!.Id}/awards",
            new GrantAchievementRequest(seed.StudentId))).Content.ReadFromJsonAsync<AchievementAwardDto>();
        (await super.PostAsJsonAsync($"/api/admin/achievements/{b.Id}/awards",
            new GrantAchievementRequest(seed.OtherAdminId))).StatusCode.Should().Be(HttpStatusCode.OK);

        var popular = await student.GetFromJsonAsync<AchievementPageDto>("/api/achievements?sort=popular&previewCount=1");
        popular.Should().NotBeNull();
        popular!.TotalStudents.Should().Be(1);
        popular.Items.Select(x => x.Id).Should().Equal(b.Id, a.Id, c!.Id);

        var popularB = popular.Items[0];
        popularB.RecipientCount.Should().Be(2);
        popularB.HasEffects.Should().BeFalse();
        popularB.MyAwardId.Should().Be(awardB!.Id);
        popularB.IsActiveForMe.Should().BeFalse();
        popularB.PreviewRecipients.Should().HaveCount(1);

        var popularA = popular.Items[1];
        popularA.HasEffects.Should().BeTrue();
        popularA.MyAwardId.Should().Be(awardA!.Id);
        popularA.IsActiveForMe.Should().BeTrue();
        popularA.PreviewRecipients.Should().ContainSingle(r => r.UserId == seed.StudentId);

        var popularC = popular.Items[2];
        popularC.MyAwardId.Should().BeNull();
        popularC.IsActiveForMe.Should().BeFalse();

        // Switching active achievement updates IsActiveForMe and rare/mine sorts return expected order.
        (await student.PutAsJsonAsync("/api/me/profile/active-award", new SetActiveAwardRequest(awardB.Id)))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        var rare = await student.GetFromJsonAsync<AchievementPageDto>("/api/achievements?sort=rare&previewCount=5");
        rare!.Items.Select(x => x.Id).Should().Equal(c.Id, a.Id, b.Id);
        rare.Items.Single(x => x.Id == b.Id).IsActiveForMe.Should().BeTrue();
        rare.Items.Single(x => x.Id == b.Id).PreviewRecipients.Should().HaveCount(2);
        rare.Items.Single(x => x.Id == a.Id).IsActiveForMe.Should().BeFalse();

        var mine = await student.GetFromJsonAsync<AchievementPageDto>("/api/achievements?sort=mine");
        mine!.Items.Select(x => x.Id).Should().Equal(b.Id, a.Id, c.Id);
    }

    private HttpClient Client(string token)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private async Task<ProfileSeed> SeedAsync()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var super = db.Admin("S");
        var admin = db.Admin("A");
        var other = db.Admin("B");
        var group = db.Group("Hidden group");
        await db.SaveChangesAsync();
        var student = db.Student(group, "Орлова");
        student.FirstName = "Екатерина";
        student.Color = "#aabbcc";
        var pending = db.Student(group, "Pending");
        pending.IsActive = false;
        db.Users.Local.Single(u => u.Id == pending.Id).EmailConfirmed = false;
        // A dual academic row must appear only once, with administrator identity taking precedence.
        db.AdminGroupAccesses.Add(new AdminGroupAccess { AdminId = admin.Id, GroupId = group.Id, IsRestricted = true, IsHidden = true });
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlRawAsync(
            "INSERT INTO Students (Id, FirstName, LastName, IsActive, GroupId, CreatedAt, Color) VALUES ({0}, {1}, {2}, {3}, {4}, {5}, {6})",
            admin.Id, "Duplicate", "Duplicate", true, group.Id, DateTime.UtcNow, "#123456");
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        await users.AddToRolesAsync((await users.FindByIdAsync(super.Id.ToString()))!, [Roles.Admin, Roles.SuperAdmin]);
        await users.AddToRoleAsync((await users.FindByIdAsync(admin.Id.ToString()))!, Roles.Admin);
        await users.AddToRoleAsync((await users.FindByIdAsync(other.Id.ToString()))!, Roles.Admin);
        await users.AddToRoleAsync((await users.FindByIdAsync(student.Id.ToString()))!, Roles.Student);
        var tokens = scope.ServiceProvider.GetRequiredService<ITokenService>();
        return new(super.Id, admin.Id, other.Id, student.Id, pending.Id,
            await tokens.CreateTokenAsync(super.Id), await tokens.CreateTokenAsync(admin.Id),
            await tokens.CreateTokenAsync(other.Id), await tokens.CreateTokenAsync(student.Id));
    }

    public void Dispose() => _factory.Dispose();

    private record ProfileSeed(Guid SuperId, Guid AdminId, Guid OtherAdminId, Guid StudentId, Guid PendingId,
        string SuperToken, string AdminToken, string OtherAdminToken, string StudentToken);

    private sealed class ProfileFactory : TestWebAppFactory
    {
        public FakeMediaProcessor Media { get; } = new();
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IProfileMediaProcessor>();
                services.AddSingleton<IProfileMediaProcessor>(Media);
            });
        }
    }

    private sealed class FakeMediaProcessor : IProfileMediaProcessor
    {
        private readonly Dictionary<Guid, Guid> _sessions = [];
        public List<Guid> Committed { get; } = [];
        public (string Mode, int Width, int Height) LastRender { get; private set; }
        public Guid AddSession(Guid userId)
        {
            var id = Guid.NewGuid();
            _sessions[id] = userId;
            return id;
        }
        public Task<IProfileMediaRenderLease> RenderAsync(Guid userId, Guid sessionId, MediaRenderRequest request, int outputSize, CancellationToken cancellationToken = default)
            => RenderAsync(userId, sessionId, request, outputSize, outputSize, cancellationToken);

        public Task<IProfileMediaRenderLease> RenderAsync(Guid userId, Guid sessionId, MediaRenderRequest request,
            int outputWidth, int outputHeight, CancellationToken cancellationToken = default)
        {
            if (!_sessions.TryGetValue(sessionId, out var owner)) throw new NotFoundException("Session not found.");
            if (owner != userId) throw new ForbiddenException("The session belongs to someone else.");
            LastRender = (request.Mode, outputWidth, outputHeight);
            return Task.FromResult<IProfileMediaRenderLease>(new Lease(this, sessionId,
                new ProcessedProfileMedia([1, 2, 3], "image/webp", [4, 5], "image/webp", outputWidth, outputHeight, 0, false)));
        }
        public Task<MediaEditorSessionDto> PrepareAsync(Guid userId, Stream source, string fileName, string contentType, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<MediaStreamResult> GetPreviewAsync(Guid userId, Guid sessionId, bool poster = false, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<MediaStreamResult> GetFrameAsync(Guid userId, Guid sessionId, double timeSeconds, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task CancelAsync(Guid userId, Guid sessionId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        private sealed class Lease(FakeMediaProcessor owner, Guid sessionId, ProcessedProfileMedia media) : IProfileMediaRenderLease
        {
            public ProcessedProfileMedia Media => media;
            public Task CommitAsync(CancellationToken cancellationToken = default)
            {
                owner.Committed.Add(sessionId);
                owner._sessions.Remove(sessionId);
                return Task.CompletedTask;
            }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
