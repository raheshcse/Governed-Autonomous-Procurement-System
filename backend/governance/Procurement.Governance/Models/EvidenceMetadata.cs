namespace Procurement.Governance.Models;

/// <summary>
/// Where a piece of evidence came from and when it was observed. Both parts are required for evidence to be usable:
/// without a source the evidence cannot be audited, and without an observation time its freshness cannot be judged (INV-04).
/// Nullable on purpose: evidence supplied by a provider is untrusted input, and "missing" must be representable so it can fail closed.
/// </summary>
/// <param name="Source">A short name for the provider or system that produced the evidence.</param>
/// <param name="ObservedAt">When the evidence was read from its authoritative source (an absolute time, so there is no time-zone ambiguity).</param>
public sealed record EvidenceMetadata(string? Source, DateTimeOffset? ObservedAt);
