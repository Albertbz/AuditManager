using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using AuditManager;
using AuditManager.Import;
using Microsoft.Data.Sqlite;
using Vintagestory.API.Common;
using Vintagestory.API.Datastructures;

static class ImportTests
{
    // --- tiny protobuf writer for building source rows ---
    sealed class Pb
    {
        private readonly List<byte> b = new();
        private void Var(ulong v) { while (v >= 0x80) { b.Add((byte)(v | 0x80)); v >>= 7; } b.Add((byte)v); }
        public Pb V(int field, long value) { Var((ulong)(field << 3)); Var((ulong)value); return this; }
        public Pb B(int field, byte[] value) { Var((ulong)(field << 3 | 2)); Var((ulong)value.Length); b.AddRange(value); return this; }
        public Pb S(int field, string value) => B(field, Encoding.UTF8.GetBytes(value));
        public Pb F(int field, float value) { Var((ulong)(field << 3 | 5)); b.AddRange(BitConverter.GetBytes(value)); return this; }
        public byte[] Bytes() => b.ToArray();
    }

    static string MakeSource(string path)
    {
        using var conn = new SqliteConnection("Data Source=" + path);
        conn.Open();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = @"CREATE TABLE event_logs (id INTEGER PRIMARY KEY AUTOINCREMENT, log_type INTEGER NOT NULL, player_uid TEXT NOT NULL,
timestamp DATETIME DEFAULT CURRENT_TIMESTAMP, data_blob BLOB NOT NULL, entity_snapshot BLOB)";
            cmd.ExecuteNonQuery();
        }
        var attrs = new TreeAttribute();
        attrs.SetInt("durability", 12);
        byte[] attrBytes = attrs.ToBytes();
        string now = DateTime.UtcNow.AddHours(-1).ToString("yyyy-MM-dd HH:mm:ss.fff", System.Globalization.CultureInfo.InvariantCulture);
        string old = DateTime.UtcNow.AddDays(-400).ToString("yyyy-MM-dd HH:mm:ss.fff", System.Globalization.CultureInfo.InvariantCulture);
        var rows = new (int Type, string Ts, byte[] Blob, byte[]? Snap)[]
        {
            (0, now, new Pb().S(1, "game:rock-granite").V(2, 512000).V(3, 110).V(4, 512010).Bytes(), null),            // break
            (0, now, new Pb().S(1, "game:rock-granite").V(2, 512000).V(3, 110).V(4, 512010).V(5, 1).Bytes(), null),    // place
            (1, now, new Pb().S(1, "game:hare-adult").V(2, 1).V(3, 2).V(4, 3).S(6, "PiercingAttack").V(8, 77).Bytes(), new byte[] { 9, 9 }),
            (1, now, new Pb().S(1, "game:boat-raft").V(2, 1).V(3, 2).V(4, 3).V(5, 3).V(8, 78).Bytes(), new byte[] { 1 }),
            (3, now, new Pb().S(1, "game:stick").V(2, 4).V(3, 5).V(4, 6).V(5, 7).V(6, 1).B(7, attrBytes).Bytes(), null),  // drop
            (3, now, new Pb().S(1, "game:stick").V(2, 4).V(3, 5).V(4, 6).V(5, 7).Bytes(), null),                         // pickup
            (4, now, new Pb().S(1, "game:chest-east").V(2, 10).V(3, 11).V(4, 12)
                .B(5, new Pb().S(1, "game:stick").V(2, 3).B(4, attrBytes).Bytes())
                .B(6, new Pb().S(1, "mymod:gone").V(2, 2).Bytes()).Bytes(), null),
            (3, old, new Pb().S(1, "game:stick").V(2, 1).V(3, 5).V(4, 6).V(5, 7).Bytes(), null),                         // too old
        };
        foreach (var r in rows)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "INSERT INTO event_logs(log_type, player_uid, timestamp, data_blob, entity_snapshot) VALUES($t, 'uid-alice', $ts, $b, $s)";
            cmd.Parameters.AddWithValue("$t", r.Type);
            cmd.Parameters.AddWithValue("$ts", r.Ts);
            cmd.Parameters.AddWithValue("$b", r.Blob);
            cmd.Parameters.AddWithValue("$s", (object?)r.Snap ?? DBNull.Value);
            cmd.ExecuteNonQuery();
        }
        return path;
    }

    static EventLogsMapper Mapper(string source)
    {
        var blocks = new Dictionary<string, Block>
        {
            ["game:rock-granite"] = new Block { Code = new AssetLocation("game:rock-granite"), BlockId = 10 },
            ["game:chest-east"] = new Block { Code = new AssetLocation("game:chest-east"), BlockId = 11 },
        };
        var items = new Dictionary<string, Item>
        {
            ["game:stick"] = new Item(5) { Code = new AssetLocation("game:stick") },
            ["game:boat-raft"] = new Item(6) { Code = new AssetLocation("game:boat-raft") },
        };
        return new EventLogsMapper(blocks, items, null, new Dictionary<string, string> { ["uid-alice"] = "Alice" });
    }

    static EventLogsImporter RunImport(AuditDatabase db, string source, EventLogsMapper mapper, long cutoff, Action<string>? report = null)
    {
        var imp = new EventLogsImporter(db, mapper, source, cutoff, 0, new NullLogger(), report ?? (_ => { }));
        imp.Start();
        while (imp.Running) Thread.Sleep(20);
        return imp;
    }

    public static void Run(Action<bool, string> check, Func<string> tempDb)
    {
        var db = new AuditDatabase(tempDb());
        db.Initialize();
        using (var w = db.OpenWriter())
        {
            var live = AuditRecord.Create(AuditActions.Chat).By("uid-bob", "Bob").WithText("live entry");
            w.Write(new[] { live });
        }

        string source = MakeSource(tempDb());
        long cutoff = DateTimeOffset.UtcNow.AddDays(-30).ToUnixTimeMilliseconds();
        var imp = RunImport(db, source, Mapper(source), cutoff);
        check(imp.Written == 8 && imp.TooOld == 1 && imp.Failed == 0, $"import writes every event, container event split in two ({imp.Progress()})");

        var all = db.Query(new AuditQueryRequest { Limit = 100 }, 100, CancellationToken.None);
        check(all.Entries.Count == 9 && all.Entries[0].Text == "live entry", "imported entries sort below live ones");
        var imported = all.Entries.Skip(1).ToList();
        check(imported.All(e => e.Id < 0 && e.ActorName == "Alice"), "imported ids are negative and the player name is resolved");
        check(imported.Zip(imported.Skip(1)).All(p => p.First.Id > p.Second.Id), "imported entries keep the source order");

        var actions = imported.Select(e => e.Action).ToList();
        check(actions.Count(a => a == AuditActions.BlockBreak) == 1 && actions.Count(a => a == AuditActions.BlockPlace) == 1
            && actions.Contains(AuditActions.EntityKill) && actions.Contains(AuditActions.EntityMount)
            && actions.Contains(AuditActions.ItemDrop) && actions.Contains(AuditActions.ItemPickup)
            && actions.Contains(AuditActions.InventoryPut) && actions.Contains(AuditActions.InventoryTake), "every source type maps to its action");

        var put = imported.First(e => e.Action == AuditActions.InventoryPut);
        check(put.Stacks.Any(s => s.Role == (int)AuditStackRole.Container && s.Code == "game:chest-east")
            && put.Stacks.Any(s => s.Role == (int)AuditStackRole.Put && s.Code == "game:stick" && s.Quantity == 3 && s.Bytes.Length > 0), "container put has the container and the stack");
        var take = imported.First(e => e.Action == AuditActions.InventoryTake);
        check(take.Stacks.Any(s => s.Code == "mymod:gone" && s.Quantity == 2 && s.Bytes.Length == 0), "unknown collectibles are kept by code");

        var drop = imported.First(e => e.Action == AuditActions.ItemDrop);
        var dropStack = new ItemStack(drop.Stacks[0].Bytes);
        check(dropStack.Attributes.GetInt("durability") == 12 && dropStack.StackSize == 4 && drop.X == 5 && drop.Z == 7, "item attributes, quantity and position survive");
        check(drop.Quantity == 4 && put.Quantity == 3 && take.Quantity == 2, "listed entries have their quantity");
        check(drop.TimestampMs > DateTimeOffset.UtcNow.AddHours(-2).ToUnixTimeMilliseconds(), "timestamps read as UTC");

        // Paging works across the negative ids
        var page = db.Query(new AuditQueryRequest { Limit = 3 }, 100, CancellationToken.None);
        var rest = db.Query(new AuditQueryRequest { Limit = 100, BeforeId = page.NextBeforeId }, 100, CancellationToken.None);
        check(page.NextBeforeId < 0 && page.Entries.Count + rest.Entries.Count == 9, "paging continues through imported entries");

        // The "imported" tag is worked out from the id, not stored on each row
        string file = Path.GetFileName(source);
        string? TagOf(AuditEntryDto e) => e.DataJson == null ? null : Newtonsoft.Json.JsonConvert.DeserializeObject<Dictionary<string, string>>(e.DataJson)!.GetValueOrDefault("imported");
        var tags = imported.Select(TagOf).ToList();
        check(tags.All(t => t != null && t.StartsWith(file + "#") && long.TryParse(t.Substring(file.Length + 1), out _))
            && imported.Where(e => e.Action == AuditActions.InventoryPut || e.Action == AuditActions.InventoryTake).Select(TagOf).Distinct().Count() == 1,
            "imported entries are tagged with their file and event, both rows of a container event with the same one");
        check(TagOf(all.Entries[0]) == null, "live entries have no imported tag");
        string dbFile = db.FilePath;
        long Scalar(string sql)
        {
            using var c = new SqliteConnection("Data Source=" + dbFile + ";Mode=ReadOnly");
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = sql;
            return Convert.ToInt64(cmd.ExecuteScalar());
        }
        check(Scalar("SELECT COUNT(*) FROM entries WHERE data LIKE '%imported%'") == 0, "new imports store no tag");
        // Imports from before stored it: the backfill removes it where it is the derived one, and keeps any other
        using (var c = new SqliteConnection("Data Source=" + dbFile))
        {
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "UPDATE entries SET data = json_set(IFNULL(data, '{}'), '$.imported', $tag) WHERE id = $id";
            var pTag = cmd.Parameters.AddWithValue("$tag", "");
            var pId = cmd.Parameters.AddWithValue("$id", 0L);
            foreach (var (e, t) in imported.Zip(tags))
            {
                pId.Value = e.Id;
                pTag.Value = e == imported[^1] ? "renamed.db#1" : t;
                cmd.ExecuteNonQuery();
            }
        }
        check(db.Query(new AuditQueryRequest { Limit = 100 }, 100, CancellationToken.None).Entries.Skip(1).Select(TagOf).SequenceEqual(tags.SkipLast(1).Append("renamed.db#1")),
            "a stored tag is read as it is");
        using (var w = db.OpenWriter())
        {
            check(w.BackfillRowsLeft(AuditBackfill.ImportTags) > 0, "the import tag strip counts the entries it has left");
            int slices = 0;
            while (w.BackfillImportTags(TimeSpan.Zero, chunk: 2)) slices++;
            check(slices >= 3 && !w.BackfillImportTags(TimeSpan.Zero), "the tag backfill works in slices and finishes");
        }
        check(Scalar("SELECT COUNT(*) FROM entries WHERE data LIKE '%imported%'") == 1, "stored tags matching the id are removed, another is kept");
        check(db.Query(new AuditQueryRequest { Limit = 100 }, 100, CancellationToken.None).Entries.Skip(1).Select(TagOf).SequenceEqual(tags.SkipLast(1).Append("renamed.db#1")),
            "tags read the same after the backfill");
        var onlyTag = imported.SkipLast(1).Where(e => e.DataJson == "{\"imported\":" + Newtonsoft.Json.JsonConvert.ToString(TagOf(e)) + "}").ToList();
        check(onlyTag.Count > 0 && onlyTag.All(e => Scalar($"SELECT data IS NULL FROM entries WHERE id = {e.Id}") == 1)
            && Scalar("SELECT COUNT(*) FROM entries WHERE data = '{}'") == 0, "data left empty becomes NULL");

        var again = RunImport(db, source, Mapper(source), cutoff);
        check(again.Written == 0 && db.CountEntries() == 9, "running the import again adds nothing");

        TestDuplicates(check, tempDb);
    }

    /// <summary>Both mods logging at once: what the audit log already has is not imported.</summary>
    static void TestDuplicates(Action<bool, string> check, Func<string> tempDb)
    {
        long t = DateTimeOffset.UtcNow.AddHours(-1).ToUnixTimeMilliseconds();
        AuditRecord R(string action, long ms, int x, int y, int z, string? target, string uid = "uid-alice")
        {
            var r = AuditRecord.Create(action).By(uid, uid).At(x, y, z).WithTarget(target);
            r.TimestampMs = t + ms;
            return r;
        }
        AuditStackData S(AuditStackRole role, string code, int qty) => new() { Role = role, Code = code, Quantity = qty };
        const string Chest = "game:chest-east", Stick = "game:stick", Flint = "game:flint", Rock = "game:rock-granite";

        // The live entries, then the source's: how many of those are left
        int Left(AuditRecord[] live, params AuditRecord[] source)
        {
            var db = new AuditDatabase(tempDb());
            db.Initialize();
            using var w = db.OpenWriter();
            w.Write(live);
            var batch = source.Select((r, i) => (-1000L + i, r)).ToList();
            int removed = new ImportDuplicates(w, -5000, -1).Remove(batch);
            if (removed + batch.Count != source.Length) throw new Exception("FAIL: removed count");
            return batch.Count;
        }

        AuditRecord Break(long ms, int x = 5, string uid = "uid-alice") => R(AuditActions.BlockBreak, ms, x, 6, 7, Rock, uid);
        check(Left(new[] { Break(0) }, Break(900)) == 0, "a block break captured live is not imported");
        check(Left(new[] { Break(0) }, Break(900), Break(1500)) == 1, "one live entry hides only one imported event");
        check(Left(new[] { Break(0) }, Break(0, x: 6), Break(0, uid: "uid-bob"), Break(60_000), R(AuditActions.BlockPlace, 0, 5, 6, 7, Rock), R(AuditActions.BlockBreak, 0, 5, 6, 7, "game:dirt")) == 5,
            "another place, player, time, action or block is another event");
        check(Left(new[] { R(AuditActions.BlockPlace, 0, 5, 6, 7, "game:sign-west").Stack(S(AuditStackRole.Placed, "game:sign-north", 1)) },
            R(AuditActions.BlockPlace, 50, 5, 6, 7, "game:sign-north")) == 0, "a placed block matches by the item it was placed with too");

        // A visit to a chest: a live row per move, one event in the source
        AuditRecord Put(long ms, int x, params (string Code, int Qty)[] items)
        {
            var r = R(AuditActions.InventoryPut, ms, x, 6, 7, Chest);
            foreach (var (code, qty) in items) r.Stack(S(AuditStackRole.Put, code, qty));
            return r;
        }
        var moves = new[] { Put(0, 5, (Stick, 10)), Put(20_000, 5, (Flint, 3)), Put(30_000, 5, (Stick, 5)) };
        check(Left(moves, Put(40_000, 5, (Stick, 15), (Flint, 3))) == 0, "a container visit logged as one event matches the live moves");
        check(Left(moves, Put(40_000, 5, (Stick, 16), (Flint, 3))) == 1, "an event only partly in the log is imported whole");
        check(Left(moves, Put(40_000, 5, (Stick, 16)), Put(41_000, 5, (Stick, 15))) == 1, "an event that didn't match uses nothing up, and the one after it does");
        check(Left(moves, Put(40_000, 5, (Stick, 15)), Put(41_000, 5, (Stick, 1))) == 1, "items already matched don't cover another event");
        check(Left(moves, Put(40_000, 9, (Stick, 5))) == 1, "another container is not matched");
        check(Left(moves, R(AuditActions.InventoryTake, 40_000, 5, 6, 7, Chest).Stack(S(AuditStackRole.Taken, Stick, 5))) == 1, "a take is not matched by a put");

        // Entities, wherever they were
        AuditRecord Mount(long ms, int x, long id) => R(AuditActions.EntityMount, ms, x, 6, 7, "game:boat-raft").WithData("entityid", id);
        check(Left(new[] { Mount(0, 5, 77) }, Mount(300, 40, 77)) == 0 && Left(new[] { Mount(0, 5, 77) }, Mount(300, 5, 78)) == 1, "entities match by their id");
        var saddle = R(AuditActions.InventoryPut, 0, 5, 6, 7, "game:boat").WithData("entityid", 77).Stack(S(AuditStackRole.Put, Stick, 4));
        check(Left(new[] { saddle }, R(AuditActions.InventoryPut, 60_000, 90, 6, 7, "game:boat").WithData("entityid", 77).Stack(S(AuditStackRole.Put, Stick, 4))) == 0, "a container on an entity matches wherever it moved");
        check(Left(new[] { R(AuditActions.PlayerKill, 0, 5, 6, 7, "Bob").WithData("entityid", -9) }, R(AuditActions.PlayerKill, 100, 5, 6, 8, "game:player").WithData("entityid", 5)) == 0,
            "a player kill matches though the source doesn't say who");

        check(Left(new[] { R(AuditActions.EntityKill, 0, 5, 6, 7, "game:player") }, R(AuditActions.PlayerKill, 0, 5, 6, 7, "game:player")) == 0
            && Left(new[] { R(AuditActions.EntityKill, 0, 5, 6, 7, "game:wolf") }, R(AuditActions.PlayerKill, 0, 5, 6, 7, "game:player")) == 1,
            "a player kill from an older import, stored as a killed entity, matches");

        // Pickups are added up live, and a death's drops are on the death's row
        AuditRecord Item(string action, AuditStackRole role, long ms, int x, int qty) => R(action, ms, x, 6, 7, Stick).Stack(S(role, Stick, qty));
        check(Left(new[] { Item(AuditActions.ItemPickup, AuditStackRole.PickedUp, 400, 5, 6) },
            Item(AuditActions.ItemPickup, AuditStackRole.PickedUp, 0, 7, 2), Item(AuditActions.ItemPickup, AuditStackRole.PickedUp, 100, 6, 4), Item(AuditActions.ItemPickup, AuditStackRole.PickedUp, 200, 6, 1)) == 1,
            "pickups added up in one live row match each of theirs, up to what it has");
        check(Left(new[] { Item(AuditActions.PlayerDeath, AuditStackRole.Contents, 0, 5, 6) }, Item(AuditActions.ItemDrop, AuditStackRole.Dropped, 100, 5, 6)) == 0, "drops of a death match the death's row");

        // What a live row covered is remembered from one batch to the next
        {
            var db = new AuditDatabase(tempDb());
            db.Initialize();
            using var w = db.OpenWriter();
            w.Write(new[] { Break(0) });
            var dup = new ImportDuplicates(w, -5000, -1);
            var one = new List<(long, AuditRecord)> { (-1000, Break(100)) };
            var two = new List<(long, AuditRecord)> { (-999, Break(200)) };
            check(dup.Remove(one) == 1 && dup.Remove(two) == 0, "a live entry matched in one batch is not matched again in the next");
        }

        // End to end: a file imported before, seen as another file
        {
            string source = MakeSource(tempDb());
            long cutoff = DateTimeOffset.UtcNow.AddDays(-30).ToUnixTimeMilliseconds();
            var db = new AuditDatabase(tempDb());
            db.Initialize();
            RunImport(db, source, Mapper(source), cutoff);
            // The oldest event trimmed off since: the file looks like another one
            using (var c = new SqliteConnection("Data Source=" + source))
            {
                c.Open();
                using var cmd = c.CreateCommand();
                cmd.CommandText = "DELETE FROM event_logs WHERE id = 1; UPDATE event_logs SET timestamp = strftime('%Y-%m-%d %H:%M:%f', timestamp, '+0.5 seconds') WHERE id = 2;";
                cmd.ExecuteNonQuery();
            }
            var imp = RunImport(db, source, Mapper(source), cutoff);
            check(imp.Written == 0 && imp.Duplicates == 7 && db.CountEntries() == 8 && imp.Progress().Contains("7 already in the audit log"),
                $"a trimmed copy of an imported file adds nothing ({imp.Progress()})");
        }
    }

    /// <summary>Matches the imported entries of a copy of a real database against themselves, for timing: all must be found.</summary>
    public static void RunDuplicates(string copy, int max)
    {
        using var conn = new SqliteConnection("Data Source=" + copy + ";Mode=ReadOnly");
        conn.Open();
        using var w = new AuditDatabase(copy).OpenWriter();
        var dup = new ImportDuplicates(w, 0, 0);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"SELECT e.id, e.ts, p.uid, a.code, t.value, e.x, e.y, e.z, e.entity_id, s.role, c.code, s.qty
FROM (SELECT * FROM entries WHERE id < 0 ORDER BY id LIMIT $max) e JOIN players p ON p.id = e.actor_id JOIN actions a ON a.id = e.action_id
LEFT JOIN targets t ON t.id = e.target_id LEFT JOIN stacks s ON s.entry_id = e.id LEFT JOIN codes c ON c.id = s.code_id ORDER BY e.id";
        cmd.Parameters.AddWithValue("$max", max);
        var batch = new List<(long Id, AuditRecord Record)>();
        long total = 0, found = 0;
        var worst = TimeSpan.Zero;
        var spent = new Stopwatch();
        void Flush()
        {
            total += batch.Count;
            var before = spent.Elapsed;
            spent.Start();
            found += dup.Remove(batch);
            spent.Stop();
            if (spent.Elapsed - before > worst) worst = spent.Elapsed - before;
            foreach (var g in batch.Take(3)) Console.WriteLine($"  not found: {g.Id} {g.Record.Action} {g.Record.Target}");
            batch.Clear();
        }
        using (var r = cmd.ExecuteReader())
        {
            while (r.Read())
            {
                long id = r.GetInt64(0);
                if (batch.Count == 0 || batch[^1].Id != id)
                {
                    if (batch.Count >= 2000) Flush();
                    var rec = AuditRecord.Create(r.GetString(3)).By(r.GetString(2), "").At(r.GetInt32(5), r.GetInt32(6), r.GetInt32(7)).WithTarget(r.IsDBNull(4) ? null : r.GetString(4));
                    rec.TimestampMs = r.GetInt64(1);
                    if (!r.IsDBNull(8)) rec.WithData("entityid", r.GetInt64(8));
                    batch.Add((id, rec));
                }
                if (!r.IsDBNull(9)) batch[^1].Record.Stack(new AuditStackData { Role = (AuditStackRole)r.GetInt32(9), Code = r.GetString(10), Quantity = r.GetInt32(11) });
            }
        }
        Flush();
        Console.WriteLine($"{found:N0} of {total:N0} found in {spent.Elapsed.TotalSeconds:0.0} s, slowest batch {worst.TotalMilliseconds:0} ms");
    }

    /// <summary>
    /// Both mods logging at once, made from a real file: its events become the rows the live capture would have written
    /// (a container visit in moves, pickups added up, slightly other times), some left out, and the file is then
    /// imported on top. Every event with live rows must be skipped and every other one imported.
    /// </summary>
    public static void RunOverlap(string source, double missing, Func<string> tempDb)
    {
        var mapper = new EventLogsMapper(new Dictionary<string, Block>(), new Dictionary<string, Item>(), null, new Dictionary<string, string>());
        var random = new Random(1);
        var live = new List<AuditRecord>();
        var pending = new Dictionary<(string, string), AuditRecord>();
        long captured = 0, left = 0;
        var leftOut = new Dictionary<string, int>();
        using (var conn = new SqliteConnection("Data Source=" + source + ";Mode=ReadOnly"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT id, log_type, player_uid, timestamp, data_blob, entity_snapshot FROM event_logs ORDER BY id";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var e = EventLogsFormat.Decode(r.GetInt64(0), r.GetInt32(1), r.GetString(2), EventLogsFormat.ParseTimestamp(r.GetString(3), 0), (byte[])r.GetValue(4), null);
                foreach (var rec in mapper.Map(e).Take(2).ToList())
                {
                    if (random.NextDouble() < missing)
                    {
                        left++;
                        leftOut[rec.Action] = leftOut.GetValueOrDefault(rec.Action) + 1;
                        continue;
                    }
                    captured++;
                    rec.WithExtra(null);
                    long ts = rec.TimestampMs;
                    rec.TimestampMs += random.Next(-300, 301);
                    if (AuditActions.IsTake(rec.Action) || AuditActions.IsPut(rec.Action))
                    {
                        // A move per item, some in two, over up to a minute before the visit was logged
                        foreach (var s in rec.Stacks.Where(s => s.Role != AuditStackRole.Container))
                        {
                            int first = s.Quantity > 1 && random.Next(3) == 0 ? random.Next(1, s.Quantity) : s.Quantity;
                            foreach (int q in new[] { first, s.Quantity - first })
                            {
                                if (q <= 0) continue;
                                var move = AuditRecord.Create(rec.Action).By(rec.ActorUid, "").At(rec.X, rec.Y, rec.Z).WithTarget(rec.Target).Qty(q)
                                    .Stack(new AuditStackData { Role = s.Role, Class = s.Class, Code = s.Code, Quantity = q });
                                move.Data = rec.Data;
                                move.TimestampMs = ts - random.Next(0, 60_000);
                                live.Add(move);
                            }
                        }
                    }
                    else if (rec.Action is AuditActions.ItemPickup or AuditActions.ItemDrop)
                    {
                        if (pending.TryGetValue((rec.ActorUid!, rec.Action), out var sum) && Math.Abs(ts - sum.TimestampMs) < 500 && Math.Abs(sum.X - rec.X) <= 3 && Math.Abs(sum.Y - rec.Y) <= 3 && Math.Abs(sum.Z - rec.Z) <= 3)
                            sum.Stack(rec.Stacks[0]);
                        else live.Add(pending[(rec.ActorUid!, rec.Action)] = rec);
                    }
                    else live.Add(rec);
                }
            }
        }
        var db = new AuditDatabase(tempDb());
        db.Initialize();
        using (var w = db.OpenWriter())
        {
            live = live.OrderBy(l => l.TimestampMs).ToList();
            for (int i = 0; i < live.Count; i += 5000) w.Write(live.GetRange(i, Math.Min(5000, live.Count - i)));
        }
        var sw = Stopwatch.StartNew();
        var imp = RunImport(db, source, mapper, long.MinValue);
        Console.WriteLine($"{imp.Progress()} in {sw.Elapsed.TotalSeconds:0.0} s");
        Console.WriteLine($"{live.Count:N0} live rows for {captured:N0} events: {imp.Duplicates:N0} skipped. {left:N0} events only in the file: {imp.Written:N0} imported.");
        using (var conn = new SqliteConnection("Data Source=" + db.FilePath + ";Mode=ReadOnly"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT a.code, COUNT(*) FROM entries e JOIN actions a ON a.id = e.action_id WHERE e.id < 0 GROUP BY 1";
            using var r = cmd.ExecuteReader();
            var got = new Dictionary<string, int>();
            while (r.Read()) got[r.GetString(0)] = r.GetInt32(1);
            foreach (string action in got.Keys.Union(leftOut.Keys).OrderBy(k => k))
                Console.WriteLine($"  {action,-16} only in the file {leftOut.GetValueOrDefault(action),7:N0}, imported {got.GetValueOrDefault(action),7:N0}");
        }
        SqliteConnection.ClearAllPools();
        File.Delete(db.FilePath);
    }

    /// <summary>Imports a real file into a copy of a database that has its events from an earlier import, as if it were another file.</summary>
    public static void RunAgain(string source, string copy)
    {
        var db = new AuditDatabase(copy);
        db.Initialize();
        long cutoff, earlierLast;
        using (var conn = new SqliteConnection("Data Source=" + copy))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            // The earlier import gets another key. Events older than what it kept are passed over at once
            cmd.CommandText = "SELECT key FROM meta WHERE key LIKE 'import:eventlogs:%:base' LIMIT 1";
            string key = ((string)cmd.ExecuteScalar()!)[..^":base".Length];
            cmd.CommandText = $"SELECT value + 0 FROM meta WHERE key = '{key}:last'";
            earlierLast = (long)cmd.ExecuteScalar()!;
            cmd.CommandText = "SELECT MIN(ts) FROM entries WHERE id < 0";
            cutoff = (long)cmd.ExecuteScalar()!;
            cmd.CommandText = $@"UPDATE meta SET key = replace(key, '{key}', 'import:earlier') WHERE key LIKE '{key}%';
INSERT INTO meta SELECT '{key}:last', ((SELECT MIN(id) FROM entries) - value) / 2 - 1 FROM meta WHERE key = 'import:earlier:base';
INSERT INTO meta SELECT '{key}:reserved', value FROM meta WHERE key = 'import:earlier:reserved';
INSERT INTO meta SELECT '{key}:base', (SELECT MIN(id) FROM entries) - 2 - 2 * value FROM meta WHERE key = 'import:earlier:reserved';";
            cmd.ExecuteNonQuery();
        }
        long before = db.CountEntries();
        var mapper = new EventLogsMapper(new Dictionary<string, Block>(), new Dictionary<string, Item>(), null, new Dictionary<string, string>());
        var sw = Stopwatch.StartNew();
        var imp = new EventLogsImporter(db, mapper, source, cutoff, 0, new NullLogger(), msg => Console.WriteLine($"[{sw.Elapsed:mm\\:ss}] {msg}"));
        imp.Start();
        bool past = false;
        while (imp.Running)
        {
            if (!past && imp.LastSourceId >= earlierLast)
            {
                past = true;
                Console.WriteLine($"[{sw.Elapsed:mm\\:ss}] Past the end of the earlier import: {imp.Progress()}");
            }
            // The file may have grown since: some new events are enough
            if (imp.LastSourceId >= earlierLast + 200_000) imp.Cancel();
            Thread.Sleep(1);
        }
        Console.WriteLine($"{before:N0} entries before, {db.CountEntries():N0} after");
        using var c = new SqliteConnection("Data Source=" + copy + ";Mode=ReadOnly");
        c.Open();
        using var q = c.CreateCommand();
        q.CommandText = @"SELECT a.code, e.id, e.ts, t.value, e.x, e.y, e.z, (SELECT group_concat(s.role || ':' || c.code || ' x' || s.qty, ', ') FROM stacks s JOIN codes c ON c.id = s.code_id WHERE s.entry_id = e.id)
FROM entries e JOIN actions a ON a.id = e.action_id LEFT JOIN targets t ON t.id = e.target_id
WHERE e.id < (SELECT value + 0 FROM meta WHERE key = 'import:earlier:base') ORDER BY e.id LIMIT 8";
        using var r = q.ExecuteReader();
        while (r.Read()) Console.WriteLine("  imported again: " + string.Join(" | ", Enumerable.Range(0, r.FieldCount).Select(i => r.GetValue(i))));
    }

    /// <summary>Full import of a real file into a throwaway database, for timing and a sanity check.</summary>
    public static void RunReal(string source, Func<string> tempDb)
    {
        string target = tempDb();
        var db = new AuditDatabase(target);
        db.Initialize();
        var mapper = new EventLogsMapper(new Dictionary<string, Block>(), new Dictionary<string, Item>(), null, new Dictionary<string, string>());
        var sw = Stopwatch.StartNew();
        var imp = RunImport(db, source, mapper, long.MinValue, msg => Console.WriteLine($"[{sw.Elapsed:mm\\:ss}] {msg}"));
        Console.WriteLine($"Finished in {sw.Elapsed}: {imp.Progress()}");
        Console.WriteLine($"Target size: {new FileInfo(target).Length / 1e6:N0} MB ({target})");
        using var conn = new SqliteConnection("Data Source=" + target + ";Mode=ReadOnly");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT a.code, COUNT(*) FROM entries e JOIN actions a ON a.id = e.action_id GROUP BY a.code ORDER BY 2 DESC";
        using var r = cmd.ExecuteReader();
        while (r.Read()) Console.WriteLine($"  {r.GetString(0),-16} {r.GetInt64(1):N0}");
    }

}
