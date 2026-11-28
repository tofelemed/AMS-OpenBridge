// CHG-233 / CHG-235 final review B, minors triaged "fix before merge" that need no database:
//   minor 8  the condition / response topic guards' drop counters reach /health (BackfillTopicDrops);
//   minor 7  a recalculated response event whose row was not written rolls its transaction back: nothing is inserted and
//            nothing replaced (the Db twin, BackfillResponseNotWrittenDbTests, drives the writer against the tables).
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Traverse.CplmApi.BackgroundServices;
using Traverse.CplmApi.Services.Backfill;
using Xunit;

namespace Traverse.CplmApi.Tests.Backfill;

public sealed class BackfillFinalReviewMinorTests
{
    private const string LiveTopic = "traverse.cpa.clpm.condition.v1";
    private const string BackfillTopic = "traverse.cpa.clpm.condition.backfill.v1";

    [Fact]
    public void Topic_guard_drop_counters_are_listed_for_health()
    {
        var drops = new BackfillTopicDrops();
        var conditions = new BackfillTopicGuard("conditions", LiveTopic, BackfillTopic, NullLogger.Instance, drops);
        var response = new BackfillTopicGuard("response", "traverse.cpa.clpm.response.results.v1",
            "traverse.cpa.clpm.response.results.backfill.v1", NullLogger.Instance, drops);

        conditions.Classify(LiveTopic, backfillRecord: true);
        conditions.Classify(LiveTopic, backfillRecord: true);
        conditions.Classify(BackfillTopic, backfillRecord: false);
        response.Classify("traverse.cpa.clpm.response.results.v1", backfillRecord: false);

        drops.Snapshot().Should().Equal(new Dictionary<string, BackfillTopicDropCounts>
        {
            ["conditions"] = new(LiveOnBackfillDropped: 1, BackfillOnLiveDropped: 2),
            ["response"] = new(0, 0),
        });
    }

    [Fact]
    public void Guard_without_a_registry_still_counts()
    {
        var guard = new BackfillTopicGuard("conditions", LiveTopic, BackfillTopic, NullLogger.Instance);
        guard.Classify(BackfillTopic, backfillRecord: false).Should().Be(BackfillRoute.DropLiveOnBackfillTopic);
        guard.LiveOnBackfillDropped.Should().Be(1);
        guard.Consumer.Should().Be("conditions");
    }

    [Fact]
    public void Response_event_not_written_replaces_nothing()
    {
        var old = new StoredResponseEvent(Guid.NewGuid(), Guid.NewGuid(), 1_000, 2_000, "CENSORED", "SOURCE_GAP", null, false);
        var replace = new BackfillResponseDecision(BackfillResponseAction.Replace, new[] { old }, "gap-censored event replaced");

        var result = BackfillResponseRule.NotWritten(replace);

        result.Action.Should().Be(BackfillResponseAction.Skip);
        result.Replaced.Should().BeEmpty("the deletes are rolled back with the missing insert");
        result.Reason.Should().Contain("not written").And.Contain("gap-censored event replaced");
    }

    [Fact]
    public void Response_consumers_take_the_registry_from_the_container()
    {
        // the hosted services build their guards with the singleton registry (an optional constructor parameter)
        typeof(CplmConditionConsumerService).GetConstructors().Single().GetParameters()
            .Should().Contain(p => p.ParameterType == typeof(BackfillTopicDrops) && p.HasDefaultValue);
        typeof(CplmResponseConsumerService).GetConstructors().Single().GetParameters()
            .Should().Contain(p => p.ParameterType == typeof(BackfillTopicDrops) && p.HasDefaultValue);
    }
}
