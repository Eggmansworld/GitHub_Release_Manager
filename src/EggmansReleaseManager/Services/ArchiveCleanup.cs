using EggmansReleaseManager.Models;

namespace EggmansReleaseManager.Services;

public enum CleanupKind { OverLimit, Filtered, Untracked }

/// <summary>
/// One thing the archive cleanup can remove: a whole release folder that's past the release limit,
/// a file the filters now skip, or a file the DB doesn't know about. <see cref="Path"/> is empty for a
/// release that only exists in the DB (its files are already gone).
/// </summary>
public sealed record CleanupItem(CleanupKind Kind, string Repo, string Tag, string Path, long Size, int Files, string Reason)
{
    public bool IsFolder => Kind == CleanupKind.OverLimit;
    public bool DbOnly => Path.Length == 0;
}

public sealed record CleanupScan(List<CleanupItem> Items, List<string> Warnings);

public sealed record CleanupResult(int Done, int Failed, int Folders, long Bytes);

/// <summary>Finds and removes archive content that no longer fits the rules (release limit, filters, DB).</summary>
public static class ArchiveCleanup
{
    /// <summary>
    /// Releases in the archive that aren't among the newest <paramref name="limit"/> published releases.
    /// <paramref name="fetched"/> must be (at least) the first pages GitHub returned for the repo.
    /// A local folder only counts as a release if the DB knows the tag or it holds release_notes.txt,
    /// so folders you made yourself are never treated as old releases.
    /// </summary>
    public static List<CleanupItem> FindOverLimit(string repoKey, RepoInfo info, string rootFolder,
        IReadOnlyList<GhRelease> fetched, int limit, List<string>? warnings = null)
    {
        var result = new List<CleanupItem>();
        var kept = AssetFilter.ApplyReleaseLimit(fetched, limit);
        if (kept.Count == 0)
        {
            // never treat "GitHub returned nothing" as "everything is old"
            warnings?.Add($"{repoKey}: GitHub listed no releases, so the release limit wasn't checked");
            return result;
        }
        var keepFolders = new HashSet<string>(kept.Select(r => AppPaths.SafeTagFolder(r.FolderTag)), StringComparer.OrdinalIgnoreCase);
        var repoRoot = AppPaths.RepoRoot(rootFolder, repoKey);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var reason = $"older than the newest {limit}";

        // folders on disk
        if (Directory.Exists(repoRoot))
        {
            foreach (var dir in Directory.EnumerateDirectories(repoRoot))
            {
                var name = System.IO.Path.GetFileName(dir);
                if (RepoMaintenance.IsReservedName(name) || keepFolders.Contains(name)) continue;
                var tag = info.Assets.Keys.FirstOrDefault(k => !Archives.IsSnapshotTag(k) &&
                              string.Equals(AppPaths.SafeTagFolder(k), name, StringComparison.OrdinalIgnoreCase));
                var looksLikeRelease = tag is not null || File.Exists(System.IO.Path.Combine(dir, RepoMaintenance.ReleaseNotesFile));
                if (!looksLikeRelease) continue;
                var files = SafeFiles(dir);
                result.Add(new CleanupItem(CleanupKind.OverLimit, repoKey, tag ?? name, dir, files.Sum(f => f.Length), files.Count, reason));
                seen.Add(name);
            }
        }

        // releases the DB still lists but whose folder is already gone
        foreach (var tag in info.Assets.Keys.Where(k => !Archives.IsSnapshotTag(k)))
        {
            var folder = AppPaths.SafeTagFolder(tag);
            if (keepFolders.Contains(folder) || seen.Contains(folder)) continue;
            result.Add(new CleanupItem(CleanupKind.OverLimit, repoKey, tag, "", 0, info.Assets[tag].Count, reason + " (DB entry only)"));
        }
        return result.OrderBy(i => i.Tag, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>Files on disk the filters would skip, excluding anything inside <paramref name="skipFolders"/>.</summary>
    public static List<CleanupItem> FindFiltered(string repoKey, FilterConfig filters, string rootFolder, ISet<string> skipFolders, CancellationToken ct = default) =>
        RepoMaintenance.FindFilteredLocal([repoKey], filters, rootFolder, ct)
            .Where(f => !InAny(f.Path, skipFolders))
            .Select(f => new CleanupItem(CleanupKind.Filtered, repoKey, TagOf(repoKey, rootFolder, f.Path), f.Path, f.Size, 1, f.Reason))
            .ToList();

    /// <summary>Files on disk the DB doesn't know about (outside snapshot/orphan folders and the skip set).</summary>
    public static List<CleanupItem> FindUntracked(string repoKey, RepoInfo info, string rootFolder, ISet<string> skipPaths)
    {
        var repoRoot = AppPaths.RepoRoot(rootFolder, repoKey);
        return RepoMaintenance.FindOrphans(repoKey, rootFolder, info)
            .Where(p => !InAny(p, skipPaths) && !skipPaths.Contains(AppPaths.Normalize(p)))
            .Where(p => !System.IO.Path.GetRelativePath(repoRoot, p).StartsWith(Archives.SnapshotsFolder + System.IO.Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            .Select(p => new CleanupItem(CleanupKind.Untracked, repoKey, TagOf(repoKey, rootFolder, p), p, SafeLength(p), 1,
                p.EndsWith(".part", StringComparison.OrdinalIgnoreCase) ? "unfinished download" : "not in the repo DB"))
            .ToList();
    }

    /// <summary>Removes the given items (Recycle Bin or move to owner_repo\_filtered\) and updates the DB.</summary>
    public static CleanupResult Apply(IReadOnlyList<CleanupItem> items, RepoDb db, string rootFolder, RepoMaintenance.CleanupMode mode)
    {
        var done = new List<CleanupItem>();
        var failed = 0;
        var onDisk = items.Where(i => !i.DbOnly).ToList();

        if (mode == RepoMaintenance.CleanupMode.RecycleBin)
        {
            foreach (var group in onDisk.GroupBy(i => i.Repo))
            {
                var list = group.ToList();
                RecycleBin.Send(list.Select(i => i.Path));
                foreach (var i in list)
                    if (!File.Exists(i.Path) && !Directory.Exists(i.Path)) done.Add(i); else failed++;
            }
        }
        else
        {
            foreach (var i in onDisk)
            {
                try
                {
                    var repoRoot = AppPaths.RepoRoot(rootFolder, i.Repo);
                    var dest = UniqueDest(System.IO.Path.Combine(repoRoot, RepoMaintenance.FilteredFolder, System.IO.Path.GetRelativePath(repoRoot, i.Path)));
                    Directory.CreateDirectory(System.IO.Path.GetDirectoryName(dest)!);
                    if (i.IsFolder) Directory.Move(i.Path, dest); else File.Move(i.Path, dest);
                    done.Add(i);
                }
                catch { failed++; }
            }
        }
        done.AddRange(items.Where(i => i.DbOnly));

        // DB: whole releases go; single files drop their asset entry
        foreach (var repoGroup in done.GroupBy(i => i.Repo))
        {
            if (!db.Repos.TryGetValue(repoGroup.Key, out var info)) continue;
            foreach (var i in repoGroup.Where(i => i.Kind == CleanupKind.OverLimit)) info.Assets.Remove(i.Tag);
            var gone = new HashSet<string>(repoGroup.Where(i => !i.IsFolder).Select(i => AppPaths.Normalize(i.Path)), StringComparer.OrdinalIgnoreCase);
            foreach (var (tag, assets) in info.Assets.ToList())
            {
                foreach (var name in assets.Where(a => gone.Contains(AppPaths.Normalize(a.Value.Path))).Select(a => a.Key).ToList())
                    assets.Remove(name);
                if (assets.Count == 0) info.Assets.Remove(tag);
            }
        }

        // release folders left holding only release notes / FILE_ID.DIZ go too
        var folders = done.Count(i => i.IsFolder && !i.DbOnly);
        foreach (var dir in done.Where(i => !i.IsFolder && !i.DbOnly).Select(i => System.IO.Path.GetDirectoryName(i.Path)!).Distinct(StringComparer.OrdinalIgnoreCase))
            if (RepoMaintenance.RemoveIfOnlyNotes(dir)) folders++;

        return new CleanupResult(done.Count, failed, folders, done.Sum(i => i.Size));
    }

    // ───────── helpers ─────────

    private static List<FileInfo> SafeFiles(string dir)
    {
        try { return new DirectoryInfo(dir).EnumerateFiles("*", SearchOption.AllDirectories).ToList(); }
        catch { return []; }
    }

    private static long SafeLength(string path)
    {
        try { return new FileInfo(path).Length; } catch { return 0; }
    }

    private static bool InAny(string path, ISet<string> folders) =>
        folders.Any(f => path.StartsWith(f.TrimEnd(System.IO.Path.DirectorySeparatorChar) + System.IO.Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));

    private static string TagOf(string repoKey, string rootFolder, string path)
    {
        var rel = System.IO.Path.GetRelativePath(AppPaths.RepoRoot(rootFolder, repoKey), path);
        var parts = rel.Split(System.IO.Path.DirectorySeparatorChar);
        return parts.Length > 1 ? parts[0] : "(repo root)";
    }

    private static string UniqueDest(string dest)
    {
        if (!File.Exists(dest) && !Directory.Exists(dest)) return dest;
        for (var n = 2; ; n++)
        {
            var candidate = $"{dest} ({n})";
            if (!File.Exists(candidate) && !Directory.Exists(candidate)) return candidate;
        }
    }
}
