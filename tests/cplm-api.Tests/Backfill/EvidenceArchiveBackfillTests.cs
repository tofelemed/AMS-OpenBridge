// CHG-233 (data-gap backfill, Task 3.5): saved boundary evidence follows a recalculation. A set the recalculation emitted
// (provenance purpose BACKFILL, same boundary_set_id as the live set) takes part ONLY in this rule, and only once the
// official LIVE gate row of its loop / kind / window carries the set's analysis run (that result was stored):
//   no archived set for the boundary, recalculated set COMPLETE -> archived (added); an incomplete one is never added;
//   archived set incomplete, recalculated complete               -> the archived set is replaced (one transaction);
//   anything else (complete archived, kept or pinned, both incomplete) -> nothing changes.
// Incomplete archived set = the archive's own count (missing_count > 0), no artifact at all, OR the set's "Not enough data"
// marker (its G15 decision record says case_state INSUFFICIENT_DATA). Complete = every artifact complete AND the decision
// record present with another case. A gate row not stored yet keeps the set waiting a bounded number of archiver passes.
// Live sets never include BACKFILL manifests. No database here: EvidenceArchiveBackfillDbTests.cs has the Db twins.
using FluentAssertions;
using Traverse.CplmApi.Services;
using Xunit;
using Rule = Traverse.CplmApi.Services.EvidenceArchiveBackfillRule;

namespace Traverse.CplmApi.Tests.Backfill;

public sealed class EvidenceArchiveBackfillTests
{
    internal static ArchivedManifest Manifest(string gate, string kind, string provenance, string readiness = "COMPLETE") =>
        new(Guid.NewGuid(), Guid.NewGuid(), gate, kind, "FUSION", "none", "none", "none", "none", "f64", "[\"x\", \"y\"]",
            "f64le+gzip", 0, 0, 0, 0, EvidenceArchiveSeed.Sha(Array.Empty<byte>()), "[]", readiness, null, provenance, "TRANSIENT",
            false, null, null, new DateTime(2026, 11, 20, 0, 5, 0, DateTimeKind.Utc), null, null, null, null);

    internal static ArchivedManifest Decision(string caseState) =>
        Manifest("G15", "decision_record", $$"""{"emission_reason": "BOUNDARY", "case_state": "{{caseState}}"}""");

    private static readonly Guid Set = Guid.NewGuid(), Run = Guid.NewGuid();

    [Fact]
    public void Complete_set_replaces_archived_incomplete_set()
    {
        Rule.StateOf(exists: true, kept: false, artifactCount: 3, missingCount: 2, caseState: "NO_CALL").Should().Be(ArchivedSetState.Incomplete,
            "the archive's own count: artifacts that were not complete when packed");
        Rule.StateOf(exists: true, kept: false, artifactCount: 4, missingCount: 0, caseState: "INSUFFICIENT_DATA").Should().Be(ArchivedSetState.Incomplete,
            "the set's Not enough data marker");

        Rule.Decide(ArchivedSetState.Incomplete, incomingComplete: true).Should().Be(BackfillArchiveAction.Replace);
        Rule.Decide(ArchivedSetState.Incomplete, incomingComplete: false).Should().Be(BackfillArchiveAction.Skip,
            "an incomplete set never replaces another");
    }

    [Fact]
    public void Complete_archived_set_is_never_replaced()
    {
        Rule.StateOf(exists: true, kept: false, artifactCount: 4, missingCount: 0, caseState: "CONFIRMED_OSCILLATION").Should().Be(ArchivedSetState.Complete);
        Rule.StateOf(exists: true, kept: false, artifactCount: 4, missingCount: 0, caseState: null).Should().Be(ArchivedSetState.Complete,
            "no decision record to say otherwise: kept as it is");
        Rule.StateOf(exists: true, kept: true, artifactCount: 1, missingCount: 3, caseState: "INSUFFICIENT_DATA").Should().Be(ArchivedSetState.Kept,
            "a set kept or pinned for an investigation or an episode is never rewritten");

        foreach (var incoming in new[] { true, false })
        {
            Rule.Decide(ArchivedSetState.Complete, incoming).Should().Be(BackfillArchiveAction.Skip);
            Rule.Decide(ArchivedSetState.Kept, incoming).Should().Be(BackfillArchiveAction.Skip);
        }
    }

    [Fact]
    public void Missing_boundary_takes_only_a_complete_recalculated_set()
    {
        Rule.StateOf(exists: false, kept: false, artifactCount: 0, missingCount: 0, caseState: null).Should().Be(ArchivedSetState.Missing);
        Rule.Decide(ArchivedSetState.Missing, incomingComplete: true).Should().Be(BackfillArchiveAction.Add,
            "spec scenario 2: the missing 06:00 set is written by the recalculation");
        Rule.Decide(ArchivedSetState.Missing, incomingComplete: false).Should().Be(BackfillArchiveAction.Skip,
            "an incomplete recalculated set is never added where no set exists");
    }

