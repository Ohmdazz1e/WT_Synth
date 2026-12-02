using System.IO.Compression;
using WtSynth.Core;

internal static partial class Program
{
    private static async Task ExistingHardlinksAndRestorePoint(string root)
    {
        if (!OperatingSystem.IsWindows() || !FileSystemHelper.SupportsHardLinks(root)) return;
        const string relative = "client/content/shared.grp";
        string target = At(root, "instance");
        string online = At(root, "online");
        string donor = At(online, "content/shared.grp");
        Put(online, "content/shared.grp", "shared asset");
        Directory.CreateDirectory(Path.GetDirectoryName(At(target, relative))!);
        Check(SystemGuards.TryCreateHardLink(At(target, relative), donor, out _), "Hard-link fixture");
        var recipe = await RecipeSerializer.IngestOfflineDirectoryAsync(target, "fixture");
        var pool = new DonorPool();
        await pool.AddDonorDirectoryAsync(online);

        var provider = NullObjectProvider.Instance;
        var plan = Synthesizer.BuildPlan(recipe, pool, provider, target);
        var repeated = await Synthesizer.ExecuteAsync(plan, provider);
        Check(repeated.PreservedHardlinkCount == 1 && repeated.HardlinkedCount == 0, "Existing link was reused in place");
        Check(!(await RestorePoints.PreviewAsync(target)).Conflicts.Any(), "Receipt has a valid restore hash");

        var repair = Synthesizer.BuildPlan(recipe, pool, provider, target, onlyPaths: new HashSet<string> { relative });
        var repaired = await Synthesizer.ExecuteAsync(repair, provider);
        Check(repaired.PreservedHardlinkCount == 0 && repaired.HardlinkedCount == 1, "Explicit repair still writes");
        string snapshot = At(target, $".wtsynth/restore_points/{repaired.RestorePointId}/before/{relative}");
        Check(!File.Exists(snapshot), "Unchanged repair snapshot was reclaimed");

        var forced = Synthesizer.BuildPlan(recipe, pool, provider, target, forceCopy: true);
        var copied = await Synthesizer.ExecuteAsync(forced, provider);
        Check(copied.PreservedHardlinkCount == 0 && copied.CopiedCount == 1, "Force-copy detached the destination");
        Check(SystemGuards.HasSingleHardLink(At(target, relative)), "Destination file is independent");
    }

    private static async Task UnverifiedWritesUseActualRestoreHash(string root)
    {
        const string relative = "client/content/test.grp";
        string source = At(root, "source");
        string target = At(root, "target");
        Put(source, relative, "expected");
        Put(target, relative, "original");
        var recipe = await RecipeSerializer.IngestOfflineDirectoryAsync(source);
        string archive = At(root, "unverified.wtpack");
        await Packager.BuildPackageAsync([(recipe, source)], [], archive, compressionLevel: CompressionLevel.NoCompression);
        long offset;
        using (var reader = WtPackReader.Open(archive)) offset = Entry(reader, recipe, relative).Offset;
        using (var stream = File.OpenWrite(archive))
        {
            stream.Position = offset;
            stream.WriteByte((byte)'X');
        }
        using var pack = WtPackReader.Open(archive);
        var plan = Synthesizer.BuildPlan(recipe, new DonorPool(), pack, target);
        await Synthesizer.ExecuteAsync(plan, pack, verifyExtractedSha256: false, maxParallelism: 2);
        Check(File.ReadAllText(At(target, relative)) == "Xxpected", "Unverified extracted bytes were installed");
        Check(!(await RestorePoints.PreviewAsync(target)).Conflicts.Any(), "Restore point records actual output bytes");
        await RestorePoints.RollbackAsync(target);
        Check(File.ReadAllText(At(target, relative)) == "original", "Rollback restored the pre-operation bytes");
    }

    private static async Task ParallelLargePack(string root)
    {
        string old = At(root, "old");
        string source = At(root, "source");
        WriteV3Fixture(old, source);
        Put(old, "backend/readme.txt", "WOP donor");
        var pool = new DonorPool();
        await pool.AddDonorDirectoryAsync(old);
        const string big = "client/content/big.bin";
        const int blockSize = 1024 * 1024;
        string bigPath = At(source, big);
        byte[] block = new byte[blockSize];
        var random = new Random(344);
        using (var file = File.Create(bigPath))
            for (int i = 0; i < 66; i++)
            {
                random.NextBytes(block.AsSpan(blockSize / 2, blockSize / 3));
                file.Write(block);
            }
        var recipe = await RecipeSerializer.IngestOfflineDirectoryAsync(source);
        var first = await Packager.BuildPackageAsync([(recipe, source)], [pool], At(root, "one.wtpack"),
            password: "fixture", maxParallelism: 1);
        var parallel = await Packager.BuildPackageAsync([(recipe, source)], [pool], At(root, "many.wtpack"),
            password: "fixture", maxParallelism: 4);
        using var one = WtPackReader.Open(first.OutputPath, "fixture");
        using var many = WtPackReader.Open(parallel.OutputPath, "fixture");
        Check(Entry(many, recipe, big).Codec == ObjectCodec.Brotli, "Large Brotli payload was encoded");
        Check(Entry(many, recipe, TexturePath).Codec == ObjectCodec.ZstdTexture, "Texture encoding works with parallel preparation");
        Check(Entry(many, recipe, PatchPath).Codec == ObjectCodec.ZstdPatch, "Delta encoding works with parallel preparation");
        foreach (var entry in recipe.Files.Where(entry => one.Contains(entry.Sha256)))
        {
            var a = Entry(one, recipe, entry.RelPath);
            var b = Entry(many, recipe, entry.RelPath);
            Check((a.Offset, a.CompressedSize, a.Codec) == (b.Offset, b.CompressedSize, b.Codec),
                $"Ordered writer metadata differs for {entry.RelPath}");
        }
        string instance = At(root, "installed");
        await Synthesizer.ExecuteAsync(Synthesizer.BuildPlan(recipe, pool, many, instance), many, maxParallelism: 4);
        foreach (var entry in recipe.Files)
            Check(Hashing.ComputeSha256(At(instance, entry.RelPath)) == entry.Sha256, $"Extracted bytes differ for {entry.RelPath}");

        using var cancellation = new CancellationTokenSource();
        await Throws<OperationCanceledException>(() => Packager.BuildPackageAsync([(recipe, source)], [pool], At(root, "canceled.wtpack"),
            maxParallelism: 4, progress: new InlineProgress(_ => cancellation.Cancel()), ct: cancellation.Token));
        Check(!Directory.EnumerateFiles(root, ".wtsynth-*.tmp").Any(), "Canceled workers disposed spill files");

        using (var file = File.OpenWrite(bigPath)) file.WriteByte(1);
        await Throws<IOException>(() => Packager.BuildPackageAsync([(recipe, source)], [pool], At(root, "stale.wtpack"), maxParallelism: 4));
        Check(!Directory.EnumerateFiles(root, ".wtsynth-*.tmp").Any(), "Failed workers disposed spill files");
    }
}
