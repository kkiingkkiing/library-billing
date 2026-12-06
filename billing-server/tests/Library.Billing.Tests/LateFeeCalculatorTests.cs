using static Library.Billing.Tests.Samples;

namespace Library.Billing.Tests;

public class LateFeeCalculatorTests
{
    [Theory]
    [InlineData(0, 0, "0")]      // due day is free
    [InlineData(-1, 0, "0")]     // early return is free
    [InlineData(3, 3, "1.50")]   // three calendar days
    [InlineData(100, 100, "20")] // capped
    public void Charges_per_calendar_day_up_to_the_cap(int daysAfterDue, int expectedDays, string expectedAmount)
    {
        var quote = LateFeeCalculator.Calculate(Due, Due.AddDays(daysAfterDue));
        Assert.Equal(expectedDays, quote.DaysOverdue);
        Assert.Equal(decimal.Parse(expectedAmount, System.Globalization.CultureInfo.InvariantCulture), quote.Amount);
        Assert.Equal("USD", quote.Currency);
    }

    [Fact]
    public void Uses_the_policy_it_is_given()
    {
        var policy = FeePolicy.Current with { Version = "toronto-calendar-usd-v2", DailyRateCents = 75, MaximumFeeCents = 3000 };
        Assert.Equal(30m, LateFeeCalculator.Calculate(Due, Due.AddDays(100), policy).Amount);
    }

    [Theory]
    [InlineData("2026-11-23T00:30:00Z", "2026-11-22")] // UTC next day is still the Toronto due day
    [InlineData("2026-11-23T04:59:00Z", "2026-11-22")] // 23:59 in Toronto
    [InlineData("2026-11-23T05:00:00Z", "2026-11-23")] // midnight in Toronto
    [InlineData("2026-03-08T07:30:00Z", "2026-03-08")] // daylight saving starts
    public void Converts_instants_to_Toronto_calendar_dates(string instant, string expected)
    {
        Assert.Equal(DateOnly.Parse(expected), LateFeeCalculator.TorontoDate(DateTimeOffset.Parse(instant)));
    }
}
