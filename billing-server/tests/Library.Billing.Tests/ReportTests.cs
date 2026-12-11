using System.Xml.Linq;
using static Library.Billing.Tests.Samples;

namespace Library.Billing.Tests;

public sealed class ReportTests : IDisposable
{
    private readonly TempDatabase db = new();
    private InvoiceStore Store => db.Store;
    private static readonly DateTimeOffset ExportTime = DateTimeOffset.Parse("2026-12-01T12:00:00-05:00");
    public void Dispose() => db.Dispose();

    [Fact]
    public void XML_export_includes_every_invoice()
    {
        Store.CreateOrGet(Invoice());
        Store.CreateOrGet(Invoice(2, "654321"));
        Store.CreateOrGet(Invoice(3, amount: 0) with { DaysOverdue = 0 });
        Store.Pay(1, Key(), 1.5m, "USD");

        var root = XDocument.Parse(InvoiceXml.Export(Store.ListAll(), ExportTime)).Root!;
        var loanIds = root.Elements("invoice").Select(invoice => (int)invoice.Element("loanId")!).OrderBy(id => id);
        Assert.Equal(new[] { 1, 2, 3 }, loanIds);
    }

    [Fact]
    public void XML_export_has_stable_identifiers_amounts_and_payments()
    {
        Store.CreateOrGet(Invoice());
        var payment = Store.Pay(1, Key(), 1.5m, "USD");
        var root = XDocument.Parse(InvoiceXml.Export(Store.ListAll(), ExportTime)).Root!;
        var invoice = Assert.Single(root.Elements("invoice"));
        Assert.Equal("1.1", (string?)root.Attribute("schemaVersion"));
        Assert.Equal("2026-12-01T17:00:00.0000000+00:00", (string?)root.Attribute("generatedAtUtc"));
        Assert.Equal("INV-00000001", (string?)invoice.Attribute("invoiceId"));
        Assert.Equal("2026-11-23", (string?)invoice.Element("returnedDate"));
        Assert.Equal(("USD", "1.50"), ((string?)invoice.Element("amount")?.Attribute("currency"), (string?)invoice.Element("amount")));
        Assert.Equal("paid", (string?)invoice.Element("status"));
        Assert.Equal(payment.RequestId, (string?)invoice.Element("payment")?.Attribute("requestId"));
    }

    [Fact]
    public void XML_export_escapes_user_controlled_text()
    {
        var escaped = XDocument.Parse(InvoiceXml.Export(
            [new InvoiceDetails(Invoice(patron: "A&B<"), null, "2026-11-23T17:00:00Z")], ExportTime));
        Assert.Equal("A&B<", (string?)escaped.Root!.Element("invoice")!.Element("patronId"));
    }

    [Fact]
    public void XML_export_lists_adjustments_and_the_balance()
    {
        Store.CreateOrGet(Invoice());
        Store.Adjust(1, new(Key(), "waiver", 0.5m, "USD", "Returned <on time> & undamaged"));
        var invoice = XDocument.Parse(InvoiceXml.Export(Store.ListAll(), ExportTime)).Root!.Element("invoice")!;
        Assert.Equal("Returned <on time> & undamaged", (string?)invoice.Element("adjustment")!.Element("reason"));
        Assert.Equal("1.00", (string?)invoice.Element("balance"));
    }

    [Fact]
    public void XML_export_includes_every_adjustment_on_an_invoice()
    {
        Store.CreateOrGet(Invoice());
        Store.Adjust(1, new(Key(), "waiver", 0.5m, "USD", "Partial waiver"));
        Store.Pay(1, Key(), 1m, "USD");
        Store.Adjust(1, new(Key(), "refund", 0.4m, "USD", "First refund"));
        Store.Adjust(1, new(Key(), "refund", 0.6m, "USD", "Final refund"));

        var invoice = XDocument.Parse(InvoiceXml.Export(Store.ListAll(), ExportTime)).Root!.Element("invoice")!;
        var reasons = invoice.Elements("adjustment").Select(adjustment => (string?)adjustment.Element("reason")).OrderBy(reason => reason);
        Assert.Equal(new[] { "Final refund", "First refund", "Partial waiver" }, reasons);
    }

    [Fact]
    public void Monthly_report_reconciles_billing_payments_and_corrections()
    {
        foreach (var id in new[] { 20, 21, 22, 23, 24 }) Store.CreateOrGet(Invoice(id, "555555"));
        AdjustmentRequest Adj(string kind, decimal amount) => new(Key(), kind, amount, "USD", "Billing correction");
        Store.Adjust(20, Adj("waiver", 0.50m));
        Store.Pay(20, Key(), 1.00m, "USD");
        Store.Adjust(20, Adj("refund", 0.40m));
        Store.Adjust(20, Adj("refund", 0.60m));
        Store.Adjust(21, Adj("void", 1.50m));
        Store.Adjust(22, Adj("waiver", 1.50m));
        Store.Adjust(23, Adj("void", 1.50m));
        var month = DateOnly.FromDateTime(DateTime.UtcNow);
        var start = new DateOnly(month.Year, month.Month, 1).AddMonths(-1);
        var report = Assert.Single(MonthlyReportCalculator.Create(Store.List("555555"), start, start.AddMonths(3)).Currencies);
        Assert.Equal((0m, 7.50m, 6.00m, 1.00m, 1.00m, 1.50m),
            (report.OpeningBalance, report.Billed, report.Discounts, report.Payments, report.Refunds, report.ClosingBalance));
        Assert.Equal(6, report.AdjustmentDetails.Count);
        Assert.Equal(Store.List("555555").Sum(x => x.Balance), report.ClosingBalance);
    }

    [Fact]
    public void Earlier_activity_lands_in_the_opening_balance()
    {
        Store.CreateOrGet(Invoice(20, "555555"));
        Store.CreateOrGet(Invoice(21, "555555"));
        Store.Adjust(21, new(Key(), "void", 1.50m, "USD", "Billing correction"));
        var start = new DateOnly(DateTime.UtcNow.Year, DateTime.UtcNow.Month, 1).AddMonths(2);
        var later = Assert.Single(MonthlyReportCalculator.Create(Store.List("555555"), start, start.AddMonths(1)).Currencies);
        Assert.Equal((1.50m, 0m, 0m, 1.50m), (later.OpeningBalance, later.Billed, later.Discounts, later.ClosingBalance));
    }
}
