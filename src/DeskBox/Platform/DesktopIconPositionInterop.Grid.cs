namespace DeskBox.Platform;

internal static unsafe partial class DesktopIconPositionInterop
{
    // 仅操作壁纸上的 IFolderView。普通资源管理器和上传对话框各自持有独立视图。
    internal static void UpdateGridPositions(HashSet<string> paths,
        Func<Dictionary<string, DesktopIconPoint>, bool, int, int, Dictionary<string, DesktopIconPoint>> plan)
    {
        if (paths.Count == 0 || !TryAcquireDesktopFolderView(out var view)) return;
        try
        {
            if (!TryGetDesktopViewBounds(view.ShellView, out var bounds)) return;
            Guid iid = new("1AF3A467-214F-4298-908E-06B03E0B39F9");
            if (System.Runtime.InteropServices.Marshal.QueryInterface(view.FolderView, in iid, out nint view2) < 0) return;
            uint flags = 0;
            try
            {
                var getFlags = (delegate* unmanaged[Stdcall]<nint, uint*, int>)(*(nint**)view2)[25];
                if (getFlags(view2, &flags) < 0) return;
            }
            finally { System.Runtime.InteropServices.Marshal.Release(view2); }

            var items = EnumerateDesktopItems(view.FolderView, view.ShellFolder, paths);
            try
            {
                var current = new Dictionary<string, DesktopIconPoint>(StringComparer.OrdinalIgnoreCase);
                var getPoint = (delegate* unmanaged[Stdcall]<nint, nint, NativePoint*, int>)(*(nint**)view.FolderView)[11];
                foreach (var (path, pidl) in items)
                {
                    NativePoint p = default;
                    if (getPoint(view.FolderView, pidl, &p) == 0) current[path] = new(p.X, p.Y);
                }
                const uint autoArrangeOrSnap = 0x1 | 0x4;
                var moves = plan(current, (flags & autoArrangeOrSnap) == 0, bounds.Right, bounds.Bottom);
                if (moves.Count == 0) return;
                var moving = items.Where(item => moves.ContainsKey(item.Path)).ToList();
                // SVSI_NOSTATECHANGE 保留用户当前的选择和焦点。
                if (moving.Count > 0 && !PositionDesktopItems(view.FolderView, moving, moves, SvsiPositionItem | 0x80000000))
                    throw new IOException("Windows did not apply desktop icon positions.");
            }
            finally { FreeChildPidls(items); }
        }
        finally { view.Release(); }
    }

    private static bool PositionDesktopItems(nint view, List<(string Path, nint ChildPidl)> items,
        IReadOnlyDictionary<string, DesktopIconPoint> positions, uint flags)
    {
        var pidls = new nint[items.Count];
        var points = new NativePoint[items.Count];
        for (int i = 0; i < items.Count; i++)
        {
            var point = positions[items[i].Path];
            pidls[i] = items[i].ChildPidl;
            points[i] = new NativePoint { X = point.X, Y = point.Y };
        }
        var position = (delegate* unmanaged[Stdcall]<nint, uint, nint*, NativePoint*, uint, int>)(*(nint**)view)[16];
        fixed (nint* ids = pidls)
        fixed (NativePoint* locations = points)
            return position(view, (uint)items.Count, ids, locations, flags) >= 0;
    }
}
