// 연체료와 Toronto 기준 날짜를 계산합니다.
namespace Library.Billing;

public record FeeQuote(int DaysOverdue, decimal Amount, string Currency);

public static class LateFeeCalculator
{
    // 하루 0.50 USD, 최대 20 USD의 연체료를 계산합니다.
    public static FeeQuote Calculate(DateOnly dueDate, DateOnly assessedDate)
    {
        var days = Math.Max(0, assessedDate.DayNumber - dueDate.DayNumber);
        return new(days, Math.Min(days * 0.50m, 20.00m), "USD");
    }

    // 입력 시각을 Toronto 날짜로 변환합니다.
    public static DateOnly TorontoDate(DateTimeOffset instant) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(
            instant, TimeZoneInfo.FindSystemTimeZoneById("America/Toronto")).DateTime);
}
