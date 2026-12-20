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
