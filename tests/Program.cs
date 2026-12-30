using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using AuditManager;
using Vintagestory.API.Common;
using Vintagestory.API.Config;

/// <summary>Logger that does nothing, so CaptureLog can be constructed without a server.</summary>
sealed class NullLogger : LoggerBase
{
    protected override void LogImpl(EnumLogType logType, string format, params object[] args) { }
}

/// <summary>Like the mod system: records go through the interaction frame first.</summary>
sealed class FrameLog : IAuditLog
{
    public readonly List<AuditRecord> Records = new();
    public void Record(AuditRecord record)
    {
        if (InteractionFrame.TryHold(record)) return;
        Records.Add(record);
    }
    public void RegisterAction(string code, AuditCategory category, string? langKey = null) { }
    public IReadOnlyCollection<AuditActionInfo> Actions => Array.Empty<AuditActionInfo>();
}

sealed class ListLog : IAuditLog
{
    public readonly List<AuditRecord> Records = new();
    public void Record(AuditRecord record) => Records.Add(record);
    public void RegisterAction(string code, AuditCategory category, string? langKey = null) { }
    public IReadOnlyCollection<AuditActionInfo> Actions => Array.Empty<AuditActionInfo>();
}

static class Program
{
    static int checks;

    static void Check(bool ok, string message)
    {
        if (!ok) throw new Exception("FAIL: " + message);
        Console.WriteLine("PASS: " + message);
        checks++;
    }

    static string TempDb()
    {
        string dir = Path.Combine(Path.GetTempPath(), "auditmanager-tests");
        Directory.CreateDirectory(dir);
        string file = Path.Combine(dir, Guid.NewGuid().ToString("N") + ".db");
        return file;
    }

    static AuditRecord Rec(string action, string? uid, string? name, long ts, int x = 0, int z = 0, string? text = null, string? itemCode = null)
    {
        var r = AuditRecord.Create(action).By(uid, name).WithText(text);
        r.TimestampMs = ts;
        r.At(x, 100, z);
        if (itemCode != null)
        {
            r.Stack(new AuditStackData { Role = AuditStackRole.Taken, Code = itemCode, Quantity = 3, Bytes = new byte[] { 1, 2, 3 } });
        }
        return r;
    }

    static void TestMoveText()
    {
        Check(MoveText.Readable("hotbar 3 -> hotbar 12") == "hotbar 3 -> offhand", "an old offhand row reads as the offhand");
        Check(MoveText.Readable("backpack 12, hotbar 1 -> hotbar 120") == "backpack 12, hotbar 1 -> hotbar 120", "other slots keep their names");
        var now = MoveText.Swap("offhand, hotbar 3 -> hotbar 3, offhand", 2);
        Check(now is [("offhand", "hotbar 3"), ("hotbar 3", "offhand")], "a swap says where each stack went");
        var old = MoveText.Swap(MoveText.Readable("hotbar 3, hotbar 12 -> hotbar 3, hotbar 12"), 2);
        Check(old is [("offhand", "hotbar 3"), ("hotbar 3", "offhand")], "a swap recorded before reads the same");
        var worn = MoveText.Swap("hotbar 1, character 14 -> character 14, hotbar 1", 2);
        Check(worn is [("hotbar 1", "character 14"), ("character 14", "hotbar 1")], "armor swapped by right-click reads as a swap");
        Check(MoveText.Swap("hotbar 3 -> offhand", 1) == null && MoveText.Swap("hotbar 1, hotbar 2 -> backpack 1, backpack 2", 2) == null
            && MoveText.Swap("backpack", 2) == null && MoveText.Swap(null, 2) == null, "other moves aren't swaps");
    }

    static void Main(string[] args)
    {
        if (args.Contains("--perf")) { TestPerformance(); return; }
        int bench = Array.IndexOf(args, "--bench");
        if (bench >= 0 && bench + 1 < args.Length) { Bench(args[bench + 1]); return; }
        int convert = Array.IndexOf(args, "--convert");
        if (convert >= 0 && convert + 1 < args.Length) { ConvertActions(args[convert + 1]); return; }
        int compactArg = Array.IndexOf(args, "--compact");
        if (compactArg >= 0 && compactArg + 1 < args.Length) { CompactReal(args[compactArg + 1]); return; }
        int blobsArg = Array.IndexOf(args, "--blobs");
        if (blobsArg >= 0 && blobsArg + 1 < args.Length) { MoveBlobsReal(args[blobsArg + 1]); return; }
        int trailArg = Array.IndexOf(args, "--trail");
        if (trailArg >= 0 && trailArg + 3 < args.Length) { FollowTests.PrintTrail(args[trailArg + 1], long.Parse(args[trailArg + 2]), int.Parse(args[trailArg + 3])); return; }
        int refresh = Array.IndexOf(args, "--refresh-fingerprints");
        if (refresh >= 0 && refresh + 1 < args.Length) { FollowTests.RefreshFingerprints(args[refresh + 1]); return; }
        int imp = Array.IndexOf(args, "--import");
        if (imp >= 0 && imp + 1 < args.Length) { ImportTests.RunReal(args[imp + 1], TempDb); return; }
        int overlap = Array.IndexOf(args, "--import-overlap");
        if (overlap >= 0 && overlap + 2 < args.Length) { ImportTests.RunOverlap(args[overlap + 1], double.Parse(args[overlap + 2], System.Globalization.CultureInfo.InvariantCulture), TempDb); return; }
        int again = Array.IndexOf(args, "--import-again");
        if (again >= 0 && again + 2 < args.Length) { ImportTests.RunAgain(args[again + 1], args[again + 2]); return; }
        int dups = Array.IndexOf(args, "--import-duplicates");
        if (dups >= 0 && dups + 2 < args.Length) { ImportTests.RunDuplicates(args[dups + 1], int.Parse(args[dups + 2])); return; }
        TestDatabase();
        TestRenamedActions();
        TestCommonItem();
        TestWriter();
        TestPlayerNames();
        TestLogParsing();
        TestTranslatedLogLines();
        TestDiskSpace();
        TestInteractionMerge();
        TestRecordLimits();
        TestMoveText();
        TestDamageTally();
        TestStackAttributes();
        TestStackNames();
        TestTextSearch();
        TestQueryDrivers();
        TestCodeMove();
        TestSharedBytes();
        TestBytesMove();
        TestHourBounds();
        TestLeaders();
        TestManyPlayers();
        TestConfigList();
        TestCompact();
        TestTimeInput();
        TestSetDownBlocks();
        TestGriefing();
        TestCalendar();
        TestRowStacking();
        TestViewHistory();
        ImportTests.Run(Check, TempDb);
        FollowTests.Run(Check, TempDb);
        Console.WriteLine($"All {checks} checks passed.");
    }

    /// <summary>A name many players match: each is walked on its own, in groups (SQLite takes at most 500 in one union).</summary>
    static void TestManyPlayers()
    {
        var db = new AuditDatabase(TempDb());
        db.Initialize();
        long now = 1_700_000_000_000;
        // 650 players called Many..., and one other
        int PlayerOf(int i) => i * 7 % 651;
        using (var w = db.OpenWriter())
        {
            w.Write(Enumerable.Range(1, 4000).Select(i => Rec(AuditActions.BlockBreak, "uid" + PlayerOf(i),
                PlayerOf(i) == 650 ? "Other" : "Many" + PlayerOf(i), now + i * 1000L, x: i % 40, text: i % 9 == 0 ? "hello" : null)).ToList());
        }
        List<long> Expect(System.Func<int, bool> match) => Enumerable.Range(1, 4000).Where(i => PlayerOf(i) != 650 && match(i)).Reverse().Select(i => (long)i).ToList();
        List<long> Ids(AuditQueryRequest q, int limit = 100_000) => db.Query(q, limit, CancellationToken.None).Entries.Select(e => e.Id).ToList();

        Check(Ids(new AuditQueryRequest { Player = "many" }).SequenceEqual(Expect(_ => true)), "a name 650 players match finds all of their entries, newest first");
        var paged = new List<long>();
        long cursor = 0;
        do
        {
            var page = db.Query(new AuditQueryRequest { Player = "many", BeforeId = cursor }, 333, CancellationToken.None);
            paged.AddRange(page.Entries.Select(e => e.Id));
            cursor = page.NextBeforeId;
        } while (cursor != 0);
        Check(paged.SequenceEqual(Expect(_ => true)), "pages of many players skip and repeat nothing");
        Check(Ids(new AuditQueryRequest { Player = "many", AfterId = 1000 }, 50).SequenceEqual(Expect(i => i > 1000).TakeLast(50)), "a page of newer entries of many players");
        Check(Ids(new AuditQueryRequest { Player = "many", FromMs = now + 500_000, ToMs = now + 900_000 }).SequenceEqual(Expect(i => i is >= 500 and <= 900)), "many players in a time window");
        Check(Ids(new AuditQueryRequest { Player = "many", Text = "hello" }).SequenceEqual(Expect(i => i % 9 == 0)), "many players with a text");
        Check(Ids(new AuditQueryRequest { Player = "many", Actions = { AuditActions.BlockBreak } }).SequenceEqual(Expect(_ => true)), "many players with an action");
    }

    /// <summary>The server loads and stores its config on every start.</summary>
    static void TestConfigList()
    {
        var defaults = new AuditConfig().SkipVanillaLinesContaining;
        AuditConfig Restart(string json)
        {
            var c = Newtonsoft.Json.JsonConvert.DeserializeObject<AuditConfig>(json)!;
            c.Migrate();
            return c;
        }
        var config = new AuditConfig();
        config.Migrate();
        for (int i = 0; i < 3; i++) config = Restart(Newtonsoft.Json.JsonConvert.SerializeObject(config));
        Check(config.SkipVanillaLinesContaining.SequenceEqual(defaults), "skipped lines don't pile up over restarts");
        config.SkipVanillaLinesContaining.AddRange(defaults);
        config.SkipVanillaLinesContaining.Add(" custom ");
        config = Restart(Newtonsoft.Json.JsonConvert.SerializeObject(config));
        Check(config.SkipVanillaLinesContaining.SequenceEqual(defaults.Append(" custom ")), "copies from earlier versions are dropped, an admin's own line stays");
        config.SkipVanillaLinesContaining.Remove(defaults[0]);
        Check(!Restart(Newtonsoft.Json.JsonConvert.SerializeObject(config)).SkipVanillaLinesContaining.Contains(defaults[0]), "a default line an admin removed stays removed");
        Check(Restart("{\"ConfigVersion\":6}").SkipVanillaLinesContaining.SequenceEqual(defaults), "a config without the list gets the defaults");
        Check(Restart("{\"SkipVanillaLinesContaining\":null}").SkipVanillaLinesContaining != null, "an empty setting doesn't stop the mod from loading");
    }

    static void TestTextSearch()
    {
        var db = new AuditDatabase(TempDb());
        db.Initialize();
        long now = 1_700_000_000_000;
        List<long> Ids(AuditQueryRequest q, int limit = 100_000) => db.Query(q, limit, CancellationToken.None).Entries.Select(e => e.Id).ToList();
        string TargetOf(int i) => i == 1234 ? "game:unobtainium" : "game:rock-" + (i % 300);
        using (var w = db.OpenWriter())
        {
            var batch = new List<AuditRecord>();
            for (int i = 1; i <= 3000; i++)
            {
                // 300 distinct targets with one rare one, and every 10th entry with a stack name or a text
                var r = Rec(i % 2 == 0 ? AuditActions.BlockBreak : AuditActions.BlockPlace, "uid" + (i % 3), "Player" + (i % 3), now + i).WithTarget(TargetOf(i));
                if (i % 10 == 0) r.Stack(new AuditStackData { Role = AuditStackRole.Taken, Code = "game:book", Quantity = 1, Bytes = new byte[] { 1 }, SearchText = "Diary " + i });
                if (i % 10 == 5) r.WithText("said hello " + i);
                batch.Add(r);
            }
            w.Write(batch);
        }
        var range = Enumerable.Range(1, 3000).ToList();
        var one = db.Query(new AuditQueryRequest { Text = "unobtainium" }, 50, CancellationToken.None).Entries;
        Check(one.Count == 1 && one[0].Id == 1234 && one[0].Target == "game:unobtainium", "a rare target is found and read back from the targets table");
        Check(Ids(new AuditQueryRequest { Text = "rock-7" }).Count == range.Count(i => TargetOf(i).Contains("rock-7")), "a handful of targets: each walked");
        Check(Ids(new AuditQueryRequest { Text = "rock-" }).Count == 2999, "hundreds of targets with few entries: taken as a set");
        Check(Ids(new AuditQueryRequest { Text = "diary 1" }).SequenceEqual(range.Where(i => i % 10 == 0 && ("Diary " + i).StartsWith("Diary 1")).Reverse().Select(i => (long)i)),
            "stack names found newest first");
        Check(Ids(new AuditQueryRequest { Text = "hello 2" }).Count == range.Count(i => i % 10 == 5 && i.ToString().StartsWith("2")), "entry text found");
        Check(Ids(new AuditQueryRequest { Text = "zzz" }).Count == 0, "no match is empty");
        var breaks = Ids(new AuditQueryRequest { Text = "rock-1", Actions = { AuditActions.BlockBreak } });
        Check(breaks.Count == range.Count(i => i % 2 == 0 && TargetOf(i).Contains("rock-1")), "text with actions keeps only those actions");
        Check(Ids(new AuditQueryRequest { Text = "diary", Player = "Player1" }).Count == range.Count(i => i % 10 == 0 && i % 3 == 1), "stack names with a player filter");
        var mixed = Ids(new AuditQueryRequest { Text = "1" });
        Check(mixed.Count == range.Count(i => TargetOf(i).Contains('1') || (i % 10 == 0 && i.ToString().Contains('1')) || (i % 10 == 5 && i.ToString().Contains('1'))),
            "targets, text and names together, each entry once");
        Check(mixed.SequenceEqual(mixed.OrderByDescending(x => x)), "a text page is newest first");

        // Paging through each kind of walk gives every match once, in order
        foreach (string t in new[] { "rock-7", "rock-", "diary", "hello", "1" })
        {
            var all = Ids(new AuditQueryRequest { Text = t });
            var paged = new List<long>();
            long cursor = 0;
            do
            {
                var page = db.Query(new AuditQueryRequest { Text = t, BeforeId = cursor }, 37, CancellationToken.None);
                paged.AddRange(page.Entries.Select(e => e.Id));
                cursor = page.NextBeforeId;
            } while (cursor != 0);
            Check(paged.SequenceEqual(all), $"text '{t}' pages through every match once");
            var newer = db.Query(new AuditQueryRequest { Text = t, AfterId = all[^1] }, 5, CancellationToken.None).Entries.Select(e => e.Id);
            Check(newer.SequenceEqual(all.Where(id => id > all[^1]).TakeLast(5)), $"text '{t}' pages to newer entries");
        }
        var window = Ids(new AuditQueryRequest { Text = "rock-7", FromMs = now + 1000, ToMs = now + 1999 });
        Check(window.Count == range.Count(i => i >= 1000 && i <= 1999 && TargetOf(i).Contains("rock-7")), "text within a time window");
        Check(Ids(new AuditQueryRequest { Text = "diary", ItemCode = "book" }).Count == 300 && Ids(new AuditQueryRequest { Text = "unobtainium", ItemCode = "book" }).Count == 0,
            "text as a filter on the item filter's entries");

        // Past ItemSetRows entries a broad pattern walks the entries instead
        using (var w = db.OpenWriter())
        {
            var batch = new List<AuditRecord>();
            for (int i = 3001; i <= 25_000; i++)
            {
                batch.Add(Rec(i % 2 == 0 ? AuditActions.BlockBreak : AuditActions.BlockPlace, "uid0", "Player0", now + 3000).WithTarget(i % 7 == 0 ? "game:sand" : "game:rock-" + (i % 300)));
            }
            w.Write(batch);
        }
        var broad = Ids(new AuditQueryRequest { Text = "rock-" }, 50);
        Check(broad.SequenceEqual(Enumerable.Range(1, 25_000).Where(i => i > 3000 ? i % 7 != 0 : i != 1234).Reverse().Take(50).Select(i => (long)i)), "a broad pattern pages newest first");
        var broadBreaks = Ids(new AuditQueryRequest { Text = "rock-", Actions = { AuditActions.BlockPlace } }, 50);
        Check(broadBreaks.Count == 50 && broadBreaks.All(id => id % 2 == 1 && (id <= 3000 || id % 7 != 0)), "a broad pattern with actions walks the actions");

        // Retention drops the targets no entry has any more
        using (var w = db.OpenWriter())
        {
            w.DeleteOlderThan(now + 1235);
            w.Write(new[] { Rec(AuditActions.BlockBreak, "uid0", "Player0", now + 5000).WithTarget("game:unobtainium") });
        }
        var back = db.Query(new AuditQueryRequest { Text = "unobtainium" }, 50, CancellationToken.None).Entries;
        Check(back.Count == 1 && back[0].Id == 25_001 && back[0].Target == "game:unobtainium", "a pruned target is stored again when it comes back");

        // A database from before the targets table: its targets are found in place, then after being moved over
        string old = TempDb();
        using (var conn = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=" + old))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"CREATE TABLE entries(id INTEGER PRIMARY KEY, ts INTEGER NOT NULL, action_id INTEGER NOT NULL, actor_id INTEGER,
has_pos INTEGER NOT NULL DEFAULT 0, dim INTEGER NOT NULL DEFAULT 0, x INTEGER NOT NULL DEFAULT 0, y INTEGER NOT NULL DEFAULT 0, z INTEGER NOT NULL DEFAULT 0,
target TEXT, qty INTEGER NOT NULL DEFAULT 0, text TEXT, data TEXT, extra BLOB);
CREATE TABLE actions(id INTEGER PRIMARY KEY, code TEXT NOT NULL UNIQUE);
INSERT INTO actions(id, code) VALUES(1, 'block.break');";
            cmd.ExecuteNonQuery();
            cmd.CommandText = "INSERT INTO entries(id, ts, action_id, target) VALUES($id, $id, 1, $t)";
            var pId = cmd.Parameters.AddWithValue("$id", 0L);
            var pT = cmd.Parameters.AddWithValue("$t", "");
            // Imported ids far below the live ones, as an event_logs import leaves them
            foreach (long id in Enumerable.Range(1, 20).Select(i => (long)i).Concat(Enumerable.Range(1, 20).Select(i => -100_000_000L + i * 1001)))
            {
                pId.Value = id;
                pT.Value = id % 4 == 0 ? "game:chest-east" : "game:log-oak";
                cmd.ExecuteNonQuery();
            }
        }
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        var oldDb = new AuditDatabase(old);
        oldDb.Initialize();
        const int chests = 10;
        using (var w = oldDb.OpenWriter())
        {
            w.Write(new[] { Rec(AuditActions.BlockBreak, "uid0", "Player0", 50).WithTarget("game:chest-west") });
            var unmoved = oldDb.Query(new AuditQueryRequest { Text = "chest" }, 100, CancellationToken.None).Entries;
            Check(unmoved.Count == chests + 1 && unmoved.All(e => e.Target!.StartsWith("game:chest")), "targets not moved yet are still found and shown");
            Check(w.BackfillRowsLeft(AuditBackfill.Targets) > 0, "the target move counts the entries it has left");
            int slices = 0;
            while (w.BackfillTargets(TimeSpan.Zero, chunk: 7))
            {
                slices++;
                Check(oldDb.Query(new AuditQueryRequest { Text = "chest" }, 100, CancellationToken.None).Entries.Count == chests + 1, $"targets found halfway through the move ({slices})");
            }
            Check(slices >= 4 && slices < 10, "the target move works in slices of entries, skipping the gap between imported and live ids");
            Check(!w.BackfillTargets(TimeSpan.Zero), "the target move is done once it has run through");
        }
        var moved = oldDb.Query(new AuditQueryRequest { Text = "chest" }, 100, CancellationToken.None).Entries;
        Check(moved.Count == chests + 1 && moved.All(e => e.Target!.StartsWith("game:chest")), "moved targets are found and shown");
        Check(oldDb.Query(new AuditQueryRequest { Text = "log-oak" }, 100, CancellationToken.None).Entries.Count == 30, "every moved target is found");
        using (var conn = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=" + old + ";Mode=ReadOnly"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM entries WHERE target IS NOT NULL";
            Check(Convert.ToInt64(cmd.ExecuteScalar()) == 0, "no target text is left in the entries");
        }
    }

    static void TestQueryDrivers()
    {
        var db = new AuditDatabase(TempDb());
        db.Initialize();
        long now = 1_700_000_000_000;
        const int n = 25_000;
        // 150 stone codes over 25k stacks: too many codes to walk one by one, too many stacks to sort, so the stacks are walked
        string Code(int i) => "game:stone-" + (i % 150);
        int X(int i) => i % 100;
        int Z(int i) => i / 100;
        using (var w = db.OpenWriter())
        {
            var batch = new List<AuditRecord>();
            for (int i = 1; i <= n; i++)
            {
                var r = Rec(i % 2 == 0 ? AuditActions.BlockBreak : AuditActions.BlockPlace, "uid" + (i % 3), "Player" + (i % 3), now + i, X(i), Z(i)).WithTarget("game:t" + (i % 5));
                if (i % 4 != 0) r.Stack(new AuditStackData { Role = AuditStackRole.Taken, Code = Code(i), Quantity = 1, Bytes = new byte[] { 1 } });
                batch.Add(r);
            }
            w.Write(batch);
        }
        var range = Enumerable.Range(1, n).ToList();
        List<long> Ids(AuditQueryRequest q) => db.Query(q, 100_000, CancellationToken.None).Entries.Select(e => e.Id).ToList();
        List<long> Expect(System.Func<int, bool> match) => range.Where(match).Reverse().Select(i => (long)i).ToList();

        var page = db.Query(new AuditQueryRequest { ItemCode = "stone-" }, 50, CancellationToken.None).Entries.Select(e => e.Id);
        Check(page.SequenceEqual(Expect(i => i % 4 != 0).Take(50)), "a broad item pattern walks the stacks newest first");
        Check(Ids(new AuditQueryRequest { ItemCode = "stone-", Player = "Player2" }).SequenceEqual(Expect(i => i % 4 != 0 && i % 3 == 2)), "a broad item pattern with a player");
        Check(Ids(new AuditQueryRequest { ItemCode = "stone-", Actions = { AuditActions.BlockPlace } }).SequenceEqual(Expect(i => i % 4 != 0 && i % 2 == 1)),
            "a broad item pattern with actions");
        Check(Ids(new AuditQueryRequest { ItemCode = "stone-", Player = "nobody" }).Count == 0 && Ids(new AuditQueryRequest { Player = "nobody" }).Count == 0,
            "a player nobody has matches nothing");

        AuditQueryRequest Area(int x0, int x1, int z0, int z1) => new() { HasArea = true, MinX = x0, MaxX = x1, MinY = 0, MaxY = 300, MinZ = z0, MaxZ = z1 };
        bool InArea(int i) => X(i) >= 5 && X(i) <= 6 && Z(i) >= 10 && Z(i) <= 60;
        Check(Ids(Area(5, 6, 10, 60)).SequenceEqual(Expect(InArea)), "a small area's entries");
        var q = Area(5, 6, 10, 60); q.ItemCode = "stone-1";
        Check(Ids(q).SequenceEqual(Expect(i => InArea(i) && i % 4 != 0 && Code(i).Contains("stone-1"))), "a small area with an item pattern");
        q = Area(5, 6, 10, 60); q.ItemCode = "stone-"; q.Actions.Add(AuditActions.BlockBreak); q.Text = "t1";
        Check(Ids(q).SequenceEqual(Expect(i => InArea(i) && i % 4 != 0 && i % 2 == 0 && i % 5 == 1)), "a small area with an item, actions and text");
        q = Area(5, 6, 10, 60); q.ItemCode = "zzz";
        Check(Ids(q).Count == 0 && Ids(Area(500, 600, 500, 600)).Count == 0, "an empty area or an item never stored match nothing");
        var paged = new List<long>();
        long cursor = 0;
        do
        {
            var a = Area(5, 6, 10, 60); a.ItemCode = "stone-"; a.BeforeId = cursor;
            var r = db.Query(a, 7, CancellationToken.None);
            paged.AddRange(r.Entries.Select(e => e.Id));
            cursor = r.NextBeforeId;
        } while (cursor != 0);
        Check(paged.SequenceEqual(Expect(i => InArea(i) && i % 4 != 0)), "a small area pages through every match once");
        q = Area(0, 99, 0, 300); q.ItemCode = "stone-7";
        Check(Ids(q).SequenceEqual(Expect(i => i % 4 != 0 && Code(i).Contains("stone-7"))), "an area too big to sort leaves the item filter to drive");
    }

