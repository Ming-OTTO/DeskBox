using DeskBox.Models;
using DeskBox.Services;

namespace DeskBox.ViewModels;

public partial class WidgetViewModel
{
    private readonly Dictionary<string, FolderWatcherService> _desktopMemberWatchers = new(StringComparer.OrdinalIgnoreCase);
    private int _desktopRefreshQueued;

    private void OnDesktopMembershipChanged(string id)
    {
        if (id != Config.Id || _isDisposed || !IsInitialized || _dispatcherQueue is null ||
            Interlocked.Exchange(ref _desktopRefreshQueued, 1) != 0) return;
        if (!_dispatcherQueue.TryEnqueue(async () =>
        {
            Interlocked.Exchange(ref _desktopRefreshQueued, 0);
            try { if (!_isDisposed && IsAtMappedRoot) await RefreshFolderContentsAsync(); }
            catch (Exception error) { App.Log($"[DesktopFiles] Refresh failed: {error.Message}"); }
        })) Interlocked.Exchange(ref _desktopRefreshQueued, 0);
    }

    private async Task<IReadOnlyList<WidgetItem>> IncludeDesktopFilesAsync(IReadOnlyList<WidgetItem> stored,
        CancellationToken cancellationToken)
    {
        var memberships = _settingsService.DesktopFiles;
        var members = (Config.DesktopFiles ?? []).Where(m => memberships.IsDesktopPath(m.Path)).ToArray();
        var roots = members.Select(m => Path.GetDirectoryName(m.Path)!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var root in _desktopMemberWatchers.Keys.Where(r => !roots.Contains(r)).ToArray())
        {
            _desktopMemberWatchers[root].Dispose();
            _desktopMemberWatchers.Remove(root);
        }
        if (members.Length == 0) return stored;
        if (_dispatcherQueue is not null)
        {
            foreach (string root in roots.Where(r => !_desktopMemberWatchers.ContainsKey(r)))
            {
                var watcher = new FolderWatcherService(_dispatcherQueue);
                _desktopMemberWatchers[root] = watcher;
                watcher.FolderChanged += OnDesktopFolderChanged;
                await watcher.StartAsync(root).WaitAsync(cancellationToken);
            }
        }
        var result = stored.ToList();
        var paths = stored.Select(item => item.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // 使用原文件生成现有 WidgetItem，图标、缩略图、打开、拖出和上传共用同一路径。
        foreach (var member in members)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string path = member.Path;
            if (!File.Exists(path) && !Directory.Exists(path) && member.Identity is not null)
            {
                string? renamed = await Task.Run(() => FindRenamedDesktopFile(member), cancellationToken);
                if (renamed is not null && await memberships.RenameAsync(Config, path, renamed)) path = renamed;
            }
            if (!paths.Add(path)) continue;
            var item = await _fileService.TryCreateWidgetItemAsync(path, hideShortcutArrowOverlay: _hideShortcutArrowOverlay,
                showImageFilesAsIcons: _showImageFilesAsIcons, showFileExtensions: _showFileExtensions,
                hideShortcutExtensionWhenShowingFileExtensions: _hideShortcutExtensionWhenShowingFileExtensions,
                loadIcon: false, loadFolderItemCount: false, loadShortcutTarget: false);
            if (item is not null) result.Add(item);
        }
        return result;
    }

    private static string? FindRenamedDesktopFile(DesktopFileMember member)
    {
        try
        {
            return Directory.EnumerateFileSystemEntries(Path.GetDirectoryName(member.Path)!)
                .FirstOrDefault(path => FileService.UndoReceiptStillMatches(path, member.Identity));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    private async void OnDesktopFolderChanged(FolderChangeBatch batch)
    {
        if (_isDisposed) return;
        try
        {
            bool refresh = batch.RequiresFullReload;
            foreach (var change in batch.Changes)
            {
                if (change.OldFullPath is { } old && DesktopFileMemberships.Find(Config, old) is not null)
                    refresh |= await _settingsService.DesktopFiles.RenameAsync(Config, old, change.FullPath);
                if (DesktopFileMemberships.Find(Config, change.FullPath) is not { } member) continue;
                refresh = true;
                if (change.ChangeType == WatcherChangeTypes.Deleted && !Path.Exists(change.FullPath) &&
                    _settingsService.DesktopFiles.Apply(member.Path, new(Config.Id, member.Token, null, null)))
                    await _settingsService.DesktopFiles.SaveAsync();
            }
            if (refresh) OnDesktopMembershipChanged(Config.Id);
        }
        catch (Exception error) { App.Log($"[DesktopFiles] Desktop change could not be applied: {error.Message}"); }
    }
}
