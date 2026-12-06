// Calculates late fees using Toronto calendar dates.
namespace Library.Billing;

public record FeeQuote(int DaysOverdue, decimal Amount, string Currency);

public static class LateFeeCalculator
{
    // Calculates a fee using the policy selected for the invoice.
    public static FeeQuote Calculate(DateOnly dueDate, DateOnly assessedDate, FeePolicy? policy = null)
    {
        policy ??= FeePolicy.Current;
        var days = Math.Max(0, assessedDate.DayNumber - dueDate.DayNumber);
        var amount = Math.Min(days * policy.DailyRateCents, policy.MaximumFeeCents) / 100m;
        return new(days, amount, policy.Currency);
    }

    // Converts an instant to a Toronto calendar date.
    public static DateOnly TorontoDate(DateTimeOffset instant) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(
            instant, TimeZoneInfo.FindSystemTimeZoneById("America/Toronto")).DateTime);
}
