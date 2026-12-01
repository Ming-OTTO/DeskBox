using System.Security.Cryptography;
using System.Text;
using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Platform;
using Microsoft.UI.Dispatching;

namespace DeskBox.Services;

// 把所选格子的顶层项目发布到系统桌面。快捷方式直接引用原条目，上传窗口可取得原件。
internal sealed class DesktopGridShortcuts
{
    internal const string SelectionFile = "desktop-file-picker-grids.txt";
    private const string Marker = "DeskBox grid item ";
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
    internal sealed record Grid(string Id, string Folder, bool ListChildren);
    private sealed record Entry(string Id, string Source);

    private readonly string _desktop;
    private readonly string _publicDesktop;
    private readonly HashSet<string> _selected;
    private DispatcherQueueTimer? _timer;
    private Task _refresh = Task.CompletedTask;
    private bool _stopping;
    private readonly BoundedStaOperationRunner _shell = new(1, 1, TimeSpan.FromSeconds(4), "DeskBox grid icons");
    private DesktopGridIconVisibility? _visibility;
    private Dictionary<string, string> _published = new(Names);
    private Action<string>? _membershipChanged;
    private DesktopFileMemberships? _memberships;
    private (Grid Grid, DateTime Changed)[]? _previous;
    private DateTime _desktopStamp, _publicStamp;
    private long _nextFullScan;

    internal DesktopGridShortcuts(string desktop, string publicDesktop, IEnumerable<string> selected)
    {
        _desktop = Path.GetFullPath(desktop);
        _publicDesktop = publicDesktop;
        _selected = selected.ToHashSet(Names);
    }

    internal static DesktopGridShortcuts? Start(SettingsService settings, DispatcherQueue dispatcher)
    {
        string selection = Path.Combine(settings.DataDirectoryPath, SelectionFile);
        var (desktop, common) = FileService.GetDesktopPaths();
        var ids = (File.Exists(selection) ? File.ReadAllLines(selection) : []).Select(line => line.Trim()).Where(line => Guid.TryParseExact(line, "D", out _));
        var service = new DesktopGridShortcuts(desktop, common, ids);
        service._visibility = new(settings.DataDirectoryPath, desktop, common);
        service._memberships = settings.DesktopFiles;
        service._membershipChanged = _ => dispatcher.TryEnqueue(() => service.Refresh(settings));
        service._memberships.Changed += service._membershipChanged;
        service._timer = dispatcher.CreateTimer();
        service._timer.Interval = TimeSpan.FromSeconds(2);
        service._timer.IsRepeating = true;
        service._timer.Tick += (_, _) => service.Refresh(settings);
        service._timer.Start();
        service.Refresh(settings);
        return service;
    }

    internal async Task StopAsync()
    {
        _stopping = true;
        _timer?.Stop();
        if (_memberships is not null) _memberships.Changed -= _membershipChanged;
        await _refresh.ConfigureAwait(false);
        await _shell.RunAsync(() =>
        {
            var empty = new Dictionary<string, string>(Names);
            _visibility?.Update(empty);
            _visibility?.Update(empty); // 回读实际可见位置后才清除恢复记录。
            return true;
        }, CancellationToken.None).ConfigureAwait(false);
    }

    private void Refresh(SettingsService settings)
    {
        if (!_stopping && _refresh.IsCompleted) _refresh = RefreshAsync(settings);
    }

