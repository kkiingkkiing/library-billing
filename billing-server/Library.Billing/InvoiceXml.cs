using System.Globalization;
using System.Xml.Linq;

namespace Library.Billing;

public static class InvoiceXml
{
    public static string Export(IReadOnlyList<InvoiceDetails> invoices, DateTimeOffset? generatedAt = null)
    {
        var root = new XElement("invoices",
            new XAttribute("schemaVersion", "1.1"),
            new XAttribute("generatedAtUtc", (generatedAt ?? DateTimeOffset.UtcNow)
                .ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)),
            invoices.Select(details => ToElement(details)));

        return new XDocument(new XDeclaration("1.0", "utf-8", null), root)
            .ToString(SaveOptions.DisableFormatting);
    }

    private static XElement ToElement(InvoiceDetails details)
    {
        var invoice = details.Invoice;
        var id = $"INV-{invoice.LoanId:D8}";
        var element = new XElement("invoice",
            new XAttribute("invoiceId", id),
            new XElement("loanId", invoice.LoanId),
            new XElement("patronId", invoice.PatronId),
            new XElement("issuedAtUtc", details.IssuedAt),
            new XElement("dueDate", invoice.DueDate),
            new XElement("returnedDate", invoice.ReturnedDate),
            new XElement("daysOverdue", invoice.DaysOverdue),
            new XElement("amount",
                new XAttribute("currency", invoice.Currency),
                invoice.Amount.ToString("F2", CultureInfo.InvariantCulture)),
            new XElement("status", details.Status));

        if (details.Payment is { } payment)
            element.Add(new XElement("payment",
                new XAttribute("requestId", payment.RequestId),
                new XElement("amount",
                    new XAttribute("currency", payment.Currency),
                    payment.Amount.ToString("F2", CultureInfo.InvariantCulture)),
                new XElement("paidAtUtc", payment.PaidAt)));

        // Schema 1.1 adds appended corrections; the original amount and payment are never rewritten.
        foreach (var adjustment in details.Adjustments)
            element.Add(new XElement("adjustment",
                new XAttribute("adjustmentId", adjustment.AdjustmentId),
                new XAttribute("kind", adjustment.Kind),
                new XElement("amount",
                    new XAttribute("currency", adjustment.Currency),
                    adjustment.Amount.ToString("F2", CultureInfo.InvariantCulture)),
                new XElement("reason", adjustment.Reason),
                new XElement("createdAtUtc", adjustment.CreatedAt),
                new XElement("createdBy", adjustment.CreatedBy)));
        element.Add(new XElement("balance", details.Balance.ToString("F2", CultureInfo.InvariantCulture)));
        return element;
    }
}
