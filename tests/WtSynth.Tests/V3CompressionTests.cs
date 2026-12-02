using System.Buffers.Binary;
using System.Diagnostics;
using WtSynth.Core;

internal static partial class Program
{
    private const string TexturePath = "client/levels/test.bin";
    private const string PatchPath = "client/patch/content/test.dxp.bin";
    private const string BasePath = "client/content/test.dxp.bin";

    private static void WriteV3Fixture(string source, string target)
    {
        byte[] basis = new byte[3 * 1024 * 1024];
        var random = new Random(913);
        random.NextBytes(basis);
        for (int i = 0; i + 1 < basis.Length; i += 2048)
        {
            basis[i] = 0x81;
            basis[i + 1] = 0x9a;
        }
        byte[] patch = basis.AsSpan(1024 * 1024, 512 * 1024).ToArray();
        random.NextBytes(patch.AsSpan(100_000, 80_000));

        // DDSx header at 20, followed by more than one tile of DXT5 bytes.
        int size = 1024 * 1024 + 16;
        byte[] map = new byte[52 + size];
        "DBLD3x64"u8.CopyTo(map);
        BinaryPrimitives.WriteInt32LittleEndian(map.AsSpan(12), map.Length - 16);
        "tTEXDDSxDXT5"u8.CopyTo(map.AsSpan(16));
        BinaryPrimitives.WriteInt32LittleEndian(map.AsSpan(44), size);
        for (int i = 52; i < map.Length; i++)
            map[i] = (i - 52) % 16 < 8 ? (byte)(i % 253) : (byte)random.Next(256);

        Put(source, "client/config.blk", "config");
        Put(source, "Save/a/profile.json", "personal save");
        Put(source, "wtsynth_state.json", """{"wopVersion":"V1"}""");
        Put(source, "client/obsolete.bin", "old");
        PutBytes(source, BasePath, basis);
        Put(target, BasePath, "updated base");
        PutBytes(target, PatchPath, patch);
        PutBytes(target, TexturePath, map);
    }

    private static async Task V3MigrationAndRecovery(string root)
    {
        string source = At(root, "old");
        string target = At(root, "new");
        WriteV3Fixture(source, target);
        string baseHash = Hashing.ComputeSha256(At(source, BasePath));
        var before = await RecipeSerializer.IngestOfflineDirectoryAsync(source, "V1");
        var after = await RecipeSerializer.IngestOfflineDirectoryAsync(target, "V2");
        string manifest = At(root, "baseline.wtrecipe.br");
        RecipeSerializer.SaveCompressed(before, manifest);
        var manifestBuild = await WopDeltaEngine.BuildDeltaPackageAsync(manifest, target, At(root, "standalone.wtpack"));
        using (var standalone = WtPackReader.Open(manifestBuild.OutputPath))
            Check(Entry(standalone, after, PatchPath).DeltaBase == null, "A manifest-only build retains the complete patch object");

        var build = await WopDeltaEngine.BuildDeltaPackageAsync(source, target, At(root, "upgrade.wtpack"),
            password: "fixture", maxVolumeBytes: 128 * 1024);
        Check(build.VolumeCount > 1, "Fixture spans multiple volumes");
        Check(WtPackReader.Probe(build.OutputPath) is { FormatVersion: 3, IsEncrypted: true }, "Encrypted v3 framing");
        using (var pack = WtPackReader.Open(build.OutputPath, "fixture"))
        {
            Check(Entry(pack, after, TexturePath).Codec == ObjectCodec.ZstdTexture, "Map uses reversible texture codec");
            Check(Entry(pack, after, PatchPath).DeltaBase?.Sha256 == baseHash, "Patch uses the old WOP base");
            var plan = WopDeltaEngine.BuildMigrationPlan(pack, new DonorPool(), source, source);
            Check(plan.MissingCount == 0, "Matching base resolves");

            byte[] original = File.ReadAllBytes(At(source, BasePath));
            original[17] ^= 1;
            PutBytes(source, BasePath, original);
            var badPlan = WopDeltaEngine.BuildMigrationPlan(pack, new DonorPool(), source, source);
            Check(Synthesizer.DescribeMissing(badPlan.FileItems).Single().Contains(baseHash), "Plan describes a changed base");
            await Throws<InvalidDataException>(() => WopDeltaEngine.ApplyMigrationAsync(plan, pack));
            Check(!RestorePoints.NeedsRecovery(source) && !File.Exists(At(source, TexturePath)), "Stale plan failed before writes");
            original[17] ^= 1;
            PutBytes(source, BasePath, original);
        }

        foreach (string phase in new[] { "pack_decode", "synthesize" })
        {
            await InterruptV3Migration(source, build.OutputPath, phase, At(root, phase));
            Check(await RecoverAfterWorkerExit(source), "Interrupted v3 migration was recovered");
            Check(Hashing.ComputeSha256(At(source, BasePath)) == baseHash && !File.Exists(At(source, TexturePath))
                && !File.Exists(At(source, PatchPath)) && !RestorePoints.NeedsRecovery(source), "Recovery restored the old instance");
        }

        WopMigrationResult result;
        using (var pack = WtPackReader.Open(build.OutputPath, "fixture"))
        {
            var plan = WopDeltaEngine.BuildMigrationPlan(pack, new DonorPool(), source, source,
                saveOptions: new SaveInheritanceOptions { BackupBeforeInPlaceUpgrade = true });
            result = await WopDeltaEngine.ApplyMigrationAsync(plan, pack, verifyExtractedSha256: false, maxParallelism: 8);
        }
        foreach (var entry in after.Files.Where(entry => entry.RelPath is BasePath or PatchPath or TexturePath))
            Check(Hashing.ComputeSha256(At(source, entry.RelPath)) == entry.Sha256, "Decoded bytes match the recipe");
        Check(result.BackupPath != null && result.RestorePointId != null, "Created both recovery assets");
        foreach (string volume in build.OutputVolumePaths) File.Delete(volume);
        await UserBackupManager.VerifyAsync(result.BackupPath!);
        await RestorePoints.RollbackAsync(source, result.RestorePointId);
        Check(Hashing.ComputeSha256(At(source, BasePath)) == baseHash && !File.Exists(At(source, PatchPath))
            && !File.Exists(At(source, TexturePath)), "Rollback works after removing the patch volumes");
        Equal(source, "Save/a/profile.json", "personal save");
        Equal(source, "client/obsolete.bin", "old");
    }

