using DeskBox.Models;
using DeskBox.Services;
using DeskBox.ViewModels;

namespace DeskBox.Tests;

public sealed class DesktopFileMembershipTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("DeskBox-DesktopFiles-").FullName;
    private readonly FileService _files = new();
    private string Desktop => Directory.CreateDirectory(Path.Combine(_root, "Desktop")).FullName;
    private string Common => Directory.CreateDirectory(Path.Combine(_root, "PublicDesktop")).FullName;
    private string SettingsDir => Path.Combine(_root, "settings");

    private SettingsService Settings() => new(SettingsDir, desktopFolders: (Desktop, Common));
    private WidgetConfig AddWidget(SettingsService settings, string name)
    {
        var widget = new WidgetConfig { Name = name, MappedFolderPath = Directory.CreateDirectory(Path.Combine(_root, name)).FullName };
        settings.Settings.Widgets.Add(widget);
        return widget;
    }

    [Fact]
    public async Task OriginalGridLoadsRealPathsAcrossRestartIncludingLegacyContentsAndFolders()
    {
        var settings = Settings();
        await settings.LoadAsync();
        var widget = AddWidget(settings, "资料");
        var organizer = TestOrganizerServices.Create(settings, _files, () => Desktop);
        string file = Path.Combine(Desktop, "报价.txt");
        string shared = Path.Combine(Common, "公共.txt");
        string folder = Directory.CreateDirectory(Path.Combine(Desktop, "项目")).FullName;
        string child = Path.Combine(folder, "记录.txt");
        string archived = Path.Combine(widget.MappedFolderPath!, "旧文件.txt");
        foreach (var path in new[] { file, shared, child, archived }) File.WriteAllText(path, "原始内容");
        var identity = FileService.CaptureUndoReceiptIdentity(file);
        using (var view = new WidgetViewModel(widget, _files, organizer, settings, dispatcherQueue: null))
        {
            await view.InitializeAsync();
            await view.ImportPathsAsync([file, shared, folder], moveWhenMapped: true);
            Assert.Equal(new[] { file, shared, folder, archived }.Order(), view.Items.Select(i => i.Path).Order());
            Assert.Equal(new[] { archived }, Directory.GetFileSystemEntries(widget.MappedFolderPath!));
            Assert.Equal("原始内容", await File.ReadAllTextAsync(file));
            Assert.False(File.GetAttributes(file).HasFlag(FileAttributes.Hidden));
            Assert.True(FileService.UndoReceiptStillMatches(file, identity));
        }

        var reloaded = Settings();
        await reloaded.LoadAsync();
        var loaded = Assert.Single(reloaded.Settings.Widgets, w => w.Id == widget.Id);
        reloaded.Settings.FileWidgetFolderOpenBehavior = FileWidgetFolderOpenBehaviorNames.Embedded;
        using var reopened = new WidgetViewModel(loaded, _files, TestOrganizerServices.Create(reloaded, _files, () => Desktop), reloaded, dispatcherQueue: null);
        await reopened.InitializeAsync();
        Assert.Equal(new[] { file, shared, folder, archived }.Order(), reopened.Items.Select(i => i.Path).Order());
        Assert.True(await reopened.NavigateIntoFolderAsync(reopened.Items.Single(i => i.Path == folder)));
        Assert.Equal(child, Assert.Single(reopened.Items).Path);
        Assert.True(await reopened.NavigateUpAsync());
        Assert.True(reopened.IsAtMappedRoot);
        Assert.Contains(reopened.Items, i => i.Path == file);
    }

    [Fact]
    public async Task MovingBetweenGridsAndUndoOnlyChangesMembership()
    {
        var settings = Settings();
        await settings.LoadAsync();
        var first = AddWidget(settings, "A");
        var second = AddWidget(settings, "B");
        var organizer = TestOrganizerServices.Create(settings, _files, () => Desktop);
        string file = Path.Combine(Desktop, "文件.txt");
        File.WriteAllText(file, "桌面原件");
        var added = await organizer.OrganizeDropAsync(first, first.Name, [file], move: true);
        var regrouped = await organizer.OrganizeDropAsync(second, second.Name, [file], move: true);
        Assert.Empty(first.DesktopFiles!);
        Assert.Equal(file, Assert.Single(second.DesktopFiles!).Path);
        await Assert.ThrowsAsync<InvalidOperationException>(() => organizer.UndoAsync(added.History.Id));
        await organizer.UndoAsync(regrouped.History.Id);
        Assert.Empty(second.DesktopFiles!);
        Assert.Equal(file, Assert.Single(first.DesktopFiles!).Path);
        var released = await organizer.MoveItemsBackToDesktopAsync(first, first.Name, [file]);
        Assert.Empty(first.DesktopFiles!);
        await organizer.UndoAsync(released.History.Id);
        Assert.Equal(file, Assert.Single(first.DesktopFiles!).Path);
        Assert.Equal(new[] { file }, Directory.GetFileSystemEntries(Desktop));
        Assert.Empty(Directory.GetFileSystemEntries(first.MappedFolderPath!));
        Assert.Empty(Directory.GetFileSystemEntries(second.MappedFolderPath!));
    }

    [Fact]
    public async Task OneClickGroupsPersonalAndPublicFilesAndUndoLeavesTheOriginalsInPlace()
    {
        var settings = Settings();
        await settings.LoadAsync();
        string file = Path.Combine(Desktop, "个人.pdf");
        string shared = Path.Combine(Common, "公共.pdf");
        File.WriteAllText(file, "one");
        File.WriteAllText(shared, "two");
        var scanner = new DesktopOrganizationScanner(new DesktopOrganizationClassifier(), () => Desktop, () => Common);
        var planner = new DesktopOrganizationPlanner(new DesktopOrganizationRuleResolver());
        var scan = await scanner.ScanAsync();
        DesktopOrganizationPlan Preview() => planner.CreatePlan(scan, Path.Combine(_root, "storage"),
            settings.Settings.Widgets, settings.Settings.DesktopOrganizationRules, _ => "文档", includePublicDesktop: true);
        var journal = new DesktopOrganizationRecoveryStore(Path.Combine(_root, "recovery.json"));
        var transaction = new DesktopOrganizationTransaction(settings, _files, journal);
        var result = await transaction.ExecuteAsync(Preview());
        var widget = Assert.Single(result.CreatedWidgets);
        Assert.Equal(2, widget.DesktopFiles!.Count);
        Assert.All(result.History.Items, item => {
            Assert.NotNull(item.DesktopMembership);
            Assert.Equal(item.SourcePath, item.DestinationPath);
        });
        Assert.Empty(Directory.GetFileSystemEntries(widget.MappedFolderPath!));
        Assert.Empty(Preview().Targets);
        await transaction.UndoAsync(result.History.Id);
        Assert.Empty(widget.DesktopFiles!);
        Assert.False(journal.HasPendingJournal);
        Assert.Equal("one", File.ReadAllText(file));
        Assert.Equal("two", File.ReadAllText(shared));
    }

    [Fact]
    public async Task MixedImportKeepsDesktopOriginalAndMovesExternalFileAsBefore()
    {
        var settings = Settings();
        var widget = AddWidget(settings, "文档");
        var organizer = TestOrganizerServices.Create(settings, _files, () => Desktop);
        string desktopFile = Path.Combine(Desktop, "报价.txt");
        string externalFile = Path.Combine(_root, "外部.txt");
        File.WriteAllText(desktopFile, "桌面");
        File.WriteAllText(externalFile, "外部");
        var result = await organizer.OrganizeDropAsync(widget, widget.Name, [desktopFile, externalFile], move: true);
        Assert.Equal(2, result.History.ItemCount);
        Assert.Equal("外部", File.ReadAllText(Path.Combine(widget.MappedFolderPath!, "外部.txt")));
        Assert.False(File.Exists(externalFile));
        Assert.Equal("桌面", File.ReadAllText(desktopFile));
        await organizer.UndoAsync(result.History.Id);
        Assert.Empty(widget.DesktopFiles!);
        Assert.Empty(Directory.GetFileSystemEntries(widget.MappedFolderPath!));
        Assert.Equal("外部", File.ReadAllText(externalFile));
        Assert.Equal("桌面", File.ReadAllText(desktopFile));
    }

    [Fact]
    public async Task OpeningAfterDesktopRenameFollowsTheFileAndOriginalUndoReceipt()
    {
        var settings = Settings();
        await settings.LoadAsync();
        var widget = AddWidget(settings, "文档");
        var organizer = TestOrganizerServices.Create(settings, _files, () => Desktop);
        string before = Path.Combine(Desktop, "报价.txt");
        string after = Path.Combine(Desktop, "新报价.txt");
        File.WriteAllText(before, "123");
        var result = await organizer.OrganizeDropAsync(widget, widget.Name, [before], move: true);
        File.Move(before, after);
        var reloaded = Settings();
        await reloaded.LoadAsync();
        var restoredWidget = Assert.Single(reloaded.Settings.Widgets, w => w.Id == widget.Id);
        var restoredOrganizer = TestOrganizerServices.Create(reloaded, _files, () => Desktop);
        using var view = new WidgetViewModel(restoredWidget, _files, restoredOrganizer, reloaded, dispatcherQueue: null);
        await view.InitializeAsync();
        Assert.Equal(after, Assert.Single(view.Items).Path);
        await restoredOrganizer.UndoAsync(result.History.Id);
        Assert.Empty(restoredWidget.DesktopFiles!);
        Assert.Equal("123", File.ReadAllText(after));
    }

    [Fact]
    public async Task RecoveringAnUncommittedAssignmentKeepsOriginalAndRemovesOnlyItsMembership()
    {
        var settings = Settings();
        var widget = AddWidget(settings, "文档");
        string file = Path.Combine(Desktop, "原件.txt");
        File.WriteAllText(file, "123");
        var change = settings.DesktopFiles.Plan(file, widget.Id)!;
        Assert.True(settings.DesktopFiles.Apply(file, change));
        var recovery = new DesktopOrganizationRecoveryStore(Path.Combine(_root, "recovery.json"));
        await recovery.SaveAsync(new DesktopOrganizationRecoveryJournal {
            TransactionId = "interrupted", Items = [new() {
                SourcePath = file, DestinationPath = file, TargetWidgetId = widget.Id, DesktopMembership = change
            }]
        });
        await new DesktopOrganizationTransaction(settings, _files, recovery).RecoverPendingAsync();
        Assert.Empty(widget.DesktopFiles!);
        Assert.Equal("123", File.ReadAllText(file));
        Assert.False(recovery.HasPendingJournal);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
