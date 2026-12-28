using System.Globalization;
using ClosedXML.Excel;
using FunAndChecks.Application.Results;
using FunAndChecks.Domain.Enums;

namespace FunAndChecks.Export;

/// <summary>
/// Строит XLSX сводной таблицы результатов с заливкой ячеек:
/// фон фамилии и имени — цвет студента, фон ячейки задачи — цвет проверившего админа.
/// </summary>
public static class ResultsXlsxExporter
{
    public static byte[] Build(SubjectResultsDto results)
    {
        using var workbook = new XLWorkbook();
        var ws = workbook.Worksheets.Add("Результаты");

        // --- Заголовок ---
        ws.Cell(1, 1).Value = "Фамилия";
        ws.Cell(1, 2).Value = "Имя";
        ws.Cell(1, 3).Value = "Группа";
        // Σ сразу после группы: при большом числе задач последняя колонка уходит за край экрана.
        const int totalCol = 4;
        ws.Cell(1, totalCol).Value = "Σ";

        var col = totalCol + 1;
        foreach (var task in results.TaskHeaders)
            ws.Cell(1, col++).Value = task.TaskName;
        foreach (var grade in results.GradeColumns)
            ws.Cell(1, col++).Value = grade.Name;

        var headerRange = ws.Range(1, 1, 1, Math.Max(totalCol, col - 1));
        headerRange.Style.Font.Bold = true;
        headerRange.Style.Fill.BackgroundColor = XLColor.FromHtml("#EEEEEE");
        headerRange.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;

        // --- Строки студентов (в файле всегда сортировка по группе, затем по фамилии и имени) ---
        var row = 2;
        var ordered = results.UserResults
            .OrderBy(s => s.GroupName, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(s => s.FullName, StringComparer.CurrentCultureIgnoreCase);
        foreach (var student in ordered)
        {
            var (lastName, firstName) = PersonName.Split(student.LastName, student.FirstName, student.FullName);
            ws.Cell(row, 1).Value = lastName;
            ws.Cell(row, 2).Value = firstName;
            ApplyFill(ws.Cell(row, 1), student.StudentColor, withContrastFont: true);
            ApplyFill(ws.Cell(row, 2), student.StudentColor, withContrastFont: true);

            ws.Cell(row, 3).Value = student.GroupName;
            ws.Cell(row, totalCol).Value = student.TotalPoints;
            ws.Cell(row, totalCol).Style.Font.Bold = true;

            col = totalCol + 1;
            foreach (var task in results.TaskHeaders)
            {
                var cell = ws.Cell(row, col++);
                var data = student.Results.GetValueOrDefault(task.TaskId);
                cell.Value = CellText(data);
                cell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                cell.Style.Font.Bold = true;
                if (data is not null && !string.IsNullOrEmpty(data.AdminColor))
                    ApplyFill(cell, data.AdminColor, withContrastFont: true);
            }

            // TODO: probably save it with / <-- this splitter not best idea for results, maybe better store this in col name only
            foreach (var grade in results.GradeColumns)
            {
                var cell = ws.Cell(row, col++);
                if (student.AbsentGrades?.Contains(grade.ComponentId) == true)
                    cell.Value = "ня";
                else if (student.Grades.TryGetValue(grade.ComponentId, out var points))
                    cell.Value = $"{points}/{grade.MaxPoints}";
                else
                    cell.Value = string.Empty;
                cell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
            }
            row++;
        }

        ws.SheetView.FreezeRows(1);
        ws.SheetView.FreezeColumns(totalCol);
        ws.Columns().AdjustToContents();

        using var stream = new MemoryStream();
        workbook.SaveAs(stream);
        return stream.ToArray();
    }

    private static string CellText(ResultCellDto? cell) =>
        cell?.Status == SubmissionStatus.Accepted ? "+" : cell?.DisplayValue ?? string.Empty;

    private static void ApplyFill(IXLCell cell, string? hex, bool withContrastFont)
    {
        var normalized = NormalizeHex(hex);
        if (normalized is null)
            return;

        cell.Style.Fill.BackgroundColor = XLColor.FromHtml(normalized);
        if (withContrastFont)
            cell.Style.Font.FontColor = IsLight(normalized) ? XLColor.Black : XLColor.White;
    }

    /// <summary>Приводит #RRGGBB / #RRGGBBAA к #RRGGBB; null — если формат неверный.</summary>
    private static string? NormalizeHex(string? hex)
    {
        if (string.IsNullOrEmpty(hex) || hex[0] != '#')
            return null;

        var digits = hex.Length >= 7 ? hex[1..7] : null;
        return digits is not null && digits.All(Uri.IsHexDigit) ? "#" + digits : null;
    }

    private static bool IsLight(string hex)
    {
        var r = int.Parse(hex.Substring(1, 2), NumberStyles.HexNumber);
        var g = int.Parse(hex.Substring(3, 2), NumberStyles.HexNumber);
        var b = int.Parse(hex.Substring(5, 2), NumberStyles.HexNumber);
        // Воспринимаемая яркость (ITU-R BT.601).
        return 0.299 * r + 0.587 * g + 0.114 * b > 150;
    }
}
