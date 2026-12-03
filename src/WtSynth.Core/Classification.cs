namespace WtSynth.Core;

public static class Classification
{
    public const string OptionalGroupInfantry = "infantry";
    public const string OptionalGroupRedundant = "redundant";
    public const string OptionalGroupVulkan = "vulkan";
    public const string OptionalGroupUlq = "ulq";
    public const string OptionalGroupPacific = "hc_pacific";

    public static readonly string[] AllOptionalGroups =
    [
        OptionalGroupInfantry,
        OptionalGroupRedundant,
        OptionalGroupVulkan,
        OptionalGroupUlq,
        OptionalGroupPacific
    ];

    /// <summary>
    /// Optional groups whose assets form a coupled set and must be installed all-or-nothing
    /// (preventing half-baked states such as index-only infantry.rq2/ver without package payload).
    /// </summary>
    public static readonly HashSet<string> AtomicOptionalGroups = new(StringComparer.OrdinalIgnoreCase)
    {
        OptionalGroupInfantry,
        OptionalGroupVulkan,
        OptionalGroupUlq,
        OptionalGroupPacific
    };

    public static readonly HashSet<string> IgnoredWopTopDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        "work",
        "-",
        ".git",
        InstancePaths.Storage,
        "__pycache__"
    };

    public static readonly HashSet<string> IgnoredWopTopFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "probe-pid.txt",
        "wtsynth_state.json"
    };

    public static readonly HashSet<string> IgnoredClientTopDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        ".game_logs",
        ".launcher_log",
        ".obsolete",
        ".start_app_logs",
        "cache",
        "offline-native",
        "Replays",
        "ReplayHits",
        "Screenshots",
        "UserMissions",
        "UserSkins",
        "warthunder_yupcache",
        "BattlEye",
        "launcher_plug",
        "redist",
        "win32",
        "win-arm64ec"
    };

    /// <summary>Personal / non-template saves, runtime logs, and unused legacy binaries excluded during ingest.</summary>
    public static readonly HashSet<string> ExcludedWopRelativePaths = new(StringComparer.OrdinalIgnoreCase)
    {
        "client/win64/aces-min-cpu.exe",
        "client/MariMariYeah.blk",
        "client/shader_warmup_status.blk",
        "data/launcher.log",
        "data/startup-error.log",
        "data/lan-autostart.log",
        "data/active-save.txt"
    };

    /// <summary>
    /// Tier-1 dead/unused online launcher, anti-cheat, crash reporter, diagnostics, and dev leftover files.
    /// Excluded by default via OptionalGroupRedundant, but toggleable in Advanced Options / Diff Review.
    /// Note: NvCameraSDK64.dll and openxr_loader.dll are statically imported by aces.exe and must NEVER be listed here.
    /// </summary>
    private static readonly HashSet<string> RedundantOptionalExactPaths = new(StringComparer.OrdinalIgnoreCase)
    {
        "client/launcher.exe",
        "client/launcherr.dat",
        "client/sciter.dll",
        "client/gaijin_downloader.exe",
        "client/wt_firewall.vdf",
        "client/wt_win_install.vdf",
        "client/yupartner.blk",
        "client/aces_be.exe",
        "client/beac_wt_mlauncher.exe",
        "client/win64/beclient_x64.dll",
        "client/win64/beclient_x64.cfg",
        "client/bpreport.exe",
        "client/win64/crashpad_handler.exe",
        "client/win64/crashpad_wer.dll",
        "client/win64/gfsdk_aftermath_lib.x64.dll",
        "client/win64/gfesdk.dll",
        "client/win64/steam_api64.dll",
        "client/win64/license-aces",
        "client/win64/license-cefprocess",
        "continue.md"
    };

    private static readonly HashSet<string> ClientCoreExactPaths = new(StringComparer.OrdinalIgnoreCase)
    {
        "client/win64/aces.exe",
        "client/win64/cefprocess.exe",
        "client/aces.vromfs.bin",
        "client/gui.vromfs.bin",
        "client/game.vromfs.bin",
        "client/char.vromfs.bin",
        "client/lang.vromfs.bin",
        "client/lang_extra.vromfs.bin",
        "client/mis.vromfs.bin",
        "client/webUi.vromfs.bin",
        "client/wwdata.vromfs.bin"
    };

    public static readonly HashSet<string> AllowedWorkPythonLibDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        "construct",
        "zstandard"
    };

    public static readonly HashSet<string> AllowedWorkPythonLibFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "typing_extensions.py"
    };

    private static readonly string[] AllowedWorkPythonDistInfoPrefixes =
    [
        "construct-",
        "zstandard-",
        "typing_extensions-"
    ];

    private static bool IsAllowedWorkPythonLibDir(string segment)
    {
        if (AllowedWorkPythonLibDirs.Contains(segment))
            return true;

        if (segment.EndsWith(".dist-info", StringComparison.OrdinalIgnoreCase))
        {
            foreach (string prefix in AllowedWorkPythonDistInfoPrefixes)
            {
                if (segment.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Returns true if a file under work/ is a required runtime dependency
    /// (loaded by tools/extract_resources.py for free-notice verification and mod VROMFS packing).
    /// </summary>
    public static bool IsAllowedWorkRuntimePath(string relPosix)
    {
        string[] parts = relPosix.Split('/');
        if (parts.Length < 3 || !parts[0].Equals("work", StringComparison.OrdinalIgnoreCase))
            return false;

        if (parts[1].Equals("vromfs-tool", StringComparison.OrdinalIgnoreCase)
            || parts[1].Equals("blk-tool", StringComparison.OrdinalIgnoreCase))
        {
            return parts.Length >= 4 && parts[2].Equals("src", StringComparison.OrdinalIgnoreCase);
        }

        if (parts[1].Equals("python-libs", StringComparison.OrdinalIgnoreCase))
        {
            if (parts.Length == 3)
                return AllowedWorkPythonLibFiles.Contains(parts[2]);

            return IsAllowedWorkPythonLibDir(parts[2]);
        }

        return false;
    }

    /// <summary>
    /// Returns true if directory traversal should descend into a directory under work/.
    /// Keeps ingest/donor scanning fast by immediately pruning dev backups and extracted trees.
    /// </summary>
    public static bool ShouldTraverseWorkDirectory(string relDirPosix)
    {
        string[] parts = relDirPosix.Split('/');
        if (parts.Length == 0 || !parts[0].Equals("work", StringComparison.OrdinalIgnoreCase))
            return false;

        if (parts.Length == 1)
            return true;

        if (parts[1].Equals("vromfs-tool", StringComparison.OrdinalIgnoreCase)
            || parts[1].Equals("blk-tool", StringComparison.OrdinalIgnoreCase))
        {
            return parts.Length == 2 || parts[2].Equals("src", StringComparison.OrdinalIgnoreCase);
        }

        if (parts[1].Equals("python-libs", StringComparison.OrdinalIgnoreCase))
        {
            return parts.Length == 2 || IsAllowedWorkPythonLibDir(parts[2]);
        }

        return false;
    }

    /// <summary>
    /// Returns true if a file under client/cache/ is a required pre-staged offline asset
    /// (content-addressed decal textures under client/cache/content/).
    /// Runtime caches such as browser/, dx12*.cache, and das_ast_*.bin remain excluded.
    /// </summary>
    public static bool IsAllowedClientCachePath(string relPosix)
    {
        string[] parts = relPosix.Split('/');
        return parts.Length >= 4
            && parts[0].Equals("client", StringComparison.OrdinalIgnoreCase)
            && parts[1].Equals("cache", StringComparison.OrdinalIgnoreCase)
            && parts[2].Equals("content", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Returns true if directory traversal should descend into a directory under client/cache/.
    /// Allows client/cache and client/cache/content/** while pruning browser/ and other runtime caches.
    /// </summary>
    public static bool ShouldTraverseClientCacheDirectory(string relDirPosix)
    {
        string[] parts = relDirPosix.Split('/');
        if (parts.Length < 2
            || !parts[0].Equals("client", StringComparison.OrdinalIgnoreCase)
            || !parts[1].Equals("cache", StringComparison.OrdinalIgnoreCase))
            return false;

        return parts.Length == 2
            || parts[2].Equals("content", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Single source of truth for directory pruning during WOP ingest and donor enumeration.
    /// </summary>
    public static bool ShouldSkipWopDirectory(string relDirPosix, bool includePersonalSaves = false)
    {
        string[] parts = relDirPosix.Split('/');
        if (parts.Length == 0) return true;

        if (parts.Any(p => p.Equals("__pycache__", StringComparison.OrdinalIgnoreCase)))
            return true;

        if (parts[0].Equals("work", StringComparison.OrdinalIgnoreCase))
            return !ShouldTraverseWorkDirectory(relDirPosix);

        if (parts.Length == 1 && IgnoredWopTopDirs.Contains(parts[0]))
            return true;

        if (parts.Length == 1 && (parts[0].StartsWith("Save_backup_", StringComparison.OrdinalIgnoreCase)
            || parts[0].StartsWith(".wtsynth_rollback_", StringComparison.OrdinalIgnoreCase)))
            return true;

        if (parts.Length >= 2 && parts[0].Equals("client", StringComparison.OrdinalIgnoreCase)
            && parts[1].Equals("cache", StringComparison.OrdinalIgnoreCase))
            return !ShouldTraverseClientCacheDirectory(relDirPosix);

        if (parts.Length == 2 && parts[0].Equals("client", StringComparison.OrdinalIgnoreCase)
            && IgnoredClientTopDirs.Contains(parts[1]))
            return true;

        if (!includePersonalSaves && parts.Length == 2 && parts[0].Equals("Save", StringComparison.OrdinalIgnoreCase))
            return true;

        return false;
    }

    public static bool ShouldExcludeDuringIngest(string relPosix, bool includePersonalSaves = false)
    {
        if (RecipeSerializer.IsStandaloneRecipePath(relPosix))
            return true;

        if (ExcludedWopRelativePaths.Contains(relPosix))
            return true;

        string[] parts = relPosix.Split('/');
        if (parts.Length == 0) return true;

        if (parts.Any(p => p.Equals("__pycache__", StringComparison.OrdinalIgnoreCase)))
            return true;

        if (parts[0].Equals("work", StringComparison.OrdinalIgnoreCase))
            return !IsAllowedWorkRuntimePath(relPosix);

        if (IgnoredWopTopDirs.Contains(parts[0]))
            return true;
        if (parts[0].StartsWith("Save_backup_", StringComparison.OrdinalIgnoreCase)
            || parts[0].StartsWith(".wtsynth_rollback_", StringComparison.OrdinalIgnoreCase))
            return true;
        if (parts.Length == 1 && IgnoredWopTopFiles.Contains(parts[0]))
            return true;

        if (parts[0].Equals("client", StringComparison.OrdinalIgnoreCase) && parts.Length >= 2)
        {
            if (parts[1].Equals("cache", StringComparison.OrdinalIgnoreCase))
                return !IsAllowedClientCachePath(relPosix);

            if (IgnoredClientTopDirs.Contains(parts[1]))
                return true;
        }

        if (!includePersonalSaves && parts[0].Equals("Save", StringComparison.OrdinalIgnoreCase) && parts.Length >= 2)
        {
            // Exclude ALL account subdirectories under Save/ (e.g. Save/MariMariYeah/, Save/qwe123456/);
            // only keep top-level documentation files like Save/存档说明.txt.
            if (parts.Length >= 3)
                return true;
        }

        return false;
    }

    public static (FileRole Role, string? OptionalGroup) ClassifyWopFile(string relPosix)
    {
        string low = relPosix.ToLowerInvariant();
        string[] parts = low.Split('/');

        // User-mutable initialization files (preserve existing when synthesizing/verifying)
        if (parts[0] == "save" || low == "client/config.blk" || low == "mod/config.json")
        {
            return (FileRole.UserInit, null);
        }

        // Tier-1 redundant/unused platform, online launcher/anti-cheat, and dev leftovers
        // (checked before Shell/ClientCore so CONTINUE.md, backend/test_*, and *-arm64ec.dll are covered)
        if (IsRedundantOptionalPath(low))
        {
            return (FileRole.OptionalDlc, OptionalGroupRedundant);
        }

        // Everything else outside client/ is offline shell
        if (parts[0] != "client")
        {
            return (FileRole.Shell, null);
        }

        // Optional infantry DLC resources (content, content.hq, patch, levels/hvg_*, sound/*infantry*)
        if (IsInfantryOptionalPath(low))
        {
            return (FileRole.OptionalDlc, OptionalGroupInfantry);
        }

        // Optional Vulkan / SpirV shaders
        if (IsVulkanOptionalPath(low))
        {
            return (FileRole.OptionalDlc, OptionalGroupVulkan);
        }

        // Optional ultra-low quality (ULQ) compatibility shaders
        if (IsUlqOptionalPath(low))
        {
            return (FileRole.OptionalDlc, OptionalGroupUlq);
        }

        // Optional Pacific historical campaign package (hc_pacific video/campaign pack; keeps normal client/levels/ maps)
        if (IsPacificOptionalPath(low))
        {
            return (FileRole.OptionalDlc, OptionalGroupPacific);
        }

        // Patched & engine-coupled client core (including standard x86_64 DX11/DX12 compiledShaders),
        // plus pre-staged offline decal textures under client/cache/content/
        if (ClientCoreExactPaths.Contains(relPosix)
            || low.StartsWith("client/compiledshaders/")
            || IsAllowedClientCachePath(relPosix))
        {
            return (FileRole.ClientCore, null);
        }

        return (FileRole.ClientAsset, null);
    }

    public static bool IsInfantryOptionalPath(string lowerRelPosix)
    {
        if (lowerRelPosix.StartsWith("client/content/pkg_infantry/")
            || lowerRelPosix.StartsWith("client/content.hq/pkg_infantry_hq/")
            || lowerRelPosix.StartsWith("client/patch/content/pkg_infantry/")
            || lowerRelPosix.StartsWith("client/patch/content.hq/pkg_infantry_hq/")
            || lowerRelPosix == "client/content/infantry.rq2"
            || lowerRelPosix == "client/content/infantry.ver")
            return true;

        if (lowerRelPosix.StartsWith("client/levels/hvg_") && lowerRelPosix.EndsWith(".bin"))
            return true;

        if (lowerRelPosix.StartsWith("client/sound/")
            && lowerRelPosix.IndexOf("infantry", "client/sound/".Length, StringComparison.Ordinal) >= 0)
            return true;

        return false;
    }

    public static bool IsRedundantOptionalPath(string lowerRelPosix)
    {
        if (RedundantOptionalExactPaths.Contains(lowerRelPosix))
            return true;

        if (lowerRelPosix.StartsWith("client/compiledshaders/") && lowerRelPosix.Contains("arm64ec"))
            return true;

        if (lowerRelPosix.StartsWith("backend/test_")
            && (lowerRelPosix.EndsWith(".py") || lowerRelPosix.EndsWith(".cjs")))
            return true;

        return false;
    }

    public static bool IsVulkanOptionalPath(string lowerRelPosix)
    {
        return lowerRelPosix.StartsWith("client/compiledshaders/")
            && lowerRelPosix.Contains("spirv")
            && !lowerRelPosix.Contains("arm64ec");
    }

    public static bool IsUlqOptionalPath(string lowerRelPosix)
    {
        return lowerRelPosix.StartsWith("client/compiledshaders/")
            && lowerRelPosix.Contains("compatibility")
            && !lowerRelPosix.Contains("spirv")
            && !lowerRelPosix.Contains("arm64ec");
    }

    public static bool IsPacificOptionalPath(string lowerRelPosix)
    {
        return lowerRelPosix.StartsWith("client/content/hc_pacific/")
            || lowerRelPosix == "client/content/hc_pacific.rq2"
            || lowerRelPosix == "client/content/hc_pacific.ver";
    }

    /// <summary>
    /// Resolves the effective (Role, OptionalGroup) of a recipe entry under current classification rules,
    /// ensuring older recipes and .wtpack archives automatically benefit from updated optional-group rules.
    /// </summary>
    public static bool IsCoreRole(FileRole role) => role is FileRole.Shell or FileRole.ClientCore;

    public static (FileRole Role, string? OptionalGroup) ResolveEffectiveClassification(RecipeFileEntry entry)
    {
        var (classifiedRole, classifiedGroup) = ClassifyWopFile(entry.RelPath);
        if (classifiedRole == FileRole.OptionalDlc)
            return (FileRole.OptionalDlc, classifiedGroup);

        if (entry.Role == FileRole.OptionalDlc)
            return (FileRole.OptionalDlc, string.IsNullOrWhiteSpace(entry.OptionalGroup) ? OptionalGroupInfantry : entry.OptionalGroup);

        return (entry.Role, entry.OptionalGroup);
    }

    public static HashSet<string> BuildEnabledOptionalGroups(
        bool includeOptionalInfantry,
        IEnumerable<string>? additionalOptionalGroups = null)
    {
        var enabled = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (includeOptionalInfantry)
            enabled.Add(OptionalGroupInfantry);

        if (additionalOptionalGroups != null)
        {
            foreach (string raw in additionalOptionalGroups)
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;
                string g = raw.Trim();
                if (g.Equals("all", StringComparison.OrdinalIgnoreCase))
                {
                    foreach (string known in AllOptionalGroups)
                        enabled.Add(known);
                }
                else
                {
                    enabled.Add(g);
                }
            }
        }
        return enabled;
    }

    public static bool IsOptionalEntryIncluded(
        RecipeFileEntry entry,
        IReadOnlySet<string> enabledOptionalGroups,
        DiffRetentionSelection? diffSelection = null)
    {
        var (role, group) = ResolveEffectiveClassification(entry);
        if (role != FileRole.OptionalDlc)
            return true;

        if (diffSelection != null)
        {
            if (diffSelection.ForceIncludeOptionalRelPaths.Contains(entry.RelPath))
                return true;
            if (diffSelection.HasExplicitFileChoices && diffSelection.ExcludedRelPaths.Contains(entry.RelPath))
                return false;
            if (diffSelection.IsExcludedByUserOrPattern(entry.RelPath))
                return false;
        }

        return !string.IsNullOrEmpty(group) && enabledOptionalGroups.Contains(group);
    }

    public static string GetOptionalGroupDisplayName(string? group) => (group ?? "").ToLowerInvariant() switch
    {
        OptionalGroupInfantry => L.T("core.opt.group.infantry"),
        OptionalGroupRedundant => L.T("core.opt.group.redundant"),
        OptionalGroupVulkan => L.T("core.opt.group.vulkan"),
        OptionalGroupUlq => L.T("core.opt.group.ulq"),
        OptionalGroupPacific => L.T("core.opt.group.hc_pacific"),
        _ => string.IsNullOrWhiteSpace(group) ? L.T("core.opt.group.other") : group
    };

    /// <summary>
    /// Returns true if the file is a pure 3D model (.grp) or texture (.dxp.bin) asset package
    /// under client/content/ or client/content.hq/. Used by ReuseMode.BetterCompatibilityModelsOnly.
    /// </summary>
    public static bool IsModelOrTextureAsset(string relPosix)
    {
        string low = relPosix.ToLowerInvariant();
        if (!low.StartsWith("client/content/") && !low.StartsWith("client/content.hq/"))
            return false;
        return low.EndsWith(".grp") || low.EndsWith(".dxp.bin");
    }

    /// <summary>
    /// Single source of truth for whether a recipe entry may be skipped during packaging
    /// (or preferred from online donor during synthesis) under the given ReuseMode.
    /// </summary>
    public static bool IsEligibleForOnlineReuse(RecipeFileEntry entry, ReuseMode reuseMode)
    {
        if (reuseMode == ReuseMode.AbsoluteCompatibilityStandalone)
            return false;

        var (effectiveRole, _) = ResolveEffectiveClassification(entry);
        if (effectiveRole is not (FileRole.ClientAsset or FileRole.OptionalDlc))
            return false;

        // Non-client files (e.g. CONTINUE.md or backend/test_* under redundant) never exist in online clients
        if (!entry.RelPath.StartsWith("client/", StringComparison.OrdinalIgnoreCase))
            return false;

        return reuseMode == ReuseMode.SmallerSizeAllMatching
            || IsModelOrTextureAsset(entry.RelPath);
    }

    private static readonly HashSet<string> NonHardlinkMutableExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".blk",
        ".json",
        ".ini",
        ".cfg",
        ".txt",
        ".log",
        ".ver",
        ".rq2",
        ".yup",
        ".py",
        ".ps1",
        ".cmd",
        ".bat"
    };

    /// <summary>
    /// Returns true if an entry is safe to NTFS-hardlink from a donor directory.
    /// Excludes user-mutable files and small config/manifest/script files so neither
    /// online launcher updates nor local tweaks can cross-contaminate via shared inodes.
    /// </summary>
    public static bool IsSafeToHardlink(RecipeFileEntry entry)
    {
        if (entry.Role == FileRole.UserInit)
            return false;

        string ext = Path.GetExtension(entry.RelPath);
        if (!string.IsNullOrEmpty(ext) && NonHardlinkMutableExtensions.Contains(ext))
            return false;

        return true;
    }

    public static string GetReuseModeDisplayName(ReuseMode mode) => mode switch
    {
        ReuseMode.AbsoluteCompatibilityStandalone => L.T("core.reuse.absolute"),
        ReuseMode.BetterCompatibilityModelsOnly => L.T("core.reuse.compat"),
        _ => L.T("core.reuse.smaller")
    };

    public static string GetReuseModeShortBadge(ReuseMode mode) => mode switch
    {
        ReuseMode.AbsoluteCompatibilityStandalone => L.T("core.reuse.short.absolute"),
        ReuseMode.BetterCompatibilityModelsOnly => L.T("core.reuse.short.compat"),
        _ => L.T("core.reuse.short.smaller")
    };

    public static string GetReuseModeFileSuffix(ReuseMode mode) => mode switch
    {
        ReuseMode.AbsoluteCompatibilityStandalone => "absolute",
        ReuseMode.BetterCompatibilityModelsOnly => "compat",
        _ => "smaller"
    };
}
