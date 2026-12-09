using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Octopus.App.Collab;
using Octopus.App.Collab.Ledger;
using Octopus.Core.Agents;
using Octopus.Platform;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>
/// The durable inbox half of the ledger: v1 documents (including files written by this build) still load in older
/// readers, the additive inbox round-trips owner-scoped events with stable ids and a monotonic sequence, idempotency
/// keys are scoped to caller + tool, and unknown future versions are ignored instead of being half-read. Everything
/// goes through the production <see cref="CollabStateStore"/>.
/// </summary>
public sealed class CollabLedgerInboxTests
{
    private sealed class TempPaths(string root) : IAppPaths, IDisposable
    {
        private string _dataDirectory = Path.Combine(root, "data");
        public int FailNextDataRead;

        public string DataDirectory
        {
            get
            {
                if (Interlocked.Exchange(ref FailNextDataRead, 0) != 0)
                {
                    throw new IOException("injected startup read failure");
                }
                return _dataDirectory;
            }
            set => _dataDirectory = value;
        }

        public string CacheDirectory => Path.Combine(root, "cache");

        public void Dispose()
        {
            try { Directory.Delete(root, true); } catch (IOException) { }
        }
    }

    private static TempPaths NewPaths() =>
        new(Directory.CreateTempSubdirectory("octopus-0c-ledger-").FullName);

    private static readonly JsonSerializerOptions LegacyJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    /// <summary>A v1-era reader shape: it knows nothing about the additive inbox or idempotency fields.</summary>
    private sealed class LegacyV1Document
    {
        [JsonPropertyName("version")] public int Version { get; set; }
        [JsonPropertyName("tasks")] public List<LegacyV1Task> Tasks { get; set; } = [];
        [JsonPropertyName("threads")] public List<JsonElement> Threads { get; set; } = [];
        [JsonPropertyName("seen")] public Dictionary<string, Dictionary<string, long>> Seen { get; set; } = [];
    }

    private sealed class LegacyV1Task
    {
        [JsonPropertyName("task_id")] public string TaskId { get; set; } = "";
    }

    private const string RealV1Document = """
        {
          "version": 1,
          "id_seq": 12,
          "event_seq": 9,
          "tasks": [
            {
              "task_id": "task_7_abcd",
              "caller": "parent-item",
              "target": "worker-item",
              "agent": "codex",
              "title": "Check the ledger",
              "goal": "Check the ledger",
              "isolation": "shared",
              "thread_id": "thr_3_efgh",
              "status": "Completed",
              "activity": "Agreed & completed",
              "result": "It round-trips.",
              "created": "2026-11-28T10:00:00+00:00",
              "completed": "2026-11-28T10:01:00+00:00",
              "seq": 8
            }
          ],
          "threads": [
            {
              "thread_id": "thr_3_efgh",
              "title": "Ledger",
              "initiator": "parent-item",
              "participants": ["parent-item", "worker-item"],
              "hops": 1,
              "max_hops": 6,
              "status": "agreed",
              "updated": "2026-11-28T10:01:00+00:00",
              "seq": 9,
              "messages": [
                {
                  "id": "msg_4_ijkl",
                  "from": "worker-item",
                  "from_label": "Worker",
                  "from_agent": "codex",
                  "to": "parent-item",
                  "to_label": "Parent",
                  "round": 1,
                  "text": "It round-trips.",
                  "status": "agreed",
                  "user": false,
                  "at": "2026-11-28T10:01:00+00:00"
                }
              ]
            }
          ],
          "seen": { "parent-item": { "task_7_abcd": 8, "thr_3_efgh": 9 } }
        }
        """;

