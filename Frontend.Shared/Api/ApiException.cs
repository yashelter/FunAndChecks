using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Frontend.Shared.Resources;
using Microsoft.Extensions.Localization;

namespace Frontend.Shared.Api;

/// <summary>Ошибка обращения к API с человекочитаемым сообщением из ProblemDetails.</summary>
public class ApiException(HttpStatusCode statusCode, string message, string? code = null, Dictionary<string, string[]>? validationErrors = null) : Exception(message)
{
    public HttpStatusCode StatusCode { get; } = statusCode;

    /// <summary>Машинный код ошибки из ProblemDetails (например, <c>auth.email_not_confirmed</c>).</summary>
    public string? Code { get; } = code;

    public Dictionary<string, string[]> ValidationErrors { get; } = validationErrors ?? new();
}

public static class HttpResponseExtensions
{
    private sealed record ErrorDescriptor(string Code, Dictionary<string, JsonElement>? Args);
    private sealed record ProblemDetails(
        string? Detail,
        string? Title,
        string? Code,
        Dictionary<string, JsonElement>? Args,
        Dictionary<string, string[]>? Errors,
        Dictionary<string, ErrorDescriptor[]>? ValidationCodes);

    private static readonly IReadOnlyDictionary<string, (string Resource, string[] Args)> Catalog =
        new Dictionary<string, (string, string[])>(StringComparer.OrdinalIgnoreCase)
        {
            ["auth.unauthorized"] = ("Error_Unauthorized", []),
            ["access.permission_required"] = ("Error_Forbidden", []),
            ["admin.permissions_changed"] = ("AdminPermissions_Changed", []),
            ["access.forbidden"] = ("Error_Forbidden", []),
            ["access.subject_restricted"] = ("Error_SubjectRestricted", ["subjectId"]),
            ["access.group_restricted"] = ("Error_GroupRestricted", ["groupId"]),
            ["access.subject_hidden"] = ("Error_SubjectHidden", ["subjectId"]),
            ["access.group_hidden"] = ("Error_GroupHidden", ["groupId"]),
            ["resource.not_found"] = ("Error_NotFound", []),
            ["backup.not_found"] = ("Maintenance_BackupNotFound", []),
            ["profile.not_found"] = ("ProfileError_ProfileNotFound", []),
            ["validation.profile_url_invalid"] = ("ProfileError_UrlInvalid", []),
            ["achievement.archived"] = ("ProfileError_Archived", []),
            ["achievement.already_awarded"] = ("ProfileError_AlreadyAwarded", []),
            ["achievement.revoke_forbidden"] = ("ProfileError_RevokeForbidden", []),
            ["achievement.changed"] = ("ProfileError_Changed", []),
            ["achievement.not_found"] = ("ProfileError_AchievementNotFound", []),
            ["achievement.award_not_found"] = ("ProfileError_AwardNotFound", []),
            ["media.not_found"] = ("ProfileError_MediaNotFound", []),
            ["media.session_limit"] = ("ProfileError_SessionLimit", []),
            ["media.session_not_found"] = ("ProfileError_SessionNotFound", []),
            ["media.processing_unavailable"] = ("ProfileError_ProcessingUnavailable", []),
            ["validation.media_source_too_large"] = ("ProfileError_SourceTooLarge", []),
            ["validation.media_result_too_large"] = ("ProfileError_ResultTooLarge", []),
            ["validation.media_invalid_selection"] = ("ProfileError_SelectionInvalid", []),
            ["validation.media_invalid_source"] = ("ProfileError_SourceInvalid", []),
            ["validation.media_source_dimensions"] = ("ProfileError_DimensionsInvalid", []),
            ["validation.media_source_duration"] = ("ProfileError_DurationInvalid", []),
            ["validation.media_preview_too_large"] = ("ProfileError_PreviewTooLarge", []),
            ["validation.media_processing_failed"] = ("ProfileError_ProcessingFailed", []),
            ["validation.media_processing_timeout"] = ("ProfileError_ProcessingTimeout", []),
            ["validation.media_processing_memory_limit"] = ("ProfileError_ProcessingMemoryLimit", []),
            ["validation.media_request_invalid"] = ("ProfileError_SelectionInvalid", []),
            ["validation.backup_file_name_invalid"] = ("Maintenance_BackupInvalidName", []),
            ["validation.backup_invalid_dump"] = ("Maintenance_RestoreInvalidDump", []),
            ["validation.backup_invalid_archive"] = ("Maintenance_RestoreInvalidArchive", []),
            ["backup.restore_in_progress"] = ("Maintenance_RestoreInProgress", []),
            ["maintenance.restore_in_progress"] = ("Maintenance_RestoreInProgress", []),
            ["state.conflict"] = ("Error_Conflict", []),
            ["student.not_enrolled"] = ("Error_StudentNotEnrolled", ["subjectId"]),
            ["queue.autofill_group_not_enrolled"] = ("Error_AutofillGroupNotEnrolled", ["groupIds"]),
            ["queue.already_joined"] = ("Error_AlreadyInQueue", []),
            ["queue.self_join_disabled"] = ("Error_QueueSelfJoinDisabled", []),
            ["queue.archived"] = ("Error_QueueArchived", []),
            ["queue.archive_checking"] = ("Error_QueueArchiveChecking", []),
            ["variant.claims_closed"] = ("Error_VariantClaimsClosed", []),
            ["variant.already_chosen"] = ("Error_VariantAlreadyChosen", []),
            ["variant.taken"] = ("Error_VariantTaken", []),
            ["grade.range_conflict"] = ("Error_GradeRangeConflict", []),
            ["attendance.already_added"] = ("Error_AttendanceDuplicate", []),
            ["variant.in_use"] = ("Error_VariantInUse", []),
            ["variant.number_taken"] = ("Error_VariantNumberTaken", ["number"]),
            ["variant.not_found"] = ("Error_VariantNotFound", []),
            ["variant_set.not_found"] = ("Error_VariantSetNotFound", []),
            ["queue.checked_by_other"] = ("Error_QueueCheckedByOther", []),
            ["account.email_taken"] = ("Error_EmailTaken", []),
            ["admin.cannot_demote_self"] = ("Error_AdminCannotDemoteSelf", []),
            ["admin.last_superadmin"] = ("Error_AdminLastSuperAdmin", []),
            ["account.email_unchanged"] = ("Error_EmailUnchanged", []),
            ["account.invalid_password"] = ("Error_InvalidCurrentPassword", []),
            ["account.invalid_email_code"] = ("Error_InvalidConfirmationCode", []),
            ["groups.name_taken"] = ("Error_GroupNameTaken", []),
            ["subjects.name_taken"] = ("Error_SubjectNameTaken", []),
            ["tasks.name_taken"] = ("Error_TaskNameTaken", []),
            ["task_groups.name_taken"] = ("Error_TaskGroupNameTaken", []),
            ["validation.task_group_invalid"] = ("Error_TaskGroupInvalid", []),
            ["email.rate_limited"] = ("Error_EmailRateLimited", ["retryAfterSeconds"]),
            ["email.recipient_rejected"] = ("Error_EmailRecipientRejected", []),
            ["auth.email_not_confirmed"] = ("Error_EmailNotConfirmed", []),
            ["auth.account_locked"] = ("Error_AccountLocked", []),
            ["auth.invalid_credentials"] = ("Error_InvalidCredentials", []),
            ["auth.invalid_reset_code"] = ("Error_InvalidResetCode", []),
            ["auth.invalid_confirmation_code"] = ("Error_InvalidConfirmationCode", []),
            ["rate_limit.exceeded"] = ("Error_TooManyRequests", []),
            ["request.failed"] = ("Error_GenericRequestFailed", []),
            ["request.method_not_allowed"] = ("Error_MethodNotAllowed", []),
            ["server.internal_error"] = ("Error_Internal", []),
            ["validation.NotEmptyValidator"] = ("Error_ValidationRequired", []),
            ["validation.NotNullValidator"] = ("Error_ValidationRequired", []),
            ["validation.EmailValidator"] = ("Error_ValidationEmail", []),
            ["validation.MaximumLengthValidator"] = ("Error_ValidationMaximumLength", ["maxLength"]),
            ["validation.MinimumLengthValidator"] = ("Error_ValidationMinimumLength", ["minLength"]),
            ["validation.GreaterThanValidator"] = ("Error_ValidationGreaterThan", ["comparisonValue"]),
            ["validation.GreaterThanOrEqualValidator"] = ("Error_ValidationGreaterThanOrEqual", ["comparisonValue"]),
            ["validation.RegularExpressionValidator"] = ("Error_ValidationFormat", []),
            ["validation.EnumValidator"] = ("Error_ValidationSelection", []),
            ["validation.SupportedCultureValidator"] = ("Error_ValidationCulture", []),
            ["validation.invalid"] = ("Error_ValidationInvalid", []),
            ["validation.failed"] = ("Error_ValidationFailed", []),
        };