    static T Scalar<T>(string file, string sql)
    {
        using var conn = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=" + file + ";Mode=ReadOnly;Pooling=False");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return (T)cmd.ExecuteScalar()!;
    }

    static byte[] RandomBytes(int seed, int length)
    {
        var bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }

    static AuditRecord WithBytes(long ts, params byte[][] stacks)
    {
        var r = Rec(AuditActions.InventoryTake, "uid", "Bob", ts);
        foreach (var bytes in stacks) r.Stack(new AuditStackData { Role = AuditStackRole.Taken, Code = "game:book", Quantity = 1, Bytes = bytes });
        return r;
    }

    /// <summary>Equal stack bytes are stored once, compressed, read back exactly, and deleted with the last stack that has them.</summary>
    static void TestSharedBytes()
    {
        byte[] book = System.Text.Encoding.UTF8.GetBytes(string.Concat(Enumerable.Range(0, 2000).Select(i => "page " + i % 50 + " of a long story. ")));
        foreach (var (name, bytes) in new[] { ("text", book), ("bytes that don't compress", RandomBytes(1, 5000)), ("zeros", new byte[300_000]), ("one byte", new byte[] { 7 }) })
        {
            Check(StackBlobs.Unpack(StackBlobs.Pack(bytes)).SequenceEqual(bytes), $"packed bytes come back exactly: {name}");
        }
        Check(StackBlobs.Pack(book).Length < book.Length / 10 && StackBlobs.Pack(RandomBytes(1, 5000)).Length == 5001, "packing compresses, and never adds more than a byte");

        var db = new AuditDatabase(TempDb());
        db.Initialize();
        byte[] noise = RandomBytes(2, 500), small = RandomBytes(3, StackBlobs.MinSharedBytes - 1), edge = RandomBytes(4, StackBlobs.MinSharedBytes);
        long Blobs() => Scalar<long>(db.FilePath, "SELECT COUNT(*) FROM blobs");
        byte[] Load(long id, int idx) => db.LoadStack(id, idx)!.Bytes;
        using var w = db.OpenWriter();
        w.Write(new[] { WithBytes(1000, book, noise), WithBytes(1000, book, small, Array.Empty<byte>()) });
        w.Write(new[] { WithBytes(5000, book, edge) });
        Check(Blobs() == 3, "the same bytes are stored once, within a batch and across batches");
        Check(Scalar<long>(db.FilePath, "SELECT COUNT(*) FROM stacks WHERE blob_id IS NULL") == 2, "short bytes and none at all stay on the stack");
        void CheckReads(string when)
        {
            Check(Load(3, 0).SequenceEqual(book) && Load(3, 1).SequenceEqual(edge), "a stack loads with its exact bytes, " + when);
            var entry = db.Query(new AuditQueryRequest(), 10, CancellationToken.None).Entries.Single(e => e.Id == 3);
            Check(entry.Stacks[0].Bytes.SequenceEqual(book) && entry.Stacks[1].Bytes.SequenceEqual(edge), "the browser gets the exact bytes, " + when);
        }
        CheckReads("before retention");
        Check(Load(1, 1).SequenceEqual(noise) && Load(2, 1).SequenceEqual(small) && Load(2, 2).Length == 0, "bytes of every kind load exactly");

        // Other bytes under the same hash (as good as impossible, but it must never mix up two items)
        using (var conn = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=" + db.FilePath + ";Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "INSERT INTO blobs(hash, bytes) VALUES($h, $b)";
            cmd.Parameters.AddWithValue("$h", StackBlobs.HashOf(RandomBytes(5, 100)));
            cmd.Parameters.AddWithValue("$b", StackBlobs.Pack(RandomBytes(6, 100)));
            cmd.ExecuteNonQuery();
        }
        w.Write(new[] { WithBytes(5000, RandomBytes(5, 100)) });
        Check(Load(4, 0).SequenceEqual(RandomBytes(5, 100)), "different bytes with the same hash are kept apart");

        Check(w.DeleteOlderThan(3000) == 2, "retention deletes the old entries");
        CheckReads("after retention deleted others with the same bytes");
        Check(Scalar<long>(db.FilePath, "SELECT COUNT(*) FROM blobs WHERE hash = " + StackBlobs.HashOf(noise)) == 0, "retention deletes the bytes no stack has any more");
        w.Write(new[] { WithBytes(6000, noise) });
        Check(Load(5, 0).SequenceEqual(noise), "deleted bytes logged again are stored again");
        w.DeleteOlderThan(10_000, chunk: 1);
        Check(Scalar<long>(db.FilePath, "SELECT COUNT(*) FROM blobs b WHERE EXISTS (SELECT 1 FROM stacks WHERE blob_id = b.id)") == 0 && Blobs() == 1,
            "deleting every entry, one per chunk, leaves only the bytes that never had a stack");
    }

    /// <summary>A database from before the shared bytes: its stacks' bytes are moved in slices, and read the same all along.</summary>
    static void TestBytesMove()
    {
        string old = TempDb();
        const int n = 3000;
        long Id(int i) => i <= 1000 ? -100_000_000L + i * 1001 : i;
        // Every third is short, the others are 40 different ones
        byte[] Bytes(int i) => i % 3 == 0 ? RandomBytes(i % 5, 13) : RandomBytes(i % 40, 40 + i % 40 * 60);
        using (var conn = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=" + old + ";Pooling=False"))
        {
            conn.Open();
            AuditDatabase.Exec(conn, @"CREATE TABLE entries(id INTEGER PRIMARY KEY, ts INTEGER NOT NULL, action_id INTEGER NOT NULL, actor_id INTEGER,
has_pos INTEGER NOT NULL DEFAULT 0, dim INTEGER NOT NULL DEFAULT 0, x INTEGER NOT NULL DEFAULT 0, y INTEGER NOT NULL DEFAULT 0, z INTEGER NOT NULL DEFAULT 0,
target TEXT, qty INTEGER NOT NULL DEFAULT 0, text TEXT, data TEXT, extra BLOB);
CREATE TABLE stacks(entry_id INTEGER NOT NULL, idx INTEGER NOT NULL, role INTEGER NOT NULL, class INTEGER NOT NULL, code TEXT NOT NULL,
qty INTEGER NOT NULL, blob BLOB NOT NULL, PRIMARY KEY(entry_id, idx)) WITHOUT ROWID;
CREATE TABLE actions(id INTEGER PRIMARY KEY, code TEXT NOT NULL UNIQUE);
INSERT INTO actions(id, code) VALUES(1, 'block.break');");
            using var tx = conn.BeginTransaction();
            using var ins = conn.CreateCommand();
            ins.Transaction = tx;
            ins.CommandText = "INSERT INTO entries(id, ts, action_id) VALUES($id, $ts, 1); INSERT INTO stacks VALUES($id, 0, 0, 1, 'game:book', 1, $b)";
            var pId = ins.Parameters.AddWithValue("$id", 0L);
            var pTs = ins.Parameters.AddWithValue("$ts", 0L);
            var pB = ins.Parameters.AddWithValue("$b", Array.Empty<byte>());
            for (int i = 1; i <= n; i++)
            {
                pId.Value = Id(i);
                pTs.Value = (long)i;
                pB.Value = Bytes(i);
                ins.ExecuteNonQuery();
            }
            tx.Commit();
        }
        var db = new AuditDatabase(old);
        db.Initialize();
        void CheckBytes(string when)
        {
            var got = db.Query(new AuditQueryRequest(), 100_000, CancellationToken.None).Entries.Where(e => e.Id <= n).ToDictionary(e => e.Id, e => e.Stacks.Single().Bytes);
            Check(got.Count == n && Enumerable.Range(1, n).All(i => got[Id(i)].SequenceEqual(Bytes(i))), $"every stack has its exact bytes, {when}");
        }
        CheckBytes("before the move");
        using (var w = db.OpenWriter())
        {
            while (w.BackfillCodes(TimeSpan.FromSeconds(10))) { }
            long left = w.BackfillRowsLeft(AuditBackfill.Blobs);
            Check(left == n, $"the bytes move counts the stacks it has to go through (got {left})");
            int slices = 0;
            while (w.BackfillBlobs(TimeSpan.Zero, chunk: 500))
            {
                if (++slices != 2) continue;
                CheckBytes("halfway through the move");
                // Written meanwhile, with bytes that were moved, and bytes that weren't yet
                w.Write(new[] { WithBytes(n + 1, Bytes(1), Bytes(n - 1)) });
            }
            Check(slices == 5, $"the move works in slices, skipping the gap between imported and live ids (got {slices})");
            Check(!w.BackfillBlobs(TimeSpan.Zero) && w.BackfillRowsLeft(AuditBackfill.Blobs) == 0, "the move is done once it has run through");
            CheckBytes("after the move");
            int distinct = Enumerable.Range(1, n).Where(i => i % 3 != 0).Select(i => i % 40).Distinct().Count();
            Check(Scalar<long>(old, "SELECT COUNT(*) FROM blobs") == distinct, "moved and new stacks share their bytes");
            Check(Scalar<long>(old, "SELECT COUNT(*) FROM stacks WHERE length(blob) >= 32") == 0, "no long bytes are left on the stacks");
            w.Compact();
        }
        CheckBytes("after compacting");
    }

    /// <summary>--blobs &lt;db&gt;: moves the stack bytes of a copy of a real database, times it, and checks that every stack reads the same.</summary>
    static void MoveBlobsReal(string file)
    {
        var db = new AuditDatabase(file);
        db.Initialize();
        (long Count, string Digest) Digest()
        {
            using var conn = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=" + file + ";Mode=ReadOnly;Pooling=False");
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"SELECT s.entry_id, s.idx, {StackBlobs.Columns} FROM stacks s ORDER BY s.entry_id, s.idx";
            using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
            using var reader = cmd.ExecuteReader();
            long count = 0;
            while (reader.Read())
            {
                byte[] bytes = StackBlobs.Read(reader, 2);
                hash.AppendData(BitConverter.GetBytes(reader.GetInt64(0)));
                hash.AppendData(BitConverter.GetBytes(reader.GetInt32(1)));
                hash.AppendData(BitConverter.GetBytes(bytes.Length));
                hash.AppendData(bytes);
                count++;
            }
            return (count, Convert.ToHexString(hash.GetHashAndReset()));
        }
        var before = Digest();
        long sizeBefore = new FileInfo(file).Length;
        using (var w = db.OpenWriter())
        {
            while (w.BackfillHours(TimeSpan.FromSeconds(10)) || w.BackfillTargets(TimeSpan.FromSeconds(10)) || w.BackfillCodes(TimeSpan.FromSeconds(10))) { }
            var total = Stopwatch.StartNew();
            long worst = 0;
            int slices = 0;
            bool more;
            do
            {
                var sw = Stopwatch.StartNew();
                more = w.BackfillBlobs(TimeSpan.FromMilliseconds(200));
                worst = Math.Max(worst, sw.ElapsedMilliseconds);
                slices++;
            }
            while (more);
            Console.WriteLine($"bytes move: {total.Elapsed.TotalSeconds:0} s in {slices} slices, the longest {worst} ms");
            total.Restart();
            w.Compact();
            Console.WriteLine($"compact: {total.Elapsed.TotalSeconds:0} s; {sizeBefore / 1048576} -> {new FileInfo(file).Length / 1048576} MB");
        }
        var after = Digest();
        Console.WriteLine($"{before.Count} stacks before, {after.Count} after: {(before == after ? "every one reads the same" : "THEY DIFFER")}; integrity: {Scalar<string>(file, "PRAGMA integrity_check")}");
    }

    static void TestCodeMove()
    {
        // A new database never has the index on the code text
        var fresh = new AuditDatabase(TempDb());
        fresh.Initialize();
        using (var w = fresh.OpenWriter()) w.Write(new[] { Rec(AuditActions.InventoryTake, "uid", "Bob", 1, itemCode: "game:axe") });
        using (var conn = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=" + fresh.FilePath + ";Mode=ReadOnly"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT (SELECT COUNT(*) FROM sqlite_master WHERE name = 'ix_stacks_code'), (SELECT code FROM stacks), (SELECT COUNT(*) FROM codes)";
            using var r = cmd.ExecuteReader();
            r.Read();
            Check(r.GetInt64(0) == 0 && r.GetString(1) == "" && r.GetInt64(2) == 1, "a new database stores each code once and has no code text index");
        }
        Check(fresh.Query(new AuditQueryRequest { ItemCode = "axe" }, 10, CancellationToken.None).Entries.Single().Stacks.Single().Code == "game:axe",
            "a stack's code is read back from the codes table");

        // A database from before the codes table: 2400 entries, 120 codes, imported ids far below the live ones
        string old = TempDb();
        const int n = 2400;
        long Id(int i) => i <= 1200 ? -100_000_000L + i * 1001 : i;
        string Code(int i) => "game:ore-" + (i % 120);
        using (var conn = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=" + old))
        {
            conn.Open();
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = @"CREATE TABLE entries(id INTEGER PRIMARY KEY, ts INTEGER NOT NULL, action_id INTEGER NOT NULL, actor_id INTEGER,
has_pos INTEGER NOT NULL DEFAULT 0, dim INTEGER NOT NULL DEFAULT 0, x INTEGER NOT NULL DEFAULT 0, y INTEGER NOT NULL DEFAULT 0, z INTEGER NOT NULL DEFAULT 0,
target TEXT, qty INTEGER NOT NULL DEFAULT 0, text TEXT, data TEXT, extra BLOB);
CREATE TABLE stacks(entry_id INTEGER NOT NULL, idx INTEGER NOT NULL, role INTEGER NOT NULL, class INTEGER NOT NULL, code TEXT NOT NULL,
qty INTEGER NOT NULL, blob BLOB NOT NULL, PRIMARY KEY(entry_id, idx)) WITHOUT ROWID;
CREATE INDEX ix_stacks_code ON stacks(code);
CREATE TABLE actions(id INTEGER PRIMARY KEY, code TEXT NOT NULL UNIQUE);
INSERT INTO actions(id, code) VALUES(1, 'block.break'), (2, 'block.place');";
                cmd.ExecuteNonQuery();
            }
            using var tx = conn.BeginTransaction();
            using var ins = conn.CreateCommand();
            ins.Transaction = tx;
            ins.CommandText = "INSERT INTO entries(id, ts, action_id, has_pos, x, y, z) VALUES($id, $id, $a, 1, $x, 100, 0); INSERT INTO stacks VALUES($id, 0, 0, 1, $code, 1, x'01')";
            var pId = ins.Parameters.AddWithValue("$id", 0L);
            var pA = ins.Parameters.AddWithValue("$a", 1);
            var pX = ins.Parameters.AddWithValue("$x", 0);
            var pCode = ins.Parameters.AddWithValue("$code", "");
            for (int i = 1; i <= n; i++)
            {
                pId.Value = Id(i);
                pA.Value = i % 2 == 0 ? 1 : 2;
                pX.Value = i % 10;
                pCode.Value = Code(i);
                ins.ExecuteNonQuery();
            }
            tx.Commit();
        }
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        var db = new AuditDatabase(old);
        db.Initialize();
        var range = Enumerable.Range(1, n).ToList();
        List<long> Expect(System.Func<int, bool> match) => range.Where(match).Select(Id).OrderByDescending(x => x).ToList();
        bool Same(AuditQueryRequest q, List<long> expected)
        {
            var got = db.Query(q, 100_000, CancellationToken.None).Entries;
            return got.Select(e => e.Id).SequenceEqual(expected) && got.All(e => e.Stacks.All(s => s.Code.StartsWith("game:")));
        }
        var cases = new List<(string Name, System.Func<AuditQueryRequest> Query, List<long> Expected)>
        {
            ("a few codes, walked", () => new AuditQueryRequest { ItemCode = "ore-7" }, Expect(i => Code(i).StartsWith("game:ore-7"))),
            ("an exact code", () => new AuditQueryRequest { ItemCodes = { "game:ore-5" } }, Expect(i => Code(i) == "game:ore-5")),
            ("120 codes, sorted as a set", () => new AuditQueryRequest { ItemCode = "ore-" }, Expect(_ => true)),
            ("a code with actions", () => new AuditQueryRequest { ItemCode = "ore-1", Actions = { AuditActions.BlockBreak } }, Expect(i => i % 2 == 0 && Code(i).StartsWith("game:ore-1"))),
            ("a small area with codes", () => new AuditQueryRequest { ItemCode = "ore-3", HasArea = true, MinX = 2, MaxX = 3, MinY = 0, MaxY = 200, MinZ = 0, MaxZ = 0 },
                Expect(i => i % 10 is 2 or 3 && Code(i).StartsWith("game:ore-3"))),
        };
        void CheckAll(string when)
        {
            foreach (var (name, query, expected) in cases) Check(Same(query(), expected), $"item filter, {name}, {when}");
        }
        CheckAll("before the code move");
        var (_, listed) = db.LoggedStackCodes(0);
        Check(listed.Count == 120, "the item picker lists the codes not moved yet");
        using (var w = db.OpenWriter())
        {
            long left = w.BackfillRowsLeft(AuditBackfill.Codes);
            Check(left > 0, $"the code move counts the stacks it has to move (got {left})");
            int slices = 0;
            while (w.BackfillCodes(TimeSpan.Zero, chunk: 500))
            {
                slices++;
                if (slices == 2) CheckAll("halfway through the code move");
            }
            Check(slices == 4, "the code move works in slices of entries, skipping the gap between imported and live ids");
            Check(!w.BackfillCodes(TimeSpan.Zero), "the code move is done once it has run through");
            Check(w.BackfillRows >= left && w.BackfillRows < left + 1000, $"the code move's progress reaches its count ({w.BackfillRows} of {left})");
            Check(w.BackfillRowsLeft(AuditBackfill.Codes) == 0, "nothing is left to count once the code move is done");
        }
        CheckAll("after the code move");
        Check(db.LoadStack(Id(7), 0)?.Code == Code(7), "a moved stack loads with its code");
        using (var conn = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=" + old + ";Mode=ReadOnly"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT (SELECT COUNT(*) FROM sqlite_master WHERE name = 'ix_stacks_code'), (SELECT COUNT(*) FROM stacks WHERE code <> '' OR code_id IS NULL), (SELECT COUNT(*) FROM codes)";
            using var r = cmd.ExecuteReader();
            r.Read();
            Check(r.GetInt64(0) == 0 && r.GetInt64(1) == 0 && r.GetInt64(2) == 120, "every stack has its code's id, and the code text index is gone");
        }
        // Started again after the move: the item picker reads the codes table alone
        var again = new AuditDatabase(old);
        again.Initialize();
        Check(again.LoggedStackCodes(0).Codes.Count == 120, "the item picker lists the moved codes");
        Check(again.Query(new AuditQueryRequest { ItemCode = "zzz" }, 10, CancellationToken.None).Entries.Count == 0, "a code never stored matches nothing after the move");
    }

    static void TestHourBounds()
    {
        const long hour = 3_600_000;
        long t0 = 1_700_000_000_000 / hour * hour;
        var db = new AuditDatabase(TempDb());
        db.Initialize();
        var rnd = new Random(7);
        var all = new List<(long Id, long Ts, bool Break)>();
        using (var w = db.OpenWriter())
        {
            // Live entries over 50 hours, with an empty stretch in the middle
            var batch = new List<AuditRecord>();
            for (int i = 0; i < 3000; i++)
            {
                long ts = t0 + (long)(i / 3000.0 * 50 * hour);
                if (ts >= t0 + 20 * hour && ts < t0 + 30 * hour) continue;
                bool brk = rnd.Next(2) == 0;
                batch.Add(Rec(brk ? AuditActions.BlockBreak : AuditActions.BlockPlace, "uid", "Bob", ts));
            }
            w.Write(batch);
            var page = db.Query(new AuditQueryRequest(), 100_000, CancellationToken.None).Entries;
            all.AddRange(page.Select(e => (e.Id, e.TimestampMs, e.Action == AuditActions.BlockBreak)));
            // Imported entries: low ids with timestamps all over the same hours, so ids don't follow time
            var imported = new List<(long, AuditRecord)>();
            for (int i = 0; i < 500; i++)
            {
                long ts = t0 + rnd.NextInt64(50 * hour);
                bool brk = rnd.Next(2) == 0;
                long id = -1_000_000 + i * 7;
                imported.Add((id, Rec(brk ? AuditActions.BlockBreak : AuditActions.BlockPlace, "uid", "Bob", ts)));
                all.Add((id, ts, brk));
            }
            w.WriteImported(imported, "test_import", "1");
        }
        var windows = new List<(long From, long To)> { (0, t0 + 10 * hour), (t0 + 10 * hour, 0), (t0 + 3 * hour + 100, t0 + 3 * hour + 900_000),
            (t0 + 19 * hour + 5, t0 + 31 * hour - 5), (t0 + 22 * hour, t0 + 28 * hour), (t0 - 100 * hour, t0 - 50 * hour), (t0 + 49 * hour, t0 + 60 * hour) };
        for (int i = 0; i < 25; i++)
        {
            long a = t0 + rnd.NextInt64(52 * hour), b = t0 + rnd.NextInt64(52 * hour);
            windows.Add((Math.Min(a, b), Math.Max(a, b)));
        }
        bool AllMatch(AuditDatabase d)
        {
            foreach (var (from, to) in windows)
            {
                foreach (bool breaks in new[] { false, true })
                {
                    var q = new AuditQueryRequest { FromMs = from, ToMs = to };
                    if (breaks) q.Actions.Add(AuditActions.BlockBreak);
                    var got = d.Query(q, 100_000, CancellationToken.None).Entries.Select(e => e.Id);
                    var want = all.Where(e => (from == 0 || e.Ts >= from) && (to == 0 || e.Ts <= to) && (!breaks || e.Break)).Select(e => e.Id).OrderByDescending(x => x);
                    if (!got.SequenceEqual(want)) { Console.WriteLine($"      window {from - t0}..{to - t0} breaks={breaks}: {got.Count()} rows, expected {want.Count()}"); return false; }
                }
            }
            return true;
        }
        Check(AllMatch(db), "time windows bounded by the hours table give exactly their entries");
        var paged = new List<long>();
        long cursor = 0;
        do
        {
            var r = db.Query(new AuditQueryRequest { FromMs = t0 + 5 * hour + 1234, ToMs = t0 + 40 * hour, BeforeId = cursor }, 37, CancellationToken.None);
            paged.AddRange(r.Entries.Select(e => e.Id));
            cursor = r.NextBeforeId;
        } while (cursor != 0);
        Check(paged.SequenceEqual(all.Where(e => e.Ts >= t0 + 5 * hour + 1234 && e.Ts <= t0 + 40 * hour).Select(e => e.Id).OrderByDescending(x => x)), "a time window pages through every entry once");

        // A database from before the hours table: windows are measured on the ts index until the backfill is done
        using (var conn = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=" + db.FilePath))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DROP TABLE hours; DELETE FROM meta WHERE key LIKE 'hours_%';";
            cmd.ExecuteNonQuery();
        }
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        var old = new AuditDatabase(db.FilePath);
        old.Initialize();
        Check(AllMatch(old), "time windows are right before the hours backfill");
        using (var w = old.OpenWriter())
        {
            int slices = 0;
            bool halfway = true;
            while (w.BackfillHours(TimeSpan.Zero, hoursPerChunk: 4))
            {
                slices++;
                if (slices == 3) halfway = AllMatch(old);
            }
            Check(halfway, "time windows are right halfway through the hours backfill");
            Check(slices >= 8 && slices <= 13, $"the hours backfill works in chunks, skipping the empty hours ({slices})");
            Check(!w.BackfillHours(TimeSpan.Zero), "the hours backfill is done once it has run through");
        }
        Check(AllMatch(old), "time windows are right after the hours backfill");

        // Retention: the hours before the cutoff go with their entries, and the windows stay right
        long cutoff = t0 + 12 * hour + 1000;
        using (var w = old.OpenWriter()) w.DeleteOlderThan(cutoff);
        all.RemoveAll(e => e.Ts < cutoff);
        Check(AllMatch(old), "time windows are right after retention");
        using (var conn = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=" + db.FilePath + ";Mode=ReadOnly"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT MIN(hour) FROM hours";
            Check(Convert.ToInt64(cmd.ExecuteScalar()) == cutoff / hour, "retention drops the hours before the cutoff");
        }
    }

