namespace Library.Billing;

// The single definition of a valid member ID: exactly six ASCII digits.
public static class PatronId
{
    public static bool IsValid(string? value) => value is { Length: 6 } && value.All(char.IsAsciiDigit);
}
