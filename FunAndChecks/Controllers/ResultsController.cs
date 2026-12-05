using System.Runtime.CompilerServices;
using FunAndChecks.Application.Results;
using FunAndChecks.Application.Students;
using FunAndChecks.Export;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Net.Http.Headers;

namespace FunAndChecks.Controllers;

[ApiController]
[Route("api/results")]
public class ResultsController(IResultsService resultsService) : ControllerBase
{
    private const string XlsxContentType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";
    private static readonly ConditionalWeakTable<SubjectResultsDto, SubjectResultsDto> _publicSnapshots = new();

    /// <summary>
    /// Таблица результатов по предмету. Строится лениво и кэшируется;
    /// кэш сбрасывается при изменениях (сдачи, оценки, состав групп, задачи).
    /// </summary>
    [HttpGet("subjects/{subjectId:int}")]
    [ProducesResponseType(typeof(SubjectResultsDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<SubjectResultsDto>> GetSubjectResultsAsync(int subjectId, CancellationToken cancellationToken)
    {
        SubjectResultsDto results = await resultsService.GetSubjectResultsAsync(subjectId, cancellationToken);
        Response.Headers.Append(HeaderNames.Vary, HeaderNames.Authorization);
        return Ok(User.Identity?.IsAuthenticated == true ? results : _publicSnapshots.GetValue(results, PublicSnapshot));
    }

    private static SubjectResultsDto PublicSnapshot(SubjectResultsDto results)
    {
        return results with
        {
            UserResults = results.UserResults.Select(row => row with
            {
                Results = row.Results.ToDictionary(cell => cell.Key, cell =>
                    cell.Value.ReviewerId is null ? cell.Value : cell.Value with { ReviewerId = null })
            }).ToList()
        };
    }

    /// <summary>
    /// Цвета студентов предмета: живая подписка таблицы сверяет их после подключения к хабу,
    /// не скачивая заново всю таблицу.
    /// </summary>
    [HttpGet("subjects/{subjectId:int}/colors")]
    [ProducesResponseType(typeof(IReadOnlyList<StudentColorUpdateDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<IReadOnlyList<StudentColorUpdateDto>>> GetStudentColors(int subjectId, CancellationToken cancellationToken) =>
        Ok(await resultsService.GetStudentColorsAsync(subjectId, cancellationToken));

    /// <summary>Экспорт таблицы результатов в XLSX с заливкой ячеек цветами.</summary>
    [HttpGet("subjects/{subjectId:int}/export")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> ExportSubjectResults(int subjectId, CancellationToken cancellationToken)
    {
        var results = await resultsService.GetSubjectResultsAsync(subjectId, cancellationToken);
        var bytes = ResultsXlsxExporter.Build(results);
        var fileName = $"Results_{results.SubjectName}_{DateTime.Now:yyyy-MM-dd}.xlsx";
        return File(bytes, XlsxContentType, fileName);
    }
}