    // controller ruling (follow-up): evidence follows the official result. A RECALCULATE_ALL run whose result is the official
    // row replaces even a complete archived set; FILL_GAPS never does. (The archiver checks the row before it decides.)
    [Fact]
    public void Recalculate_all_replaces_a_complete_set_and_fill_gaps_never_does()
    {
        Rule.Decide(ArchivedSetState.Complete, incomingComplete: true, recalculateAll: true).Should().Be(BackfillArchiveAction.Replace);
        Rule.Decide(ArchivedSetState.Complete, incomingComplete: true, recalculateAll: false).Should().Be(BackfillArchiveAction.Skip,
            "FILL_GAPS: a complete archived set is never replaced");
        Rule.Decide(ArchivedSetState.Complete, incomingComplete: false, recalculateAll: true).Should().Be(BackfillArchiveAction.Skip,
            "only a complete set replaces anything");
        Rule.Decide(ArchivedSetState.Kept, incomingComplete: true, recalculateAll: true).Should().Be(BackfillArchiveAction.Skip,
            "a set kept or pinned for an investigation or an episode is never rewritten");
        Rule.Decide(ArchivedSetState.Missing, incomingComplete: false, recalculateAll: true).Should().Be(BackfillArchiveAction.Skip);
    }

    [Fact]
    public void Archived_set_without_artifacts_counts_as_incomplete()
    {
        // every manifest swept between the pending read and the set read: a run row with nothing in it
        Rule.StateOf(exists: true, kept: false, artifactCount: 0, missingCount: 0, caseState: null).Should().Be(ArchivedSetState.Incomplete);
    }

    [Theory]
    [InlineData(0, 4, "NO_CALL", true)]
    [InlineData(1, 4, "NO_CALL", false)]               // an artifact not complete
    [InlineData(0, 4, "INSUFFICIENT_DATA", false)]     // the recalculated window still had too little data
    [InlineData(0, 4, null, false)]                    // no decision record
    [InlineData(0, 0, "NO_CALL", false)]               // nothing to archive
    public void Incoming_set_is_complete_only_with_every_artifact_and_enough_data(int missing, int artifacts, string? caseState, bool complete) =>
        Rule.IsComplete(missing, artifacts, caseState).Should().Be(complete);

    [Fact]
    public void Skipped_gate_row_means_no_archive_change()
    {
        // the result consumer kept the recalculated result out (its row never carries the run): the set waits its passes, then
        // is dropped - at no point may it be archived
        var waits = new BackfillResultWaits(passes: 3);

        Enumerable.Range(0, 3).Select(_ => waits.Check(Set, Run, runStored: false)).Should().OnlyContain(g => g == ResultGate.Wait);
        waits.Check(Set, Run, runStored: false).Should().Be(ResultGate.Drop);
        waits.Waiting.Should().Be(0, "a dropped set is forgotten");
    }

    [Fact]
    public void Gate_row_arriving_later_lets_the_set_through_on_the_next_pass()
    {
        var waits = new BackfillResultWaits(passes: 3);

        waits.Check(Set, Run, runStored: false).Should().Be(ResultGate.Wait, "the result consumer has not stored the row yet");
        waits.Check(Set, Run, runStored: true).Should().Be(ResultGate.Proceed);
        waits.Waiting.Should().Be(0);
    }

    [Fact]
    public void Set_without_a_run_cannot_be_checked_and_is_dropped()
    {
        new BackfillResultWaits(passes: 3).Check(Set, run: null, runStored: false).Should().Be(ResultGate.Drop);
    }

    [Fact]
    public void Waits_of_sets_no_longer_listed_are_forgotten()
    {
        var waits = new BackfillResultWaits(passes: 3);
        var other = Guid.NewGuid();
        waits.Check(Set, Run, false);
        waits.Check(other, Run, false);

        waits.Retain(new[] { (other, (Guid?)Run) });
        waits.Waiting.Should().Be(1);
    }

    [Fact]
    public void Run_stored_means_the_newest_live_row_of_the_window_carries_the_run()
    {
        // the row the screens and the workbench take (BackfillGateSql.FindLive's choice): LIVE / flink, newest first
        EvidenceArchiver.RunStoredSql.Should().Contain("purpose = 'LIVE'").And.Contain("source = 'flink'")
            .And.Contain("ORDER BY g.created_at DESC").And.Contain("analysis_run_id = CAST(@run AS uuid)");
    }

    [Fact]
    public void Case_state_comes_from_the_fusion_decision_record()
    {
        var others = new[] { Manifest("G9", "cycle_polygon", """{"case_state": "NO_CALL"}"""), Manifest("G15", "explanation", "{}") };

        Rule.CaseStateOf(others.Append(Decision("INSUFFICIENT_DATA"))).Should().Be("INSUFFICIENT_DATA");
        Rule.CaseStateOf(others).Should().BeNull("only the G15 decision record states the window's case");
        Rule.CaseStateOf(new[] { Manifest("G15", "decision_record", "not json") }).Should().BeNull();
    }

