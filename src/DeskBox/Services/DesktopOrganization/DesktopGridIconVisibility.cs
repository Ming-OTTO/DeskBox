using System.Text.Json;
using System.Text.Json.Serialization;
using DeskBox.Models;
using DeskBox.Platform;

namespace DeskBox.Services;

internal sealed record GridIconOrigin(string Key, DesktopIconPoint Point, DesktopOrganizationDestinationIdentity? Identity);

[JsonSerializable(typeof(Dictionary<string, GridIconOrigin>), TypeInfoPropertyName = "Origins")]
internal partial class GridIconJson : JsonSerializerContext;

internal sealed class DesktopGridIconVisibility(string dataDirectory, string desktop, string common)
{
    internal static readonly DesktopIconPoint Parked = new(-2000, -2000);
    internal const string Journal = "desktop-grid-icon-positions.json";
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
    private readonly string _journal = Path.Combine(dataDirectory, Journal);
    private Dictionary<string, GridIconOrigin>? _origins;

    private bool IsRootItem(string path) => Path.IsPathFullyQualified(path) &&
        (Names.Equals(Path.GetDirectoryName(path), desktop) || Names.Equals(Path.GetDirectoryName(path), common));

    private Dictionary<string, GridIconOrigin> Load()
    {
        if (!File.Exists(_journal)) return new(Names);
        var stored = JsonSerializer.Deserialize(File.ReadAllText(_journal), GridIconJson.Default.Origins)
            ?? throw new InvalidDataException("Invalid desktop icon position journal.");
        return stored.Where(p => IsRootItem(p.Key) && p.Value is not null).ToDictionary(Names);
    }

    internal void Update(IReadOnlyDictionary<string, string> wanted)
    {
        _origins ??= Load();
        var paths = wanted.Keys.Where(IsRootItem).Concat(_origins.Keys).ToHashSet(Names);
        DesktopIconPositionInterop.UpdateGridPositions(paths,
            (current, free, width, height) => Plan(wanted, current, free, width, height));
    }

    internal Dictionary<string, DesktopIconPoint> Plan(IReadOnlyDictionary<string, string> wanted,
        Dictionary<string, DesktopIconPoint> current, bool freePositioning, int width, int height)
    {
        _origins ??= Load();
        var next = new Dictionary<string, GridIconOrigin>(_origins, Names);
        var moves = new Dictionary<string, DesktopIconPoint>(Names);
        bool changed = false;
        foreach (var (path, point) in current)
        {
            if (!IsRootItem(path)) continue;
            next.TryGetValue(path, out var origin);
            if (freePositioning && wanted.TryGetValue(path, out string? key))
            {
                if (origin?.Key != key)
                {
                    // 重命名保留归属标识；跨格子移动时仍保留同一桌面位置。
                    var previous = _origins.Values.FirstOrDefault(value => Names.Equals(value.Key, key));
                    next[path] = new(key, (origin ?? previous)?.Point ?? VisiblePoint(point, width, height),
                        FileService.CaptureUndoReceiptIdentity(path));
                    changed = true;
                }
                if (point != Parked) moves[path] = Parked;
            }
            else if (origin is not null)
            {
                if (point == Parked) moves[path] = VisiblePoint(origin.Point, width, height);
                else changed |= next.Remove(path);
            }
        }
        foreach (var (path, origin) in _origins)
        {
            if (current.ContainsKey(path) || wanted.ContainsKey(path) || Path.Exists(path)) continue;
            string directory = Path.GetDirectoryName(path)!;
            if (!Directory.Exists(directory)) continue;
            // 原件也可能在 DeskBox 停止时被重命名；用文件身份找回恢复坐标。
            string? renamed = origin.Identity is null ? null : Directory.EnumerateFileSystemEntries(directory)
                .FirstOrDefault(p => FileService.UndoReceiptStillMatches(p, origin.Identity));
            if (renamed is not null) next.TryAdd(renamed, origin);
            changed |= next.Remove(path);
        }
        if (changed)
        {
            // 先原子保存原坐标，再允许调用方移出可见区；异常退出后可继续恢复。
            ClipboardStorageFileOps.WriteTextAtomically(_journal, JsonSerializer.Serialize(next, GridIconJson.Default.Origins));
            _origins = next;
        }
        return moves;
    }

    private static DesktopIconPoint VisiblePoint(DesktopIconPoint point, int width, int height) =>
        point.X >= 0 && point.X < width && point.Y >= 0 && point.Y < height ? point : new(32, 16);
}
