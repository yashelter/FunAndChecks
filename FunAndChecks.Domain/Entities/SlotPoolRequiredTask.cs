namespace FunAndChecks.Domain.Entities;

/// <summary>
/// Задача предмета, которая должна быть зачтена (Accepted) для допуска студента к записи в пул.
/// </summary>
public class SlotPoolRequiredTask
{
    public int SlotPoolId { get; set; }
    public SlotPool SlotPool { get; set; } = null!;

    public int TaskId { get; set; }
    public CourseTask Task { get; set; } = null!;
}
