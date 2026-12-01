using DeskBox.Models;

namespace DeskBox.Services;

public sealed partial class OrganizerService
{
    private async Task<OrganizerOperationResult> OrganizeWithDesktopFilesAsync(WidgetConfig widget, string name,
        IEnumerable<string> input, bool move, bool release, bool useShellProgress, IntPtr owner,
        IProgress<FileService.FileTransferProgress>? progress, CancellationToken cancellationToken)
    {
        var memberships = _settingsService.DesktopFiles;
        var paths = input.Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var references = paths.Where(path => release ? DesktopFileMemberships.Find(widget, path) is not null :
            memberships.IsDesktopPath(path)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var regular = paths.Where(path => !references.Contains(path)).ToList();
        OrganizerOperationResult? physical = null;
        // 同批的非桌面文件仍遵循原版的移动、复制、冲突及部分成功规则。
        if (regular.Count > 0)
            physical = release
                ? await MoveItemsBackToDesktopAsync(widget, name, regular, useShellProgress, owner)
                : await OrganizeDropAsync(widget, name, regular, move, useShellProgress, owner, progress, cancellationToken);
        var items = new List<OrganizationHistoryItem>();
        try
        {
            foreach (var path in references)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!File.Exists(path) && !Directory.Exists(path)) continue;
                // 格子发布到桌面的导航入口已经有原条目，避免再次入格显示两份。
                if (!release && DesktopGridShortcuts.IsPublishedEntry(path)) continue;
                var change = memberships.Plan(path, release ? null : widget.Id);
                if (change is null || (release && change.FromWidgetId != widget.Id)) continue;
                if (!memberships.Apply(path, change)) throw new IOException("Desktop membership changed.");
                items.Add(new OrganizationHistoryItem {
                    Name = Path.GetFileName(path), SourcePath = path, DestinationPath = path,
                    TargetWidgetId = widget.Id, TargetWidgetName = name, DesktopMembership = change
                });
            }
            if (items.Count > 0) await memberships.SaveAsync();
        }
        catch
        {
            foreach (var item in items) memberships.Apply(item.SourcePath, item.DesktopMembership!, undo: true);
            throw;
        }

        bool hasPhysicalReceipts = physical is { CompletedItems.Count: > 0 };
        var history = hasPhysicalReceipts ? physical!.History : CreateHistoryEntry(widget.Id, name,
            release ? OrganizationActionType.MoveBackToDesktop : OrganizationActionType.ManagedDrop, move, [], items.Count > 0);
        var completed = physical?.CompletedItems.ToList() ?? [];
        completed.AddRange(items);
        if (items.Count > 0)
        {
            if (!history.UndoReceiptsDiscarded) history.Items.AddRange(items);
            if (!hasPhysicalReceipts) await AddHistoryEntryAsync(history);
            else
            {
                if (history.UndoReceiptsDiscarded) history.TotalItemCount += items.Count;
                OrganizationHistoryPolicy.CapEntryReceipts(history);
                await _settingsService.OrganizationHistory.SaveCheckedAsync();
            }
        }
        return new OrganizerOperationResult { History = history, CompletedItems = completed,
            SkippedItemCount = (physical?.SkippedItemCount ?? 0) + references.Count - items.Count };
    }
}
