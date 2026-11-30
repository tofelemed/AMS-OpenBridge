// F2 (v2.10.1, task F2.2): the rules by which the screen follows the engines' answers to a gate configuration - the newest
// answer per engine over both phases, which deployment is the scope's current one, the plain-words reason a stopped version
// shows, and when a stopped or partial version comes back by itself. Pure helpers, no database.
using System.Text.RegularExpressions;
using FluentAssertions;
using Traverse.CplmApi.Services.Config;
using Xunit;

namespace Traverse.CplmApi.Tests;

public sealed class RestartAnswerRulesTests
{
    private const string Short = "AMS - CPLM Short Feature Engine";
    private const string Fusion = "AMS - CPLM Gate Fusion Engine";
    private static readonly DateTimeOffset T0 = new(2026, 11, 30, 6, 15, 0, TimeSpan.Zero);

    private static WorkerAckView A(string job, string phase, string status, int minute, string hash = "h1", int subtask = 0, string? reason = null) =>
        new(job, subtask, phase, status, hash, "jar-A", "abc", "job-1/p1/cp-1", reason, T0.AddMinutes(minute));

    [Fact]
    public void Newest_answer_wins_over_an_older_prepare_nack()
    {
        // lab 43faaa45: an old run NACKed the PREPARE; this run applied the version
        var acks = new[] { A(Short, "PREPARE", "NACK", 0, reason: "CATALOGUE_MISMATCH: x"), A(Short, "APPLY", "ACK", 5) };
        ConfigDeploymentService.Answers(acks).Should().ContainSingle().Which.Phase.Should().Be("APPLY");
        ConfigDeploymentService.Stopped(acks).Should().BeEmpty();

        // the other way round: a newer refusal stops it, whichever phase it came in
        var refused = new[] { A(Short, "APPLY", "ACK", 0), A(Short, "PREPARE", "NACK", 5, reason: "UNSIGNED: x") };
        ConfigDeploymentService.Stopped(refused).Should().ContainSingle().Which.Phase.Should().Be("PREPARE");

        // each subtask answers for itself
        var subtasks = new[] { A(Short, "APPLY", "ACK", 5, subtask: 0), A(Short, "APPLY", "NACK", 1, subtask: 1) };
        ConfigDeploymentService.Answers(subtasks).Should().HaveCount(2);
        ConfigDeploymentService.Stopped(subtasks).Should().ContainSingle().Which.SubtaskIndex.Should().Be(1);

        // the same instant: APPLY comes after PREPARE in the protocol
        var tie = new[] { A(Short, "APPLY", "ACK", 3), A(Short, "PREPARE", "NACK", 3) };
        ConfigDeploymentService.Answers(tie).Should().ContainSingle().Which.Phase.Should().Be("APPLY");
    }

    [Fact]
    public void Current_follows_the_config_active_row_and_without_one_the_newest_verified_marker()
    {
        Guid d = Guid.NewGuid(), other = Guid.NewGuid();
        // with a row: the row decides, nothing else
        ConfigDeploymentService.IsCurrent(d, true, d, other, false).Should().BeTrue();
        ConfigDeploymentService.IsCurrent(d, true, other, d, true).Should().BeFalse("the row names another deployment");
        ConfigDeploymentService.IsCurrent(d, true, null, d, true).Should().BeFalse("a row without a deployment id names none");
        // without a row (CHG-223: a verified "use the plant-wide settings" version leaves none)
        ConfigDeploymentService.IsCurrent(d, false, null, d, true).Should().BeTrue();
        ConfigDeploymentService.IsCurrent(d, false, null, other, true).Should().BeFalse("a newer deployment of the scope verified");
        ConfigDeploymentService.IsCurrent(d, false, null, d, false).Should().BeFalse("only a marker that is still in force is current without a row");
    }

    [Theory]
    [InlineData("CATALOGUE_CHANGED: approved under catalogue 8bbcbbbb7da0, this build carries aee93593abcd; UNKNOWN_PROPERTY: 'G9.x' is not in the catalogue",
        "this software version changed the list of settings", "Deploy a corrected version.")]
    [InlineData("CATALOGUE_MISMATCH: bundle validated against catalogue 8bbcbbbb7da0, this build carries aee93593abcd",
        "this software version changed the list of settings", "Deploy a corrected version.")]
    [InlineData("UNKNOWN_PROPERTY: 'G9.x' in the LOOP layer is not in the catalogue", "a setting it uses no longer exists", "Deploy a corrected version.")]
    [InlineData("OUT_OF_BOUNDS: 'G4.activity_warn_ratio' = 9.0 above 5.0", "a value is outside what this software version allows", "Deploy a corrected version.")]
    [InlineData("TYPE: 'G4.activity_warn_ratio' must be a number, got STRING", "a value is outside what this software version allows", "Deploy a corrected version.")]
    [InlineData("ENUM: 'G1.mode' = 'X' is not one of [A, B]", "a value is outside what this software version allows", "Deploy a corrected version.")]
    [InlineData("HASH_MISMATCH: the bundle content does not hash to 1234; OUT_OF_BOUNDS: 'G4.x' = 9.0 above 5.0",
        "a value is outside what this software version allows", "Deploy a corrected version.")]
    [InlineData("UNSIGNED: the signature does not verify with this worker's key", "the engines could not confirm who sent it (security key)", "Start a new change with the same settings and submit it for approval.")]
    [InlineData("PARSE_ERROR: Unexpected character ('x')", "the engines could not read it", "Start a new change with the same settings and submit it for approval.")]
    [InlineData("HASH_MISMATCH: the bundle content does not hash to 1234", "the engines could not apply it", "Deploy a corrected version.")]
    [InlineData(null, "the engines could not apply it", "Deploy a corrected version.")]
    public void Each_engine_reason_maps_to_its_plain_sentence(string? raw, string cause, string then)
    {
        ConfigDeploymentService.PlainCause(raw).Should().Be((cause, then));
        // fix round 1 (I1): the same version cannot be deployed again once its 72 h approval expired, nor approved again while
        // ACTIVATION_FAILED - every instruction must lead to a new version with its own approval
        then.Should().BeOneOf("Deploy a corrected version.", "Start a new change with the same settings and submit it for approval.");
    }

