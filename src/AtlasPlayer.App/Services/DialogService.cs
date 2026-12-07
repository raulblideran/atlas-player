using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Platform.Storage;
using AtlasPlayer.App.ViewModels;
using AtlasPlayer.App.Views;

namespace AtlasPlayer.App.Services;

public sealed class DialogService(Window owner, Func<MainViewModel> vm) : IDialogService
{
    private static readonly FilePickerFileType Media = new("Video & audio")
    {
        Patterns = ["*.mkv", "*.mp4", "*.m4v", "*.avi", "*.mov", "*.wmv", "*.ts", "*.m2ts", "*.mts", "*.webm", "*.flv",
                    "*.mpg", "*.mpeg", "*.vob", "*.ogv", "*.3gp", "*.hevc", "*.h265", "*.rmvb", "*.iso", "*.mka",
                    "*.flac", "*.mp3", "*.m4a", "*.opus", "*.ogg", "*.wav", "*.ac3", "*.dts", "*.thd", "*.y4m",
                    "*.ifo", "*.bdmv", "*.mpls", "*.cue", "*.cda", "*.ape", "*.wv", "*.dsf", "*.dff"],
    };

    private static readonly FilePickerFileType Subs = new("Subtitles")
    {
        Patterns = ["*.srt", "*.ass", "*.ssa", "*.sub", "*.idx", "*.vtt", "*.sup"],
    };

    public async Task<string?> PickMediaFileAsync()
    {
        var files = await owner.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Open video",
            AllowMultiple = false,
            FileTypeFilter = [Media, FilePickerFileTypes.All],
        });
        return files.FirstOrDefault()?.TryGetLocalPath();
    }

    /// <summary>A folder of videos, or a DVD (VIDEO_TS) or Blu-ray (BDMV) folder.</summary>
    public async Task<string?> PickFolderAsync()
    {
        var folders = await owner.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Open folder, DVD or Blu-ray",
            AllowMultiple = false,
        });
        return folders.FirstOrDefault()?.TryGetLocalPath();
    }

    public async Task<string?> PickSubtitleFileAsync()
    {
        var files = await owner.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Load subtitles",
            AllowMultiple = false,
            FileTypeFilter = [Subs, FilePickerFileTypes.All],
        });
        return files.FirstOrDefault()?.TryGetLocalPath();
    }

    private static readonly FilePickerFileType Playlists = new("Playlists") { Patterns = ["*.m3u", "*.m3u8"] };

    public async Task<string?> PickPlaylistFileAsync()
    {
        var files = await owner.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Load a playlist",
            AllowMultiple = false,
            FileTypeFilter = [Playlists, FilePickerFileTypes.All],
        });
        return files.FirstOrDefault()?.TryGetLocalPath();
    }

    public async Task<string?> PickPlaylistSaveAsync(string suggestedName)
    {
        var file = await owner.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Save the queue",
            SuggestedFileName = suggestedName,
            DefaultExtension = "m3u",
            FileTypeChoices = [Playlists],
        });
        return file?.TryGetLocalPath();
    }

    public async Task<string?> AskLinkAsync()
    {
        var clip = await ReadClipboardTextAsync();
        return await new OpenLinkDialog(new OpenLinkDialogViewModel(clip)).ShowDialog<string?>(owner);
    }

    public Task<string?> PickDiscAsync() => new OpenDiscDialog().ShowDialog<string?>(owner);

    public Task ShowRipperAsync(string? drive) =>
        new RipDialog { DataContext = new RipDialogViewModel(vm(), OpticalDrives.Find(), drive) }.ShowDialog(owner);

    public async Task ShowDownloaderAsync(string? url)
    {
        var initial = url ?? await ReadClipboardTextAsync();
        await new DownloadDialog { DataContext = new DownloadDialogViewModel(vm(), initial) }.ShowDialog(owner);
    }

    public async Task<string?> ReadClipboardTextAsync() =>
        owner.Clipboard is { } c ? await c.TryGetTextAsync() : null;

    public Task ShowSettingsAsync(SettingsSection section = SettingsSection.None) =>
        new SettingsWindow(section) { DataContext = vm() }.ShowDialog(owner);

    public async Task CopyToClipboardAsync(string text)
    {
        if (owner.Clipboard is { } c) await c.SetTextAsync(text);
    }

    public async Task<bool> ConfirmAsync(string title, string message, string yes)
    {
        var dialog = new Window
        {
            Title = title,
            Width = 540,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Icon = owner.Icon,
        };
        dialog[!Window.BackgroundProperty] = dialog.GetResourceObservable("ThemeSurface").ToBinding();
        var ok = new Button { Content = yes, Classes = { "accent" }, IsDefault = true };
        var cancel = new Button { Content = "Cancel", Classes = { "ghost" }, IsCancel = true };
        ok.Click += (_, _) => dialog.Close(true);
        cancel.Click += (_, _) => dialog.Close(false);
        dialog.Content = new StackPanel
        {
            Margin = new Avalonia.Thickness(20),
            Spacing = 16,
            Children =
            {
                new SelectableTextBlock { Text = message, TextWrapping = Avalonia.Media.TextWrapping.Wrap },
                new StackPanel
                {
                    Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 10,
                    HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right, Children = { cancel, ok },
                },
            },
        };
        return await dialog.ShowDialog<bool?>(owner) == true;
    }

    public void OpenFolder(string path)
    {
        Directory.CreateDirectory(path);
        var (exe, args) = OperatingSystem.IsWindows() ? ("explorer.exe", $"\"{path}\"")
            : OperatingSystem.IsMacOS() ? ("open", $"\"{path}\"")
            : ("xdg-open", $"\"{path}\"");
        try { Process.Start(new ProcessStartInfo(exe, args) { UseShellExecute = false }); }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { }
    }
}
