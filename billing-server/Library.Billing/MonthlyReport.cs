using System.Globalization;

namespace Library.Billing;

public sealed record MonthlyInvoiceRow(string InvoiceId, int LoanId, string PatronId,
    string IssuedAtUtc, decimal Amount, string Currency, string Status);
public sealed record MonthlyPaymentRow(string RequestId, string InvoiceId, int LoanId,
    string PaidAtUtc, decimal Amount, string Currency);
public sealed record CurrencyMonthlyReport(string Currency, decimal OpeningBalance,
    decimal Billed, decimal Discounts, decimal Payments, decimal ClosingBalance,
    IReadOnlyList<MonthlyInvoiceRow> Invoices, IReadOnlyList<MonthlyPaymentRow> PaymentDetails);
public sealed record MonthlyReport(DateOnly PeriodStart, DateOnly PeriodEndExclusive,
    string TimeZone, IReadOnlyList<CurrencyMonthlyReport> Currencies);

public static class MonthlyReportCalculator
{
    private static readonly TimeZoneInfo Toronto = TimeZoneInfo.FindSystemTimeZoneById("America/Toronto");

    public static MonthlyReport Create(IReadOnlyList<InvoiceDetails> allInvoices,
        DateOnly periodStart, DateOnly periodEndExclusive)
    {
        if (periodEndExclusive <= periodStart)
            throw new ArgumentException("Report end must be after its start.", nameof(periodEndExclusive));

        var rows = allInvoices.GroupBy(x => x.Invoice.Currency, StringComparer.Ordinal)
            .OrderBy(x => x.Key, StringComparer.Ordinal)
            .Select(group => CreateCurrencyReport(group.Key, group.ToArray(), periodStart, periodEndExclusive))
            .ToArray();
        return new(periodStart, periodEndExclusive, "America/Toronto", rows);
    }

    private static CurrencyMonthlyReport CreateCurrencyReport(string currency,
        IReadOnlyList<InvoiceDetails> invoices, DateOnly start, DateOnly endExclusive)
    {
        if (invoices.Any(x => x.Payment is { } payment && payment.Currency != currency))
            throw new InvalidOperationException("Invoice and payment currencies do not match.");

        var opening = invoices.Sum(x =>
            (InvoiceDate(x.IssuedAt) < start ? x.Invoice.Amount : 0m)
            - (x.Payment is { } payment && PaymentDate(payment.PaidAt) < start ? payment.Amount : 0m));
        var billedInvoices = invoices.Where(x => InPeriod(InvoiceDate(x.IssuedAt), start, endExclusive))
            .OrderBy(x => x.IssuedAt, StringComparer.Ordinal).ThenBy(x => x.Invoice.LoanId).ToArray();
        var periodPayments = invoices.Where(x => x.Payment is { } payment
                && InPeriod(PaymentDate(payment.PaidAt), start, endExclusive))
            .Select(x => (Details: x, Payment: x.Payment!))
            .OrderBy(x => x.Payment.PaidAt, StringComparer.Ordinal)
            .ThenBy(x => x.Payment.RequestId, StringComparer.Ordinal).ToArray();

        var billed = billedInvoices.Sum(x => x.Invoice.Amount);
        var payments = periodPayments.Sum(x => x.Payment.Amount);
        return new(currency, opening, billed, 0m, payments, opening + billed - payments,
            billedInvoices.Select(x => new MonthlyInvoiceRow($"INV-{x.Invoice.LoanId:D8}",
                x.Invoice.LoanId, x.Invoice.PatronId, x.IssuedAt, x.Invoice.Amount,
                x.Invoice.Currency, x.Status)).ToArray(),
            periodPayments.Select(x => new MonthlyPaymentRow(x.Payment.RequestId,
                $"INV-{x.Details.Invoice.LoanId:D8}", x.Payment.LoanId, x.Payment.PaidAt,
                x.Payment.Amount, x.Payment.Currency)).ToArray());
    }

    private static bool InPeriod(DateOnly date, DateOnly start, DateOnly endExclusive) =>
        date >= start && date < endExclusive;

    private static DateOnly InvoiceDate(string value) => TorontoDate(value);
    private static DateOnly PaymentDate(string value) => TorontoDate(value);

    private static DateOnly TorontoDate(string value)
    {
        var instant = DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
        return DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(instant, Toronto).DateTime);
    }
}
