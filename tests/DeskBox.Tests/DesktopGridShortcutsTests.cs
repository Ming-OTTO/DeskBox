using DeskBox.Helpers;
using DeskBox.Platform;
using DeskBox.Services;

namespace DeskBox.Tests;

public sealed class DesktopGridShortcutsTests
{
    [Fact]
    public void WallpaperRestoresAcrossRenameRestartRemovalAndShellRearrange()
    {
        var root = Directory.CreateTempSubdirectory("DeskBox-wallpaper-");
        try
        {
            string desk = root.CreateSubdirectory("Desktop").FullName;
            string plain = Directory.CreateDirectory(Path.Combine(desk, "Ungrouped folder")).FullName;
            string file = Path.Combine(desk, "notes.txt"), renamed = Path.Combine(desk, "renamed.txt");
            File.WriteAllText(file, "original");
            DesktopGridIconVisibility Service() => new(root.FullName, desk, "");
            var service = Service();
            var wanted = new Dictionary<string, string> { [file] = "membership" };
            var original = new DesktopIconPoint(140, 220);
            var parked = DesktopGridIconVisibility.Parked;
            var current = new Dictionary<string, DesktopIconPoint> { [file] = original, [plain] = new(20, 20) };
            Dictionary<string, DesktopIconPoint> Tick(bool free = true) => service.Plan(wanted, current, free, 1920, 1080);

            Assert.Equal(parked, Assert.Single(Tick()).Value);
            current[file] = parked;
            service = Service();
            Assert.Empty(Tick());
            current[file] = new(10, 10); // Explorer 刷新后可能把图标排回屏幕。
            Assert.Equal(parked, Assert.Single(Tick()).Value);
            File.Move(file, renamed);
            wanted.Clear();
            wanted[renamed] = "membership";
            current.Remove(file);
            current[renamed] = parked;
            Assert.Empty(Tick());
            Assert.Equal(original, Assert.Single(Tick(free: false)).Value);
            wanted.Clear();
            var restore = Assert.Single(Tick());
            Assert.Equal(renamed, restore.Key);
            Assert.Equal(original, restore.Value);
            current[renamed] = original;
            Assert.Empty(Tick());
            Assert.Empty(Service().Plan(wanted, current, true, 1920, 1080));
            Assert.Equal("original", File.ReadAllText(renamed));
            Assert.True(Directory.Exists(plain));
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public void PublishesOriginalsAtRootAndKeepsUserEntriesOnRenameOfflineAndRestart()
    {
        string root = Directory.CreateTempSubdirectory("DeskBox-grid-picker-").FullName;
        try
        {
            string Dir(string name) => Directory.CreateDirectory(Path.Combine(root, name)).FullName;
            string desktop = Dir("Desktop"), common = Dir("Public"), storage = Dir("Grid"), project = Dir("Project");
            string source = Path.Combine(storage, "预算.xlsx");
            File.WriteAllText(source, "one");
            string tool = Path.Combine(storage, "Sample App.lnk");
            string executable = Path.Combine(Environment.SystemDirectory, "notepad.exe");
            Assert.True(ShortcutNativeBackend.WriteShortcut(tool, new ShortcutInfo(executable,
                "original test shortcut", "example argument", Environment.SystemDirectory, "", 0)).Success);
            File.WriteAllText(Path.Combine(project, "README.md"), "project child");
            Directory.CreateDirectory(Path.Combine(common, "Project"));
            File.WriteAllText(Path.Combine(desktop, "keep.txt"), "user");
            File.WriteAllText(Path.Combine(storage, "keep.txt"), "grid");
            string id = Guid.NewGuid().ToString(), mappedId = Guid.NewGuid().ToString();
            var managed = new DesktopGridShortcuts.Grid(id, storage, true);
            var mapped = new DesktopGridShortcuts.Grid(mappedId, project, false);
            DesktopGridShortcuts Service() => new(desktop, common, [id, mappedId]);
            var service = Service();
            void Sync() => service.Synchronize([managed, mapped]);
            string Link(string name) => Path.Combine(desktop, name + ".lnk");
            string Target(string path)
            {
                Assert.True(File.Exists(path), $"Missing {Path.GetFileName(path)}; desktop contains {string.Join(", ", Directory.GetFileSystemEntries(desktop).Select(Path.GetFileName))}");
                return Assert.IsType<ShortcutInfo>(ShortcutHelper.ReadStoredMetadata(path)).TargetPath;
            }

            Sync();
            Assert.Equal(source, Target(Link("预算.xlsx")), ignoreCase: true);
            Assert.Equal(tool, Target(Link("Sample App")), ignoreCase: true);
            Assert.Equal(executable, ShortcutHelper.ReadStoredMetadata(Link("Sample App"))!.IconLocation, ignoreCase: true);
            Assert.Equal(project, Target(Link("Project (Project)")), ignoreCase: true);
            Assert.Equal(Path.Combine(storage, "keep.txt"), Target(Link("keep.txt (Grid)")), ignoreCase: true);
            Assert.False(File.Exists(Link("README.md")));
            Assert.True(DesktopGridShortcuts.IsPublishedEntry(Link("Sample App")));
            Assert.False(DesktopGridShortcuts.IsPublishedEntry(tool));
            var scanner = new DesktopOrganizationScanner(new(), () => desktop, () => common);
            Assert.False(scanner.CreateAutoOrganizationSnapshot(Link("Sample App")).IsEligible);
            DateTime stamp = File.GetLastWriteTimeUtc(Link("预算.xlsx"));
            File.WriteAllText(source + ".tmp", "two");
            File.Move(source + ".tmp", source, overwrite: true);
            service = Service();
            Sync();
            Assert.Equal(5, Directory.GetFileSystemEntries(desktop).Length);
            Assert.Equal(stamp, File.GetLastWriteTimeUtc(Link("预算.xlsx")));
            Assert.Equal("two", File.ReadAllText(Target(Link("预算.xlsx"))));

            Directory.Move(storage, storage + "-offline");
            Sync();
            Assert.True(File.Exists(Link("预算.xlsx")));
            Directory.Move(storage + "-offline", storage);
            File.Move(source, Path.Combine(storage, "新版.xlsx"));
            File.Delete(tool);
            ShortcutHelper.CreateOrUpdateFolderShortcut(Link("Sample App"), project, "user replacement");
            Sync();
            Assert.False(File.Exists(Link("预算.xlsx")));
            Assert.True(File.Exists(Link("新版.xlsx")));
            Assert.Equal("user replacement", ShortcutHelper.ReadStoredMetadata(Link("Sample App"))!.Description);
            Assert.Equal("user", File.ReadAllText(Path.Combine(desktop, "keep.txt")));
            service.Synchronize([managed]);
            Assert.False(File.Exists(Link("Project (Project)")));
            Assert.True(File.Exists(Path.Combine(project, "README.md")));
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}
