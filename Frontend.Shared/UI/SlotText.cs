using Frontend.Shared.Api;
using Frontend.Shared.Community;
using Frontend.Shared.Models;
using MudBlazor;

namespace Frontend.Shared.UI;

public static class SlotText
{
    public static string T(string ru, string en) => CommunityText.T(ru, en);

    public static string RepeatPolicy(SlotRepeatPolicy policy, int? maxAttempts = null) => policy switch
    {
        SlotRepeatPolicy.NoRepeat => T("Без повторов (1 раз на пул)", "No repeats (once per pool)"),
        SlotRepeatPolicy.OnSkipOnly => T("Повтор только при неявке", "Repeat only if skipped"),
        SlotRepeatPolicy.Allowed => maxAttempts is int max
            ? T($"Повтор разрешён (до {max})", $"Repeats allowed (up to {max})")
            : T("Повтор разрешён", "Repeats allowed"),
        _ => policy.ToString(),
    };

    public static string Status(SlotBookingStatus status, string? adminName = null) => status switch
    {
        SlotBookingStatus.Booked => T("Записан", "Booked"),
        SlotBookingStatus.Checking => string.IsNullOrWhiteSpace(adminName)
            ? T("Сдаёт", "In progress")
            : T($"Сдаёт · {adminName}", $"With {adminName}"),
        SlotBookingStatus.Finished => T("Завершил", "Finished"),
        SlotBookingStatus.Skipped => T("Не явился", "No-show"),
        SlotBookingStatus.Cancelled => T("Отменена", "Cancelled"),
        _ => status.ToString(),
    };

    public static Color StatusColor(SlotBookingStatus status) => status switch
    {
        SlotBookingStatus.Checking => Color.Info,
        SlotBookingStatus.Finished => Color.Success,
        SlotBookingStatus.Skipped => Color.Error,
        _ => Color.Default,
    };

    public static string FormatSlotRange(DateTime startsAtUtc, DateTime endsAtUtc)
    {
        var s = startsAtUtc.ToLocalTime();
        var e = endsAtUtc.ToLocalTime();
        return $"{s:HH:mm}–{e:HH:mm}";
    }

    public static string FormatSessionDate(DateTime startsAtUtc, DateTime endsAtUtc)
    {
        var s = startsAtUtc.ToLocalTime();
        var e = endsAtUtc.ToLocalTime();
        return s.Date == e.Date
            ? $"{s:d MMM, HH:mm}–{e:HH:mm}"
            : $"{s:g} – {e:g}";
    }

    public static string FormatRemaining(DateTime targetUtc)
    {
        var span = targetUtc - DateTime.UtcNow;
        if (span <= TimeSpan.Zero) return T("уже открыто", "open now");
        if (span.TotalDays >= 1)
            return T($"{(int)span.TotalDays} дн. {span.Hours} ч.", $"{(int)span.TotalDays}d {span.Hours}h");
        if (span.TotalHours >= 1)
            return T($"{(int)span.TotalHours} ч. {span.Minutes} мин.", $"{(int)span.TotalHours}h {span.Minutes}m");
        return T($"{Math.Max(1, (int)Math.Ceiling(span.TotalMinutes))} мин.", $"{Math.Max(1, (int)Math.Ceiling(span.TotalMinutes))}m");
    }

    public static string FormatCooldown(int? minutes)
    {
        if (minutes is not > 0) return T("Нет", "None");
        if (minutes % (60 * 24) == 0)
        {
            var days = minutes.Value / (60 * 24);
            return CommunityText.Days(days);
        }
        if (minutes % 60 == 0)
            return T($"{minutes / 60} ч.", $"{minutes / 60} h");
        return T($"{minutes} мин.", $"{minutes} min");
    }

    public static string Error(ApiException ex) => ex.Code switch
    {
        "slots.pool_not_found" => T("Пул записи не найден.", "Slot pool not found."),
        "slots.session_not_found" => T("Событие не найдено.", "Session not found."),
        "slots.slot_not_found" => T("Слот не найден.", "Time slot not found."),
        "slots.booking_not_found" => T("Запись не найдена.", "Booking not found."),
        "slots.pool_archived" => T("Пул находится в архиве.", "This pool is archived."),
        "slots.slot_ended" => T("Время слота уже прошло.", "This slot has ended."),
        "slots.session_too_long" => T("Событие не может длиться больше суток.", "Sessions cannot exceed 24 hours."),
        "slots.session_ended" => T("Событие уже завершено (прошли сутки или архивировано).", "This session has already ended."),
        "slots.session_has_checking" => T("Сначала завершите текущие проверки (статус «Сдаёт»).", "Finish active reviews first."),
        "slots.session_has_bookings" => T("Нельзя удалить событие, в котором есть записи — используйте архив.", "Cannot delete a session with bookings; archive it instead."),
        "slots.slot_blocked" => T("Этот слот закрыт преподавателем.", "This slot is blocked."),
        "slots.slot_full" => T("В этом слоте уже нет свободных мест.", "This slot is already full."),
        "slots.slot_has_bookings" => T("Нельзя заблокировать слот, в котором уже есть записи.", "Cannot block a slot with active bookings."),
        "slots.capacity_below_bookings" => T("Вместимость не может быть меньше текущего числа записанных.", "Capacity cannot be lower than active bookings."),
        "slots.not_in_pool" => T("Вас нет в списке допущенных к этому пулу.", "You are not admitted to this slot pool."),
        "slots.already_booked" => T("У вас уже есть активная запись в этом пуле — перенесите её на другой слот.", "You already have an active booking in this pool; move it instead."),
        "slots.registration_closed" => T("Запись в этот пул сейчас закрыта преподавателем.", "Registration is currently closed."),
        "slots.registration_not_started" => T("Запись ещё не открылась.", "Registration has not started yet."),
        "slots.registration_ended" => T("Окно регистрации уже закрылось.", "Registration window has ended."),
        "slots.cooldown_active" => T("Период охлаждения ещё не прошёл.", "Cooldown period has not elapsed yet."),
        "slots.min_points_not_met" => T("Не хватает баллов по предмету для записи.", "Minimum points requirement is not met."),
        "slots.required_tasks_not_met" => T("Не зачтены все обязательные задачи по предмету.", "Required tasks are not accepted yet."),
        "slots.repeat_not_allowed" => T("Повторная запись в этом пуле запрещена.", "Repeat booking is not allowed in this pool."),
        "slots.max_attempts_reached" => T("Исчерпан лимит попыток в этом пуле.", "Attempt limit reached for this pool."),
        "slots.change_frozen" => T("Слишком поздно менять или отменять слот.", "Too late to change or cancel this booking."),
        "slots.booking_not_movable" => T("Эту запись уже нельзя изменить или отменить.", "This booking can no longer be changed."),
        "slots.same_slot" => T("Вы уже записаны в этот слот.", "You are already booked in this slot."),
        "slots.no_waiting_students" => T("В очереди больше нет ожидающих студентов.", "No waiting students left."),
        "slots.member_checking" => T("Студент сейчас находится на проверке.", "Student is currently being checked."),
        "slots.no_slots_generated" => T("Интервал слишком короткий для указанной длительности слота.", "Interval is too short for the slot duration."),
        "slots.too_many_slots" => T("Слишком много слотов в одном событии (максимум 200).", "Too many slots in a single session (max 200)."),
        _ => ex.Message,
    };
}
