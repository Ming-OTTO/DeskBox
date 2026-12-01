using DeskBox.Models;

namespace DeskBox.Services;

internal sealed class DesktopFileMemberships(SettingsService settings, (string UserDesktop, string PublicDesktop) folders)
{
    private readonly object _lock = new();
    internal string[] Roots { get; } = new[] { folders.UserDesktop, folders.PublicDesktop }
        .Where(path => !string.IsNullOrWhiteSpace(path)).Select(path => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)))
        .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    internal event Action<string>? Changed;

    internal bool IsDesktopPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)) return false;
        string? parent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)));
        return Roots.Contains(parent, StringComparer.OrdinalIgnoreCase) ||
            Roots.Any(root => FileService.IsEntryDirectlyInDirectoryResolved(path, root));
    }

    internal static bool Same(string? left, string? right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
    internal static DesktopFileMember? Find(WidgetConfig widget, string path) =>
        widget.DesktopFiles?.Find(member => Same(member.Path, path));

    internal string? DirectoryRoot(WidgetConfig widget, string path) =>
        widget.DesktopFiles?.FirstOrDefault(member => IsDesktopPath(member.Path) &&
            FileService.IsPathUnderDirectory(path, member.Path) && Directory.Exists(member.Path) &&
            FileService.TryIsPathUnderDirectoryResolved(path, member.Path, out bool inside) && inside)?.Path;

    internal IEnumerable<WidgetConfig> ActiveFileWidgets
    {
        get
        {
            var layout = settings.Settings.WidgetLayout;
            return layout.Widgets.Where(w => w.WidgetKind == WidgetKind.File && !layout.DeletedWidgetIds.Contains(w.Id));
        }
    }

    internal bool IsGrouped(string path)
    {
        lock (_lock) return ActiveFileWidgets.Any(widget => Find(widget, path) is not null);
    }

    internal DesktopMembershipChange? Plan(string path, string? toId)
    {
        lock (_lock)
        {
            var previous = ActiveFileWidgets.FirstOrDefault(w => Find(w, path) is not null);
            if (previous?.Id == toId) return null;
            return new(previous?.Id, previous is null ? null : Find(previous, path)?.Token,
                toId, toId is null ? null : Guid.NewGuid().ToString("N"));
        }
    }

    // 这里只修改格子保存的归属。即使历史过期，也不会对真实桌面文件执行移动或删除。
    internal bool Apply(string path, DesktopMembershipChange change, bool undo = false)
    {
        string? from = undo ? change.ToWidgetId : change.FromWidgetId;
        string? token = undo ? change.ToToken : change.FromToken;
        string? to = undo ? change.FromWidgetId : change.ToWidgetId;
        string? nextToken = undo ? change.FromToken : change.ToToken;
        if (!IsDesktopPath(path)) return false;
        lock (_lock)
        {
            var owner = ActiveFileWidgets.FirstOrDefault(w => Find(w, path) is not null ||
                (token is not null && w.DesktopFiles?.Any(member => member.Token == token) == true));
            var current = owner?.DesktopFiles?.Find(member => member.Token == token || Same(member.Path, path));
            if (owner?.Id == to && current?.Token == nextToken) return true;
            if (owner?.Id != from || current?.Token != token) return false;
            var target = to is null ? null : ActiveFileWidgets.FirstOrDefault(w => w.Id == to);
            if (to is not null && (target is null || string.IsNullOrEmpty(nextToken))) return false;
            if (current is not null) path = current.Path;
            if (owner is not null)
                owner.DesktopFiles = owner.DesktopFiles!.Where(member => member.Token != token).ToList();
            if (target is not null)
                target.DesktopFiles = [.. target.DesktopFiles ?? [], new DesktopFileMember(path, nextToken!,
                    current?.Identity ?? FileService.CaptureUndoReceiptIdentity(path))];
        }
        Notify(from);
        Notify(to);
        return true;
    }

    internal void Notify(string? widgetId)
    {
        if (widgetId is not null) Changed?.Invoke(widgetId);
    }

    internal async Task SaveAsync()
    {
        if (!await settings.SaveCheckedAsync(notifySubscribers: false))
            throw new IOException("Could not save desktop file membership.");
    }

    internal async Task<bool> RenameAsync(WidgetConfig widget, string oldPath, string newPath)
    {
        if (!IsDesktopPath(newPath)) return false;
        lock (_lock)
        {
            var member = Find(widget, oldPath);
            if (member is null || string.Equals(member.Path, newPath, StringComparison.Ordinal)) return false;
            if (Find(widget, newPath) is { } other && other.Token != member.Token) return false;
            widget.DesktopFiles = widget.DesktopFiles!.Select(m => m.Token == member.Token ? m with { Path = newPath } : m).ToList();
        }
        await SaveAsync();
        Notify(widget.Id);
        return true;
    }
}