    static void TestLeaders()
    {
        var db = new AuditDatabase(TempDb());
        db.Initialize();
        long now = 1_700_000_000_000;
        const int n = 30_000;
        // Every entry has one of 150 stone codes (broad), every 3rd firewood (one code); kills are rare, breaks common
        bool Kill(int i) => i % 300 == 0;
        bool Firewood(int i) => i % 3 == 0;
        string Target(int i) => i % 500 == 7 ? "game:rareblock" : "game:t" + (i % 1000);
        using (var w = db.OpenWriter())
        {
            var batch = new List<AuditRecord>();
            for (int i = 1; i <= n; i++)
            {
                var r = Rec(Kill(i) ? AuditActions.EntityKill : AuditActions.BlockBreak, "uid", "Bob", now + i).WithTarget(Target(i));
                r.Stack(new AuditStackData { Role = AuditStackRole.Taken, Code = "game:stone-" + (i % 150), Quantity = 1, Bytes = new byte[] { 1 } });
                if (Firewood(i)) r.Stack(new AuditStackData { Role = AuditStackRole.Taken, Code = "game:firewood", Quantity = 1, Bytes = new byte[] { 2 } });
                batch.Add(r);
            }
            w.Write(batch);
        }
        var range = Enumerable.Range(1, n).ToList();
        List<long> Expect(System.Func<int, bool> match) => range.Where(match).Reverse().Select(i => (long)i).ToList();
        List<long> Ids(AuditQueryRequest q) => db.Query(q, 100_000, CancellationToken.None).Entries.Select(e => e.Id).ToList();
        AuditQueryRequest Q(string item, string? action = null, string? text = null)
        {
            var q = new AuditQueryRequest { ItemCode = item, Text = text };
            if (action != null) q.Actions.Add(action);
            return q;
        }
        Check(Ids(Q("stone", AuditActions.EntityKill)).SequenceEqual(Expect(Kill)), "a broad item with a rare action: the action leads");
        Check(Ids(Q("firewood", AuditActions.EntityKill)).SequenceEqual(Expect(i => Kill(i) && Firewood(i))), "a narrow item with a rarer action: the action leads");
        Check(Ids(Q("stone", AuditActions.BlockBreak)).SequenceEqual(Expect(i => !Kill(i))), "a broad item with a common action: the stacks are walked");
        Check(Ids(Q("firewood", AuditActions.BlockBreak)).SequenceEqual(Expect(i => !Kill(i) && Firewood(i))), "a narrow item with a common action: its stacks are walked");
        Check(Ids(Q("stone", text: "rareblock")).SequenceEqual(Expect(i => Target(i) == "game:rareblock")), "a broad item with a narrow text: the text leads");
        Check(Ids(Q("firewood", text: "game:t1")).SequenceEqual(Expect(i => Firewood(i) && Target(i).StartsWith("game:t1"))), "a narrow item with a broad text");
        Check(Ids(Q("stone", AuditActions.EntityKill, "rareblock")).SequenceEqual(Expect(i => Kill(i) && Target(i) == "game:rareblock")), "item, action and text together");
        var paged = new List<long>();
        long cursor = 0;
        do
        {
            var q = Q("stone", AuditActions.EntityKill);
            q.BeforeId = cursor;
            var r = db.Query(q, 7, CancellationToken.None);
            paged.AddRange(r.Entries.Select(e => e.Id));
            cursor = r.NextBeforeId;
        } while (cursor != 0);
        Check(paged.SequenceEqual(Expect(Kill)), "an action-led item query pages through every match once");
        var newer = db.Query(new AuditQueryRequest { ItemCode = "stone", Actions = { AuditActions.EntityKill }, AfterId = 15_000 }, 5, CancellationToken.None).Entries.Select(e => e.Id);
        Check(newer.SequenceEqual(Expect(i => Kill(i) && i > 15_000).TakeLast(5)), "an action-led item query pages to newer entries");
    }

    /// <summary>
    /// dotnet run -- --compact path/to/copy.db : brings a copy of a real database up to date (every backfill), then
    /// compacts it as /audit compact does, and times both. Run it on a copy: it rewrites the file.
    /// </summary>
    static void CompactReal(string file)
    {
        long Size() => new FileInfo(file).Length + (File.Exists(file + "-wal") ? new FileInfo(file + "-wal").Length : 0);
        var db = new AuditDatabase(file);
        db.Initialize();
        var sw = Stopwatch.StartNew();
        using var w = db.OpenWriter();
        while (w.BackfillHours(TimeSpan.FromSeconds(10)) || w.BackfillTargets(TimeSpan.FromSeconds(10)) || w.BackfillCodes(TimeSpan.FromSeconds(10))
            || w.BackfillImportTags(TimeSpan.FromSeconds(10)) || w.BackfillStackNames(TimeSpan.FromSeconds(10)) || w.BackfillFollow(TimeSpan.FromSeconds(10))
            || w.BackfillBlobs(TimeSpan.FromSeconds(10))) { }
        Console.WriteLine($"backfills: {sw.Elapsed.TotalSeconds:0} s; {Size() / 1048576} MB on disk, {db.UsedBytes() / 1048576} MB in use");
        sw.Restart();
        w.Compact();
        Console.WriteLine($"compact: {sw.Elapsed.TotalSeconds:0} s; {Size() / 1048576} MB on disk");
        sw.Restart();
        var page = db.Query(new AuditQueryRequest { ItemCode = "stone", Actions = { AuditActions.BlockBreak } }, 50, CancellationToken.None);
        Console.WriteLine($"query after compact: {page.Entries.Count} rows in {sw.Elapsed.TotalMilliseconds:0.0} ms");
    }

    static void TestCompact()
    {
        var db = new AuditDatabase(TempDb());
        db.Initialize();
        long now = 1_700_000_000_000;
        long FileSize() => new FileInfo(db.FilePath).Length + (File.Exists(db.FilePath + "-wal") ? new FileInfo(db.FilePath + "-wal").Length : 0);
        using (var w = db.OpenWriter())
        {
            var batch = new List<AuditRecord>();
            for (int i = 1; i <= 40_000; i++)
            {
                batch.Add(Rec(AuditActions.InventoryTake, "uid", "Bob", now + i, i % 50, i % 70, text: "line " + i, itemCode: "game:item" + (i % 300)).WithTarget("game:chest-" + (i % 20)));
                if (batch.Count == 5000) { w.Write(batch); batch.Clear(); }
            }
            w.DeleteOlderThan(now + 36_000);
        }
        var expected = db.Query(new AuditQueryRequest(), 100_000, CancellationToken.None).Entries;
        long before = FileSize(), used = db.UsedBytes();
        Check(expected.Count == 4001 && used < before / 2, $"deleting most entries leaves the file mostly free ({used / 1024} of {before / 1024} KB in use)");

        // A reader in the middle of a query keeps its snapshot while the file is rewritten
        using var reader = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=" + db.FilePath + ";Mode=ReadOnly");
        reader.Open();
        AuditDatabase.Exec(reader, "BEGIN");
        using (var cmd = reader.CreateCommand())
        {
            cmd.CommandText = "SELECT COUNT(*) FROM entries";
            Check(Convert.ToInt64(cmd.ExecuteScalar()) == 4001, "a reader holds a snapshot");
        }
        using (var w = db.OpenWriter())
        {
            w.Compact();
            using (var cmd = reader.CreateCommand())
            {
                cmd.CommandText = "SELECT COUNT(*) FROM entries";
                Check(Convert.ToInt64(cmd.ExecuteScalar()) == 4001, "the reader keeps reading during the compaction");
            }
            AuditDatabase.Exec(reader, "ROLLBACK");
            reader.Close();
            w.Compact();
            w.Write(new[] { Rec(AuditActions.InventoryTake, "uid", "Bob", now + 50_000, text: "after compact", itemCode: "game:item7") });
        }
        long after = FileSize();
        Check(after < before / 2 && after <= used + 64 * 1024, $"compacting shrinks the file to the space in use ({before / 1024} -> {after / 1024} KB)");
        var got = db.Query(new AuditQueryRequest(), 100_000, CancellationToken.None).Entries;
        Check(got.Count == 4002 && got[0].Text == "after compact" && got.Skip(1).Select(e => (e.Id, e.Text, e.Target, e.Stacks.Single().Code)).SequenceEqual(expected.Select(e => (e.Id, e.Text, e.Target, e.Stacks.Single().Code))),
            "every entry is intact after compacting, and writing goes on");
        Check(db.Query(new AuditQueryRequest { ItemCode = "item7", Text = "chest-7" }, 100, CancellationToken.None).Entries.Count == Enumerable.Range(36_000, 4001).Count(i => i % 300 == 7 && i % 20 == 7),
            "item and text filters work after compacting");
    }

    static void TestViewHistory()
    {
        var h = new ViewHistory<string>(3);
        Check(!h.CanGoBack && !h.CanGoForward && h.Back("a") == null, "history: nothing to go back to at first");
        h.Leave("a"); h.Leave("b");
        Check(h.Back("c") == "b", "history: back returns the last view left");
        Check(h.Back("b") == "a" && !h.CanGoBack, "history: back again returns the one before");
        Check(h.Forward("a") == "b" && h.Forward("b") == "c" && !h.CanGoForward, "history: forward retraces the way back");
        h.Back("c");
        h.Leave("b");
        Check(!h.CanGoForward, "history: a new view forgets the forward views");
        for (int i = 0; i < 10; i++) h.Leave("v" + i);
        Check(h.BackCount == 3 && h.Back("x") == "v9", "history: only the newest views are kept");
    }

    static AuditEntryDto Dto(string action, string uid, long ts, string? target = null, int x = 0, string? text = null)
        => new() { Id = ts, Action = action, ActorUid = uid, ActorName = uid, TimestampMs = ts, Target = target, HasPosition = true, X = x, Y = 100, Text = text };

    static void TestRowStacking()
    {
        // 40 granite broken 10 s apart, newest first, at different places: one stack
        var mining = Enumerable.Range(0, 40).Select(i => Dto(AuditActions.BlockBreak, "a", 1_000_000 - i * 10_000, "game:rock-granite", x: i)).ToList();
        var g = RowStacking.Group(mining);
        Check(g.Count == 1 && g[0].Count == 40, "stacking: a tunnel of the same block is one row");

        // A 3 minute pause splits it
        var paused = new List<AuditEntryDto> { Dto(AuditActions.BlockBreak, "a", 1_000_000, "game:rock-granite"), Dto(AuditActions.BlockBreak, "a", 1_000_000 - 180_000, "game:rock-granite") };
        Check(RowStacking.Group(paused).Count == 2, "stacking: a pause over 2 minutes splits the stack");

        // Another player's rows in between keep their place and don't break the run
        var mixed = new List<AuditEntryDto>
        {
            Dto(AuditActions.BlockBreak, "a", 100_000, "game:rock-granite"),
            Dto(AuditActions.BlockBreak, "b", 95_000, "game:rock-granite"),
            Dto(AuditActions.BlockBreak, "a", 90_000, "game:rock-granite"),
            Dto(AuditActions.BlockPlace, "a", 85_000, "game:rock-granite"),
            Dto(AuditActions.BlockBreak, "a", 80_000, "game:rock-granite"),
        };
        g = RowStacking.Group(mixed);
        Check(g.Count == 2 && g[0].SequenceEqual(new[] { 0, 2, 3, 4 }) && g[1].SequenceEqual(new[] { 1 }),
            "stacking: other players' rows don't end a stack, building actions stack together");

        // Break, place, break, place in one spot: one building stack, its rows in order
        var building = Enumerable.Range(0, 4).Select(i => Dto(i % 2 == 0 ? AuditActions.BlockBreak : AuditActions.BlockPlace, "a", 10_000 - i * 1000, "game:rock-granite")).ToList();
        g = RowStacking.Group(building);
        Check(g.Count == 1 && g[0].SequenceEqual(new[] { 0, 1, 2, 3 }), "stacking: breaking and placing in one area is one stack, in order");

        // Opening and shutting the same lock over and over is one stack, another lock isn't
        var keys = new List<AuditEntryDto>
        {
            Dto(AuditActions.ThieveryKeyUse, "a", 10_000, "game:chest-east"), Dto(AuditActions.ThieveryKeyUse, "a", 9_000, "game:chest-east"),
            Dto(AuditActions.ThieveryKeyUse, "a", 8_000, "game:chest-east", x: 5),
        };
        g = RowStacking.Group(keys);
        Check(g.Count == 2 && g[0].Count == 2, "stacking: a key used on one lock is one stack, on another a new one");

        // A chest robbed by a blast belongs to the explosion
        var charge = new List<AuditEntryDto> { Dto(AuditActions.Explosion, "a", 10_000, "thievery:breachingcharge-heavy"), Dto(AuditActions.ThieveryBlast, "a", 10_000, "game:chest-east", x: 1) };
        Check(RowStacking.Group(charge).Count == 1, "stacking: what a charge did to a chest goes with the charge");

        // Building somewhere else (over 8 blocks from the last block) starts a new stack
        var apart = new List<AuditEntryDto> { Dto(AuditActions.BlockBreak, "a", 10_000, "game:rock-granite", x: 0), Dto(AuditActions.BlockPlace, "a", 9_000, "game:planks-oak", x: 20) };
        Check(RowStacking.Group(apart).Count == 2, "stacking: building far apart is two stacks");

        // Building with any blocks: a pace at a time along a wall keeps the stack going
        var wall = Enumerable.Range(0, 10).Select(i => Dto(AuditActions.BlockPlace, "a", 10_000 - i * 1000, i % 2 == 0 ? "game:planks-oak" : "game:cobblestone-granite", x: i * 5)).ToList();
        Check(RowStacking.Group(wall).Count == 1, "stacking: each block near the last one keeps a long wall in one stack");

        // A felled tree: logs and leaves broken in the same instant, in the order the game walked the tree (far jumps)
        var tree = Enumerable.Range(0, 30).Select(i => Dto(AuditActions.BlockBreak, "a", 50_000 + (i % 3), i % 2 == 0 ? "game:log-grown-oak-ud" : "game:leaves-grown-oak", x: (i * 13) % 40)).ToList();
        Check(RowStacking.Group(tree).Count == 1, "stacking: a felled tree is one stack however its blocks are spread");

        // Coming back to a spot near an earlier block of the stack (not the last one) keeps it going
        var backAndForth = new List<AuditEntryDto>
        {
            Dto(AuditActions.BlockPlace, "a", 30_000, "game:planks-oak", x: 0),
            Dto(AuditActions.BlockPlace, "a", 25_000, "game:planks-oak", x: 8),
            Dto(AuditActions.BlockPlace, "a", 20_000, "game:planks-oak", x: 16),
            Dto(AuditActions.BlockPlace, "a", 15_000, "game:planks-oak", x: 2),
        };
        Check(RowStacking.Group(backAndForth).Count == 1, "stacking: a block near any block of the stack keeps it going");

        // Far apart and seconds apart: still two stacks
        var twoSpots = new List<AuditEntryDto> { Dto(AuditActions.BlockBreak, "a", 10_000, "game:rock-granite", x: 0), Dto(AuditActions.BlockBreak, "a", 5_000, "game:rock-granite", x: 30) };
        Check(RowStacking.Group(twoSpots).Count == 2, "stacking: separate digs far apart stay separate");

        // Takes and puts on one chest: one visit
        var visit = new List<AuditEntryDto> { Dto(AuditActions.InventoryTake, "a", 10_000, "game:chest-east", x: 1), Dto(AuditActions.InventoryPut, "a", 9_000, "game:chest-east", x: 1), Dto(AuditActions.InventoryTake, "a", 8_000, "game:chest-east", x: 1) };
        Check(RowStacking.Group(visit).Count == 1, "stacking: taking and putting at one container is one stack");

        // Healing: beginning and applying are one stack, for one target
        var healing = new List<AuditEntryDto>
        {
            Dto(AuditActions.PlayerHeal, "a", 14_000, "Bob"), Dto(AuditActions.PlayerHealStart, "a", 12_000, "Bob"),
            Dto(AuditActions.PlayerHeal, "a", 10_000, "a"), Dto(AuditActions.PlayerHealStart, "a", 8_000, "a"), Dto(AuditActions.PlayerHealStart, "a", 7_000, "a"),
        };
        g = RowStacking.Group(healing);
        Check(g.Count == 2 && g[0].Count == 2 && g[1].Count == 3, "stacking: healing one player is one stack, another player a new one");

        // An admin in a player's inventory: one visit, wherever the admin stands, and never one with a container's
        var visits = new List<AuditEntryDto>
        {
            Dto(AuditActions.InventoryManagerPut, "a", 14_000, "Bob", x: 9), Dto(AuditActions.InventoryManagerTake, "a", 12_000, "Bob", x: 1),
            Dto(AuditActions.InventoryManagerTake, "a", 10_000, "Al", x: 1), Dto(AuditActions.InventoryTake, "a", 9_000, "Al", x: 1),
        };
        g = RowStacking.Group(visits);
        Check(g.Count == 3 && g[0].Count == 2, "stacking: taking and putting in one player's inventory is one stack, another player's a new one");

        // A row that never stacks (a kill) in between ends the stack too
        var killed = new List<AuditEntryDto> { Dto(AuditActions.BlockBreak, "a", 10_000, "game:rock-granite"), Dto(AuditActions.EntityKill, "a", 9_000, "game:wolf"), Dto(AuditActions.BlockBreak, "a", 8_000, "game:rock-granite") };
        Check(RowStacking.Group(killed).Count == 3, "stacking: a row of the player's that never stacks ends the stack");

        // Different blocks next to each other stack as building
        Check(RowStacking.Group(new List<AuditEntryDto> { Dto(AuditActions.BlockBreak, "a", 10_000, "game:rock-granite"), Dto(AuditActions.BlockBreak, "a", 9_000, "game:soil-low-none", x: 1) }).Count == 1,
            "stacking: different blocks side by side are one building stack");

        // Takes from two chests: one stack per chest
        var chests = new List<AuditEntryDto>
        {
            Dto(AuditActions.InventoryTake, "a", 10_000, "game:chest-east", x: 1),
            Dto(AuditActions.InventoryTake, "a", 9_000, "game:chest-east", x: 1),
            Dto(AuditActions.InventoryTake, "a", 8_000, "game:chest-east", x: 5),
            Dto(AuditActions.InventoryTake, "a", 7_000, "game:chest-east", x: 5),
        };
        Check(RowStacking.Group(chests).Count == 2, "stacking: takes stack per container");

        // Pickups of any items stack
        var pickups = new List<AuditEntryDto> { Dto(AuditActions.ItemPickup, "a", 10_000, "game:stick", x: 1), Dto(AuditActions.ItemPickup, "a", 9_000, "game:flint", x: 4) };
        Check(RowStacking.Group(pickups).Count == 1, "stacking: pickups of different items stack");

        // Sorting one's own inventory while walking: one row
        var moves = new List<AuditEntryDto> { Dto(AuditActions.InventoryShuffle, "a", 10_000, "hotbar -> backpack", x: 1), Dto(AuditActions.InventoryShuffle, "a", 9_000, "backpack -> hotbar", x: 3) };
        Check(RowStacking.Group(moves).Count == 1, "stacking: moves inside one's own inventories stack");

        // Items taken from the creative inventory: one row
        var creative = new List<AuditEntryDto> { Dto(AuditActions.InventoryCreative, "a", 10_000, "creative", x: 1), Dto(AuditActions.InventoryCreative, "a", 9_000, "creative", x: 9) };
        Check(RowStacking.Group(creative).Count == 1, "stacking: creative items stack");

        // Kills, joins and log lines never stack
        foreach (string action in new[] { AuditActions.EntityKill, AuditActions.PlayerKill, AuditActions.PlayerDamage, AuditActions.PlayerJoin, AuditActions.VanillaAudit, AuditActions.AdminGive, AuditActions.Trade })
        {
            var same = new List<AuditEntryDto> { Dto(action, "a", 10_000, "x"), Dto(action, "a", 9_000, "x") };
            Check(RowStacking.Group(same).Count == 2, $"stacking: {action} never stacks");
        }

        // Chat stacks per channel, commands per command
        var chat = new List<AuditEntryDto>
        {
            Dto(AuditActions.Chat, "a", 10_000, "0", text: "hi"), Dto(AuditActions.Chat, "a", 9_000, "0", text: "there"), Dto(AuditActions.Chat, "a", 8_000, "5", text: "group"),
            Dto(AuditActions.Command, "a", 7_000, text: "/tp 1 2 3"), Dto(AuditActions.Command, "a", 6_000, text: "/TP 4 5 6"), Dto(AuditActions.Command, "a", 5_000, text: "/gm 1"),
        };
        Check(RowStacking.Group(chat).Count == 4, "stacking: chat by channel, commands by command word");

        // The extra key splits stacks (the browser splits them by day)
        Check(RowStacking.Group(mining, e => e.TimestampMs > 800_000 ? "today" : "yesterday").Count == 2, "stacking: the extra key splits a stack");

        // Falls and fire are part of the building around them; opening a container again and again is one row
        var area = new List<AuditEntryDto> { Dto(AuditActions.BlockFall, "a", 10_000, "game:sand"), Dto(AuditActions.BlockBreak, "a", 9_000, "game:rock"),
            Dto(AuditActions.FireBurn, "a", 8_000, "game:log"), Dto(AuditActions.FireSpread, "a", 7_000, "game:fire"), Dto(AuditActions.FireSpread, "a", 6_000, "game:fire", x: 100) };
        Check(RowStacking.Group(area).Select(g => g.Count).SequenceEqual(new[] { 4, 1 }), "stacking: falls and fire stack with building nearby");
        var opens = new List<AuditEntryDto> { Dto(AuditActions.ContainerOpen, "a", 10_000, "game:chest"), Dto(AuditActions.ContainerOpen, "a", 9_000, "game:chest"), Dto(AuditActions.ContainerOpen, "a", 8_000, "game:chest", x: 3) };
        Check(RowStacking.Group(opens).Count == 2, "stacking: opening the same container is one row, another one is its own");

        // No actor: never stacks
        var nobody = new List<AuditEntryDto> { new() { Action = AuditActions.BlockBreak, TimestampMs = 2, Target = "x" }, new() { Action = AuditActions.BlockBreak, TimestampMs = 1, Target = "x" } };
        Check(RowStacking.Group(nobody).Count == 2, "stacking: rows without a player never stack");

        // Items of a stacked row count as one only when they are the same item, not just the same code
        static AuditStackDto Parchment(Action<Vintagestory.API.Datastructures.ITreeAttribute> attrs)
            => new() { Class = (int)EnumItemClass.Item, Code = "game:paper-parchment", Quantity = 1, Bytes = StackBytes(attrs) };
        var deed = RowStacking.ItemKey(Parchment(a => a.SetString("title", "Deed")), "Deed");
        Check(deed == RowStacking.ItemKey(Parchment(a => a.SetString("title", "Deed")), "Deed"), "stacking: identical items are counted together");
        Check(deed != RowStacking.ItemKey(Parchment(a => a.SetString("title", "Will")), "Will"), "stacking: parchments with different titles are different items");
        Check(deed != RowStacking.ItemKey(Parchment(a => { a.SetString("title", "Deed"); a.SetString("text", "x"); }), "Deed"), "stacking: the same title with another text is a different item");
        Check(RowStacking.ItemKey(Parchment(a => a.SetInt("durability", 5)), "Axe") == RowStacking.ItemKey(Parchment(a => a.SetInt("durability", 9)), "Axe"), "stacking: wear doesn't make a different item");
        Check(RowStacking.ItemKey(Parchment(_ => { }), "Crock of stew") != RowStacking.ItemKey(Parchment(_ => { }), "Crock of soup"), "stacking: a different shown name is a different item");
    }

