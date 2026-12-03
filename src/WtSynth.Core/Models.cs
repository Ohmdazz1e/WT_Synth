using System.Text.Json.Serialization;

namespace WtSynth.Core;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum PackKind
{
    /// <summary>Standard offline package built to synthesize WOP from official online War Thunder.</summary>
    FullOnlineSynthesis,

    /// <summary>Delta upgrade or downgrade package built from two different WOP versions.</summary>
    WopDeltaPatch
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ReuseMode
{
    /// <summary>Smaller package size: reuse all exact-matching files from online donors.</summary>
    SmallerSizeAllMatching,

    /// <summary>Better compatibility: only reuse exact-matching 3D model/texture packages (.grp/.dxp.bin under content/ &amp; content.hq/).</summary>
    BetterCompatibilityModelsOnly,

    /// <summary>Absolute compatibility: bundle/extract all required files independently with zero mandatory online-client dependency (100% cross-major-version compatible).</summary>
    AbsoluteCompatibilityStandalone
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum FileRole
{
    Shell,
    ClientCore,
    ClientAsset,
    OptionalDlc,
    UserInit
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum VerifyMode
{
    Quick,
    FullSha256
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum VerifyStatus
{
    Pass,
    UserDataSkipped,
    OptionalMissing,
    Missing,
    SizeMismatch,
    HashMismatch
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum PlanAction
{
    ReuseHardlink,
    ReuseCopy,
    ExtractFromProvider,
    KeepExistingUserInit,
    SkipOptional,
    MissingUnresolved
}

public sealed class RecipeDocument
{
    public int SchemaVersion { get; set; } = 1;
    public string RecipeId { get; set; } = "";
    public string WopVersion { get; set; } = "";
    public string EngineVersion { get; set; } = "";
    public string GeneratedAtUtc { get; set; } = "";
    public string? SourceDescription { get; set; }
    public string? Signature { get; set; }
    public Dictionary<string, string> Metadata { get; set; } = new();
    public List<RecipeFileEntry> Files { get; set; } = new();

    [JsonIgnore]
    public long TotalBytes => Files.Sum(f => f.Size);
}

public sealed class RecipeFileEntry
{
    /// <summary>Path relative to the WOP root directory, using forward slashes (e.g. client/win64/aces.exe).</summary>
    public string RelPath { get; set; } = "";
    public long Size { get; set; }
    public string QuickHash { get; set; } = "";
    public string Sha256 { get; set; } = "";
    public FileRole Role { get; set; }
    public string? OptionalGroup { get; set; }
}

public sealed class DonorSourceInfo
{
    public string Label { get; set; } = "";
    public string RootPath { get; set; } = "";
    public string? DetectedVersion { get; set; }
    public bool IsWopRoot { get; set; }
    public bool HasContentHq { get; set; }
    public int FileCount { get; set; }
    public long TotalBytes { get; set; }
}

public sealed class DonorFileRecord
{
    public string FullPath { get; set; } = "";
    /// <summary>Relative to game client root (e.g. content/base/...) or WOP root.</summary>
    public string RelPath { get; set; } = "";
    public long Size { get; set; }
    public long LastWriteUtcTicks { get; set; }
    public string QuickHash { get; set; } = "";
    public string? Sha256 { get; set; }
    public string VolumeRoot { get; set; } = "";
}

public sealed class PlanItem
{
    public RecipeFileEntry Entry { get; set; } = null!;
    public PlanAction Action { get; set; }
    public string? DonorFullPath { get; set; }
    public bool MatchedByContentAddress { get; set; }
    public long CompressedProviderBytes { get; set; }
    internal string? DeltaBasePath { get; set; }
    internal string? ProviderIssue { get; set; }
}

public enum HardlinkFallbackReason { ForceCopy, Standalone, UnsupportedFilesystem, CrossVolume }

public sealed record CopyPlanDiagnostics(IReadOnlyDictionary<HardlinkFallbackReason, long> CopyBytesByReason,
    long SameDiskCopyBytes, bool? TargetHasSeekPenalty)
{
    public IEnumerable<string> FormatHints()
    {
        foreach (var (reason, bytes) in CopyBytesByReason)
        {
            string label = reason switch
            {
                HardlinkFallbackReason.ForceCopy => L.T("core.copy.reason.force_copy"),
                HardlinkFallbackReason.Standalone => L.T("core.copy.reason.standalone"),
                HardlinkFallbackReason.UnsupportedFilesystem => L.T("core.copy.reason.unsupported_fs"),
                HardlinkFallbackReason.CrossVolume => L.T("core.copy.reason.cross_volume"),
                _ => reason.ToString()
            };
            yield return L.F("core.copy.hint.reason", label, Hashing.FormatBytes(bytes));
        }
        if (SameDiskCopyBytes > 0)
            yield return L.F("core.copy.hint.same_disk", Hashing.FormatBytes(SameDiskCopyBytes));
    }
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum MissingSkipPolicy
{
    /// <summary>Default strict mode: refuse execution if any required file is missing.</summary>
    Disallow,

    /// <summary>Plan A: allow skipping missing non-core assets (ClientAsset / OptionalDlc / UserInit), but block if Shell or ClientCore files are missing.</summary>
    AllowNonCoreOnly,

    /// <summary>Allow skipping all missing files (including Shell / ClientCore) after explicit force confirmation.</summary>
    AllowAll
}

public sealed record SkippedMissingFileRecord(
    string RelPath,
    FileRole Role,
    string? OptionalGroup,
    long Size,
    string Sha256,
    bool IsCore,
    string? Reason);

public sealed class SynthesisPlan
{
    internal bool IsTargetedRepair { get; set; }
    internal string? OperationOverride { get; set; }
    public CopyPlanDiagnostics? CopyDiagnostics { get; internal set; }
    public string RecipeId { get; set; } = "";
    public string WopVersion { get; set; } = "";
    public string EngineVersion { get; set; } = "";
    public string TargetDirectory { get; set; } = "";
    public ReuseMode ReuseMode { get; set; } = ReuseMode.SmallerSizeAllMatching;
    public bool IncludeOptionalInfantry { get; set; }
    public List<string> EnabledOptionalGroups { get; set; } = new();
    public List<string> AutoSkippedOptionalGroups { get; set; } = new();
    public bool ForceCopyInsteadOfHardlink { get; set; }
    public bool OverwriteExistingUserInit { get; set; }
    public int CompatFallbackToDonorCount { get; set; }
    public List<DonorSourceInfo> Donors { get; set; } = new();
    public List<PlanItem> Items { get; set; } = new();

    public int HardlinkCount => Items.Count(i => i.Action == PlanAction.ReuseHardlink);
    public long HardlinkBytes => Items.Where(i => i.Action == PlanAction.ReuseHardlink).Sum(i => i.Entry.Size);
    public int CopyCount => Items.Count(i => i.Action == PlanAction.ReuseCopy);
    public long CopyBytes => Items.Where(i => i.Action == PlanAction.ReuseCopy).Sum(i => i.Entry.Size);
    public int ContentRecoveredCount => Items.Count(i => i.MatchedByContentAddress);
    public long ContentRecoveredBytes => Items.Where(i => i.MatchedByContentAddress).Sum(i => i.Entry.Size);
    public int ExtractCount => Items.Count(i => i.Action == PlanAction.ExtractFromProvider);
    public long ExtractBytes => Items.Where(i => i.Action == PlanAction.ExtractFromProvider).Sum(i => i.Entry.Size);
    public int SkipOptionalCount => Items.Count(i => i.Action == PlanAction.SkipOptional);
    public long SkipOptionalBytes => Items.Where(i => i.Action == PlanAction.SkipOptional).Sum(i => i.Entry.Size);
    public int KeepUserInitCount => Items.Count(i => i.Action == PlanAction.KeepExistingUserInit);
    public int MissingCount => Items.Count(i => i.Action == PlanAction.MissingUnresolved);
    public long MissingBytes => Items.Where(i => i.Action == PlanAction.MissingUnresolved).Sum(i => i.Entry.Size);
    public int CoreMissingCount => Items.Count(i => i.Action == PlanAction.MissingUnresolved
        && Classification.IsCoreRole(Classification.ResolveEffectiveClassification(i.Entry).Role));
    public long CoreMissingBytes => Items.Where(i => i.Action == PlanAction.MissingUnresolved
        && Classification.IsCoreRole(Classification.ResolveEffectiveClassification(i.Entry).Role)).Sum(i => i.Entry.Size);
    public int NonCoreMissingCount => MissingCount - CoreMissingCount;
    public long NonCoreMissingBytes => MissingBytes - CoreMissingBytes;

    /// <summary>Estimated additional disk bytes required on target drive (hardlinks take 0 extra data bytes).</summary>
    public long EstimatedDiskBytesNeeded => CopyBytes + ExtractBytes;
}

public sealed class VerifyItem
{
    public string RelPath { get; set; } = "";
    public FileRole Role { get; set; }
    public string? OptionalGroup { get; set; }
    public VerifyStatus Status { get; set; }
    public long ExpectedSize { get; set; }
    public long? ActualSize { get; set; }
    public string ExpectedSha256 { get; set; } = "";
    public string? ActualHash { get; set; }
}

public sealed class VerifyReport
{
    public string RecipeId { get; set; } = "";
    public string WopVersion { get; set; } = "";
    public string TargetDirectory { get; set; } = "";
    public VerifyMode Mode { get; set; }
    public double ElapsedSeconds { get; set; }
    public List<VerifyItem> Items { get; set; } = new();

    public int PassCount => Items.Count(i => i.Status == VerifyStatus.Pass);
    public int UserDataSkippedCount => Items.Count(i => i.Status == VerifyStatus.UserDataSkipped);
    public int OptionalMissingCount => Items.Count(i => i.Status == VerifyStatus.OptionalMissing);
    public int ProblemCount => Items.Count(i =>
        i.Status is VerifyStatus.Missing or VerifyStatus.SizeMismatch or VerifyStatus.HashMismatch);
    public bool IsHealthy => ProblemCount == 0;
}

public readonly record struct ProgressUpdate(
    string Phase,
    int Completed,
    int Total,
    long BytesProcessed,
    long TotalBytes,
    string? CurrentItem = null);
