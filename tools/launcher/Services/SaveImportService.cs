using System.IO;
using System.IO.Compression;
using System.Text.RegularExpressions;

namespace RedHexLauncher.Services;

public sealed record SaveImportResult(
    bool Ok,
    int SlotFoldersImported,
    bool ImportedStorage,
    string? BackupFolder,
    string Message);

/// <summary>
/// Imports save archives (<c>SARCxxxx~...zip</c>) and migrates older release saves,
/// matching <c>release/RedHex.ps1</c>'s <c>Import-Save</c> and <c>Copy-OldSaves</c>.
/// </summary>
public static class SaveImportService
{
    private static readonly Regex SlotFolderRegex = new(@"^(?:SARC\d+|Player)~", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static string SaveSlotPath(string dataDir, string titleId) =>
        Path.Combine(dataDir, titleId, "saves", "0009000000000001", $"00000000-0000-0000-0000-0000{titleId.ToLowerInvariant()}");

    public static SaveImportResult ImportSaveZip(string rootDir, string titleId, string zipPath)
    {
        if (string.IsNullOrWhiteSpace(titleId))
            return new SaveImportResult(false, 0, false, null, Strings.Get("Tools_ImportSaveNeedGame"));

        var dataDir = StoragePaths.DataDir(rootDir);
        var slot = SaveSlotPath(dataDir, titleId);
        var tmp = Path.Combine(Path.GetTempPath(), "redhex-save-" + Guid.NewGuid().ToString("n"));
        try
        {
            Directory.CreateDirectory(tmp);
            ZipFile.ExtractToDirectory(zipPath, tmp);

            var slotDirs = Directory.GetDirectories(tmp, "*", SearchOption.AllDirectories)
                .Where(d => SlotFolderRegex.IsMatch(Path.GetFileName(d)))
                .ToList();
            if (slotDirs.Count == 0)
                return new SaveImportResult(false, 0, false, null, Strings.Get("Tools_ImportSaveNoSlots"));

            var backup = Path.Combine(dataDir, $"save-backup-{DateTime.Now:yyyyMMdd-HHmmss}");
            bool backupCreated = false;
            if (Directory.Exists(slot))
            {
                Directory.CreateDirectory(backup);
                Directory.Move(slot, Path.Combine(backup, "slot"));
                backupCreated = true;
            }

            Directory.CreateDirectory(slot);
            foreach (var dir in slotDirs)
                CopyDirectory(dir, Path.Combine(slot, Path.GetFileName(dir)));

            var storageDir = Directory.GetDirectories(tmp, "storage", SearchOption.AllDirectories)
                .FirstOrDefault();
            bool importedStorage = false;
            if (storageDir != null)
            {
                var targetStorage = Path.Combine(dataDir, titleId, "storage");
                if (Directory.Exists(targetStorage))
                {
                    Directory.CreateDirectory(backup);
                    Directory.Move(targetStorage, Path.Combine(backup, "storage"));
                    backupCreated = true;
                }
                CopyDirectory(storageDir, targetStorage);
                importedStorage = true;
            }

            var msg = importedStorage
                ? Strings.Get("Tools_ImportSaveDoneWithStorage", slotDirs.Count)
                : Strings.Get("Tools_ImportSaveDone", slotDirs.Count);
            if (backupCreated)
                msg += "\n" + Strings.Get("Tools_ImportSaveBackupNote", backup);

            return new SaveImportResult(true, slotDirs.Count, importedStorage, backupCreated ? backup : null, msg);
        }
        catch (Exception ex)
        {
            return new SaveImportResult(false, 0, false, null, Strings.Get("Tools_ImportSaveFailed", ex.Message));
        }
        finally
        {
            try { if (Directory.Exists(tmp)) Directory.Delete(tmp, recursive: true); } catch { }
        }
    }

    public static string? FindOldSavesSource(string rootDir, string titleId)
    {
        if (string.IsNullOrWhiteSpace(titleId)) return null;
        var dataDir = Path.GetFullPath(StoragePaths.DataDir(rootDir));
        var currentSaves = Path.Combine(dataDir, titleId, "saves");
        if (Directory.Exists(currentSaves)) return null;

        var candidates = new List<string> { rootDir };
        var parent = Path.GetDirectoryName(rootDir);
        if (!string.IsNullOrWhiteSpace(parent) && Directory.Exists(parent))
        {
            try { candidates.AddRange(Directory.GetDirectories(parent)); } catch { }
        }

        string? bestRoot = null;
        DateTime bestTime = DateTime.MinValue;
        foreach (var cand in candidates)
        {
            var candData = Path.GetFullPath(Path.Combine(cand, "data"));
            if (string.Equals(candData, dataDir, StringComparison.OrdinalIgnoreCase))
                continue;
            var saves = Path.Combine(candData, titleId, "saves");
            if (!Directory.Exists(saves)) continue;
            var writeTime = Directory.GetLastWriteTimeUtc(saves);
            if (bestRoot == null || writeTime > bestTime)
            {
                bestRoot = cand;
                bestTime = writeTime;
            }
        }
        return bestRoot;
    }

    public static void CopyOldSaves(string sourceRoot, string rootDir, string titleId)
    {
        var srcSaves = Path.Combine(sourceRoot, "data", titleId, "saves");
        if (!Directory.Exists(srcSaves)) return;
        var dstSaves = Path.Combine(StoragePaths.DataDir(rootDir), titleId, "saves");
        CopyDirectory(srcSaves, dstSaves);
    }

    private static void CopyDirectory(string src, string dst)
    {
        Directory.CreateDirectory(dst);
        foreach (var file in Directory.GetFiles(src, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(src, file);
            var target = Path.Combine(dst, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, overwrite: true);
        }
    }
}
