using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Traverse.IngestionService.Backfill;
using Traverse.IngestionService.Models;
using Traverse.IngestionService.Pipeline;
using Traverse.IngestionService.Services;
using Xunit;

namespace Traverse.Tests.IngestionService.Backfill;

/// <summary>CHG-228 Task 1.5 - the preview: per loop and hour, expected / on the OT side / in our historian / to load.</summary>
public class BackfillPreviewTests
{
    private readonly FakeSources _sources = new();
    private readonly FakeHistorian _ours = new();
    private readonly FakeRegistry _registry = new();
    private readonly FakeRunStore _store = new();

    private BackfillApi Api() => new(_store, _sources, _registry, new BackfillPreviewer(_ours), new FakeRunClock(),
        Bf.Options, new FakeAudit());

    private static T Value<T>(IResult r) => (T)((IValueHttpResult)r).Value!;
    private static int Status(IResult r) => ((IStatusCodeHttpResult)r).StatusCode!.Value;

    [Fact]
    public async Task Preview_counts_expected_onOt_inOurs_per_hour()
    {
        _registry.Loops.Add(Bf.Loop("FIC101"));
        // OT: hour 1 complete (720), hour 2 only its first half (360).
        _sources.History.Points["FIC101"] = Bf.Series(Bf.FromMs - Bf.Hour, Bf.FromMs + Bf.Hour + Bf.Hour / 2);
        // Ours: hour 1 already holds 100 samples, hour 2 none.
        _ours.Add("FIC101", Enumerable.Range(0, 100).Select(i => Bf.FromMs + 1000 + i * 5000L));

        var r = await Api().PreviewAsync(Bf.Request(Bf.From, Bf.From.AddHours(2), "FIC101"), default);

        Status(r).Should().Be(200);
        var p = Value<BackfillPreviewResult>(r);
        p.Skipped.Should().BeEmpty();
        var hours = p.Loops.Single().Hours;
        hours.Should().HaveCount(2);
        hours[0].Should().Be(new PreviewHour("2026-11-27T08:00:00.000Z", 720, 720, 100, 620));
        hours[1].Should().Be(new PreviewHour("2026-11-27T09:00:00.000Z", 720, 360, 0, 360));
    }

    [Fact]
    public async Task Preview_marks_an_hour_we_already_hold_as_nothing_to_load()
    {
        _registry.Loops.Add(Bf.Loop("FIC101"));
        _sources.History.Points["FIC101"] = Bf.Series(Bf.FromMs - Bf.Hour, Bf.FromMs + Bf.Hour);
        _ours.Add("FIC101", Enumerable.Range(0, 720).Select(i => Bf.FromMs + 1000 + i * 5000L));

        var p = Value<BackfillPreviewResult>(await Api().PreviewAsync(Bf.Request(Bf.From, Bf.From.AddHours(1), "FIC101"), default));

        p.Loops.Single().Hours.Single().Should().Be(new PreviewHour("2026-11-27T08:00:00.000Z", 720, 720, 720, 0));
    }

    [Fact]
    public async Task Preview_shows_first_and_last_time_per_loop()
    {
        _registry.Loops.Add(Bf.Loop("FIC101"));
        _sources.History.Points["FIC101"] = Bf.Series(Bf.FromMs + 600_000, Bf.FromMs + 1_200_000); // 08:10 to 08:20

        var p = Value<BackfillPreviewResult>(await Api().PreviewAsync(Bf.Request(Bf.From, Bf.From.AddHours(1), "FIC101"), default));

        var loop = p.Loops.Single();
        loop.FirstOtUtc.Should().Be("2026-11-27T08:10:01.000Z");
        loop.LastOtUtc.Should().Be("2026-11-27T08:19:56.000Z");
    }

    [Fact]
    public async Task Preview_shows_no_times_when_the_OT_side_has_nothing()
    {
        _registry.Loops.Add(Bf.Loop("FIC101"));

        var loop = Value<BackfillPreviewResult>(
            await Api().PreviewAsync(Bf.Request(Bf.From, Bf.From.AddHours(1), "FIC101"), default)).Loops.Single();

        loop.FirstOtUtc.Should().BeNull();
        loop.LastOtUtc.Should().BeNull();
        loop.Hours.Single().Should().Be(new PreviewHour("2026-11-27T08:00:00.000Z", 720, 0, 0, 0));
    }

    [Fact]
    public async Task Preview_skips_retired_loops_with_reason()
    {
        _registry.Loops.Add(Bf.Loop("FIC101"));
        _registry.Loops.Add(Bf.Loop("FIC102", active: false));
        _registry.Loops.Add(Bf.Loop("FIC103", unit: null));

        var p = Value<BackfillPreviewResult>(await Api().PreviewAsync(
            Bf.Request(Bf.From, Bf.From.AddHours(1), "FIC101", "FIC102", "FIC103", "NOPE9"), default));

        p.Loops.Select(l => l.LoopId).Should().Equal("FIC101");
        p.Skipped.Should().BeEquivalentTo(new[]
        {
            new SkippedLoop("FIC102", BackfillPreviewer.RetiredLoop),
            new SkippedLoop("FIC103", BackfillPreviewer.MissingPlace),
            new SkippedLoop("NOPE9", BackfillPreviewer.UnknownLoop),
        });
    }