    [Fact]
    public void Stopped_reason_is_in_plain_words()
    {
        var stopped = new[] { A(Short, "APPLY", "NACK", 0, reason: "OUT_OF_BOUNDS: 'G4.activity_warn_ratio' = 9.0 above 5.0"),
                              A(Fusion, "APPLY", "NACK", 2, reason: "UNSIGNED: x") };
        var shown = ConfigDeploymentService.StopReason(stopped, afterVerification: true);
        shown.Should().Be("Stopped after the engines restarted on 30 Nov 06:15 UTC: a value is outside what this software version allows. Deploy a corrected version.");
        ConfigDeploymentService.StopReason(stopped, afterVerification: false)
            .Should().Be("Stopped on 30 Nov 06:15 UTC, before it was confirmed: a value is outside what this software version allows. Deploy a corrected version.");
        Regex.IsMatch(shown, "[A-Z]{2,}_[A-Z]").Should().BeFalse("no engine code on screen");

        // the raw reasons stay for the audit: every engine, its phase and its own words
        var raw = ConfigDeploymentService.RawReasons(stopped);
        raw.Should().Contain(Short).And.Contain("OUT_OF_BOUNDS: 'G4.activity_warn_ratio' = 9.0 above 5.0").And.Contain(Fusion).And.Contain("UNSIGNED: x").And.Contain("APPLY");
    }

    [Fact]
    public void Reapply_needs_every_required_member_and_no_later_deployment()
    {
        var required = new[] { Short, Fusion };
        var applied = new[] { A(Short, "PREPARE", "ACK", 0), A(Short, "APPLY", "ACK", 1), A(Fusion, "APPLY", "ACK", 9), A("observer", "PREPARE", "ACK", 2) };
        ConfigDeploymentService.CanReapply(applied, required, "h1", false).Should().BeTrue();
        ConfigDeploymentService.CanReapply(applied, required, "h1", true).Should().BeFalse("a later deployment of the scope was created");
        ConfigDeploymentService.CanReapply(applied.Where(a => a.JobName != Fusion).ToList(), required, "h1", false).Should().BeFalse("one required engine never answered");
        ConfigDeploymentService.CanReapply(applied.Append(A(Fusion, "APPLY", "ACK", 9, hash: "h2", subtask: 1)).ToList(), required, "h1", false)
            .Should().BeFalse("an engine applied another hash");
        ConfigDeploymentService.CanReapply(applied.Append(A(Fusion, "PREPARE", "ACK", 10, subtask: 1)).ToList(), required, "h1", false)
            .Should().BeFalse("one subtask has not applied it");
        ConfigDeploymentService.CanReapply(applied.Append(A(Fusion, "APPLY", "NACK", 10)).ToList(), required, "h1", false).Should().BeFalse("an engine refuses it");
        ConfigDeploymentService.CanReapply(new[] { A(Short, "PREPARE", "ACK", 0), A(Fusion, "PREPARE", "ACK", 0) }, required, "h1", false)
            .Should().BeFalse("the APPLY was never sent");
        ConfigDeploymentService.CanReapply(applied, Array.Empty<string>(), "h1", false).Should().BeFalse("no required member");
    }

    [Fact]
    public void A_taken_effective_millisecond_moves_to_the_first_free_one_after_it()
    {
        ConfigDeploymentService.FirstFreeMillisecond(1000, new HashSet<long>()).Should().Be(1000, "nothing holds the time");
        ConfigDeploymentService.FirstFreeMillisecond(1000, new HashSet<long> { 999, 1001 }).Should().Be(1000, "only an equal millisecond is a tie");
        ConfigDeploymentService.FirstFreeMillisecond(1000, new HashSet<long> { 1000 }).Should().Be(1001);
        ConfigDeploymentService.FirstFreeMillisecond(1000, new HashSet<long> { 1000, 1001, 1003 }).Should().Be(1002, "the first free one, never an earlier time");
    }
}