    private static async Task<bool> RecoverAfterWorkerExit(string source)
    {
        for (int attempt = 0; ; attempt++)
        {
            try { return await RestorePoints.RecoverAsync(source); }
            catch (IOException ex) when (attempt < 10 && (ex.InnerException?.HResult & 0xffff) == 32)
            {
                await Task.Delay(50);
            }
        }
    }

    private static async Task V3OnlinePackage(string root)
    {
        string old = At(root, "old");
        string target = At(root, "new");
        string online = At(root, "online");
        WriteV3Fixture(old, target);
        PutBytes(online, "content/test.dxp.bin", File.ReadAllBytes(At(old, BasePath)));
        var pool = new DonorPool();
        await pool.AddDonorDirectoryAsync(online);
        var recipe = await RecipeSerializer.IngestOfflineDirectoryAsync(target, "V2");
        var result = await Packager.BuildPackageAsync([(recipe, target)], [pool], At(root, "online.wtpack"));
        using (var pack = WtPackReader.Open(result.OutputPath))
        {
            Check(Entry(pack, recipe, PatchPath).Codec == ObjectCodec.ZstdPatch, "Online pack uses the stripped patch path");
            Check(!WtPackReader.Probe(result.OutputPath).IsEncrypted, "Unencrypted v3 framing");
            string output = At(root, "output");
            var missing = Synthesizer.BuildPlan(recipe, new DonorPool(), pack, output);
            Check(missing.MissingCount == 1, "A delta entry alone does not satisfy the plan");
            var plan = Synthesizer.BuildPlan(recipe, pool, pack, output);
            await Synthesizer.ExecuteAsync(plan, pack, verifyExtractedSha256: false);
            Check(Hashing.ComputeSha256(At(output, PatchPath)) == Entry(pack, recipe, PatchPath).Sha256, "Online delta restored");
        }

        long offset;
        using (var pack = WtPackReader.Open(result.OutputPath))
        {
            var map = Entry(pack, recipe, TexturePath);
            offset = map.Offset + map.CompressedSize / 2;
        }
        using (var file = new FileStream(result.OutputPath, FileMode.Open, FileAccess.ReadWrite))
        {
            file.Position = offset;
            int value = file.ReadByte();
            file.Position = offset;
            file.WriteByte((byte)(value ^ 1));
        }
        using (var pack = WtPackReader.Open(result.OutputPath))
        {
            string output = At(root, "damaged");
            var plan = Synthesizer.BuildPlan(recipe, pool, pack, output);
            await Throws<InvalidDataException>(() => Synthesizer.ExecuteAsync(plan, pack, verifyExtractedSha256: false));
            Check(!RestorePoints.NeedsRecovery(output) && !File.Exists(At(output, BasePath)), "Corrupt v3 data fails before any game write");
        }

        var standalone = await Packager.BuildPackageAsync([(recipe, target)], [pool], At(root, "compatible.wtpack"),
            ReuseMode.AbsoluteCompatibilityStandalone);
        using var independent = WtPackReader.Open(standalone.OutputPath);
        Check(Entry(independent, recipe, PatchPath).DeltaBase == null, "Standalone mode has no external delta dependencies");

        var updatedPool = new DonorPool();
        string updated = At(root, "updated-online");
        byte[] updatedBase = File.ReadAllBytes(At(online, "content/test.dxp.bin"));
        updatedBase[12] ^= 1;
        PutBytes(updated, "content/test.dxp.bin", updatedBase);
        await updatedPool.AddDonorDirectoryAsync(updated);
        var multiSource = await Packager.BuildPackageAsync([(recipe, target)], [pool, updatedPool],
            At(root, "multiple-versions.wtpack"));
        using var shared = WtPackReader.Open(multiSource.OutputPath);
        Check(Entry(shared, recipe, PatchPath).DeltaBase == null, "Each reference pool must provide the same exact base");

        string manifestPath = At(root, "online.wtrecipe.br");
        await RecipeSerializer.ExportPackReferenceManifestAsync(online, manifestPath);
        var withManifest = await Packager.BuildPackageAsync([(recipe, target)], [pool], At(root, "with-manifest.wtpack"),
            referenceManifestPaths: [manifestPath]);
        using var manifestPack = WtPackReader.Open(withManifest.OutputPath);
        Check(Entry(manifestPack, recipe, PatchPath).DeltaBase == null, "Manifest references keep changed files independently decodable");
    }

