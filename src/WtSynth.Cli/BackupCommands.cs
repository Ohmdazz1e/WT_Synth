using System.Text.Json;
using WtSynth.Core;

namespace WtSynth.Cli;

internal static partial class Program
{
    private static async Task<int> CmdBackupAsync(string command, string[] args)
    {
        var map = ParseArgs(args);
        bool json = HasFlag(map, "json");
        IProgress<ProgressUpdate> progress = CreateConsoleProgress();

        BackupRestoreOptions RestoreOptions() => new(
            HasFlag(map, "scopes") ? ParseBackupScopes(RequireArg(map, "scopes"), BackupScope.All) : null, Accounts(map),
            HasFlag(map, "clean-scope"), !HasFlag(map, "no-safety-backup"));

        switch (command)
        {
            case "backup-create":
                var scopes = ParseBackupScopes(OptionalArg(map, "scopes"), BackupScope.Default);
                if (HasFlag(map, "include-skins")) scopes |= BackupScope.UserSkins;
                if (HasFlag(map, "include-missions")) scopes |= BackupScope.UserMissions;
                if (HasFlag(map, "include-replays")) scopes |= BackupScope.Replays;
                if (HasFlag(map, "include-screenshots")) scopes |= BackupScope.Screenshots;
                if (HasFlag(map, "no-mods")) scopes &= ~BackupScope.Mods;
                if (HasFlag(map, "no-config")) scopes &= ~BackupScope.ClientConfig;
                var options = new BackupOptions(scopes, Accounts(map), OptionalArg(map, "out"), OptionalArg(map, "note"),
                    Pinned: HasFlag(map, "pin"), AllowRunning: HasFlag(map, "allow-running"));
                var created = await UserBackupManager.CreateAsync(RequireArg(map, "wop"), options, progress);
                PrintBackup(created);
                break;
            case "backup-list":
                var backups = UserBackupManager.List(RequireArg(map, "dir"));
                if (json) WriteJson(backups);
                else foreach (var item in backups) PrintBackup(item);
                break;
            case "backup-inspect":
                var info = UserBackupManager.Inspect(RequireArg(map, "backup"));
                if (json) WriteJson(info);
                else PrintBackup(info);
                break;
            case "backup-verify":
                await UserBackupManager.VerifyAsync(RequireArg(map, "backup"), progress);
                Console.WriteLine(L.T("cli.backup.verify_ok"));
                break;
            case "backup-diff":
                var differences = await UserBackupManager.DiffAsync(RequireArg(map, "backup"),
                    RequireArg(map, "wop"), RestoreOptions());
                if (json) WriteJson(differences);
                else foreach (var difference in differences) Console.WriteLine($"{difference.Status,-10} {difference.Path}");
                break;
            case "backup-restore":
                var result = await UserBackupManager.RestoreAsync(RequireArg(map, "backup"),
                    RequireArg(map, "wop"), RestoreOptions(), progress);
                Console.WriteLine(L.F("cli.backup.restored", result.Restored, result.Removed));
                PrintRecoveryLocations(null, result.SafetyBackupPath);
                break;
            case "backup-prune":
                long? limit = HasFlag(map, "max-mb") ? checked(long.Parse(RequireArg(map, "max-mb")) * 1024 * 1024) : null;
                foreach (string path in UserBackupManager.Prune(RequireArg(map, "dir"),
                    int.Parse(OptionalArg(map, "keep") ?? "10"), limit, HasFlag(map, "include-manual"), HasFlag(map, "dry-run")))
                    Console.WriteLine(path);
                break;
        }
        return 0;
    }

