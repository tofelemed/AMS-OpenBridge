namespace Traverse.IngestionService.Pipeline;

/// <summary>A mode word's class (contracts/mode-vocabulary/v1.json, "classes").</summary>
public enum ModeClass
{
    Automatic,
    Cascade,
    RemoteCascade,
    Supervisory,
    Manual,
    InitializationManual,
    Tracking,
    PrimaryDirect,
    OutOfService,
}

/// <summary>
/// The mode vocabulary the CPLM engine understands, mirrored here so ingestion can
/// tell — at the moment it maps a MODE — whether the value it is about to publish
/// will mean anything downstream.
///
/// Why this exists: the engine's <c>isAutoMode()</c> is binary. Anything it does not
/// recognise is simply "not auto", so a wrong or missing <c>mode_value_map</c> does not
/// error — it silently marks every sample manual and G1 excludes the whole window.
/// That is exactly what happened on the HDPE plant (2026-09-09): the map named CENTUM
/// value 4 as AUT while 1 was the controlling mode, so the entire fleet was excluded
/// while G0 stayed green and the data looked perfectly healthy. Nothing in the chain
/// said a word. This class is the missing word.
///
/// CHG-260: the words and their classes are the copy of contracts/mode-vocabulary/v1.json
/// (ModeVocabularyContractTests reads that file); the engine's copy is
/// src/flink/src/main/java/com/ams/flink/cplm/ModeVocabulary.java. v1 adds RCAS (automatic)
/// and TRK, PRD, O/S, OOS (not automatic); every word recognised before keeps its answer.
/// </summary>
public static class ModeVocabulary
{
    private static readonly IReadOnlyDictionary<string, ModeClass> WordClasses = new Dictionary<string, ModeClass>(StringComparer.Ordinal)
    {
        ["AUTO"] = ModeClass.Automatic, ["AUT"] = ModeClass.Automatic, ["A"] = ModeClass.Automatic,
        ["AUTOMATIC"] = ModeClass.Automatic, ["NORMAL"] = ModeClass.Automatic, ["NORM"] = ModeClass.Automatic,
        ["CAS"] = ModeClass.Cascade, ["CASC"] = ModeClass.Cascade, ["CASCADE"] = ModeClass.Cascade, ["RSP"] = ModeClass.Cascade,
        ["RCAS"] = ModeClass.RemoteCascade,
        ["DDC"] = ModeClass.Supervisory, ["SUP"] = ModeClass.Supervisory, ["SUPERVISORY"] = ModeClass.Supervisory,
        ["MAN"] = ModeClass.Manual, ["MANUAL"] = ModeClass.Manual, ["M"] = ModeClass.Manual, ["LO"] = ModeClass.Manual,
        ["LOCAL"] = ModeClass.Manual, ["OFF"] = ModeClass.Manual, ["ROUT"] = ModeClass.Manual,
        ["IMAN"] = ModeClass.InitializationManual,
        ["TRK"] = ModeClass.Tracking, ["TRACK"] = ModeClass.Tracking,
        ["PRD"] = ModeClass.PrimaryDirect,
        ["O/S"] = ModeClass.OutOfService, ["OOS"] = ModeClass.OutOfService,
    };

    /// <summary>Every word with its class (the contract's "words").</summary>
    public static IReadOnlyDictionary<string, ModeClass> Words => WordClasses;

    /// <summary>True for the classes that count as closed-loop control (the contract's "automatic").</summary>
    public static bool IsAutomaticClass(ModeClass c) =>
        c is ModeClass.Automatic or ModeClass.Cascade or ModeClass.RemoteCascade or ModeClass.Supervisory;

    /// <summary>
    /// The class of a mode value: an exact word, else the engine's AUTO / CASCADE fallback for
    /// compound vendor strings; null when blank, UNKNOWN or not recognised.
    /// </summary>
    public static ModeClass? Classify(string? mode)
    {
        if (string.IsNullOrWhiteSpace(mode)) return null;
        var m = mode.Trim().ToUpperInvariant();
        if (m.Length == 0 || m == "UNKNOWN") return null;
        if (WordClasses.TryGetValue(m, out var c)) return c;
        // The engine's own compound-vendor-string fallback; recognised, if loosely.
        if (m.Contains("AUTO", StringComparison.Ordinal)) return ModeClass.Automatic;
        if (m.Contains("CASCADE", StringComparison.Ordinal)) return ModeClass.Cascade;
        return null;
    }

    /// <summary>
    /// False when the engine would fall through to its substring fallback and treat the
    /// value as not-auto by default rather than by recognition — i.e. the loop will be
    /// excluded and nobody will be told why.
    /// </summary>
    public static bool IsRecognised(string? mode) => Classify(mode) is not null;

    /// <summary>True when the engine will count this mode as closed-loop control.</summary>
    public static bool IsAuto(string? mode) => Classify(mode) is { } c && IsAutomaticClass(c);
}
