// CHG-233 re-review B, new finding 1 (NB1): in RECALCULATE_ALL an unchanged gate row never makes its run the official row,
// so its recalculated evidence set waits (BackfillResultWaitPasses) and is not decided. Ruling: waiting / undecided sets do
// not use the pack budget (Cplm:EvidenceArchive:MaxSetsPerPass); only sets actually packed (added or replaced) do. The probes
// get their own cap per pass (Cplm:EvidenceArchive:BackfillMaxProbesPerPass, default 5000), so a pass stays bounded.
// No database: the pass loop (EvidenceArchiveBackfillRule.WorkPassAsync) with a fake probe.
using FluentAssertions;
using Traverse.CplmApi.Services;
using Xunit;
using Rule = Traverse.CplmApi.Services.EvidenceArchiveBackfillRule;

namespace Traverse.CplmApi.Tests.Backfill;

public sealed class EvidenceArchiveBackfillPassTests
{
    /// <summary>Runs one pass over sets whose outcomes are given in order; returns the counts and the sets probed.</summary>
    private static async Task<(BackfillPassCounts Counts, List<int> Probed)> Pass(IReadOnlyList<BackfillSetOutcome?> outcomes,
        int budget, int cap)
    {
        var probed = new List<int>();
        var counts = await Rule.WorkPassAsync(Enumerable.Range(0, outcomes.Count), budget, cap, i =>
        {
            probed.Add(i);
            return Task.FromResult(outcomes[i]);
        });
        return (counts, probed);
    }

    [Fact]
    public async Task Waiting_sets_ahead_of_a_decided_set_do_not_starve_it()
    {
        // a large re-run that changed little: 600 sets still waiting for their gate row (oldest first), then one whose row changed
        var outcomes = Enumerable.Repeat<BackfillSetOutcome?>(BackfillSetOutcome.Waiting, 600).Append(BackfillSetOutcome.Added).ToList();

        var (counts, probed) = await Pass(outcomes, budget: 500, cap: 5000);

        counts.Added.Should().Be(1, "the decided set is archived in the same pass");
        (counts.Waiting, counts.Probed).Should().Be((600, 601));
        probed.Should().Contain(600);
    }

    [Fact]
    public async Task Probe_cap_bounds_the_sets_checked_in_one_pass()
    {
        var outcomes = Enumerable.Repeat<BackfillSetOutcome?>(BackfillSetOutcome.Waiting, 50).ToList();

        var (counts, probed) = await Pass(outcomes, budget: 500, cap: 20);

        counts.Probed.Should().Be(20);
        probed.Should().Equal(Enumerable.Range(0, 20), "the oldest first, then the pass stops");
    }

    [Fact]
    public async Task Pack_budget_still_bounds_the_sets_packed()
    {
        var outcomes = new BackfillSetOutcome?[]
        {
            BackfillSetOutcome.Added, BackfillSetOutcome.Skipped, BackfillSetOutcome.Replaced, BackfillSetOutcome.Waiting,
            BackfillSetOutcome.Retry, null, BackfillSetOutcome.Added, BackfillSetOutcome.Added,
        };

        var (counts, probed) = await Pass(outcomes, budget: 3, cap: 5000);

        (counts.Added, counts.Replaced, counts.Skipped, counts.Waiting).Should().Be((2, 1, 1, 1));
        probed.Should().Equal(0, 1, 2, 3, 4, 5, 6);   // skipped, waiting, retried and failed probes use no pack budget
    }

    [Fact]
    public async Task No_pack_budget_left_probes_nothing()
    {
        var (counts, probed) = await Pass(new BackfillSetOutcome?[] { BackfillSetOutcome.Waiting, BackfillSetOutcome.Added }, budget: 0, cap: 5000);

        counts.Probed.Should().Be(0, "the live sets used the whole pass");
        probed.Should().BeEmpty();
    }

    [Fact]
    public void Probe_cap_defaults_to_5000()
        => new EvidenceArchiveOptions().BackfillMaxProbesPerPass.Should().Be(5000);
}