    static void TestStackAttributes()
    {
        // A backpack-like stack: attributes.backpack.slots.{0,3} hold stacks (unresolved, as after loading from bytes)
        var backpack = new ItemStack { Id = 1, StackSize = 1 };
        var slots = new Vintagestory.API.Datastructures.TreeAttribute();
        var inner = new ItemStack { Id = 42, StackSize = 7 };
        inner.Attributes.SetInt("durability", 5);
        slots["0"] = new Vintagestory.API.Datastructures.ItemstackAttribute(inner);
        slots["3"] = new Vintagestory.API.Datastructures.ItemstackAttribute(new ItemStack { Id = 43, StackSize = 2 });
        var bp = new Vintagestory.API.Datastructures.TreeAttribute();
        bp["slots"] = slots;
        backpack.Attributes["backpack"] = bp;
        backpack.Attributes.SetString("note", "hi");

        var contents = StackAttributes.Contents(backpack);
        Check(contents.Count == 2 && contents[0].Path == "backpack/slots/0" && contents[1].Path == "backpack/slots/3", "nested stacks found with paths");
        Check(ReferenceEquals(StackAttributes.AtPath(backpack, "backpack/slots/0"), inner), "nested stack found by path");
        Check(StackAttributes.AtPath(backpack, "backpack/slots/1") == null, "missing path gives null");

        var json = StackAttributes.ToJson(backpack.Attributes);
        var first = json["backpack"]?["slots"]?["0"];
        Check(first?["quantity"]?.ToObject<int>() == 7 && first?["code"]?.ToString() == "#42"
            && first?["attributes"]?["durability"]?.ToObject<int>() == 5 && json["note"]?.ToString() == "hi",
            "attributes JSON includes nested stacks");
    }

    static byte[] StackBytes(Action<Vintagestory.API.Datastructures.ITreeAttribute> attrs)
    {
        var stack = new ItemStack { Class = EnumItemClass.Item, Id = 7, StackSize = 1 };
        attrs(stack.Attributes);
        return stack.ToBytes();
    }

    static void TestStackNames()
    {
        Check(StackNames.FromBytes(StackBytes(a => a.SetString("title", "Ledger of <font color=\"#f00\">Debts</font>"))) == "Ledger of Debts",
            "a book's title is a stack name, without its markup");
        var nested = StackNames.FromBytes(StackBytes(a =>
        {
            var tree = new Vintagestory.API.Datastructures.TreeAttribute();
            tree.SetString("name", "Grandpa's Axe");
            a["itemizer"] = tree;
            a.SetString("text", new string('x', 1000));
            a.SetInt("durability", 12);
        }));
        Check(nested == "Grandpa's Axe", "names in nested attributes are found; long page text and numbers are not");
        Check(StackNames.FromBytes(StackBytes(_ => { })) == null && StackNames.FromBytes(new byte[] { 1, 2, 3 }) == null,
            "no strings, or unreadable bytes, give no name");

        // Text filter: finds an entry by the name of one of its stacks
        var db = new AuditDatabase(TempDb());
        db.Initialize();
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        using (var w = db.OpenWriter())
        {
            var named = Rec(AuditActions.InventoryTake, "uid-a", "Alice", now, text: "took");
            named.Stack(new AuditStackData { Role = AuditStackRole.Taken, Code = "game:axe-iron", Quantity = 1, Bytes = new byte[] { 1 }, SearchText = "Grandpa's 100% Axe" });
            w.Write(new[] { named, Rec(AuditActions.InventoryTake, "uid-a", "Alice", now, text: "took", itemCode: "game:axe-iron") });
        }
        var byName = db.Query(new AuditQueryRequest { Text = "grandpa" }, 100, CancellationToken.None);
        Check(byName.Entries.Count == 1 && byName.Entries[0].Stacks[0].Code == "game:axe-iron", "text filter finds an entry by its stack's custom name");
        Check(db.Query(new AuditQueryRequest { Text = "100%" }, 100, CancellationToken.None).Entries.Count == 1
            && db.Query(new AuditQueryRequest { Text = "1000" }, 100, CancellationToken.None).Entries.Count == 0, "stack names match literally (% is not a wildcard)");
        Check(db.Query(new AuditQueryRequest { Text = "grandpa", ItemCode = "axe" }, 100, CancellationToken.None).Entries.Count == 1,
            "stack names combine with the item filter");
        Check(db.Query(new AuditQueryRequest { Text = "took" }, 100, CancellationToken.None).Entries.Count == 2, "entry text still matches");

        // A database from before stack names: the column is added and the stored stacks named from their bytes
        string old = TempDb();
        using (var conn = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=" + old))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"CREATE TABLE entries(id INTEGER PRIMARY KEY, ts INTEGER NOT NULL, action_id INTEGER NOT NULL, actor_id INTEGER,
has_pos INTEGER NOT NULL DEFAULT 0, dim INTEGER NOT NULL DEFAULT 0, x INTEGER NOT NULL DEFAULT 0, y INTEGER NOT NULL DEFAULT 0, z INTEGER NOT NULL DEFAULT 0,
target TEXT, qty INTEGER NOT NULL DEFAULT 0, text TEXT, data TEXT, extra BLOB);
CREATE TABLE stacks(entry_id INTEGER NOT NULL, idx INTEGER NOT NULL, role INTEGER NOT NULL, class INTEGER NOT NULL, code TEXT NOT NULL,
qty INTEGER NOT NULL, blob BLOB NOT NULL, PRIMARY KEY(entry_id, idx)) WITHOUT ROWID;
CREATE TABLE actions(id INTEGER PRIMARY KEY, code TEXT NOT NULL UNIQUE);
INSERT INTO actions(id, code) VALUES(1, 'inventory.take');";
            cmd.ExecuteNonQuery();
            cmd.CommandText = "INSERT INTO entries(id, ts, action_id) VALUES($id, 1, 1); INSERT INTO stacks VALUES($id, 0, 0, 1, 'game:parchment', 1, $b)";
            var pId = cmd.Parameters.AddWithValue("$id", 0L);
            var pB = cmd.Parameters.AddWithValue("$b", Array.Empty<byte>());
            for (long id = 1; id <= 25; id++)
            {
                pId.Value = id;
                pB.Value = id % 5 == 0 ? StackBytes(a => a.SetString("title", "Map to the vault " + id)) : new byte[] { 9 };
                cmd.ExecuteNonQuery();
            }
        }
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        var oldDb = new AuditDatabase(old);
        oldDb.Initialize();
        using (var w = oldDb.OpenWriter())
        {
            w.Write(new[] { Rec(AuditActions.InventoryTake, null, "Bob", now, text: "new vault entry") });
            Check(oldDb.Query(new AuditQueryRequest { Text = "vault" }, 100, CancellationToken.None).Entries.Count == 1, "old stacks have no name before the backfill");
            Check(w.BackfillRowsLeft(AuditBackfill.StackNames) >= 0, "the stack naming can count what it has left");
            int slices = 0;
            while (w.BackfillStackNames(TimeSpan.Zero, chunk: 3)) slices++;
            Check(slices > 3, "the backfill works in slices");
            Check(!w.BackfillStackNames(TimeSpan.Zero), "the backfill is done once it has run through");
        }
        var vault = oldDb.Query(new AuditQueryRequest { Text = "map to the VAULT" }, 100, CancellationToken.None);
        Check(vault.Entries.Count == 5 && vault.Entries.All(e => e.Id % 5 == 0), "old stacks are found by their titles after the backfill");
        oldDb.Initialize();
        Check(oldDb.Query(new AuditQueryRequest { Text = "vault" }, 100, CancellationToken.None).Entries.Count == 6, "initializing again keeps the names");
    }

    static void TestTimeInput()
    {
        static long Local(int y, int mo, int d, int h = 0, int mi = 0, int s = 0) =>
            new DateTimeOffset(new DateTime(y, mo, d, h, mi, s, DateTimeKind.Local)).ToUnixTimeMilliseconds();

        Check(AuditTimeInput.TryParse("", false, out long none) && none == 0 && AuditTimeInput.TryParse("  ", true, out long none2) && none2 == 0,
            "empty time box means no bound");
        Check(AuditTimeInput.TryParse("2026-11-27 14:30", false, out long from) && from == Local(2026, 11, 27, 14, 30),
            "From minute starts at that minute");
        Check(AuditTimeInput.TryParse("2026-11-27 14:30", true, out long toMinute) && toMinute == Local(2026, 11, 27, 14, 30) + 59_999,
            "To minute runs to the end of that minute");
        Check(AuditTimeInput.TryParse("2026-11-27 14:30:15", true, out long toSecond) && toSecond == Local(2026, 11, 27, 14, 30, 15) + 999,
            "To second runs to the end of that second");
        Check(AuditTimeInput.TryParse("2026-11-27", false, out long dayStart) && dayStart == Local(2026, 11, 27),
            "From date starts at midnight");
        Check(AuditTimeInput.TryParse("2026-11-27", true, out long dayEnd) && dayEnd == Local(2026, 11, 28) - 1,
            "To date runs to the end of the day");
        Check(AuditTimeInput.TryParse("1900-01-01", false, out long ancient) && ancient == 1
            && AuditTimeInput.TryParse("1900-01-01", true, out long ancientTo) && ancientTo == 1,
            "dates before 1970 clamp to 1 ms");
        Check(!AuditTimeInput.TryParse("yesterday", false, out _), "words are rejected");
        Check(!AuditTimeInput.TryParse("2026-02-30", false, out _), "non-existent date is rejected");
        Check(!AuditTimeInput.TryParse("2026-11-27T14:30", false, out _), "ISO 'T' form is rejected, the browser shows spaces");
        // Top of DateTime's range: the result depends on the time zone, but it must not throw
        AuditTimeInput.TryParse("9999-12-31 23:59", true, out _);
        Check(true, "year 9999 does not throw");

        // What the calendar picker writes must read back as that same minute
        Check(AuditTimeInput.Format(new DateTime(2026, 11, 27, 14, 30, 0)) == "2026-11-27 14:30", "picked time is written as yyyy-MM-dd HH:mm");
        Check(AuditTimeInput.TryParse(AuditTimeInput.Format(new DateTime(2026, 11, 27, 9, 5, 0)), false, out long picked) && picked == Local(2026, 11, 27, 9, 5),
            "picked time reads back as that minute");
        Check(AuditTimeInput.TryParseLocal("2026-11-27 14:30", out DateTime local) && local == new DateTime(2026, 11, 27, 14, 30, 0),
            "TryParseLocal reads the typed minute without the end-of-unit rule");
        Check(!AuditTimeInput.TryParseLocal("", out _) && !AuditTimeInput.TryParseLocal("2026-02-30 10:00", out _),
            "TryParseLocal rejects empty text and impossible dates");
    }

    static void TestCalendar()
    {
        // 1 June 2026 is a Monday; 1 November 2026 is a Sunday
        var june = AuditCalendar.MonthGrid(2026, 6, DayOfWeek.Monday);
        Check(june.Length == 42 && june[0] == new DateTime(2026, 6, 1), "month starts in the first cell when the week starts on its weekday");

        var november = AuditCalendar.MonthGrid(2026, 11, DayOfWeek.Monday);
        Check(november[6] == new DateTime(2026, 11, 1) && november[5] == null, "Monday-first week puts a Sunday 1st in the last column");
        var sundayFirst = AuditCalendar.MonthGrid(2026, 11, DayOfWeek.Sunday);
        Check(sundayFirst[0] == new DateTime(2026, 11, 1), "Sunday-first week puts a Sunday 1st in the first column");

        Check(november.Count(d => d != null) == 30 && november.Where(d => d != null).All(d => d!.Value.Month == 11),
            "only the month's own days are filled, the rest are empty");
        Check(november.Select((d, i) => (d, i)).Where(p => p.d != null).All(p => p.d!.Value.DayOfWeek == (DayOfWeek)((p.i + 1) % 7)),
            "every day sits under its own weekday");

        // February 2027 begins on a Monday and has 28 days: the leap-year and short-month cases
        var feb = AuditCalendar.MonthGrid(2027, 2, DayOfWeek.Monday);
        Check(feb.Count(d => d != null) == 28 && feb[0] == new DateTime(2027, 2, 1) && feb[27] == new DateTime(2027, 2, 28) && feb[28] == null,
            "a 28-day month ends in its 4th week");
        var leap = AuditCalendar.MonthGrid(2028, 2, DayOfWeek.Monday);
        Check(leap.Count(d => d != null) == 29, "leap February has 29 days");
    }

    static void TestDatabase()
    {
        var db = new AuditDatabase(TempDb());
        db.Initialize();
        db.Initialize(); // idempotent

        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        using (var w = db.OpenWriter())
        {
            var batch = new List<AuditRecord>();
            for (int i = 0; i < 250; i++)
            {
                batch.Add(Rec(i % 2 == 0 ? AuditActions.BlockBreak : AuditActions.InventoryTake,
                    i % 5 == 0 ? "uid-alice" : "uid-bob", i % 5 == 0 ? "Alice" : "Bob",
                    now - (250 - i) * 1000L, x: i, z: -i, text: "entry " + i, itemCode: i % 10 == 0 ? "game:ingot-gold" : null));
            }
            // Old entry for retention
            batch.Add(Rec(AuditActions.Chat, null, "Carol", now - 40L * 24 * 3600 * 1000, text: "old 100% _match_"));
            w.Write(batch);
            // Name change keeps the same player row
            w.Write(new[] { Rec(AuditActions.PlayerJoin, "uid-bob", "Robert", now) });
        }

        Check(db.CountEntries() == 252, "all records stored");

        var page1 = db.Query(new AuditQueryRequest { Limit = 100 }, 100, CancellationToken.None);
        Check(page1.Entries.Count == 100 && page1.NextBeforeId > 0, "first page full with cursor");
        Check(page1.Entries.Zip(page1.Entries.Skip(1)).All(p => p.First.Id > p.Second.Id), "newest first");

        var all = new List<AuditEntryDto>(page1.Entries);
        long cursor = page1.NextBeforeId;
        while (cursor > 0)
        {
            var page = db.Query(new AuditQueryRequest { Limit = 100, BeforeId = cursor }, 100, CancellationToken.None);
            Check(page.IsContinuation, "continuation flagged");
            all.AddRange(page.Entries);
            cursor = page.NextBeforeId;
        }
        Check(all.Count == 252 && all.Select(e => e.Id).Distinct().Count() == 252, "keyset paging returns every entry exactly once");

        var alice = db.Query(new AuditQueryRequest { Player = "ali" }, 500, CancellationToken.None);
        Check(alice.Entries.Count == 50 && alice.Entries.All(e => e.ActorName == "Alice"), "player name filter (substring, case-insensitive)");

        var robert = db.Query(new AuditQueryRequest { Player = "Robert" }, 500, CancellationToken.None);
        Check(robert.Entries.Count == 201, "renamed player keeps history under the new name");

        var breaks = db.Query(new AuditQueryRequest { Actions = { AuditActions.BlockBreak } }, 500, CancellationToken.None);
        Check(breaks.Entries.Count == 125 && breaks.Entries.All(e => e.Action == AuditActions.BlockBreak), "action filter");

        // Several actions: each is walked on its own and the walks merged, so paging must still give one id-ordered run
        var twoActions = new List<AuditEntryDto>();
        long actionCursor = 0;
        do
        {
            var page = db.Query(new AuditQueryRequest { Actions = { AuditActions.BlockBreak, AuditActions.InventoryTake, "never.logged" }, BeforeId = actionCursor, Limit = 30 },
                100, CancellationToken.None);
            twoActions.AddRange(page.Entries);
            actionCursor = page.NextBeforeId;
        } while (actionCursor != 0);
        var expectedTwo = all.Where(e => e.Action is AuditActions.BlockBreak or AuditActions.InventoryTake).Select(e => e.Id).ToList();
        Check(twoActions.Select(e => e.Id).SequenceEqual(expectedTwo), "several actions page through every match once, newest first");

        // Paging back up from the oldest match gives the same run, each page newest first
        var upward = new List<AuditEntryDto>();
        long afterCursor = expectedTwo[^1];
        upward.Add(twoActions[^1]);
        while (afterCursor != 0)
        {
            var page = db.Query(new AuditQueryRequest { Actions = { AuditActions.BlockBreak, AuditActions.InventoryTake }, AfterId = afterCursor, Limit = 30 },
                100, CancellationToken.None);
            Check(page.IsNewer && !page.IsContinuation && page.NextBeforeId == 0, "a newer page is flagged as one");
            Check(page.Entries.Zip(page.Entries.Skip(1)).All(p => p.First.Id > p.Second.Id), "a newer page is newest first");
            upward.InsertRange(0, page.Entries);
            afterCursor = page.NextAfterId;
        }
        Check(upward.Select(e => e.Id).SequenceEqual(expectedTwo), "paging up with AfterId returns every match once");
        var allUp = db.Query(new AuditQueryRequest { AfterId = all[100].Id, Limit = 100 }, 100, CancellationToken.None);
        Check(allUp.Entries.Select(e => e.Id).SequenceEqual(all.Take(100).Select(e => e.Id)) && allUp.NextAfterId == 0,
            "the page above an entry is the entries just newer than it, with no cursor at the newest");
        var goldUp = db.Query(new AuditQueryRequest { ItemCode = "gold", AfterId = all[^1].Id, Limit = 5 }, 100, CancellationToken.None);
        var goldAll = db.Query(new AuditQueryRequest { ItemCode = "gold" }, 500, CancellationToken.None);
        Check(goldUp.Entries.Select(e => e.Id).SequenceEqual(goldAll.Entries.Where(e => e.Id > all[^1].Id).TakeLast(5).Select(e => e.Id)), "item filter pages up too");
        Check(db.Query(new AuditQueryRequest { Actions = { "never.logged" } }, 500, CancellationToken.None).Entries.Count == 0,
            "an action that was never logged matches nothing");
        var aliceBreaks = db.Query(new AuditQueryRequest { Actions = { AuditActions.BlockBreak, AuditActions.InventoryTake }, Player = "alice" }, 500, CancellationToken.None);
        Check(aliceBreaks.Entries.Count == 50 && aliceBreaks.Entries.All(e => e.ActorName == "Alice"), "actions combined with a player");

        var area = db.Query(new AuditQueryRequest { HasArea = true, MinX = 10, MaxX = 19, MinY = 0, MaxY = 200, MinZ = -19, MaxZ = -10 }, 500, CancellationToken.None);
        Check(area.Entries.Count == 10, "area filter");

        // A ball, not a box: the centre (14, 100, -14) with radius 3 takes entries 12..16, since 2 * (i - 14)^2 <= 9.
        // The box around it, 11..17, takes seven.
        var ball = db.Query(new AuditQueryRequest { HasArea = true, MinX = 11, MaxX = 17, MinY = 0, MaxY = 200, MinZ = -17, MaxZ = -11,
            HasSphere = true, CenterX = 14, CenterY = 100, CenterZ = -14, SphereRadius = 3 }, 500, CancellationToken.None);
        Check(ball.Entries.Count == 5 && ball.Entries.All(e => e.X >= 12 && e.X <= 16), "sphere cuts the box to a ball");
        var ballOnly = db.Query(new AuditQueryRequest { HasSphere = true, CenterX = 14, CenterY = 100, CenterZ = -14, SphereRadius = 3 }, 500, CancellationToken.None);
        Check(ballOnly.Entries.Count == 5, "sphere alone, without a box");
        var thisBlock = db.Query(new AuditQueryRequest { HasSphere = true, CenterX = 14, CenterY = 100, CenterZ = -14, SphereRadius = 0 }, 500, CancellationToken.None);
        Check(thisBlock.Entries.Count == 1 && thisBlock.Entries[0].X == 14, "radius 0 is just the centre block");
        var otherDimension = db.Query(new AuditQueryRequest { HasSphere = true, Dimension = 1, CenterX = 14, CenterY = 100, CenterZ = -14, SphereRadius = 3 }, 500, CancellationToken.None);
        Check(otherDimension.Entries.Count == 0, "sphere only matches its own dimension");

        var gold = db.Query(new AuditQueryRequest { ItemCode = "ingot-gold" }, 500, CancellationToken.None);
        Check(gold.Entries.Count == 25 && gold.Entries.All(e => e.Stacks.Count == 1 && e.Stacks[0].Code == "game:ingot-gold" && e.Stacks[0].Bytes.SequenceEqual(new byte[] { 1, 2, 3 })),
            "item filter returns entries with their stacks intact");
        Check(db.Query(new AuditQueryRequest { ItemCode = "INGOT-Gold" }, 500, CancellationToken.None).Entries.Count == 25, "item filter ignores case");
        Check(db.Query(new AuditQueryRequest { ItemCode = "ingot-iron" }, 500, CancellationToken.None).Entries.Count == 0, "item never stored matches nothing");
        var goldPaged = new List<AuditEntryDto>();
        long goldCursor = 0;
        do
        {
            var page = db.Query(new AuditQueryRequest { ItemCode = "gold", BeforeId = goldCursor, Limit = 10 }, 100, CancellationToken.None);
            goldPaged.AddRange(page.Entries);
            goldCursor = page.NextBeforeId;
        } while (goldCursor != 0);
        Check(goldPaged.Select(e => e.Id).SequenceEqual(gold.Entries.Select(e => e.Id)), "item filter pages through every match once, newest first");
        // Gold sits on every tenth entry, and those are all even, so all block breaks
        Check(db.Query(new AuditQueryRequest { ItemCode = "ingot-gold", Actions = { AuditActions.BlockBreak } }, 500, CancellationToken.None).Entries.Count == 25
            && db.Query(new AuditQueryRequest { ItemCode = "ingot-gold", Actions = { AuditActions.InventoryTake } }, 500, CancellationToken.None).Entries.Count == 0,
            "item filter combined with actions");

        var text = db.Query(new AuditQueryRequest { Text = "100%" }, 500, CancellationToken.None);
        Check(text.Entries.Count == 1, "text filter escapes LIKE wildcards");
        var underscore = db.Query(new AuditQueryRequest { Text = "_match_" }, 500, CancellationToken.None);
        Check(underscore.Entries.Count == 1, "underscore treated literally");

        var recent = db.Query(new AuditQueryRequest { FromMs = now - 10_500 }, 500, CancellationToken.None);
        Check(recent.Entries.Count == 11, "time filter");

        // Entries sit 1 s apart, 1..250 s ago: 11..20 s ago is exactly ten of them
        var between = db.Query(new AuditQueryRequest { FromMs = now - 20_500, ToMs = now - 10_500 }, 500, CancellationToken.None);
        Check(between.Entries.Count == 10 && between.Entries.All(e => e.TimestampMs >= now - 20_500 && e.TimestampMs <= now - 10_500),
            "time range filter (both ends inclusive)");
        var inverted = db.Query(new AuditQueryRequest { FromMs = now - 10_500, ToMs = now - 20_500 }, 500, CancellationToken.None);
        Check(inverted.Entries.Count == 0, "range with From after To matches nothing");
        // 11..20 s ago are entries 230..239: the even ones are block breaks
        var windowBreaks = db.Query(new AuditQueryRequest { Actions = { AuditActions.BlockBreak }, FromMs = now - 20_500, ToMs = now - 10_500 }, 500, CancellationToken.None);
        Check(windowBreaks.Entries.Count == 5 && windowBreaks.Entries.All(e => e.Action == AuditActions.BlockBreak && e.TimestampMs >= now - 20_500 && e.TimestampMs <= now - 10_500),
            "actions combined with a time range");
        var windowPage = db.Query(new AuditQueryRequest { FromMs = now - 20_500, ToMs = now - 10_500, Limit = 4 }, 500, CancellationToken.None);
        var windowRest = db.Query(new AuditQueryRequest { FromMs = now - 20_500, ToMs = now - 10_500, Limit = 10, BeforeId = windowPage.NextBeforeId }, 500, CancellationToken.None);
        Check(windowPage.Entries.Count == 4 && windowRest.Entries.Count == 6 && windowRest.NextBeforeId == 0, "time range pages");
        Check(db.Query(new AuditQueryRequest { ToMs = now - 300_000 }, 500, CancellationToken.None).Entries.Count == 1, "To alone (only the old chat line)");

        var firstGold = gold.Entries[0];
        var stack = db.LoadStack(firstGold.Id, 0);
        Check(stack != null && stack.Code == "game:ingot-gold" && stack.Quantity == 3 && stack.Role == AuditStackRole.Taken, "single stack load for give");
        Check(db.LoadStack(firstGold.Id, 5) == null, "missing stack index gives null");

        using (var cts = new CancellationTokenSource())
        {
            cts.Cancel();
            bool threw = false;
            try { db.Query(new AuditQueryRequest(), 100, cts.Token); }
            catch (Exception e) when (e is OperationCanceledException || e is Microsoft.Data.Sqlite.SqliteException) { threw = true; }
            Check(threw, "cancelled query stops");
        }

        using (var w = db.OpenWriter())
        {
            int deleted = w.DeleteOlderThan(now - 30L * 24 * 3600 * 1000, chunk: 7);
            Check(deleted == 1, "retention deletes only old entries");
        }
        Check(db.CountEntries() == 251, "count after retention");

        // The item codes were read on the first item query; one written after it must still be found
        using (var w = db.OpenWriter()) w.Write(new[] { Rec(AuditActions.InventoryTake, "uid-bob", "Robert", now, itemCode: "game:ingot-iron") });
        Check(db.Query(new AuditQueryRequest { ItemCode = "ingot-iron" }, 500, CancellationToken.None).Entries.Count == 1, "item code written after the first item query is found");
    }

