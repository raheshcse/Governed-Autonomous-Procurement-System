using System.Text;
using System.Text.Json;
using Procurement.Governance.Models;

namespace Procurement.Governance.Policies;

/// <summary>
/// The canonical representation of a proposal (INV-03). Identical logical content always gives identical text.
///
/// Rules (version 1):
///  - A compact JSON object, UTF-8, no insignificant whitespace.
///  - Every field is written, in ordinal (code-point) alphabetical order of its name, so property order never depends on declaration order.
///  - Missing values are written as an explicit JSON null, which is different from an empty string.
///  - Text is normalised to Unicode form C, so visually identical text with a different composition gives the same result. It is not trimmed:
///    different whitespace is different content.
///  - Money and counts are whole JSON integers (cents). There are no floating-point values.
///  - The .NET default JSON escaping is used, so non-ASCII text is written as \uXXXX escapes and the output is plain ASCII.
///  - A <c>canonicalVersion</c> field is included, so a future format change cannot collide with this one.
/// </summary>
public static class ProposalCanonicalizer
{
    /// <summary>The canonical format version.</summary>
    public const int Version = 1;

    /// <summary>Builds the canonical text. Throws <see cref="ArgumentException"/> for text that is not valid Unicode.</summary>
    public static string Canonicalize(GovernanceProposal proposal)
    {
        ArgumentNullException.ThrowIfNull(proposal);

        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = false }))
        {
            writer.WriteStartObject();
            writer.WriteNumber("canonicalVersion", Version);
            Text(writer, "categoryName", proposal.CategoryName);
            Text(writer, "conversationId", proposal.ConversationId);
            Text(writer, "costCentreCode", proposal.CostCentreCode);
            Text(writer, "currency", proposal.Currency);
            Text(writer, "industryCode", proposal.IndustryCode);
            Text(writer, "itemDescription", proposal.ItemDescription);
            Text(writer, "originalRequest", proposal.OriginalRequest);
            writer.WriteNumber("productId", proposal.ProductId);
            Text(writer, "productName", proposal.ProductName);
            Number(writer, "quantity", proposal.Quantity);
            Text(writer, "runId", proposal.RunId);
            Text(writer, "sku", proposal.Sku);
            writer.WriteNumber("supplierId", proposal.SupplierId);
            Text(writer, "supplierName", proposal.SupplierName);
            Number(writer, "totalCents", proposal.TotalCents);
            Text(writer, "unitOfMeasure", proposal.UnitOfMeasure);
            writer.WriteNumber("unitPriceCents", proposal.UnitPriceCents);
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static void Text(Utf8JsonWriter writer, string name, string? value)
    {
        if (value is null)
        {
            writer.WriteNull(name);
        }
        else
        {
            writer.WriteString(name, value.Normalize(NormalizationForm.FormC));
        }
    }

    private static void Number(Utf8JsonWriter writer, string name, long? value)
    {
        if (value is null)
        {
            writer.WriteNull(name);
        }
        else
        {
            writer.WriteNumber(name, value.Value);
        }
    }
}