    /// <summary>Бросает <see cref="ApiException"/> с сообщением из ProblemDetails, если ответ неуспешен.</summary>
    public static async Task EnsureSuccessAsync(this HttpResponseMessage response, IStringLocalizer<AppStrings> loc)
    {
        if (response.IsSuccessStatusCode)
            return;

        var (message, code, errors) = await ReadErrorAsync(response, loc);
        throw new ApiException(response.StatusCode, message, code, errors);
    }

    public static async Task<string> ReadErrorMessageAsync(this HttpResponseMessage response, IStringLocalizer<AppStrings> loc)
    {
        var (message, _, _) = await ReadErrorAsync(response, loc);
        return message;
    }

    /// <summary>Сообщение и машинный код ошибки из ProblemDetails неуспешного ответа.</summary>
    public static async Task<(string Message, string? Code)> ReadErrorInfoAsync(this HttpResponseMessage response, IStringLocalizer<AppStrings> loc)
    {
        var (message, code, _) = await ReadErrorAsync(response, loc);
        return (message, code);
    }

    private static async Task<(string Message, string? Code, Dictionary<string, string[]> Errors)> ReadErrorAsync(
        HttpResponseMessage response, IStringLocalizer<AppStrings> loc)
    {
        try
        {
            var problem = await response.Content.ReadFromJsonAsync<ProblemDetails>();
            var errors = LocalizeValidation(problem, loc);

            if (!string.IsNullOrWhiteSpace(problem?.Code) && Catalog.ContainsKey(problem.Code))
            {
                var localized = Localize(problem.Code, problem.Args, loc);
                // Ошибка проверки без полей: конкретная причина есть только в detail.
                if (problem.Code == "validation.failed" && errors.Count == 0
                    && !string.IsNullOrWhiteSpace(problem.Detail) && problem.Detail != "Validation failed.")
                    localized = $"{localized} {problem.Detail}";
                return (localized, problem!.Code, errors);
            }

            if (!string.IsNullOrWhiteSpace(problem?.Detail))
                return (problem!.Detail!, problem?.Code, errors);
            if (!string.IsNullOrWhiteSpace(problem?.Title))
                return (problem!.Title!, problem?.Code, errors);

            return (GetDefaultMessage(response.StatusCode, loc), problem?.Code, errors);
        }
        catch (JsonException) { /* тело не ProblemDetails */ }
        catch (NotSupportedException) { /* не JSON */ }

        return (GetDefaultMessage(response.StatusCode, loc), null, new Dictionary<string, string[]>());
    }

