// Loop types H1 (CHG-281): reading the Instrumental device export and the dry-run classification. Pure: no database.
using FluentAssertions;
using Traverse.CplmApi.Services.Instruments;
using Xunit;

namespace Traverse.CplmApi.Tests;

public sealed class InstrumentImportTests
{
    private static string Fixture() =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "instrumental-devices-sample.csv"));

    private static InstrumentRecord Rec(string tag, string? model = "EJA110E", string? lifecycle = "OPERATIONAL", string? type = "Flow Transmitter") =>
        new(TagKey.Normalize(tag), tag, "101", type, "Yokogawa", model, "HART", "AREA-100", "U-104", lifecycle, "OK",
            new DateTime(2026, 12, 17, 8, 0, 0, DateTimeKind.Utc));

    private static PlannedRow Row(ImportPlan p, string key) => p.Rows.Single(r => r.TagKey == key && r.Outcome != ImportOutcomes.Rejected);

    [Fact]
    public void Reads_only_the_kept_columns_and_lists_the_ignored_ones()
    {
        var f = InstrumentCsv.Read(Fixture());
        f.MissingColumns.Should().BeEmpty();
        f.IgnoredColumns.Should().BeEquivalentTo("equipment_number", "serial_number", "criticality", "plant", "gps_latitude");
        f.Rows.Should().HaveCount(10, "the blank line is skipped");
        f.Rows.First().Values.Keys.Should().BeEquivalentTo(InstrumentCsv.KeptColumns);
        f.Rows.Single(r => r.Values["device_id"] == "103").Values["manufacturer_name"].Should().Be("Rosemount, Inc.");
    }

    [Fact]
    public void Dry_run_on_an_empty_catalogue_classifies_every_row()
    {
        var p = InstrumentImportPlanner.Plan(InstrumentCsv.Read(Fixture()), new Dictionary<string, InstrumentRecord>());
        p.Counts.Should().Be(new ImportCounts(New: 6, Changed: 0, Unchanged: 0, Decommissioned: 1, Rejected: 3, NotInFile: 0));
        Row(p, "LT_40101").Outcome.Should().Be(ImportOutcomes.Decommissioned);
        Row(p, "TT10302").Record!.TagName.Should().Be("TT 10302", "the key drops spaces; the name is kept as written");
        p.Rows.Where(r => r.Outcome == ImportOutcomes.Rejected).Select(r => r.Reason).Should().SatisfyRespectively(
            r => r.Should().Be("No tag name."),
            r => r.Should().StartWith("Same tag as line 2"),
            r => r.Should().Contain("letters, digits"));
    }

    [Fact]
    public void Health_and_its_time_are_read_and_odd_words_warn_without_rejecting()
    {
        var p = InstrumentImportPlanner.Plan(InstrumentCsv.Read(Fixture()), new Dictionary<string, InstrumentRecord>());
        var fv = Row(p, "FV-10409").Record!;
        fv.ImportedHealth.Should().Be("F");
        fv.ImportedHealthAt.Should().Be(new DateTime(2026, 12, 17, 6, 0, 0, DateTimeKind.Utc));
        Row(p, "PV10320A").Record!.ImportedHealthAt.Should().Be(new DateTime(2026, 12, 16, 10, 0, 0, DateTimeKind.Utc), "no offset = UTC");
        var b = Row(p, "PV10320B");
        b.Outcome.Should().Be(ImportOutcomes.New);
        b.Record!.ImportedHealth.Should().BeNull();
        b.Warnings.Should().ContainSingle().Which.Should().Contain("Strange");
        Row(p, "TT10302").Record!.ImportedHealth.Should().BeNull("empty = not checked");
    }

    [Fact]
    public void Re_import_finds_changed_unchanged_decommissioned_and_devices_not_in_the_file()
    {
        var file = InstrumentCsv.Read(Fixture());
        var first = InstrumentImportPlanner.Plan(file, new Dictionary<string, InstrumentRecord>());
        var catalogue = first.Rows.Where(r => r.Record is not null).ToDictionary(r => r.TagKey!, r => r.Record!);
        catalogue["FV-10409"] = catalogue["FV-10409"] with { ModelNumber = "OLD" };
        catalogue["LT_40101"] = catalogue["LT_40101"] with { LifecycleStatus = "OPERATIONAL" };
        catalogue["XT-999"] = Rec("XT-999");

        var p = InstrumentImportPlanner.Plan(file, catalogue);
        p.Counts.Should().Be(new ImportCounts(New: 0, Changed: 1, Unchanged: 5, Decommissioned: 1, Rejected: 3, NotInFile: 1));
        Row(p, "FV-10409").Changes.Should().ContainKey("model_number").WhoseValue.Should().Be(new FieldChange("OLD", "YVP110"));
        p.NotInFile.Should().Equal("XT-999");
    }

    [Fact]
    public void A_missing_column_keeps_the_stored_value_and_a_blank_cell_clears_it()
    {
        var catalogue = new Dictionary<string, InstrumentRecord> { ["FT-10409"] = Rec("FT-10409") };
        var p = InstrumentImportPlanner.Plan(InstrumentCsv.Read("tag_name,protocol\nFT-10409,\n"), catalogue);
        p.MissingColumns.Should().Contain("model_number");
        var r = Row(p, "FT-10409");
        r.Outcome.Should().Be(ImportOutcomes.Changed);
        r.Changes.Keys.Should().Equal("protocol");
        r.Record!.ModelNumber.Should().Be("EJA110E");
    }

    [Fact]
    public void Semicolons_quotes_and_a_byte_order_mark_are_read()
    {
        var f = InstrumentCsv.Read("﻿Tag_Name;Model_Number\r\n\"FT-1\";\"A \"\"quoted\"\"; model\"\r\n");
        f.Rows.Single().Values["model_number"].Should().Be("A \"quoted\"; model");
    }

    [Fact]
    public void A_file_without_tag_name_or_empty_is_refused_with_a_plain_sentence()
    {
        FluentActions.Invoking(() => InstrumentCsv.Read("device_id,model\n1,x\n"))
            .Should().Throw<InstrumentValidationException>().WithMessage("*tag_name*");
        FluentActions.Invoking(() => InstrumentCsv.Read("")).Should().Throw<InstrumentValidationException>().WithMessage("The file is empty.");
    }

    [Fact]
    public void Health_words_map_to_ne107()
    {
        Ne107.FromWord("Good").Should().Be("OK");
        Ne107.FromWord("maintenance required").Should().Be("M");
        Ne107.FromWord("Out-of-Specification").Should().Be("S");
        Ne107.FromWord("check function").Should().Be("C");
        Ne107.FromWord("FAILURE").Should().Be("F");
        Ne107.FromWord("??").Should().BeNull();
    }

    [Fact]
    public void Tag_key_matches_the_ingestion_rule()
    {
        TagKey.Normalize(" ft 10409 ").Should().Be("FT10409");
        TagKey.IsValid("TV10102-A").Should().BeTrue();
        TagKey.IsValid("PT/10501").Should().BeFalse();
        TagKey.IsValid(new string('A', 65)).Should().BeFalse();
    }
}
