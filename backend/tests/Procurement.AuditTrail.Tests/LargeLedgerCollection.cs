namespace Procurement.AuditTrail.Tests;

/// <summary>
/// Test classes that build ledgers of thousands of decisions (tens of megabytes) and time what happens to them. They run on their own, after the other tests of this project:
/// next to dozens of tests that start processes and databases, the times measure the load on the machine and not the writer.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class LargeLedgerCollection
{
    public const string Name = "Large ledgers";
}