    private static void WriteDocument(CollabStateStore store, string json)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(store.FilePath)!);
        File.WriteAllText(store.FilePath, json);
    }

    [Fact]
    public void A_real_v1_document_loads_unchanged_and_is_upgraded_on_the_next_write()
    {
        using var paths = NewPaths();
        var store = new CollabStateStore(paths);
        WriteDocument(store, RealV1Document);

        using var ledger = new CollabLedger(store);
        ledger.Restore();

        Assert.Equal("Check the ledger", ledger.Tasks["task_7_abcd"].Goal);
        Assert.Equal(CollabTaskStatus.Completed, ledger.Tasks["task_7_abcd"].Status);
        Assert.True(ledger.Threads.ContainsKey("thr_3_efgh"));
        Assert.Equal(9L, ledger.Seen["parent-item"]["thr_3_efgh"]);
        Assert.Empty(ledger.Inbox);
        Assert.Equal(9L, ledger.LatestEventSeq);

        CollabInboxEvent added;
        lock (ledger.Gate)
        {
            added = ledger.AppendEvent(
                "parent-item", "worker-item", "report", "thr_3_efgh", "task_7_abcd", null, "delivered",
                """{"message":"A new report"}""", "reply_thread", "worker-run-1");
        }
        Assert.True(added.Seq > 9);
        Assert.True(ledger.Flush());

        var saved = File.ReadAllText(store.FilePath);
        Assert.Contains("\"version\":1", saved, StringComparison.Ordinal);
        Assert.Contains("\"inbox\"", saved, StringComparison.Ordinal);
        Assert.Contains(added.EventId, saved, StringComparison.Ordinal);
    }

    [Fact]
    public void The_additive_inbox_round_trips_events_with_stable_ids_and_owner_scoped_reads()
    {
        using var paths = NewPaths();
        var store = new CollabStateStore(paths);
        string firstA, secondA, onlyB;
        long cursorA;

        using (var writer = new CollabLedger(store))
        {
            lock (writer.Gate)
            {
                firstA = writer.AppendEvent("owner-a", "worker", "report", "t1", null, null, "recorded", """{"message":"one"}""").EventId;
                secondA = writer.AppendEvent("owner-a", "worker", "report", "t2", null, null, "delivered", """{"message":"two"}""").EventId;
                onlyB = writer.AppendEvent("owner-b", "worker", "report", "t3", null, null, "recorded", """{"message":"three"}""").EventId;
            }
            Assert.True(writer.Flush());
        }

        using var reader = new CollabLedger(store);
        reader.Restore();

        List<CollabInboxEvent> eventsA;
        List<CollabInboxEvent> eventsB;
        List<CollabInboxEvent> afterCursor;
        List<CollabInboxEvent> otherOwner;
        lock (reader.Gate)
        {
            eventsA = reader.ReadEventsAfter("owner-a", 0, 100);
            eventsB = reader.ReadEventsAfter("owner-b", 0, 100);
            cursorA = eventsA[^1].Seq;
            afterCursor = reader.ReadEventsAfter("owner-a", cursorA, 100);
            otherOwner = reader.ReadEventsAfter("owner-c", 0, 100);
        }

        Assert.Equal(new[] { firstA, secondA }, eventsA.Select(e => e.EventId));
        Assert.True(eventsA[0].Seq < eventsA[1].Seq);
        Assert.Equal(onlyB, Assert.Single(eventsB).EventId);
        Assert.Empty(otherOwner);
        Assert.Empty(afterCursor);
        Assert.Equal("""{"message":"two"}""", eventsA[1].Payload);
    }

    [Fact]
    public async Task An_unrecognized_future_document_is_not_half_read_and_is_preserved()
    {
        using var paths = NewPaths();
        var store = new CollabStateStore(paths);
        const string original = """{"version":57,"id_seq":4,"event_seq":4,"tasks":[{"task_id":"future","caller":"a","target":"b","agent":"codex","goal":"g"}],"threads":[],"seen":{}}""";
        WriteDocument(store, original);

        using var ledger = new CollabLedger(store);
        ledger.Restore();

        Assert.Empty(ledger.Tasks);
        Assert.Empty(ledger.Threads);
        Assert.Empty(ledger.Inbox);
        Assert.Equal(0L, ledger.LatestEventSeq);
        Assert.False(ledger.Flush());

        lock (ledger.Gate)
        {
            Assert.Throws<InvalidOperationException>(() =>
                ledger.AppendEvent("owner", "actor", "report", null, null, null, "recorded", null));
            ledger.Add(new CollabTaskRecord
            {
                TaskId = "ordinary",
                CallerItemId = "owner",
                TargetItemId = "worker",
                TargetAgentId = "codex",
                Title = "ordinary",
                Goal = "ordinary",
                Isolation = CollabIsolationMode.Shared,
                Status = CollabTaskStatus.Completed,
            });
        }
        ledger.SchedulePersist();
        await Task.Delay(700, TestContext.Current.CancellationToken);
        Assert.Equal(original, File.ReadAllText(store.FilePath));
        Assert.False(ledger.Flush());
        Assert.Equal(original, File.ReadAllText(store.FilePath));

        ledger.Dispose();
        Assert.Equal(original, File.ReadAllText(store.FilePath));

        using var reopened = new CollabLedger(store);
        reopened.Restore();
        Assert.Empty(reopened.Tasks);
        Assert.False(reopened.Flush());
        Assert.Equal(original, File.ReadAllText(store.FilePath));
    }

    [Fact]
    public void An_idempotency_key_is_scoped_to_the_caller_and_the_tool()
    {
        using var ledger = new CollabLedger(store: null);
        string firstId;
        lock (ledger.Gate)
        {
            var first = ledger.AppendEvent("owner", "caller", "report", "t1", null, null, "recorded", null, "reply_thread", "run-1");
            firstId = first.EventId;
            var again = ledger.AppendEvent("owner", "caller", "report", "t1", null, null, "recorded", null, "reply_thread", "run-1");
            var otherTool = ledger.AppendEvent("owner", "caller", "report", "t1", null, null, "recorded", null, "send_message", "run-1");
            var otherCaller = ledger.AppendEvent("owner", "caller-2", "report", "t1", null, null, "recorded", null, "reply_thread", "run-1");

            Assert.Same(first, again);
            Assert.Equal(3, ledger.Inbox.Count);
            Assert.NotEqual(first.EventId, otherTool.EventId);
            Assert.NotEqual(first.EventId, otherCaller.EventId);
            Assert.Same(first, ledger.FindIdempotentEvent("caller", "reply_thread", "run-1"));
        }

        lock (ledger.Gate)
        {
            Assert.True(ledger.RemoveEvent(ledger.Inbox[0].EventId));
            Assert.Null(ledger.FindIdempotentEvent("caller", "reply_thread", "run-1"));
            Assert.Null(ledger.FindEvent(firstId));
        }
    }

    [Fact]
    public void A_failed_store_write_reports_false_and_a_retry_after_recovery_succeeds()
    {
        using var paths = NewPaths();
        var store = new CollabStateStore(paths);

        using var ledger = new CollabLedger(store);
        lock (ledger.Gate)
        {
            ledger.AppendEvent("owner", "caller", "report", null, null, null, "recorded", """{"message":"x"}""");
        }

        // A file where the collab directory should be makes the production atomic writer fail.
        var blocked = Path.Combine(paths.DataDirectory, "blocked");
        Directory.CreateDirectory(blocked);
        File.WriteAllText(Path.Combine(blocked, "collab"), "not a directory");
        paths.DataDirectory = blocked;
        Assert.False(ledger.Flush());

        paths.DataDirectory = Path.Combine(Path.GetDirectoryName(paths.CacheDirectory)!, "data-again");
        Assert.True(ledger.Flush());
        Assert.True(File.Exists(store.FilePath));

        using var reader = new CollabLedger(store);
        reader.Restore();
        Assert.Single(reader.Inbox);
    }

    [Fact]
    public void Restore_marks_unconfirmed_dispatches_ambiguous_and_flushes_them()
    {
        using var paths = NewPaths();
        var store = new CollabStateStore(paths);
        WriteDocument(store, """
            {
              "version": 1,
              "id_seq": 1,
              "event_seq": 3,
              "tasks": [],
              "threads": [],
              "seen": {},
              "inbox": [
                {
                  "event_id": "evt_3_dispatch",
                  "seq": 3,
                  "owner": "owner",
                  "actor": "actor",
                  "kind": "report",
                  "state": "dispatching",
                  "payload": "{\"message\":\"x\"}"
                }
              ],
              "idempotency": [
                { "caller": "actor", "tool": "reply_thread", "key": "k", "event_id": "evt_3_dispatch" }
              ]
            }
            """);

        using var ledger = new CollabLedger(store);
        ledger.Restore();

        lock (ledger.Gate)
        {
            var restored = Assert.Single(ledger.Inbox);
            Assert.Equal("ambiguous", restored.State);
            Assert.Equal("evt_3_dispatch", ledger.FindIdempotentEvent("actor", "reply_thread", "k")!.EventId);
            Assert.Equal(3L, ledger.LatestEventSeq);
        }
        using var saved = JsonDocument.Parse(File.ReadAllText(store.FilePath));
        Assert.Equal("ambiguous", saved.RootElement.GetProperty("inbox")[0].GetProperty("state").GetString());
    }

    [Fact]
    public void Idempotency_keys_survive_restart_and_still_deduplicate()
    {
        using var paths = NewPaths();
        var store = new CollabStateStore(paths);
        CollabInboxEvent first;
        using (var writer = new CollabLedger(store))
        {
            lock (writer.Gate)
            {
                first = writer.AppendEvent(
                    "owner", "caller", "report", "t1", null, null, "recorded", """{"message":"one"}""",
                    "reply_thread", "run-1");
            }
            Assert.True(writer.Flush());
        }

        using var reader = new CollabLedger(store);
        reader.Restore();
        lock (reader.Gate)
        {
            var found = reader.FindIdempotentEvent("caller", "reply_thread", "run-1");
            Assert.NotNull(found);
            Assert.Equal(first.EventId, found.EventId);
            var again = reader.AppendEvent(
                "owner", "caller", "report", "t1", null, null, "recorded", """{"message":"changed"}""",
                "reply_thread", "run-1");
            Assert.Same(found, again);
            Assert.Single(reader.Inbox);
        }
    }

    [Fact]
    public void TrySetEventState_updates_state_and_only_replaces_payload_when_given()
    {
        using var ledger = new CollabLedger(store: null);
        lock (ledger.Gate)
        {
            var created = ledger.AppendEvent("owner", "actor", "report", null, null, null, "recorded", """{"a":1}""");
            Assert.True(ledger.TrySetEventState(created.EventId, "dispatching"));
            Assert.Equal("dispatching", created.State);
            Assert.Equal("""{"a":1}""", created.Payload);
            Assert.Equal(1L, created.Seq);

            Assert.True(ledger.TrySetEventState(created.EventId, "delivered", """{"a":2}"""));
            Assert.Equal("delivered", created.State);
            Assert.Equal("""{"a":2}""", created.Payload);
            Assert.Equal(1L, created.Seq);

            Assert.False(ledger.TrySetEventState("evt_missing", "failed"));
            Assert.Single(ledger.Inbox);
        }
    }

    [Fact]
    public void AppendEvent_validates_owner_kind_and_idempotency_identity()
    {
        using var ledger = new CollabLedger(store: null);
        lock (ledger.Gate)
        {
            Assert.Throws<ArgumentException>(() =>
                ledger.AppendEvent("  ", "actor", "report", null, null, null, "recorded", null));
            Assert.Throws<ArgumentException>(() =>
                ledger.AppendEvent("owner", "actor", " ", null, null, null, "recorded", null));
            Assert.Throws<ArgumentException>(() =>
                ledger.AppendEvent("owner", null, "report", null, null, null, "recorded", null, "reply_thread", "run"));
            Assert.Throws<ArgumentException>(() =>
                ledger.AppendEvent("owner", "actor", "report", null, null, null, "recorded", null,
                    idempotencyKey: "run"));

            // A tool label without a key is metadata, not a silent idempotency attempt.
            var toolOnly = ledger.AppendEvent("owner", "actor", "report", null, null, null, "recorded", null, "reply_thread");
            var toolOnlyAgain = ledger.AppendEvent("owner", "actor", "report", null, null, null, "recorded", null, "reply_thread");
            Assert.NotSame(toolOnly, toolOnlyAgain);
            Assert.Equal(2, ledger.Inbox.Count);
        }
    }

    [Fact]
    public void Retention_caps_events_and_idempotency_without_dangling_references()
    {
        using var paths = NewPaths();
        var store = new CollabStateStore(paths);
        using var ledger = new CollabLedger(store);
        lock (ledger.Gate)
        {
            for (var i = 0; i < 505; i++)
            {
                ledger.AppendEvent(
                    "owner", "caller", "report", null, null, null, "recorded", null,
                    "reply_thread", $"key-{i}");
            }
        }
        Assert.True(ledger.Flush());

        var saved = JsonNode.Parse(File.ReadAllText(store.FilePath))!;
        var inbox = saved["inbox"]!.AsArray();
        var idempotency = saved["idempotency"]!.AsArray();
        Assert.Equal(500, inbox.Count);
        Assert.Equal(500, idempotency.Count);
        var retainedIds = inbox.Select(e => e!["event_id"]!.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
        foreach (var entry in idempotency)
        {
            Assert.Contains(entry!["event_id"]!.GetValue<string>(), retainedIds);
        }
        Assert.DoesNotContain(idempotency, entry => entry!["key"]!.GetValue<string>() == "key-0");

        using var reader = new CollabLedger(store);
        reader.Restore();
        lock (reader.Gate)
        {
            Assert.Null(reader.FindIdempotentEvent("caller", "reply_thread", "key-0"));
            Assert.NotNull(reader.FindIdempotentEvent("caller", "reply_thread", "key-504"));
        }
    }

    [Fact]
    public void In_memory_events_and_keys_are_pruned_to_the_retention_cap()
    {
        using var paths = NewPaths();
        var store = new CollabStateStore(paths);
        using var ledger = new CollabLedger(store);
        lock (ledger.Gate)
        {
            for (var i = 0; i <= 1000; i++)
            {
                ledger.AppendEvent(
                    "owner", "caller", "report", null, null, null, "recorded", null,
                    "reply_thread", $"key-{i}");
            }
        }
        Assert.True(ledger.Flush());
        lock (ledger.Gate)
        {
            Assert.Equal(500, ledger.Inbox.Count);
            Assert.Null(ledger.FindIdempotentEvent("caller", "reply_thread", "key-0"));
            Assert.NotNull(ledger.FindIdempotentEvent("caller", "reply_thread", "key-1000"));
        }
    }

    [Fact]
    public void Restore_filters_nonpositive_sequences_and_sorts_for_pagination()
    {
        using var paths = NewPaths();
        var store = new CollabStateStore(paths);
        WriteDocument(store, """
            {
              "version": 1,
              "id_seq": 1,
              "event_seq": 7,
              "tasks": [],
              "threads": [],
              "seen": {},
              "inbox": [
                { "event_id": "evt_7", "seq": 7, "owner": "owner", "actor": "W", "kind": "report", "state": "recorded" },
                { "event_id": "evt_3", "seq": 3, "owner": "owner", "actor": "W", "kind": "report", "state": "recorded" },
                { "event_id": "evt_0", "seq": 0, "owner": "owner", "actor": "W", "kind": "report", "state": "recorded" },
                { "event_id": "evt_neg", "seq": -2, "owner": "owner", "actor": "W", "kind": "report", "state": "recorded" },
                { "event_id": "evt_5", "seq": 5, "owner": "owner", "actor": "W", "kind": "report", "state": "recorded" },
                { "event_id": "evt_3", "seq": 3, "owner": "owner", "actor": "W", "kind": "report", "state": "recorded" }
              ],
              "idempotency": [
                { "caller": "W", "tool": "t", "key": "kept", "event_id": "evt_5" },
                { "caller": "W", "tool": "t", "key": "dropped-zero", "event_id": "evt_0" }
              ]
            }
            """);

        using var ledger = new CollabLedger(store);
        ledger.Restore();
        lock (ledger.Gate)
        {
            Assert.Equal(new long[] { 3, 5, 7 }, ledger.Inbox.Select(e => e.Seq).ToArray());
            Assert.Null(ledger.FindEvent("evt_0"));
            Assert.Null(ledger.FindEvent("evt_neg"));
            Assert.Equal(7L, ledger.LatestEventSeq);
            Assert.NotNull(ledger.FindIdempotentEvent("W", "t", "kept"));
            Assert.Null(ledger.FindIdempotentEvent("W", "t", "dropped-zero"));

            var firstPage = ledger.ReadEventsAfter("owner", 0, 2);
            Assert.Equal(new long[] { 3, 5 }, firstPage.Select(e => e.Seq).ToArray());
            var secondPage = ledger.ReadEventsAfter("owner", firstPage[^1].Seq, 2);
            Assert.Equal(new long[] { 7 }, secondPage.Select(e => e.Seq).ToArray());
            Assert.Empty(ledger.ReadEventsAfter("owner", 7, 2));
        }
    }

    [Fact]
    public void A_file_with_inbox_remains_readable_by_a_v1_reader()
    {
        using var paths = NewPaths();
        var store = new CollabStateStore(paths);
        WriteDocument(store, RealV1Document);
        using (var writer = new CollabLedger(store))
        {
            writer.Restore();
            lock (writer.Gate)
            {
                writer.AppendEvent(
                    "parent-item", "worker-item", "report", "thr_3_efgh", "task_7_abcd", null, "delivered",
                    """{"message":"A new report"}""", "reply_thread", "worker-run-1");
            }
            Assert.True(writer.Flush());
        }

        var saved = File.ReadAllText(store.FilePath);
        Assert.Contains("\"inbox\"", saved, StringComparison.Ordinal);
        var legacy = JsonSerializer.Deserialize<LegacyV1Document>(saved, LegacyJsonOptions);
        Assert.NotNull(legacy);
        Assert.Equal(1, legacy.Version);
        Assert.Equal("task_7_abcd", Assert.Single(legacy.Tasks).TaskId);
        Assert.Single(legacy.Threads);
        Assert.Equal(9L, legacy.Seen["parent-item"]["thr_3_efgh"]);
    }

    [Fact]
    public void A_published_v2_ledger_is_imported_and_rewritten_as_additive_v1()
    {
        using var paths = NewPaths();
        var store = new CollabStateStore(paths);
        WriteDocument(store, """
            {
              "version": 2,
              "id_seq": 3,
              "event_seq": 3,
              "tasks": [
                {
                  "task_id": "original-task", "caller": "owner", "target": "worker", "agent": "codex",
                  "title": "original", "goal": "original", "isolation": "shared", "thread_id": "original-thread",
                  "status": "Completed", "activity": "Agreed & completed", "result": "original", "seq": 1
                }
              ],
              "threads": [
                {
                  "thread_id": "original-thread", "title": "original", "initiator": "owner",
                  "participants": ["owner", "worker"], "hops": 1, "max_hops": 6, "status": "agreed",
                  "seq": 2, "messages": []
                }
              ],
              "seen": { "owner": { "original-task": 1, "original-thread": 2 } },
              "inbox": [
                {
                  "event_id": "evt_3_original", "seq": 3, "owner": "owner", "actor": "worker",
                  "tool": "reply", "kind": "report", "thread_id": "original-thread",
                  "task_id": "original-task", "state": "delivered", "payload": "é original"
                }
              ],
              "idempotency": [
                { "caller": "worker", "tool": "reply", "key": "key", "event_id": "evt_3_original", "seq": 3 }
              ]
            }
            """);

        using var ledger = new CollabLedger(store);
        ledger.Restore();
        lock (ledger.Gate)
        {
            Assert.True(ledger.Tasks.ContainsKey("original-task"));
            Assert.True(ledger.Threads.ContainsKey("original-thread"));
            Assert.Equal(1L, ledger.Seen["owner"]["original-task"]);
            Assert.Equal("evt_3_original", ledger.FindIdempotentEvent("worker", "reply", "key")!.EventId);
            ledger.Add(new CollabTaskRecord
            {
                TaskId = "ordinary-task",
                CallerItemId = "owner",
                TargetItemId = "worker",
                TargetAgentId = "codex",
                Title = "ordinary",
                Goal = "ordinary",
                Isolation = CollabIsolationMode.Shared,
                Status = CollabTaskStatus.Completed,
            });
        }
        Assert.True(ledger.Flush());

        var saved = JsonNode.Parse(File.ReadAllText(store.FilePath))!;
        Assert.Equal(1, saved["version"]!.GetValue<int>());
        Assert.Equal(2, saved["tasks"]!.AsArray().Count);
        Assert.Single(saved["threads"]!.AsArray());
        Assert.NotNull(saved["seen"]!["owner"]);
        Assert.Single(saved["inbox"]!.AsArray());
        var key = Assert.Single(saved["idempotency"]!.AsArray())!;
        Assert.Equal("evt_3_original", key["event_id"]!.GetValue<string>());
        Assert.Null(key["seq"]);
    }

    [Fact]
    public void A_v2_shape_with_unknown_fields_is_preserved_and_writes_are_refused()
    {
        using var paths = NewPaths();
        var store = new CollabStateStore(paths);
        const string unsupported = """
            {
              "version": 2,
              "tasks": [
                {
                  "task_id": "task", "caller": "owner", "target": "worker", "agent": "codex",
                  "goal": "g", "structured_summary": "a newer C1 field"
                }
              ],
              "threads": [], "seen": {}
            }
            """;
        WriteDocument(store, unsupported);

        using var ledger = new CollabLedger(store);
        ledger.Restore();
        Assert.Empty(ledger.Tasks);
        Assert.False(ledger.Flush());
        lock (ledger.Gate)
        {
            ledger.Add(new CollabTaskRecord
            {
                TaskId = "ordinary",
                CallerItemId = "owner",
                TargetItemId = "worker",
                TargetAgentId = "codex",
                Title = "ordinary",
                Goal = "ordinary",
                Isolation = CollabIsolationMode.Shared,
            });
        }
        Assert.False(ledger.Flush());
        ledger.Dispose();
        Assert.Equal(unsupported, File.ReadAllText(store.FilePath));
    }

    [Fact]
    public void Tied_sequences_are_resolved_deterministically_and_keys_are_attributed()
    {
        using var paths = NewPaths();
        var store = new CollabStateStore(paths);
        WriteDocument(store, """
            {
              "version": 1,
              "id_seq": 1,
              "event_seq": 9,
              "tasks": [],
              "threads": [],
              "seen": {},
              "inbox": [
                { "event_id": "late", "seq": 9, "owner": "A", "actor": "W", "tool": "reply", "kind": "report", "state": "delivered" },
                { "event_id": "one", "seq": 1, "owner": "A", "actor": "W", "tool": "reply", "kind": "report", "state": "delivered" },
                { "event_id": "two-a", "seq": 2, "owner": "A", "actor": "W", "tool": "reply", "kind": "report", "state": "delivered" },
                { "event_id": "two-b", "seq": 2, "owner": "A", "actor": "W", "tool": "reply", "kind": "report", "state": "delivered" },
                { "event_id": "other", "seq": 2, "owner": "B", "actor": "W", "tool": "reply", "kind": "report", "state": "delivered" },
                { "event_id": "absent", "seq": 0, "owner": "A", "actor": "W", "tool": "reply", "kind": "report", "state": "delivered" },
                { "event_id": "dup", "seq": 6, "owner": "A", "actor": "W", "tool": "reply", "kind": "report", "state": "delivered" },
                { "event_id": "dup", "seq": 8, "owner": "A", "actor": "W", "tool": "reply", "kind": "report", "state": "delivered" }
              ],
              "idempotency": [
                { "caller": "W", "tool": "reply", "key": "twin", "event_id": "two-b" },
                { "caller": "wrong-actor", "tool": "reply", "key": "misattributed", "event_id": "other" },
                { "caller": "W", "tool": "send", "key": "wrong-tool", "event_id": "late" },
                { "caller": "W", "tool": "reply", "key": "discard", "event_id": "absent" },
                { "caller": "W", "tool": "reply", "key": "dupkey", "event_id": "dup" }
              ]
            }
            """);

        using var ledger = new CollabLedger(store);
        ledger.Restore();
        lock (ledger.Gate)
        {
            List<string> page = [];
            long cursor = 0;
            while (ledger.ReadEventsAfter("A", cursor, 1).SingleOrDefault() is { } next)
            {
                page.Add(next.EventId);
                cursor = next.Seq;
            }
            var available = ledger.ReadEventsAfter("A", 0, 50).Select(e => e.EventId).ToList();
            Assert.Equal(new[] { "one", "two-a", "two-b", "dup", "late" }, page);
            Assert.Empty(available.Except(page));
            Assert.Equal(new long[] { 1, 3, 4, 6, 9 },
                available.Select(id => ledger.FindEvent(id)!.Seq).ToArray());

            var twin = ledger.FindIdempotentEvent("W", "reply", "twin");
            Assert.NotNull(twin);
            Assert.Equal("two-b", twin.EventId);
            Assert.Equal("W", twin.ActorItemId);
            Assert.Null(ledger.FindIdempotentEvent("wrong-actor", "reply", "misattributed"));
            Assert.Null(ledger.FindIdempotentEvent("W", "send", "wrong-tool"));
            Assert.Null(ledger.FindIdempotentEvent("W", "reply", "discard"));
            Assert.NotNull(ledger.FindIdempotentEvent("W", "reply", "dupkey"));
            Assert.True(ledger.AppendEvent("A", "W", "report", null, null, null, "recorded", null).Seq > 9);
        }
    }

    [Fact]
    public void Bulk_pruning_is_linear_for_large_bursts()
    {
        var prune = typeof(CollabLedger).GetMethod(
            "PruneInMemoryIfOversizedLocked",
            BindingFlags.NonPublic | BindingFlags.Instance)!;
        var timings = new List<(int Size, double Milliseconds)>();
        foreach (var size in new[] { 8_000, 16_000, 32_000 })
        {
            using var ledger = new CollabLedger(store: null);
            lock (ledger.Gate)
            {
                for (var i = 0; i < size; i++)
                {
                    ledger.AppendEvent(
                        "owner", "worker", "report", null, null, null, "recorded", i.ToString(),
                        "reply", $"k{i}");
                }
                var watch = Stopwatch.StartNew();
                prune.Invoke(ledger, null);
                watch.Stop();
                timings.Add((size, watch.Elapsed.TotalMilliseconds));

                Assert.Equal(500, ledger.Inbox.Count);
                Assert.Null(ledger.FindIdempotentEvent("worker", "reply", "k0"));
                Assert.NotNull(ledger.FindIdempotentEvent("worker", "reply", $"k{size - 1}"));
            }
        }
        Assert.True(timings[^1].Milliseconds < 900,
            $"32k pruning took {timings[^1].Milliseconds:0.0} ms");
    }

    [Fact]
    public async Task Read_failure_is_not_absence_and_is_preserved_on_every_write_path()
    {
        if (OperatingSystem.IsWindows()) return;
        const string original = """
            {
              "version": 2,
              "tasks": [
                { "task_id": "original-task", "caller": "owner", "target": "worker", "agent": "codex", "goal": "g", "status": "Completed" }
              ],
              "threads": [],
              "seen": { "owner": { "original-task": 1 } },
              "inbox": [],
              "idempotency": []
            }
            """;
        foreach (var mode in new[] { "file", "directory" })
        {
            using var paths = NewPaths();
            var store = new CollabStateStore(paths);
            Directory.CreateDirectory(Path.GetDirectoryName(store.FilePath)!);
            File.WriteAllText(store.FilePath, original);
            var affected = mode == "file" ? store.FilePath : Path.GetDirectoryName(store.FilePath)!;
            var permissions = File.GetUnixFileMode(affected);
            using var ledger = new CollabLedger(store);
            try
            {
                File.SetUnixFileMode(affected, UnixFileMode.None);
                ledger.Restore();
            }
            finally
            {
                File.SetUnixFileMode(affected, permissions);
            }

            Assert.Empty(ledger.Tasks);
            Assert.Empty(ledger.Seen);
            lock (ledger.Gate)
            {
                ledger.Add(new CollabTaskRecord
                {
                    TaskId = "ordinary",
                    CallerItemId = "owner",
                    TargetItemId = "worker",
                    TargetAgentId = "codex",
                    Title = "ordinary",
                    Goal = "ordinary",
                    Isolation = CollabIsolationMode.Shared,
                    Status = CollabTaskStatus.Completed,
                });
            }
            ledger.SchedulePersist();
            await Task.Delay(700, TestContext.Current.CancellationToken);
            Assert.Equal(original, File.ReadAllText(store.FilePath));
            Assert.False(ledger.Flush());
            Assert.Equal(original, File.ReadAllText(store.FilePath));
            ledger.Dispose();
            Assert.Equal(original, File.ReadAllText(store.FilePath));
        }
    }

    [Fact]
    public void A_transient_path_failure_retries_before_import_or_preservation()
    {
        using var supportedPaths = NewPaths();
        var supportedStore = new CollabStateStore(supportedPaths);
        WriteDocument(supportedStore, """
            {
              "version": 2,
              "tasks": [
                { "task_id": "original-task", "caller": "owner", "target": "worker", "agent": "codex", "goal": "g", "status": "Completed" }
              ],
              "threads": [],
              "seen": { "owner": { "original-task": 1 } },
              "inbox": [
                { "event_id": "evt_1", "seq": 1, "owner": "owner", "actor": "worker", "tool": "reply", "kind": "report", "state": "recorded" }
              ],
              "idempotency": [
                { "caller": "worker", "tool": "reply", "key": "key", "event_id": "evt_1" }
              ]
            }
            """);
        supportedPaths.FailNextDataRead = 1;
        using (var ledger = new CollabLedger(supportedStore))
        {
            ledger.Restore();
            lock (ledger.Gate)
            {
                Assert.True(ledger.Tasks.ContainsKey("original-task"));
                Assert.NotNull(ledger.FindIdempotentEvent("worker", "reply", "key"));
            }
        }

        using var futurePaths = NewPaths();
        var futureStore = new CollabStateStore(futurePaths);
        const string future = """{"version":57,"tasks":[],"threads":[],"seen":{}}""";
        WriteDocument(futureStore, future);
        futurePaths.FailNextDataRead = 1;
        using (var ledger = new CollabLedger(futureStore))
        {
            ledger.Restore();
            Assert.False(ledger.Flush());
            Assert.Equal(future, File.ReadAllText(futureStore.FilePath));
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("  \n\t")]
    public void Existing_empty_or_whitespace_content_is_preserved(string content)
    {
        using var paths = NewPaths();
        var store = new CollabStateStore(paths);
        WriteDocument(store, content);
        using var ledger = new CollabLedger(store);
        ledger.Restore();
        Assert.Empty(ledger.Tasks);
        Assert.False(ledger.Flush());
        ledger.Dispose();
        Assert.Equal(content, File.ReadAllText(store.FilePath));
    }

    [Fact]
    public void A_genuine_missing_file_still_starts_and_writes_normally()
    {
        using var paths = NewPaths();
        var store = new CollabStateStore(paths);
        using var ledger = new CollabLedger(store);
        ledger.Restore();
        lock (ledger.Gate)
        {
            ledger.Add(new CollabTaskRecord
            {
                TaskId = "first",
                CallerItemId = "owner",
                TargetItemId = "worker",
                TargetAgentId = "codex",
                Title = "first",
                Goal = "first",
                Isolation = CollabIsolationMode.Shared,
                Status = CollabTaskStatus.Completed,
            });
        }
        Assert.True(ledger.Flush());
        Assert.True(File.Exists(store.FilePath));
        Assert.Equal(1, JsonNode.Parse(File.ReadAllText(store.FilePath))!["version"]!.GetValue<int>());
    }

    [Theory]
    [InlineData("""{"version":2,"tasks":[{"task_id":null,"caller":"owner","target":"worker","agent":"codex","goal":"g"}],"threads":[],"seen":{}}""")]
    [InlineData("""{"version":2,"tasks":[],"threads":[],"seen":null}""")]
    [InlineData("""{"version":2,"tasks":[],"threads":[],"seen":{"owner":null}}""")]
    [InlineData("""{"version":2,"tasks":[],"threads":[{"thread_id":"t","initiator":"owner","participants":null}],"seen":{}}""")]
    [InlineData("""{"version":2,"tasks":[],"threads":[{"thread_id":"t","initiator":"owner","participants":[],"messages":null}],"seen":{}}""")]
    public void Malformed_supported_values_are_preserved_without_partial_import(string json)
    {
        using var paths = NewPaths();
        var store = new CollabStateStore(paths);
        WriteDocument(store, json);
        using var ledger = new CollabLedger(store);
        Assert.Null(Record.Exception(ledger.Restore));
        Assert.Empty(ledger.Tasks);
        Assert.Empty(ledger.Threads);
        Assert.Empty(ledger.Inbox);
        Assert.Empty(ledger.Seen);
        Assert.False(ledger.Flush());
        ledger.Dispose();
        Assert.Equal(json, File.ReadAllText(store.FilePath));
    }

    [Fact]
    public void Optional_null_inbox_and_idempotency_load_as_empty_with_legacy_data()
    {
        using var paths = NewPaths();
        var store = new CollabStateStore(paths);
        WriteDocument(store, """
            {
              "version": 1,
              "tasks": [
                { "task_id": "original-task", "caller": "owner", "target": "worker", "agent": "codex", "goal": "g", "status": "Completed" }
              ],
              "threads": [
                { "thread_id": "original-thread", "initiator": "owner", "participants": ["owner", "worker"], "hops": 1, "max_hops": 6, "status": "agreed", "messages": [] }
              ],
              "seen": { "owner": { "original-task": 1, "original-thread": 2 } },
              "inbox": null,
              "idempotency": null
            }
            """);
        using var ledger = new CollabLedger(store);
        ledger.Restore();
        lock (ledger.Gate)
        {
            Assert.True(ledger.Tasks.ContainsKey("original-task"));
            Assert.True(ledger.Threads.ContainsKey("original-thread"));
            Assert.Equal(2L, ledger.Seen["owner"]["original-thread"]);
            Assert.Empty(ledger.Inbox);
            ledger.Add(new CollabTaskRecord
            {
                TaskId = "ordinary",
                CallerItemId = "owner",
                TargetItemId = "worker",
                TargetAgentId = "codex",
                Title = "ordinary",
                Goal = "ordinary",
                Isolation = CollabIsolationMode.Shared,
                Status = CollabTaskStatus.Completed,
            });
        }
        Assert.True(ledger.Flush());
        var saved = JsonNode.Parse(File.ReadAllText(store.FilePath))!;
        Assert.Equal(2, saved["tasks"]!.AsArray().Count);
        Assert.Single(saved["threads"]!.AsArray());
        Assert.NotNull(saved["seen"]!["owner"]);
    }

    [Fact]
    public void Ties_at_the_maximum_sequence_are_refused_and_a_max_cursor_refuses_appends()
    {
        const long max = long.MaxValue;
        using var tiedPaths = NewPaths();
        var tiedStore = new CollabStateStore(tiedPaths);
        var tied = $$"""
            {
              "version": 1,
              "event_seq": {{max}},
              "tasks": [],
              "threads": [],
              "seen": {},
              "inbox": [
                { "event_id": "a", "seq": {{max}}, "owner": "A", "actor": "W", "kind": "report", "state": "recorded" },
                { "event_id": "b", "seq": {{max}}, "owner": "A", "actor": "W", "kind": "report", "state": "recorded" }
              ]
            }
            """;
        WriteDocument(tiedStore, tied);
        using (var ledger = new CollabLedger(tiedStore))
        {
            ledger.Restore();
            Assert.Empty(ledger.Inbox);
            Assert.False(ledger.Flush());
            ledger.Dispose();
            Assert.Equal(tied, File.ReadAllText(tiedStore.FilePath));
        }

        using var maxPaths = NewPaths();
        var maxStore = new CollabStateStore(maxPaths);
        var single = $$"""
            {
              "version": 1,
              "event_seq": {{max}},
              "tasks": [],
              "threads": [],
              "seen": {},
              "inbox": [
                { "event_id": "only", "seq": {{max}}, "owner": "A", "actor": "W", "kind": "report", "state": "recorded" }
              ]
            }
            """;
        WriteDocument(maxStore, single);
        using var maxLedger = new CollabLedger(maxStore);
        maxLedger.Restore();
        lock (maxLedger.Gate)
        {
            Assert.Equal(max, Assert.Single(maxLedger.ReadEventsAfter("A", max - 1, 1)).Seq);
            Assert.Empty(maxLedger.ReadEventsAfter("A", max, 10));
            Assert.Throws<InvalidOperationException>(() =>
                maxLedger.AppendEvent("A", "W", "report", null, null, null, "recorded", null));
        }
    }

    [Fact]
    public void Task_and_thread_mutations_cannot_wrap_an_exhausted_sequence_or_mutate_partially()
    {
        const long max = long.MaxValue;
        using var paths = NewPaths();
        var store = new CollabStateStore(paths);
        WriteDocument(store, $$"""
            {
              "version": 1,
              "event_seq": {{max - 1}},
              "tasks": [
                {
                  "task_id": "existing-task", "caller": "A", "target": "W", "agent": "codex", "goal": "g",
                  "status": "Completed", "seq": 1
                }
              ],
              "threads": [
                {
                  "thread_id": "existing-thread", "initiator": "A", "participants": ["A", "W"],
                  "status": "agreed", "seq": 2, "messages": []
                }
              ],
              "seen": {},
              "inbox": [
                { "event_id": "old", "seq": {{max - 1}}, "owner": "A", "actor": "W", "tool": "reply", "kind": "report", "state": "delivered" }
              ],
              "idempotency": [
                { "caller": "W", "tool": "reply", "key": "old", "event_id": "old" }
              ]
            }
            """);

        string lastId;
        using (var ledger = new CollabLedger(store))
        {
            ledger.Restore();
            lock (ledger.Gate)
            {
                var last = ledger.AppendEvent(
                    "A", "W", "report", null, null, null, "recorded", "last", "reply", "last-key");
                lastId = last.EventId;
                Assert.Equal(max, last.Seq);
                Assert.Same(last, ledger.AppendEvent(
                    "A", "W", "report", null, null, null, "recorded", "changed", "reply", "last-key"));
                Assert.Throws<InvalidOperationException>(() =>
                    ledger.AppendEvent("A", "W", "report", null, null, null, "recorded", null, "reply", "another"));
                Assert.Throws<InvalidOperationException>(() =>
                    ledger.AppendEvent("A", "W", "report", null, null, null, "recorded", null, "reply", "another"));

                var existingTask = ledger.Tasks["existing-task"];
                var existingThread = ledger.Threads["existing-thread"];
                Assert.Throws<InvalidOperationException>(() => ledger.Add(new CollabTaskRecord
                {
                    TaskId = "ordinary-task",
                    CallerItemId = "A",
                    TargetItemId = "W",
                    TargetAgentId = "codex",
                    Title = "ordinary",
                    Goal = "ordinary",
                    Isolation = CollabIsolationMode.Shared,
                }));
                Assert.Throws<InvalidOperationException>(() => ledger.Add(new CollabThreadRecord
                {
                    ThreadId = "ordinary-thread",
                    Title = "ordinary",
                    InitiatorItemId = "A",
                    ParticipantItemIds = ["A", "Z"],
                }));
                Assert.Throws<InvalidOperationException>(() =>
                    ledger.SetTaskStatus(existingTask, CollabTaskStatus.Running, "late", "late"));
                Assert.Throws<InvalidOperationException>(() =>
                    ledger.SetThreadStatus(existingThread, CollabThreadStatus.Cancelled));
                Assert.Throws<InvalidOperationException>(() => ledger.AppendMessage(existingThread, new CollabMessageRecord
                {
                    MessageId = "m1",
                    ThreadId = existingThread.ThreadId,
                    FromItemId = "A",
                    FromLabel = "A",
                    Round = 1,
                    Text = "late",
                }));
                Assert.Throws<InvalidOperationException>(() => ledger.Touch(existingTask));
                Assert.Throws<InvalidOperationException>(() => ledger.Touch(existingThread));

                Assert.False(ledger.Tasks.ContainsKey("ordinary-task"));
                Assert.False(ledger.Threads.ContainsKey("ordinary-thread"));
                Assert.False(ledger.HasSharedThread("A", "Z"));
                Assert.Equal(CollabTaskStatus.Completed, existingTask.Status);
                Assert.Null(existingTask.LatestActivity);
                Assert.Equal(1L, existingTask.UpdatedSeq);
                Assert.Equal(CollabThreadStatus.Agreed, existingThread.Status);
                Assert.Equal(0L, ledger.GetThreadTurnRevision(existingThread.ThreadId));
                Assert.Empty(existingThread.Messages);
                Assert.Equal(2L, existingThread.UpdatedSeq);
                Assert.Equal(max, ledger.LatestEventSeq);

                Assert.Throws<InvalidOperationException>(() =>
                    ledger.AppendEvent("A", "W", "report", null, null, null, "recorded", null, "reply", "another"));
                Assert.Null(ledger.FindIdempotentEvent("W", "reply", "another"));

                for (var pass = 0; pass < 2; pass++)
                {
                    List<string> page = [];
                    var cursor = 0L;
                    while (ledger.ReadEventsAfter("A", cursor, 1).SingleOrDefault() is { } next)
                    {
                        page.Add(next.EventId);
                        cursor = next.Seq;
                    }
                    Assert.Equal(new[] { "old", lastId }, page);
                    Assert.Equal(max, cursor);
                }
            }
            Assert.True(ledger.Flush());
        }

        var persisted = File.ReadAllText(store.FilePath);
        using var reopened = new CollabLedger(store);
        reopened.Restore();
        lock (reopened.Gate)
        {
            Assert.Equal(max, reopened.LatestEventSeq);
            List<string> page = [];
            var cursor = 0L;
            while (reopened.ReadEventsAfter("A", cursor, 1).SingleOrDefault() is { } next)
            {
                page.Add(next.EventId);
                cursor = next.Seq;
            }
            Assert.Equal(new[] { "old", lastId }, page);
            Assert.Equal(max, cursor);
            Assert.Equal(lastId, reopened.AppendEvent(
                "A", "W", "report", null, null, null, "recorded", "retry", "reply", "last-key").EventId);
            Assert.Null(reopened.FindIdempotentEvent("W", "reply", "another"));
            Assert.Throws<InvalidOperationException>(() =>
                reopened.AppendEvent("A", "W", "report", null, null, null, "recorded", null, "reply", "another"));
        }
        Assert.True(reopened.Flush());
        Assert.Equal(persisted, File.ReadAllText(store.FilePath));
    }

    [Fact]
    public void Restore_at_maximum_sequence_saturates_recovery_and_preserves_high_water_mark()
    {
        const long max = long.MaxValue;
        foreach (var active in new[] { true, false })
        {
            using var paths = NewPaths();
            var store = new CollabStateStore(paths);
            var taskStatus = active ? "Running" : "Completed";
            var threadStatus = active ? "active" : "agreed";
            var original = $$"""
                {
                  "version": 1,
                  "event_seq": {{max}},
                  "tasks": [
                    {
                      "task_id": "task", "caller": "A", "target": "W", "agent": "codex", "goal": "g",
                      "status": "{{taskStatus}}", "seq": {{max}}
                    }
                  ],
                  "threads": [
                    {
                      "thread_id": "thread", "initiator": "A", "participants": ["A", "W"],
                      "status": "{{threadStatus}}", "seq": {{max}}, "messages": []
                    }
                  ],
                  "seen": {},
                  "inbox": [
                    { "event_id": "five", "seq": 5, "owner": "A", "actor": "W", "tool": "reply", "kind": "report", "state": "delivered" }
                  ],
                  "idempotency": [
                    { "caller": "W", "tool": "reply", "key": "old", "event_id": "five" }
                  ]
                }
                """;
            WriteDocument(store, original);

            using (var ledger = new CollabLedger(store))
            {
                ledger.Restore();
                lock (ledger.Gate)
                {
                    Assert.Equal(max, ledger.LatestEventSeq);
                    var task = Assert.Single(ledger.Tasks.Values);
                    var thread = Assert.Single(ledger.Threads.Values);
                    Assert.Equal(max, task.UpdatedSeq);
                    Assert.Equal(max, thread.UpdatedSeq);
                    Assert.Equal(active ? CollabTaskStatus.Cancelled : CollabTaskStatus.Completed, task.Status);
                    Assert.Equal(active ? CollabThreadStatus.Interrupted : CollabThreadStatus.Agreed, thread.Status);
                    Assert.Equal("five", ledger.FindIdempotentEvent("W", "reply", "old")!.EventId);
                    Assert.Equal("five", ledger.AppendEvent(
                        "A", "W", "report", null, null, null, "recorded", "retry", "reply", "old").EventId);
                    Assert.Equal(5L, Assert.Single(ledger.ReadEventsAfter("A", 4, 10)).Seq);
                    Assert.DoesNotContain(ledger.ReadEventsAfter("A", 0, 10), e => e.Kind == "task_interrupted");
                    Assert.Empty(ledger.ReadEventsAfter("A", max, 10));

                    Assert.Throws<InvalidOperationException>(() =>
                        ledger.AppendEvent("A", "W", "report", null, null, null, "recorded", null, "reply", "new"));
                    Assert.Throws<InvalidOperationException>(() =>
                        ledger.SetTaskStatus(task, CollabTaskStatus.Running, "late", "late"));
                    Assert.Throws<InvalidOperationException>(() =>
                        ledger.SetThreadStatus(thread, CollabThreadStatus.Cancelled));
                    Assert.Equal(max, ledger.LatestEventSeq);
                }
                Assert.True(ledger.Flush());
            }

            var afterClose = File.ReadAllText(store.FilePath);
            if (!active)
            {
                Assert.Equal(original, afterClose);
            }
            else
            {
                var saved = JsonNode.Parse(afterClose)!;
                Assert.Equal(max, saved["event_seq"]!.GetValue<long>());
                Assert.Equal(max, saved["tasks"]![0]!["seq"]!.GetValue<long>());
                Assert.Equal("Cancelled", saved["tasks"]![0]!["status"]!.GetValue<string>());
                Assert.Equal(max, saved["threads"]![0]!["seq"]!.GetValue<long>());
                Assert.Equal("interrupted", saved["threads"]![0]!["status"]!.GetValue<string>());
            }

            using var reopened = new CollabLedger(store);
            reopened.Restore();
            lock (reopened.Gate)
            {
                Assert.Equal(max, reopened.LatestEventSeq);
                Assert.Equal("five", reopened.FindIdempotentEvent("W", "reply", "old")!.EventId);
                Assert.Throws<InvalidOperationException>(() =>
                    reopened.AppendEvent("A", "W", "report", null, null, null, "recorded", null, "reply", "new"));
            }
            Assert.True(reopened.Flush());
            Assert.Equal(afterClose, File.ReadAllText(store.FilePath));
        }
    }

    [Fact]
    public void Preoccupied_maximum_sequence_with_two_interrupted_tasks_stays_readable_across_restores()
    {
        const long max = long.MaxValue;
        using var paths = NewPaths();
        var store = new CollabStateStore(paths);
        WriteDocument(store, $$"""
            {
              "version": 1,
              "event_seq": {{max}},
              "tasks": [
                { "task_id": "first", "caller": "A", "target": "W", "agent": "codex", "goal": "g", "status": "Running", "seq": {{max}} },
                { "task_id": "second", "caller": "A", "target": "W", "agent": "codex", "goal": "g", "status": "Running", "seq": {{max}} }
              ],
              "threads": [],
              "seen": {},
              "inbox": [
                { "event_id": "occupied_max", "seq": {{max}}, "owner": "B", "actor": "W", "kind": "report", "state": "delivered", "payload": "{}" }
              ]
            }
            """);

        using (var ledger = new CollabLedger(store))
        {
            ledger.Restore();
            lock (ledger.Gate)
            {
                Assert.False(ledger.IsStorePreserved);
                Assert.Equal(max, ledger.LatestEventSeq);
                Assert.DoesNotContain(ledger.Inbox, e => e.Kind == "task_interrupted");
                Assert.All(ledger.Tasks.Values, task => Assert.Equal(CollabTaskStatus.Cancelled, task.Status));
            }
            Assert.True(ledger.Flush());
        }

        using var reopened = new CollabLedger(store);
        reopened.Restore();
        Assert.False(reopened.IsStorePreserved);
        lock (reopened.Gate)
        {
            Assert.Equal(max, reopened.LatestEventSeq);
            Assert.DoesNotContain(reopened.Inbox, e => e.Kind == "task_interrupted");
            Assert.Equal("occupied_max", Assert.Single(reopened.Inbox).EventId);
        }
    }

    [Fact]
    public void Persisted_tail_exclusion_retires_the_restore_deferred_event_and_keeps_newer_events_readable()
    {
        if (OperatingSystem.IsWindows()) return;
        using var paths = NewPaths();
        var store = new CollabStateStore(paths);
        var events = new JsonArray();
        for (var i = 1; i <= 10; i++)
        {
            events.Add(new JsonObject
            {
                ["event_id"] = $"old_{i}",
                ["seq"] = i,
                ["owner"] = "B",
                ["actor"] = "W",
                ["kind"] = "note",
                ["state"] = "delivered",
            });
        }
        WriteDocument(store, new JsonObject
        {
            ["version"] = 1,
            ["event_seq"] = 10,
            ["tasks"] = new JsonArray(new JsonObject
            {
                ["task_id"] = "task",
                ["caller"] = "A",
                ["target"] = "W",
                ["agent"] = "codex",
                ["goal"] = "g",
                ["status"] = "Running",
                ["seq"] = 10,
            }),
            ["threads"] = new JsonArray(),
            ["seen"] = new JsonObject(),
            ["inbox"] = events,
        }.ToJsonString());

        SetCollabDirectoryWritable(store, writable: false);
        var deferredId = "";
        using (var ledger = new CollabLedger(store))
        {
            try
            {
                ledger.Restore();
                lock (ledger.Gate)
                {
                    deferredId = ledger.Inbox.Single(e => e.Kind == "task_interrupted").EventId;
                    Assert.True(ledger.IsEventPublicationDeferred(deferredId));
                }
            }
            finally
            {
                SetCollabDirectoryWritable(store, writable: true);
            }

            for (var i = 0; i < 500; i++)
            {
                ledger.AppendEvent("A", "W", "note", null, null, null, "delivered", null);
            }
            Assert.True(ledger.Flush());

            lock (ledger.Gate)
            {
                Assert.Null(ledger.FindEvent(deferredId));
                Assert.False(ledger.IsEventPublicationDeferred(deferredId));
                var readable = ledger.ReadEventsAfter("A", 0, 2000);
                Assert.Equal(500, readable.Count);
                Assert.DoesNotContain(readable, e => string.Equals(e.EventId, deferredId, StringComparison.Ordinal));
                Assert.All(readable, e => Assert.True(e.Seq > 11));
            }
        }

        var saved = JsonNode.Parse(File.ReadAllText(store.FilePath))!["inbox"]!.AsArray();
        Assert.Equal(500, saved.Count);
        Assert.DoesNotContain(saved, e => e!["event_id"]!.GetValue<string>() == deferredId);
    }

    [Fact]
    public void Pr257_A_queued_for_idle_terminal_report_does_not_count_as_unconfirmed()
    {
        using var ledger = new CollabLedger(store: null);
        lock (ledger.Gate)
        {
            var thread = new CollabThreadRecord
            {
                ThreadId = "thread",
                Title = "Work",
                InitiatorItemId = "owner",
            };
            thread.ParticipantItemIds.AddRange(["owner", "worker"]);
            ledger.Add(thread);
            ledger.Add(new CollabTaskRecord
            {
                TaskId = "task",
                CallerItemId = "owner",
                TargetItemId = "worker",
                TargetAgentId = "codex",
                Title = "Work",
                Goal = "Work",
                Isolation = CollabIsolationMode.Shared,
                ThreadId = "thread",
                DeliveryId = "dlv_1",
            });
            ledger.AppendEvent(
                "owner",
                "worker",
                "report",
                "thread",
                "task",
                "dlv_1",
                "recorded",
                """{"outcome":"agreed","status":"agreed","message_id":"msg_final","delivery":"queued_for_idle"}""");

            Assert.False(ledger.HasUnconfirmedReportForTask("task"));
        }
    }

    [Fact]
    public void Pr257_Finished_or_manually_cancelled_task_is_not_blocked_by_older_unprojected_report()
    {
        using var ledger = new CollabLedger(store: null);
        lock (ledger.Gate)
        {
            var completedThread = new CollabThreadRecord
            {
                ThreadId = "thread_completed",
                Title = "Completed via newer delivery",
                InitiatorItemId = "owner",
            };
            completedThread.ParticipantItemIds.AddRange(["owner", "worker"]);
            ledger.Add(completedThread);
            ledger.Add(new CollabTaskRecord
            {
                TaskId = "task_completed",
                CallerItemId = "owner",
                TargetItemId = "worker",
                TargetAgentId = "codex",
                Title = "Completed",
                Goal = "Completed",
                Isolation = CollabIsolationMode.Shared,
                ThreadId = "thread_completed",
                DeliveryId = "dlv_2",
                ResultDeliveryId = "dlv_2",
                Outcome = "agreed",
                Status = CollabTaskStatus.Completed,
            });
            ledger.AppendEvent(
                "owner",
                "worker",
                "report",
                "thread_completed",
                "task_completed",
                "dlv_1",
                "recorded",
                """{"outcome":"agreed","status":"agreed","message_id":"msg_old"}""");

            Assert.False(ledger.HasUnconfirmedReportForTask("task_completed"));

            var cancelledThread = new CollabThreadRecord
            {
                ThreadId = "thread_cancelled",
                Title = "Manually cancelled",
                InitiatorItemId = "owner",
            };
            cancelledThread.ParticipantItemIds.AddRange(["owner", "worker"]);
            ledger.Add(cancelledThread);
            ledger.Add(new CollabTaskRecord
            {
                TaskId = "task_cancelled",
                CallerItemId = "owner",
                TargetItemId = "worker",
                TargetAgentId = "codex",
                Title = "Cancelled",
                Goal = "Cancelled",
                Isolation = CollabIsolationMode.Shared,
                ThreadId = "thread_cancelled",
                DeliveryId = "dlv_3",
                Status = CollabTaskStatus.Cancelled,
                LatestActivity = "Cancelled by caller",
            });
            ledger.AppendEvent(
                "owner",
                "worker",
                "report",
                "thread_cancelled",
                "task_cancelled",
                "dlv_3",
                "recorded",
                """{"outcome":"agreed","status":"agreed","message_id":"msg_cancelled"}""");

            Assert.False(ledger.HasUnconfirmedReportForTask("task_cancelled"));
        }
    }

    [Fact]
    public void Pr257_Null_delivery_ids_never_falsely_mark_an_unprojected_report_as_projected()
    {
        using var ledger = new CollabLedger(store: null);
        lock (ledger.Gate)
        {
            var thread = new CollabThreadRecord
            {
                ThreadId = "thread_null_dlv",
                Title = "Null delivery",
                InitiatorItemId = "owner",
            };
            thread.ParticipantItemIds.AddRange(["owner", "worker"]);
            ledger.Add(thread);
            ledger.Add(new CollabTaskRecord
            {
                TaskId = "task_null_dlv",
                CallerItemId = "owner",
                TargetItemId = "worker",
                TargetAgentId = "codex",
                Title = "Null delivery",
                Goal = "Null delivery",
                Isolation = CollabIsolationMode.Shared,
                ThreadId = "thread_null_dlv",
                DeliveryId = null,
                ResultDeliveryId = null,
                Outcome = "agreed",
                Status = CollabTaskStatus.Cancelled,
                LatestActivity = "Interrupted by restart",
            });
            ledger.AppendEvent(
                "owner",
                "worker",
                "report",
                "thread_null_dlv",
                "task_null_dlv",
                deliveryId: null,
                "recorded",
                """{"outcome":"agreed","status":"agreed","message_id":"msg_unprojected"}""");

            Assert.True(ledger.HasUnconfirmedReportForTask("task_null_dlv"));
        }
    }

    [Fact]
    public void Pr257_Human_fan_out_task_interrupted_by_restart_writes_no_orphan_inbox_event()
    {
        using var paths = NewPaths();
        var store = new CollabStateStore(paths);
        var humanOwner = CollabFanOut.HumanOwnerKey("proj-1");
        WriteDocument(store, new JsonObject
        {
            ["version"] = 1,
            ["event_seq"] = 4,
            ["tasks"] = new JsonArray(new JsonObject
            {
                ["task_id"] = "task_fanout",
                ["caller"] = humanOwner,
                ["target"] = "worker",
                ["agent"] = "codex",
                ["title"] = "Fan-out candidate",
                ["goal"] = "Candidate work",
                ["status"] = "Running",
                ["seq"] = 4,
            }),
            ["threads"] = new JsonArray(),
            ["seen"] = new JsonObject(),
        }.ToJsonString());

        using var ledger = new CollabLedger(store);
        ledger.Restore();

        lock (ledger.Gate)
        {
            var task = Assert.Single(ledger.Tasks.Values);
            Assert.Equal(CollabTaskStatus.Cancelled, task.Status);
            Assert.True(ledger.WasInterruptedByRestart(task));
            Assert.Empty(ledger.Inbox);
        }
    }

    [Fact]
    public void Progress_on_the_same_delivery_never_makes_a_later_final_look_projected()
    {
        using var ledger = new CollabLedger(store: null);
        lock (ledger.Gate)
        {
            var thread = new CollabThreadRecord
            {
                ThreadId = "thread",
                Title = "Work",
                InitiatorItemId = "owner",
                Hops = 2,
            };
            thread.ParticipantItemIds.AddRange(["owner", "worker"]);
            ledger.Add(thread);
            var task = new CollabTaskRecord
            {
                TaskId = "task",
                CallerItemId = "owner",
                TargetItemId = "worker",
                TargetAgentId = "codex",
                Title = "Work",
                Goal = "Work",
                Isolation = CollabIsolationMode.Shared,
                ThreadId = "thread",
                DeliveryId = "dlv_1",
            };
            ledger.Add(task);

            task.ResultDeliveryId = "dlv_2";
            task.Outcome = "continue";
            ledger.AppendMessage(thread, new CollabMessageRecord
            {
                MessageId = "msg_progress",
                ThreadId = "thread",
                FromItemId = "worker",
                FromLabel = "Worker",
                Round = 2,
                Text = "Still working",
                Status = "continue",
                Outcome = "continue",
                DeliveryId = "dlv_2",
            });
            ledger.AppendEvent(
                "owner",
                "worker",
                "report",
                "thread",
                "task",
                "dlv_2",
                "recorded",
                """{"outcome":"agreed","status":"agreed","message_id":"msg_final","round":3}""");

            Assert.True(ledger.HasUnconfirmedReportForTask("task"));

            ledger.AppendMessage(thread, new CollabMessageRecord
            {
                MessageId = "msg_final",
                ThreadId = "thread",
                FromItemId = "worker",
                FromLabel = "Worker",
                Round = 3,
                Text = "Done",
                Status = "agreed",
                Outcome = "agreed",
                DeliveryId = "dlv_2",
            });
            Assert.False(ledger.HasUnconfirmedReportForTask("task"));
        }
    }

    [Fact]
    public void A_progress_message_or_a_later_thread_round_never_makes_a_final_look_projected()
    {
        using var ledger = new CollabLedger(store: null);
        lock (ledger.Gate)
        {
            var thread = new CollabThreadRecord
            {
                ThreadId = "thread",
                Title = "Work",
                InitiatorItemId = "owner",
                Hops = 5,
            };
            thread.ParticipantItemIds.AddRange(["owner", "worker"]);
            ledger.Add(thread);
            ledger.Add(new CollabTaskRecord
            {
                TaskId = "task",
                CallerItemId = "owner",
                TargetItemId = "worker",
                TargetAgentId = "codex",
                Title = "Work",
                Goal = "Work",
                Isolation = CollabIsolationMode.Shared,
                ThreadId = "thread",
                DeliveryId = "dlv_1",
            });
            ledger.AppendMessage(thread, new CollabMessageRecord
            {
                MessageId = "msg_progress",
                ThreadId = "thread",
                FromItemId = "worker",
                FromLabel = "Worker",
                Round = 2,
                Text = "Still working",
                Status = "continue",
                Outcome = "continue",
                DeliveryId = "dlv_2",
            });
            ledger.AppendEvent(
                "owner",
                "worker",
                "report",
                "thread",
                "task",
                "dlv_2",
                "recorded",
                """{"outcome":"agreed","status":"agreed","message_id":"msg_final","round":3}""");

            Assert.True(ledger.HasUnconfirmedReportForTask("task"));
        }
    }

    [Fact]
    public void A_payload_with_duplicate_property_names_does_not_break_restore()
    {
        using var paths = NewPaths();
        var store = new CollabStateStore(paths);
        WriteDocument(store, new JsonObject
        {
            ["version"] = 1,
            ["event_seq"] = 5,
            ["tasks"] = new JsonArray(new JsonObject
            {
                ["task_id"] = "task",
                ["caller"] = "owner",
                ["target"] = "worker",
                ["agent"] = "codex",
                ["title"] = "Work",
                ["goal"] = "g",
                ["status"] = "Running",
                ["seq"] = 5,
                ["delivery_id"] = "dlv_1",
            }),
            ["threads"] = new JsonArray(new JsonObject
            {
                ["thread_id"] = "thread",
                ["title"] = "Work",
                ["initiator"] = "owner",
                ["participants"] = new JsonArray("owner", "worker"),
                ["seq"] = 5,
            }),
            ["seen"] = new JsonObject(),
            ["inbox"] = new JsonArray(new JsonObject
            {
                ["event_id"] = "duplicate_payload",
                ["seq"] = 5,
                ["owner"] = "owner",
                ["actor"] = "worker",
                ["kind"] = "report",
                ["state"] = "recorded",
                ["thread_id"] = "thread",
                ["task_id"] = "task",
                ["delivery_id"] = "dlv_1",
                ["payload"] = """{"outcome":"agreed","outcome":"blocked","status":"agreed","message_id":"m1","message_id":"m2"}""",
            }),
        }.ToJsonString());

        using var ledger = new CollabLedger(store);
        ledger.Restore();

        lock (ledger.Gate)
        {
            Assert.False(ledger.IsStorePreserved);
            var task = Assert.Single(ledger.Tasks.Values);
            Assert.Equal(CollabTaskStatus.Cancelled, task.Status);
            Assert.True(ledger.WasInterruptedByRestart(task));
            Assert.Equal("duplicate_payload", Assert.Single(ledger.Inbox).EventId);
        }
    }

    private static void SetCollabDirectoryWritable(CollabStateStore store, bool writable)
    {
        if (OperatingSystem.IsWindows()) return;
        var directory = Path.GetDirectoryName(store.FilePath)!;
        Directory.CreateDirectory(directory);
        File.SetUnixFileMode(
            directory,
            writable
                ? UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                : UnixFileMode.UserRead | UnixFileMode.UserExecute);
    }

    [Fact]
    public void A_legacy_task_missing_goal_still_loads_and_can_write()
    {
        using var paths = NewPaths();
        var store = new CollabStateStore(paths);
        WriteDocument(store, """
            {
              "version": 1,
              "tasks": [
                { "task_id": "legacy", "caller": "owner", "target": "worker", "agent": "codex", "status": "Completed" }
              ],
              "threads": [],
              "seen": {}
            }
            """);
        using var ledger = new CollabLedger(store);
        ledger.Restore();
        lock (ledger.Gate)
        {
            Assert.Equal("", ledger.Tasks["legacy"].Goal);
            ledger.Add(new CollabTaskRecord
            {
                TaskId = "ordinary",
                CallerItemId = "owner",
                TargetItemId = "worker",
                TargetAgentId = "codex",
                Title = "ordinary",
                Goal = "ordinary",
                Isolation = CollabIsolationMode.Shared,
            });
        }
        Assert.True(ledger.Flush());
        Assert.Equal(2, JsonNode.Parse(File.ReadAllText(store.FilePath))!["tasks"]!.AsArray().Count);
    }
}
