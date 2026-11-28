using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using EggmansReleaseManager.Services;

namespace EggmansReleaseManager.ViewModels;

public sealed partial class CleanupRow : ObservableObject
{
    public required CleanupItem Item { get; init; }
    public Action? Changed { get; set; }
    [ObservableProperty] private bool _isSelected;
    partial void OnIsSelectedChanged(bool value) => Changed?.Invoke();

    public string Kind => Item.Kind switch
    {
        CleanupKind.OverLimit => "OLD",
        CleanupKind.Filtered => "SKIP",
        _ => "UNTRK",
    };
    public bool IsOld => Item.Kind == CleanupKind.OverLimit;
    public bool IsUntracked => Item.Kind == CleanupKind.Untracked;
    public string Repo => Item.Repo;
    public string Tag => Item.Tag;
    public string Name => Item.IsFolder
        ? Item.DbOnly ? "(DB entry only - files already gone)" : $"[whole release: {Item.Files} file(s)]"
        : Path.GetFileName(Item.Path);
    public string Size => Item.DbOnly ? "-" : Fmt.BytesOrZero(Item.Size);
    public string Reason => Item.Reason;
}

/// <summary>The archive cleanup dialog: what was found, what's ticked, and how to remove it.</summary>
public sealed partial class CleanupViewModel : ObservableObject
{
    public string Context { get; }
    public ObservableCollection<CleanupRow> Rows { get; } = [];
    public string WarningsText { get; }
    public bool HasWarnings => WarningsText.Length > 0;

    [ObservableProperty] private bool _includeOld = true;
    [ObservableProperty] private bool _includeFiltered = true;
    [ObservableProperty] private bool _includeUntracked;
    [ObservableProperty] private bool _recycle = true;
    [ObservableProperty] private bool _move;
    [ObservableProperty] private string _summary = "";

    public string OldLabel { get; }
    public string FilteredLabel { get; }
    public string UntrackedLabel { get; }
    public bool HasOld { get; }
    public bool HasFiltered { get; }
    public bool HasUntracked { get; }

    private bool _bulk;

    public CleanupViewModel(string context, IEnumerable<CleanupItem> items, IEnumerable<string> warnings)
    {
        Context = context;
        foreach (var i in items.OrderBy(i => i.Kind).ThenBy(i => i.Repo, StringComparer.OrdinalIgnoreCase).ThenBy(i => i.Tag, StringComparer.OrdinalIgnoreCase))
        {
            var row = new CleanupRow { Item = i, IsSelected = i.Kind != CleanupKind.Untracked };
            row.Changed = UpdateSummary;
            Rows.Add(row);
        }
        WarningsText = string.Join(Environment.NewLine, warnings);

        string Label(CleanupKind k, string title)
        {
            var r = Rows.Where(x => x.Item.Kind == k).ToList();
            return $"{title} ({r.Count} · {Fmt.BytesOrZero(r.Sum(x => x.Item.Size))})";
        }
        OldLabel = Label(CleanupKind.OverLimit, "RELEASES PAST THE LiMiT");
        FilteredLabel = Label(CleanupKind.Filtered, "SKiPPED BY FiLTERS");
        UntrackedLabel = Label(CleanupKind.Untracked, "UNTRACKED FiLES");
        HasOld = Rows.Any(r => r.Item.Kind == CleanupKind.OverLimit);
        HasFiltered = Rows.Any(r => r.Item.Kind == CleanupKind.Filtered);
        HasUntracked = Rows.Any(r => r.Item.Kind == CleanupKind.Untracked);
        UpdateSummary();
    }

    partial void OnIncludeOldChanged(bool value) => SetKind(CleanupKind.OverLimit, value);
    partial void OnIncludeFilteredChanged(bool value) => SetKind(CleanupKind.Filtered, value);
    partial void OnIncludeUntrackedChanged(bool value) => SetKind(CleanupKind.Untracked, value);

    private void SetKind(CleanupKind kind, bool on)
    {
        _bulk = true;
        foreach (var r in Rows.Where(r => r.Item.Kind == kind)) r.IsSelected = on;
        _bulk = false;
        UpdateSummary();
    }

    public IReadOnlyList<CleanupItem> Selected => Rows.Where(r => r.IsSelected).Select(r => r.Item).ToList();

    public RepoMaintenance.CleanupMode Mode => Move ? RepoMaintenance.CleanupMode.MoveToFiltered : RepoMaintenance.CleanupMode.RecycleBin;

    public int SelectedFiles => Rows.Where(r => r.IsSelected).Sum(r => r.Item.DbOnly ? 0 : r.Item.Files);
    public long SelectedBytes => Rows.Where(r => r.IsSelected).Sum(r => r.Item.Size);

    private void UpdateSummary()
    {
        if (_bulk) return;
        var sel = Rows.Where(r => r.IsSelected).ToList();
        var releases = sel.Count(r => r.Item.IsFolder);
        Summary = sel.Count == 0 ? "nothing selected"
            : $"{releases} release(s) + {sel.Count - releases} file(s) · {Fmt.BytesOrZero(SelectedBytes)}";
    }
}
