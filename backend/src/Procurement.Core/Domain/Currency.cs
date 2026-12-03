namespace Procurement.Core.Domain;

/// <summary>
/// Version 1 uses a single currency. All money values in the system are whole cents of this currency.
/// (For example 123456 means NZ$1,234.56.)
/// </summary>
public static class Currency
{
    public const string Code = "NZD";
}