    [Fact]
    public async Task Preview_uses_the_registry_spelling_and_lists_each_loop_once()
    {
        _registry.Loops.Add(Bf.Loop("FIC101"));

        var p = Value<BackfillPreviewResult>(await Api().PreviewAsync(
            Bf.Request(Bf.From, Bf.From.AddHours(1), "fic101", " FIC101 ", "FIC101"), default));

        p.Loops.Select(l => l.LoopId).Should().Equal("FIC101");
    }

    [Fact]
    public async Task Preview_of_a_partial_hour_expects_only_its_grid_steps()
    {
        _registry.Loops.Add(Bf.Loop("FIC101"));

        var p = Value<BackfillPreviewResult>(await Api().PreviewAsync(
            Bf.Request(Bf.From, Bf.From.AddMinutes(90), "FIC101"), default));

        p.Loops.Single().Hours.Select(h => (h.HourUtc, h.Expected)).Should().Equal(
            ("2026-11-27T08:00:00.000Z", 720), ("2026-11-27T09:00:00.000Z", 360));
    }

    [Fact]
    public async Task Preview_of_a_non_history_source_is_refused()
    {
        var r = await Api().PreviewAsync(new BackfillRequest(Guid.NewGuid(), new[] { "FIC101" }, Bf.From, Bf.From.AddHours(1)), default);
        Status(r).Should().Be(400);
    }

    [Fact]
    public async Task Preview_lists_a_loop_whose_history_does_not_answer_in_time_as_not_checked()
    {
        // CHG-245 (F1, v2.10.2): was a 502 for the whole Check; now the loop is skipped and the answer is still 200.
        _registry.Loops.Add(Bf.Loop("FIC101"));
        _sources.History.CountFails = new TaskCanceledException("HttpClient.Timeout");

        var r = await Api().PreviewAsync(Bf.Request(Bf.From, Bf.From.AddHours(1), "FIC101"), default);

        Status(r).Should().Be(200);
        var p = Value<BackfillPreviewResult>(r);
        p.Loops.Should().BeEmpty();
        p.Skipped.Should().Equal(new SkippedLoop("FIC101", BackfillPreviewer.NotCheckedInTime));
    }

    [Fact]
    public async Task Preview_reports_a_history_that_refuses_the_statement_as_502()
    {
        _registry.Loops.Add(Bf.Loop("FIC101"));
        _sources.History.CountFails = new IotDbException("IoTDB 708: row_limit exceeded", code: 708);

        Status(await Api().PreviewAsync(Bf.Request(Bf.From, Bf.From.AddHours(1), "FIC101"), default)).Should().Be(502);
    }

    [Fact]
    public async Task Preview_reports_a_saved_password_that_cannot_be_read_as_400()
    {
        _sources.OpenFails = new System.Security.Cryptography.CryptographicException("tag mismatch");

        var r = await Api().PreviewAsync(Bf.Request(Bf.From, Bf.From.AddHours(1), "FIC101"), default);

        Status(r).Should().Be(400);
        JsonSerializer.Serialize(((IValueHttpResult)r).Value).Should().Contain("password");
    }

    [Fact]
    public async Task Preview_applies_the_same_range_rules_as_start()
    {
        var r = await Api().PreviewAsync(Bf.Request(Bf.Now.AddMinutes(-70), Bf.Now.AddMinutes(-5), "FIC101"), default);
        Status(r).Should().Be(400);
    }

    [Fact]
    public void Preview_json_has_the_contract_shape()
    {
        var p = new BackfillPreviewResult(
            new[] { new PreviewLoop("FIC101", "a", "b", new[] { new PreviewHour("h", 720, 1, 2, 3) }) },
            new[] { new SkippedLoop("X", "Retired loop") });

        var json = JsonDocument.Parse(JsonSerializer.Serialize(p, new JsonSerializerOptions(JsonSerializerDefaults.Web))).RootElement;

        Keys(json).Should().Equal("loops", "skipped");
        Keys(json.GetProperty("loops")[0]).Should().Equal("loopId", "firstOtUtc", "lastOtUtc", "hours");
        Keys(json.GetProperty("loops")[0].GetProperty("hours")[0]).Should().Equal("hourUtc", "expected", "onOt", "inOurs", "toLoad");
        Keys(json.GetProperty("skipped")[0]).Should().Equal("loopId", "reason");
    }

    [Fact]
    public void Settings_come_from_the_history_source_then_the_live_loop_source()
    {
        var live = new DataSourceRow
        {
            ProfileType = LoopSourceConflicts.LoopProfile, IsActive = true,
            ProfileConfig = new ProfileConfig { LoopIngest = new LoopIngestConfig { GridSeconds = 2 } }.ToJson(),
        };
        var own = new ProfileConfig { LoopIngest = new LoopIngestConfig { GridSeconds = 10 } };

        BackfillSourceFactory.SettingsFor(own, new[] { live }).GridSeconds.Should().Be(10);
        BackfillSourceFactory.SettingsFor(new ProfileConfig(), new[] { live }).GridSeconds.Should().Be(2);
        BackfillSourceFactory.SettingsFor(new ProfileConfig(), Array.Empty<DataSourceRow>()).GridSeconds.Should().Be(5);
    }

    internal static string[] Keys(JsonElement e) => e.EnumerateObject().Select(p => p.Name).ToArray();
}