    private static async Task<int> CmdSnapshotAsync(string command, string[] args)
    {
        var map = ParseArgs(args);
        string root = RequireArg(map, "wop");
        string? id = OptionalArg(map, "id");
        bool json = HasFlag(map, "json");
        switch (command)
        {
            case "snapshot-list":
                var points = RestorePoints.List(root);
                bool pending = RestorePoints.NeedsRecovery(root);
                if (json) WriteJson(new { PendingRecovery = pending, RestorePoints = points });
                else
                {
                    if (pending) Console.WriteLine(L.T("cli.snapshot.pending"));
                    foreach (var point in points)
                        Console.WriteLine(L.F("cli.snapshot.row", point.Id, WtSynthLocalization.FormatOperationName(point.Operation), point.Files, Hashing.FormatBytes(point.CopiedBytes)));
                }
                break;
            case "snapshot-preview":
                var preview = await RestorePoints.PreviewAsync(root, id);
                if (json) WriteJson(preview);
                else
                {
                    Console.WriteLine(L.F("cli.snapshot.preview_head", preview.Point.Id, WtSynthLocalization.FormatOperationName(preview.Point.Operation), preview.Point.Files));
                    foreach (string conflict in preview.Conflicts) Console.WriteLine(L.F("cli.snapshot.conflict", conflict));
                }
                break;
            case "snapshot-rollback":
                var result = await RestorePoints.RollbackAsync(root, id, HasFlag(map, "accept-conflicts"));
                Console.WriteLine(L.F("cli.snapshot.rolled_back", result.Id));
                if (result.SafetyDirectory != null) Console.WriteLine(L.F("cli.snapshot.safety_dir", result.SafetyDirectory));
                break;
            case "snapshot-recover":
                Console.WriteLine(await RestorePoints.RecoverAsync(root)
                    ? L.T("cli.snapshot.recovered") : L.T("cli.snapshot.none_pending"));
                break;
            case "snapshot-delete":
                int choices = (HasFlag(map, "id") ? 1 : 0) + (HasFlag(map, "all") ? 1 : 0) + (HasFlag(map, "keep") ? 1 : 0);
                if (choices != 1) throw new ArgumentException(L.T("cli.err.snapshot_delete_choice"));
                if (HasFlag(map, "id"))
                    RestorePoints.Delete(root, RequireArg(map, "id"), HasFlag(map, "cascade-older"));
                else
                    Console.WriteLine(L.F("cli.snapshot.pruned", RestorePoints.Prune(root, HasFlag(map, "all") ? 0 : int.Parse(RequireArg(map, "keep")))));
                break;
        }
        return 0;
    }

    private static string[]? Accounts(Dictionary<string, List<string>> map) => HasFlag(map, "accounts")
        ? RequireArg(map, "accounts").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) : null;

    private static BackupScope ParseBackupScopes(string? words, BackupScope fallback)
    {
        if (words == null) return fallback;
        BackupScope scopes = BackupScope.None;
        foreach (string word in words.Split(',', StringSplitOptions.TrimEntries))
        {
            scopes |= word.ToLowerInvariant() switch
            {
                "saves" => BackupScope.Saves,
                "native" => BackupScope.OfflineNativeSaves,
                "config" => BackupScope.ClientConfig,
                "mods" => BackupScope.Mods,
                "skins" => BackupScope.UserSkins,
                "missions" => BackupScope.UserMissions,
                "replays" => BackupScope.Replays,
                "screenshots" => BackupScope.Screenshots,
                _ => throw new ArgumentException(L.F("cli.err.unknown_backup_scope", word))
            };
        }
        return scopes;
    }

    private static void PrintBackup(BackupInfo info) =>
        Console.WriteLine(L.F("cli.backup.row", info.Path, info.Manifest.CreatedAtUtc, info.Manifest.Trigger, info.Manifest.Files.Length, Hashing.FormatBytes(info.ArchiveBytes), info.Manifest.Note));

    private static void PrintRecoveryLocations(string? restorePoint, string? backup)
    {
        if (restorePoint != null) Console.WriteLine(L.F("cli.backup.restore_point", restorePoint));
        if (backup != null) Console.WriteLine(L.F("cli.backup.archive", backup));
    }

    private static void WriteJson<T>(T value) => Console.WriteLine(JsonSerializer.Serialize(value, RecipeSerializer.JsonOptions));
}
