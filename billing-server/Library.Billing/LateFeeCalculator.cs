// Calculates late fees using Toronto calendar dates.
namespace Library.Billing;

public record FeeQuote(int DaysOverdue, decimal Amount, string Currency);

public static class LateFeeCalculator
{
    // Calculates a fee of USD 0.50 per day, capped at USD 20.
    public static FeeQuote Calculate(DateOnly dueDate, DateOnly assessedDate)
    {
        var days = Math.Max(0, assessedDate.DayNumber - dueDate.DayNumber);
        return new(days, Math.Min(days * 0.50m, 20.00m), "USD");
    }

    // Converts an instant to a Toronto calendar date.
    public static DateOnly TorontoDate(DateTimeOffset instant) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(
            instant, TimeZoneInfo.FindSystemTimeZoneById("America/Toronto")).DateTime);
}
