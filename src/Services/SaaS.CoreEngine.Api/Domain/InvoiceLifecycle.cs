namespace SaaS.CoreEngine.Api.Domain;

/// <summary>
/// The invoice status machine. Draft is the only editable/erasable state; Paid
/// and Void are terminal. Encoded here rather than inline in the controller so
/// the rules are unit-testable and can't drift between endpoints.
/// </summary>
public static class InvoiceLifecycle
{
    public static bool CanTransition(InvoiceStatus from, InvoiceStatus to) => (from, to) switch
    {
        (InvoiceStatus.Draft, InvoiceStatus.Issued) => true,
        (InvoiceStatus.Draft, InvoiceStatus.Void) => true,
        (InvoiceStatus.Issued, InvoiceStatus.Paid) => true,
        (InvoiceStatus.Issued, InvoiceStatus.Void) => true,
        _ => false,
    };
}

/// <summary>ISO 4217 shape check - the API stores a 3-letter code per invoice and product.</summary>
public static class CurrencyCode
{
    public static bool IsValid(string? value) =>
        value is { Length: 3 } && value.All(char.IsAsciiLetter);
}
