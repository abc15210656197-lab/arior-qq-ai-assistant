using System.Runtime.CompilerServices;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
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
    public void Undo_and_redo_of_a_folder_move_keep_later_sources_on_the_same_card()
    {
        var start = new DateTimeOffset(2026, 12, 2, 0, 0, 0, TimeSpan.Zero);
        const string group = "810002";
        _store.Enable([group], start);

        AcademicSource ApplyNotice(string messageId, int minute)
        {
            var source = new AcademicSource(messageId, group, "合成课程群", start.AddMinutes(minute));
            Assert.True(_store.Enqueue(source));
            _store.Apply(Assert.Single(_store.GetDueJobs(source.SentAtUtc, 1)),
                [new AcademicCandidate("提交实验报告", AcademicItemKind.Task, "请提交实验报告", "测试课程")],
                source.SentAtUtc);
            return source;
        }

        var first = ApplyNotice("source-A", 1);
        var id = Assert.Single(_store.Snapshot().Items).Id;
        _store.RecordUserChange("移入挂起", () => _store.SetItemDisposition(id, AcademicItemDisposition.Held));
        var second = ApplyNotice("source-B", 2);
        Assert.Equal("移入挂起", _store.Undo());
        Check(null, [first, second]);
        var third = ApplyNotice("source-C", 3);
        Assert.Equal("移入挂起", _store.Redo());
        Check(AcademicItemDisposition.Held, [first, second, third]);
        Assert.False(_store.Enqueue(second));

        void Check(AcademicItemDisposition? folder, AcademicSource[] sources)
        {
            var reopened = new AcademicWorkflowStore(_archive, "20260001");
            var item = Assert.Single(reopened.Snapshot().Items);
            Assert.Equal(id, item.Id);
            Assert.Equal(folder, item.Disposition);
            Assert.Equal(sources.Select(source => source.MessageId).Order(),
                item.Sources.Select(source => source.MessageId).Order());
        }
    }

    [Fact]
    public void Conflicting_change_to_the_same_field_preserves_the_record_and_undo_entry()
    {
        _store.SaveManual(null, new AcademicCandidate("原有事项", AcademicItemKind.Task, ""));
        var id = Assert.Single(_store.Snapshot().Items).Id;
        _store.RecordUserChange("移回待确认", () => _store.SetItemDisposition(id, AcademicItemDisposition.Pending));
        _store.SetItemDisposition(id, AcademicItemDisposition.Unrelated);

        Assert.Throws<InvalidOperationException>(() => _store.Undo());
        Assert.Equal(AcademicItemDisposition.Unrelated,
            Assert.Single(new AcademicWorkflowStore(_archive, "20260001").Snapshot().Items).Disposition);
        Assert.True(_store.GetUndoState().CanUndo);
        Assert.False(_store.GetUndoState().CanRedo);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_failed_archive_write_keeps_the_pending_history_entry(bool redo)
    {
        _store.RecordUserChange("新增事项", () =>
            _store.SaveManual(null, new AcademicCandidate("我的事项", AcademicItemKind.Task, "")));
        if (redo) Assert.Equal("新增事项", _store.Undo());
        var before = _store.GetUndoState();
        // Advance the durable revision through an independent writer. The stale store will fail its normal save.
        var newer = new AcademicWorkflowStore(_archive, "20260001");
        newer.SaveManual(null, new AcademicCandidate("后台独立写入", AcademicItemKind.Event, ""));

        Assert.Throws<InvalidOperationException>(() => { if (redo) _store.Redo(); else _store.Undo(); });
        Assert.Equal(before, _store.GetUndoState());
        var persisted = new AcademicWorkflowStore(_archive, "20260001").Snapshot().Items;
        Assert.Contains(persisted, item => item.Value.Title == "后台独立写入");
        Assert.Equal(!redo, persisted.Any(item => item.Value.Title == "我的事项"));
    }

    [Theory]
    [InlineData(AcademicWorkflowStore.MaximumOpenFragments, "new-group", false)]
    [InlineData(AcademicWorkflowStore.MaximumOpenFragmentsPerGroup, "group-0", false)]
    [InlineData(1, "group-0", true)]
    public void Undo_keeps_the_new_fragments_when_restoring_would_exceed_a_limit_or_duplicate_a_message(
        int count, string incomingGroup, bool sameMessage)
    {
        var now = DateTimeOffset.UtcNow;
        var originals = Enumerable.Range(0, count).Select(i => new AcademicSource($"m-{i}",
            $"group-{i / AcademicWorkflowStore.MaximumOpenFragmentsPerGroup}", "测试群", now.AddSeconds(-i))).ToArray();
        _store.RecordFragments(originals.Select(source => (source, "请提前", "时间")).ToArray(), now);
        var cleared = Assert.Single(_store.ReadOpenFragments(null, now), row => row.Source.MessageId == "m-0");
        _store.RecordUserChange("清掉存疑碎片", () => _store.CloseFragments([cleared.Id]));
        var incoming = sameMessage ? cleared.Source : new AcademicSource("new-message", incomingGroup, "测试群", now);
        _store.RecordFragments([(incoming, "请尽早", "地点")], now);
        var before = _store.ReadOpenFragments(null, now);
        var replacement = Assert.Single(before, row => row.Source.MessageId == incoming.MessageId);
        var history = _store.GetUndoState();
        var durable = _archive.ReadAcademicWorkflowState("20260001").State;

        Assert.Throws<InvalidOperationException>(() => _store.Undo());
        Assert.Equal(history, _store.GetUndoState());
        Assert.Equal(durable, _archive.ReadAcademicWorkflowState("20260001").State);
        var reopened = new AcademicWorkflowStore(_archive, "20260001");
        Assert.Equal(before.Select(row => row.Id), reopened.ReadOpenFragments(null, now).Select(row => row.Id));
        _store.CloseFragments([replacement.Id]);
        Assert.Equal("清掉存疑碎片", _store.Undo());
        Assert.Contains(_store.ReadOpenFragments(null, now), row => row.Id == cleared.Id);
    }

    [Fact]
    public void Undo_cannot_overfill_a_knowledge_collection_refilled_by_background_processing()
    {
        const string account = "20260001";
        const string group = "810002";
        var groups = new HashSet<string> { group };
        var now = DateTimeOffset.UtcNow;
        var seed = _store.SaveUserKnowledgeCard(null, AcademicKnowledgeKind.Place, "实验室", null, group, groups, now);
        // Seed the capacity boundary with one encrypted write. The delete, background addition and undo use normal store calls.
        var payload = _archive.ReadAcademicWorkflowState(account).State!;
        var state = JsonNode.Parse(payload)!.AsObject();
        state["KnowledgeCards"] = JsonSerializer.SerializeToNode(Enumerable.Range(0, AcademicWorkflowStore.MaximumKnowledgeCards)
            .Select(i => seed with { Id = $"card-{i}", Text = $"实验室 {i}" }).ToArray());
        _archive.WriteAcademicWorkflowState(account, payload, state.ToJsonString(), [], []);
        var store = new AcademicWorkflowStore(_archive, account);
        store.RecordUserChange("删除知识卡", () => store.DeleteKnowledgeCard("card-0"));
        var source = new AcademicSource("new-message", group, "测试群", now);
        Assert.Equal(1, store.SaveProposedKnowledge(
            [new(source, AcademicKnowledgeKind.Place, false, null, "新的资料室", "新的资料室", true)], groups, now));
        var durable = _archive.ReadAcademicWorkflowState(account).State;
        var history = store.GetUndoState();

        Assert.Throws<InvalidOperationException>(() => store.Undo());
        Assert.Equal(history, store.GetUndoState());
        Assert.Equal(durable, _archive.ReadAcademicWorkflowState(account).State);
        var reopened = new AcademicWorkflowStore(_archive, account).ReadKnowledgeCards(groups, includeReplaced: true);
        Assert.Equal(AcademicWorkflowStore.MaximumKnowledgeCards, reopened.Count);
        Assert.DoesNotContain(reopened, card => card.Id == "card-0");
        Assert.Contains(reopened, card => card.Text == "新的资料室");
        store.DeleteKnowledgeCard("card-1");
        Assert.Equal("删除知识卡", store.Undo());
        Assert.Contains(store.ReadKnowledgeCards(groups), card => card.Id == "card-0");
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
        var path = ResolveRepoMainWindowXaml();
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

    private static string ResolveRepoMainWindowXaml([CallerFilePath] string sourceFile = "") =>
        Path.GetFullPath(Path.Combine(
            Path.GetDirectoryName(sourceFile)!, "..", "..", "..",
            "src", "QqAiAssistant.App", "MainWindow.xaml"));
}
