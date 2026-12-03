namespace WtSynth.Core;

/// <summary>
/// Dual-speed integrity verifier against any built-in or externally imported Recipe / SHA-256 table.
/// Distinguishes PASS, USER_DATA (saves/config/mod), OPTIONAL_MISSING (infantry), and real CORRUPTION/MISSING.
/// </summary>
public static class Verifier
{
    public static async Task<VerifyReport> VerifyDirectoryAsync(
        RecipeDocument recipe,
        string targetDirectory,
        VerifyMode mode = VerifyMode.Quick,
        bool strictUserInit = false,
        int maxParallelism = 0,
        IProgress<ProgressUpdate>? progress = null,
        CancellationToken ct = default)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        string root = Path.GetFullPath(targetDirectory);
        int total = recipe.Files.Count;
        long totalBytes = recipe.Files.Where(f => f.Size > 0).Sum(f => f.Size);
        int done = 0;
        long bytesDone = 0;

        var items = new VerifyItem[total];
        int degree = maxParallelism > 0 ? maxParallelism : Math.Clamp(Environment.ProcessorCount, 4, 12);

        await Parallel.ForEachAsync(
            Enumerable.Range(0, total),
            new ParallelOptions { MaxDegreeOfParallelism = degree, CancellationToken = ct },
            (idx, _) =>
            {
                var entry = recipe.Files[idx];
                var (effectiveRole, effectiveGroup) = Classification.ResolveEffectiveClassification(entry);
                string fullPath = Path.Combine(root, entry.RelPath.Replace('/', Path.DirectorySeparatorChar));

                // User-mutable files are allowed to differ unless strict mode requested
                if (!strictUserInit && effectiveRole == FileRole.UserInit)
                {
                    items[idx] = new VerifyItem
                    {
                        RelPath = entry.RelPath,
                        Role = effectiveRole,
                        OptionalGroup = effectiveGroup,
                        Status = VerifyStatus.UserDataSkipped,
                        ExpectedSize = entry.Size,
                        ActualSize = File.Exists(fullPath) ? new FileInfo(fullPath).Length : null,
                        ExpectedSha256 = entry.Sha256
                    };
                }
                else if (!File.Exists(fullPath))
                {
                    items[idx] = new VerifyItem
                    {
                        RelPath = entry.RelPath,
                        Role = effectiveRole,
                        OptionalGroup = effectiveGroup,
                        Status = effectiveRole == FileRole.OptionalDlc ? VerifyStatus.OptionalMissing : VerifyStatus.Missing,
                        ExpectedSize = entry.Size,
                        ActualSize = null,
                        ExpectedSha256 = entry.Sha256
                    };
                }
                else
                {
                    long actualSize = new FileInfo(fullPath).Length;
                    if (entry.Size >= 0 && actualSize != entry.Size)
                    {
                        items[idx] = new VerifyItem
                        {
                            RelPath = entry.RelPath,
                            Role = effectiveRole,
                            OptionalGroup = effectiveGroup,
                            Status = VerifyStatus.SizeMismatch,
                            ExpectedSize = entry.Size,
                            ActualSize = actualSize,
                            ExpectedSha256 = entry.Sha256
                        };
                    }
                    else
                    {
                        bool useQuick = mode == VerifyMode.Quick && !string.IsNullOrEmpty(entry.QuickHash);
                        string actualHash = useQuick
                            ? Hashing.ComputeQuickHash(fullPath, actualSize)
                            : Hashing.ComputeSha256(fullPath);
                        string expectedHash = useQuick ? entry.QuickHash : entry.Sha256;

                        bool ok = actualHash.Equals(expectedHash, StringComparison.OrdinalIgnoreCase);
                        items[idx] = new VerifyItem
                        {
                            RelPath = entry.RelPath,
                            Role = effectiveRole,
                            OptionalGroup = effectiveGroup,
                            Status = ok ? VerifyStatus.Pass : VerifyStatus.HashMismatch,
                            ExpectedSize = entry.Size,
                            ActualSize = actualSize,
                            ExpectedSha256 = entry.Sha256,
                            ActualHash = actualHash
                        };
                    }
                }

                int c = Interlocked.Increment(ref done);
                long b = Interlocked.Add(ref bytesDone, Math.Max(0, entry.Size));
                if (c % 100 == 0 || c == total)
                {
                    progress?.Report(new ProgressUpdate("verify", c, total, b, totalBytes, entry.RelPath));
                }
                return ValueTask.CompletedTask;
            });

        sw.Stop();
        return new VerifyReport
        {
            RecipeId = recipe.RecipeId,
            WopVersion = recipe.WopVersion,
            TargetDirectory = root,
            Mode = mode,
            ElapsedSeconds = Math.Round(sw.Elapsed.TotalSeconds, 2),
            Items = items.ToList()
        };
    }
}