    private async Task RefreshAsync(SettingsService settings)
    {
        try
        {
            // 布局在 UI 线程取快照；文件系统和 Shell 操作在后台串行执行。
            var widgets = settings.DesktopFiles.ActiveFileWidgets.ToArray();
            var members = widgets.SelectMany(w => w.DesktopFiles ?? []).ToArray();
            var grids = widgets.Where(w => _selected.Contains(w.Id) && Path.IsPathFullyQualified(w.MappedFolderPath ?? ""))
                .Select(w => new Grid(w.Id, Path.TrimEndingDirectorySeparator(w.MappedFolderPath!), w.FollowsDefaultStoragePath)).ToArray();
            await _shell.RunAsync(() =>
            {
                if (_selected.Count > 0) RefreshPublished(grids);
                var wanted = new Dictionary<string, string>(_published, Names);
                foreach (var member in members) wanted[member.Path] = member.Token;
                _visibility?.Update(wanted);
                return true;
            }, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception error) { App.Log($"[DesktopGridShortcuts] Refresh deferred: {error.Message}"); }
    }

    private void RefreshPublished(Grid[] grids)
    {
        var stamps = grids.Select(g => (g, Directory.GetLastWriteTimeUtc(g.Folder))).ToArray();
        DateTime desktopStamp = Directory.GetLastWriteTimeUtc(_desktop);
        DateTime publicStamp = Directory.Exists(_publicDesktop) ? Directory.GetLastWriteTimeUtc(_publicDesktop) : default;
        if (_previous is not null && Environment.TickCount64 < _nextFullScan && desktopStamp == _desktopStamp &&
            publicStamp == _publicStamp && _previous.SequenceEqual(stamps)) return;
        _published = Synchronize(grids);
        _previous = stamps;
        _desktopStamp = desktopStamp;
        _publicStamp = publicStamp;
        _nextFullScan = Environment.TickCount64 + 60_000;
    }

    private static string Description(string id, string path)
    {
        string digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path.ToUpperInvariant())));
        return $"{Marker}{id}/{digest}";
    }

    private static Entry? ReadEntry(string path)
    {
        if (!ShortcutHelper.IsShellLinkPath(path)) return null;
        var link = ShortcutHelper.ReadStoredMetadata(path);
        if (link is null || !link.Description.StartsWith(Marker, StringComparison.Ordinal) ||
            !Path.IsPathFullyQualified(link.TargetPath)) return null;
        int separator = link.Description.IndexOf('/', Marker.Length);
        if (separator < 0) return null;
        string id = link.Description[Marker.Length..separator];
        return Guid.TryParseExact(id, "D", out _) && link.Description == Description(id, link.TargetPath)
            ? new Entry(id, link.TargetPath) : null;
    }

    internal static bool IsPublishedEntry(string path) => ReadEntry(path) is not null;

    internal Dictionary<string, string> Synchronize(IReadOnlyList<Grid> grids)
    {
        string[] desktopItems = Directory.GetFileSystemEntries(_desktop);
        var occupied = desktopItems.Select(DisplayName).ToHashSet(Names);
        if (Directory.Exists(_publicDesktop))
            occupied.UnionWith(Directory.EnumerateFileSystemEntries(_publicDesktop).Select(DisplayName));
        var owned = new Dictionary<string, Entry>(Names);
        foreach (string path in desktopItems)
            if (ReadEntry(path) is { } entry && _selected.Contains(entry.Id)) owned[path] = entry;

        var wanted = new Dictionary<string, string>(Names);
        var available = new HashSet<string>(Names);
        foreach (var grid in grids)
        {
            if (!_selected.Contains(grid.Id) || !Directory.Exists(grid.Folder) ||
                Names.Equals(grid.Folder, _desktop) || Names.Equals(grid.Folder, _publicDesktop)) continue;
            try
            {
                var targets = grid.ListChildren
                    ? new DirectoryInfo(grid.Folder).GetFileSystemInfos()
                        .Where(f => (f.Attributes & (FileAttributes.Hidden | FileAttributes.System | FileAttributes.Temporary)) == 0 &&
                            !Names.Equals(f.Name, "desktop.ini") && !IsPublishedEntry(f.FullName))
                        .Select(f => f.FullName).ToArray()
                    : [grid.Folder];
                foreach (string path in targets)
                    if (!Names.Equals(Path.GetDirectoryName(path), _desktop) && !Names.Equals(Path.GetDirectoryName(path), _publicDesktop))
                        wanted.TryAdd(path, grid.Id);
                available.Add(grid.Id);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                App.Log($"[DesktopGridShortcuts] Grid unavailable: {error.Message}");
            }
        }

        bool changed = false;
        var published = new Dictionary<string, string>(Names);
        foreach (var (path, entry) in owned)
        {
            string fileName = Path.GetFileName(path);
            bool interruptedWrite = fileName.StartsWith(".deskbox-", StringComparison.OrdinalIgnoreCase) &&
                fileName.EndsWith(".tmp.lnk", StringComparison.OrdinalIgnoreCase) &&
                Guid.TryParseExact(fileName[9..^8], "N", out _);
            if (!interruptedWrite && wanted.TryGetValue(entry.Source, out string? id) && Names.Equals(id, entry.Id))
            {
                wanted.Remove(entry.Source);
                published[path] = Description(entry.Id, entry.Source);
                continue;
            }
            // 目录失联时保留入口。清理前重新验证快捷方式的标记、目标和文件身份。
            if (!available.Contains(entry.Id) && grids.Any(g => Names.Equals(g.Id, entry.Id)))
            {
                if (!interruptedWrite) published[path] = Description(entry.Id, entry.Source);
                continue;
            }
            if (FileService.TryCaptureSourceIdentity(path) is not { } identity) continue;
            ShortcutHelper.InvalidateStoredMetadataCache(path);
            if (ReadEntry(path) == entry && FileService.TryDeleteFileByIdentity(path, identity))
                changed = true;
        }

        foreach (var (source, id) in wanted)
        {
            string stem = DisplayName(source);
            string label = stem;
            string groupName = Path.GetFileName(grids.First(g => Names.Equals(g.Id, id)).Folder);
            for (int n = 1; !occupied.Add(label); n++)
                label = n == 1 ? $"{stem} ({groupName})" : $"{stem} ({groupName} {n})";
            string destination = Path.Combine(_desktop, label + ".lnk");
            string staging = Path.Combine(_desktop, $".deskbox-{Guid.NewGuid():N}.tmp.lnk");
            try
            {
                // 使用 Shell 项目 ID，指向 .lnk 本身也能保留其参数、图标和后续的目标变更。
                ShortcutHelper.CreateShellNamespaceShortcut(staging, source, Description(id, source));
                if (ReadEntry(staging) is not { } saved || !Names.Equals(saved.Id, id) || !Names.Equals(saved.Source, source))
                    throw new IOException("Shell did not preserve the original grid item.");
                StorageMigrationNativeMethods.PublishCopy(staging, destination);
                published[destination] = Description(id, source);
                changed = true;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
            {
                App.Log($"[DesktopGridShortcuts] Could not publish '{source}': {error.Message}");
            }
            finally
            {
                // 发布失败时只清理仍带本次标记的临时入口，保留可能被用户替换的文件。
                if (File.Exists(staging) && FileService.TryCaptureSourceIdentity(staging) is { } identity)
                {
                    ShortcutHelper.InvalidateStoredMetadataCache(staging);
                    if (ReadEntry(staging) == new Entry(id, source))
                        FileService.TryDeleteFileByIdentity(staging, identity);
                }
            }
        }
        if (changed) Win32Helper.NotifyShellDirectoryUpdated(_desktop);
        return published;
    }

    // Explorer 隐藏 .lnk 后缀，所以也需要避开桌面已有的同名文件夹和原文件。
    private static string DisplayName(string path) => ShortcutHelper.IsShellLinkPath(path)
        ? Path.GetFileNameWithoutExtension(path) : Path.GetFileName(path);
}