    [Fact]
    public void Archived_pack_index_tells_the_case_state_without_its_chunks()
    {
        var bytes = EvidenceArchiveSeed.ArtifactBytes(600, 2, 3);
        var chunk = new EvidenceChunkSpec(0, EvidenceArchiveSeed.Sha(bytes), bytes);
        var series = Manifest("G9", "cycle_polygon", "{}") with
            { ChunkCount = 1, TotalBytes = bytes.Length, Sha256 = chunk.Sha256, ChunkSha256 = $"[\"{chunk.Sha256}\"]" };
        var pack = EvidenceArchivePack.Pack(new[] { new ArchivedArtifact(series, new[] { chunk }), new ArchivedArtifact(Decision("INSUFFICIENT_DATA"), Array.Empty<EvidenceChunkSpec>()) });

        var length = EvidenceArchivePack.IndexLength(pack.AsSpan(0, EvidenceArchivePack.HeaderBytes));
        length.Should().BeLessThan(pack.Length - EvidenceArchivePack.HeaderBytes - bytes.Length + 1, "the index comes before the chunk bytes");
        var manifests = EvidenceArchivePack.IndexManifests(pack.AsSpan(0, EvidenceArchivePack.HeaderBytes), pack.AsSpan(EvidenceArchivePack.HeaderBytes, length).ToArray());

        manifests.Select(m => m.GateId).Should().Equal("G9", "G15");
        Rule.CaseStateOf(manifests).Should().Be("INSUFFICIENT_DATA");
        var act = () => EvidenceArchivePack.IndexLength(new byte[EvidenceArchivePack.HeaderBytes]);
        act.Should().Throw<InvalidDataException>();
    }

    [Fact]
    public void Live_sets_never_include_backfill_manifests()
    {
        EvidenceArchiver.LivePendingSql.Should().Contain(Rule.NotBackfill);
        EvidenceArchiver.LiveSetManifestsSql.Should().Contain(Rule.NotBackfill).And.Contain("reconstruction_of IS NULL");
        EvidenceArchiver.LateArrivalsSql.Should().Contain(Rule.NotBackfill);
        // the recalculated set: its own manifests (stored beside a held original or not) plus the originals it matched byte
        // for byte (the reconstruction store keeps those once, analysis_run.manifest identical_evidence)
        EvidenceArchiver.BackfillPendingSql.Should().Contain(Rule.IsBackfill).And.NotContain("reconstruction_of IS NULL");
        EvidenceArchiver.BackfillSetManifestsSql.Should().Contain(Rule.IsBackfill).And.Contain("identical_evidence");
        // one canonical comparison, as BackfillGateRule.IsBackfill (trimmed, any case)
        Rule.IsBackfill.Should().Contain("upper(btrim(");
        Rule.NotBackfill.Should().Contain("upper(btrim(");
    }

    [Fact]
    public void Pinned_check_is_the_archive_keep_predicate()
    {
        EvidenceArchiver.PinnedSql.Should().Contain(EvidenceArchiveKeep.PinnedExpr);
    }

    // final review B-I2: a RECALCULATE_ALL replace of a complete set by the same artifacts (byte for byte: the same sha256
    // values) is skipped, so running the same range again - or deciding the lookback again after a restart - never re-packs
    [Fact]
    public void Identical_set_is_never_packed_again()
    {
        Rule.Decide(ArchivedSetState.Complete, incomingComplete: true, recalculateAll: true, identical: true).Should().Be(BackfillArchiveAction.Skip);
        Rule.Decide(ArchivedSetState.Complete, incomingComplete: true, recalculateAll: true, identical: false).Should().Be(BackfillArchiveAction.Replace);
        Rule.Decide(ArchivedSetState.Incomplete, incomingComplete: true, identical: true).Should().Be(BackfillArchiveAction.Replace,
            "an incomplete archived set gains its missing artifacts");
        Rule.Decide(ArchivedSetState.Missing, incomingComplete: true, identical: true).Should().Be(BackfillArchiveAction.Add);
    }

    [Fact]
    public void Same_artifacts_means_the_same_checksums_each_as_often()
    {
        Rule.SameArtifacts(new[] { "AA", "bb", "cc" }, new[] { "cc", "aa", "BB" }).Should().BeTrue("order and case do not matter");
        Rule.SameArtifacts(new[] { "aa", "bb" }, new[] { "aa", "cc" }).Should().BeFalse("one artifact differs");
        Rule.SameArtifacts(new[] { "aa", "aa" }, new[] { "aa", "bb" }).Should().BeFalse();
        Rule.SameArtifacts(new[] { "aa" }, new[] { "aa", "bb" }).Should().BeFalse("one more artifact");
        Rule.SameArtifacts(null, new[] { "aa" }).Should().BeFalse("no checksums archived: never the same");
        Rule.SameArtifacts(Array.Empty<string>(), Array.Empty<string>()).Should().BeFalse();
    }
}
