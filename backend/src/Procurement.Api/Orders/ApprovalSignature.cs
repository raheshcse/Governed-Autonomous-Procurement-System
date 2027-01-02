using System.Text;
using AuditLedger.Format;
using Procurement.AuditLedgerWriter;
using Procurement.Core.Domain.Entities;

namespace Procurement.Api.Orders;

/// <summary>
/// The canonical text of one decision and the server's signature over it. Checking it needs the signature to be right AND the text to say the same as the record and the
/// order, so that neither a copied signature nor an edited row passes.
/// </summary>
public static class ApprovalSignature
{
    public const string Schema = "order-decision/1";

    public static void Sign(ApprovalRecord record, Order order, IOrderSigner signer, string correlationId)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(signer);
        record.SigningKeyId = signer.KeyId;
        record.SignedPayload = Payload(record, order, correlationId);
        record.Signature = Convert.ToBase64String(signer.Sign(Encoding.ASCII.GetBytes(record.SignedPayload)));
    }

    public static bool Matches(ApprovalRecord record, Order order, IOrderSigner signer)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(order);
        if (record is not { SignedPayload: { } payload, Signature: { } signature, SigningKeyId: { } keyId, ApproverUserId: { } approver }
            || record.ContentHash != order.ContentHash || record.OrderVersion != order.Version || approver == order.RequesterUserId)
        {
            return false;
        }

        try
        {
            var correlationId = StrictJson.ParseObject(Encoding.UTF8.GetBytes(payload)).GetValueOrDefault("correlationId") as string;
            return correlationId is not null
                && payload == Payload(record, order, correlationId)
                && signer.Verify(keyId, Encoding.ASCII.GetBytes(payload), Convert.FromBase64String(signature));
        }
        catch (Exception ex) when (ex is StrictFormatException or FormatException)
        {
            return false;
        }
    }

    private static string Payload(ApprovalRecord r, Order order, string correlationId) => CanonicalJson.Text(new Dictionary<string, object?>(StringComparer.Ordinal)
    {
        ["schema"] = Schema,
        ["decision"] = r.Decision.ToString(),
        ["orderNumber"] = order.OrderNumber,
        ["version"] = (long)r.OrderVersion,
        ["snapshotHash"] = r.ContentHash,
        ["totalCents"] = order.TotalCents,
        ["currency"] = order.Currency,
        ["requesterUserId"] = order.RequesterUserId,
        ["approverUserId"] = r.ApproverUserId,
        ["approverRole"] = r.ApproverRole,
        ["authorityDepartment"] = r.AuthorityDepartment,
        ["authorityCostCentre"] = r.AuthorityCostCentre,
        ["authorityLimitCents"] = r.AuthorityLimitCents,
        ["governanceDecisionId"] = r.GovernanceDecisionId,
        ["reason"] = r.Comment,
        ["decidedAt"] = Times.Text(OrderJournal.Utc(r.DecidedAtUtc)),
        ["correlationId"] = correlationId,
    });
}