    /// <summary>--convert &lt;db&gt;: runs the action conversion on a copy of a real database and times its slices.</summary>
    static void ConvertActions(string file)
    {
        var db = new AuditDatabase(file);
        db.Initialize();
        using var w = db.OpenWriter();
        Console.WriteLine($"to rename: {w.BackfillRowsLeft(AuditBackfill.Actions)}");
        var total = System.Diagnostics.Stopwatch.StartNew();
        long worst = 0;
        int slices = 0;
        bool more;
        do
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            more = w.BackfillActions(TimeSpan.FromMilliseconds(200));
            worst = Math.Max(worst, sw.ElapsedMilliseconds);
            slices++;
        }
        while (more);
        Console.WriteLine($"{w.BackfillRows} entries converted in {total.ElapsedMilliseconds} ms, {slices} slices, the longest {worst} ms");
    }

    /// <summary>Entries stored under codes since merged into others, and fights between players under the entity codes.</summary>
    static void TestRenamedActions()
    {
        string file = TempDb();
        var db = new AuditDatabase(file);
        db.Initialize();
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var rows = new List<AuditRecord>();
        foreach (var r in AuditActions.RenamedActions)
        {
            rows.Add(Rec(r.Old, "uid-bob", "Bob", now).WithTarget(r.Old));
            rows.Add(Rec(r.Old, "uid-bob", "Bob", now).WithTarget(r.Old).WithData("from", "1,2,3,0"));
        }
        foreach (string code in new[] { AuditActions.EntityKill, AuditActions.EntityDamage })
        {
            rows.Add(Rec(code, "uid-bob", "Bob", now).WithTarget("game:wolf"));
            rows.Add(PlayerEntity.About(Rec(code, "uid-bob", "Bob", now).WithTarget("Amy"), "uid-amy", "game:player"));
        }
        using (var w = db.OpenWriter())
        {
            w.Write(rows);
            Check(w.BackfillRowsLeft(AuditBackfill.Actions) == 2 * AuditActions.RenamedActions.Length, "the action conversion counts the entries it has left");
            int slices = 1;
            while (w.BackfillActions(TimeSpan.Zero, chunk: 1)) slices++;
            Check(slices > 5, "the conversion runs in slices");
            Check(!w.BackfillActions(TimeSpan.Zero) && w.BackfillRowsLeft(AuditBackfill.Actions) == 0, "and is done once");
            // The codes stay usable on the same connection
            w.Write(new[] { Rec(AuditActions.DeadMove, "uid-bob", "Bob", now) });
        }
        var got = db.Query(new AuditQueryRequest(), 500, CancellationToken.None).Entries;
        Dictionary<string, string> Data(AuditEntryDto e) => e.DataJson == null ? new() : Newtonsoft.Json.JsonConvert.DeserializeObject<Dictionary<string, string>>(e.DataJson)!;
        foreach (var r in AuditActions.RenamedActions)
        {
            var mine = got.Where(e => e.Target == r.Old).ToList();
            Check(mine.Count == 2 && mine.All(e => e.Action == r.New && (r.Key == null || Data(e).GetValueOrDefault(r.Key) == r.Value))
                && mine.Count(e => Data(e).GetValueOrDefault("from") == "1,2,3,0") == 1, $"{r.Old} became {r.New} and kept its data");
        }
        Check(got.Count(e => e.Action == AuditActions.PlayerKill && e.Target == "Amy") == 1 && got.Count(e => e.Action == AuditActions.PlayerDamage && e.Target == "Amy") == 1
            && got.Count(e => e.Action == AuditActions.EntityKill && e.Target == "game:wolf") == 1 && got.Count(e => e.Action == AuditActions.EntityDamage && e.Target == "game:wolf") == 1,
            "fights between players got their own actions, those with animals kept theirs");
        Check(got.Count == rows.Count + 1 && got.Count(e => e.Action == AuditActions.DeadMove) == 11, "no entry was lost");
        Check(db.Query(new AuditQueryRequest { Actions = { AuditActions.DeadMove } }, 500, CancellationToken.None).Entries.Count == 11, "the new action's filter finds the converted entries");
    }

    /// <summary>
    /// The item filter's three ways: a walk per code (few codes), the codes' entries sorted (many codes, few stacks),
    /// and a walk of the entries (many codes, many stacks). 21000 entries with 120 granite codes reach all three.
    /// </summary>
    static void TestCommonItem()
    {
        var db = new AuditDatabase(TempDb());
        db.Initialize();
        const int count = 21_000;
        string Code(int i) => i == 5 ? "game:diamond" : "game:stone-granite-" + (i % 120);
        string Action(int i) => i % 3 == 0 ? AuditActions.BlockPlace : AuditActions.BlockBreak;
        using (var w = db.OpenWriter())
        {
            var batch = new List<AuditRecord>();
            for (int i = 0; i < count; i++) batch.Add(Rec(Action(i), "uid-a", "A", 1_000_000 + i * 1000L, itemCode: Code(i)));
            w.Write(batch);
        }
        // A fresh database numbers the entries from 1, in insert order
        List<long> Expected(System.Func<int, bool> match) => Enumerable.Range(0, count).Where(match).Select(i => (long)i + 1).Reverse().ToList();
        List<long> AllPages(AuditQueryRequest q)
        {
            var ids = new List<long>();
            do
            {
                var page = db.Query(q, 500, CancellationToken.None);
                ids.AddRange(page.Entries.Select(e => e.Id));
                q.BeforeId = page.NextBeforeId;
            } while (q.BeforeId != 0);
            return ids;
        }

        // 120 codes and more stacks than ItemSetRows: walks the entries, until the pages left hold few enough to sort
        Check(AllPages(new AuditQueryRequest { ItemCode = "STONE", Limit = 500 }).SequenceEqual(Expected(i => i != 5)),
            "common item over many codes pages through every match once, newest first");
        var places = db.Query(new AuditQueryRequest { ItemCode = "granite", Actions = { AuditActions.BlockPlace } }, 500, CancellationToken.None);
        Check(places.Entries.Count == 500 && places.Entries.All(e => e.Action == AuditActions.BlockPlace), "common item combined with an action");
        // Few stacks inside the window: the codes' entries are sorted
        var window = db.Query(new AuditQueryRequest { ItemCode = "stone", FromMs = 1_000_000 + 100_000, ToMs = 1_000_000 + 109_000 }, 500, CancellationToken.None);
        Check(window.Entries.Count == 10, "common item inside a time range");
        // granite-7 and granite-70..79: eleven codes, each walked on its own
        static bool Granite7(int i) => i != 5 && (i % 120 == 7 || i % 120 / 10 == 7);
        Check(AllPages(new AuditQueryRequest { ItemCode = "granite-7", Actions = { AuditActions.BlockPlace }, Limit = 50 })
            .SequenceEqual(Expected(i => Granite7(i) && i % 3 == 0)), "a few codes with an action page through every match once, newest first");
        Check(AllPages(new AuditQueryRequest { ItemCode = "granite-7", Limit = 50 }).SequenceEqual(Expected(Granite7)), "a few codes page through every match once");
        var diamond = db.Query(new AuditQueryRequest { ItemCode = "diamond" }, 500, CancellationToken.None);
        Check(diamond.Entries.Count == 1 && diamond.Entries[0].Stacks[0].Code == "game:diamond", "rare item among common ones");

        // Several items at once, as the item menu sends them: exact codes and patterns, matched together
        static bool Granite(int i, int n) => i != 5 && i % 120 == n;
        Check(AllPages(new AuditQueryRequest { ItemCodes = { "game:stone-granite-7" }, Limit = 50 }).SequenceEqual(Expected(i => Granite(i, 7))),
            "an exact code matches only that code, not the codes it is the start of");
        Check(AllPages(new AuditQueryRequest { ItemCodes = { "game:stone-granite-7", "game:diamond" }, Limit = 50 }).SequenceEqual(Expected(i => Granite(i, 7) || i == 5)),
            "two exact codes page through both items' entries once");
        Check(db.Query(new AuditQueryRequest { ItemCodes = { "game:stone" } }, 500, CancellationToken.None).Entries.Count == 0
            && db.Query(new AuditQueryRequest { ItemCodes = { "game:stone-granite-999" } }, 500, CancellationToken.None).Entries.Count == 0,
            "an exact code never stored matches nothing");
        Check(AllPages(new AuditQueryRequest { ItemPatterns = { "granite-7", "DIAMOND" }, Limit = 50 }).SequenceEqual(Expected(i => Granite7(i) || i == 5)),
            "two patterns match every code containing either, ignoring case");
        Check(AllPages(new AuditQueryRequest { ItemCodes = { "game:stone-granite-70" }, ItemPatterns = { "granite-7" }, Limit = 50 }).SequenceEqual(Expected(Granite7)),
            "an exact code inside a pattern's matches gives each entry once");
        Check(AllPages(new AuditQueryRequest { ItemCode = "diamond", ItemPatterns = { "granite-70" }, Limit = 50 }).SequenceEqual(Expected(i => Granite(i, 70) || i == 5)),
            "the old single item code still counts as a pattern");
        // 120 exact codes: more than are walked one by one, with more stacks than are sorted, so the entries are walked
        var allGranite = new AuditQueryRequest { Limit = 500 };
        for (int n = 0; n < 120; n++) allGranite.ItemCodes.Add("game:stone-granite-" + n);
        Check(AllPages(allGranite).SequenceEqual(Expected(i => i != 5)), "many exact codes page through every match once, newest first");
        var tooMany = new AuditQueryRequest { ItemPatterns = { "a1", "a2", "a3", "a4", "a5", "a6", "a7", "a8", "a9", "a10", "diamond" } };
        Check(db.Query(tooMany, 500, CancellationToken.None).Entries.Count == 0, "patterns past the most a query uses are ignored");

        // The item menu's list of logged codes: all of them first, then only the ones added since
        var logged = db.LoggedStackCodes(0);
        Check(logged.From == 0 && logged.Codes.Count == 121 && logged.Codes.Contains("game:diamond"), "logged codes are every stored code once");
        Check(db.LoggedStackCodes(121).Codes.Count == 0, "nothing new to send");
        using (var w = db.OpenWriter()) w.Write(new[] { Rec(AuditActions.BlockBreak, "uid-a", "A", 1_000_000 + count * 1000L, itemCode: "game:ingot-gold") });
        var added = db.LoggedStackCodes(121);
        Check(added.From == 121 && added.Codes.SequenceEqual(new[] { "game:ingot-gold" }), "a code stored later is sent on its own");
        Check(db.LoggedStackCodes(500).From == 0, "a client knowing more codes than there are gets the whole list");
    }

    /// <summary>A record without the player's name (they are offline) keeps the name already stored, and lost names come back.</summary>
    static void TestPlayerNames()
    {
        var db = new AuditDatabase(TempDb());
        db.Initialize();
        using (var w = db.OpenWriter())
        {
            w.Write(new[] { Rec("x", "u1", "Alice", 1), Rec("x", "u1", null, 2), Rec("x", "u1", "u1", 3), Rec("x", "u2", null, 4) });
            Check(w.PlayerNames()["u1"] == "Alice", "a record without a name keeps the player's stored name");
            Check(w.PlayerNames()["u2"] == "u2", "a player never named is stored by uid");
        }
        // A new writer has nothing cached, like after a server restart
        using (var w = db.OpenWriter())
        {
            w.Write(new[] { Rec("x", "u1", null, 5) });
            Check(w.PlayerNames()["u1"] == "Alice", "the stored name is also kept after a restart");
            w.Write(new[] { Rec("x", "u1", "Alicia", 6) });
            Check(w.PlayerNames()["u1"] == "Alicia", "a renamed player gets the new name");
            w.Write(new[] { Rec("x", "u3", null, 7), Rec("x", "u3", "Carol", 8) });
            Check(w.PlayerNames()["u3"] == "Carol", "a player stored by uid gets their name once it is known");

            var names = new Dictionary<string, string> { ["u1"] = "Old", ["u2"] = "Bob", ["u9"] = "Nobody" };
            Check(w.NameUnnamedPlayers(names) == 1 && w.PlayerNames()["u2"] == "Bob", "a lost name is restored");
            Check(w.PlayerNames()["u1"] == "Alicia" && !w.PlayerNames().ContainsKey("u9"), "restoring names leaves the other players alone");
            w.Write(new[] { Rec("x", "u2", null, 9) });
            Check(w.PlayerNames()["u2"] == "Bob" && w.NameUnnamedPlayers(names) == 0, "a restored name stays");
        }
    }

    static void TestWriter()
    {
        var db = new AuditDatabase(TempDb());
        db.Initialize();
        var config = new AuditConfig { WriteIntervalMs = 20, WriteBatchSize = 500, MaxQueuedRecords = 100_000, RetentionDays = 0 };
        var writer = new AuditWriter(config, new NullLogger());

        // Records queued before the savegame (db) is known must not be lost
        for (int i = 0; i < 1000; i++) writer.Enqueue(Rec("test.early", "u", "U", i));
        writer.Start(db);

        var sw = Stopwatch.StartNew();
        var threads = Enumerable.Range(0, 4).Select(t => new Thread(() =>
        {
            for (int i = 0; i < 5000; i++) writer.Enqueue(Rec("test.concurrent", "u" + t, "U" + t, i));
        })).ToList();
        threads.ForEach(t => t.Start());
        threads.ForEach(t => t.Join());
        double enqueueMs = sw.Elapsed.TotalMilliseconds;
        writer.Dispose();

        Check(writer.Dropped == 0, "no records dropped");
        Check(db.CountEntries() == 21_000, "writer flushed everything on dispose");
        Console.WriteLine($"      (enqueue of 20000 records from 4 threads took {enqueueMs:0} ms)");

        // Overflow drops the oldest instead of blocking
        var small = new AuditWriter(new AuditConfig { MaxQueuedRecords = 1000 }, new NullLogger());
        for (int i = 0; i < 1500; i++) small.Enqueue(Rec("x", null, null, i));
        Check(small.Dropped == 500 && small.Queued == 1000, "full queue drops oldest and counts them");
        small.Dispose();
    }

    static void TestLogParsing()
    {
        var log = new ListLog();
        var players = new ConcurrentDictionary<string, string>();
        players["Bob"] = "uid-bob";
        players["Bob the Builder"] = "uid-bob2";
        var config = new AuditConfig { CaptureVanillaBuildLog = true };
        var logger = new NullLogger();
        using var capture = new CaptureLog(logger, log, config, "auditmanager", players);

        logger.Audit("{0} Took {1}x{2} from {3} at {4}.", "Bob the Builder", 3, "game:bread", "Shelf", "512000, 110, 511990");
        var r = log.Records.Last();
        Check(r.Action == AuditActions.VanillaAudit && r.ActorUid == "uid-bob2", "longest matching player name wins");
        Check(r.HasPosition && r.X == 512000 && r.Y == 110 && r.Z == 511990, "position parsed from audit line");

        // A container on a mount opened or closed: the "Opened container" row covers it, once that capture is patched in
        int beforeBag = log.Records.Count;
        CaptureLog.AttachedOpenRecorded = true;
        logger.Audit("{0} opened held bag inventory ({3}) on entity {1}/{2}", "Bob", 42, "Elk", "mountedbaginv-6-42");
        logger.Audit("{0} closed held bag inventory {3} on entity {1}/{2}", "Bob", 42, "Elk", "mountedbaginv-6-42");
        Check(log.Records.Count == beforeBag, "held bag open and close lines left out when the open is recorded");
        CaptureLog.AttachedOpenRecorded = false;
        logger.Audit("{0} opened held bag inventory ({3}) on entity {1}/{2}", "Bob", 42, "Elk", "mountedbaginv-6-42");
        Check(log.Records.Count == beforeBag + 1 && log.Records.Last().ActorUid == "uid-bob", "held bag line kept without the open capture");

        logger.Audit("Handling command for {0} /{1} {2}", "Bob", "giveitem", "game:ingot-gold 5");
        r = log.Records.Last();
        Check(r.Action == AuditActions.Command && r.ActorUid == "uid-bob" && r.Text == "/giveitem game:ingot-gold 5", "command line becomes a command entry");

        int before = log.Records.Count;
        logger.Audit("{0} moved {1}x{4} from {2} to {3}", "Bob", 5, "hotbar-x", "chest-1", "game:stone");
        Check(log.Records.Count == before, "inventory move lines skipped (structured capture has them)");

        logger.Audit("[auditmanager] Bob took a copy");
        Check(log.Records.Count == before, "own mod lines skipped");

        logger.Audit("[othermod] {0} did a thing at {1}", "Bob", "1, 2, 3 : 1");
        r = log.Records.Last();
        Check(r.Action == AuditActions.ModAudit && r.Target == "othermod" && r.ActorUid == "uid-bob" && r.Dimension == 1, "other mods' audit lines attributed and tagged");

        // InventoryManager's lines: left out only once their row is recorded
        before = log.Records.Count;
        CaptureInventoryManager.Suppressing = true;
        logger.Audit("[playerinventorymanager] {0} took 3x game:ingot-iron from Al's bags (uid-al)", "Bob");
        logger.Audit("[othermod] {0} took a thing", "Bob");
        CaptureInventoryManager.Suppressing = false;
        Check(log.Records.Count == before + 1 && log.Records.Last().Target == "othermod", "InventoryManager's lines skipped while its action is recorded as a row");
        logger.Audit("[playerinventorymanager] {0} took 3x game:ingot-iron from Al's bags (uid-al)", "Bob");
        Check(log.Records.Count == before + 2 && log.Records.Last() is { Action: AuditActions.ModAudit, ActorUid: "uid-bob" }, "InventoryManager's lines kept when its capture is off");

        // What moved between two counts of a player's items (a stack is told from others by its class here)
        static ItemStack Item(EnumItemClass kind) => new() { Class = kind };
        ItemStack bagA = Item(EnumItemClass.Item), bagB = Item(EnumItemClass.Item), rock = Item(EnumItemClass.Block), rocks = Item(EnumItemClass.Block);
        CaptureInventoryManager.Counted Count(string part, ItemStack stack, int size) => new(part, stack, size);
        (CaptureInventoryManager.Moved Taken, CaptureInventoryManager.Moved Put) Moves(CaptureInventoryManager.Counted[] was, CaptureInventoryManager.Counted[] now)
            => CaptureInventoryManager.Compare(was.ToList(), now.ToList(), (x, y) => x.Class == y.Class);
        var moves = Moves(new[] { Count("bags", bagA, 1), Count("bags", bagB, 1), Count("bags", rock, 5) }, new[] { Count("bags", bagA, 1), Count("bags", rock, 5) });
        Check(moves.Put.Stacks.Count == 0 && moves.Taken.Stacks.Count == 1 && ReferenceEquals(moves.Taken.Stacks[0].Stack, bagB) && moves.Taken.Stacks[0].Quantity == 1,
            "of two alike the one that is gone was taken");
        moves = Moves(new[] { Count("hotbar", rock, 60) }, new[] { Count("hotbar", rock, 64), Count("bags", rocks, 6) });
        Check(moves.Taken.Stacks.Count == 0 && moves.Put.Stacks.Count == 1 && moves.Put.Stacks[0].Quantity == 10 && moves.Put.Parts.SequenceEqual(new[] { "hotbar", "bags" }),
            "one item put into several inventories is one stack");
        moves = Moves(new[] { Count("bags", rock, 5) }, new[] { Count("hotbar", rock, 5) });
        Check(moves.Taken.Parts.SequenceEqual(new[] { "bags" }) && moves.Put.Parts.SequenceEqual(new[] { "hotbar" }), "an item moved inside the player's inventories came out of one and went into the other");
        moves = Moves(new[] { Count("bags", rock, 5), Count("bags", bagA, 1) }, new[] { Count("bags", bagA, 1), Count("bags", rocks, 5) });
        Check(moves.Taken.Stacks.Count + moves.Put.Stacks.Count == 0, "items in other slots of the same inventory didn't move");

        // Dead's lines name the corpse by its id and mostly have no prefix: left out only while a patched Dead method runs
        const string Corpse = "corpse 1b4e28ba-2fa1-11d2-883f-0016d3cca427";
        before = log.Records.Count;
        CaptureDead.scope = new CaptureDead.Scope();
        logger.Audit("{0} looted all from {1}'s " + Corpse, "Bob", "Al");
        logger.Audit("[dead] {0} carved into {1}'s " + Corpse + ": {2}", "Bob", "Al", "thief");
        logger.Audit("[dead] {0} created " + Corpse + " of {1} at {2}", "Bob", "Al", "1, 2, 3");
        Check(log.Records.Count == before, "Dead's lines skipped while its action is recorded as a row");
        logger.Audit("{0} found a corpse in the woods", "Bob");
        Check(log.Records.Count == before + 1, "other lines in between are kept");
        CaptureDead.scope = null;
        logger.Audit("{0} looted all from {1}'s " + Corpse, "Bob", "Al");
        Check(log.Records.Count == before + 2 && log.Records.Last() is { Action: AuditActions.VanillaAudit, ActorUid: "uid-bob" }, "Dead's lines kept when its capture is off");

        // Downed's lines have no prefix: each is left out only once its row is recorded
        string[] downedLines =
        {
            "Al (uid-al) was downed by Bob (uid-bob) at 1, 2, 3", "Al (uid-al) was downed by the environment (Gravity) at 1, 2, 3",
            "Al (uid-al) was revived by Bob (uid-bob) at 1, 2, 3", "Al (uid-al) was executed by console user at 1, 2, 3",
            "Al (uid-al) bled out and did not choose PvE at 1, 2, 3", "Al (uid-al) bled out and chose PvP at 1, 2, 3",
            "Al (uid-al) bled out from PvP damage and got no choice at 1, 2, 3", "Al (uid-al) death decision resolved to survival via timeout at 1, 2, 3",
        };
        before = log.Records.Count;
        CaptureDowned.scope = new CaptureDowned.Scope { Covered = true };
        foreach (string line in downedLines) logger.Audit(line);
        Check(log.Records.Count == before, "Downed's lines skipped once their row is recorded");
        logger.Audit("{0} bled the trough dry", "Bob");
        Check(log.Records.Count == before + 1, "other lines logged meanwhile are kept");
        before = log.Records.Count;
        CaptureDowned.scope = new CaptureDowned.Scope();
        logger.Audit(downedLines[0]);
        CaptureDowned.scope = null;
        foreach (string line in downedLines) logger.Audit(line);
        Check(log.Records.Count == before + 1 + downedLines.Length, "Downed's lines kept when no row has them, or its capture is off");

        logger.Chat("0 | Bob: hello {world}");
        r = log.Records.Last();
        Check(r.Action == AuditActions.Chat && r.ActorUid == "uid-bob" && r.Text == "hello {world}", "chat line parsed (braces with no args kept)");
        CaptureLog.Speaking = new CaptureLog.Speaker("uid-bob", "Bob", 7);
        var said = capture.Parse(EnumLogType.Chat, "<font color=\"#ff0000\"><strong>Old Tom</strong></font> says \"1 &lt; 2\"")!;
        Check(said.ActorUid == "uid-bob" && said.ActorName == "Bob" && said.Target == "group 7" && said.Text == "Old Tom says \"1 &lt; 2\"", "a chat mod's line is the speaker's, under their account");
        said = capture.Parse(EnumLogType.Chat, "7 | Alice: it was me")!;
        Check(said.ActorUid == "uid-bob" && said.Text == "7 | Alice: it was me", "a message typed to look like another player's line stays the speaker's");
        said = capture.Parse(EnumLogType.Chat, "7 | Bob: hello")!;
        Check(said.ActorUid == "uid-bob" && said.Target == "group 7" && said.Text == "hello", "the game's own line is read as before while its message is handled");
        CaptureLog.Speaking = null;

        logger.Notification("not captured");
        Check(log.Records.Last() == r, "other log types ignored");

        before = log.Records.Count;
        logger.Audit("Player {0} killed {1} at {2}", "Bob", "game:wolf", "1, 2, 3");
        logger.Audit("{0} joined.", "Bob");
        logger.Audit("{0} died. Death message: {1}", "Bob", "Player Bob got killed by a wolf");
        logger.Audit("{0} killed {1}, with item (if any): {2}", "Bob", "Bob the Builder", "game:spear");
        Check(log.Records.Count == before, "kill, join and death lines skipped while their structured capture is on");

        before = log.Records.Count;
        logger.Audit("{0} at {1} got {2}/{3} damage {4} {5} by {6}", "Alice", "1, 2, 3", 3.5f, 5f, "piercingattack", "game:spear-copper", "Bob");
        Check(log.Records.Count == before, "player on player damage line skipped while the damage capture is on");
        config.CaptureEntityDamage = false;
        logger.Audit("{0} at {1} got {2}/{3} damage {4} {5} by {6}", "Alice", "1, 2, 3", 3.5f, 5f, "piercingattack", "hands", "Bob");
        Check(log.Records.Count == before + 1, "player on player damage line kept when the damage capture is off");
        config.CaptureEntityDamage = true;

        config.CaptureEntityKills = false;
        config.CaptureSessions = false;
        logger.Audit("Player {0} killed {1} at {2}", "Bob", "wolf", "1.5, 2.25, -3.75");
        r = log.Records.Last();
        Check(r.ActorUid == "uid-bob" && r.X == 1 && r.Z == -4, "'Player X' prefix and decimal positions");
        logger.Audit("{0} joined.", "Bob");
        Check(log.Records.Last().Text == "Bob joined.", "covered lines kept when their capture is off");
        config.CaptureEntityKills = true;
        config.CaptureSessions = true;

        // Lines a structured row covers
        before = log.Records.Count;
        logger.Audit("{0} placed a chute at {1}", "Bob", "1, 2, 3");
        logger.Audit("{0} broke container {1} at {2} dropped: 4x game:stone-granite, ", "Bob", "game:chest-east", "1, 2, 3");
        logger.Audit("Kicking player {0} for being inactive for {1} seconds", "Bob", 600);
        Check(log.Records.Count == before, "chute, broken container and AFK kick lines skipped while their capture is on");
        Check(capture.Parse(EnumLogType.Build, "Bob placed game:cobblestone-granite at 1, 2, 3") == null
            && capture.Parse(EnumLogType.Build, "Bob placed game:soil [pre: game:grass] at 1, 2, 3") == null
            && capture.Parse(EnumLogType.Build, "Bob removed game:cobblestone-granite at 1, 2, 3") == null,
            "build log place/remove lines skipped while the block capture is on");
        Check(capture.Parse(EnumLogType.Build, "Bob added chisel material game:rock-granite at 1, 2, 3") is { Action: AuditActions.VanillaAudit } build && build.Data?["log"] == "build",
            "chisel build lines are kept, as server log lines that say which log");
        logger.Audit(" broke container {0} at {1} dropped: 1x game:stone-granite, ", "game:chest-east", "1, 2, 3");
        Check(log.Records.Count == before + 1 && log.Records.Last().ActorUid == null, "a container broken without a player is kept");

        // Vanilla lines that are actions of their own
        logger.Audit("{0} was banned by {1} until {2}. Reason: {3}", "Bob the Builder", "Bob", "2026-12-01", "griefing");
        r = log.Records.Last();
        Check(r.Action == AuditActions.AdminBan && r.ActorUid == "uid-bob" && r.Target == "Bob the Builder", "ban: the admin is the actor, the banned player the target");
        logger.Audit("{0} put {1} into game mode {2}", "Bob", "Bob the Builder", "Creative");
        r = log.Records.Last();
        Check(r.Action == AuditActions.AdminGameMode && r.ActorUid == "uid-bob" && r.Target == "Bob the Builder", "game mode of another player");
        logger.Audit("{0} put himself into game mode {1}", "Bob", "Creative");
        Check(log.Records.Last().Action == AuditActions.AdminGameMode && log.Records.Last().Target == "Bob", "own game mode");
        logger.Audit("{0} kicks {1}. Reason: {2}", "Bob", "Bob the Builder", "spam");
        Check(log.Records.Last().Action == AuditActions.AdminKick && log.Records.Last().Target == "Bob the Builder", "kick by an admin");
        logger.Audit("Player {0} granted {1} the privilege {2}", "Bob", "Bob the Builder", "build");
        Check(log.Records.Last().Action == AuditActions.AdminPrivilege && log.Records.Last().ActorUid == "uid-bob", "privilege grant");
        logger.Audit("{0} bought 8xgame:flaxfibers at trader {1} and payed 6 RG", "Bob", "1, 2, 3");
        r = log.Records.Last();
        Check(r.Action == AuditActions.Trade && r.ActorUid == "uid-bob" && r.X == 1, "trader line is a trade");
        logger.Audit("{0} placed an auction of 4xgame:flaxfibers for 10 RG, deposit 1 RG lasting 24h Id: 7", "Bob");
        Check(log.Records.Last().Action == AuditActions.Auction, "auction line is an auction");

        // Player names and positions in other places
        logger.Audit("Teleporting player {0} from {1} to {2}", "Bob", "1, 2, 3", "4, 5, 6");
        r = log.Records.Last();
        Check(r.ActorUid == "uid-bob" && r.X == 1 && r.Z == 3, "a player named inside the line, and a 'from' position");
        logger.Audit("{0} Picked up 1x{1} at {2}.", "Bob", "game:armorstand", "XYZ: 1,5/2/3,75, YPR 0/0/0, Dim 2");
        r = log.Records.Last();
        Check(r.HasPosition && r.X == 1 && r.Y == 2 && r.Z == 3 && r.Dimension == 2, "entity positions (any decimal mark) are read");

        logger.Audit("Broken format {0} {1}", "only-one");
        Check(log.Records.Last().Text!.Contains("Broken format"), "bad format strings never throw");
    }

    static AuditRecord At(string action, string uid, int x, int y, int z, string? target = null)
        => AuditRecord.Create(action).By(uid, uid == "uid-bob" ? "Bob" : uid).At(x, y, z).WithTarget(target);

    private sealed class FakeClient { }
    private sealed class VanillaServer
    {
        public void DisconnectPlayer(FakeClient client, string? othersKickmessage = null, string? hisKickMessage = null) { }
    }
    /// <summary>The overloads Stratum's ServerMain has.</summary>
    private sealed class StratumServer
    {
        public void DisconnectPlayer(FakeClient client, string? othersKickmessage = null, string? hisKickMessage = null) => DisconnectPlayer(client, othersKickmessage, hisKickMessage, false);
        private void DisconnectPlayer(FakeClient client, string? othersKickmessage, string? hisKickMessage, bool hisKickMessageIsScreen) { }
        internal void DisconnectPlayer(FakeClient client, object message) => DisconnectPlayer(client, null, null, true);
    }

    /// <summary>A vanilla audit line as CaptureLog turns it into a record.</summary>
    /// <summary>Vanilla writes three audit lines in the server's language, which must still be recognized.</summary>
    static void TestTranslatedLogLines()
    {
        const string Death = "{0} died. Death message: {1}", Kill = "{0} killed {1}, with item (if any): {2}", Config = "{0} changes server config {1} to {2}.";
        // The game's own German and Japanese; "xx" has none, so the game falls back to English
        var languages = new Dictionary<string, Dictionary<string, string>>
        {
            ["en"] = new() { [Death] = Death, [Kill] = Kill, [Config] = Config },
            ["de"] = new()
            {
                [Death] = "{0} ist gestorben. Todesnachricht: {1}", [Kill] = "{0} tötete {1}, mit Gegenstand (wenn verwendet): {2}",
                [Config] = "{0} ändert Server Konfiguration {1} zu {2}.",
            },
            ["ja"] = new()
            {
                [Death] = "{0} は死にました。ダイイングメッセージ： {1}", [Kill] = "{0} が {1} を殺しました。凶器（もしあれば）：{2}",
                [Config] = "{0} がサーバー設定 {1} を {2} に変更しました。",
            },
            ["xx"] = new() { ["other"] = "other" },
        };
        var players = new ConcurrentDictionary<string, string>();
        players["Bob"] = "uid-bob";
        players["Alice"] = "uid-alice";
        string assets = Path.Combine(Path.GetTempPath(), "auditmanager-lang-" + Guid.NewGuid().ToString("N"));
        string? before = Lang.CurrentLocale;
        try
        {
            Directory.CreateDirectory(Path.Combine(assets, "game", "lang"));
            foreach (var (code, entries) in languages)
            {
                File.WriteAllText(Path.Combine(assets, "game", "lang", code + ".json"), Newtonsoft.Json.JsonConvert.SerializeObject(entries));
                var service = new TranslationService(code, new NullLogger());
                service.PreLoad(assets);
                Lang.AvailableLanguages[code] = service;
            }
            foreach (string code in languages.Keys)
            {
                Lang.ChangeLanguage(code);
                var log = new ListLog();
                var config = new AuditConfig();
                var logger = new NullLogger();
                using var capture = new CaptureLog(logger, log, config, "auditmanager", players);
                if (languages[code].ContainsKey(Death)) Check(Lang.Get(Death, "Bob", "x") == string.Format(languages[code][Death], "Bob", "x"), code + ": test language is in use");
                logger.Audit(Lang.Get(Death, "Bob", ""));
                logger.Audit(Lang.Get(Death, "Bob", "Player Bob got killed by a wolf"));
                logger.Audit(Lang.Get(Kill, "Bob", "Alice", null!));
                logger.Audit(Lang.Get(Kill, "Bob", "Alice", "game:spear"));
                Check(log.Records.Count == 0, code + ": death and kill lines skipped while their capture is on");
                config.CaptureDeaths = config.CaptureEntityKills = false;
                logger.Audit(Lang.Get(Death, "Bob", "x"));
                logger.Audit(Lang.Get(Kill, "Bob", "Alice", "game:spear"));
                Check(log.Records.Count == 2, code + ": death and kill lines kept when no capture records them");
                logger.Audit(Lang.Get(Config, "Player Bob", "MaxClients", 20));
                var r = log.Records.Last();
                Check(r.Action == AuditActions.AdminConfig && r.ActorUid == "uid-bob" && r.ActorName == "Bob", code + ": server config change has its action and admin");
                logger.Audit("{0} tried to interact with a block out of range.", "Bob");
                Check(log.Records.Last().Action == AuditActions.VanillaAudit, code + ": other lines are still plain ones");
            }
        }
        finally
        {
            foreach (string code in languages.Keys) Lang.AvailableLanguages.Remove(code);
            Lang.ChangeLanguage(before!);
            Directory.Delete(assets, true);
        }
    }

    static void TestDiskSpace()
    {
        var mounts = new[] { "/", "/srv", "/srv/game/", "/tmp" };
        Check(DiskSpace.MountOf("/srv/game/data", mounts) == "/srv/game", "the closest mount is the folder's disk");
        Check(DiskSpace.MountOf("/srv/game", mounts) == "/srv/game", "a mount point is its own disk");
        Check(DiskSpace.MountOf("/srv/gamedata", mounts) == "/srv", "a mount's name as a prefix is not that mount");
        Check(DiskSpace.MountOf("/home/vs", mounts) == "/", "a folder under no other mount is on the root disk");
        string db = Path.Combine(Path.GetTempPath(), "audit.db");
        Check(DiskSpace.Shortage(db, 1) == null, "a tiny database fits");
        Check(DiskSpace.Shortage(db, long.MaxValue / 8) is { } s && s.Needed == long.MaxValue / 8 * 2 && s.Free > 0, "one far too large does not, needing twice its size on one disk");
    }

    static AuditRecord Line(CaptureLog capture, string format, params object[] args)
        => capture.Parse(EnumLogType.Audit, CaptureLog.Format(format, args)) ?? throw new Exception("line skipped: " + format);

    static void TestInteractionMerge()
    {
        var log = new FrameLog();
        var players = new ConcurrentDictionary<string, string>();
        players["Bob"] = "uid-bob";
        players["Alice"] = "uid-alice";
        var logger = new NullLogger();
        using var capture = new CaptureLog(logger, log, new AuditConfig(), "auditmanager", players);
        var pile = new Vintagestory.API.MathTools.BlockPos(10, 20, 30);

        // Firewood onto a pile: vanilla's line, "Used block" and the structured put
        Check(InteractionFrame.Begin(log, null, "uid-bob", pile), "frame opens");
        Check(!InteractionFrame.Begin(log, null, "uid-bob", pile), "frames don't nest");
        logger.Audit("{0} Put {1}x{2} into Ground storage at {3}.", "Bob", 2, "game:firewood", "10, 20, 30");
        log.Record(At(AuditActions.BlockUse, "uid-bob", 10, 20, 30, "game:groundstorage"));
        log.Record(At(AuditActions.GroundPut, "uid-bob", 10, 20, 30, "game:groundstorage").Qty(2));
        Check(log.Records.Count == 0, "rows held while the action runs");
        InteractionFrame.End();
        Check(log.Records.Count == 1 && log.Records[0].Action == AuditActions.GroundPut, "put on the ground is one row");

        // A full pile passes the click on and starts a new pile above: "Placed block" folds into the put
        log.Records.Clear();
        InteractionFrame.Begin(log, null, "uid-bob", pile);
        logger.Audit("{0} Put {1}x{2} into new Ground storage at {3}.", "Bob", 2, "game:firewood", "10, 21, 30");
        log.Record(At(AuditActions.BlockPlace, "uid-bob", 10, 21, 30, "game:groundstorage").WithData("replaced", "game:tallgrass"));
        log.Record(At(AuditActions.BlockUse, "uid-bob", 10, 20, 30, "game:groundstorage"));
        log.Record(At(AuditActions.GroundPut, "uid-bob", 10, 21, 30, "game:groundstorage").Qty(2));
        logger.Audit("{0} Took {1}x{2} from Shelf at {3}.", "Alice", 1, "game:bread", "0, 0, 0");
        InteractionFrame.End();
        var put = log.Records.FirstOrDefault(r => r.Action == AuditActions.GroundPut);
        Check(log.Records.Count == 2 && put?.Data?["new"] == "true" && put.Data["replaced"] == "game:tallgrass",
            "new pile: one put row marked new, other players' lines kept");

        log.Records.Clear();
        // A bag clicked to take it back, without room for it: it fell, which is the row (with block use capture off, the removal was recorded too)
        InteractionFrame.Begin(log, null, "uid-bob", pile);
        log.Record(At(AuditActions.BlockBreak, "uid-bob", 10, 20, 30, "mod:bag-placed"));
        log.Record(At(AuditActions.BlockUse, "uid-bob", 10, 20, 30, "mod:bag-placed").WithData("became", "game:air"));
        log.Record(At(AuditActions.BlockBreak, "uid-bob", 10, 20, 30, "mod:bag-placed").WithData(InteractionFrame.NoRoomKey, "true"));
        InteractionFrame.End();
        Check(log.Records.Count == 1 && log.Records[0].Action == AuditActions.BlockBreak && log.Records[0].Data!.ContainsKey(InteractionFrame.NoRoomKey), "a bag that fell when taken back is one row");

        // Taking the last item: the pile's "Broke block" folds into the take
        log.Records.Clear();
        InteractionFrame.Begin(log, null, "uid-bob", pile);
        log.Record(At(AuditActions.BlockBreak, "uid-bob", 10, 21, 30, "game:groundstorage"));
        log.Record(At(AuditActions.GroundTake, "uid-bob", 10, 21, 30, "game:groundstorage").Qty(2));
        InteractionFrame.End();
        Check(log.Records.Count == 1 && log.Records[0].Action == AuditActions.GroundTake && log.Records[0].Data?["became"] == "game:air", "emptied pile: one take-from-ground row");
        // /downed make|revive|execute: the admin's row takes in the command
        foreach (string action in new[] { AuditActions.DownedKnock, AuditActions.DownedRevive, AuditActions.DownedExecute })
        {
            log.Records.Clear();
            InteractionFrame.Begin(log, null, "uid-bob");
            log.Record(At(AuditActions.Command, "uid-bob", 0, 0, 0).WithText("/downed x Alice"));
            log.Record(At(action, "uid-bob", 10, 20, 30, "Alice"));
            InteractionFrame.End();
            Check(log.Records.SingleOrDefault() is { } d && d.Action == action && d.Data?["command"] == "/downed x Alice", action + " by command is one row");
        }
        // A message said with a command: one chat row
        log.Records.Clear();
        InteractionFrame.Begin(log, null, "uid-bob");
        log.Record(At(AuditActions.Command, "uid-bob", 0, 0, 0).WithText("/me waves"));
        log.Record(At(AuditActions.Chat, "uid-bob", 0, 0, 0).WithText("Old Tom waves"));
        InteractionFrame.End();
        Check(log.Records.SingleOrDefault() is { Action: AuditActions.Chat, Text: "Old Tom waves" } me && me.Data?["command"] == "/me waves", "a message said with a command is one chat row");
        // CarryOn: its log line for a carry folds into the structured row; a drop's line says what became of the block
        log.Records.Clear();
        InteractionFrame.Begin(log, null, "uid-bob");
        log.Record(At(AuditActions.CarryPickup, "uid-bob", 511025, 111, 512045, "game:chest-east"));
        logger.Audit("[carryon] {0} picked up block {1} at {2}", "Bob", "chest-east", "511025, 111, 512045");
        InteractionFrame.End();
        Check(log.Records.Count == 1 && log.Records[0].Action == AuditActions.CarryPickup, "a CarryOn pickup is one row");
        log.Records.Clear();
        InteractionFrame.Begin(log, null, "uid-bob");
        logger.Audit("[carryon] Player {0}  placed down  block {1} at {2}", "Bob", "chest-east", "511029, 111, 512053");
        log.Record(At(AuditActions.CarryPlace, "uid-bob", 511029, 111, 512053, "game:chest-east"));
        InteractionFrame.End();
        Check(log.Records.Count == 1 && log.Records[0].Action == AuditActions.CarryPlace, "a CarryOn placement is one row");
        log.Records.Clear();
        InteractionFrame.Begin(log, null, "uid-bob");
        log.Record(At(AuditActions.CarryDrop, "uid-bob", 5, 6, 7, "game:chest-east")
            .Stack(Data("game:chest-east", 1, AuditStackRole.Dropped)).Stack(Data("game:bread", 4, AuditStackRole.Dropped)));
        logger.Audit("[carryon] Player {0} dropped carried block {1} at {2} and it was destroyed dropping {3} items.", "Bob", "game:chest-east", "5, 6, 7", 4);
        InteractionFrame.End();
        var carryDrop = log.Records.SingleOrDefault();
        Check(carryDrop?.Data?["outcome"] == "destroyed" && carryDrop.Stacks[0].Role == AuditStackRole.Consumed && carryDrop.Stacks[1].Role == AuditStackRole.Dropped,
            "a carried block destroyed when dropped: one row, the block used up, its contents on the ground");
        log.Records.Clear();
        InteractionFrame.Begin(log, null, "uid-bob");
        log.Record(At(AuditActions.InventoryPut, "uid-bob", 1, 2, 3, "game:boat-oak").WithData(CaptureCarryOn.ModId, "attach"));
        logger.Audit("[carryon] Player {0} attached block {1} to entity {2} slot {3} at position {4}", "Bob", "game:chest-east", "12 Boat", 2, "1, 2, 3");
        InteractionFrame.End();
        Check(log.Records.Count == 1 && log.Records[0].Action == AuditActions.InventoryPut, "a chest carried onto a boat is one put row");
        log.Records.Clear();
        InteractionFrame.Begin(log, null, "uid-bob");
        log.Record(At(AuditActions.GroundPut, "uid-bob", 1, 2, 3, "game:groundstorage").WithData(CaptureCarryOn.DataKey, "place").WithData(CaptureCarryOn.PositionFromLine, "true"));
        logger.Audit("[carryon] Player {0} placed down block {1} at {2}", "Bob", "game:linensack", "4, 5, 6");
        InteractionFrame.End();
        var bag = log.Records.SingleOrDefault();
        Check(bag is { Action: AuditActions.GroundPut, X: 4, Y: 5, Z: 6 } && bag.Data?.ContainsKey(CaptureCarryOn.PositionFromLine) == false,
            "a bag put into ground storage is one row, where CarryOn's line says it went");
        log.Records.Clear();
        InteractionFrame.Begin(log, null, "uid-bob");
        log.Record(At(AuditActions.CarryDrop, "uid-bob", 1, 2, 3, "game:chest-east").WithData("outcome", "placed"));
        logger.Audit("[carryon] Player {0} dropped {1} attached child block(s) from {2} at {3}", "Bob", 2, "chest-east", "1, 2, 3");
        InteractionFrame.End();
        Check(log.Records.SingleOrDefault()?.Data?["childrendropped"] == "2", "signs that fell off a dropped block are noted on its row");
        log.Records.Clear();
        logger.Audit("[CarryOn] Recovery removed {0} from slot of entity {1}", "1x chest", "12 Boat");
        Check(log.Records.SingleOrDefault() is { Action: AuditActions.ModAudit, Target: "carryon" }, "a capitalized [CarryOn] line is CarryOn's mod line");
        log.Records.Clear();
        logger.Audit("[carryon] Player {0} attached block {1} to entity {2}", "Bob", "game:chest-east", "12 Boat");
        Check(log.Records.Count == 1 && log.Records[0].Action == AuditActions.ModAudit, "CarryOn lines without a carry row stay as they are");
        log.Records.Clear();

        Check(AuditActions.IsOnGround("game:groundstorage") && AuditActions.IsOnGround("game:coalpile") && AuditActions.IsOnGround("game:ingotpile")
            && !AuditActions.IsOnGround("game:pitkiln") && !AuditActions.IsOnGround("game:chest-east") && !AuditActions.IsOnGround("game:pile"),
            "ground storage and item piles count as the ground, containers do not");

        static AuditStackData Data(string code, int qty, AuditStackRole role = AuditStackRole.Other)
            => new() { Role = role, Code = code, Quantity = qty, Bytes = new byte[] { 1 } };
        static AuditRecord Use(string target) => At(AuditActions.BlockUse, "uid-bob", 10, 20, 30, target)
            .Stack(Data(target, 1, AuditStackRole.Container)).Stack(Data("game:knife-flint", 1));

        // Loose stones picked up: the block went away, so vanilla's "Took" line is a pickup with the stones as container
        log.Records.Clear();
        InteractionFrame.Begin(log, null, "uid-bob", pile);
        log.Record(Use("game:loosestones").WithData("became", "game:air"));
        logger.Audit("{0} Took {1}x{2} from Ground at {3}.", "Bob", 1, "game:stone-granite", "10, 20, 30");
        InteractionFrame.End();
        var row = log.Records.Single();
        Check(row.Action == AuditActions.ItemPickup && row.Data?["became"] == "game:air" && row.Target == "game:loosestones"
            && row.Stacks.Single().Role == AuditStackRole.Container && row.Text == "Took 1xgame:stone-granite from Ground at 10, 20, 30.",
            "loose stones: one pickup row, the held item left out, an unknown item kept as text");

        // Right-click pickup of a loose stick: "Used block", vanilla's line and the onitemcollected pickup are one row
        static AuditRecord Pickup(string code, int qty) => At(AuditActions.ItemPickup, "uid-bob", 11, 20, 30, code).Qty(qty)
            .Stack(new AuditStackData { Role = AuditStackRole.PickedUp, Code = code, Quantity = qty, Bytes = new byte[] { 1 } });
        log.Records.Clear();
        InteractionFrame.Begin(log, null, "uid-bob", pile);
        log.Record(Use("game:loosestick-free").WithData("became", "game:air"));
        logger.Audit("{0} Took {1}x{2} from Ground at {3}.", "Bob", 1, "game:stick", "10, 20, 30");
        log.Record(Pickup("game:stick", 1));
        InteractionFrame.End();
        row = log.Records.Single();
        Check(row.Action == AuditActions.ItemPickup && row.Text == null && row.X == 10 && row.Quantity == 1
            && row.Stacks.Any(s => s.Role == AuditStackRole.PickedUp && s.Code == "game:stick" && s.Quantity == 1),
            "stick pickup is one pickup row with the picked up stack, at the block");

        // A placed bucket picked back up: the block itself is what was taken, off the ground, with no container
        log.Records.Clear();
        InteractionFrame.Begin(log, null, "uid-bob", pile);
        log.Record(Use("game:woodbucket").WithData("became", "game:air"));
        logger.Audit("{0} Took {1}x{2} from Ground at {3}.", "Bob", 1, "game:woodbucket", "10, 20, 30");
        log.Record(Pickup("game:woodbucket", 1));
        InteractionFrame.End();
        row = log.Records.Single();
        Check(row.Action == AuditActions.GroundTake && row.Target == "game:woodbucket" && row.Quantity == 1
            && row.Stacks.Single() is { Role: AuditStackRole.Taken, Code: "game:woodbucket" },
            "bucket picked back up: one take-from-ground row with the bucket, no container");

        // A block that keeps items outside a container (anvil, molds): vanilla's line is a take/put with the block as container,
        // and the exact stack comes from the player's own inventory
        log.Records.Clear();
        var ctx = new InteractionFrame.MergeContext();
        ctx.Gained.Add(new InteractionFrame.OwnStack { Code = "game:ironbloom", Data = Data("game:ironbloom", 1), Remaining = 1 });
        var merged = InteractionFrame.Merge(new List<AuditRecord>
        {
            Use("game:anvil-iron"),
            Line(capture, "{0} Took 1x{1} from Anvil at {2}.", "Bob", "game:ironbloom", "10, 20, 30"),
        }, "uid-bob", null, ctx);
        row = merged.Single();
        Check(row.Action == AuditActions.InventoryTake && row.Target == "game:anvil-iron" && row.Quantity == 1
            && row.Stacks.Count(s => s.Role == AuditStackRole.Container) == 1 && row.Stacks.Any(s => s.Role == AuditStackRole.Taken && s.Code == "game:ironbloom"),
            "taking from an anvil is a take with the anvil as container and the player's exact stack");

        ctx = new InteractionFrame.MergeContext();
        ctx.Lost.Add(new InteractionFrame.OwnStack { Code = "game:ingot-copper", Data = Data("game:ingot-copper", 1), Remaining = 1 });
        merged = InteractionFrame.Merge(new List<AuditRecord>
        {
            Line(capture, "{0} Put 1x{1} on to Anvil at {2}.", "Bob", "game:ingot-copper", "10, 20, 30"),
        }, "uid-bob", null, ctx);
        Check(merged.Single().Action == AuditActions.InventoryPut && merged[0].Stacks.Single().Role == AuditStackRole.Put
            && merged[0].Stacks[0].Code == "game:ingot-copper", "a put without block use capture is still a put row");

        // The anvil's line names the work item the ingot became there: the ingot is what left the hand
        ctx = new InteractionFrame.MergeContext();
        ctx.Lost.Add(new InteractionFrame.OwnStack { Code = "game:ingot-copper", Data = Data("game:ingot-copper", 1), Remaining = 1 });
        merged = InteractionFrame.Merge(new List<AuditRecord>
        {
            Use("game:anvil-iron"),
            Line(capture, "{0} Put 1x{1} on to Anvil at {2}.", "Bob", "game:workitem-copper", "10, 20, 30"),
        }, "uid-bob", null, ctx);
        row = merged.Single();
        Check(row.Action == AuditActions.InventoryPut && row.Quantity == 1 && row.Stacks.Single(s => s.Role == AuditStackRole.Put).Code == "game:ingot-copper",
            "an ingot put on an anvil is a put of the ingot, not of the work item");
        // A mod's block that keeps items outside any inventory and logs nothing: the player's own side says what moved
        static InteractionFrame.OwnStack Moved(string code, int qty)
        {
            var data = Data(code, qty);
            data.Class = code.StartsWith("game:bowl") ? EnumItemClass.Block : EnumItemClass.Item;
            return new() { Code = code, Data = data, Remaining = qty };
        }
        List<AuditRecord> Click(string target, InteractionFrame.OwnStack[] lost, InteractionFrame.OwnStack[] gained, string? became = null,
            System.Func<InteractionFrame.OwnStack, AuditRecord, bool>? usedUp = null, params AuditRecord[] others)
        {
            var clicked = new InteractionFrame.MergeContext { UsedUp = usedUp };
            clicked.Lost.AddRange(lost);
            clicked.Gained.AddRange(gained);
            var used = Use(target);
            if (became != null) used.WithData("became", became);
            return InteractionFrame.Merge(new List<AuditRecord> { used }.Concat(others).ToList(), "uid-bob", null, clicked);
        }
        row = Click("eternalstew:eternalstewstove", new[] { Moved("game:firewood", 3) }, Array.Empty<InteractionFrame.OwnStack>()).Single();
        Check(row.Action == AuditActions.InventoryPut && row.Target == "eternalstew:eternalstewstove" && row.Quantity == 3 && row.HasPosition
            && row.Stacks.Count(s => s.Role == AuditStackRole.Container) == 1 && row.Stacks.Single(s => s.Role == AuditStackRole.Put).Code == "game:firewood",
            "an item a block swallows without a container or a line is a put into it");
        row = Click("mod:rack", Array.Empty<InteractionFrame.OwnStack>(), new[] { Moved("game:stick", 2) }).Single();
        Check(row.Action == AuditActions.InventoryTake && row.Quantity == 2 && row.Stacks.Single(s => s.Role == AuditStackRole.Taken).Code == "game:stick",
            "an item a block gives without a container or a line is a take from it");
        row = Click("mod:door", new[] { Moved("game:axe-felling-copper", 1) }, new[] { Moved("game:axe-felling-copper", 1) }).Single();
        Check(row.Action == AuditActions.BlockUse, "an item that only changed in the hand leaves the used block row");
        row = Click("game:mannequin", Array.Empty<InteractionFrame.OwnStack>(), Array.Empty<InteractionFrame.OwnStack>()).Single();
        Check(row.Action == AuditActions.BlockUse, "a click that moved nothing stays a used block row");
        merged = Click("game:mannequin", new[] { Moved("game:clothes-head-a", 1) }, new[] { Moved("game:clothes-head-b", 1) });
        Check(merged.Select(r => r.Action).SequenceEqual(new[] { AuditActions.InventoryTake, AuditActions.InventoryPut }), "a swap is a take and a put");
        row = Click("eternalstew:eternalstewpot", new[] { Moved("game:bowl-blue-fired", 1) }, new[] { Moved("game:bowl-blue-meal", 1) }).Single();
        Check(row.Action == AuditActions.InventoryTake && row.Quantity == 1 && row.Stacks.Single(s => s.Role == AuditStackRole.Taken).Code == "game:bowl-blue-meal"
            && row.Stacks.Single(s => s.Role == AuditStackRole.Consumed).Code == "game:bowl-blue-fired", "a meal taken in a bowl is one take row, the bowl used up for it");
        row = Click("game:daub-raw", new[] { Moved("game:daubraw-yellow", 4) }, Array.Empty<InteractionFrame.OwnStack>(), "game:daub-wet", (_, _) => true).Single();
        Check(row.Action == AuditActions.BlockUse && row.Data!["became"] == "game:daub-wet" && row.Stacks.Single(s => s.Role == AuditStackRole.Consumed) is { Code: "game:daubraw-yellow", Quantity: 4 },
            "an item the block used up is on the used block row, so its trail ends there");
        merged = Click("mod:station", new[] { Moved("game:plank-oak", 1) }, Array.Empty<InteractionFrame.OwnStack>(), null, null,
            AuditRecord.Create(AuditActions.Craft).By("uid-bob", "Bob").WithTarget("game:chair"));
        Check(merged.Any(r => r.Action == AuditActions.BlockUse) && !merged.Any(r => r.Action == AuditActions.InventoryPut),
            "a click another capture explains gets no put row of its own");

        ctx = new InteractionFrame.MergeContext();
        foreach (string code in new[] { "game:ingot-copper", "game:stick" }) ctx.Lost.Add(new InteractionFrame.OwnStack { Code = code, Data = Data(code, 1), Remaining = 1 });
        merged = InteractionFrame.Merge(new List<AuditRecord>
        {
            Use("game:anvil-iron"),
            Line(capture, "{0} Put 1x{1} on to Anvil at {2}.", "Bob", "game:workitem-copper", "10, 20, 30"),
        }, "uid-bob", null, ctx);
        Check(merged.Single().Stacks.All(s => s.Role != AuditStackRole.Put), "with two things gone, neither is guessed");

        // Lines of a mod that moves items on a message of its own, outside any action's frame
        var alone = InteractionFrame.FromLine(Line(capture, "{0} Took 64x{1} from stowed Crate on {2} at {3}.", "Bob", "game:stick", "game:boat-sailed-oak", "10, 20, 30"), null);
        Check(alone.Action == AuditActions.InventoryTake && alone.Target == "game:boat-sailed-oak" && alone.ActorUid == "uid-bob" && alone.Data?.ContainsKey("entityid") != true
            && alone is { X: 10, Y: 20, Z: 30 }, "taking from a crate stowed on a boat is a take from the boat");
        var other = Line(capture, "{0} started a fire at {1}", "Bob", "10, 20, 30");
        Check(ReferenceEquals(InteractionFrame.FromLine(other, null), other), "other lines stay as they are");
        var nobody = Line(capture, "{0} Took 1x{1} from Anvil at {2}.", "", "game:hoop-copper", "10, 20, 30");
        Check(ReferenceEquals(InteractionFrame.FromLine(nobody, null), nobody), "so does a line without a player");
        CaptureLog.HelveFinishing = true;
        Check(capture.Parse(EnumLogType.Audit, " Took 1xgame:hoop-copper from Anvil at 10, 20, 30.") == null
            && capture.Parse(EnumLogType.Audit, "Bob Took 1xgame:hoop-copper from Anvil at 10, 20, 30.") != null, "a helve hammer's line is left out, its craft row has the piece");
        CaptureLog.HelveFinishing = false;

        Check(CaptureInventory.PosFromId("immersivebackpack-10/110/-20") == (10, 110, -20) && CaptureInventory.PosFromId("mountedbaginv-1-55") == null
            && CaptureInventory.PosFromId("chest") == null, "a position in an inventory's id is read");

        // A stone placed as loose stones: the stone it came from is used up by the block's row
        ctx = new InteractionFrame.MergeContext();
        ctx.Lost.Add(new InteractionFrame.OwnStack { Code = "game:stone-andesite", Data = Data("game:stone-andesite", 1), Remaining = 1 });
        merged = InteractionFrame.Merge(new List<AuditRecord>
        {
            At(AuditActions.BlockPlace, "uid-bob", 10, 20, 30, "game:loosestones-andesite-free").WithData("via", "game:stone-andesite")
                .Stack(Data("game:loosestones-andesite-free", 1, AuditStackRole.Placed)),
        }, "uid-bob", null, ctx);
        Check(merged.Single().Stacks.Any(s => s is { Role: AuditStackRole.Consumed, Code: "game:stone-andesite", Quantity: 1 }),
            "a block a held item made of itself uses up that item in the same row");
        merged = InteractionFrame.Merge(new List<AuditRecord>
        {
            At(AuditActions.BlockPlace, "uid-bob", 10, 20, 30, "game:torch-up").WithData("via", "game:torch-up")
                .Stack(Data("game:torch-up", 1, AuditStackRole.Placed)),
        }, "uid-bob", null, new InteractionFrame.MergeContext { Lost = { new InteractionFrame.OwnStack { Code = "game:torch-up", Data = Data("game:torch-up", 1), Remaining = 1 } } });
        Check(merged.Single().Stacks.All(s => s.Role != AuditStackRole.Consumed), "a block placed as itself is placed, not also used up");

        // A piece finished on the anvil: vanilla's line for it is the craft row
        merged = InteractionFrame.Merge(new List<AuditRecord>
        {
            Line(capture, "{0} Took 1x{1} from Anvil at {2}.", "Bob", "game:axehead-copper", "10, 20, 30"),
            At(AuditActions.Craft, "uid-bob", 10, 20, 30, "game:axehead-copper").WithData("workplace", "smithing")
                .Stack(Data("game:axehead-copper", 1, AuditStackRole.Created)),
        }, "uid-bob", null);
        Check(merged.Single().Action == AuditActions.Craft, "a piece smithed on the anvil is one craft row, without vanilla's take line");

        // /clearinv: the cleared inventory's row takes in the command
        merged = InteractionFrame.Merge(new List<AuditRecord>
        {
            At(AuditActions.Command, "uid-bob", 10, 20, 30, null).WithText("/clearinv"),
            At(AuditActions.InventoryClear, "uid-bob", 10, 20, 30, "Bob").Stack(Data("game:pickaxe-iron", 1, AuditStackRole.Consumed)),
        }, "uid-bob", null);
        Check(merged.Single() is { Action: AuditActions.InventoryClear } clear && clear.Data?["command"] == "/clearinv",
            "a cleared inventory is one row, with the command that cleared it");

        // Lantern glass: the new glass goes in, the old comes out
        merged = InteractionFrame.Merge(new List<AuditRecord>
        {
            Use("game:lantern-up"),
            Line(capture, "{0} Replaced glass {1} with {2} for Lantern at {3}.", "Bob", "game:glass-plain", "game:glass-red", "10, 20, 30"),
        }, "uid-bob", null);
        Check(merged.Count == 2 && merged.Any(r => r.Action == AuditActions.InventoryPut && r.Text!.Contains("game:glass-red"))
            && merged.Any(r => r.Action == AuditActions.InventoryTake), "lantern glass swap is a put and a take");

        // Henbox: lowercase line, with a space after the x, folds into the container's take
        merged = InteractionFrame.Merge(new List<AuditRecord>
        {
            Use("game:henbox"),
            Line(capture, "Bob took 3x game:egg-chicken-raw from game:henbox at 10, 20, 30"),
            At(AuditActions.InventoryTake, "uid-bob", 10, 20, 30, "game:henbox").Qty(3),
        }, "uid-bob", null);
        Check(merged.Single().Action == AuditActions.InventoryTake, "henbox eggs are one take row");

        // Entities: a boat picked up (the entity is gone), and a boat crate taken from (the boat stays)
        ctx = new InteractionFrame.MergeContext { EntityCode = "game:boat-sailed-oak", EntityId = 42, EntityPos = new Vintagestory.API.MathTools.BlockPos(5, 6, 7), EntityGone = true,
            EntityStack = Data("game:boat-sailed-oak", 1, AuditStackRole.Container) };
        ctx.Gained.Add(new InteractionFrame.OwnStack { Code = "game:boat-sailed-oak", Data = Data("game:boat-sailed-oak", 1), Remaining = 1 });
        merged = InteractionFrame.Merge(new List<AuditRecord>
        {
            Line(capture, "{0} Picked up 1x{1} at {2}.", "Bob", "game:boat-sailed-oak", "XYZ: 5.5/6/7.5, YPR 0/0/0, Dim 0"),
        }, "uid-bob", null, ctx);
        row = merged.Single();
        Check(row.Action == AuditActions.ItemPickup && row.X == 5 && row.Z == 7 && row.Stacks.Single().Role == AuditStackRole.PickedUp,
            "picking up a boat is a pickup row of the boat, at the boat");
        ctx.EntityGone = false;
        ctx.Gained.Clear();
        merged = InteractionFrame.Merge(new List<AuditRecord>
        {
            Line(capture, "{0} Took {1}x{2} from Boat crate at {3}.", "Bob", 2, "game:flaxtwine", "x=5.5, y=6, z=7.5"),
        }, "uid-bob", null, ctx);
        row = merged.Single();
        Check(row.Action == AuditActions.InventoryTake && row.Target == "game:boat-sailed-oak" && row.Data?["entityid"] == "42"
            && row.Stacks.Any(s => s.Role == AuditStackRole.Container), "taking from a boat crate is a take with the boat as container");

        // A torch lighting a fire: the "Placed block" row is the action, vanilla's line goes
        merged = InteractionFrame.Merge(new List<AuditRecord>
        {
            At(AuditActions.BlockPlace, "uid-bob", 10, 21, 30, "game:fire"),
            Line(capture, "Bob started a fire at 10, 21, 30"),
        }, "uid-bob", null);
        Check(merged.Single().Action == AuditActions.BlockPlace, "lighting a fire is one row");

        // A trade: vanilla's line gives the money to the structured row
        merged = InteractionFrame.Merge(new List<AuditRecord>
        {
            At(AuditActions.Trade, "uid-bob", 1, 2, 3, "game:humanoid-trader-commodities").Stack(Data("game:flaxfibers", 8, AuditStackRole.Bought)),
            Line(capture, "Bob bought 8xgame:flaxfibers at trader 1, 2, 3 and payed 6 RG"),
        }, "uid-bob", null);
        Check(merged.Single().Action == AuditActions.Trade && merged[0].Data?["gears"] == "-6", "a trade is one row with the gears paid");

        // A purchase by right-click at a Vinconomy stall: the click and what it moved in the stall are the same action
        AuditRecord Bought() => At(AuditActions.Trade, "uid-bob", 10, 20, 30, "vinconomy:shoptoolrack-north")
            .Stack(Data("vinconomy:shoptoolrack-north", 1, AuditStackRole.Container)).Stack(Data("game:flint", 2, AuditStackRole.Bought)).Stack(Data("game:gear-rusty", 5, AuditStackRole.Sold)).WithData(AuditActions.PaidTo, "1,2,3,0");
        var others = At(AuditActions.InventoryTake, "uid-ann", 10, 20, 30, "vinconomy:shoptoolrack-north").Stack(Data("game:flint", 1, AuditStackRole.Taken));
        merged = InteractionFrame.Merge(new List<AuditRecord>
        {
            Bought(), others,
            At(AuditActions.BlockUse, "uid-bob", 10, 21, 30, "vinconomy:shoptoolrack-north"),
            At(AuditActions.InventoryTake, "uid-bob", 10, 20, 30, "vinconomy:shoptoolrack-north").Stack(Data("game:flint", 2, AuditStackRole.Taken)),
            At(AuditActions.InventoryPut, "uid-bob", 10, 20, 30, "vinconomy:shoptoolrack-north").Stack(Data("game:gear-rusty", 5, AuditStackRole.Put)),
        }, "uid-bob", null);
        Check(merged.Count == 2 && merged[0].Action == AuditActions.Trade && merged[0].Stacks.Count == 3 && merged[0].Data?.Count == 1 && merged[1] == others,
            "a purchase by right-click at a stall is one row, and leaves other players' rows");
        merged = InteractionFrame.Merge(new List<AuditRecord> { At(AuditActions.BlockUse, "uid-bob", 10, 20, 30, "vinconomy:shoptoolrack-north") }, "uid-bob", null);
        Check(merged.Single().Action == AuditActions.BlockUse, "a refused purchase is only a used stall");

        // Without block use capture (no "Used block", no block row): the pickup row stays, vanilla's line goes
        log.Records.Clear();
        InteractionFrame.Begin(log, null, "uid-bob", pile);
        logger.Audit("{0} Took {1}x{2} from Ground at {3}.", "Bob", 1, "game:stick", "10, 20, 30");
        log.Record(Pickup("game:stick", 1));
        InteractionFrame.End();
        Check(log.Records.Count == 1 && log.Records[0].Action == AuditActions.ItemPickup, "pickup without a use row is one pickup row");

        // Harvesting lasts several packets: "Used block" waits for the end and takes in the change and the line
        log.Records.Clear();
        InteractionFrame.Begin(log, null, "uid-bob", pile);
        log.Record(At(AuditActions.BlockUse, "uid-bob", 10, 20, 30, "game:berrybush-ripe"));
        InteractionFrame.End(interactionGoesOn: true);
        InteractionFrame.Begin(log, null, "uid-bob", pile);
        InteractionFrame.End(interactionGoesOn: true);
        Check(log.Records.Count == 0, "use row pending while the interaction goes on");
        InteractionFrame.Begin(log, null, "uid-bob", pile);
        log.Record(At(AuditActions.BlockChange, "uid-bob", 10, 20, 30, "game:berrybush-empty"));
        logger.Audit("{0} Took {1}x{2} from {3} at {4}.", "Bob", 3, "game:fruit-blueberry", "game:berrybush-ripe", "10, 20, 30");
        // Vanilla's event copy is taken before the bush's health scales the amount, so it can differ from the line
        log.Record(Pickup("game:fruit-blueberry", 4));
        InteractionFrame.End();
        Check(log.Records.Count == 1 && log.Records[0].Action == AuditActions.ItemPickup && log.Records[0].Data?["became"] == "game:berrybush-empty"
            && log.Records[0].Text!.StartsWith("Took 3x"), "harvest is one pickup row");

        // A legacy two-block door: the other half toggles with the used one
        log.Records.Clear();
        InteractionFrame.Begin(log, null, "uid-bob", pile);
        log.Record(At(AuditActions.BlockUse, "uid-bob", 10, 20, 30, "game:door-oak-north-down-closed").WithData("became", "game:door-oak-north-down-opened"));
        log.Record(At(AuditActions.BlockChange, "uid-bob", 10, 21, 30, "game:door-oak-north-up-opened"));
        log.Record(At(AuditActions.BlockChange, "uid-bob", 11, 20, 30, "game:lever-on"));
        InteractionFrame.End();
        Check(log.Records.Count == 2 && log.Records[0].Action == AuditActions.BlockUse && log.Records[1].Target == "game:lever-on",
            "door's other half folds into the use, other changes stay");

        // Opening a block container is merged like any other use: a put replaces it, alone it stays
        log.Records.Clear();
        InteractionFrame.Begin(log, null, "uid-bob", pile);
        log.Record(At(AuditActions.ContainerOpen, "uid-bob", 10, 20, 30, "game:firepit"));
        log.Record(At(AuditActions.InventoryPut, "uid-bob", 10, 20, 30, "game:firepit"));
        InteractionFrame.End();
        Check(log.Records.Count == 1 && log.Records[0].Action == AuditActions.InventoryPut, "a put into a container replaces its open row");
        log.Records.Clear();
        InteractionFrame.Begin(log, null, "uid-bob", pile);
        log.Record(At(AuditActions.ContainerOpen, "uid-bob", 10, 20, 30, "game:chest"));
        InteractionFrame.End();
        Check(log.Records.Count == 1 && log.Records[0].Action == AuditActions.ContainerOpen, "an opened container alone is one row");

        // A new click, or a click on another block, ends the pending use as it is
        log.Records.Clear();
        InteractionFrame.Begin(log, null, "uid-bob", pile);
        log.Record(At(AuditActions.BlockUse, "uid-bob", 10, 20, 30, "game:chest"));
        InteractionFrame.End(interactionGoesOn: true);
        InteractionFrame.Begin(log, null, "uid-bob", pile);
        log.Record(At(AuditActions.BlockUse, "uid-bob", 10, 20, 30, "game:chest"));
        InteractionFrame.End();
        Check(log.Records.Count == 2, "a new start stores the pending use");
        log.Records.Clear();
        InteractionFrame.Begin(log, null, "uid-bob", pile);
        log.Record(At(AuditActions.BlockUse, "uid-bob", 10, 20, 30, "game:chest"));
        InteractionFrame.End(interactionGoesOn: true);
        InteractionFrame.Begin(log, null, "uid-bob", new Vintagestory.API.MathTools.BlockPos(1, 2, 3));
        InteractionFrame.End();
        Check(log.Records.Count == 1, "another block stores the pending use");
        InteractionFrame.Begin(log, null, "uid-bob", pile);
        log.Record(At(AuditActions.BlockUse, "uid-bob", 10, 20, 30, "game:chest"));
        InteractionFrame.End(interactionGoesOn: true);
        InteractionFrame.FlushPending("uid-bob");
        Check(log.Records.Count == 2, "leaving stores the pending use");

        // Kicks: the reason goes on the "Left" row
        log.Records.Clear();
        InteractionFrame.Begin(log, null, "uid-bob");
        logger.Audit("Client {0} got removed: '{1}' ({2})", "Bob", "Kicked by admin", "You were kicked");
        log.Record(AuditRecord.Create(AuditActions.PlayerLeave).By("uid-bob", "Bob"));
        InteractionFrame.End();
        Check(log.Records.Count == 1 && log.Records[0].Data?["reason"] == "Kicked by admin", "kick is one Left row with the reason");

        // Vanilla has one DisconnectPlayer; Stratum's overloads all end up in the one with the bool
        Check(CaptureEntities.DisconnectMethod(typeof(VanillaServer), typeof(FakeClient))?.GetParameters().Length == 3, "vanilla's disconnect method is found");
        Check(CaptureEntities.DisconnectMethod(typeof(StratumServer), typeof(FakeClient))?.GetParameters().Length == 4, "Stratum's overloaded disconnect method is found");

        // /gm 1: the game mode row takes in the command
        log.Records.Clear();
        InteractionFrame.Begin(log, null, "uid-bob");
        logger.Audit("Handling command for {0} /{1} {2}", "Bob", "gm", "1");
        logger.Audit("{0} put himself into game mode {1}", "Player Bob", "Creative");
        InteractionFrame.End();
        Check(log.Records.Count == 1 && log.Records[0].Action == AuditActions.AdminGameMode && log.Records[0].Data?["command"] == "/gm 1",
            "a game mode command is one row (vanilla names the caller \"Player Bob\")");
        log.Records.Clear();
        InteractionFrame.Begin(log, null, "uid-bob");
        logger.Audit("Handling command for {0} /{1} {2}", "Bob", "player", "Alice privilege grant build");
        logger.Audit("Player {0} granted {1} the privilege {2}", "Player Bob", "Alice", "build");
        InteractionFrame.End();
        Check(log.Records.Count == 1 && log.Records[0].Action == AuditActions.AdminPrivilege && log.Records[0].ActorUid == "uid-bob"
            && log.Records[0].Target == "Alice", "a privilege grant command is one row by the player");
        // A command without an admin line stays a command row
        log.Records.Clear();
        InteractionFrame.Begin(log, null, "uid-bob");
        logger.Audit("Handling command for {0} /{1} {2}", "Bob", "time", "");
        InteractionFrame.End();
        Check(log.Records.Count == 1 && log.Records[0].Action == AuditActions.Command, "a plain command stays a command row");
        // /kick: the target's disconnect happens inside the admin's command frame
        players["Alice"] = "uid-alice";
        log.Records.Clear();
        InteractionFrame.Begin(log, null, "uid-alice");
        logger.Audit("Handling command for {0} /{1} {2}", "Alice", "kick", "Bob griefing");
        Check(!InteractionFrame.Begin(log, null, "uid-bob"), "the disconnect frame nests in the command frame");
        logger.Audit("{0} kicks {1}. Reason: {2}", "Alice", "Bob", "griefing");
        logger.Audit("Client {0} got removed: '{1}' ({2})", "Bob", "Kicked by Alice", "griefing");
        log.Record(AuditRecord.Create(AuditActions.PlayerLeave).By("uid-bob", "Bob"));
        InteractionFrame.End();
        Check(log.Records.Count == 2 && log.Records.Any(r => r.Action == AuditActions.AdminKick && r.Data?["command"] == "/kick Bob griefing")
            && log.Records.Any(r => r.Action == AuditActions.PlayerLeave && r.Data?["reason"] == "Kicked by Alice"),
            "a kick command is the kick row and the target's Left row");
        Check(!InteractionFrame.IsOpen, "no frame left open");
    }

    /// <summary>dotnet run -- --perf : fills 1M entries and times typical browser queries.</summary>
    static void TestPerformance()
    {
        var db = new AuditDatabase(TempDb());
        db.Initialize();
        var sw = Stopwatch.StartNew();
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        using (var w = db.OpenWriter())
        {
            var rnd = new Random(1);
            var batch = new List<AuditRecord>(10_000);
            for (int i = 0; i < 1_000_000; i++)
            {
                int p = rnd.Next(200);
                batch.Add(Rec(rnd.Next(4) switch { 0 => AuditActions.BlockBreak, 1 => AuditActions.BlockPlace, 2 => AuditActions.InventoryTake, _ => AuditActions.VanillaAudit },
                    "uid" + p, "Player" + p, now - (1_000_000 - i) * 500L, rnd.Next(-5000, 5000), rnd.Next(-5000, 5000),
                    "line " + i, i % 3 == 0 ? "game:item" + rnd.Next(500) : null));
                if (batch.Count == 10_000) { w.Write(batch); batch.Clear(); }
            }
        }
        Console.WriteLine($"insert 1M: {sw.ElapsedMilliseconds} ms ({new FileInfo(db.FilePath).Length / 1024 / 1024} MB)");

        void Time(string name, AuditQueryRequest q)
        {
            var t = Stopwatch.StartNew();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try
            {
                var r = db.Query(q, 50, cts.Token);
                Console.WriteLine($"{name}: {r.Entries.Count} rows in {t.ElapsedMilliseconds} ms");
            }
            catch (Exception e) { Console.WriteLine($"{name}: {e.GetType().Name} after {t.ElapsedMilliseconds} ms"); }
        }
        Time("newest page", new AuditQueryRequest());
        Time("player", new AuditQueryRequest { Player = "Player17" });
        Time("action", new AuditQueryRequest { Actions = { AuditActions.InventoryTake } });
        Time("area 32", new AuditQueryRequest { HasArea = true, MinX = -32, MaxX = 32, MinY = 0, MaxY = 300, MinZ = -32, MaxZ = 32 });
        Time("item", new AuditQueryRequest { ItemCode = "item42" });
        var exact = new AuditQueryRequest();
        for (int n = 0; n < AuditQueryRequest.MaxItemCodes; n++) exact.ItemCodes.Add("game:item" + n);
        Time("500 exact items", exact);
        Time("10 patterns", new AuditQueryRequest { ItemPatterns = { "item1", "item2", "item3", "item4", "item5", "item6", "item7", "item8", "item9", "item0" } });
        Time("3 exact items", new AuditQueryRequest { ItemCodes = { "game:item42", "game:item7", "game:item300" } });
        Time("text rare", new AuditQueryRequest { Text = "line 12345" });
        Time("text none (full scan)", new AuditQueryRequest { Text = "zzz-not-there" });
    }

    /// <summary>
    /// dotnet run -- --bench path/to/audit.db : times browser queries on a real database, read-only.
    /// Run it on a copy: the server's own file is fine to read, but a copy keeps the timings free of the live writer.
    /// </summary>
    static void Bench(string file)
    {
        var db = new AuditDatabase(file);
        // Brings an older database up to date, as the server would on start (indexes, then the backfills)
        var init = Stopwatch.StartNew();
        db.Initialize();
        Console.WriteLine($"initialize: {init.ElapsedMilliseconds} ms");
        using (var w = db.OpenWriter())
        {
            foreach (string t in new[] { "zzz-not-there", "/audit", "chest" })
            {
                var tq = Stopwatch.StartNew();
                int n = db.Query(new AuditQueryRequest { Text = t }, 50, CancellationToken.None).Entries.Count;
                Console.WriteLine($"before the target move, text '{t}': {n} rows in {tq.Elapsed.TotalMilliseconds:0.0} ms");
            }
            var move = Stopwatch.StartNew();
            int slices = 0;
            while (w.BackfillHours(TimeSpan.FromMilliseconds(200))) slices++;
            Console.WriteLine($"hours backfill: {move.ElapsedMilliseconds} ms in {slices + 1} slices of 200 ms");
            move.Restart();
            slices = 0;
            while (w.BackfillTargets(TimeSpan.FromMilliseconds(200))) slices++;
            Console.WriteLine($"target move: {move.ElapsedMilliseconds} ms in {slices + 1} slices of 200 ms");
            foreach (string item in new[] { "stone", "copper", "ingot-gold" })
            {
                var iq = Stopwatch.StartNew();
                int n = db.Query(new AuditQueryRequest { ItemCode = item }, 50, CancellationToken.None).Entries.Count;
                Console.WriteLine($"before the code move, item '{item}': {n} rows in {iq.Elapsed.TotalMilliseconds:0.0} ms");
            }
            move.Restart();
            slices = 0;
            while (w.BackfillCodes(TimeSpan.FromMilliseconds(200))) slices++;
            Console.WriteLine($"code move: {move.ElapsedMilliseconds} ms in {slices + 1} slices of 200 ms");
            move.Restart();
            slices = 0;
            while (w.BackfillImportTags(TimeSpan.FromMilliseconds(200))) slices++;
            Console.WriteLine($"import tag strip: {move.ElapsedMilliseconds} ms in {slices + 1} slices of 200 ms");
            while (w.BackfillStackNames(TimeSpan.FromSeconds(10)) || w.BackfillFollow(TimeSpan.FromSeconds(10))) { }
        }
        var probe = db.Query(new AuditQueryRequest { Limit = 1 }, 1, CancellationToken.None);
        long newestTs = probe.Entries.Count > 0 ? probe.Entries[0].TimestampMs : 0;
        const long hour = 3600_000;

        void Time(string name, AuditQueryRequest q, int pages = 1)
        {
            long cursor = 0;
            for (int i = 0; i < pages; i++)
            {
                q.BeforeId = cursor;
                var t = Stopwatch.StartNew();
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                var r = db.Query(q, 50, cts.Token);
                Console.WriteLine($"{name}{(pages > 1 ? $" page {i + 1}" : "")}: {r.Entries.Count} rows in {t.Elapsed.TotalMilliseconds:0.0} ms (last id {(r.Entries.Count > 0 ? r.Entries[^1].Id : 0)})");
                cursor = r.NextBeforeId;
                if (cursor == 0) break;
            }
        }
        Time("newest", new AuditQueryRequest());
        Time("break+place", new AuditQueryRequest { Actions = { AuditActions.BlockBreak, AuditActions.BlockPlace } }, pages: 5);
        Time("6 actions", new AuditQueryRequest { Actions = { AuditActions.BlockBreak, AuditActions.BlockPlace, "item.drop", "item.pickup", "inv.put", "inv.take" } }, pages: 3);
        Time("entity.kill", new AuditQueryRequest { Actions = { "entity.kill" } }, pages: 3);
        Time("last day", new AuditQueryRequest { FromMs = newestTs - 24 * hour });
        Time("break+place, last day", new AuditQueryRequest { Actions = { AuditActions.BlockBreak, AuditActions.BlockPlace }, FromMs = newestTs - 24 * hour }, pages: 3);
        Time("a day a week back", new AuditQueryRequest { FromMs = newestTs - 8 * 24 * hour, ToMs = newestTs - 7 * 24 * hour }, pages: 3);
        Time("break+place, a day a week back", new AuditQueryRequest { Actions = { AuditActions.BlockBreak, AuditActions.BlockPlace }, FromMs = newestTs - 8 * 24 * hour, ToMs = newestTs - 7 * 24 * hour }, pages: 3);
        Time("break+place, an hour a week back", new AuditQueryRequest { Actions = { AuditActions.BlockBreak, AuditActions.BlockPlace }, FromMs = newestTs - 7 * 24 * hour, ToMs = newestTs - 7 * 24 * hour + hour });
        Time("break+place, before a week back", new AuditQueryRequest { Actions = { AuditActions.BlockBreak, AuditActions.BlockPlace }, ToMs = newestTs - 7 * 24 * hour });
        Time("item never stored", new AuditQueryRequest { ItemCode = "zzz-not-an-item" });
        foreach (string item in new[] { "potioncauldron", "ingot-gold", "gold", "ingot", "firewood", "copper", "stone" })
        {
            Time($"item '{item}'", new AuditQueryRequest { ItemCode = item }, pages: 2);
            Time($"item '{item}', break+place", new AuditQueryRequest { ItemCode = item, Actions = { AuditActions.BlockBreak, AuditActions.BlockPlace } });
        }
        Time("items 'ingot-gold' + 'firewood' exact", new AuditQueryRequest { ItemCodes = { "game:ingot-gold", "game:firewood" } }, pages: 2);
        Time("patterns 'gold', 'copper', 'stone'", new AuditQueryRequest { ItemPatterns = { "gold", "copper", "stone" } }, pages: 2);
        // Broad patterns against a filter that rejects nearly everything: the walks read on to the end
        Time("item 'stone', an empty area", new AuditQueryRequest { ItemCode = "stone", HasArea = true, MinX = 0, MaxX = 1, MinY = 0, MaxY = 1, MinZ = 0, MaxZ = 1 });
        Time("item 'stone', entity.kill", new AuditQueryRequest { ItemCode = "stone", Actions = { "entity.kill" } });
        Time("item 'copper', player 'nobody'", new AuditQueryRequest { ItemCode = "copper", Player = "nobody" });
        Time("item 'firewood', a day a week back", new AuditQueryRequest { ItemCode = "firewood", FromMs = newestTs - 8 * 24 * hour, ToMs = newestTs - 7 * 24 * hour });
        foreach (string text in new[] { "zzz-not-there", "gamemode", "meatystew", "granite", "stone", "game", "chest", "Albertbz", "/audit", "a" })
        {
            Time($"text '{text}'", new AuditQueryRequest { Text = text }, pages: 2);
            Time($"text '{text}', break+place", new AuditQueryRequest { Text = text, Actions = { AuditActions.BlockBreak, AuditActions.BlockPlace } });
        }
        Time("text 'granite', item 'firewood'", new AuditQueryRequest { Text = "granite", ItemCode = "firewood" });
        Time("text 'stone', last day", new AuditQueryRequest { Text = "stone", FromMs = newestTs - 24 * hour });
        Time("text 'zzz', a day a week back", new AuditQueryRequest { Text = "zzz", FromMs = newestTs - 8 * 24 * hour, ToMs = newestTs - 7 * 24 * hour });
        Time("player 'Albert'", new AuditQueryRequest { Player = "Albert" }, pages: 2);
        Time("player 'nobody'", new AuditQueryRequest { Player = "nobody" });
        foreach (var (kind, uid, rows, hurt) in FollowTests.PlayersToFollow(file))
        {
            Time($"follow player, {kind} ({rows} rows, {hurt} deaths and hurts)",
                new AuditQueryRequest { FollowMode = FollowModes.Entity, FollowEntityId = PlayerEntity.IdOf(uid), FollowPlayerUid = uid }, pages: 3);
        }
        Time("player 'Albert', text 'gamemode'", new AuditQueryRequest { Player = "Albert", Text = "gamemode" });
    }

    static void TestDamageTally()
    {
        var tally = new DamageTally();
        tally.Add("uid-bob", 7, 2.5f, "slashingattack", 1000);
        tally.Add("uid-bob", 7, 3f, "piercingattack", 4000);
        tally.Add("uid-bob", 8, 1f, "slashingattack", 4000);
        tally.Add("uid-amy", 7, 4f, "slashingattack", 5000);
        Check(tally.Count == 3, "fights kept per attacker and entity");
        Check(tally.TakeEnded(12_000, 10_000).Count == 0, "a fight with a hit inside the gap stays open");
        var ended = tally.TakeEnded(14_000, 10_000);
        Check(ended.Count == 2 && ended.All(f => f.AttackerUid == "uid-bob"), "fights end after the gap with no hits");
        var f7 = ended.First(f => f.EntityId == 7);
        Check(f7.Hits == 2 && Math.Abs(f7.Total - 5.5f) < 0.001 && f7.FirstMs == 1000 && f7.Types.Count == 2, "hits, total, first hit and types added up");
        Check(CaptureDamage.FormatDamage(f7.Total) == "5.5" && CaptureDamage.FormatDamage(3f) == "3", "damage written short and culture free");

        var kill = tally.Take("uid-amy", 7);
        Check(kill != null && kill.Hits == 1 && tally.Count == 0 && tally.Take("uid-amy", 7) == null, "a kill takes its fight");

        for (long t = 0; t <= DamageTally.MaxFightMs; t += 1000) tally.Add("uid-bob", 9, 1, null, t);
        Check(tally.TakeEnded(DamageTally.MaxFightMs, 10_000).Count == 1, "a fight that never pauses is still written");
        tally.Add("uid-bob", 10, 1, null, 0);
        Check(tally.TakeEnded(1, 10_000, all: true).Count == 1 && tally.Count == 0, "everything written on shutdown");

        var rec = AuditRecord.Create(AuditActions.EntityKill);
        CaptureDamage.AddTotals(rec, f7);
        Check(rec.Data!["hits"] == "2" && rec.Data["damage"] == "5.5" && rec.Data["type"] == "piercingattack, slashingattack", "totals on the row");

        var death = AuditRecord.Create(AuditActions.PlayerDeath).WithData("type", "PiercingAttack");
        CaptureDamage.AddTotals(death, f7);
        Check(death.Data!["type"] == "PiercingAttack" && death.Data["types"] == "piercingattack, slashingattack" && death.Data["hits"] == "2",
            "a death row keeps the killing hit's type, the fight's types go beside it");
    }

    static void TestRecordLimits()
    {
        var r = AuditRecord.Create("x").WithText(new string('a', 10_000)).WithTarget(new string('b', 1000));
        Check(r.Text!.Length == AuditRecord.MaxTextLength && r.Target!.Length == AuditRecord.MaxTargetLength, "text and target truncated");
        for (int i = 0; i < 100; i++) r.WithData("k" + i, i);
        Check(r.Data!.Count == AuditRecord.MaxDataEntries, "data entries capped");
        r.WithExtra(new byte[AuditRecord.MaxExtraBytes + 1]);
        Check(r.Extra == null, "oversized extra dropped");
    }

    /// <summary>Rows of the griefing captures: what their actions merge into, stack with and say.</summary>
    static void TestGriefing()
    {
        static InteractionFrame.OwnStack Own(string code, int qty) => new()
        {
            Code = code, Remaining = qty, Data = new AuditStackData { Class = EnumItemClass.Item, Code = code, Quantity = qty, Bytes = new byte[] { 1 } },
        };
        const string Bob = "uid-bob", Block = "game:planks-oak";

        var ctx = new InteractionFrame.MergeContext();
        ctx.Lost.Add(Own("game:plumbandsquare", 1));
        ctx.Gained.Add(Own("game:plumbandsquare", 1));
        ctx.Lost.Add(Own("game:ingot-iron", 1));
        var rows = InteractionFrame.Merge(new List<AuditRecord> { At(AuditActions.BlockReinforce, Bob, 1, 2, 3, Block) }, Bob, null, ctx);
        Check(rows.Count == 1 && rows[0].Stacks.Count == 1 && rows[0].Stacks[0] is { Role: AuditStackRole.Consumed, Code: "game:ingot-iron", Quantity: 1 },
            "reinforcing uses up the material, not the tool");

        ctx = new InteractionFrame.MergeContext();
        ctx.Lost.Add(Own("game:padlock-iron", 1));
        rows = InteractionFrame.Merge(new List<AuditRecord> { At(AuditActions.BlockLock, Bob, 1, 2, 3, Block) }, Bob, null, ctx);
        Check(rows[0].Stacks.Single().Role == AuditStackRole.Put, "a padlock goes onto the block");

        ctx = new InteractionFrame.MergeContext();
        ctx.Gained.Add(Own("game:padlock-iron", 1));
        rows = InteractionFrame.Merge(new List<AuditRecord>
        {
            At(AuditActions.BlockUnreinforce, Bob, 1, 2, 3, Block).WithData("locked", true),
            At(AuditActions.ItemPickup, Bob, 1, 2, 3, "game:padlock-iron").Stack(new AuditStackData { Role = AuditStackRole.PickedUp, Code = "game:padlock-iron", Quantity = 1 }),
        }, Bob, null, ctx);
        Check(rows.Count == 1 && rows[0].Stacks.Single().Role == AuditStackRole.Taken, "and comes back with the reinforcement, in one row");

        rows = InteractionFrame.Merge(new List<AuditRecord>
        {
            At(AuditActions.BlockUse, Bob, 1, 2, 3, "game:torch"), At(AuditActions.BlockChange, Bob, 1, 2, 3, "game:torch"),
            At(AuditActions.BlockIgnite, Bob, 1, 2, 3, "game:torch"), At(AuditActions.BlockPlace, Bob, 1, 3, 3, "game:fire"),
        }, Bob, null);
        Check(rows.Select(r => r.Action).SequenceEqual(new[] { AuditActions.BlockIgnite, AuditActions.BlockPlace }), "lighting a block is one row, a fire next to it its own");

        rows = InteractionFrame.Merge(new List<AuditRecord>
        {
            At(AuditActions.ClaimRemove, Bob, 1, 2, 3), At(AuditActions.ClaimRemove, Bob, 50, 2, 3), At(AuditActions.Command, Bob, 1, 2, 3).WithText("/land adminfree Alice"),
        }, Bob, null);
        Check(rows.Count == 2 && rows.All(r => r.Action == AuditActions.ClaimRemove && r.Data?["command"] == "/land adminfree Alice"), "freed claims take in the command");

        // Explosions stack with what they blew up and the next bomb, not with the digging before them
        var stacks = RowStacking.Group(new List<AuditEntryDto>
        {
            Dto(AuditActions.Explosion, "a", 10_300, "game:bomb", x: 6), Dto(AuditActions.Explosion, "a", 10_001, "game:bomb", x: 2),
            Dto(AuditActions.ExplosionBlock, "a", 10_000, "game:chest-east", x: 3), Dto(AuditActions.BlockBreak, "a", 9_000, "game:rock-granite", x: 2),
        });
        Check(stacks.Count == 2 && stacks[0].Count == 3, "a chain of explosions is one stack");
        stacks = RowStacking.Group(new List<AuditEntryDto>
        {
            Dto(AuditActions.BlockReinforce, "a", 9_000, Block, x: 3), Dto(AuditActions.BlockReinforce, "a", 8_000, Block, x: 2), Dto(AuditActions.BlockReinforce, "a", 7_000, Block, x: 90),
        });
        Check(stacks.Count == 2, "reinforcing a wall is one stack, another wall its own");
        stacks = RowStacking.Group(new List<AuditEntryDto>
        {
            Dto(AuditActions.BlockWeaken, "a", 9_000, Block, x: 3), Dto(AuditActions.BlockWeaken, "a", 8_000, Block, x: 3), Dto(AuditActions.BlockWeaken, "a", 7_000, Block, x: 2),
        });
        Check(stacks.Count == 2, "breaking at one reinforced block stacks by block");

        var map = new List<(int, int, int, string)> { (-9, 4, 0, "game:rock-granite"), (3, -2, 9, "game:chest-east"), (0, 0, 1, "game:rock-granite") };
        Check(BlastMap.Read(BlastMap.Write(map)).SequenceEqual(map), "the map of destroyed blocks reads back");

        var text = At(AuditActions.TextWrite, Bob, 1, 2, 3);
        Check(!CaptureWriting.AddText(text, "Shop", "Shop") && !CaptureWriting.AddText(text, null, ""), "an unchanged text is no row");
        Check(CaptureWriting.AddText(text, "Shop", "Closed") && text.Text == "Closed" && text.Data?["was"] == "Shop", "a text says what it was");
        Check(CaptureWriting.PostText(new[] { "Village", null, "", "Mine", null, null, null, null }) == "n: Village, se: Mine", "a signpost's texts by direction");

        // Claims
        static LandClaim Claim(string name, params Vintagestory.API.MathTools.Cuboidi[] areas)
            => new() { Areas = areas.ToList(), Description = name, OwnedByPlayerUid = "uid-alice", LastKnownOwnerName = "Alice" };
        var old = Claim("Farm", new Vintagestory.API.MathTools.Cuboidi(10, 100, 10, 20, 120, 20));
        var changed = Claim("Big farm", new Vintagestory.API.MathTools.Cuboidi(10, 100, 10, 20, 120, 20), new Vintagestory.API.MathTools.Cuboidi(20, 100, 10, 30, 120, 20));
        old.PermittedPlayerUids["uid-carol"] = EnumBlockAccessFlags.Use;
        changed.PermittedPlayerUids["uid-bob"] = EnumBlockAccessFlags.BuildOrBreak;
        var made = CaptureClaims.Row(AuditActions.ClaimAdd, old, null);
        Check(made.Target == "Alice" && made.Text == "Farm" && made.Data?["from"] == "10,100,10,0" && made.Data["to"] == "19,119,19,0" && made.X == 14, "a claim's row has its owner, name and area");
        var diff = CaptureClaims.Row(AuditActions.ClaimChange, changed, old).Data!;
        Check(diff["to"] == "29,119,19,0" && diff["old to"] == "19,119,19,0" && diff["areas"] == "2" && diff["was"] == "Farm"
            && diff["granted"] == "uid-bob (BuildOrBreak)" && diff["revoked"] == "uid-carol", "a changed claim says what changed");
        Check(CaptureClaims.Row(AuditActions.ClaimChange, old, old).Data!.Keys.SequenceEqual(new[] { "from", "to" }), "and only that");
    }

    static void TestSetDownBlocks()
    {
        var bucket = new Block();
        bucket.BlockBehaviors = new BlockBehavior[] { new BlockBehaviorRightClickPickup(bucket) };
        var stone = new Block();
        stone.BlockBehaviors = new BlockBehavior[] { new OtherBehavior(stone) };
        Check(CaptureBlocks.IsSetDown(bucket), "a right-click pickup block (bucket) is set down, so it is a put on the ground");
        Check(!CaptureBlocks.IsSetDown(stone) && !CaptureBlocks.IsSetDown(new Block()), "other blocks are placed");
    }

    /// <summary>Stands in for vanilla's behavior, matched by name (the tests don't reference the survival mod).</summary>
    sealed class BlockBehaviorRightClickPickup : BlockBehavior { public BlockBehaviorRightClickPickup(Block b) : base(b) { } }
    sealed class OtherBehavior : BlockBehavior { public OtherBehavior(Block b) : base(b) { } }
}
