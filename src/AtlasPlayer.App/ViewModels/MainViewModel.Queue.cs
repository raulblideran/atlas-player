using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using AtlasPlayer.Core.Playback;

namespace AtlasPlayer.App.ViewModels;

/// <summary>A row of the queue: a file of the playlist (or of the torrent playing), the one playing marked.</summary>
public sealed partial class QueueItem(int index, string name, string detail, bool isCurrent, bool canEdit) : ObservableObject
{
    public int Index { get; } = index;
    public string Name { get; } = name;
    /// <summary>Its folder (or the torrent's size): which "01 Intro.flac" this is.</summary>
    public string Detail { get; } = detail;
    public bool IsCurrent { get; } = isCurrent;
    /// <summary>Can be moved and taken off (a torrent's files can't: they're the torrent's).</summary>
    public bool CanEdit { get; } = canEdit;
    public string Number => (Index + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
}

/// <summary>
/// The queue panel (Q, the bar's Queue button): what plays and what's next, to jump to, reorder,
/// take off, clear, or keep as an .m3u. mpv's playlist is the queue (a folder's files, several
/// opened together, files added later); a torrent's files are its own list.
/// </summary>
public sealed partial class MainViewModel
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(QueueTip))]
    private bool _isQueueOpen;

    public ObservableCollection<QueueItem> QueueItems { get; } = [];

    public bool HasQueueItems => QueueItems.Count > 0;
    /// <summary>Its entries can be reordered, taken off and saved (not a torrent's files).</summary>
    public bool CanEditQueue => !IsTorrent && HasQueueItems;
    public string QueueTip => IsQueueOpen ? "Hide the queue (Q)" : "Queue (Q)";

    /// <summary>"4 files", "Torrent: 12 files", or what's there when it's empty.</summary>
    public string QueueSummary => QueueItems.Count switch
    {
        0 => IsDiscMode ? "A disc plays: its titles and chapters are in the Titles and chapters menu." : "Nothing in the queue. Open or drop files to fill it.",
        1 => IsTorrent ? "Torrent: 1 file" : "1 file",
        var n => (IsTorrent ? "Torrent: " : "") + $"{n} files",
    };

    [RelayCommand]
    private void ToggleQueue()
    {
        IsQueueOpen = !IsQueueOpen;
        if (IsQueueOpen) RefreshQueue();
    }

    [RelayCommand] private void CloseQueue() => IsQueueOpen = false;

    /// <summary>The panel's rows, read again from the engine (or the torrent's files).</summary>
    public void RefreshQueue()
    {
        if (IsTorrent)
        {
            Replace(QueueItems, TorrentFiles.Select((f, i) =>
                new QueueItem(i, f.Name, f.Size, ReferenceEquals(f, SelectedTorrentFile), canEdit: false)));
        }
        else if (_player is null || IsDiscMode || IsIdle)
        {
            QueueItems.Clear();
        }
        else
        {
            Replace(QueueItems, _player.Playlist().Select((e, i) => new QueueItem(i, e.Name, Folder(e.Path), e.Current, canEdit: true)));
        }
        OnPropertyChanged(nameof(HasQueueItems));
        OnPropertyChanged(nameof(CanEditQueue));
        OnPropertyChanged(nameof(QueueSummary));

        static string Folder(string path) => path.Contains("://", StringComparison.Ordinal) ? ""
            : Path.GetFileName(Path.GetDirectoryName(path)) ?? "";
    }

    [RelayCommand]
    private void PlayQueueItem(QueueItem? item)
    {
        if (item is null) return;
        if (IsTorrent)
        {
            if (item.Index < TorrentFiles.Count) SelectedTorrentFile = TorrentFiles[item.Index];
        }
        else _player?.PlayIndex(item.Index);
        RefreshQueue();
    }

    [RelayCommand]
    private void RemoveQueueItem(QueueItem? item)
    {
        if (item is null || !item.CanEdit || _player is null) return;
        _player.RemoveAt(item.Index);
        RefreshQueue();
    }

    /// <summary>Drag and drop in the panel: the entry at <paramref name="from"/> ends up at <paramref name="to"/>.</summary>
    public void MoveQueueItem(int from, int to)
    {
        if (IsTorrent || _player is null || from == to || from < 0 || to < 0 || from >= QueueItems.Count || to >= QueueItems.Count) return;
        _player.Move(from, to);
        RefreshQueue();
    }

    /// <summary>Everything but what plays comes off the queue.</summary>
    [RelayCommand]
    private void ClearQueue()
    {
        if (IsTorrent || _player is null) return;
        _player.ClearQueue();
        RefreshQueue();
    }

    [RelayCommand]
    private async Task SaveQueue()
    {
        if (IsTorrent || _player is null || Dialogs is null) return;
        var entries = _player.Playlist();
        if (entries.Count == 0) return;
        var name = entries.FirstOrDefault(e => e.Current) is { } playing && !playing.Path.Contains("://", StringComparison.Ordinal)
            ? Path.GetFileName(Path.GetDirectoryName(playing.Path)) : null;
        if (await Dialogs.PickPlaylistSaveAsync(string.IsNullOrEmpty(name) ? "Queue.m3u" : name + ".m3u") is not { } file) return;
        try
        {
            await File.WriteAllTextAsync(file, M3u.Write(entries.Select(e => (e.Path, e.Title)), file), new System.Text.UTF8Encoding(false));
            ShowStatus($"Queue saved as {Path.GetFileName(file)}");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            ShowStatus($"Couldn't save the queue: {e.Message}");
        }
    }

    [RelayCommand]
    private async Task LoadQueue()
    {
        if (Dialogs is null || await Dialogs.PickPlaylistFileAsync() is not { } file) return;
        await OpenPlaylistFileAsync(file);
    }

    /// <summary>An .m3u's files play in its order: the first now, the rest queued.</summary>
    internal async Task OpenPlaylistFileAsync(string file)
    {
        IReadOnlyList<string> entries;
        try { entries = M3u.Read(await File.ReadAllTextAsync(file), file); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            ShowStatus($"Couldn't read the playlist: {e.Message}");
            return;
        }
        var local = entries.Where(e => !e.Contains("://", StringComparison.Ordinal) && (File.Exists(e) || Directory.Exists(e))).ToList();
        var missing = entries.Count(e => !e.Contains("://", StringComparison.Ordinal)) - local.Count;
        if (local.Count == 0)
        {
            if (entries.FirstOrDefault(e => e.Contains("://", StringComparison.Ordinal)) is { } link) await OpenInputAsync(link);
            else ShowStatus("None of the playlist's files are there");
            return;
        }
        // In the playlist's own order: dropped files of one folder would be sorted by name.
        await OpenInputAsync(local[0]);
        foreach (var more in local.Skip(1))
            if (!IsDiscMode && _player is not null) _player.Append(more);
        if (missing > 0) ShowStatus($"{missing} of the playlist's files aren't there");
        RefreshQueue();
    }
}
