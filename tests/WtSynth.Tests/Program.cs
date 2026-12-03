using System.Diagnostics;
using System.IO.Compression;
using WtSynth.Core;

internal static partial class Program
{
    private static async Task<int> Main(string[] args)
    {
        if (args is ["--v3-migration-worker", var instance, var package, var milestone, var signalPath])
        {
            using var reader = WtPackReader.Open(package, "fixture");
            var plan = WopDeltaEngine.BuildMigrationPlan(reader, new DonorPool(), instance, instance);
            await WopDeltaEngine.ApplyMigrationAsync(plan, reader, maxParallelism: 1,
                progress: new InlineProgress(update =>
                {
                    if (update.Phase != milestone || update.Completed != 1) return;
                    File.WriteAllText(signalPath, update.CurrentItem);
                    using var hold = new ManualResetEventSlim();
                    hold.Wait(TimeSpan.FromSeconds(25));
                }));
            return 0;
        }

        if (args is ["--restore-worker", var root, var backup, var signal])
        {
            await UserBackupManager.RestoreAsync(backup, root, new BackupRestoreOptions(Accounts: ["a"], SafetyBackup: false),
                new InlineProgress(update =>
                {
                    if (update.Phase != "backup_restore" || update.Completed != 1) return;
                    File.WriteAllText(signal, "first file committed");
                    using var hold = new ManualResetEventSlim();
                    hold.Wait(TimeSpan.FromSeconds(30));
                }));
            return 0;
        }

        string? filter = args is ["--filter", var name] ? name : null;
        (string Name, Func<string, Task> Run)[] tests =
        [
            (nameof(ArchiveRoundTrip), ArchiveRoundTrip),
            (nameof(ArchiveRetention), ArchiveRetention),
            (nameof(DamagedArchive), DamagedArchive),
            (nameof(UnsafeArchiveRejected), UnsafeArchiveRejected),
            (nameof(InterruptedRestore), InterruptedRestore),
            (nameof(UpgradeTemplateFailure), UpgradeTemplateFailure),
            (nameof(MigrationRestorePoint), MigrationRestorePoint),
            (nameof(RepairAndHistory), RepairAndHistory),
            (nameof(ExternalHardLink), ExternalHardLink),
            (nameof(SnapshotLinkAndCancellation), SnapshotLinkAndCancellation),
            (nameof(InsufficientSpace), InsufficientSpace),
            (nameof(ExistingHardlinksAndRestorePoint), ExistingHardlinksAndRestorePoint),
            (nameof(UnverifiedWritesUseActualRestoreHash), UnverifiedWritesUseActualRestoreHash),
            (nameof(ParallelLargePack), ParallelLargePack),
            (nameof(V3MigrationAndRecovery), V3MigrationAndRecovery),
            (nameof(V3OnlinePackage), V3OnlinePackage),
            (nameof(OnlinePackReferenceManifest), OnlinePackReferenceManifest),
            (nameof(ManifestExtensionNormalizationAndOnlineManifestGuard), ManifestExtensionNormalizationAndOnlineManifestGuard),
            (nameof(OfflineDecalCacheBundled), OfflineDecalCacheBundled),
            (nameof(OptionalGroupsStrictSkipAndNoHalfBakedInfantry), OptionalGroupsStrictSkipAndNoHalfBakedInfantry),
            (nameof(SkipMissingPolicyAndReceiptRecording), SkipMissingPolicyAndReceiptRecording),
            (nameof(V3SegmentedUiAndSound), V3SegmentedUiAndSound),
            (nameof(IgnoreBackupStorage), IgnoreBackupStorage),
            (nameof(SignedUpdateDownload), SignedUpdateDownload),
            (nameof(RejectInvalidUpdate), RejectInvalidUpdate),
            (nameof(LocalizationCatalogParity), LocalizationCatalogParity),
            (nameof(ExternalLocalePackInterface), ExternalLocalePackInterface),
            (nameof(LocalizationCoreDualCultureSmoke), LocalizationCoreDualCultureSmoke)
        ];
        int failed = 0;
        foreach (var test in tests.Where(test => filter == null || test.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)))
        {
            string fixture = Directory.CreateTempSubdirectory("WtSynth.Tests-").FullName;
            var watch = Stopwatch.StartNew();
            try
            {
                await test.Run(fixture).WaitAsync(TimeSpan.FromMinutes(1));
                Console.WriteLine($"PASS {test.Name} ({watch.ElapsedMilliseconds} ms)");
            }
            catch (Exception ex)
            {
                failed++;
                Console.Error.WriteLine($"FAIL {test.Name}: {ex}");
            }
            finally
            {
                Directory.Delete(fixture, recursive: true);
            }
        }
        return failed == 0 ? 0 : 1;
    }

    private static async Task OnlinePackReferenceManifest(string root)
    {
        string original = At(root, "online");
        string modified = At(root, "modified-wop");
        const string model = "client/content/common.grp";
        const string changed = "client/content/changed.grp";
        const string core = "client/aces.vromfs.bin";
        Put(original, "content/common.grp", "same");
        Put(original, "content/changed.grp", "old");
        Put(original, "aces.vromfs.bin", "core");
        Put(original, "Replays/private.wrpl", "private");
        Put(modified, model, "same");
        Put(modified, changed, "new");
        Put(modified, core, "core");

        string manifestPath = At(root, "online.wtrecipe.br");
        var manifest = await RecipeSerializer.ExportPackReferenceManifestAsync(original, manifestPath);
        Check(manifest.Files.Count == 3 && manifest.Files.Any(file => file.RelPath == model), "Online paths are normalized for WOP");

        var recipe = await RecipeSerializer.IngestOfflineDirectoryAsync(modified);
        var scan = await DiffFileManager.ScanOnlinePackDiffsAsync([modified], [], ReuseMode.SmallerSizeAllMatching, false,
            referenceManifestPaths: [manifestPath]);
        Check(scan.UnchangedOrMatchedCount == 1 && scan.Items.All(file => file.RelPath != model), "Preview excludes reusable manifest file");
        Check(scan.Items.Single(file => file.RelPath == changed).Category == DiffFileCategory.ContentDiff, "Same-size changes require matching SHA-256");

        var build = await Packager.BuildPackageAsync([(recipe, modified)], [], At(root, "online.wtpack"),
            referenceManifestPaths: [manifestPath]);
        Check(build.SkippedByDonorCount == 1 && build.PackedUniqueObjects == 2, "Manifest reuse keeps changed files and required core files");
        var pool = new DonorPool();
        await pool.AddDonorDirectoryAsync(original);
        using var pack = WtPackReader.Open(build.OutputPath);
        string output = At(root, "output");
        var plan = Synthesizer.BuildPlan(recipe, pool, pack, output);
        await Synthesizer.ExecuteAsync(plan, pack);
        Equal(output, model, "same");
        Equal(output, changed, "new");

        string wopOriginal = At(root, "original-wop");
        Put(wopOriginal, model, "old model");
        Put(wopOriginal, "Save/account/private.db", "private");
        string wopManifestPath = At(root, "original-wop.wtrecipe.br");
        var wopManifest = await RecipeSerializer.ExportPackReferenceManifestAsync(wopOriginal, wopManifestPath);
        Check(wopManifest.Files.Count == 1 && wopManifest.Files[0].RelPath == model, "WOP manifests exclude personal saves");
        string jsonPath = At(root, "original-wop.wtrecipe.json");
        RecipeSerializer.SaveJson(wopManifest, jsonPath);
        var mixed = await Packager.BuildPackageAsync([(recipe, modified)], [pool], At(root, "mixed.wtpack"),
            referenceManifestPaths: [manifestPath, jsonPath]);
        Check(mixed.SkippedByDonorCount == 0 && mixed.PackedUniqueObjects == 3, "Reuse requires a match in every reference");

        var standalone = await Packager.BuildPackageAsync([(recipe, modified)], [], At(root, "standalone.wtpack"),
            reuseMode: ReuseMode.AbsoluteCompatibilityStandalone, referenceManifestPaths: [manifestPath]);
        Check(standalone.SkippedByDonorCount == 0 && standalone.PackedUniqueObjects == 3, "Standalone strategy packs all files independently");
    }

    private static async Task ManifestExtensionNormalizationAndOnlineManifestGuard(string root)
    {
        Check(RecipeSerializer.NormalizeManifestOutputPath("pack_baseline.wtrecipe.br.wtrecipe.br.wtrecipe.br")
            == "pack_baseline.wtrecipe.br", "Repeated .wtrecipe.br suffixes collapse to one");
        Check(RecipeSerializer.NormalizeManifestOutputPath("wop_baseline.wtrecipe.br.br", ensureExtension: true)
            == "wop_baseline.wtrecipe.br", "Trailing extra .br after .wtrecipe.br collapses cleanly");
        Check(RecipeSerializer.NormalizeManifestOutputPath("custom.br", ensureExtension: true)
            == "custom.wtrecipe.br", "Bare .br from SaveFileDialog normalizes to .wtrecipe.br");
        Check(RecipeSerializer.NormalizeManifestOutputPath("custom.wtrecipe", ensureExtension: true)
            == "custom.wtrecipe.br", "Partial .wtrecipe appends .br");
        Check(RecipeSerializer.NormalizeManifestOutputPath("custom", ensureExtension: true)
            == "custom.wtrecipe.br", "Extensionless path gets .wtrecipe.br");
        Check(RecipeSerializer.NormalizeManifestOutputPath("bad.txt", ensureExtension: false)
            == "bad.txt", "Non-manifest extension remains untouched when ensureExtension is false");

        string onlineDir = At(root, "online-client");
        string wopDir = At(root, "wop-dir");
        Put(onlineDir, "content/a.grp", "same");
        Put(onlineDir, "aces.vromfs.bin", "online-core");
        Put(wopDir, "client/content/a.grp", "same");
        Put(wopDir, "client/aces.vromfs.bin", "wop-core");
        Put(wopDir, "WarThunderOffline.exe", "launcher");

        string duplicatedPath = At(root, "pack_baseline.wtrecipe.br.wtrecipe.br.wtrecipe.br");
        string cleanPath = At(root, "pack_baseline.wtrecipe.br");
        var onlineManifest = await RecipeSerializer.ExportPackReferenceManifestAsync(onlineDir, duplicatedPath);
        Check(File.Exists(cleanPath) && !File.Exists(duplicatedPath), "Export normalizes duplicated .wtrecipe.br filename");
        Check(RecipeSerializer.IsOnlineReferenceManifest(onlineManifest), "Exported online manifest is detected as online reference");

        var wopRecipe = await RecipeSerializer.IngestOfflineDirectoryAsync(wopDir);
        Check(!RecipeSerializer.IsOnlineReferenceManifest(wopRecipe), "WOP offline recipe is not flagged as online reference");

        bool blockedScan = false;
        try
        {
            await DiffFileManager.ScanOnlinePackDiffsAsync([wopDir], [], ReuseMode.SmallerSizeAllMatching, false,
                existingRecipePath: cleanPath);
        }
        catch (InvalidDataException) { blockedScan = true; }
        Check(blockedScan, "Online manifest is rejected as existing WOP recipe during diff scan");

        bool blockedPack = false;
        try
        {
            await Packager.BuildPackageAsync([(onlineManifest, wopDir)], [], At(root, "should-fail.wtpack"));
        }
        catch (InvalidDataException) { blockedPack = true; }
        Check(blockedPack, "Online manifest is rejected as WOP source recipe during packaging");

        bool blockedDelta = false;
        try
        {
            await WopDeltaEngine.BuildDeltaPackageAsync(wopDir, wopDir, At(root, "delta-fail.wtpack"),
                targetRecipeOverridePath: cleanPath);
        }
        catch (InvalidDataException) { blockedDelta = true; }
        Check(blockedDelta, "Online manifest is rejected as target WOP recipe override during delta packaging");
    }

    private static async Task OfflineDecalCacheBundled(string root)
    {
        Check(!Classification.ShouldSkipWopDirectory("client/cache"), "client/cache must be traversed for content/");
        Check(!Classification.ShouldSkipWopDirectory("client/cache/content"), "client/cache/content must be traversed");
        Check(!Classification.ShouldSkipWopDirectory("client/cache/content/22"), "client/cache/content buckets must be traversed");
        Check(Classification.ShouldSkipWopDirectory("client/cache/browser"), "client/cache/browser must stay skipped");
        Check(Classification.ShouldSkipWopDirectory("client/cache/vpacks"), "client/cache/vpacks must stay skipped");
        Check(!Classification.ShouldExcludeDuringIngest("client/cache/content/22/sample.ddsx"), "Decal DDSx must be included");
        Check(Classification.ShouldExcludeDuringIngest("client/cache/dx12.cache"), "GPU cache files must stay excluded");
        Check(Classification.ShouldExcludeDuringIngest("client/cache/browser/LocalPrefs.json"), "Browser cache must stay excluded");

        string golden = At(root, "golden-wop");
        string onlineWithCache = At(root, "online-with-cache");
        string onlineClean = At(root, "online-clean");
        const string decal = "client/cache/content/22/5ngysrvpdn2xlokom6ca4u55krt3yy-67a.ddsx";
        const string sharedAsset = "client/content/common.grp";

        Put(golden, decal, "DDSx-decal-bytes");
        Put(golden, sharedAsset, "shared-model");
        Put(golden, "client/cache/dx12.cache", "gpu-cache");
        Put(golden, "client/cache/browser/LocalPrefs.json", "browser-cache");
        Put(onlineWithCache, "cache/content/22/5ngysrvpdn2xlokom6ca4u55krt3yy-67a.ddsx", "DDSx-decal-bytes");
        Put(onlineWithCache, "content/common.grp", "shared-model");
        Put(onlineClean, "content/common.grp", "shared-model");

        var recipe = await RecipeSerializer.IngestOfflineDirectoryAsync(golden);
        Check(recipe.Files.Count == 2, $"Expected 2 ingested files, got {recipe.Files.Count}");
        var decalEntry = recipe.Files.Single(f => f.RelPath == decal);
        Check(decalEntry.Role == FileRole.ClientCore, "Decal cache files must be ClientCore");
        Check(!Classification.IsEligibleForOnlineReuse(decalEntry, ReuseMode.SmallerSizeAllMatching),
            "Decal cache files must never be skipped against an online donor");

        var refPool = new DonorPool();
        await refPool.AddDonorDirectoryAsync(onlineWithCache);
        var build = await Packager.BuildPackageAsync([(recipe, golden)], [refPool], At(root, "wop.wtpack"),
            reuseMode: ReuseMode.SmallerSizeAllMatching);
        Check(build.SkippedByDonorCount == 1 && build.PackedUniqueObjects == 1,
            "Only shared online model may be skipped; decal DDSx must be bundled in .wtpack");

        var userPool = new DonorPool();
        await userPool.AddDonorDirectoryAsync(onlineClean);
        string synthTarget = At(root, "synth-out");
        using (var reader = WtPackReader.Open(build.OutputPath))
        {
            var plan = Synthesizer.BuildPlan(recipe, userPool, reader, synthTarget, ReuseMode.SmallerSizeAllMatching);
            Check(plan.MissingCount == 0, "Synthesis against clean online donor must resolve bundled decal DDSx");
            await Synthesizer.ExecuteAsync(plan, reader);
        }
        Equal(synthTarget, decal, "DDSx-decal-bytes");
        Equal(synthTarget, sharedAsset, "shared-model");
        Check(!File.Exists(At(synthTarget, "client/cache/dx12.cache")), "Runtime GPU cache must not be synthesized");

        var verifyOk = await Verifier.VerifyDirectoryAsync(recipe, synthTarget, VerifyMode.FullSha256);
        Check(verifyOk.IsHealthy, "Synthesized WOP with decal cache must pass full verification");
        File.Delete(At(synthTarget, decal));
        var verifyMissing = await Verifier.VerifyDirectoryAsync(recipe, synthTarget, VerifyMode.Quick);
        Check(verifyMissing.Items.Count(i => i.Status == VerifyStatus.Missing) == 1,
            "Deleting decal DDSx must be detected as missing");

        // Delta migration from old WOP (without decals) adds decal DDSx and preserves local runtime caches
        string oldWop = At(root, "old-wop");
        Put(oldWop, sharedAsset, "shared-model");
        Put(oldWop, "client/cache/dx12.cache", "user-gpu-cache");
        Put(oldWop, "client/cache/browser/LocalPrefs.json", "user-browser-cache");
        var deltaBuild = await WopDeltaEngine.BuildDeltaPackageAsync(oldWop, golden, At(root, "delta.wtpack"));
        Check(deltaBuild.AddedCount == 1 && deltaBuild.PackedUniqueObjects == 1,
            "Delta patch from decal-less WOP must pack added decal DDSx");
        using (var deltaReader = WtPackReader.Open(deltaBuild.OutputPath))
        {
            var deltaPlan = WopDeltaEngine.BuildMigrationPlan(deltaReader, new DonorPool(), oldWop, oldWop,
                diffSelection: new DiffRetentionSelection { CleanAllLocalExtraFiles = true });
            await WopDeltaEngine.ApplyMigrationAsync(deltaPlan, deltaReader);
        }
        Equal(oldWop, decal, "DDSx-decal-bytes");
        Equal(oldWop, "client/cache/dx12.cache", "user-gpu-cache");
        Equal(oldWop, "client/cache/browser/LocalPrefs.json", "user-browser-cache");
    }

    private static async Task OptionalGroupsStrictSkipAndNoHalfBakedInfantry(string root)
    {
        // 1. Classification & hard-exclusion assertions
        Check(Classification.ShouldExcludeDuringIngest("wtsynth_state.json"), "wtsynth_state.json must be excluded");
        Check(Classification.ShouldExcludeDuringIngest("data/lan-autostart.log"), "data/lan-autostart.log must be excluded");
        Check(Classification.ShouldExcludeDuringIngest("baseline.wtrecipe.br"), "standalone recipes must be excluded");
        Check(!WopDeltaEngine.IsSafeToDeleteOnMigration("client/UserSkins/a.dds"), "UserSkins must be protected on migration");
        Check(!WopDeltaEngine.IsSafeToDeleteOnMigration("client/UserMissions/a.blk"), "UserMissions must be protected on migration");
        Check(!WopDeltaEngine.IsSafeToDeleteOnMigration("client/Screenshots/a.jpg"), "Screenshots must be protected on migration");
        Check(!WopDeltaEngine.IsSafeToDeleteOnMigration("client/ReplayHits/a.dat"), "ReplayHits must be protected on migration");
        Check(!WopDeltaEngine.IsSafeToDeleteOnMigration("data/active-save.txt"), "active-save.txt must be protected on migration");

        static void AssertGroup(string rel, FileRole expectedRole, string? expectedGroup)
        {
            var (role, grp) = Classification.ClassifyWopFile(rel);
            Check(role == expectedRole && string.Equals(grp, expectedGroup, StringComparison.OrdinalIgnoreCase),
                $"Expected {rel} => ({expectedRole}, {expectedGroup}), got ({role}, {grp})");
        }

        // Default-excluded optional groups
        AssertGroup("client/compiledShaders/gameDX12.ps50-stcode-windows-arm64ec.dll", FileRole.OptionalDlc, Classification.OptionalGroupRedundant);
        AssertGroup("client/launcher.exe", FileRole.OptionalDlc, Classification.OptionalGroupRedundant);
        AssertGroup("client/win64/BEClient_x64.dll", FileRole.OptionalDlc, Classification.OptionalGroupRedundant);
        AssertGroup("CONTINUE.md", FileRole.OptionalDlc, Classification.OptionalGroupRedundant);
        AssertGroup("backend/test_modes.py", FileRole.OptionalDlc, Classification.OptionalGroupRedundant);
        AssertGroup("client/levels/hvg_granitograd.bin", FileRole.OptionalDlc, Classification.OptionalGroupInfantry);
        AssertGroup("client/sound/infantry_weapon.bank", FileRole.OptionalDlc, Classification.OptionalGroupInfantry);
        AssertGroup("client/content/infantry.rq2", FileRole.OptionalDlc, Classification.OptionalGroupInfantry);
        AssertGroup("client/compiledShaders/gameSpirV.bindless.ps50.shdump.bin", FileRole.OptionalDlc, Classification.OptionalGroupVulkan);
        AssertGroup("client/compiledShaders/game.compatibilityDX12.ps50.shdump.bin", FileRole.OptionalDlc, Classification.OptionalGroupUlq);
        AssertGroup("client/content/hc_pacific/video/honolulu.ivf", FileRole.OptionalDlc, Classification.OptionalGroupPacific);
        AssertGroup("client/content/hc_pacific.rq2", FileRole.OptionalDlc, Classification.OptionalGroupPacific);

        // Default-included assets must remain non-optional
        AssertGroup("client/compiledShaders/gameDX12.ps50.shdump.bin", FileRole.ClientCore, null);
        AssertGroup("client/compiledShaders/game.ps50-stcode-windows-x86_64.dll", FileRole.ClientCore, null);
        AssertGroup("client/win64/openxr_loader.dll", FileRole.ClientAsset, null);
        AssertGroup("client/win64/NvCameraSDK64.dll", FileRole.ClientAsset, null);
        AssertGroup("client/win64/nvngx_dlss.dll", FileRole.ClientAsset, null);
        AssertGroup("client/content.hq/hq_tex/res/hair.dxp.bin", FileRole.ClientAsset, null);
        AssertGroup("client/video/unitModifications/demo.ivf", FileRole.ClientAsset, null);
        AssertGroup("client/locales/fr.pak", FileRole.ClientAsset, null);
        AssertGroup("client/levels/guadalcanal.bin", FileRole.ClientAsset, null);
        AssertGroup("client/content/base/res/soldiers.grp", FileRole.ClientAsset, null);
        AssertGroup("runtime/python/DLLs/tk86t.dll", FileRole.Shell, null);

        // 2. End-to-end repro of the 9-byte SHA-256 & hq_tex collision bug:
        //    Online client has ZERO infantry & ZERO hc_pacific, but HAS pkg_Chinese.rq2 (same SHA as infantry.rq2/ver
        //    and hc_pacific.rq2/ver) and hq_tex hair.dxp.bin (same SHA as pkg_infantry_hq hair.dxp.bin).
        string golden = At(root, "golden");
        string online = At(root, "online");
        const string sharedVerBytes = "2.61.0.11";
        const string sharedHairBytes = "shared-hair-texture-bytes";

        Put(golden, "client/compiledShaders/gameDX12.ps50.shdump.bin", "dx12-shader");
        Put(golden, "client/compiledShaders/gameDX12.ps50-stcode-windows-arm64ec.dll", "arm64-dead");
        Put(golden, "client/compiledShaders/gameSpirV.ps50.shdump.bin", "vulkan-shader");
        Put(golden, "client/compiledShaders/game.compatibility.ps50.shdump.bin", "ulq-shader");
        Put(golden, "client/launcher.exe", "online-launcher");
        Put(golden, "client/content/pkg_Chinese.rq2", sharedVerBytes);
        Put(golden, "client/content/infantry.rq2", sharedVerBytes);
        Put(golden, "client/content/infantry.ver", sharedVerBytes);
        Put(golden, "client/content.hq/hq_tex/res/hair.dxp.bin", sharedHairBytes);
        Put(golden, "client/content.hq/pkg_infantry_hq/res/hair.dxp.bin", sharedHairBytes);
        Put(golden, "client/content/pkg_infantry/res/body.grp", "infantry-body-only-in-wop");
        Put(golden, "client/levels/hvg_granitograd.bin", "infantry-map-bytes");
        Put(golden, "client/sound/infantry_weapon.bank", "infantry-sound-bytes");
        Put(golden, "client/content/hc_pacific.rq2", sharedVerBytes);
        Put(golden, "client/content/hc_pacific.ver", sharedVerBytes);
        Put(golden, "client/content/hc_pacific/video/honolulu.ivf", "pacific-video-bytes");
        Put(golden, "client/levels/guadalcanal.bin", "normal-air-map");
        Put(golden, "CONTINUE.md", "dev-notes");
        Put(golden, "backend/test_sample.py", "unit-test");
        Put(golden, "wtsynth_state.json", "{\"old\":true}");

        Put(online, "content/pkg_Chinese.rq2", sharedVerBytes);
        Put(online, "content.hq/hq_tex/res/hair.dxp.bin", sharedHairBytes);

        var recipe = await RecipeSerializer.IngestOfflineDirectoryAsync(golden);
        Check(recipe.Files.All(f => f.RelPath != "wtsynth_state.json"), "wtsynth_state.json must not be ingested");

        var onlinePool = new DonorPool();
        await onlinePool.AddDonorDirectoryAsync(online);

        // Pack with BetterCompatibilityModelsOnly (so pkg_Chinese.rq2 IS bundled into CAS -> SHA-256 collides with infantry.rq2/hc_pacific.rq2!)
        var packRes = await Packager.BuildPackageAsync(
            [(recipe, golden)],
            [onlinePool],
            At(root, "better.wtpack"),
            reuseMode: ReuseMode.BetterCompatibilityModelsOnly,
            includeOptionalInfantry: false);

        // Only 3 non-optional non-reused objects should be packed: gameDX12.ps50.shdump.bin, pkg_Chinese.rq2, guadalcanal.bin
        // (hair.dxp.bin is reused from online; ALL 5 optional groups are strictly skipped!)
        Check(packRes.PackedUniqueObjects == 3, $"Expected 3 packed objects, got {packRes.PackedUniqueObjects}");

        // Synthesize against online donor (which has sharedVerBytes + sharedHairBytes) with default options
        string synthOut = At(root, "synth-out");
        using (var reader = WtPackReader.Open(packRes.OutputPath))
        {
            // Also simulate a LEGACY recipe where hvg_granitograd.bin and arm64ec were saved with old ClientAsset/ClientCore roles
            var legacyRecipe = new RecipeDocument
            {
                RecipeId = recipe.RecipeId,
                WopVersion = recipe.WopVersion,
                EngineVersion = recipe.EngineVersion,
                Files = recipe.Files.Select(f => new RecipeFileEntry
                {
                    RelPath = f.RelPath,
                    Size = f.Size,
                    QuickHash = f.QuickHash,
                    Sha256 = f.Sha256,
                    Role = f.RelPath is "client/levels/hvg_granitograd.bin" or "client/compiledShaders/gameDX12.ps50-stcode-windows-arm64ec.dll"
                        ? FileRole.ClientCore : f.Role,
                    OptionalGroup = f.RelPath is "client/levels/hvg_granitograd.bin" or "client/compiledShaders/gameDX12.ps50-stcode-windows-arm64ec.dll"
                        ? null : f.OptionalGroup
                }).ToList()
            };

            var plan = Synthesizer.BuildPlan(legacyRecipe, onlinePool, reader, synthOut, ReuseMode.BetterCompatibilityModelsOnly,
                includeOptionalInfantry: false);
            Check(plan.MissingCount == 0, $"Expected 0 missing in legacy-recipe synthesis, got {plan.MissingCount}");
            await Synthesizer.ExecuteAsync(plan, reader);

            // Verify ZERO half-baked infantry, pacific, vulkan, ulq, or redundant files were written!
            foreach (string forbidden in new[]
            {
                "client/content/infantry.rq2",
                "client/content/infantry.ver",
                "client/content.hq/pkg_infantry_hq/res/hair.dxp.bin",
                "client/content/pkg_infantry/res/body.grp",
                "client/levels/hvg_granitograd.bin",
                "client/sound/infantry_weapon.bank",
                "client/content/hc_pacific.rq2",
                "client/content/hc_pacific.ver",
                "client/content/hc_pacific/video/honolulu.ivf",
                "client/compiledShaders/gameSpirV.ps50.shdump.bin",
                "client/compiledShaders/game.compatibility.ps50.shdump.bin",
                "client/compiledShaders/gameDX12.ps50-stcode-windows-arm64ec.dll",
                "client/launcher.exe",
                "CONTINUE.md",
                "backend/test_sample.py"
            })
            {
                Check(!File.Exists(At(synthOut, forbidden)), $"Disabled optional file must NOT be written: {forbidden}");
            }

            // Required assets ARE present
            Equal(synthOut, "client/compiledShaders/gameDX12.ps50.shdump.bin", "dx12-shader");
            Equal(synthOut, "client/content/pkg_Chinese.rq2", sharedVerBytes);
            Equal(synthOut, "client/content.hq/hq_tex/res/hair.dxp.bin", sharedHairBytes);
            Equal(synthOut, "client/levels/guadalcanal.bin", "normal-air-map");

            // Verification against LEGACY recipe must still report healthy (OptionalMissing, zero problems!)
            var verify = await Verifier.VerifyDirectoryAsync(legacyRecipe, synthOut, VerifyMode.FullSha256);
            Check(verify.IsHealthy && verify.OptionalMissingCount == 15,
                $"Expected healthy with 15 OptionalMissing, got problems={verify.ProblemCount}, optMissing={verify.OptionalMissingCount}");

            // CompatibilityEvaluator must also ignore disabled optional groups on legacy recipe
            var compat = CompatibilityEvaluator.EvaluateExact(onlinePool, legacyRecipe, reader, ReuseMode.BetterCompatibilityModelsOnly);
            Check(compat.MissingFiles == 0 && compat.TotalRequiredFiles == 4,
                $"Expected 4 required files and 0 missing, got req={compat.TotalRequiredFiles}, missing={compat.MissingFiles}");
        }

        // 3. Opt-in via Advanced Options (vulkan group) + individual file override in DiffSelection (launcher.exe)
        var diffScan = await DiffFileManager.ScanOnlinePackDiffsAsync([golden], [online], ReuseMode.BetterCompatibilityModelsOnly,
            includeOptionalInfantry: false, enabledOptionalGroups: [Classification.OptionalGroupVulkan]);
        Check(diffScan.Items.Single(i => i.RelPath == "client/compiledShaders/gameSpirV.ps50.shdump.bin").Keep,
            "Enabled vulkan group must default to Keep=true in diff review");
        Check(!diffScan.Items.Single(i => i.RelPath == "client/launcher.exe").Keep,
            "Disabled redundant group must default to Keep=false in diff review");
        diffScan.Items.Single(i => i.RelPath == "client/launcher.exe").Keep = true;
        var customSel = DiffFileManager.BuildSelectionFromEntries(DiffScanContext.OnlinePackCreation, diffScan.Items);

        var optPackRes = await Packager.BuildPackageAsync(
            [(recipe, golden)],
            [onlinePool],
            At(root, "opt.wtpack"),
            reuseMode: ReuseMode.BetterCompatibilityModelsOnly,
            includeOptionalInfantry: false,
            diffSelection: customSel,
            enabledOptionalGroups: [Classification.OptionalGroupVulkan]);
        // 3 base + 1 vulkan + 1 launcher.exe = 5 objects
        Check(optPackRes.PackedUniqueObjects == 5, $"Expected 5 packed objects with vulkan+launcher opt-in, got {optPackRes.PackedUniqueObjects}");

        string optOut = At(root, "opt-synth");
        using (var optReader = WtPackReader.Open(optPackRes.OutputPath))
        {
            var optPlan = Synthesizer.BuildPlan(recipe, onlinePool, optReader, optOut, ReuseMode.BetterCompatibilityModelsOnly,
                includeOptionalInfantry: false, diffSelection: customSel, enabledOptionalGroups: [Classification.OptionalGroupVulkan]);
            Check(optPlan.MissingCount == 0, $"Expected 0 missing with opt-in, got {optPlan.MissingCount}");
            await Synthesizer.ExecuteAsync(optPlan, optReader);
        }
        Equal(optOut, "client/compiledShaders/gameSpirV.ps50.shdump.bin", "vulkan-shader");
        Equal(optOut, "client/launcher.exe", "online-launcher");
        Check(!File.Exists(At(optOut, "client/content/infantry.rq2")), "Unselected infantry must stay absent");

        // 4. Migration strict skip: delta migration from a clean old WOP must NOT leak disabled optional files via DonorPool or delta pack
        string oldWop = At(root, "old-wop");
        Put(oldWop, "client/compiledShaders/gameDX12.ps50.shdump.bin", "dx12-old");
        Put(oldWop, "client/content/pkg_Chinese.rq2", sharedVerBytes);
        Put(oldWop, "client/content.hq/hq_tex/res/hair.dxp.bin", sharedHairBytes);
        Put(oldWop, "client/levels/guadalcanal.bin", "normal-air-map");

        var deltaBuild = await WopDeltaEngine.BuildDeltaPackageAsync(oldWop, golden, At(root, "delta.wtpack"),
            includeOptionalInfantry: false);
        Check(deltaBuild.PackedUniqueObjects == 1, $"Delta pack must pack only changed dx12 shader (1 object), got {deltaBuild.PackedUniqueObjects}");
        using (var deltaReader = WtPackReader.Open(deltaBuild.OutputPath))
        {
            var migPool = new DonorPool();
            await migPool.AddDonorDirectoryAsync(oldWop);
            var migPlan = WopDeltaEngine.BuildMigrationPlan(deltaReader, migPool, oldWop, oldWop, includeOptionalInfantry: false);
            Check(migPlan.MissingCount == 0, $"Expected 0 missing in migration plan, got {migPlan.MissingCount}");
            await WopDeltaEngine.ApplyMigrationAsync(migPlan, deltaReader);
        }
        Equal(oldWop, "client/compiledShaders/gameDX12.ps50.shdump.bin", "dx12-shader");
        Check(!File.Exists(At(oldWop, "client/content/infantry.rq2")), "Migration must not leak infantry.rq2 via shared SHA");
        Check(!File.Exists(At(oldWop, "client/content/hc_pacific.rq2")), "Migration must not leak hc_pacific.rq2 via shared SHA");
        Check(!File.Exists(At(oldWop, "client/content.hq/pkg_infantry_hq/res/hair.dxp.bin")), "Migration must not leak pkg_infantry_hq hair via shared SHA");
        Check(!File.Exists(At(oldWop, "client/levels/hvg_granitograd.bin")), "Migration must not leak hvg_granitograd.bin");
        Check(!File.Exists(At(oldWop, "client/compiledShaders/gameDX12.ps50-stcode-windows-arm64ec.dll")), "Migration must not leak arm64ec shader");

        // 5. Atomic optional group collapse: partial optional group (one SkipOptional + one resolved) collapses whole group
        var partialItems = new List<PlanItem>
        {
            new() { Entry = new RecipeFileEntry { RelPath = "client/content/infantry.rq2", Role = FileRole.OptionalDlc, OptionalGroup = Classification.OptionalGroupInfantry }, Action = PlanAction.ExtractFromProvider },
            new() { Entry = new RecipeFileEntry { RelPath = "client/content/pkg_infantry/res/body.grp", Role = FileRole.OptionalDlc, OptionalGroup = Classification.OptionalGroupInfantry }, Action = PlanAction.SkipOptional }
        };
        var collapsed = Synthesizer.EnforceAtomicOptionalGroups(partialItems, diffSelection: null);
        Check(collapsed.Contains(Classification.OptionalGroupInfantry), "Partial infantry group must collapse atomically");
        Check(partialItems.All(i => i.Action == PlanAction.SkipOptional), "All items in collapsed atomic group must become SkipOptional");
    }

    private static async Task SkipMissingPolicyAndReceiptRecording(string root)
    {
        string golden = At(root, "golden");
        string online = At(root, "online");
        Put(golden, "client/aces.vromfs.bin", "core-vromfs");
        Put(golden, "client/content/present.grp", "present-model");
        Put(golden, "client/content/missing_asset.grp", "missing-model");
        Put(online, "content/present.grp", "present-model");
        Put(online, "content/missing_asset.grp", "missing-model");

        var recipe = await RecipeSerializer.IngestOfflineDirectoryAsync(golden, wopVersionOverride: "WOP 0.9.5");
        var refPool = new DonorPool();
        await refPool.AddDonorDirectoryAsync(online);
        var pack = await Packager.BuildPackageAsync([(recipe, golden)], [refPool], At(root, "small.wtpack"),
            reuseMode: ReuseMode.SmallerSizeAllMatching);

        // User online client only has present.grp, missing missing_asset.grp (non-core ClientAsset)
        string userOnline = At(root, "user-online");
        Put(userOnline, "content/present.grp", "present-model");
        var userPool = new DonorPool();
        await userPool.AddDonorDirectoryAsync(userOnline);

        string outNonCore = At(root, "out-noncore");
        using (var reader = WtPackReader.Open(pack.OutputPath))
        {
            var plan = Synthesizer.BuildPlan(recipe, userPool, reader, outNonCore, ReuseMode.SmallerSizeAllMatching);
            Check(plan.MissingCount == 1 && plan.CoreMissingCount == 0 && plan.NonCoreMissingCount == 1,
                $"Expected 1 non-core missing, got total={plan.MissingCount}, core={plan.CoreMissingCount}");

            // Default Disallow must throw
            bool threwDisallow = false;
            try { await Synthesizer.ExecuteAsync(plan, reader, missingSkipPolicy: MissingSkipPolicy.Disallow); }
            catch (InvalidOperationException) { threwDisallow = true; }
            Check(threwDisallow, "Disallow policy must refuse missing files");

            // Plan A AllowNonCoreOnly must succeed and record receipt metadata + skipped missing files
            var res = await Synthesizer.ExecuteAsync(plan, reader, missingSkipPolicy: MissingSkipPolicy.AllowNonCoreOnly);
            Check(res.SkippedMissingCount == 1 && res.SkippedCoreMissingCount == 0,
                $"Expected 1 skipped non-core missing, got {res.SkippedMissingCount}/{res.SkippedCoreMissingCount}");
            Equal(outNonCore, "client/aces.vromfs.bin", "core-vromfs");
            Equal(outNonCore, "client/content/present.grp", "present-model");
            Check(!File.Exists(At(outNonCore, "client/content/missing_asset.grp")), "Skipped missing asset must not exist");

            using var stateDoc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(At(outNonCore, "wtsynth_state.json")));
            var r = stateDoc.RootElement;
            Check(r.GetProperty("managerName").GetString() == "WtSynth", "Receipt must record managerName");
            Check(!string.IsNullOrWhiteSpace(r.GetProperty("managerVersion").GetString()), "Receipt must record managerVersion");
            Check(!string.IsNullOrWhiteSpace(r.GetProperty("runtimeVersion").GetString()), "Receipt must record runtimeVersion");
            Check(r.GetProperty("operation").GetString() == "synthesize", "Receipt must record operation");
            Check(r.GetProperty("missingSkipPolicy").GetString() == "AllowNonCoreOnly", "Receipt must record missingSkipPolicy");
            Check(r.GetProperty("skippedMissingCount").GetInt32() == 1, "Receipt must record skippedMissingCount");
            Check(r.GetProperty("skippedCoreMissingCount").GetInt32() == 0, "Receipt must record skippedCoreMissingCount");
            var skippedArr = r.GetProperty("skippedMissingFiles");
            Check(skippedArr.GetArrayLength() == 1
                && skippedArr[0].GetProperty("relPath").GetString() == "client/content/missing_asset.grp"
                && !skippedArr[0].GetProperty("isCore").GetBoolean(),
                "Receipt must list skipped missing file details");
        }

        // Core missing test: no pack provided so client/aces.vromfs.bin (ClientCore) is missing too
        string outForceCore = At(root, "out-force-core");
        var corePlan = Synthesizer.BuildPlan(recipe, userPool, NullObjectProvider.Instance, outForceCore, ReuseMode.SmallerSizeAllMatching);
        Check(corePlan.MissingCount == 2 && corePlan.CoreMissingCount == 1,
            $"Expected 2 missing (1 core), got total={corePlan.MissingCount}, core={corePlan.CoreMissingCount}");

        bool threwCore = false;
        try { await Synthesizer.ExecuteAsync(corePlan, NullObjectProvider.Instance, missingSkipPolicy: MissingSkipPolicy.AllowNonCoreOnly); }
        catch (InvalidOperationException) { threwCore = true; }
        Check(threwCore, "Plan A AllowNonCoreOnly must block when core files are missing");

        var forceRes = await Synthesizer.ExecuteAsync(corePlan, NullObjectProvider.Instance, missingSkipPolicy: MissingSkipPolicy.AllowAll);
        Check(forceRes.SkippedMissingCount == 2 && forceRes.SkippedCoreMissingCount == 1,
            $"AllowAll must skip both files (1 core), got {forceRes.SkippedMissingCount}/{forceRes.SkippedCoreMissingCount}");
        Equal(outForceCore, "client/content/present.grp", "present-model");
        using (var forceDoc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(At(outForceCore, "wtsynth_state.json"))))
        {
            var r = forceDoc.RootElement;
            Check(r.GetProperty("missingSkipPolicy").GetString() == "AllowAll", "Receipt must record AllowAll");
            Check(r.GetProperty("skippedCoreMissingCount").GetInt32() == 1, "Receipt must record skippedCoreMissingCount=1");
            Check(r.GetProperty("skippedMissingFiles").GetArrayLength() == 2, "Receipt must record both skipped files");
        }
    }

    private static async Task ArchiveRoundTrip(string root)
    {
        Put(root, "Save/a/first.db", "first");
        Put(root, "Save/a/second.db", "second");
        Put(root, "Save/b/first.db", "b-original");
        Put(root, "data/active-save.txt", "a");
        Put(root, "client/offline-native/Saves/steam.db", "native");
        Put(root, "client/config.blk", "config");
        Put(root, "Mod/skin.bin", "mod");
        Put(root, "Mod/__pycache__/transient.pyc", "transient");
        Put(root, "client/UserSkins/sample.dds", "skin");

        var scan = UserBackupManager.Scan(root);
        Check(scan.Accounts.SequenceEqual(new[] { "a", "b" }), "Account scan");
        var backup = await UserBackupManager.CreateAsync(root, new BackupOptions(Note: "fixture"));
        Check(backup.Manifest.Files.Length == 7, "Default backup scope");
        var full = await UserBackupManager.CreateAsync(root, new BackupOptions(BackupScope.All));
        Check(full.Manifest.Files.Any(file => file.Path == "client/UserSkins/sample.dds"), "Optional scope");
        await UserBackupManager.VerifyAsync(backup.Path);

        Put(root, "Save/a/first.db", "recent a");
        Put(root, "Save/a/missing-from-backup.db", "recent file");
        File.Delete(At(root, "Save/a/second.db"));
        Put(root, "Save/b/first.db", "recent b");
        Put(root, "data/active-save.txt", "b");
        Put(root, "client/config.blk", "recent config");
        var options = new BackupRestoreOptions(Accounts: ["a"], CleanSelectedScopes: true);
        var diff = await UserBackupManager.DiffAsync(backup.Path, root, options);
        Check(diff.Select(item => item.Status).Order().SequenceEqual(new[] { "changed", "local-only", "missing" }), "Account restore preview");
        var result = await UserBackupManager.RestoreAsync(backup.Path, root, options);
        Check(result is { Restored: 2, Removed: 1, SafetyBackupPath: not null }, "Restore counts and safety backup");
        await UserBackupManager.VerifyAsync(result.SafetyBackupPath!);
        Equal(root, "Save/a/first.db", "first");
        Equal(root, "Save/a/second.db", "second");
        Equal(root, "Save/b/first.db", "recent b");
        Equal(root, "data/active-save.txt", "b");
        Equal(root, "client/config.blk", "recent config");
        Check(!File.Exists(At(root, "Save/a/missing-from-backup.db")), "Clean selected account");
        await UserBackupManager.RestoreAsync(result.SafetyBackupPath!, root, options);
        Equal(root, "Save/a/first.db", "recent a");
        Equal(root, "Save/a/missing-from-backup.db", "recent file");
    }

    private static async Task ArchiveRetention(string root)
    {
        Put(root, "Save/a/first.db", "first");
        var manual = await UserBackupManager.CreateAsync(root);
        var pinned = await UserBackupManager.CreateAsync(root, new BackupOptions(Trigger: BackupTrigger.PreUpgrade, Pinned: true));
        var old = new List<BackupInfo>();
        for (int i = 0; i < 11; i++)
            old.Add(await UserBackupManager.CreateAsync(root, new BackupOptions(Trigger: BackupTrigger.PreRestore)));
        Check(!File.Exists(old[0].Path), "Automatic retention removed the oldest archive");
        Check(File.Exists(manual.Path) && File.Exists(pinned.Path), "Manual and pinned archive retention");
        Check(UserBackupManager.Prune(root, keep: 1, dryRun: true).Length == 9, "Prune dry run");
        Check(UserBackupManager.List(root).Length == 12, "Dry run preserves files");
        Check(UserBackupManager.Prune(root, keep: 1).Length == 9, "Prune count");
    }

    private static async Task DamagedArchive(string root)
    {
        Put(root, "Save/a/first.db", "first");
        Put(root, "Save/a/second.db", "second");
        Put(root, "data/active-save.txt", "a");
        var backup = await UserBackupManager.CreateAsync(root);
        using (var archive = ZipFile.Open(backup.Path, ZipArchiveMode.Update))
        {
            archive.GetEntry("payload/Save/a/second.db")!.Delete();
            using var output = new StreamWriter(archive.CreateEntry("payload/Save/a/second.db").Open());
            output.Write("broken");
        }
        Put(root, "Save/a/first.db", "user-a");
        Put(root, "Save/a/second.db", "user-b");
        Put(root, "Save/a/new.db", "do not delete");
        await Throws<InvalidDataException>(() => UserBackupManager.VerifyAsync(backup.Path));
        await Throws<InvalidDataException>(() => UserBackupManager.RestoreAsync(backup.Path, root,
            new BackupRestoreOptions(Accounts: ["a"], CleanSelectedScopes: true)));
        Equal(root, "Save/a/first.db", "user-a");
        Equal(root, "Save/a/second.db", "user-b");
        Equal(root, "Save/a/new.db", "do not delete");
        Check(!RestorePoints.NeedsRecovery(root), "Corrupt payload left no incomplete transaction");
    }

    private static async Task UnsafeArchiveRejected(string root)
    {
        Put(root, "Save/a/first.db", "safe");
        Put(root, "client/win64/aces.exe", "original-exe");
        var valid = await UserBackupManager.CreateAsync(root);

        // 1. Unmanifested extra entry inside archive
        string extraZip = At(root, "extra.wtbackup");
        File.Copy(valid.Path, extraZip);
        using (var archive = ZipFile.Open(extraZip, ZipArchiveMode.Update))
        {
            using var w = new StreamWriter(archive.CreateEntry("payload/../../escape.txt").Open());
            w.Write("evil");
        }
        await Throws<InvalidDataException>(() => UserBackupManager.RestoreAsync(extraZip, root));

        // 2. Manifest explicitly referencing Zip Slip path
        string slipZip = At(root, "slip.wtbackup");
        WriteCraftedBackup(slipZip, "../escape.txt", BackupScope.Saves, "evil");
        await Throws<InvalidDataException>(() => UserBackupManager.RestoreAsync(slipZip, root));

        // 3. Manifest referencing out-of-scope game executable
        string exeZip = At(root, "exe.wtbackup");
        WriteCraftedBackup(exeZip, "client/win64/aces.exe", BackupScope.ClientConfig, "hijacked");
        await Throws<InvalidDataException>(() => UserBackupManager.RestoreAsync(exeZip, root));

        Equal(root, "Save/a/first.db", "safe");
        Equal(root, "client/win64/aces.exe", "original-exe");
        Check(!File.Exists(Path.Combine(Path.GetDirectoryName(root)!, "escape.txt")), "No file escaped instance root");
        Check(!RestorePoints.NeedsRecovery(root), "Rejected archives leave no pending recovery");
    }

    private static void WriteCraftedBackup(string path, string relPath, BackupScope scope, string content)
    {
        byte[] bytes = System.Text.Encoding.UTF8.GetBytes(content);
        string sha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant();
        var manifest = new BackupManifest(1, Guid.NewGuid().ToString("N"), DateTimeOffset.UtcNow, BackupTrigger.Manual,
            "crafted", false, "test", null, "1.1.0", scope, null,
            [new BackupFileEntry(relPath, scope, bytes.Length, sha, DateTime.UtcNow.Ticks)]);
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        using (var payload = zip.CreateEntry("payload/" + relPath).Open())
            payload.Write(bytes);
        using (var meta = zip.CreateEntry("wtbackup_manifest.json").Open())
            System.Text.Json.JsonSerializer.Serialize(meta, manifest, RecipeSerializer.JsonOptions);
    }

    private static async Task InterruptedRestore(string root)
    {
        Put(root, "Save/a/first.db", "backup-a1");
        Put(root, "Save/a/second.db", "backup-a2");
        var backup = await UserBackupManager.CreateAsync(root);
        Put(root, "Save/a/first.db", "local-a1");
        Put(root, "Save/a/second.db", "local-a2");
        Put(root, "Save/b/third.db", "local-b");
        Put(root, "data/active-save.txt", "b");

        var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true };
        if (Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(typeof(Program).Assembly.Location);
        string signal = At(root, "worker-ready");
        foreach (string arg in new[] { "--restore-worker", root, backup.Path, signal })
            start.ArgumentList.Add(arg);
        using var worker = Process.Start(start) ?? throw new InvalidOperationException("Unable to start restore worker.");
        try
        {
            using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            while (!File.Exists(signal) && !worker.HasExited) await Task.Delay(20, wait.Token);
            Check(File.Exists(signal), "Worker began writing");
            Equal(root, "Save/a/first.db", "backup-a1");
            Equal(root, "Save/a/second.db", "local-a2");
            await Throws<IOException>(() => UserBackupManager.CreateAsync(root));
        }
        finally
        {
            if (!worker.HasExited) worker.Kill();
            await worker.WaitForExitAsync();
        }

        Check(RestorePoints.NeedsRecovery(root), "Interrupted operation detected");
        Check(await RestorePoints.RecoverAsync(root), "Recovery performed");
        Check(!await RestorePoints.RecoverAsync(root), "Recovery is idempotent");
        Equal(root, "Save/a/first.db", "local-a1");
        Equal(root, "Save/a/second.db", "local-a2");
        Equal(root, "Save/b/third.db", "local-b");
        Equal(root, "data/active-save.txt", "b");
    }

    private static async Task UpgradeTemplateFailure(string root)
    {
        string account = $"Save/{SaveTemplateManager.DefaultAccountName}";
        Put(root, account + "/old.db", "old save");
        Put(root, "client/core.bin", "V1");
        var (migration, pack) = Migration(root, new SaveInheritanceOptions
        {
            Mode = SaveInheritanceMode.TemplateStarterEmpty,
            OverwriteExistingAccounts = true
        });
        using (pack)
        {
            var progress = new InlineProgress(update =>
            {
                if (update.Phase == "synthesize")
                    Put(root, account + "/unexpected.db", "created after planning");
            });
            await Throws<IOException>(() => WopDeltaEngine.ApplyMigrationAsync(migration, pack,
                createRestorePoint: false, progress: progress, saveTemplateAssembly: typeof(Program).Assembly));
        }
        Equal(root, "client/core.bin", "V1");
        Equal(root, account + "/old.db", "old save");
        Equal(root, account + "/unexpected.db", "created after planning");
        Check(!File.Exists(At(root, "wtsynth_state.json")), "Receipt rolled back with the failed template");
        Check(RestorePoints.List(root).Length == 0 && !RestorePoints.NeedsRecovery(root), "Clean abort");
    }

    private static async Task MigrationRestorePoint(string root)
    {
        string account = $"Save/{SaveTemplateManager.DefaultAccountName}";
        Put(root, account + "/old.db", "old save");
        Put(root, "client/core.bin", "V1");
        Put(root, "client/obsolete.bin", "obsolete");
        Put(root, "wtsynth_state.json", "{\"wopVersion\":\"V1\"}");
        Put(root, "Save_backup_20260101/readme.txt", "legacy backup");
        var (migration, pack) = Migration(root, new SaveInheritanceOptions
        {
            Mode = SaveInheritanceMode.TemplateStarterEmpty, OverwriteExistingAccounts = true, BackupBeforeInPlaceUpgrade = true
        });
        migration.FilesToDelete.Add("client/obsolete.bin");
        using (pack)
        {
            var result = await WopDeltaEngine.ApplyMigrationAsync(migration, pack, saveTemplateAssembly: typeof(Program).Assembly);
            Check(result.RestorePointId != null && result.BackupPath != null, "Migration reports point and archive");
            Check(UserBackupManager.Inspect(result.BackupPath!).Manifest.WopVersion == "V1", "Archive receipt");
        }
        Equal(root, "client/core.bin", "V2");
        Check(!File.Exists(At(root, "client/obsolete.bin")), "Obsolete file removed");
        Check(File.Exists(At(root, account + "/account.json")), "Template was installed");
        await RestorePoints.RollbackAsync(root);
        Equal(root, "client/core.bin", "V1");
        Equal(root, "client/obsolete.bin", "obsolete");
        Equal(root, account + "/old.db", "old save");
        Equal(root, "Save_backup_20260101/readme.txt", "legacy backup");
        Check(!File.Exists(At(root, account + "/account.json")), "Rollback removed template files");
    }

    private static async Task RepairAndHistory(string root)
    {
        Put(root, "client/core.bin", "V1");
        Put(root, "client/config.blk", "config one");
        var a = await Synthesize(root, "V2", "config two");
        var b = await Synthesize(root, "V3", "config three");
        Put(root, "client/config.blk", "user change");
        var preview = await RestorePoints.PreviewAsync(root, b.RestorePointId);
        Check(preview.Conflicts.SequenceEqual(new[] { "client/config.blk" }), "Rollback reports drift");
        await Throws<InvalidOperationException>(() => RestorePoints.RollbackAsync(root, a.RestorePointId));
        await Throws<InvalidOperationException>(() => RestorePoints.RollbackAsync(root, b.RestorePointId));
        var undo = await RestorePoints.RollbackAsync(root, b.RestorePointId, acceptConflicts: true);
        Equal(undo.SafetyDirectory!, "client/config.blk", "user change");
        Equal(root, "client/core.bin", "V2");
        await RestorePoints.RollbackAsync(root, a.RestorePointId);
        Equal(root, "client/core.bin", "V1");
        Equal(root, "client/config.blk", "config one");
        Check(!Directory.Exists(At(root, "client/new")), "Rollback removes new empty folders");
        await Synthesize(root, "V4", "config four");
        Check(RestorePoints.List(root).Length == 1, "History after upgrading from a rolled-back version");
    }

    private static async Task ExternalHardLink(string root)
    {
        Put(root, "client/core.bin", "V1");
        Put(root, "client/config.blk", "config one");
        if (!SystemGuards.TryCreateHardLink(At(root, "donor.bin"), At(root, "client/core.bin"), out _)) return;
        Check(!SystemGuards.HasSingleHardLink(At(root, "client/core.bin")), "Donor link created");
        var point = await Synthesize(root, "V2", "config two");
        Put(root, "donor.bin", "donor rewritten");
        await RestorePoints.RollbackAsync(root, point.RestorePointId);
        Equal(root, "client/core.bin", "V1");
        Equal(root, "donor.bin", "donor rewritten");
    }

    private static async Task InsufficientSpace(string root)
    {
        Put(root, "client/core.bin", "V1");
        using var transaction = InstanceTransaction.Open(root);
        await Throws<IOException>(() => transaction.PrepareAsync("test", ["client/core.bin"], [], null,
            long.MaxValue / 2, CancellationToken.None));
        Check(!transaction.HasPending, "Insufficient disk space must fail before staging");
        Equal(root, "client/core.bin", "V1");
    }

    private static async Task SnapshotLinkAndCancellation(string root)
    {
        Put(root, "client/core.bin", "old");
        Put(root, "client/config.blk", "old config");
        Put(root, "payload.bin", "replacement");
        if (OperatingSystem.IsWindows() && FileSystemHelper.SupportsHardLinks(root))
        {
            using var transaction = InstanceTransaction.Open(root);
            await transaction.PrepareAsync("test", ["client/core.bin", "client/config.blk"], [],
                new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "client/core.bin" }, 0, CancellationToken.None);
            Check(!SystemGuards.HasSingleHardLink(At(root, "client/core.bin")), "Private asset was linked during staging");
            Check(SystemGuards.HasSingleHardLink(At(root, "client/config.blk")), "Config received an independent copy");
            await transaction.AbortAsync();
            Check(SystemGuards.HasSingleHardLink(At(root, "client/core.bin")), "Staged link was released on abort");
        }

        using var cancellation = new CancellationTokenSource();
        var plan = new SynthesisPlan
        {
            TargetDirectory = root,
            WopVersion = "cancelled",
            Items = [MakeEntry("client/core.bin", At(root, "payload.bin"), FileRole.ClientCore)]
        };
        var progress = new InlineProgress(_ => cancellation.Cancel());
        await Throws<OperationCanceledException>(() => Synthesizer.ExecuteAsync(plan, NullObjectProvider.Instance,
            progress: progress, ct: cancellation.Token, createRestorePoint: false));
        Equal(root, "client/core.bin", "old");
        Check(!RestorePoints.NeedsRecovery(root) && RestorePoints.List(root).Length == 0, "Cancellation reverted the synthesis");
    }

    private static async Task IgnoreBackupStorage(string root)
    {
        Put(root, "client/core.bin", "core");
        Directory.CreateDirectory(At(root, "data"));
        Put(root, ".wtsynth/backups/backup.wtbackup", "backup");
        Put(root, ".wtsynth/restore_points/a/before/client/missing.bin", "snapshot");
        Put(root, "Save_backup_20260101/user.db", "legacy");
        var recipe = await RecipeSerializer.IngestOfflineDirectoryAsync(root, "test");
        Check(recipe.Files.Any(item => item.RelPath == "client/core.bin"), "Fixture ingested");
        Check(recipe.Files.All(item => !item.RelPath.StartsWith(".wtsynth/", StringComparison.OrdinalIgnoreCase)
            && !item.RelPath.StartsWith("Save_backup_", StringComparison.OrdinalIgnoreCase)), "Excluded history from recipe");
        Check(!WopDeltaEngine.IsSafeToDeleteOnMigration(".wtsynth/restore_points/a/before/client/missing.bin"),
            "Migration cleanup preserves recovery files");
        Check(!WopDeltaEngine.IsSafeToDeleteOnMigration("Save_backup_20260101/user.db"), "Migration cleanup preserves legacy backup");
        var donor = new DonorPool();
        await donor.AddDonorDirectoryAsync(root);
        var snapshot = new RecipeFileEntry
        {
            RelPath = "client/missing.bin",
            Role = FileRole.ClientAsset,
            Size = "snapshot".Length,
            QuickHash = Hashing.ComputeQuickHash(At(root, ".wtsynth/restore_points/a/before/client/missing.bin"), "snapshot".Length)
        };
        Check(donor.FindBestMatch(snapshot, Path.GetPathRoot(root)).Match == null, "Donor lookup excludes recovery point payload");
    }

    private static (WopMigrationPlan Plan, WtPackReader Pack) Migration(string root, SaveInheritanceOptions options)
    {
        Put(root, "payload.bin", "V2");
        var plan = new WopMigrationPlan
        {
            SourceDirectory = root,
            TargetDirectory = root,
            TargetWopVersion = "V2",
            FileItems = [MakeEntry("client/core.bin", At(root, "payload.bin"), FileRole.ClientCore)],
            SaveOptions = options
        };
        string pack = At(root, "fixture.wtpack");
        using (var writer = new WtPackWriter(pack))
            writer.FinalizePackage(packKind: PackKind.WopDeltaPatch);
        return (plan, WtPackReader.Open(pack));
    }

    private static Task<SynthesisResult> Synthesize(string root, string version, string config)
    {
        Put(root, "payload.bin", version);
        Put(root, "payload.blk", config);
        return Synthesizer.ExecuteAsync(new SynthesisPlan
        {
            TargetDirectory = root,
            WopVersion = version,
            Items =
            [
                MakeEntry("client/core.bin", At(root, "payload.bin"), FileRole.ClientCore),
                MakeEntry("client/config.blk", At(root, "payload.blk"), FileRole.UserInit),
                MakeEntry("client/new/added.bin", At(root, "payload.bin"), FileRole.ClientAsset)
            ]
        }, NullObjectProvider.Instance);
    }

    private static PlanItem MakeEntry(string target, string source, FileRole role) => new()
    {
        Action = PlanAction.ReuseCopy,
        DonorFullPath = source,
        Entry = new RecipeFileEntry { RelPath = target, Size = new FileInfo(source).Length, Role = role }
    };

    private static string At(string root, string relative) => Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));

    private static void Put(string root, string relative, string text)
    {
        string path = At(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private static void Equal(string root, string relative, string content) =>
        Check(File.ReadAllText(At(root, relative)) == content, $"Unexpected contents of {relative}");

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static async Task Throws<T>(Func<Task> operation) where T : Exception
    {
        try { await operation(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }

    private sealed class InlineProgress(Action<ProgressUpdate> action) : IProgress<ProgressUpdate>
    {
        public void Report(ProgressUpdate value) => action(value);
    }
}
