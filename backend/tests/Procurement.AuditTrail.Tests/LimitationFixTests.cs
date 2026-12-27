using AuditLedger.Custodian;
using AuditLedger.Format;
using AuditLedger.Verifier;
using Procurement.AuditLedgerWriter;
using Procurement.AuditOps;
using Procurement.Incidents;

namespace Procurement.AuditTrail.Tests;

/// <summary>Limitations L8 and L13 of the technical limitations register, closed in Phase 9.</summary>
public class LimitationFixTests
{
    [Theory]
    [InlineData("the folder itself is a link")]
    [InlineData("a parent folder is a link")]
    [InlineData("a link to a link")]
    [InlineData("the ledger's folder is the link")]
    public async Task L13_Separate_folders_must_really_be_separate(string how)
    {
        await using var w = new TrailWorld();
        await w.DecideManyAsync(1);
        var ledgerFolder = Path.GetDirectoryName(w.LedgerPath)!;
        var link = Path.Combine(w.Folder, "link");
        string other = link, ledger = w.LedgerPath;
        try
        {
            switch (how)
            {
                case "the folder itself is a link": Directory.CreateSymbolicLink(link, ledgerFolder); break;
                case "a parent folder is a link": Directory.CreateSymbolicLink(link, w.Folder); other = Path.Combine(link, "ledger"); break;
                case "a link to a link": Directory.CreateSymbolicLink(link + "2", ledgerFolder); Directory.CreateSymbolicLink(link, link + "2"); break;
                default: Directory.CreateSymbolicLink(link, ledgerFolder); other = ledgerFolder; ledger = Path.Combine(link, "audit.jsonl"); break;
            }
        }
        catch (Exception ex) when (OperatingSystem.IsWindows() && ex is IOException or UnauthorizedAccessException)
        {
            return; // Windows allows links only with developer mode or as an administrator
        }

        Assert.False(DurableFile.SamePath(Path.GetDirectoryName(ledger)!, other));
        Assert.True(DurableFile.SamePlace(Path.GetDirectoryName(ledger)!, other));
        Assert.Equal("CKPT_STORE_NOT_SEPARATE", Assert.Throws<CustodianException>(() => w.Custodian.Checkpoint(TrailWorld.LedgerId, ledger, Path.Combine(other, "c.jsonl"), "c")).Code);
        Assert.Throws<CustodyException>(() => new LedgerCustody(other).Initialise("L9", Path.Combine(Path.GetDirectoryName(ledger)!, "new.jsonl"), DateTimeOffset.UtcNow));
        var (exit, output) = await TrailWorld.RunAsync("AuditLedger.Verifier", null, "--ledger-id", TrailWorld.LedgerId, "--ledger", ledger, "--profile", "LOCAL", "--reports", other);
        Assert.True(exit == 2, output);
        Assert.Equal(["audit.jsonl"], Directory.GetFiles(ledgerFolder).Select(Path.GetFileName).Where(f => !f!.EndsWith(".lock", StringComparison.Ordinal)));
    }

    [Fact]
    public void L13_Different_folders_missing_folders_and_a_circle_of_links_are_handled()
    {
        var folder = Directory.CreateTempSubdirectory("place-").FullName;
        Assert.False(DurableFile.SamePlace(Path.Combine(folder, "a"), Path.Combine(folder, "b")));
        Assert.True(DurableFile.SamePlace(Path.Combine(folder, "a"), Path.Combine(folder, "x", "..", "a")));
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateSymbolicLink(Path.Combine(folder, "a"), Path.Combine(folder, "b"));
            Directory.CreateSymbolicLink(Path.Combine(folder, "b"), Path.Combine(folder, "a"));
            _ = DurableFile.SamePlace(Path.Combine(folder, "a", "c"), Path.Combine(folder, "d")); // ends, and does not throw
        }

        Directory.Delete(folder, true);
    }

    [Fact]
    public async Task L8_An_approval_by_somebody_who_left_does_not_help_to_close_an_incident()
    {
        await using var w = new TrailWorld();
        w.SetUpKeys();
        await w.DecideManyAsync(1);
        w.Custodian.Checkpoint(TrailWorld.LedgerId, w.LedgerPath, w.CheckpointsPath, "c");
        var log = w.Incidents();
        var id = log.Report("CHAIN_HASH_MISMATCH", "test", TrailWorld.LedgerId, "x");
        w.Decide(log, id, ReviewAction.Acknowledge, "alice");
        w.Decide(log, id, ReviewAction.AuthoriseRecovery, "alice");
        w.Decide(log, id, ReviewAction.AuthoriseRecovery, "bob");
        await Task.Delay(20);
        w.Verify(VerificationProfile.Checkpointed);
        AuditOperations.RecordVerification(w.Custody, log, id, w.ReportsFolder);
        w.ChangeKey("bob", KeyState.Retired, DateTimeOffset.UtcNow);

        Assert.Equal("INC_APPROVER_NOT_ACTIVE", Assert.Throws<IncidentRefusedException>(() => w.Decide(log, id, ReviewAction.Close, "alice")).Code);
        Assert.Equal(IncidentState.RecoveryVerified, log.Find(id)!.State);
        Assert.Equal(IncidentState.UnderReview, w.Decide(log, id, ReviewAction.RejectRecovery, "alice").State); // the way on: decide again, with people who are active
    }

    [Fact]
    public async Task L8_With_two_active_people_an_incident_closes_as_before_and_stays_closed_when_one_leaves_later()
    {
        await using var w = new TrailWorld();
        w.SetUpKeys();
        await w.DecideManyAsync(1);
        w.Custodian.Checkpoint(TrailWorld.LedgerId, w.LedgerPath, w.CheckpointsPath, "c");
        var log = w.Incidents();
        var id = log.Report("CHAIN_HASH_MISMATCH", "test", TrailWorld.LedgerId, "x");
        w.Decide(log, id, ReviewAction.Acknowledge, "alice");
        w.Decide(log, id, ReviewAction.AuthoriseRecovery, "alice");
        w.Decide(log, id, ReviewAction.AuthoriseRecovery, "bob");
        await Task.Delay(20);
        w.Verify(VerificationProfile.Checkpointed);
        AuditOperations.RecordVerification(w.Custody, log, id, w.ReportsFolder);
        Assert.Equal(IncidentState.Closed, w.Decide(log, id, ReviewAction.Close, "alice").State);
        await Task.Delay(20);

        w.ChangeKey("bob", KeyState.Retired, DateTimeOffset.UtcNow);

        Assert.Equal(IncidentState.Closed, log.Find(id)!.State);
    }
}
