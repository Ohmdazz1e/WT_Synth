namespace WtSynth.Core;

public static class Classification
{
    public const string OptionalGroupInfantry = "infantry";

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
        "probe-pid.txt"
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

    /// <summary>Personal / non-template saves and unused legacy binaries excluded during ingest.</summary>
    public static readonly HashSet<string> ExcludedWopRelativePaths = new(StringComparer.OrdinalIgnoreCase)
    {
        "client/win64/aces-min-cpu.exe",
        "client/MariMariYeah.blk",
        "client/shader_warmup_status.blk",
        "data/launcher.log",
        "data/startup-error.log",
        "data/active-save.txt"
    };

    public static readonly HashSet<string> ExcludedSaveAccounts = new(StringComparer.OrdinalIgnoreCase)
    {
        "MariMariYeah"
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

        // Everything outside client/ is offline shell
        if (parts[0] != "client")
        {
            return (FileRole.Shell, null);
        }

        // Optional infantry DLC resources (content, content.hq, patch)
        if (IsInfantryOptionalPath(low))
        {
            return (FileRole.OptionalDlc, OptionalGroupInfantry);
        }

        // Patched & engine-coupled client core, plus pre-staged offline decal textures
        // under client/cache/content/ (must always be bundled rather than skipped against online donors)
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
        return lowerRelPosix.StartsWith("client/content/pkg_infantry/")
            || lowerRelPosix.StartsWith("client/content.hq/pkg_infantry_hq/")
            || lowerRelPosix.StartsWith("client/patch/content/pkg_infantry/")
            || lowerRelPosix.StartsWith("client/patch/content.hq/pkg_infantry_hq/")
            || lowerRelPosix == "client/content/infantry.rq2"
            || lowerRelPosix == "client/content/infantry.ver";
    }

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

        if (entry.Role is not (FileRole.ClientAsset or FileRole.OptionalDlc))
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