    private static Dictionary<string, string[]> LocalizeValidation(ProblemDetails? problem, IStringLocalizer<AppStrings> loc)
    {
        var legacy = problem?.Errors ?? new Dictionary<string, string[]>();
        if (problem?.ValidationCodes is null)
            return legacy;

        return problem.ValidationCodes.ToDictionary(
            pair => pair.Key,
            pair => pair.Value.Select((descriptor, index) => Catalog.ContainsKey(descriptor.Code)
                    ? Localize(descriptor.Code, descriptor.Args, loc)
                    : legacy.GetValueOrDefault(pair.Key)?.ElementAtOrDefault(index) ?? loc["Error_ValidationFailed"].Value)
                .ToArray());
    }

    private static string Localize(string code, Dictionary<string, JsonElement>? args, IStringLocalizer<AppStrings> loc)
    {
        var entry = Catalog[code];
        var values = entry.Args.Select(name => ReadScalar(args?.GetValueOrDefault(name))).ToArray();
        return values.Length == 0 ? loc[entry.Resource].Value : string.Format(loc[entry.Resource].Value, values);
    }

    private static object ReadScalar(JsonElement? value) => value?.ValueKind switch
    {
        JsonValueKind.Number when value.Value.TryGetInt64(out var number) => number,
        JsonValueKind.Number when value.Value.TryGetDouble(out var number) => number,
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.String => value.Value.GetString() ?? string.Empty,
        // Массивы (например, groupIds) склеиваем через запятую, а не теряем.
        JsonValueKind.Array => string.Join(", ", value.Value.EnumerateArray()
            .Select(item => Convert.ToString(ReadScalar(item), CultureInfo.InvariantCulture) ?? string.Empty)),
        _ => string.Empty,
    };

    private static string GetDefaultMessage(HttpStatusCode statusCode, IStringLocalizer<AppStrings> loc) => statusCode switch
    {
        HttpStatusCode.TooManyRequests => loc["Error_TooManyRequests"],
        HttpStatusCode.Unauthorized => loc["Error_Unauthorized"],
        HttpStatusCode.Forbidden => loc["Error_Forbidden"],
        _ => loc["Error_RequestFailed", (int)statusCode],
    };
}
