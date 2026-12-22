using System.Text.Json;
using Quota.Core;

internal static class UsageBreakdownRegression
{
    public static async Task Run(string home)
    {
        var zone = TimeZoneInfo.CreateCustomTimeZone("UTC+8", TimeSpan.FromHours(8), "UTC+8", "UTC+8");
        var now = new DateTimeOffset(2026, 12, 5, 13, 0, 0, zone.BaseUtcOffset);
        DateTimeOffset At(int hour, int minutes = 0) => new(now.Date.AddHours(hour).AddMinutes(minutes), now.Offset);
        var live = Directory.CreateDirectory(Path.Combine(home, "sessions", "2026", "12", "05"));
        var archive = Directory.CreateDirectory(Path.Combine(home, "archived_sessions"));
        var projectA = Path.Combine(home, "Alpha"); var projectB = Path.Combine(home, "Beta");
        var parent = Guid.NewGuid().ToString(); var worker = Guid.NewGuid().ToString();
        var other = Guid.NewGuid().ToString(); var unknown = Guid.NewGuid().ToString(); var fork = Guid.NewGuid().ToString();
        string Rollout(DirectoryInfo folder, string id) => Path.Combine(folder.FullName, "rollout-" + id + ".jsonl");
        void Write(string path, DateTimeOffset stamp, params string[] lines)
        {
            File.WriteAllLines(path, lines);
            File.SetLastWriteTimeUtc(path, stamp.UtcDateTime);
        }
        string Meta(DateTimeOffset time, string id, string? cwd = null) => Record(time, "session_meta", new { id, cwd });
        string Context(DateTimeOffset time, string model, string cwd) => Record(time, "turn_context", new { model, cwd });
        object Usage(int n) => new { input_tokens = n * 3 / 5, cached_input_tokens = n / 5, output_tokens = n * 2 / 5,
            reasoning_output_tokens = n / 5, total_tokens = n };
        string Count(DateTimeOffset time, int total, int last, string limit = "codex") => Record(time, "event_msg", new
        {
            type = "token_count",
            info = new { total_token_usage = Usage(total), last_token_usage = Usage(last) },
            rate_limits = new { limit_id = limit, primary = new { used_percent = 12.5, window_minutes = 10080 } }
        });
        var activePath = Rollout(live, parent);
        Write(activePath, now,
            Record(At(8), "session_meta", new { id = parent, cwd = projectA, runtime_workspace_roots = new[] { projectA } }),
            Context(At(9), "model-a", Path.Combine(projectA, "src")),
            Count(At(9, 1), 100, 100), Count(At(9, 2), 100, 100),
            Record(At(10), "event_msg", new { type = "task_started" }), Context(At(10), "model-b", projectA),
            Count(At(10, 1), 250, 150), Count(At(11), 300, 50, "premium"));
        Write(Rollout(archive, parent), now.AddMinutes(-1), Meta(At(8), parent, projectA), Count(At(9, 1), 100, 100));
        Write(Rollout(live, worker), now,
            Record(At(9), "session_meta", new { id = worker, cwd = projectA, parent_thread_id = parent, forked_from_id = parent,
                thread_source = "subagent", subagent_history_start_ordinal = 15 }),
            Context(At(9), "model-b", projectA), Count(At(9, 3), 60, 60));
        Write(Rollout(archive, other), now, Meta(At(10), other, projectB), Context(At(10), "model-b", projectB), Count(At(10, 2), 40, 40));
        Write(Rollout(live, unknown), now, Meta(At(11), unknown), Count(At(11, 1), 100, 20), Count(At(12, 2), 120, 20));
        Write(Rollout(live, fork), now,
            Record(At(12), "session_meta", new { id = fork, cwd = projectA, forked_from_id = parent }),
            Count(At(9, 1), 100, 100), Context(At(12), "model-a", projectA), Count(At(12, 1), 125, 25));
        var old = Guid.NewGuid().ToString(); var expired = Guid.NewGuid().ToString();
        Write(Rollout(archive, old), now.AddDays(-12), Meta(At(9).AddDays(-12), old, projectA), Count(At(9, 2).AddDays(-12), 11, 11));
        Write(Rollout(archive, expired), now.AddDays(-31), Meta(At(9).AddDays(-31), expired), Count(At(9, 2).AddDays(-31), 500, 500));
        File.WriteAllText(Path.Combine(home, "session_index.jsonl"), JsonSerializer.Serialize(new { id = parent, thread_name = "Parent task" }) + "\n");
        var quota = new UsageStatistics(new()
        {
            [At(9).DateTime] = new(ShortSeconds: 1800, ShortLoss: 2, WeekSeconds: 1800, WeekLoss: .25),
            [At(10).DateTime] = new(ShortSeconds: 3600, ShortLoss: 3, WeekSeconds: 3600, WeekLoss: 1),
            [At(11).DateTime] = new(ShortSeconds: 3600, ShortLoss: 4),
            [At(12).DateTime] = new(ShortSeconds: 600)
        }, zone);

        var store = new AccountStore(Path.Combine(home, "report-cache"));
        var reader = new CodexUsageRollouts(home, zone, store);
        var data = await reader.ReadAsync(now, default);
        UsageBreakdown Report(UsageGrouping group, int days = 1) => quota.Breakdown(data, now, days, group);
        var tasks = Report(UsageGrouping.Task);
        Check(!data.Partial && data.Titles[parent] == "Parent task" && tasks.Total == new Consumption(new(445, 267, 89, 178), 9, 1.25),
            "log deltas reconcile without duplicate snapshots, repeated counters, unknown first baselines or inherited fork counts");
        Check(tasks.Rows.Single(r => r.Key == parent).Usage == new Consumption(new(360, 216, 72, 144), 2, .25)
            && !tasks.Rows.Any(r => r.Key == worker) && tasks.Rows.Single(r => r.Key == fork).Usage.Tokens.Total == 25,
            "internal work counts toward the parent but ordinary forks stay independent");
        Check(tasks.Rows.Single(r => r.Unattributed).Usage.ShortLoss == 7 && tasks.Rows.Single(r => r.Unattributed).Usage.WeekLoss == 1,
            "mixed, unverified and missing groups leave observed quota loss unattributed");
        var projects = Report(UsageGrouping.Project);
        Check(projects.Rows.Single(r => r.Key == projectA).Usage.Tokens.Total == 385
            && projects.Rows.Single(r => r.Key == projectA).Usage.ShortLoss == 2 && projects.Rows.Any(r => r.Key == ""),
            "project root groups work done in a subdirectory and a missing project remains visible");
        var models = Report(UsageGrouping.Model);
        Check(models.Rows.Single(r => r.Key == "model-b").Usage.Tokens.Total == 300 && models.Rows.Single(r => r.Key == "model-b").Usage.ShortLoss == 3
            && models.Rows.Single(r => r.Key == "model-a").Usage.ShortLoss == null,
            "a model can be the only possible group even when multiple tasks used it in that hour");
        var time = Report(UsageGrouping.Time);
        Check(time.Rows.Length == 24 && time.Rows.Single(r => r.Time?.Hour == 9).Usage == new Consumption(new(160, 96, 32, 64), 2, .25)
            && time.Rows.Single(r => r.Time?.Hour == 12).Usage.ShortLoss == 0 && time.Rows.Single(r => r.Time?.Hour == 8).Usage.ShortLoss == null,
            "local-hour view distinguishes no coverage from observed zero");
        Check(Report(UsageGrouping.Time, 7).Total == tasks.Total && Report(UsageGrouping.Time, 30).Total.Tokens.Total == 456
            && Report(UsageGrouping.Time, 30).Rows.Length == 30, "periods share a common cutoff and use local calendar dates");

        var index = Path.Combine(store.Root, "cache", AccountStore.RolloutCache);
        Check(File.Exists(index) && !File.ReadAllText(index).Contains("Parent task"), "the on-disk index does not store task titles");
        var original = data;
        reader = new CodexUsageRollouts(home, zone, store);
        using (File.Open(activePath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            data = await reader.ReadAsync(now, default);
            Check(!data.Partial && data.Slices.SequenceEqual(original.Slices), "a new reader reuses an unchanged log without opening it");
        }

        using (var writer = new StreamWriter(File.Open(activePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete)))
        {
            var append = Count(At(12, 3), 30, 30); // New token-counter epoch.
            await writer.WriteAsync(append); await writer.FlushAsync();
            Check((await reader.ReadAsync(now, default)).Slices.Sum(row => row.Tokens.Total) == 456, "an unfinished line never enters the report");
            reader = new CodexUsageRollouts(home, zone, store);
            await writer.WriteLineAsync(); await writer.FlushAsync();
            data = await reader.ReadAsync(now, default);
            Check(Report(UsageGrouping.Task).Total.Tokens.Total == 475, "append reads a completed record once, including a confirmed counter restart");
        }
        File.AppendAllText(activePath, Record(now, "response_item", new { text = "PRIVATE_TEXT" + new string('a', 5 * 1024 * 1024) }) +
            "\n" + Count(At(12, 4), 50, 20) + "\n");
        data = await new CodexUsageRollouts(home, zone, store).ReadAsync(now, default);
        Check(!data.Partial && Report(UsageGrouping.Task).Total.Tokens.Total == 495 && !File.ReadAllText(index).Contains("PRIVATE_TEXT"),
            "large responses spanning buffers are skipped; an appended counter still uses the previous baseline after restart");
        File.WriteAllText(index, "{");
        reader = new CodexUsageRollouts(home, zone, store);
        data = await reader.ReadAsync(now, default);
        Check(!data.Partial && Report(UsageGrouping.Task).Total.Tokens.Total == 495, "a corrupt index is rebuilt from complete events");
        File.AppendAllText(activePath, "{\"type\":\"event_msg\",\"payload\":{\"type\":\"token_count\"}\n");
        data = await reader.ReadAsync(now, default);
        Check(data.Partial && Report(UsageGrouping.Task).Rows.Single(r => r.Unattributed).Usage.ShortLoss == 9 &&
            Report(UsageGrouping.Time).Total.ShortLoss == 9, "malformed token data stops attribution but does not erase observed quota");

        Write(activePath, now, Meta(At(8), parent, projectB), Count(At(9), 80, 80),
            Record(now, "response_item", new { text = new string('b', 6 * 1024 * 1024) }));
        data = await new CodexUsageRollouts(home, zone, store).ReadAsync(now, default);
        Check(!data.Partial && Report(UsageGrouping.Task).Total.Tokens.Total == 225, "a larger replacement is not mistaken for a tail append");
        Write(activePath, now, Meta(At(8), parent, projectB), Count(At(9), 20, 20));
        data = await new CodexUsageRollouts(home, zone, store).ReadAsync(now, default);
        Check(!data.Partial && Report(UsageGrouping.Task).Total.Tokens.Total == 165, "truncation drops old hourly sums");
        data = await new CodexUsageRollouts(home, TimeZoneInfo.Utc, store).ReadAsync(now, default);
        Check(data.Slices.Any(s => s.Task == parent && s.Hour.Hour == 1), "changing time zones rebuilds the local hour index");
        data = await new CodexUsageRollouts(home, zone, store).ReadAsync(now.AddDays(31), default);
        Check(data.Slices.Length == 0 && !File.ReadAllText(index).Contains(parent), "expired sessions leave the report and the saved index");
    }

    private static string Record(DateTimeOffset time, string type, object payload) => JsonSerializer.Serialize(new { timestamp = time, type, payload });
    private static void Check(bool ok, string reason) { if (!ok) throw new InvalidOperationException(reason); }
}
