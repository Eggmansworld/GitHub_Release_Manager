using EggmansReleaseManager.Models;
using EggmansReleaseManager.Services;
using EggmansReleaseManager.ViewModels;
using Xunit;

namespace EggmansReleaseManager.Tests;

public class ArchiveCleanupTests
{
    private const string Repo = "o/r";

    private static List<GhRelease> Releases(int n) =>
        Enumerable.Range(1, n).Select(i => new GhRelease { TagName = $"v{i}", PublishedAt = $"2026-01-{i:00}T00:00:00Z" }).ToList();

    /// <summary>v1..v5 on disk + in the DB, a user folder, a snapshot and an untracked file.</summary>
    private static (RepoDb Db, RepoInfo Info, string RepoRoot) Archive(string root)
    {
        var db = new RepoDb();
        var info = db.Ensure(Repo);
        var repoRoot = AppPaths.RepoRoot(root, Repo);
        foreach (var i in Enumerable.Range(1, 5))
        {
            var dir = Path.Combine(repoRoot, $"v{i}");
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, RepoMaintenance.ReleaseNotesFile), "notes");
            foreach (var name in new[] { $"app-v{i}-windows.zip", $"app-v{i}-linux.tar.gz" })
            {
                var p = Path.Combine(dir, name);
                File.WriteAllText(p, new string('x', 100));
                if (!info.Assets.TryGetValue($"v{i}", out var t)) info.Assets[$"v{i}"] = t = new();
                t[name] = new AssetMeta { SizeBytes = 100, Path = p };
            }
        }
        Directory.CreateDirectory(Path.Combine(repoRoot, "my-notes"));
        File.WriteAllText(Path.Combine(repoRoot, "my-notes", "todo.txt"), "mine");
        var snap = Archives.SnapshotFolder(root, Repo, "2026-11-01_10-00-00");
        Directory.CreateDirectory(snap);
        File.WriteAllText(Path.Combine(snap, "r-main.zip"), "snap");
        File.WriteAllText(Path.Combine(repoRoot, "v5", "stray.bin"), "untracked");
        return (db, info, repoRoot);
    }

    [Fact]
    public void Finds_only_release_folders_older_than_the_limit()
    {
        using var t = new TempDir();
        var (_, info, _) = Archive(t.Path);
        info.Assets["v0"] = new() { ["gone.zip"] = new AssetMeta { SizeBytes = 5, Path = "x:\\gone.zip" } };   // DB only

        var over = ArchiveCleanup.FindOverLimit(Repo, info, t.Path, Releases(5), 2);

        Assert.Equal(["v0", "v1", "v2", "v3"], over.Select(o => o.Tag));
        Assert.True(over.Single(o => o.Tag == "v0").DbOnly);
        Assert.All(over.Where(o => !o.DbOnly), o => Assert.Equal(3, o.Files));    // 2 assets + notes
        Assert.DoesNotContain(over, o => o.Path.Contains("my-notes") || o.Path.Contains("_snapshots"));
    }

    [Fact]
    public void Nothing_is_old_when_github_lists_no_releases()
    {
        using var t = new TempDir();
        var (_, info, _) = Archive(t.Path);
        var warnings = new List<string>();
        Assert.Empty(ArchiveCleanup.FindOverLimit(Repo, info, t.Path, [], 2, warnings));
        Assert.Single(warnings);
    }

    [Fact]
    public void Filtered_and_untracked_skip_files_inside_old_releases()
    {
        using var t = new TempDir();
        var (_, info, _) = Archive(t.Path);
        var over = ArchiveCleanup.FindOverLimit(Repo, info, t.Path, Releases(5), 2);
        var skip = new HashSet<string>(over.Select(o => o.Path), StringComparer.OrdinalIgnoreCase);
        var filters = new FilterConfig { Global = new FilterRule { ExcludePlatforms = ["linux"] } };

        var filtered = ArchiveCleanup.FindFiltered(Repo, filters, t.Path, skip);
        Assert.Equal(["app-v4-linux.tar.gz", "app-v5-linux.tar.gz"], filtered.Select(f => Path.GetFileName(f.Path)).OrderBy(x => x));

        foreach (var f in filtered) skip.Add(AppPaths.Normalize(f.Path));
        var untracked = ArchiveCleanup.FindUntracked(Repo, info, t.Path, skip);
        Assert.Equal(["stray.bin", "todo.txt"], untracked.Select(u => Path.GetFileName(u.Path)).OrderBy(x => x));
    }

    [Fact]
    public void Apply_moves_old_releases_and_files_and_updates_the_db()
    {
        using var t = new TempDir();
        var (db, info, repoRoot) = Archive(t.Path);
        var over = ArchiveCleanup.FindOverLimit(Repo, info, t.Path, Releases(5), 3);
        var linux = new CleanupItem(CleanupKind.Filtered, Repo, "v5", Path.Combine(repoRoot, "v5", "app-v5-linux.tar.gz"), 100, 1, "platform.linux");

        var res = ArchiveCleanup.Apply([.. over, linux], db, t.Path, RepoMaintenance.CleanupMode.MoveToFiltered);

        Assert.Equal(3, res.Done);
        Assert.Equal(0, res.Failed);
        Assert.False(Directory.Exists(Path.Combine(repoRoot, "v1")));
        Assert.True(Directory.Exists(Path.Combine(repoRoot, RepoMaintenance.FilteredFolder, "v1")));
        Assert.True(File.Exists(Path.Combine(repoRoot, RepoMaintenance.FilteredFolder, "v5", "app-v5-linux.tar.gz")));
        Assert.Equal(["v3", "v4", "v5"], info.Assets.Keys.OrderBy(k => k));
        Assert.Equal(["app-v5-windows.zip"], info.Assets["v5"].Keys);
        Assert.True(Directory.Exists(Path.Combine(repoRoot, "v3")));
    }

    [Fact]
    public void Untracked_files_start_unticked_in_the_dialog()
    {
        var items = new[]
        {
            new CleanupItem(CleanupKind.OverLimit, Repo, "v1", "c:\\a\\v1", 300, 3, "old"),
            new CleanupItem(CleanupKind.Untracked, Repo, "v5", "c:\\a\\v5\\stray.bin", 9, 1, "not in the repo DB"),
        };
        var vm = new CleanupViewModel("test", items, []);
        Assert.Equal(["v1"], vm.Selected.Select(i => i.Tag));
        vm.IncludeUntracked = true;
        Assert.Equal(2, vm.Selected.Count);
        vm.IncludeOld = false;
        Assert.Equal(CleanupKind.Untracked, Assert.Single(vm.Selected).Kind);
        Assert.Equal(RepoMaintenance.CleanupMode.RecycleBin, vm.Mode);
    }

    [Fact]
    public void Ticking_custom_rules_turns_global_off_and_keeps_inherited_values()
    {
        var cfg = new FilterConfig { Global = new FilterRule { ReleaseLimit = 50, SourceZip = true, ExcludePlatforms = ["linux"], ExcludePatterns = ["*.zsync"] } };
        var vm = new FilterEditorViewModel(cfg, [Repo], Repo, null);
        Assert.True(vm.LimitFollow);

        vm.HasCustomRule = true;

        Assert.False(vm.UseGlobal);
        Assert.False(vm.CanFollowGlobal);
        Assert.True(vm.LimitCustom);                    // was "follow GLOBAL" (50) -> now its own 50
        Assert.Equal(50, vm.LimitCount);
        Assert.True(vm.SourceZip);
        Assert.True(vm.Platforms.Single(p => p.Tag.Id == "linux").Excluded);   // starts as a copy of GLOBAL
        Assert.Equal("*.zsync", vm.ExcludePatternsText);
        var saved = vm.Result();
        Assert.False(AssetFilter.For(saved, Repo).Keep("app-linux.tar.gz"));
        Assert.False(saved.Repos[Repo].UseGlobal);
        Assert.Equal(50, AssetFilter.For(saved, Repo).ReleaseLimit);
        Assert.True(AssetFilter.For(saved, Repo).SourceZip);

        // and GLOBAL can be switched back on
        var vm2 = new FilterEditorViewModel(saved, [Repo], Repo, null);
        vm2.UseGlobal = true;
        Assert.True(vm2.CanFollowGlobal);
        Assert.True(vm2.Result().Repos[Repo].UseGlobal);
    }
}
