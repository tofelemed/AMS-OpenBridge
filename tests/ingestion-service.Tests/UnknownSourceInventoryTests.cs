using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Traverse.IngestionService.Pipeline;
using Traverse.IngestionService.Services;
using Xunit;

namespace Traverse.Tests.IngestionService;

public class UnknownSourceInventoryTests
{
    [Fact]
    public void Aggregates_counts_per_config_reason_source()
    {
        var inv = new UnknownSourceInventory();
        var cfg = Guid.NewGuid();
        for (var i = 0; i < 5; i++)
            inv.Record(cfg, "LOOP_NOT_REGISTERED", "HDPE|FCS0101|FIC99999",
                "OT/HDPE/FCS0101/Flow/FIC99999/PIDParams/PV", """{"value":1}"""u8.ToArray());
        inv.Record(cfg, "UNKNOWN_PARAMETER", "FIC10302|XYZ", "OT/.../XYZ", """{"value":2}"""u8.ToArray());

        var rows = inv.DrainPending();
        Assert.Equal(2, rows.Count);
        var loops = rows.Single(r => r.Reason == "LOOP_NOT_REGISTERED");
        Assert.Equal(5, loops.MessageCount);
        Assert.Equal("HDPE|FCS0101|FIC99999", loops.SourceKey);
        Assert.Equal("""{"value":1}""", loops.LastPayload);
        Assert.Empty(inv.DrainPending()); // drained
    }

    [Fact]
    public void Different_configs_do_not_merge()
    {
        var inv = new UnknownSourceInventory();
        inv.Record(Guid.NewGuid(), "LOOP_NOT_REGISTERED", "K", "t", "{}"u8.ToArray());
        inv.Record(Guid.NewGuid(), "LOOP_NOT_REGISTERED", "K", "t", "{}"u8.ToArray());
        Assert.Equal(2, inv.DrainPending().Count);
    }

    [Fact]
    public void Truncates_oversized_source_keys_to_column_limit()
    {
        var inv = new UnknownSourceInventory();
        inv.Record(Guid.NewGuid(), "UNKNOWN_PARAMETER", new string('x', 400), "t", "{}"u8.ToArray());
        Assert.True(inv.DrainPending().Single().SourceKey.Length <= 256);
    }

    // CHG-454: an unregistered loop's payload is no longer parsed on the message path, so the list itself must make sure
    // that whatever arrives fits the JSONB column. One row it refuses would block every flush after it.
    public static readonly TheoryData<string, bool> Payloads = new()
    {
        { """{"value":1}""", true },
        { "[1,2]", true },
        { "", false },
        { "not json", false },
        { """{"value":1""", false },                       // cut off, though it starts like JSON
        { "nul \0 inside", false },
        { """{"a":"\u0000"}""", false },                   // valid JSON that JSONB refuses
        { """{"a":"\ud800"}""", false },
    };

    [Theory]
    [MemberData(nameof(Payloads))]
    public void Every_payload_becomes_json_the_column_accepts(string payload, bool verbatim)
    {
        var inv = new UnknownSourceInventory();
        inv.Record(Guid.NewGuid(), "LOOP_NOT_REGISTERED", "K", "t", Encoding.UTF8.GetBytes(payload));

        var stored = inv.DrainPending().Single().LastPayload!;
        using var doc = JsonDocument.Parse(stored);
        if (verbatim) Assert.Equal(payload, stored);
        else Assert.Equal(JsonValueKind.String, doc.RootElement.GetProperty("raw").ValueKind);
        // what PostgreSQL refuses: an unescaped-backslash NUL or half a surrogate pair
        Assert.DoesNotMatch(@"(?<!\\)(\\\\)*\\u(0000|[dD][89a-fA-F])", stored);
        // a flush that keeps failing hands the text back each time: it must not be wrapped again and grow
        Assert.Equal(stored, UnknownSourceInventory.ToJson(Encoding.UTF8.GetBytes(stored)));
    }

    private sealed class FakeStore : IUnknownSourceStore
    {
        public readonly List<IReadOnlyList<UnknownSourceRow>> Written = new();
        public Func<IReadOnlyList<UnknownSourceRow>, Exception?> Fail = _ => null;
        public Task UpsertBatchAsync(IReadOnlyList<UnknownSourceRow> rows, CancellationToken ct)
        {
            if (Fail(rows) is { } ex) throw ex;
            Written.Add(rows);
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task A_payload_the_database_refuses_costs_the_payload_never_the_counts()
    {
        var inv = new UnknownSourceInventory();
        inv.Record(Guid.NewGuid(), "LOOP_NOT_REGISTERED", "GOOD", "t", "{}"u8.ToArray());
        inv.Record(Guid.NewGuid(), "LOOP_NOT_REGISTERED", "BAD", "t", """{"v":1e200000}"""u8.ToArray());
        var store = new FakeStore
        {
            Fail = rows => rows.Any(r => r.LastPayload is { } p && p.Contains("1e200000"))
                ? new PostgresException("value overflows numeric format", "ERROR", "ERROR", "22003") : null,
        };

        await inv.FlushAsync(store, NullLogger.Instance, CancellationToken.None);

        Assert.Equal(new[] { "BAD", "GOOD" }, store.Written.Single().Select(r => r.SourceKey).OrderBy(k => k));
        Assert.All(store.Written.Single(), r => Assert.Null(r.LastPayload));
        Assert.Empty(inv.DrainPending());
    }

    [Fact]
    public async Task An_unreachable_database_keeps_counts_and_payload_for_the_next_flush()
    {
        var inv = new UnknownSourceInventory();
        var id = Guid.NewGuid();
        inv.Record(id, "LOOP_NOT_REGISTERED", "K", "t", """{"value":1}"""u8.ToArray());
        var store = new FakeStore { Fail = _ => new NpgsqlException("down") };
        await inv.FlushAsync(store, NullLogger.Instance, CancellationToken.None);
        inv.Record(id, "LOOP_NOT_REGISTERED", "K", "t", """{"value":2}"""u8.ToArray());

        store.Fail = _ => null;
        await inv.FlushAsync(store, NullLogger.Instance, CancellationToken.None);

        var row = Assert.Single(store.Written.Single());
        Assert.Equal(2, row.MessageCount);
        Assert.Equal("""{"value":2}""", row.LastPayload);
    }
}
