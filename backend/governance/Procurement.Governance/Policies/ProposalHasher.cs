using System.Security.Cryptography;
using System.Text;
using Procurement.Governance.Models;

namespace Procurement.Governance.Policies;

/// <summary>SHA-256 hashing of the canonical proposal (INV-03).</summary>
public static class ProposalHasher
{
    /// <summary>The length of a hash string: 64 lower-case hexadecimal characters (the same shape as <c>Order.ContentHash</c>).</summary>
    public const int HashLength = 64;

    /// <summary>SHA-256 of the UTF-8 bytes of the canonical proposal, as lower-case hexadecimal.</summary>
    public static string Compute(GovernanceProposal proposal)
    {
        var canonical = ProposalCanonicalizer.Canonicalize(proposal);
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(canonical));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    /// <summary>Takes the hash that protects the proposal for the rest of governance evaluation.</summary>
    public static SealedProposal Seal(GovernanceProposal proposal) => new(proposal, Compute(proposal));

    /// <summary>True if the text is a well-formed hash (64 lower-case hexadecimal characters).</summary>
    public static bool IsWellFormed(string? hash)
    {
        if (hash is null || hash.Length != HashLength)
        {
            return false;
        }

        foreach (var c in hash)
        {
            var isHex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f');
            if (!isHex)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Compares two hashes in constant time.</summary>
    public static bool AreEqual(string left, string right)
    {
        var a = Encoding.ASCII.GetBytes(left);
        var b = Encoding.ASCII.GetBytes(right);
        return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
    }
}
