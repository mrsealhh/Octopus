using System.Runtime.InteropServices;
using Octopus.Core.Agents;
using Octopus.Platform;
using Xunit;

namespace Octopus.Storage.Tests;

[Collection("UnixPermissions")]
public sealed class LifecycleEventStoreTests : IDisposable
{
    private static readonly string[] ProjectAOnly = ["proj-a"];
    private static readonly string[] ProjectBOnly = ["proj-b"];

    private readonly string _root = Path.Combine(Path.GetTempPath(), "octopus-lifecycle-tests-" + Guid.NewGuid().ToString("N"));
    private readonly FixedAppPaths _paths;

    public LifecycleEventStoreTests()
    {
        _paths = new FixedAppPaths(Path.Combine(_root, "data"));
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch (IOException)
        {
        }
    }

    private sealed class ManualTimeProvider(DateTimeOffset startUtc) : TimeProvider
    {
        private DateTimeOffset _now = startUtc;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now = _now.Add(delta);
    }

    [Fact]
    public void Append_and_cursor_pagination_are_monotonic_and_idempotent()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 15, 8, 0, 0, TimeSpan.Zero));
        using var store = new LifecycleEventStore(_paths, timeProvider: clock);
        Assert.Equal(Path.Combine(_paths.DataDirectory, "events", "lifecycle.db"), store.DatabasePath);

        var e1 = store.Append(new AgentLifecycleEventInput("proj-a", "sess-1", "claude", AgentLifecycleSurface.Gui, AgentLifecycleEventKind.TurnStarted, TurnId: "turn-1"));
        clock.Advance(TimeSpan.FromSeconds(5));
        var e2 = store.Append(new AgentLifecycleEventInput("proj-a", "sess-1", "claude", AgentLifecycleSurface.Gui, AgentLifecycleEventKind.TurnWaiting, TurnId: "turn-1", WaitReason: AgentWaitReason.ToolApproval));
        clock.Advance(TimeSpan.FromSeconds(5));
        var other = store.Append(new AgentLifecycleEventInput("proj-b", "sess-2", "codex", AgentLifecycleSurface.Terminal, AgentLifecycleEventKind.TurnFailed, TurnId: "turn-b", FailureKind: AgentLifecycleFailureKind.AuthRequired));
        clock.Advance(TimeSpan.FromSeconds(5));
        var e3 = store.Append(new AgentLifecycleEventInput("proj-a", "sess-1", "claude", AgentLifecycleSurface.Gui, AgentLifecycleEventKind.TurnResumed, TurnId: "turn-1"));
        clock.Advance(TimeSpan.FromSeconds(5));
        var e4 = store.Append(new AgentLifecycleEventInput("proj-a", "sess-1", "claude", AgentLifecycleSurface.Gui, AgentLifecycleEventKind.TurnCompleted, TurnId: "turn-1"));

        Assert.True(e1.Sequence < e2.Sequence && e2.Sequence < other.Sequence && other.Sequence < e3.Sequence && e3.Sequence < e4.Sequence);
        Assert.Null(e1.WaitReason);
        Assert.Equal(AgentWaitReason.ToolApproval, e2.WaitReason);
        Assert.Null(e2.FailureKind);
        Assert.Equal(AgentLifecycleFailureKind.AuthRequired, other.FailureKind);

        // Omitting cursor without fromStart returns an empty tail page positioned at the latest cursor.
        var tailPage = store.Read(cursor: null, ProjectAOnly, limit: 10, fromStart: false);
        Assert.Empty(tailPage.Events);
        Assert.False(tailPage.HasMore);
        Assert.False(tailPage.CursorExpired);
        Assert.Equal(store.GetTailCursor(), tailPage.NextCursor);
        Assert.Equal(e4.Sequence, tailPage.LatestSequence);

        // Paginate from start with limit=2 filtered to proj-a (proj-b is excluded).
        var page1 = store.Read(cursor: null, ProjectAOnly, limit: 2, fromStart: true);
        Assert.False(page1.CursorExpired);
        Assert.True(page1.HasMore);
        Assert.Equal([e1.EventId, e2.EventId], page1.Events.Select(static e => e.EventId));
        Assert.Equal(e2.Cursor, page1.NextCursor);

        var page2 = store.Read(page1.NextCursor, ProjectAOnly, limit: 2);
        Assert.False(page2.CursorExpired);
        Assert.False(page2.HasMore);
        Assert.Equal([e3.EventId, e4.EventId], page2.Events.Select(static e => e.EventId));
        Assert.Equal(store.GetTailCursor(), page2.NextCursor);

        // Re-reading from the same cursor is idempotent and returns identical EventIds.
        var replay = store.Read(page1.NextCursor, ProjectAOnly, limit: 2);
        Assert.Equal(page2.Events.Select(static e => e.EventId), replay.Events.Select(static e => e.EventId));
        Assert.Equal(page2.Events.Select(static e => e.Sequence), replay.Events.Select(static e => e.Sequence));
        Assert.Equal(page2.NextCursor, replay.NextCursor);

        // Reading from the tail cursor when idle returns empty.
        var idle = store.Read(page2.NextCursor, ProjectAOnly, limit: 10);
        Assert.Empty(idle.Events);
        Assert.False(idle.HasMore);
        Assert.False(idle.CursorExpired);
        Assert.Equal(page2.NextCursor, idle.NextCursor);
    }

    [Fact]
    public void Restart_persistence_preserves_epoch_events_and_cursor_continuity()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 15, 9, 0, 0, TimeSpan.Zero));
        string cursorAfterFirst;
        AgentLifecycleEvent secondEvent;

        using (var first = new LifecycleEventStore(_paths, timeProvider: clock))
        {
            var e1 = first.Append(new AgentLifecycleEventInput("proj-a", "sess-1", "claude", AgentLifecycleSurface.Gui, AgentLifecycleEventKind.SessionStarted));
            clock.Advance(TimeSpan.FromSeconds(1));
            secondEvent = first.Append(new AgentLifecycleEventInput("proj-a", "sess-1", "claude", AgentLifecycleSurface.Gui, AgentLifecycleEventKind.TurnStarted, TurnId: "turn-1"));
            cursorAfterFirst = e1.Cursor;
        }

        using (var reopened = new LifecycleEventStore(_paths, timeProvider: clock))
        {
            var catchUp = reopened.Read(cursorAfterFirst, ProjectAOnly, limit: 10);
            Assert.False(catchUp.CursorExpired);
            var resumed = Assert.Single(catchUp.Events);
            Assert.Equal(secondEvent.EventId, resumed.EventId);
            Assert.Equal(secondEvent.Cursor, resumed.Cursor);
            Assert.Equal(secondEvent.Sequence, resumed.Sequence);

            clock.Advance(TimeSpan.FromSeconds(2));
            var e3 = reopened.Append(new AgentLifecycleEventInput("proj-a", "sess-1", "claude", AgentLifecycleSurface.Gui, AgentLifecycleEventKind.TurnCompleted, TurnId: "turn-1"));
            Assert.True(e3.Sequence > secondEvent.Sequence);

            Assert.True(LifecycleEventStore.TryParseCursor(secondEvent.Cursor, out var epochBefore, out _));
            Assert.True(LifecycleEventStore.TryParseCursor(e3.Cursor, out var epochAfter, out _));
            Assert.Equal(epochBefore, epochAfter);

            var next = reopened.Read(secondEvent.Cursor, ProjectAOnly, limit: 10);
            Assert.False(next.CursorExpired);
            var committed = Assert.Single(next.Events);
            Assert.Equal(e3.EventId, committed.EventId);
        }
    }

    [Fact]
    public void Expired_cursor_detected_after_ttl_prune_max_events_overflow_and_invalid_cursors()
    {
        // 1. TTL prune expires cursors pointing before the pruned sequence watermark.
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero));
        using (var ttlStore = new LifecycleEventStore(_paths, retentionDays: 7, maxEvents: 100, timeProvider: clock))
        {
            var e1 = ttlStore.Append(new AgentLifecycleEventInput("proj-a", "sess-1", "claude", AgentLifecycleSurface.Gui, AgentLifecycleEventKind.TurnStarted, TurnId: "t1"));
            clock.Advance(TimeSpan.FromHours(1));
            var e2 = ttlStore.Append(new AgentLifecycleEventInput("proj-a", "sess-1", "claude", AgentLifecycleSurface.Gui, AgentLifecycleEventKind.TurnCompleted, TurnId: "t1"));
            clock.Advance(TimeSpan.FromDays(8));
            var e3 = ttlStore.Append(new AgentLifecycleEventInput("proj-a", "sess-1", "claude", AgentLifecycleSurface.Gui, AgentLifecycleEventKind.TurnStarted, TurnId: "t2"));

            var pruned = ttlStore.Prune();
            Assert.Equal(2, pruned);

            var expired = ttlStore.Read(e1.Cursor, ProjectAOnly);
            Assert.True(expired.CursorExpired);
            Assert.Empty(expired.Events);
            Assert.Equal(ttlStore.GetTailCursor(), expired.NextCursor);

            // Cursor at the exact pruned boundary (e2) is still valid to read strictly after e2.
            var fromBoundary = ttlStore.Read(e2.Cursor, ProjectAOnly);
            Assert.False(fromBoundary.CursorExpired);
            Assert.Equal(e3.EventId, Assert.Single(fromBoundary.Events).EventId);

            // Foreign epoch, malformed cursor, and future sequence are all flagged as expired.
            Assert.True(ttlStore.Read("v1:foreign-epoch-0000:1", ProjectAOnly).CursorExpired);
            Assert.True(ttlStore.Read("malformed-cursor", ProjectAOnly).CursorExpired);
            Assert.True(LifecycleEventStore.TryParseCursor(e3.Cursor, out var currentEpoch, out var latestSeq));
            var futureCursor = LifecycleEventStore.FormatCursor(currentEpoch, latestSeq + 50);
            Assert.True(ttlStore.Read(futureCursor, ProjectAOnly).CursorExpired);
        }

        // 2. Max-events overflow prune expires cursors that fell off the ring.
        var overflowPaths = new FixedAppPaths(Path.Combine(_root, "overflow-data"));
        using (var overflowStore = new LifecycleEventStore(overflowPaths, retentionDays: 7, maxEvents: 3, timeProvider: clock))
        {
            var events = new List<AgentLifecycleEvent>();
            for (var i = 0; i < 5; i++)
            {
                clock.Advance(TimeSpan.FromSeconds(1));
                events.Add(overflowStore.Append(new AgentLifecycleEventInput("proj-a", "sess-1", "claude", AgentLifecycleSurface.Gui, AgentLifecycleEventKind.TurnStarted, TurnId: $"t-{i}")));
            }

            var deleted = overflowStore.Prune();
            Assert.Equal(2, deleted);

            // e[0] (seq 1) was pruned behind watermark seq 2 -> expired.
            Assert.True(overflowStore.Read(events[0].Cursor, ProjectAOnly).CursorExpired);

            // e[2] (seq 3) is retained -> valid and returns e[3], e[4].
            var retained = overflowStore.Read(events[2].Cursor, ProjectAOnly);
            Assert.False(retained.CursorExpired);
            Assert.Equal([events[3].EventId, events[4].EventId], retained.Events.Select(static e => e.EventId));
        }
    }

    [Fact]
    public void PurgeProject_deletes_only_target_project_without_rolling_back_sequence()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 15, 10, 0, 0, TimeSpan.Zero));
        using var store = new LifecycleEventStore(_paths, timeProvider: clock);

        store.Append(new AgentLifecycleEventInput("proj-a", "sess-a", "claude", AgentLifecycleSurface.Gui, AgentLifecycleEventKind.TurnStarted, TurnId: "ta1"));
        var b1 = store.Append(new AgentLifecycleEventInput("proj-b", "sess-b", "codex", AgentLifecycleSurface.Terminal, AgentLifecycleEventKind.TurnStarted, TurnId: "tb1"));
        store.Append(new AgentLifecycleEventInput("proj-a", "sess-a", "claude", AgentLifecycleSurface.Gui, AgentLifecycleEventKind.TurnCompleted, TurnId: "ta1"));
        var b2 = store.Append(new AgentLifecycleEventInput("proj-b", "sess-b", "codex", AgentLifecycleSurface.Terminal, AgentLifecycleEventKind.TurnCompleted, TurnId: "tb1"));

        var seqBeforePurge = b2.Sequence;
        var tailBeforePurge = store.GetTailCursor();

        var purged = store.PurgeProject("proj-a");
        Assert.Equal(2, purged);

        var projectAPage = store.Read(cursor: null, ProjectAOnly, fromStart: true);
        Assert.Empty(projectAPage.Events);
        Assert.Equal(seqBeforePurge, projectAPage.LatestSequence);
        Assert.Equal(tailBeforePurge, projectAPage.NextCursor);

        var projectBPage = store.Read(cursor: null, ProjectBOnly, fromStart: true);
        Assert.Equal([b1.EventId, b2.EventId], projectBPage.Events.Select(static e => e.EventId));

        var b3 = store.Append(new AgentLifecycleEventInput("proj-b", "sess-b", "codex", AgentLifecycleSurface.Terminal, AgentLifecycleEventKind.SessionEnded));
        Assert.True(b3.Sequence > seqBeforePurge);
    }

    [Fact]
    public void Unix_permissions_on_events_dir_and_sqlite_files_are_0700_and_0600()
    {
        if (OperatingSystem.IsWindows()) return;

        var previousUmask = umask(0x12);
        try
        {
            const UnixFileMode expectedDirMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            const UnixFileMode expectedFileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

            using var store = new LifecycleEventStore(_paths);
            store.Append(new AgentLifecycleEventInput("proj-a", "sess-perm", "claude", AgentLifecycleSurface.Gui, AgentLifecycleEventKind.TurnStarted, TurnId: "t1"));

            var eventsDir = Path.GetDirectoryName(store.DatabasePath)!;
            Assert.Equal(expectedDirMode, File.GetUnixFileMode(eventsDir));
            Assert.Equal(expectedFileMode, File.GetUnixFileMode(store.DatabasePath));

            var walPath = store.DatabasePath + "-wal";
            if (File.Exists(walPath))
            {
                Assert.Equal(expectedFileMode, File.GetUnixFileMode(walPath));
            }
            var shmPath = store.DatabasePath + "-shm";
            if (File.Exists(shmPath))
            {
                Assert.Equal(expectedFileMode, File.GetUnixFileMode(shmPath));
            }
        }
        finally
        {
            umask(previousUmask);
        }
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int umask(int mask);
}
