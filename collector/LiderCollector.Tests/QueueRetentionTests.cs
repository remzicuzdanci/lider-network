using LiderCollector.Core;
using Xunit;

namespace LiderCollector.Tests;

/// <summary>Offline queue: retention limits drop the oldest and say so, a damaged file never crash-loops the service, committed items survive a reopen.</summary>
public class QueueRetentionTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "lcq-" + Guid.NewGuid().ToString("N"));
    public QueueRetentionTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); try { Directory.Delete(_dir, true); } catch { } }

    [Fact]
    public void The_item_limit_drops_the_oldest_and_reports_it()
    {
        using var q = new LocalQueue(Path.Combine(_dir, "q.db"));
        for (int i = 0; i < 10; i++) q.Enqueue("inventory", new { n = i });
        var (d, why) = q.EnforceLimits(maxItems: 6, maxBytes: 0, maxAgeSeconds: 0);
        Assert.Equal(4, d); Assert.Equal("items", why); Assert.Equal(6, q.Count());
        Assert.Contains("\"n\":4", q.Peek(1)[0].PayloadJson);                         // 0..3 (the oldest) were dropped
        Assert.Equal((0, null), q.EnforceLimits(6, 0, 0));                           // within limits: nothing happens
        Assert.Equal((0, null), q.EnforceLimits(0, 0, 0));                           // 0 = limit off
    }

    [Fact]
    public void The_size_limit_keeps_the_queue_within_the_byte_budget()
    {
        using var q = new LocalQueue(Path.Combine(_dir, "q.db"));
        string blob = new('x', 10_000);
        for (int i = 0; i < 40; i++) q.Enqueue("inventory", new { i, blob });
        long before = q.SizeBytes(); Assert.True(before > 400_000);
        var (d, why) = q.EnforceLimits(0, 100_000, 0);
        Assert.True(d > 0); Assert.Equal("size", why); Assert.InRange(q.SizeBytes(), 1, 100_000);
    }

    [Fact]
    public void An_unreadable_queue_file_is_moved_aside_and_a_fresh_queue_starts()
    {
        string path = Path.Combine(_dir, "q.db");
        File.WriteAllBytes(path, System.Text.Encoding.ASCII.GetBytes("this is not a sqlite database at all, just garbage bytes " + new string('z', 4000)));
        using var q = new LocalQueue(path);
        Assert.NotNull(q.QuarantinedFile); Assert.True(File.Exists(q.QuarantinedFile!)); Assert.Equal(0, q.Count());
        q.Enqueue("inventory", new { ok = 1 }); Assert.Equal(1, q.Count());            // the new queue works
    }

    [Fact]
    public void Committed_items_survive_a_reopen_and_a_healthy_file_is_not_quarantined()
    {
        string path = Path.Combine(_dir, "q.db");
        using (var q = new LocalQueue(path)) { q.Enqueue("inventory", new { a = 1 }); q.Enqueue("events", new { b = 2 }); }
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        using var again = new LocalQueue(path);
        Assert.Null(again.QuarantinedFile); Assert.Equal(2, again.Count()); Assert.Equal("inventory", again.Peek(1)[0].Endpoint);
    }

    [Fact]
    public void The_health_report_carries_bytes_totals_and_the_last_drop_reason()
    {
        var t = new QueueHealthTracker();
        t.Record(new FlushStats(Delivered: 3, Failed: 0, RateLimited: false, BudgetReached: false));
        t.Record(new FlushStats(0, 1, false, false));
        t.RecordDropped(5, "size");
        var s = t.Snapshot(7, null, bytes: 12345);
        Assert.Equal((3L, 1L, 5L, 12345L, "size"), (s.DeliveredTotal, s.FailedTotal, s.DroppedTotal, s.Bytes, s.LastDropReason));
        var json = System.Text.Json.JsonSerializer.Serialize(QueueHealthTracker.ToPayload(s));
        Assert.Contains("\"dropped_total\":5", json); Assert.Contains("\"last_drop_reason\":\"size\"", json);
        Assert.DoesNotContain("http", json, StringComparison.OrdinalIgnoreCase);       // still no URL or payload content
    }
}
