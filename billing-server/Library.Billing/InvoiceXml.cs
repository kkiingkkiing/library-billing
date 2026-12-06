using System.Globalization;
using System.Xml.Linq;

namespace Library.Billing;

public static class InvoiceXml
{
    public static string Export(IReadOnlyList<InvoiceDetails> invoices, DateTimeOffset? generatedAt = null)
    {
        var root = new XElement("invoices",
            new XAttribute("schemaVersion", "1.0"),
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

        return element;
    }
}
