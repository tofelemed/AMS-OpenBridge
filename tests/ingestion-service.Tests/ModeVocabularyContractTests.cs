using System.Text;
using System.Text.Json;
using FluentAssertions;
using Traverse.IngestionService.Pipeline;
using Xunit;

namespace Traverse.Tests.IngestionService;

/// <summary>
/// CHG-260: ingestion's mode vocabulary is contracts/mode-vocabulary/v1.json, and no input
/// recognised before v1 changes its answer (RCAS is the one designed change: unrecognised and
/// not auto before, automatic now; the other new words were not auto and stay not auto).
/// The contract is found by walking up from the test's output folder to the repo root.
/// </summary>
public class ModeVocabularyContractTests
{
    // The v2.10.3 ModeVocabulary, verbatim.
    private static readonly HashSet<string> OldAuto = new(StringComparer.Ordinal)
    {
        "AUTO", "AUT", "A", "AUTOMATIC", "NORMAL", "NORM",
        "CAS", "CASC", "CASCADE", "RSP", "DDC", "SUP", "SUPERVISORY",
    };

    private static readonly HashSet<string> OldManual = new(StringComparer.Ordinal)
    {
        "MAN", "MANUAL", "M", "IMAN", "ROUT", "LO", "LOCAL", "OFF", "TRACK",
    };

    private static bool OldIsRecognised(string? mode)
    {
        if (string.IsNullOrWhiteSpace(mode)) return false;
        var m = mode.Trim().ToUpperInvariant();
        if (m.Length == 0 || m == "UNKNOWN") return false;
        if (OldManual.Contains(m) || OldAuto.Contains(m)) return true;
        return m.Contains("AUTO", StringComparison.Ordinal) || m.Contains("CASCADE", StringComparison.Ordinal);
    }

    private static bool OldIsAuto(string? mode)
    {
        if (string.IsNullOrWhiteSpace(mode)) return false;
        var m = mode.Trim().ToUpperInvariant();
        if (m.Length == 0 || m == "UNKNOWN") return false;
        if (OldManual.Contains(m)) return false;
        if (OldAuto.Contains(m)) return true;
        return m.Contains("AUTO", StringComparison.Ordinal) || m.Contains("CASCADE", StringComparison.Ordinal);
    }

    internal static JsonElement Contract()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (var i = 0; dir is not null && i < 10; i++, dir = dir.Parent)
        {
            var f = Path.Combine(dir.FullName, "contracts", "mode-vocabulary", "v1.json");
            if (File.Exists(f)) return JsonDocument.Parse(File.ReadAllText(f)).RootElement.Clone();
        }
        throw new FileNotFoundException("contracts/mode-vocabulary/v1.json not found above " + AppContext.BaseDirectory);
    }

    private static string Snake(ModeClass c)
    {
        var sb = new StringBuilder();
        foreach (var ch in c.ToString())
        {
            if (char.IsUpper(ch) && sb.Length > 0) sb.Append('_');
            sb.Append(char.ToUpperInvariant(ch));
        }
        return sb.ToString();
    }

    private static List<string?> Probes(JsonElement contract)
    {
        var words = new List<string>(OldAuto);
        words.AddRange(OldManual);
        words.AddRange(contract.GetProperty("words").EnumerateObject().Select(p => p.Name));
        var probes = new List<string?>();
        foreach (var w in words.Distinct())
            probes.AddRange(new[] { w, w.ToLowerInvariant(), " " + w + " ", w + "\t" });
        probes.AddRange(new[]
        {
            "", " ", "UNKNOWN", "unknown", " Unknown ", "AUT IMAN", "IMAN AUT", "AUTO-CAS", "Auto-Cas", "AUTO CAS",
            "CASCADE-SLAVE", "MAN-AUTO", "IMAN-TRACK", "AUTOMANUAL", "NOT AUTO", "NO-AUTO", "LOCAL AUTO", "OFFAUTO",
            "CASCADED", "XCASCADEX", "R-CAS", "RCAS1", "CAS2", "AUT/MAN", "MAN/AUT", "O/S AUTO", "OOS-CAS", "TRACKING",
            "PRIMARY", "OUT OF SERVICE", "0", "1", "2", "3", "4", "5", "-1", "AU", "AUTOM", "NOR", "SUPV",
            "﻿AUT", " AUT", "AUT ", "ＡＵＴ", "auto\n", "Cascade Slave", null,
        });
        return probes.Distinct().ToList();
    }

    [Fact]
    public void TheIngestionCopyIsTheContract()
    {
        var c = Contract();
        c.GetProperty("version").GetInt32().Should().Be(1);
        var expected = c.GetProperty("words").EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString());
        var actual = ModeVocabulary.Words.ToDictionary(kv => kv.Key, kv => (string?)Snake(kv.Value));
        actual.Should().BeEquivalentTo(expected);

        var classes = c.GetProperty("classes").EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetProperty("automatic").GetBoolean());
        classes.Should().HaveCount(Enum.GetValues<ModeClass>().Length);
        foreach (var cls in Enum.GetValues<ModeClass>())
            ModeVocabulary.IsAutomaticClass(cls).Should().Be(classes[Snake(cls)], $"the automatic flag of {cls}");

        foreach (var f in c.GetProperty("fallback").GetProperty("contains").EnumerateArray())
        {
            var probe = "X-" + f.GetProperty("text").GetString() + "-Y";
            ModeVocabulary.Classify(probe).Should().NotBeNull();
            Snake(ModeVocabulary.Classify(probe)!.Value).Should().Be(f.GetProperty("class").GetString());
        }
        ModeVocabulary.Classify("AUTO-CASCADE").Should().Be(ModeClass.Automatic, "AUTO is checked first");
    }

    [Fact]
    public void NoAnswerOfBeforeChangesExceptTheNewWords()
    {
        var probes = Probes(Contract());
        var autoChanged = new List<string?>();
        var recognisedChanged = new List<string?>();
        foreach (var p in probes)
        {
            if (ModeVocabulary.IsAuto(p) != OldIsAuto(p)) autoChanged.Add(p);
            if (ModeVocabulary.IsRecognised(p) != OldIsRecognised(p)) recognisedChanged.Add(p);
        }
        probes.Count.Should().BeGreaterThan(100);
        autoChanged.Should().BeEquivalentTo(new[] { "RCAS", "rcas", " RCAS ", "RCAS\t" });
        var newWords = new[] { "RCAS", "TRK", "PRD", "O/S", "OOS" };
        recognisedChanged.Should().OnlyContain(p => p != null && newWords.Contains(p.Trim().ToUpperInvariant()),
            "only the v1 words became recognised");
        recognisedChanged.Should().HaveCount(newWords.Length * 4);
        Console.WriteLine($"MODE_VOCABULARY_INGESTION probes={probes.Count} autoChanged={autoChanged.Count} recognisedChanged={recognisedChanged.Count}");
    }
}
