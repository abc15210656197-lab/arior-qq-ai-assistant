using System.IO;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using System.Xml.Linq;
using QqAiAssistant.App.Services.AcademicWorkflow;
using QqAiAssistant.Platform.Windows.Storage;

namespace QqAiAssistant.App.Tests.Services;

public sealed class AcademicUndoRedoTests : IDisposable
{
    private readonly string _tempDir;
    private readonly EncryptedMessageArchive _archive;
    private readonly AcademicWorkflowStore _store;

    public AcademicUndoRedoTests()
    {
        _tempDir = Path.Combine(@"D:\QQ-AI-Assistant\Temp", "academic-undo-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        var key = RandomNumberGenerator.GetBytes(32);
        _archive = EncryptedMessageArchive.OpenForTests(Path.Combine(_tempDir, "archive.db"), key);
        _archive.BindAccount("20260001");
        _store = new AcademicWorkflowStore(_archive, "20260001");
    }

    public void Dispose()
    {
        _archive.Dispose();
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); }
        catch { /* Best-effort cleanup */ }
    }

    [Fact]
    public void Store_undo_and_redo_revert_and_reapply_user_actions_without_clobbering_background_items()
    {
        // 1. User creates a manual task
        _store.RecordUserChange("新增事项", () =>
            _store.SaveManual(null, new AcademicCandidate("提交实验报告", AcademicItemKind.Task, "", "大学物理", new DateOnly(2026, 12, 5))));

        var snap1 = _store.Snapshot();
        var task = Assert.Single(snap1.Items);
        Assert.True(snap1.UndoState!.CanUndo);
        Assert.False(snap1.UndoState.CanRedo);
        Assert.Equal("新增事项", snap1.UndoState.UndoLabel);

        // 2. User marks it completed
        _store.RecordUserChange("标记已完成", () => _store.SetCompleted(task.Id, true));
        Assert.True(_store.Snapshot().Items.Single(i => i.Id == task.Id).IsCompleted);
        Assert.Equal("标记已完成", _store.Snapshot().UndoState!.UndoLabel);

        // 3. Background worker (NOT wrapped in RecordUserChange) adds a second item from QQ
        _store.SaveManual(null, new AcademicCandidate("后台新提取的讲座通知", AcademicItemKind.Event, "", null, new DateOnly(2026, 12, 6)));
        Assert.Equal(2, _store.Snapshot().Items.Count);
        // Undo top must STILL be the user's "标记已完成"
        Assert.Equal("标记已完成", _store.Snapshot().UndoState!.UndoLabel);

        // 4. Undo "标记已完成": task reverts to incomplete, while background item stays 100% intact!
        var undone1 = _store.Undo();
        Assert.Equal("标记已完成", undone1);
        var afterUndo1 = _store.Snapshot();
        Assert.Equal(2, afterUndo1.Items.Count);
        Assert.False(afterUndo1.Items.Single(i => i.Id == task.Id).IsCompleted);
        Assert.Contains(afterUndo1.Items, i => i.Value.Title == "后台新提取的讲座通知");
        Assert.True(afterUndo1.UndoState!.CanUndo);
        Assert.True(afterUndo1.UndoState.CanRedo);
        Assert.Equal("新增事项", afterUndo1.UndoState.UndoLabel);
        Assert.Equal("标记已完成", afterUndo1.UndoState.RedoLabel);

        // 5. Undo "新增事项": manual task is removed, background item STILL stays 100% intact!
        var undone2 = _store.Undo();
        Assert.Equal("新增事项", undone2);
        var afterUndo2 = _store.Snapshot();
        var remaining = Assert.Single(afterUndo2.Items);
        Assert.Equal("后台新提取的讲座通知", remaining.Value.Title);
        Assert.False(afterUndo2.UndoState!.CanUndo);
        Assert.True(afterUndo2.UndoState.CanRedo);
        Assert.Equal("新增事项", afterUndo2.UndoState.RedoLabel);

        // 6. Redo both steps in order
        Assert.Equal("新增事项", _store.Redo());
        Assert.Equal(2, _store.Snapshot().Items.Count);
        Assert.False(_store.Snapshot().Items.Single(i => i.Id == task.Id).IsCompleted);

        Assert.Equal("标记已完成", _store.Redo());
        Assert.True(_store.Snapshot().Items.Single(i => i.Id == task.Id).IsCompleted);
        Assert.False(_store.Snapshot().UndoState!.CanRedo);

        // 7. Undo once, then perform a brand-new user action -> Redo stack must clear
        Assert.Equal("标记已完成", _store.Undo());
        Assert.True(_store.Snapshot().UndoState!.CanRedo);
        _store.RecordUserChange("移至已读", () => _store.SetItemDisposition(task.Id, AcademicItemDisposition.Read));
        var afterBranch = _store.Snapshot();
        Assert.False(afterBranch.UndoState!.CanRedo);
        Assert.Equal("移至已读", afterBranch.UndoState.UndoLabel);
        Assert.Equal(AcademicItemDisposition.Read, afterBranch.Items.Single(i => i.Id == task.Id).Disposition);

        // Undo "移至已读" restores it cleanly
        Assert.Equal("移至已读", _store.Undo());
        Assert.NotEqual(AcademicItemDisposition.Read, _store.Snapshot().Items.Single(i => i.Id == task.Id).Disposition);
    }

    [Fact]
    public void No_op_user_action_does_not_pollute_undo_stack()
    {
        _store.RecordUserChange("无效操作", () => { /* nothing changed */ });
        var state = _store.GetUndoState();
        Assert.False(state.CanUndo);
        Assert.False(state.CanRedo);
        Assert.Null(_store.Undo());
        Assert.Null(_store.Redo());
    }

    [Fact]
    public void MainWindow_xaml_exposes_global_left_and_right_arrow_undo_redo_buttons_at_top_left()
    {
        var path = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "..", "..",
            "src", "QqAiAssistant.App", "MainWindow.xaml"));
        if (!File.Exists(path))
            path = @"C:\Users\brad\Documents\Codex\2026-08-20\new-chat-2\src\QqAiAssistant.App\MainWindow.xaml";
        var doc = XDocument.Load(path);
        XNamespace ui = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";

        var panel = doc.Descendants(ui + "StackPanel").Single(p => (string?)p.Attribute(x + "Name") == "ShellUndoRedoControls");
        Assert.Equal("Left", (string?)panel.Attribute("HorizontalAlignment"));
        var undo = panel.Descendants(ui + "Button").Single(b => (string?)b.Attribute(x + "Name") == "ShellUndoButton");
        var redo = panel.Descendants(ui + "Button").Single(b => (string?)b.Attribute(x + "Name") == "ShellRedoButton");
        Assert.Equal("ShellUndo_OnClick", (string?)undo.Attribute("Click"));
        Assert.Equal("ShellRedo_OnClick", (string?)redo.Attribute("Click"));
        Assert.Single(undo.Descendants(ui + "Path"));
        Assert.Single(redo.Descendants(ui + "Path"));
    }
}