    private static async Task V3SegmentedUiAndSound(string root)
    {
        const string ui = "client/ui/test.vromfs.bin";
        const string sound = "client/sound/test.bank";
        const string unrelated = "client/sound/unrelated.bank";
        string old = At(root, "old");
        string target = At(root, "new");
        string online = At(root, "online");
        Put(old, "data/active-save.txt", "default");
        var random = new Random(213);
        byte[] baseUi = new byte[33 * 1024 * 1024 + 17];
        random.NextBytes(baseUi);
        byte[] targetUi = (byte[])baseUi.Clone();
        Array.Copy(baseUi, 8 * 1024 * 1024, targetUi, 8 * 1024 * 1024 + 4096, 8 * 1024 * 1024 + 200_000);
        random.NextBytes(targetUi.AsSpan(16 * 1024 * 1024 - 80_000, 160_000));
        PutBytes(old, ui, baseUi);
        PutBytes(online, ui["client/".Length..], baseUi);
        PutBytes(target, ui, targetUi);
        Check(Hashing.ComputeQuickHash(At(old, ui)) == Hashing.ComputeQuickHash(At(target, ui)),
            "Fixture changes bytes outside the sampled regions");
        byte[] soundBytes = new byte[220_123];
        random.NextBytes(soundBytes);
        PutBytes(old, sound, soundBytes);
        PutBytes(online, sound["client/".Length..], soundBytes);
        random.NextBytes(soundBytes.AsSpan(17, 313));
        PutBytes(target, sound, soundBytes);
        random.NextBytes(soundBytes);
        PutBytes(online, unrelated["client/".Length..], soundBytes);
        random.NextBytes(soundBytes);
        PutBytes(target, unrelated, soundBytes);

        var pool = new DonorPool();
        await pool.AddDonorDirectoryAsync(online);
        var recipe = await RecipeSerializer.IngestOfflineDirectoryAsync(target, "V2");
        var result = await Packager.BuildPackageAsync([(recipe, target)], [pool], At(root, "online.wtpack"),
            password: "fixture", maxVolumeBytes: 128 * 1024);
        Check(result.VolumeCount > 1, "New codec works across encrypted split volumes");
        using (var pack = WtPackReader.Open(result.OutputPath, "fixture"))
        {
            Check(Entry(pack, recipe, ui).Codec == ObjectCodec.ZstdSegmentDelta, "UI uses the multi-frame delta");
            Check(Entry(pack, recipe, sound).Codec == ObjectCodec.ZstdSegmentDelta, "Sound uses a single-frame delta");
            Check(Entry(pack, recipe, unrelated).DeltaBase == null, "Incompressible changes remain standalone");
            string output = At(root, "output");
            var missing = Synthesizer.BuildPlan(recipe, new DonorPool(), pack, output);
            Check(missing.MissingCount == 2, "Both base dependencies are visible before installation");
            var plan = Synthesizer.BuildPlan(recipe, pool, pack, output);
            baseUi[^1] ^= 1;
            PutBytes(online, ui["client/".Length..], baseUi);
            await Throws<InvalidDataException>(() => Synthesizer.ExecuteAsync(plan, pack));
            Check(!File.Exists(At(output, ui)) && !File.Exists(At(output, sound)), "Changed base prevents all game writes");
            baseUi[^1] ^= 1;
            PutBytes(online, ui["client/".Length..], baseUi);
            await Synthesizer.ExecuteAsync(plan, pack, verifyExtractedSha256: false);
            CheckFiles(output, recipe);
        }

        var compatible = await Packager.BuildPackageAsync([(recipe, target)], [pool], At(root, "compatible.wtpack"),
            ReuseMode.BetterCompatibilityModelsOnly);
        using (var pack = WtPackReader.Open(compatible.OutputPath))
            Check(Entry(pack, recipe, ui).DeltaBase == null && Entry(pack, recipe, sound).DeltaBase == null,
                "High compatibility still ships independent UI and audio");

        string oldUiHash = Hashing.ComputeSha256(At(old, ui));
        string oldSoundHash = Hashing.ComputeSha256(At(old, sound));
        var migration = await WopDeltaEngine.BuildDeltaPackageAsync(old, target, At(root, "migration.wtpack"));
        using (var pack = WtPackReader.Open(migration.OutputPath))
        {
            Check(Entry(pack, recipe, ui).Codec == ObjectCodec.ZstdSegmentDelta, "Migration can use a local old WOP UI");
            var plan = WopDeltaEngine.BuildMigrationPlan(pack, new DonorPool(), old, old);
            Check(plan.MissingCount == 0, "Both files resolve to the local old WOP at migration time");
            var applied = await WopDeltaEngine.ApplyMigrationAsync(plan, pack);
            Check(applied.RestorePointId != null, "In-place application stores a restore point");
            CheckFiles(old, recipe);
        }
        File.Delete(migration.OutputPath);
        await RestorePoints.RollbackAsync(old);
        Check(Hashing.ComputeSha256(At(old, ui)) == oldUiHash && Hashing.ComputeSha256(At(old, sound)) == oldSoundHash,
            "Rollback restores both bases independently of the delta package");

        static void CheckFiles(string dir, RecipeDocument recipe)
        {
            foreach (var entry in recipe.Files)
                Check(Hashing.ComputeSha256(At(dir, entry.RelPath)) == entry.Sha256, $"{entry.RelPath} restored byte for byte");
        }
    }

    private static async Task InterruptV3Migration(string source, string package, string phase, string signal)
    {
        var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true };
        if (Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(typeof(Program).Assembly.Location);
        foreach (string arg in new[] { "--v3-migration-worker", source, package, phase, signal })
            start.ArgumentList.Add(arg);
        using var worker = Process.Start(start) ?? throw new InvalidOperationException("Unable to start v3 worker.");
        try
        {
            using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            while (!File.Exists(signal) && !worker.HasExited) await Task.Delay(20, wait.Token);
            Check(File.Exists(signal) && RestorePoints.NeedsRecovery(source), "Worker reached " + phase);
        }
        finally
        {
            if (!worker.HasExited) worker.Kill();
            await worker.WaitForExitAsync();
        }
    }

    private static PackedObjectEntry Entry(WtPackReader reader, RecipeDocument recipe, string path)
    {
        string hash = recipe.Files.Single(file => file.RelPath == path).Sha256;
        return reader.TryGetObjectInfo(hash, out var info) ? info! : throw new InvalidOperationException($"Missing object {path}");
    }

    private static void PutBytes(string root, string path, byte[] data)
    {
        string fullPath = At(root, path);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        File.WriteAllBytes(fullPath, data);
    }
}
