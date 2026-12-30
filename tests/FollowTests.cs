using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using AuditManager;
using Microsoft.Data.Sqlite;
using Vintagestory.API.Common;
using Vintagestory.API.Datastructures;

/// <summary>Follow: stack fingerprints, the trail walker, "all similar", entities, and the backfill of old rows.</summary>
static class FollowTests
{
    const string Pick = "game:pickaxe-iron";

    static byte[] Bytes(int? durability = null, float? temperature = null, string? name = null, int id = 7)
    {
        var stack = new ItemStack { Class = EnumItemClass.Item, Id = id, StackSize = 1 };
        if (durability != null) stack.Attributes.SetInt("durability", durability.Value);
        if (temperature != null)
        {
            var t = new TreeAttribute();
            t.SetFloat("temperature", temperature.Value);
            stack.Attributes["temperature"] = t;
        }
        if (name != null) stack.Attributes.SetString("title", name);
        return stack.ToBytes();
    }

    static byte[] Worn(float condition, int size = 1)
    {
        var stack = new ItemStack { Class = EnumItemClass.Item, Id = 7, StackSize = size };
        stack.Attributes.SetFloat("condition", condition);
        return stack.ToBytes();
    }

    static long? Fp(byte[] bytes) => StackFingerprint.FromBytes(bytes, (int)EnumItemClass.Item, Pick);

    static AuditRecord Row(string action, string uid, string name, long ts, int x, int z, AuditStackRole role, byte[] stack, long entityId = 0)
    {
        var r = AuditRecord.Create(action).By(uid, name).At(x, 100, z);
        r.TimestampMs = ts;
        if (role != AuditStackRole.Other) r.Stack(new AuditStackData { Role = role, Class = EnumItemClass.Item, Code = Pick, Quantity = 1, Bytes = stack });
        if (entityId != 0) r.WithData("entityid", entityId);
        return r.Qty(1);
    }

    /// <summary>--trail &lt;db&gt; &lt;entry&gt; &lt;stack&gt;: prints the trail of a stack in a real database (read-only).</summary>
    public static void PrintTrail(string file, long entryId, int index)
    {
        var db = new AuditDatabase(file);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var r = db.QueryTrail(new AuditQueryRequest { FollowMode = FollowModes.Trail, FollowEntryId = entryId, FollowStackIndex = index },
            new AuditTrail.Options(), CancellationToken.None);
        Console.WriteLine($"{r.Entries.Count} rows in {sw.ElapsedMilliseconds} ms, cut newest {r.TrailCutNewest}, cut oldest {r.TrailCutOldest}");
        foreach (var e in r.Entries)
        {
            var s = e.Stacks.FirstOrDefault(x => x.Index == e.TrailStack);
            var role = (AuditStackRole)(s?.Role ?? 0);
            Console.WriteLine($"{e.Id,12} {DateTimeOffset.FromUnixTimeMilliseconds(e.TimestampMs):yyyy-MM-dd HH:mm} {e.Action,-12} {e.ActorName,-26} {e.X},{e.Y},{e.Z} {e.Target} "
                + $"{AuditTrail.KindBefore(role, e.Action)} -> {AuditTrail.KindAfter(role, e.Action)}{(e.Uncertain ? " (?)" : "")}"
                + (e.TrailBranch ? $"   [other way {(e.BranchForward ? "on" : "back")} from {e.BranchFromId}]" : ""));
        }
    }

    /// <summary>--refresh-fingerprints &lt;db&gt;: runs the fingerprint refresh on a database (a copy: it writes), in slices like the server, timed.</summary>
    public static void RefreshFingerprints(string file)
    {
        var db = new AuditDatabase(file);
        using (var conn = new SqliteConnection("Data Source=" + file))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM meta WHERE key LIKE 'follow_fpv%'";
            cmd.ExecuteNonQuery();
        }
        SqliteConnection.ClearAllPools();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        int slices = 0;
        long longest = 0;
        using (var w = db.OpenWriter())
        {
            while (true)
            {
                var slice = System.Diagnostics.Stopwatch.StartNew();
                bool more = w.BackfillFollow(TimeSpan.FromMilliseconds(200));
                longest = Math.Max(longest, slice.ElapsedMilliseconds);
                slices++;
                if (!more) break;
            }
        }
        Console.WriteLine($"refreshed in {sw.ElapsedMilliseconds} ms, {slices} slices, longest {longest} ms");
    }

    public static void Run(Action<bool, string> check, Func<string> tempDb)
    {
        // Fingerprints
        check(Fp(Bytes(100)) == Fp(Bytes(80, 650)) && Fp(Bytes()) == Fp(Bytes(3)),
            "fingerprint ignores durability and temperature");
        check(Fp(Bytes(100, name: "Ol' Faithful")) != Fp(Bytes(100)), "a named item has a fingerprint of its own");
        check(Fp(Bytes(100, id: 8)) == Fp(Bytes(100)) && StackFingerprint.FromBytes(Bytes(), (int)EnumItemClass.Item, "game:pickaxe-copper") != Fp(Bytes()),
            "the code makes the fingerprint, not the world-specific id");
        check(Fp(Worn(1f)) == Fp(Worn(0.25f)) && Fp(Worn(1f)) == Fp(Bytes()), "fingerprint ignores the condition of clothes");
        check(Fp(new byte[] { 1, 2, 3 }) == null, "unreadable bytes have no fingerprint");
        var sample = Bytes(87, 300, "Ledger");
        var sw = System.Diagnostics.Stopwatch.StartNew();
        for (int i = 0; i < 100_000; i++) Fp(sample);
        Console.WriteLine($"      (fingerprinting 100k stacks took {sw.ElapsedMilliseconds} ms)");
        check(AuditTrail.DurabilityFits(100, 90, true) && !AuditTrail.DurabilityFits(90, 99, true) && AuditTrail.DurabilityFits(null, 50, true)
            && !AuditTrail.DurabilityFits(50, null, true) && AuditTrail.DurabilityFits(90, 100, false), "durability only goes down along a trail");

        var db = new AuditDatabase(tempDb());
        db.Initialize();
        long t = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 3_600_000;
        const long Min = 60_000;
        using (var w = db.OpenWriter())
        {
            w.Write(new[]
            {
                /* 1 */ Row(AuditActions.InventoryPut, "c", "Carol", t - 10 * Min, 10, 10, AuditStackRole.Put, Bytes(100)),
                /* 2 */ Row(AuditActions.InventoryTake, "a", "Alice", t, 10, 10, AuditStackRole.Taken, Bytes(100)),
                // Someone else's identical pickaxe somewhere else: not on the trail
                /* 3 */ Row(AuditActions.InventoryTake, "e", "Eve", t + Min / 2, 500, 500, AuditStackRole.Taken, Bytes(100)),
                /* 4 */ Row(AuditActions.ItemDrop, "a", "Alice", t + Min, 20, 20, AuditStackRole.Dropped, Bytes(95)),
                // Two pickups near the drop within a minute: the hop is uncertain
                /* 5 */ Row(AuditActions.ItemPickup, "b", "Bob", t + 2 * Min, 22, 21, AuditStackRole.PickedUp, Bytes(95)),
                /* 6 */ Row(AuditActions.ItemPickup, "d", "Dave", t + 2 * Min + 20_000, 19, 20, AuditStackRole.PickedUp, Bytes(95)),
                // A pickup far away: never a candidate
                /* 7 */ Row(AuditActions.ItemPickup, "f", "Frank", t + 2 * Min, 400, 400, AuditStackRole.PickedUp, Bytes(95)),
                /* 8 */ Row(AuditActions.InventoryPut, "b", "Bob", t + 3 * Min, 30, 30, AuditStackRole.Put, Bytes(90)),
                // Taken from chest B but with more durability: another pickaxe, skipped
                /* 9 */ Row(AuditActions.InventoryTake, "b", "Bob", t + 4 * Min, 30, 30, AuditStackRole.Taken, Bytes(99)),
                /* 10 */ Row(AuditActions.InventoryTake, "b", "Bob", t + 5 * Min, 30, 30, AuditStackRole.Taken, Bytes(85)),
                // A named pickaxe going the same way: a different item
                /* 11 */ Row(AuditActions.InventoryPut, "b", "Bob", t + 6 * Min, 30, 30, AuditStackRole.Put, Bytes(85, name: "Ol' Faithful")),
                // A boat: rows about one entity
                /* 12 */ Row(AuditActions.EntityMount, "a", "Alice", t + 7 * Min, 50, 50, AuditStackRole.Other, Bytes(), entityId: 555),
                /* 13 */ Row(AuditActions.EntityDismount, "a", "Alice", t + 8 * Min, 90, 90, AuditStackRole.Other, Bytes(), entityId: 555),
                /* 14 */ Row(AuditActions.EntityMount, "b", "Bob", t + 9 * Min, 90, 90, AuditStackRole.Other, Bytes(), entityId: 556),
            });
        }

        var trail = db.QueryTrail(new AuditQueryRequest { FollowMode = FollowModes.Trail, FollowEntryId = 4, FollowStackIndex = 0 },
            new AuditTrail.Options(), CancellationToken.None);
        var ids = trail.Entries.Where(e => !e.TrailBranch).Select(e => e.Id).Reverse().ToList();
        check(trail.IsTrail && ids.SequenceEqual(new long[] { 1, 2, 4, 5, 8, 10 }),
            "trail goes chest A -> Alice -> ground -> Bob -> chest B -> Bob, both ways from the drop (got " + string.Join(",", ids) + ")");
        check(trail.Entries[0].Id == 10 && trail.Entries[^1].Id == 1, "a trail comes newest first, like the other lists");
        check(trail.Entries.Single(e => e.Id == 5).Uncertain && trail.Entries.Where(e => e.Id != 5 && !e.TrailBranch).All(e => !e.Uncertain),
            "only the pickup with a rival pickup close by is uncertain");
        check(!trail.TrailCutNewest && !trail.TrailCutOldest, "a short trail is not cut");
        check(trail.Entries.All(e => e.Quantity == 1), "trail entries have their quantity");

        // The fork at the drop: Dave's pickup is the other way, listed right above the drop it forks from
        var order = trail.Entries.Select(e => (e.Id, e.TrailBranch)).ToList();
        int dropAt = order.IndexOf((4, false));
        var branch = trail.Entries.SingleOrDefault(e => e.TrailBranch);
        check(branch is { Id: 6, BranchFromId: 4, BranchFromStack: 0, BranchForward: true } && dropAt > 0 && order[dropAt - 1] == (6, true),
            "an uncertain hop shows the other way next to the hop it forks from");
        var otherWay = db.QueryTrail(new AuditQueryRequest { FollowMode = FollowModes.Trail, FollowEntryId = 4, TrailChoices = { 4, 0, 1, 6, 0 } },
            new AuditTrail.Options(), CancellationToken.None);
        var otherIds = otherWay.Entries.Where(e => !e.TrailBranch).Select(e => e.Id).Reverse().ToList();
        check(otherIds.SequenceEqual(new long[] { 1, 2, 4, 6 }) && otherWay.Entries.Any(e => e.TrailBranch && e.Id == 5),
            "following the other way walks it, and the first way becomes the other way (got " + string.Join(",", otherIds) + ")");
        var badChoice = db.QueryTrail(new AuditQueryRequest { FollowMode = FollowModes.Trail, FollowEntryId = 4, TrailChoices = { 4, 0, 1, 7, 0 } },
            new AuditTrail.Options(), CancellationToken.None);
        check(badChoice.Entries.Where(e => !e.TrailBranch).Select(e => e.Id).Reverse().SequenceEqual(ids), "a choice that is no candidate is ignored");

        var fromEnd = db.QueryTrail(new AuditQueryRequest { FollowMode = FollowModes.Trail, FollowEntryId = 10 }, new AuditTrail.Options(), CancellationToken.None);
        check(fromEnd.Entries.Where(e => !e.TrailBranch).Select(e => e.Id).Reverse().SequenceEqual(ids), "the same trail from its newest row");
        var cut = db.QueryTrail(new AuditQueryRequest { FollowMode = FollowModes.Trail, FollowEntryId = 4 }, new AuditTrail.Options { MaxHops = 1 }, CancellationToken.None);
        check(cut.Entries.Where(e => !e.TrailBranch).Select(e => e.Id).Reverse().SequenceEqual(new long[] { 2, 4, 5 }) && cut.TrailCutNewest && cut.TrailCutOldest, "the hop limit cuts both ends");
        var tight = db.QueryTrail(new AuditQueryRequest { FollowMode = FollowModes.Trail, FollowEntryId = 4 }, new AuditTrail.Options { PickupRadius = 1 }, CancellationToken.None);
        check(tight.Entries.Where(e => !e.TrailBranch).Select(e => e.Id).Reverse().SequenceEqual(new long[] { 1, 2, 4, 6 }) && !tight.Entries.Any(e => e.Uncertain),
            "a smaller pickup radius leaves only the pickup right by the drop");
        check(db.QueryTrail(new AuditQueryRequest { FollowMode = FollowModes.Trail, FollowEntryId = 999 }, new AuditTrail.Options(), CancellationToken.None).Entries.Count == 0,
            "a missing stack gives an empty trail");

        var similar = db.Query(new AuditQueryRequest { FollowMode = FollowModes.Similar, FollowEntryId = 4, FollowStackIndex = 0 }, 100, CancellationToken.None);
        check(similar.Entries.Select(e => e.Id).SequenceEqual(new long[] { 10, 9, 8, 7, 6, 5, 4, 3, 2, 1 }), "all similar: every row with the same fingerprint, newest first");
        var similarBob = db.Query(new AuditQueryRequest { FollowMode = FollowModes.Similar, FollowEntryId = 4, Player = "Bob" }, 100, CancellationToken.None);
        check(similarBob.Entries.Select(e => e.Id).SequenceEqual(new long[] { 10, 9, 8, 5 }), "all similar combines with the player filter");
        var page = db.Query(new AuditQueryRequest { FollowMode = FollowModes.Similar, FollowEntryId = 4, Limit = 4 }, 100, CancellationToken.None);
        var page2 = db.Query(new AuditQueryRequest { FollowMode = FollowModes.Similar, FollowEntryId = 4, Limit = 4, BeforeId = page.NextBeforeId }, 100, CancellationToken.None);
        check(page.Entries.Count == 4 && page2.Entries.Select(e => e.Id).SequenceEqual(new long[] { 6, 5, 4, 3 }), "all similar pages");

        var boat = db.Query(new AuditQueryRequest { FollowMode = FollowModes.Entity, FollowEntityId = 555 }, 100, CancellationToken.None);
        check(boat.Entries.Select(e => e.Id).SequenceEqual(new long[] { 13, 12 }), "following an entity finds its rows");
        var boatMounts = db.Query(new AuditQueryRequest { FollowMode = FollowModes.Entity, FollowEntityId = 555, Actions = { AuditActions.EntityMount } }, 100, CancellationToken.None);
        check(boatMounts.Entries.Select(e => e.Id).SequenceEqual(new long[] { 12 }), "following an entity combines with the action filter");

        // Rows from before Follow: no fingerprints or entity ids until the backfill fills them in
        using (var conn = new SqliteConnection("Data Source=" + db.FilePath))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE stacks SET fp = NULL; UPDATE entries SET entity_id = NULL;"
                + " INSERT OR REPLACE INTO meta(key, value) VALUES('follow_end', '14'), ('follow_done', '0');";
            cmd.ExecuteNonQuery();
        }
        SqliteConnection.ClearAllPools();
        check(db.Query(new AuditQueryRequest { FollowMode = FollowModes.Entity, FollowEntityId = 555 }, 100, CancellationToken.None).Entries.Count == 0,
            "old rows have no entity id before the backfill");
        using (var w = db.OpenWriter())
        {
            check(w.BackfillRowsLeft(AuditBackfill.Follow) >= 0, "the follow backfill can count what it has left");
            int slices = 0;
            while (w.BackfillFollow(TimeSpan.Zero, chunk: 4)) slices++;
            check(slices >= 3, "the follow backfill works in slices");
        }
        var again = db.QueryTrail(new AuditQueryRequest { FollowMode = FollowModes.Trail, FollowEntryId = 4 }, new AuditTrail.Options(), CancellationToken.None);
        check(again.Entries.Where(e => !e.TrailBranch).Select(e => e.Id).Reverse().SequenceEqual(ids), "the backfilled rows give the same trail");
        check(db.Query(new AuditQueryRequest { FollowMode = FollowModes.Entity, FollowEntityId = 555 }, 100, CancellationToken.None).Entries.Count == 2,
            "the backfilled rows are found by entity");

        // A stack imported by code only (no bytes): it matches the item, and its unknown durability fits anywhere
        check(Fp(Array.Empty<byte>()) == Fp(Bytes()) && Fp(Array.Empty<byte>()) == Fp(Bytes(40)), "a stack without bytes has its code's fingerprint");
        using (var w = db.OpenWriter())
        {
            /* 15 */ w.Write(new[] { Row(AuditActions.ItemDrop, "b", "Bob", t + 10 * Min, 31, 31, AuditStackRole.Dropped, Array.Empty<byte>()) });
        }
        var withImported = db.QueryTrail(new AuditQueryRequest { FollowMode = FollowModes.Trail, FollowEntryId = 4 }, new AuditTrail.Options(), CancellationToken.None);
        check(withImported.Entries.Where(e => !e.TrailBranch).Select(e => e.Id).Reverse().SequenceEqual(ids.Append(15)), "a trail goes on through a stack stored without bytes");
        var fromImported = db.QueryTrail(new AuditQueryRequest { FollowMode = FollowModes.Trail, FollowEntryId = 15 }, new AuditTrail.Options(), CancellationToken.None);
        check(fromImported.Entries.Where(e => !e.TrailBranch).Select(e => e.Id).Reverse().SequenceEqual(ids.Append(15)), "a trail can start from a stack stored without bytes");

        // Databases whose first backfill skipped those stacks: the second pass gives them their code's fingerprint
        using (var conn = new SqliteConnection("Data Source=" + db.FilePath))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE stacks SET fp = NULL WHERE length(blob) = 0 AND blob_id IS NULL; DELETE FROM meta WHERE key = 'follow_codeonly';"
                + " INSERT OR REPLACE INTO meta(key, value) VALUES('follow_end', '15'), ('follow_done', '15');";
            cmd.ExecuteNonQuery();
        }
        SqliteConnection.ClearAllPools();
        check(db.QueryTrail(new AuditQueryRequest { FollowMode = FollowModes.Trail, FollowEntryId = 4 }, new AuditTrail.Options(), CancellationToken.None)
            .Entries.Where(e => !e.TrailBranch).Select(e => e.Id).Reverse().SequenceEqual(ids), "before the second pass the trail stops at the stack without a fingerprint");
        using (var w = db.OpenWriter())
        {
            while (w.BackfillFollow(TimeSpan.Zero)) { }
            check(!w.BackfillFollow(TimeSpan.FromSeconds(1)), "the second pass finishes and stays finished");
        }
        check(db.QueryTrail(new AuditQueryRequest { FollowMode = FollowModes.Trail, FollowEntryId = 4 }, new AuditTrail.Options(), CancellationToken.None)
            .Entries.Where(e => !e.TrailBranch).Select(e => e.Id).Reverse().SequenceEqual(ids.Append(15)), "after the second pass the trail goes on through it");

        CraftTrail(check, tempDb);
        ContainerLife(check, tempDb);
        CarryLife(check, tempDb);
        LaunchedLife(check, tempDb);
        FallingBlocks(check, tempDb);
        SetDownBag(check, tempDb);
        Explosions(check, tempDb);
        WrittenWordLife(check, tempDb);
        StolenLife(check, tempDb);
        SoldLife(check, tempDb);
        ChangedByMods(check, tempDb);
        ExtraIgnoredKeys(check, tempDb);
        DressedLife(check, tempDb);
        ManagedLife(check, tempDb);
        CorpseLife(check, tempDb);
        PlayerLife(check, tempDb);
        Origins(check, tempDb);
    }

    /// <summary>Things that get another fingerprint on their way, or are made by mods' machines.</summary>
    static void ChangedByMods(Action<bool, string> check, Func<string> tempDb)
    {
        const string Chest = "game:chest-east", Chiseled = "game:chiseledblock", Ore = "game:ore-rich-copper-granite", Slab = "stonequarry:stoneslab-large-north",
            Rock = "game:rock-granite", Dough = "game:dough-rye", Flour = "game:flour-rye", Plank = "game:plank-oak",
            Pit = "game:firepit-lit", Crucible = "game:crucible-red-smelted", Nugget = "game:nugget-nativecopper";
        var db = new AuditDatabase(tempDb());
        db.Initialize();
        long t = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 7_200_000;
        int n = 0;
        AuditStackData S(AuditStackRole role, string code, EnumItemClass cls, Action<ITreeAttribute>? with = null)
        {
            var stack = new ItemStack { Class = cls, Id = 7, StackSize = 1 };
            with?.Invoke(stack.Attributes);
            return new() { Role = role, Class = cls, Code = code, Quantity = 1, Bytes = stack.ToBytes() };
        }
        AuditRecord R(string action, string uid, int x, string? target, params AuditStackData[] stacks)
        {
            var r = AuditRecord.Create(action).By(uid, uid).At(x, 100, x).WithTarget(target).Qty(1);
            r.TimestampMs = t + n++ * 60_000;
            foreach (var s in stacks) r.Stack(s);
            return r;
        }
        const EnumItemClass B = EnumItemClass.Block, I = EnumItemClass.Item;
        Action<ITreeAttribute> Shape(int shape, bool held = false) => a =>
        {
            a.SetInt("cuboids", shape);
            if (held) a.SetInt("chiselPickupFacing", 2);
            if (held) a.SetInt("quality", 3);
        };
        using (var w = db.OpenWriter())
        {
            w.Write(new[]
            {
                // A chiseled block placed, chiseled further, broken, picked up: the item has keys the block doesn't
                /* 1 */ R(AuditActions.InventoryTake, "ann", 0, Chest, S(AuditStackRole.Taken, Chiseled, B, Shape(1, true))),
                /* 2 */ R(AuditActions.BlockPlace, "ann", 5, Chiseled, S(AuditStackRole.Placed, Chiseled, B, Shape(1))),
                /* 3 */ R(AuditActions.BlockBreak, "ben", 5, Chiseled, S(AuditStackRole.Broken, Chiseled, B, Shape(2))),
                /* 4 */ R(AuditActions.ItemPickup, "ben", 5, Chiseled, S(AuditStackRole.PickedUp, Chiseled, B, Shape(2, true))),
                /* 5 */ R(AuditActions.InventoryPut, "ben", 9, Chest, S(AuditStackRole.Put, Chiseled, B, Shape(2, true))),
                // Another kind of block at the same spot is not it
                /* 6 */ R(AuditActions.BlockPlace, "ann", 20, Slab, S(AuditStackRole.Placed, Slab, B)),
                /* 7 */ R(AuditActions.BlockBreak, "ben", 20, Rock, S(AuditStackRole.Broken, Rock, B)),
                // Ore: a block that drops as the item of the same code
                /* 8 */ R(AuditActions.BlockBreak, "cal", 40, Ore, S(AuditStackRole.Broken, Ore, B)),
                /* 9 */ R(AuditActions.ItemPickup, "cal", 40, Ore, S(AuditStackRole.PickedUp, Ore, I)),
                /* 10 */ R(AuditActions.InventoryPut, "cal", 41, Chest, S(AuditStackRole.Put, Ore, I)),
                // Rock taken off a StoneQuarry slab was the slab
                /* 11 */ R(AuditActions.BlockPlace, "dee", 60, Slab, S(AuditStackRole.Placed, Slab, B)),
                /* 12 */ R(AuditActions.InventoryTake, "dee", 60, Slab, S(AuditStackRole.Taken, Rock, B)).WithData("inventory", "SQ_StoneSlab-60/100/60"),
                /* 13 */ R(AuditActions.InventoryPut, "dee", 61, Chest, S(AuditStackRole.Put, Rock, B)),
                // Dough mixed out of flour
                /* 14 */ R(AuditActions.InventoryPut, "eve", 80, "aculinaryartillery:mixingbowl", S(AuditStackRole.Put, Flour, I)).WithData("inventory", "mixingbowl-80/100/80"),
                /* 15 */ R(AuditActions.InventoryTake, "eve", 80, "aculinaryartillery:mixingbowl", S(AuditStackRole.Taken, Dough, I)).WithData("inventory", "mixingbowl-80/100/80"),
                // Crafted by shift-click straight into an open chest, taken out later; and into a crate on a boat
                /* 16 */ R(AuditActions.Craft, "fay", 90, Plank, S(AuditStackRole.MadeInto, Plank, I)).WithData("inventory", "chest-90/100/90"),
                /* 17 */ R(AuditActions.InventoryTake, "gus", 90, Chest, S(AuditStackRole.Taken, Plank, I)).WithData("inventory", "chest-90/100/90"),
                /* 18 */ R(AuditActions.Craft, "hal", 95, Plank, S(AuditStackRole.MadeInto, Plank, I)).WithData("entityid", 77),
                /* 19 */ R(AuditActions.InventoryTake, "ida", 99, "game:boat-sailed-oak", S(AuditStackRole.Taken, Plank, I)).WithData("entityid", 77),
                // A smelted crucible put back into the firepit and taken again, then another firing
                /* 20 */ R(AuditActions.InventoryPut, "jon", 110, Pit, S(AuditStackRole.Put, Crucible, B)).WithData("inventory", "smelting-110/100/110"),
                /* 21 */ R(AuditActions.InventoryPut, "jon", 110, Pit, S(AuditStackRole.Put, Nugget, I)).WithData("inventory", "smelting-110/100/110"),
                /* 22 */ R(AuditActions.InventoryTake, "jon", 110, Pit, S(AuditStackRole.Taken, Crucible, B, a => a.SetInt("units", 100))).WithData("inventory", "smelting-110/100/110"),
                /* 23 */ R(AuditActions.InventoryTake, "jon", 110, Pit, S(AuditStackRole.Taken, Crucible, B, a => a.SetInt("units", 200))).WithData("inventory", "smelting-110/100/110"),
            });
        }
        string Follow(long entry) => string.Join(",", db.QueryTrail(new AuditQueryRequest { FollowMode = FollowModes.Trail, FollowEntryId = entry },
            new AuditTrail.Options(), CancellationToken.None).Entries.Where(e => !e.TrailBranch).Select(e => e.Id).Reverse());
        void Is(string expected, string what, params long[] from)
        {
            foreach (long entry in from) check(Follow(entry) == expected, $"{what}, from row {entry} (got {Follow(entry)})");
        }
        Is("1,2,3,4,5", "a chiseled block is followed through being placed, chiseled further, broken and picked up", 1, 2, 3, 4, 5);
        Is("6", "a block isn't taken for one of another code at its spot", 6);
        Is("8,9,10", "ore is followed from the block to the item it drops as", 8, 9, 10);
        Is("11,12,13", "rock goes back to the slab it was cut from", 13, 12);
        Is("14,15", "a mod's mixing bowl makes dough out of flour", 14, 15);
        Is("16,17", "an item crafted straight into a chest is followed to who takes it out", 16, 17);
        Is("18,19", "and one crafted into a crate on a boat", 18, 19);
        Is("21,23", "a crucible that was put in is not what was smelted, the next one is", 21);
        AuditTrail.SetExtraMachines(new[] { " juicer " });
        check(AuditTrail.InProcessing("{\"inventory\":\"juicer-1/2/3\"}") && !AuditTrail.InProcessing("{\"inventory\":\"chest-1/2/3\"}"), "machines can be added in the config");
        AuditTrail.SetExtraMachines(null);
    }

    /// <summary>Attributes added to and taken off the config: the stored fingerprints change with them, also when a change is broken off halfway.</summary>
    static void ExtraIgnoredKeys(Action<bool, string> check, Func<string> tempDb)
    {
        var db = new AuditDatabase(tempDb());
        db.Initialize();
        byte[] With(string? key)
        {
            var stack = new ItemStack { Class = EnumItemClass.Item, Id = 7, StackSize = 1 };
            if (key != null) stack.Attributes.SetInt(key, 5);
            return stack.ToBytes();
        }
        void Refresh(int? slices = null)
        {
            using var w = db.OpenWriter();
            while (slices == null || slices-- > 0) if (!w.BackfillFollow(TimeSpan.Zero, chunk: 2)) break;
        }
        long[] Stored()
        {
            using var conn = new SqliteConnection("Data Source=" + db.FilePath);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT fp FROM stacks ORDER BY entry_id";
            using var reader = cmd.ExecuteReader();
            var all = new List<long>();
            while (reader.Read()) all.Add(reader.GetInt64(0));
            return all.ToArray();
        }
        var vanilla = Vintagestory.API.Config.GlobalConstants.IgnoredStackAttributes;
        long plain = Fp(With(null))!.Value, modded = Fp(With("mymod:touched"))!.Value;
        check(plain != modded, "an attribute no one listed makes another item");
        using (var w = db.OpenWriter())
        {
            w.Write(Enumerable.Range(0, 12).Select(i => Row(AuditActions.InventoryPut, "a", "a", 1_700_000_000_000 + i, i, i, AuditStackRole.Put, With("mymod:touched"))).ToArray());
        }
        Refresh();
        try
        {
            check(Stored().All(fp => fp == modded), "nothing changes without it in the config");
            StackFingerprint.SetExtraIgnoredKeys(new[] { "mymod:touched", "", "quality" });
            check(StackFingerprint.ExtraIgnoredKeys.Count == 1 && Fp(With("mymod:touched")) == plain, "one listed in the config is left out");
            Refresh(2);
            check(Stored().Distinct().Count() == 2, "the stored ones are updated in slices");
            StackFingerprint.SetExtraIgnoredKeys(null);
            Refresh();
            check(Stored().All(fp => fp == modded), "taken off the list again halfway: all back as they were");
            StackFingerprint.SetExtraIgnoredKeys(new[] { "mymod:touched" });
            Refresh();
            check(Stored().All(fp => fp == plain), "listed once more: all updated");
            StackFingerprint.SetExtraIgnoredKeys(null);
            Refresh();
            check(Stored().All(fp => fp == modded), "and taken off: all back");
            Vintagestory.API.Config.GlobalConstants.IgnoredStackAttributes = vanilla.Append("mymod:touched").ToArray();
            Refresh();
            check(Stored().All(fp => fp == plain), "the same for one another mod has the game ignore");
            Vintagestory.API.Config.GlobalConstants.IgnoredStackAttributes = vanilla;
            Refresh();
            check(Stored().All(fp => fp == modded), "and when that mod is gone");
        }
        finally
        {
            Vintagestory.API.Config.GlobalConstants.IgnoredStackAttributes = vanilla;
            StackFingerprint.SetExtraIgnoredKeys(null);
            SqliteConnection.ClearAllPools();
        }
    }

    /// <summary>Where items come from and go to outside inventory clicks: deletions, clears, creative copies, things made.</summary>
    static void Origins(Action<bool, string> check, Func<string> tempDb)
    {
        const string Meat = "game:redmeat-raw", Cooked = "game:redmeat-cooked", Ingot = "game:ingot-copper", Axehead = "game:axehead-copper",
            Chest = "game:chest-east";
        var db = new AuditDatabase(tempDb());
        db.Initialize();
        long t = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 3_600_000;
        int n = 0;
        AuditStackData S(AuditStackRole role, string code, int id = 7) =>
            new() { Role = role, Class = EnumItemClass.Item, Code = code, Quantity = 1, Bytes = Bytes(id: id) };
        AuditRecord R(string action, string uid, int x, int z, string? target, params AuditStackData[] stacks)
        {
            var r = AuditRecord.Create(action).By(uid, uid).At(x, 100, z).WithTarget(target).Qty(1);
            r.TimestampMs = t + n++ * 60_000;
            foreach (var s in stacks) r.Stack(s);
            return r;
        }
        using (var w = db.OpenWriter())
        {
            w.Write(new[]
            {
                // Deleted into the creative inventory, then an identical one spawned and placed
                /* 1 */ R(AuditActions.InventoryCreative, "ann", 0, 0, "creative", S(AuditStackRole.Created, Pick)),
                /* 2 */ R(AuditActions.InventoryCreative, "ann", 0, 0, "creative", S(AuditStackRole.Consumed, Pick)).WithData("deleted", 1),
                /* 3 */ R(AuditActions.InventoryCreative, "ann", 0, 0, "creative", S(AuditStackRole.Created, Pick)),
                /* 4 */ R(AuditActions.InventoryPut, "ann", 5, 5, Chest, S(AuditStackRole.Container, Chest, 20), S(AuditStackRole.Put, Pick)),
                // Cleared by /clearinv, then another one taken
                /* 5 */ R(AuditActions.InventoryTake, "ben", 20, 20, Chest, S(AuditStackRole.Container, Chest, 20), S(AuditStackRole.Taken, Pick)),
                /* 6 */ R(AuditActions.InventoryClear, "ben", 20, 20, "ben", S(AuditStackRole.Consumed, Pick)),
                /* 7 */ R(AuditActions.InventoryTake, "ben", 21, 21, Chest, S(AuditStackRole.Container, Chest, 20), S(AuditStackRole.Taken, Pick)),
                /* 8 */ R(AuditActions.InventoryPut, "ben", 22, 22, Chest, S(AuditStackRole.Container, Chest, 20), S(AuditStackRole.Put, Pick)),
                // Placed twice in creative mode: copies, the held one goes on to the chest
                /* 9 */ R(AuditActions.InventoryCreative, "cal", 40, 40, "creative", S(AuditStackRole.Created, Chest, 20)),
                /* 10 */ R(AuditActions.BlockPlace, "cal", 41, 41, Chest, S(AuditStackRole.Placed, Chest, 20)).WithData("creative", true),
                /* 11 */ R(AuditActions.BlockPlace, "cal", 42, 42, Chest, S(AuditStackRole.Placed, Chest, 20)).WithData("creative", true),
                /* 12 */ R(AuditActions.InventoryPut, "cal", 43, 43, Chest, S(AuditStackRole.Container, Chest, 20), S(AuditStackRole.Put, Chest, 20)),
                // Cooked in a firepit: raw meat in, cooked meat out
                /* 13 */ R(AuditActions.InventoryTake, "dee", 60, 60, Chest, S(AuditStackRole.Container, Chest, 20), S(AuditStackRole.Taken, Meat, 30)),
                /* 14 */ R(AuditActions.InventoryPut, "dee", 61, 61, "game:firepit-lit", S(AuditStackRole.Put, Meat, 30)).WithData("inventory", "stove-61, 100, 61"),
                /* 15 */ R(AuditActions.InventoryTake, "dee", 61, 61, "game:firepit-lit", S(AuditStackRole.Taken, Cooked, 31)).WithData("inventory", "stove-61, 100, 61"),
                /* 16 */ R(AuditActions.InventoryPut, "dee", 62, 62, Chest, S(AuditStackRole.Container, Chest, 20), S(AuditStackRole.Put, Cooked, 31)),
                // A chest is no firepit: meat left in it is not what a later take of something else was made of
                /* 17 */ R(AuditActions.InventoryPut, "dee", 70, 70, Chest, S(AuditStackRole.Container, Chest, 20), S(AuditStackRole.Put, Meat, 30)).WithData("inventory", "chest-70, 100, 70"),
                /* 18 */ R(AuditActions.InventoryTake, "dee", 70, 70, Chest, S(AuditStackRole.Container, Chest, 20), S(AuditStackRole.Taken, Cooked, 31)).WithData("inventory", "chest-70, 100, 70"),
                // Smithed: an ingot put on the anvil, an axehead made there
                /* 19 */ R(AuditActions.InventoryTake, "eve", 80, 80, Chest, S(AuditStackRole.Container, Chest, 20), S(AuditStackRole.Taken, Ingot, 40)),
                /* 20 */ R(AuditActions.InventoryPut, "eve", 81, 81, "game:anvil-copper", S(AuditStackRole.Container, "game:anvil-copper", 41), S(AuditStackRole.Put, Ingot, 40)),
                /* 21 */ R(AuditActions.Craft, "eve", 81, 81, Axehead, S(AuditStackRole.Container, "game:anvil-copper", 41), S(AuditStackRole.Created, Axehead, 42)).WithData("workplace", "smithing"),
                /* 22 */ R(AuditActions.InventoryPut, "eve", 82, 82, Chest, S(AuditStackRole.Container, Chest, 20), S(AuditStackRole.Put, Axehead, 42)),
            });
        }
        List<long> Follow(long entry, int index) => db.QueryTrail(new AuditQueryRequest { FollowMode = FollowModes.Trail, FollowEntryId = entry, FollowStackIndex = index },
            new AuditTrail.Options(), CancellationToken.None).Entries.Where(e => !e.TrailBranch).Select(e => e.Id).Reverse().ToList();
        string Got(List<long> ids) => " (got " + string.Join(",", ids) + ")";

        var deleted = Follow(1, 0);
        check(deleted.SequenceEqual(new long[] { 1, 2 }), "an item deleted into the creative inventory ends there" + Got(deleted));
        var respawned = Follow(4, 1);
        check(respawned.SequenceEqual(new long[] { 3, 4 }), "the next identical one starts at its own spawn" + Got(respawned));
        var cleared = Follow(5, 1);
        check(cleared.SequenceEqual(new long[] { 5, 6 }), "an item cleared by /clearinv ends there" + Got(cleared));
        var copied = Follow(9, 0);
        check(copied.SequenceEqual(new long[] { 9, 12 }), "blocks placed in creative mode are copies: the held one goes on" + Got(copied));
        var copy = Follow(11, 0);
        check(copy.SequenceEqual(new long[] { 11 }), "a block placed in creative mode starts a trail of its own" + Got(copy));
        var cookedBack = Follow(16, 1);
        check(cookedBack.SequenceEqual(new long[] { 13, 14, 15, 16 }), "cooked meat goes back through the firepit to the raw meat" + Got(cookedBack));
        var cookedOn = Follow(13, 1);
        check(cookedOn.SequenceEqual(cookedBack), "and the raw meat goes on to what was made of it" + Got(cookedOn));
        var madeHop = db.QueryTrail(new AuditQueryRequest { FollowMode = FollowModes.Trail, FollowEntryId = 13, FollowStackIndex = 1 }, new AuditTrail.Options(), CancellationToken.None)
            .Entries.Single(e => e.Id == 15);
        check(madeHop.TrailMade, "the hop where something was made is marked");
        var notMade = Follow(18, 1);
        check(notMade.SequenceEqual(new long[] { 18 }), "a chest makes nothing out of what is in it" + Got(notMade));
        var smithed = Follow(22, 1);
        check(smithed.SequenceEqual(new long[] { 19, 20, 21, 22 }), "a smithed axehead goes back through the anvil to the ingot" + Got(smithed));
        var ingot = Follow(19, 1);
        check(ingot.SequenceEqual(smithed), "and the ingot on to the axehead made of it" + Got(ingot));

        // A death's row: what dropped is its contents, what was kept is listed apart
        var death = AuditRecord.Create(AuditActions.PlayerDeath).By("fay", "fay");
        death.Stack(S(AuditStackRole.Contents, Pick));
        death.Stack(new AuditStackData { Role = AuditStackRole.Contents, Class = EnumItemClass.Item, Code = "game:clothes-foot-commoner-boots", Quantity = 1, Bytes = Bytes(id: 50) });
        CaptureEntities.WithDrops(death, new List<ItemStack>());
        check(death.Stacks.All(s => s.Role == AuditStackRole.Other) && death.Data?["kept"] == "2", "a death that dropped nothing kept everything");

        // Buckets, crocks and pots are the same item whatever is in them
        var empty = new ItemStack { Class = EnumItemClass.Block, Id = 3, StackSize = 1 };
        var full = empty.Clone();
        var contents = new TreeAttribute();
        contents.SetInt("0", 5);
        full.Attributes["contents"] = contents;
        full.Attributes.SetString("recipeCode", "meatystew");
        check(StackFingerprint.FromBytes(empty.ToBytes(), (int)EnumItemClass.Block, "game:woodbucket") == StackFingerprint.FromBytes(full.ToBytes(), (int)EnumItemClass.Block, "game:woodbucket"),
            "a container item's fingerprint leaves out what is in it");
        // CarryOn keeps a copy of a chest's data on it while it rides a boat: still the same chest
        var onBoat = empty.Clone();
        var backup = new TreeAttribute();
        backup.SetString("blockCode", "chest-east");
        onBoat.Attributes["carryonbackup"] = backup;
        check(StackFingerprint.FromBytes(empty.ToBytes(), (int)EnumItemClass.Block, "game:chest-east") == StackFingerprint.FromBytes(onBoat.ToBytes(), (int)EnumItemClass.Block, "game:chest-east"),
            "a chest on a boat is the same chest as before it was put there");

        // Stored before that: worked out again in the background
        using (var w = db.OpenWriter())
        {
            var r = R(AuditActions.InventoryPut, "gus", 90, 90, Chest, new AuditStackData { Role = AuditStackRole.Put, Class = EnumItemClass.Block, Code = "game:woodbucket", Quantity = 1, Bytes = full.ToBytes() });
            w.Write(new[] { r });
        }
        using (var conn = new SqliteConnection("Data Source=" + db.FilePath))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE stacks SET fp = 123 WHERE entry_id = 23; DELETE FROM meta WHERE key LIKE 'follow_fpv%';";
            cmd.ExecuteNonQuery();
        }
        SqliteConnection.ClearAllPools();
        using (var w = db.OpenWriter())
        {
            while (w.BackfillFollow(TimeSpan.Zero, chunk: 5)) { }
        }
        using (var conn = new SqliteConnection("Data Source=" + db.FilePath))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT fp FROM stacks WHERE entry_id = 23";
            long fp = (long)cmd.ExecuteScalar()!;
            check(fp == StackFingerprint.FromBytes(empty.ToBytes(), (int)EnumItemClass.Block, "game:woodbucket"), "stored container items get the new fingerprint in the background");
        }
        SqliteConnection.ClearAllPools();
    }

    /// <summary>A bag that becomes a container block when set down and an item again when taken back, and a pickaxe carried in it.</summary>
    static void SetDownBag(Action<bool, string> check, Func<string> tempDb)
    {
        const string Bag = "game:backpack-normal", Placed = "immersivemodularbackpacks:backpack-placed-normal";
        var plain = new ItemStack { Class = EnumItemClass.Item, Id = 4, StackSize = 1 };
        var back = plain.Clone();
        back.Attributes["placed_addons"] = new TreeAttribute();
        var db = new AuditDatabase(tempDb());
        db.Initialize();
        long t = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 3_600_000;
        int n = 0;
        AuditRecord Of(string action, string uid, int x, AuditStackRole role, ItemStack? bag, bool pick)
        {
            var r = AuditRecord.Create(action).By(uid, uid).At(x, 100, 10).WithTarget(bag != null && x == 10 ? Placed : "game:chest-east").Qty(1);
            r.TimestampMs = t + ++n * 60_000;
            if (bag != null) r.Stack(new AuditStackData { Role = role, Class = EnumItemClass.Item, Code = Bag, Quantity = 1, Bytes = bag.ToBytes() });
            if (pick) r.Stack(new AuditStackData { Role = bag != null ? AuditStackRole.Contents : role, Class = EnumItemClass.Item, Code = Pick, Quantity = 1, Bytes = Bytes(100) });
            return r;
        }
        using (var w = db.OpenWriter())
        {
            w.Write(new[]
            {
                /* 1 */ Of(AuditActions.InventoryTake, "a", 50, AuditStackRole.Taken, plain, false),
                /* 2 */ Of(AuditActions.InventoryTake, "a", 50, AuditStackRole.Taken, null, true),
                /* 3 */ Of(AuditActions.GroundPut, "a", 10, AuditStackRole.Put, plain, true),
                /* 4 */ Of(AuditActions.GroundTake, "b", 10, AuditStackRole.Taken, back, true),
                /* 5 */ Of(AuditActions.InventoryPut, "b", 70, AuditStackRole.Put, back, false),
                /* 6 */ Of(AuditActions.InventoryPut, "b", 70, AuditStackRole.Put, null, true),
            });
        }
        List<long> Trail(long entry, int idx) => db.QueryTrail(new AuditQueryRequest { FollowMode = FollowModes.Trail, FollowEntryId = entry, FollowStackIndex = idx },
            new AuditTrail.Options(), CancellationToken.None).Entries.Where(e => !e.TrailBranch).Select(e => e.Id).Reverse().ToList();
        foreach (var (entry, idx) in new[] { (1L, 0), (4L, 0), (5L, 0) })
        {
            var got = Trail(entry, idx);
            check(got.SequenceEqual(new long[] { 1, 3, 4, 5 }), $"a bag set down as a block is followed from row {entry} (got {string.Join(",", got)})");
        }
        foreach (var (entry, idx) in new[] { (2L, 0), (3L, 1), (6L, 0) })
        {
            var got = Trail(entry, idx);
            check(got.SequenceEqual(new long[] { 2, 3, 4, 6 }), $"what is in the bag is followed along with it from row {entry} (got {string.Join(",", got)})");
        }
    }

    /// <summary>
    /// Sand that Alice places, that Bob's digging makes fall twice, and that Carol then breaks. The falls are on Bob's
    /// rows but never went through his hands: another sand of his must not be taken for it. And a block that burned away.
    /// </summary>
    static void FallingBlocks(Action<bool, string> check, Func<string> tempDb)
    {
        var db = new AuditDatabase(tempDb());
        db.Initialize();
        long t = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 3_600_000;
        int n = 0;
        AuditRecord Sand(string action, string uid, int x, int y, AuditStackRole role, string? from = null)
        {
            var r = AuditRecord.Create(action).By(uid, uid).At(x, y, 10).WithTarget("game:sand-granite").Qty(1)
                .Stack(new AuditStackData { Role = role, Class = EnumItemClass.Block, Code = "game:sand-granite", Quantity = 1, Bytes = Bytes(id: 30) });
            r.TimestampMs = t + 60_000 * n++;
            return from == null ? r : r.WithData("via", "falling").WithData("from", from);
        }
        using (var w = db.OpenWriter())
        {
            w.Write(new[]
            {
                // Bob's own sand, put away: no part of the story
                /* 1 */ Sand(AuditActions.ItemPickup, "bob", 10, 100, AuditStackRole.PickedUp),
                /* 2 */ Sand(AuditActions.BlockPlace, "alice", 10, 100, AuditStackRole.Placed),
                // A fall from another spot, close by
                /* 3 */ Sand(AuditActions.BlockFall, "bob", 12, 90, AuditStackRole.Placed, "12,100,10,0"),
                /* 4 */ Sand(AuditActions.BlockFall, "bob", 10, 95, AuditStackRole.Placed, "10,100,10,0"),
                // Off the side, down a slope
                /* 5 */ Sand(AuditActions.BlockFall, "bob", 11, 91, AuditStackRole.Placed, "10,95,10,0"),
                /* 6 */ Sand(AuditActions.BlockBreak, "carol", 11, 91, AuditStackRole.Broken),
                /* 7 */ Sand(AuditActions.ItemPickup, "carol", 11, 91, AuditStackRole.PickedUp),
                /* 8 */ Sand(AuditActions.BlockPlace, "bob", 50, 100, AuditStackRole.Placed),
                // Broken into items on landing, and picked up
                /* 9 */ Sand(AuditActions.BlockFall, "bob", 50, 92, AuditStackRole.Dropped, "50,100,10,0"),
                /* 10 */ Sand(AuditActions.ItemPickup, "dave", 50, 92, AuditStackRole.PickedUp),
                /* 11 */ Sand(AuditActions.BlockPlace, "erin", 80, 100, AuditStackRole.Placed),
                /* 12 */ Sand(AuditActions.FireBurn, "bob", 80, 100, AuditStackRole.Broken),
                // Not what burned
                /* 13 */ Sand(AuditActions.ItemPickup, "bob", 80, 100, AuditStackRole.PickedUp),
            });
        }
        string Trail(long id) => string.Join(",", db.QueryTrail(new AuditQueryRequest { FollowMode = FollowModes.Trail, FollowEntryId = id },
            new AuditTrail.Options(), CancellationToken.None).Entries.Where(e => !e.TrailBranch).Select(e => e.Id).OrderBy(i => i));
        foreach (long id in new long[] { 2, 4, 5, 6, 7 }) check(Trail(id) == "2,4,5,6,7", $"following falling sand from row {id} (got {Trail(id)})");
        check(Trail(3) == "3", "a block that fell from before the log starts there, not with the one who set it off (got " + Trail(3) + ")");
        check(Trail(10).EndsWith("8,9,10"), "a block that broke into items when it landed (got " + Trail(10) + ")");
        check(Trail(11) == "11,12", "a block that burned away ends there (got " + Trail(11) + ")");
    }

    /// <summary>A chest with a pickaxe in it, blown up with the stone around it by a bomb Alice placed.</summary>
    static void Explosions(Action<bool, string> check, Func<string> tempDb)
    {
        const string Chest = "game:chest-east", Bomb = "game:oreblastingbomb", Pick = "game:pickaxe-iron", Stone = "game:rock-granite";
        var db = new AuditDatabase(tempDb());
        db.Initialize();
        long t = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 3_600_000;
        int n = 0;
        static AuditStackData S(AuditStackRole role, string code, int id, int qty = 1, EnumItemClass cls = EnumItemClass.Block)
            => new() { Role = role, Class = cls, Code = code, Quantity = qty, Bytes = Bytes(id: id) };
        AuditRecord Row(string action, string uid, int x, string target, params AuditStackData[] stacks)
        {
            var r = AuditRecord.Create(action).By(uid, uid).At(x, 100, 10).WithTarget(target).Qty(1);
            foreach (var s in stacks) r.Stack(s);
            r.TimestampMs = t + 60_000 * n++;
            return r;
        }
        using (var w = db.OpenWriter())
        {
            w.Write(new[]
            {
                /* 1 */ Row(AuditActions.BlockPlace, "bob", 20, Chest, S(AuditStackRole.Placed, Chest, 40)),
                /* 2 */ Row(AuditActions.InventoryPut, "bob", 20, Chest, S(AuditStackRole.Container, Chest, 40), S(AuditStackRole.Put, Pick, 41, 1, EnumItemClass.Item)),
                // Stone Bob placed where the bomb goes later, taken away again
                /* 3 */ Row(AuditActions.BlockPlace, "bob", 22, Stone, S(AuditStackRole.Placed, Stone, 43)),
                /* 4 */ Row(AuditActions.BlockBreak, "bob", 22, Stone, S(AuditStackRole.Broken, Stone, 43)),
                /* 5 */ Row(AuditActions.BlockPlace, "alice", 22, Bomb, S(AuditStackRole.Placed, Bomb, 42)),
                /* 6 */ Row(AuditActions.BlockIgnite, "alice", 22, Bomb, S(AuditStackRole.Container, Bomb, 42)),
                /* 7 */ Row(AuditActions.ExplosionBlock, "alice", 20, Chest, S(AuditStackRole.Broken, Chest, 40), S(AuditStackRole.Contents, Pick, 41, 1, EnumItemClass.Item)),
                /* 8 */ Row(AuditActions.Explosion, "alice", 22, Bomb, S(AuditStackRole.Container, Bomb, 42), S(AuditStackRole.Broken, Stone, 43, 30)),
                /* 9 */ Row(AuditActions.ItemPickup, "carol", 21, Pick, S(AuditStackRole.PickedUp, Pick, 41, 1, EnumItemClass.Item)),
            });
        }
        string Trail(long id, int stack = 0) => string.Join(",", db.QueryTrail(new AuditQueryRequest { FollowMode = FollowModes.Trail, FollowEntryId = id, FollowStackIndex = stack },
            new AuditTrail.Options(), CancellationToken.None).Entries.Where(e => !e.TrailBranch).Select(e => e.Id).OrderBy(i => i));
        check(Trail(2, 1) == "2,7,9", "an item in a blown up chest goes on with who picks it up (got " + Trail(2, 1) + ")");
        check(Trail(9) == "2,7,9", "and back (got " + Trail(9) + ")");
        check(Trail(1) == "1,7", "a blown up chest's trail ends there (got " + Trail(1) + ")");
        check(Trail(5) == "5,8", "a bomb's trail ends in its explosion (got " + Trail(5) + ")");
        check(Trail(8, 1) == "8", "blocks an explosion destroyed aren't taken for one at the bomb's spot (got " + Trail(8, 1) + ")");
    }

    /// <summary>Following a container follows the block itself: placed, broken, carried, placed again. Not its spot.</summary>
    static void ContainerLife(Action<bool, string> check, Func<string> tempDb)
    {
        const string Chest = "game:chest-east", Barrel = "game:barrel";
        var db = new AuditDatabase(tempDb());
        db.Initialize();
        long t = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 3_600_000;
        const long Min = 60_000;
        int n = 0;
        AuditStackData Block(AuditStackRole role, string code = Chest) =>
            new() { Role = role, Class = EnumItemClass.Block, Code = code, Quantity = 1, Bytes = Bytes(id: code == Chest ? 20 : 21) };
        AuditRecord At(string action, string uid, int x, int z, string? target = Chest)
        {
            var r = AuditRecord.Create(action).By(uid, uid).At(x, 100, z).WithTarget(target).Qty(1);
            r.TimestampMs = t + n++ * Min;
            return r;
        }
        AuditRecord Use(string action, string uid, int x, int z, bool withContainer = true)
        {
            var r = At(action, uid, x, z);
            if (withContainer) r.Stack(Block(AuditStackRole.Container));
            r.Stack(new AuditStackData { Role = AuditActions.IsPut(action) ? AuditStackRole.Put : AuditStackRole.Taken, Class = EnumItemClass.Item, Code = Pick, Quantity = 1, Bytes = Bytes(100) });
            return r;
        }
        using (var w = db.OpenWriter())
        {
            w.Write(new[]
            {
                /* 1 */ At(AuditActions.BlockPlace, "alice", 10, 10).Stack(Block(AuditStackRole.Placed)),
                /* 2 */ Use(AuditActions.InventoryPut, "bob", 10, 10),
                /* 3 */ Use(AuditActions.InventoryTake, "bob", 10, 10),
                // Broken in survival: it drops, and is picked up
                /* 4 */ At(AuditActions.BlockBreak, "alice", 10, 10).Stack(Block(AuditStackRole.Broken)),
                /* 5 */ At(AuditActions.ItemPickup, "alice", 11, 10, null).Stack(Block(AuditStackRole.PickedUp)),
                // Moved: placed again somewhere else
                /* 6 */ At(AuditActions.BlockPlace, "alice", 40, 40).Stack(Block(AuditStackRole.Placed)),
                /* 7 */ Use(AuditActions.InventoryTake, "carol", 40, 40),
                // Another chest of the same kind at the first spot: a container of its own
                /* 8 */ At(AuditActions.BlockPlace, "dave", 10, 10).Stack(Block(AuditStackRole.Placed)),
                /* 9 */ Use(AuditActions.InventoryPut, "dave", 10, 10),
                // Stored before containers were: no container stack
                /* 10 */ Use(AuditActions.InventoryTake, "carol", 40, 40, withContainer: false),
                // A chest from before the log
                /* 11 */ Use(AuditActions.InventoryTake, "erin", 70, 70),
                // A chest whose spot got a barrel, broken, then another chest broken there: not the first chest's end
                /* 12 */ At(AuditActions.BlockPlace, "frank", 90, 90).Stack(Block(AuditStackRole.Placed)),
                /* 13 */ At(AuditActions.BlockBreak, "frank", 90, 90, Barrel).Stack(Block(AuditStackRole.Broken, Barrel)),
                /* 14 */ At(AuditActions.BlockBreak, "frank", 90, 90).Stack(Block(AuditStackRole.Broken)),
                // Spawned, placed, broken in creative (nothing drops), then a new one spawned and placed
                /* 15 */ At(AuditActions.InventoryCreative, "gina", 200, 200, "creative").Stack(Block(AuditStackRole.Created)),
                /* 16 */ At(AuditActions.BlockPlace, "gina", 200, 200).Stack(Block(AuditStackRole.Placed)),
                /* 17 */ At(AuditActions.BlockBreak, "gina", 200, 200).Stack(Block(AuditStackRole.Broken)).WithData("creative", true),
                /* 18 */ At(AuditActions.InventoryCreative, "gina", 201, 200, "creative").Stack(Block(AuditStackRole.Created)),
                /* 19 */ At(AuditActions.BlockPlace, "gina", 220, 220).Stack(Block(AuditStackRole.Placed)),
                /* 20 */ Use(AuditActions.InventoryTake, "gina", 220, 220),
                // Two identical chests in one inventory, placed one after the other: either could be either
                /* 21 */ At(AuditActions.InventoryCreative, "hank", 300, 300, "creative").Stack(Block(AuditStackRole.Created)),
                /* 22 */ At(AuditActions.InventoryCreative, "hank", 300, 300, "creative").Stack(Block(AuditStackRole.Created)),
                /* 23 */ At(AuditActions.BlockPlace, "hank", 310, 310).Stack(Block(AuditStackRole.Placed)),
                /* 24 */ At(AuditActions.BlockPlace, "hank", 320, 320).Stack(Block(AuditStackRole.Placed)),
            });
        }
        AuditQueryResponse Query(long entry, int index) => db.QueryTrail(new AuditQueryRequest { FollowMode = FollowModes.Trail, FollowEntryId = entry, FollowStackIndex = index },
            new AuditTrail.Options(), CancellationToken.None);
        List<long> Follow(long entry, int index) => Query(entry, index).Entries.Where(e => !e.TrailBranch).Select(e => e.Id).Reverse().ToList();
        string Got(List<long> ids) => " (got " + string.Join(",", ids) + ")";

        var life = Follow(3, 0);
        check(life.SequenceEqual(new long[] { 1, 4, 5, 6 }), "following a container gives its placement, its break, its pickup and where it was placed next" + Got(life));
        var fromMoved = Follow(7, 0);
        check(fromMoved.SequenceEqual(life), "the same life from a row at its new spot" + Got(fromMoved));
        var other = Follow(9, 0);
        check(other.SequenceEqual(new long[] { 8 }), "a later chest at the same spot is another container" + Got(other));
        var old = Follow(10, -1);
        check(old.SequenceEqual(life), "a row stored without its container's stack still follows the container" + Got(old));
        var unknown = Follow(11, 0);
        check(unknown.SequenceEqual(new long[] { 11 }), "a container from before the log: the row itself is all there is" + Got(unknown));
        var cut = Follow(12, 0);
        check(cut.SequenceEqual(new long[] { 12 }), "a block's trail never jumps over another block's break at its spot" + Got(cut));
        var destroyed = Follow(16, 0);
        check(destroyed.SequenceEqual(new long[] { 15, 16, 17 }), "a block broken in creative mode is gone: the new one spawned after is not it" + Got(destroyed));
        var spawned = Follow(20, 0);
        check(spawned.SequenceEqual(new long[] { 18, 19 }), "the new one's life starts at its own spawn" + Got(spawned));
        var two = Query(21, 0);
        var twoIds = two.Entries.Where(e => !e.TrailBranch).Select(e => e.Id).Reverse().ToList();
        check(twoIds.SequenceEqual(new long[] { 21, 23 }) && two.Entries.Single(e => e.Id == 23 && !e.TrailBranch).Uncertain
            && two.Entries.Any(e => e is { TrailBranch: true, Id: 24, BranchFromId: 21, BranchForward: true }),
            "with a second identical item in the inventory the next hop is uncertain, and the other placement is the other way" + Got(twoIds));
    }

    /// <summary>A raft launched, drifted off and picked up far away: one trail, by the entity it was in between.</summary>
    static void LaunchedLife(Action<bool, string> check, Func<string> tempDb)
    {
        var db = new AuditDatabase(tempDb());
        db.Initialize();
        long t = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 3_600_000;
        using (var w = db.OpenWriter())
        {
            w.Write(new[]
            {
                /* 1 */ Row(AuditActions.InventoryTake, "a", "Alice", t, 5, 5, AuditStackRole.Taken, Bytes()),
                /* 2 */ Row(AuditActions.EntityPlace, "a", "Alice", t + 60_000, 10, 10, AuditStackRole.Put, Bytes(), entityId: 700),
                // Another raft dropped as an item and taken off the ground, next to where the first is picked up
                /* 3 */ Row(AuditActions.ItemDrop, "c", "Carol", t + 120_000, 900, 900, AuditStackRole.Dropped, Bytes()),
                /* 4 */ Row(AuditActions.ItemPickup, "b", "Bob", t + 1_800_000, 900, 901, AuditStackRole.PickedUp, Bytes(), entityId: 700),
                /* 5 */ Row(AuditActions.InventoryPut, "b", "Bob", t + 1_900_000, 30, 30, AuditStackRole.Put, Bytes()),
                // Placed in creative mode, the held one stays and is dropped
                /* 6 */ Row(AuditActions.ItemPickup, "d", "Dave", t + 2_000_000, 50, 50, AuditStackRole.PickedUp, Bytes()),
                /* 7 */ Row(AuditActions.EntityPlace, "d", "Dave", t + 2_100_000, 51, 50, AuditStackRole.Put, Bytes(), entityId: 701).WithData("creative", true),
                /* 8 */ Row(AuditActions.ItemDrop, "d", "Dave", t + 2_200_000, 60, 60, AuditStackRole.Dropped, Bytes()),
                /* 9 */ Row(AuditActions.ItemPickup, "e", "Erin", t + 2_210_000, 60, 61, AuditStackRole.PickedUp, Bytes(), entityId: 701),
            });
        }
        string Follow(long entry) => string.Join(",", db.QueryTrail(new AuditQueryRequest { FollowMode = FollowModes.Trail, FollowEntryId = entry },
            new AuditTrail.Options(), CancellationToken.None).Entries.Where(e => !e.TrailBranch).Select(e => e.Id).Reverse());
        foreach (long start in new long[] { 1, 2, 4, 5 })
            check(Follow(start) == "1,2,4,5", $"a launched raft is followed to whoever picks it up, from row {start} (got {Follow(start)})");
        check(Follow(3) == "3", "a dropped raft is not the one picked up off the water (got " + Follow(3) + ")");
        check(Follow(6) == "6,8", "a raft placed in creative mode is a copy, the held one goes on (got " + Follow(6) + ")");
        check(Follow(9) == "7,9", "the copy has a trail of its own (got " + Follow(9) + ")");
    }

    /// <summary>A chest carried with CarryOn keeps its identity, and its contents go with it.</summary>
    static void CarryLife(Action<bool, string> check, Func<string> tempDb)
    {
        const string Chest = "game:chest-east";
        var db = new AuditDatabase(tempDb());
        db.Initialize();
        long t = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 3_600_000;
        int n = 0;
        AuditStackData Block(AuditStackRole role) => new() { Role = role, Class = EnumItemClass.Block, Code = Chest, Quantity = 1, Bytes = Bytes(id: 20) };
        AuditStackData Item(AuditStackRole role) => new() { Role = role, Class = EnumItemClass.Item, Code = Pick, Quantity = 1, Bytes = Bytes(100) };
        AuditRecord At(string action, string uid, int x, int z)
        {
            var r = AuditRecord.Create(action).By(uid, uid).At(x, 100, z).WithTarget(Chest).Qty(1);
            r.TimestampMs = t + n++ * 60_000;
            return r;
        }
        // A chest put on (taken off) a moving boat: the boat is the container, wherever it is
        AuditRecord OnBoat(string action, int x)
        {
            var r = At(action, "alice", x, x).WithTarget("game:boat-oak").WithData("entityid", 900).WithData(CaptureCarryOn.ModId, "attach");
            r.Stack(new AuditStackData { Role = AuditStackRole.Container, Class = EnumItemClass.Item, Code = "game:boat-oak", Quantity = 1, Bytes = Bytes(id: 30) });
            return r;
        }
        AuditRecord InRack(string action, string uid)
        {
            var r = At(action, uid, 90, 90).WithTarget("mod:barrelrack").WithData(CaptureCarryOn.DataKey, "put");
            r.Stack(new AuditStackData { Role = AuditStackRole.Container, Class = EnumItemClass.Block, Code = "mod:barrelrack", Quantity = 1, Bytes = Bytes(id: 40) });
            return r;
        }
        using (var w = db.OpenWriter())
        {
            w.Write(new[]
            {
                /* 1 */ At(AuditActions.BlockPlace, "alice", 10, 10).Stack(Block(AuditStackRole.Placed)),
                /* 2 */ At(AuditActions.InventoryPut, "bob", 10, 10).Stack(Block(AuditStackRole.Container)).Stack(Item(AuditStackRole.Put)),
                // Carried away full, and set down elsewhere
                /* 3 */ At(AuditActions.CarryPickup, "alice", 10, 10).Stack(Block(AuditStackRole.Carried)).Stack(Item(AuditStackRole.Contents)),
                /* 4 */ At(AuditActions.CarryPlace, "alice", 40, 40).Stack(Block(AuditStackRole.Placed)).Stack(Item(AuditStackRole.Contents)),
                /* 5 */ At(AuditActions.InventoryTake, "carol", 40, 40).Stack(Block(AuditStackRole.Container)).Stack(Item(AuditStackRole.Taken)),
                // Carried again, and dropped where the carrier fell: it landed as a block
                /* 6 */ At(AuditActions.CarryPickup, "alice", 40, 40).Stack(Block(AuditStackRole.Carried)),
                /* 7 */ At(AuditActions.CarryDrop, "alice", 50, 50).Stack(Block(AuditStackRole.Placed)).WithData("outcome", "placed"),
                // Filled, carried onto a boat, taken off again and placed down
                /* 8 */ At(AuditActions.InventoryPut, "bob", 50, 50).Stack(Block(AuditStackRole.Container)).Stack(Item(AuditStackRole.Put)),
                /* 9 */ At(AuditActions.CarryPickup, "alice", 50, 50).Stack(Block(AuditStackRole.Carried)).Stack(Item(AuditStackRole.Contents)),
                /* 10 */ OnBoat(AuditActions.InventoryPut, 60).Stack(Block(AuditStackRole.Put)).Stack(Item(AuditStackRole.Contents)),
                /* 11 */ OnBoat(AuditActions.InventoryTake, 61).Stack(Block(AuditStackRole.Taken)).Stack(Item(AuditStackRole.Contents)),
                /* 12 */ At(AuditActions.CarryPlace, "alice", 70, 70).Stack(Block(AuditStackRole.Placed)).Stack(Item(AuditStackRole.Contents)),
                /* 13 */ At(AuditActions.InventoryTake, "carol", 70, 70).Stack(Block(AuditStackRole.Container)).Stack(Item(AuditStackRole.Taken)),
                // Placed as an entity (a mod's rack), picked up from it, put into a block's slot and taken out, dropped as an entity, picked up
                /* 14 */ At(AuditActions.CarryPickup, "alice", 70, 70).Stack(Block(AuditStackRole.Carried)),
                /* 15 */ At(AuditActions.CarryPlace, "alice", 80, 80).WithData("entityid", 950).Stack(Block(AuditStackRole.Put)),
                /* 16 */ At(AuditActions.CarryPickup, "bob", 81, 81).WithData("entityid", 950).Stack(Block(AuditStackRole.Taken)),
                /* 17 */ InRack(AuditActions.InventoryPut, "bob").Stack(Block(AuditStackRole.Put)),
                /* 18 */ InRack(AuditActions.InventoryTake, "dave").Stack(Block(AuditStackRole.Taken)),
                /* 19 */ At(AuditActions.CarryDrop, "dave", 95, 95).WithData("entityid", 960).WithData("outcome", "entity").Stack(Block(AuditStackRole.Put)),
                /* 20 */ At(AuditActions.CarryPickup, "erin", 96, 96).WithData("entityid", 960).Stack(Block(AuditStackRole.Taken)),
            });
        }
        List<long> Follow(long entry, int index) => db.QueryTrail(new AuditQueryRequest { FollowMode = FollowModes.Trail, FollowEntryId = entry, FollowStackIndex = index },
            new AuditTrail.Options(), CancellationToken.None).Entries.Where(e => !e.TrailBranch).Select(e => e.Id).Reverse().ToList();
        string Got(List<long> ids) => " (got " + string.Join(",", ids) + ")";

        var life = Follow(2, 0);
        check(life.SequenceEqual(new long[] { 1, 3, 4, 6, 7, 9, 10, 11, 12, 14, 15, 16, 17, 18, 19, 20 }),
            "following a carried chest: placed, carried, dropped, onto a boat and off, placed as an entity and picked up, into a rack and out, dropped as an entity and picked up" + Got(life));
        var fromNew = Follow(5, 0);
        check(fromNew.SequenceEqual(life), "the same life from a row at the spot it was carried to" + Got(fromNew));
        var item = Follow(2, 1);
        check(item.SequenceEqual(new long[] { 2, 3, 4, 5 }), "an item in a carried chest travels with it and is taken out at the new spot" + Got(item));
        var boatItem = Follow(8, 1);
        check(boatItem.SequenceEqual(new long[] { 8, 9, 10, 11, 12, 13 }), "an item in a chest carried onto a boat and off again travels with it" + Got(boatItem));
    }

    /// <summary>
    /// A Written Word sheet: laid on a pile and taken back, pinned to a wall and knocked off, put on a lectern that is
    /// broken, laid on a pile that falls, pinned again, and worn away.
    /// </summary>
    static void WrittenWordLife(Action<bool, string> check, Func<string> tempDb)
    {
        var db = new AuditDatabase(tempDb());
        db.Initialize();
        long t = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 3_600_000;
        const long Min = 60_000;
        var sheet = Bytes(name: "Notice");
        using (var w = db.OpenWriter())
        {
            w.Write(new[]
            {
                /* 1 */ Row(AuditActions.GroundPut, "a", "Alice", t, 10, 10, AuditStackRole.Put, sheet).WithTarget("writtenword:sheets"),
                /* 2 */ Row(AuditActions.GroundTake, "b", "Bob", t + Min, 10, 10, AuditStackRole.Taken, sheet).WithTarget("writtenword:sheets"),
                /* 3 */ Row(AuditActions.WrittenWordWallPut, "b", "Bob", t + 2 * Min, 20, 20, AuditStackRole.Put, sheet, 70).WithTarget(CaptureWrittenWord.WallSheetCode),
                /* 4 */ Row(AuditActions.WrittenWordDrop, "c", "Carol", t + 3 * Min, 20, 20, AuditStackRole.Contents, sheet, 70).WithTarget(CaptureWrittenWord.WallSheetCode),
                /* 5 */ Row(AuditActions.ItemPickup, "c", "Carol", t + 3 * Min + 5000, 21, 20, AuditStackRole.PickedUp, sheet),
                /* 6 */ Row(AuditActions.InventoryPut, "c", "Carol", t + 4 * Min, 30, 30, AuditStackRole.Put, sheet).WithTarget("writtenword:lectern-regular"),
                /* 7 */ Row(AuditActions.BlockBreak, "d", "Dave", t + 5 * Min, 30, 30, AuditStackRole.Contents, sheet).WithTarget("writtenword:lectern-regular"),
                /* 8 */ Row(AuditActions.ItemPickup, "d", "Dave", t + 5 * Min + 5000, 30, 31, AuditStackRole.PickedUp, sheet),
                /* 9 */ Row(AuditActions.GroundPut, "d", "Dave", t + 6 * Min, 40, 40, AuditStackRole.Put, sheet).WithTarget("writtenword:sheets"),
                // The pile lost its support: no player
                /* 10 */ Row(AuditActions.WrittenWordDrop, "", "", t + 7 * Min, 40, 40, AuditStackRole.Contents, sheet).By(null, null).WithTarget("writtenword:sheets"),
                /* 11 */ Row(AuditActions.ItemPickup, "e", "Erin", t + 7 * Min + 5000, 40, 41, AuditStackRole.PickedUp, sheet),
                /* 12 */ Row(AuditActions.WrittenWordWallPut, "e", "Erin", t + 8 * Min, 50, 50, AuditStackRole.Put, sheet, 71).WithTarget(CaptureWrittenWord.WallSheetCode),
                /* 13 */ Row(AuditActions.WrittenWordWear, "", "", t + 9 * Min, 50, 50, AuditStackRole.Consumed, sheet, 71).By(null, null).WithTarget(CaptureWrittenWord.WallSheetCode),
            });
        }
        List<long> Follow(long entry) => db.QueryTrail(new AuditQueryRequest { FollowMode = FollowModes.Trail, FollowEntryId = entry, FollowStackIndex = 0 },
            new AuditTrail.Options(), CancellationToken.None).Entries.Where(e => !e.TrailBranch).Select(e => e.Id).Reverse().ToList();
        var all = Enumerable.Range(1, 13).Select(i => (long)i).ToArray();
        var life = Follow(1);
        check(life.SequenceEqual(all), "following a Written Word sheet: pile, wall, knocked off, lectern broken, pile fell, wall, worn away (got " + string.Join(",", life) + ")");
        var fromEnd = Follow(13);
        check(fromEnd.SequenceEqual(all), "the same life from the row where it wore away (got " + string.Join(",", fromEnd) + ")");
    }

    /// <summary>
    /// An item through the Thievery mod: pickpocketed, pickpocketed again by a thief with a full inventory so it fell, put in
    /// a chest, and destroyed there by a charge another player set off.
    /// </summary>
    static void StolenLife(Action<bool, string> check, Func<string> tempDb)
    {
        var db = new AuditDatabase(tempDb());
        db.Initialize();
        long t = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 3_600_000;
        const long Min = 60_000;
        var item = Bytes(name: "Loot");
        AuditRecord Steal(string uid, string name, long ts, int x, AuditStackRole role, string victim, string victimName)
            => PlayerEntity.About(Row(AuditActions.ThieveryPickpocket, uid, name, ts, x, x, role, item).WithTarget(victimName), victim, "game:player");
        using (var w = db.OpenWriter())
        {
            w.Write(new[]
            {
                /* 1 */ Row(AuditActions.ItemPickup, "a", "Alice", t, 10, 10, AuditStackRole.PickedUp, item),
                // The same thing in the thief's own hands, put away before: not what they steal
                /* 2 */ Row(AuditActions.ItemPickup, "b", "Bob", t + 1000, 90, 90, AuditStackRole.PickedUp, item),
                /* 3 */ Row(AuditActions.InventoryPut, "b", "Bob", t + 2000, 90, 90, AuditStackRole.Put, item).WithTarget("game:chest-east"),
                /* 4 */ Steal("b", "Bob", t + Min, 20, AuditStackRole.Taken, "a", "Alice"),
                // Carol steals it from Bob, but has no room
                /* 5 */ Steal("c", "Carol", t + 2 * Min, 30, AuditStackRole.Contents, "b", "Bob"),
                /* 6 */ Row(AuditActions.ItemPickup, "d", "Dave", t + 2 * Min + 5000, 31, 30, AuditStackRole.PickedUp, item),
                /* 7 */ Row(AuditActions.InventoryPut, "d", "Dave", t + 3 * Min, 40, 40, AuditStackRole.Put, item).WithTarget("game:chest-east"),
                /* 8 */ Row(AuditActions.ThieveryBlast, "e", "Erin", t + 4 * Min, 40, 40, AuditStackRole.Consumed, item).WithTarget("game:chest-east"),
                // Another of Erin's own, later: the blast didn't take it out of their hands
                /* 9 */ Row(AuditActions.ItemPickup, "e", "Erin", t + 3 * Min + 5000, 60, 60, AuditStackRole.PickedUp, item),
            });
        }
        List<long> Follow(long entry) => db.QueryTrail(new AuditQueryRequest { FollowMode = FollowModes.Trail, FollowEntryId = entry, FollowStackIndex = 0 },
            new AuditTrail.Options(), CancellationToken.None).Entries.Where(e => !e.TrailBranch).Select(e => e.Id).Reverse().ToList();
        var all = new long[] { 1, 4, 5, 6, 7, 8 };
        foreach (long from in new long[] { 1, 5, 8 })
        {
            var life = Follow(from);
            check(life.SequenceEqual(all), $"following a stolen item from row {from}: pickpocketed twice, fell, blown up in a chest (got {string.Join(",", life)})");
        }
        var own = Follow(9);
        check(own.SequenceEqual(new long[] { 9 }), "what a player's blast destroyed in a chest wasn't in their hands (got " + string.Join(",", own) + ")");
    }

    /// <summary>
    /// Through the stalls of the Vinconomy mod: goods from a stall to a buyer without room, the payment into the shop's
    /// register and out of it again, over a teller, and into another stall. Goods an admin shop made come from nowhere, and
    /// what it is paid is gone.
    /// </summary>
    static void SoldLife(Action<bool, string> check, Func<string> tempDb)
    {
        var db = new AuditDatabase(tempDb());
        db.Initialize();
        long t = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 3_600_000;
        const long Min = 60_000;
        byte[] goods = Bytes(name: "Goods"), money = Bytes(name: "Money"), minted = Bytes(name: "Minted");
        AuditStackData Stack(AuditStackRole role, byte[] stack) => new() { Role = role, Class = EnumItemClass.Item, Code = Pick, Quantity = 1, Bytes = stack };
        AuditRecord Buy(string uid, string name, long ts, int x, byte[] got, byte[] paid, AuditStackRole gotAs = AuditStackRole.Bought, AuditStackRole paidAs = AuditStackRole.Sold)
            => Row(AuditActions.Trade, uid, name, ts, x, x, gotAs, got).Stack(Stack(paidAs, paid)).WithTarget("vinconomy:shoptoolrack-north").WithData("owner", "Olga");
        const string Register = "50,100,50,0";
        using (var w = db.OpenWriter())
        {
            w.Write(new[]
            {
                /* 1 */ Row(AuditActions.InventoryPut, "o", "Olga", t, 20, 20, AuditStackRole.Put, goods).WithTarget("vinconomy:shoptoolrack-north"),
                /* 2 */ Row(AuditActions.ItemPickup, "a", "Alice", t + 1000, 10, 10, AuditStackRole.PickedUp, money),
                // Alice has no room for what they buy; Olga's register is somewhere else
                /* 3 */ Buy("a", "Alice", t + Min, 20, goods, money, gotAs: AuditStackRole.Contents).WithData(AuditActions.PaidTo, Register),
                /* 4 */ Row(AuditActions.ItemPickup, "b", "Bob", t + Min + 5000, 21, 20, AuditStackRole.PickedUp, goods),
                // The same money put into and taken out of the stall itself: not what went into the register
                /* 5 */ Row(AuditActions.InventoryTake, "x", "Xavier", t + 2 * Min, 20, 20, AuditStackRole.Taken, money).WithTarget("vinconomy:shoptoolrack-north"),
                // A teller pays the money out of the register, for Bob's goods
                /* 6 */ Buy("b", "Bob", t + 3 * Min, 30, money, goods).WithData(AuditActions.StockFrom, Register).WithData(AuditActions.PaidTo, Register),
                /* 7 */ Row(AuditActions.InventoryTake, "o", "Olga", t + 4 * Min, 50, 50, AuditStackRole.Taken, goods).WithTarget("vinconomy:shopregister-north"),
                // A stall that keeps its payment itself
                /* 8 */ Buy("b", "Bob", t + 5 * Min, 60, Bytes(name: "Other"), money),
                /* 9 */ Row(AuditActions.InventoryTake, "o", "Olga", t + 6 * Min, 60, 60, AuditStackRole.Taken, money).WithTarget("vinconomy:purchasestall-north"),
                // An admin shop, with the same item put into its stall before
                /* 10 */ Row(AuditActions.InventoryPut, "o", "Olga", t + 7 * Min, 70, 70, AuditStackRole.Put, minted).WithTarget("vinconomy:shoptoolrack-north"),
                /* 11 */ Buy("o", "Olga", t + 8 * Min, 70, minted, money, paidAs: AuditStackRole.Consumed).WithData(AuditActions.AdminShop, "true"),
                /* 12 */ Row(AuditActions.InventoryPut, "o", "Olga", t + 9 * Min, 80, 80, AuditStackRole.Put, minted).WithTarget("game:chest-east"),
            });
        }
        void Life(string what, long[] all, params (long Entry, int Stack)[] starts)
        {
            foreach (var (entry, stack) in starts)
            {
                var life = db.QueryTrail(new AuditQueryRequest { FollowMode = FollowModes.Trail, FollowEntryId = entry, FollowStackIndex = stack },
                    new AuditTrail.Options(), CancellationToken.None).Entries.Where(e => !e.TrailBranch).Select(e => e.Id).Reverse().ToList();
                check(life.SequenceEqual(all), $"{what}, from row {entry} (got {string.Join(",", life)})");
            }
        }
        Life("following goods sold at a stall, fallen, and paid with at a teller", new long[] { 1, 3, 4, 6, 7 }, (1, 0), (3, 0), (4, 0), (6, 1), (7, 0));
        Life("following a payment through a register, a teller, another stall and an admin shop", new long[] { 2, 3, 6, 8, 9, 11 }, (2, 0), (3, 1), (6, 0), (8, 1), (11, 1));
        Life("what wasn't paid into the stall isn't the payment", new long[] { 5 }, (5, 0));
        Life("goods of an admin shop were made there", new long[] { 11, 12 }, (11, 0), (12, 0));
        Life("what lies in an admin shop's stall isn't what it sells", new long[] { 10 }, (10, 0));
    }

    /// <summary>
    /// Armor one player puts on another: worn, swapped off into the hand of who did it, put on again, and fallen on the
    /// ground when it came off without room; then fallen off its own wearer.
    /// </summary>
    static void DressedLife(Action<bool, string> check, Func<string> tempDb)
    {
        var db = new AuditDatabase(tempDb());
        db.Initialize();
        long t = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 3_600_000;
        const long Min = 60_000;
        var item = Bytes(name: "Plate");
        AuditRecord Dress(string uid, string name, long ts, int x, AuditStackRole role, string wearer, string wearerName)
            => PlayerEntity.About(Row(AuditActions.PlayerEquip, uid, name, ts, x, x, role, item).WithTarget(wearerName), wearer, "game:player");
        using (var w = db.OpenWriter())
        {
            w.Write(new[]
            {
                /* 1 */ Row(AuditActions.ItemPickup, "a", "Alice", t, 10, 10, AuditStackRole.PickedUp, item),
                /* 2 */ Dress("a", "Alice", t + Min, 20, AuditStackRole.Put, "b", "Bob"),
                // Where Bob stood, a chest with the same thing in it: not Bob's
                /* 3 */ Row(AuditActions.InventoryTake, "x", "Xavier", t + Min + 30_000, 20, 20, AuditStackRole.Taken, item).WithTarget("game:chest-east"),
                // Carol swaps it for another piece
                /* 4 */ Dress("c", "Carol", t + 2 * Min, 30, AuditStackRole.Taken, "b", "Bob"),
                /* 5 */ Dress("c", "Carol", t + 3 * Min, 40, AuditStackRole.Put, "d", "Dave"),
                /* 6 */ Dress("a", "Alice", t + 4 * Min, 50, AuditStackRole.Contents, "d", "Dave"),
                /* 7 */ Row(AuditActions.ItemPickup, "e", "Erin", t + 4 * Min + 5000, 51, 50, AuditStackRole.PickedUp, item),
                /* 8 */ Row(AuditActions.InventoryShuffle, "e", "Erin", t + 5 * Min, 60, 60, AuditStackRole.Dropped, item),
                /* 9 */ Row(AuditActions.ItemPickup, "f", "Frank", t + 5 * Min + 5000, 60, 61, AuditStackRole.PickedUp, item),
                // The wearers are known players
                AuditRecord.Create(AuditActions.PlayerJoin).By("b", "Bob"), AuditRecord.Create(AuditActions.PlayerJoin).By("d", "Dave"),
            });
        }
        List<long> Follow(long entry) => db.QueryTrail(new AuditQueryRequest { FollowMode = FollowModes.Trail, FollowEntryId = entry, FollowStackIndex = 0 },
            new AuditTrail.Options(), CancellationToken.None).Entries.Where(e => !e.TrailBranch).Select(e => e.Id).Reverse().ToList();
        var all = new long[] { 1, 2, 4, 5, 6, 7, 8, 9 };
        foreach (long from in new long[] { 1, 2, 4, 5, 6, 9 })
        {
            var life = Follow(from);
            check(life.SequenceEqual(all), $"following armor put on other players from row {from} (got {string.Join(",", life)})");
        }
        var chest = Follow(3);
        check(chest.SequenceEqual(new long[] { 3 }), "armor put on a player isn't in a chest at that spot (got " + string.Join(",", chest) + ")");
    }

    /// <summary>
    /// An item an admin takes out of one player's inventory and puts into another's with the InventoryManager mod, who
    /// drops it; and one the admin made straight into a player's inventory.
    /// </summary>
    static void ManagedLife(Action<bool, string> check, Func<string> tempDb)
    {
        var db = new AuditDatabase(tempDb());
        db.Initialize();
        long t = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 3_600_000;
        const long Min = 60_000;
        byte[] item = Bytes(name: "Managed"), made = Bytes(name: "Made");
        AuditRecord Move(string action, long ts, int x, AuditStackRole role, string player, string name, byte[] stack)
            => PlayerEntity.About(Row(action, "a", "Admin", ts, x, x, role, stack).WithTarget(name), player, null);
        using (var w = db.OpenWriter())
        {
            w.Write(new[]
            {
                /* 1 */ Row(AuditActions.ItemPickup, "b", "Bob", t, 10, 10, AuditStackRole.PickedUp, item),
                // The admin stands where a chest with the same thing in it is: not that one
                /* 2 */ Row(AuditActions.InventoryPut, "x", "Xavier", t + 1000, 20, 20, AuditStackRole.Put, item).WithTarget("game:chest-east"),
                /* 3 */ Move(AuditActions.InventoryManagerTake, t + Min, 20, AuditStackRole.Taken, "b", "Bob", item),
                /* 4 */ Move(AuditActions.InventoryManagerPut, t + 2 * Min, 20, AuditStackRole.Put, "c", "Carol", item),
                /* 5 */ Row(AuditActions.InventoryTake, "x", "Xavier", t + 3 * Min, 20, 20, AuditStackRole.Taken, item).WithTarget("game:chest-east"),
                /* 6 */ Row(AuditActions.ItemDrop, "c", "Carol", t + 4 * Min, 40, 40, AuditStackRole.Dropped, item),
                /* 7 */ Move(AuditActions.InventoryManagerPut, t + 5 * Min, 20, AuditStackRole.MadeInto, "b", "Bob", made),
                /* 8 */ Row(AuditActions.ItemDrop, "b", "Bob", t + 6 * Min, 50, 50, AuditStackRole.Dropped, made),
            });
        }
        void Life(string what, params long[] all)
        {
            foreach (long from in all)
            {
                var life = db.QueryTrail(new AuditQueryRequest { FollowMode = FollowModes.Trail, FollowEntryId = from, FollowStackIndex = 0 },
                    new AuditTrail.Options(), CancellationToken.None).Entries.Where(e => !e.TrailBranch).Select(e => e.Id).Reverse().ToList();
                check(life.SequenceEqual(all), $"{what}, from row {from} (got {string.Join(",", life)})");
            }
        }
        Life("following an item an admin moved from one player to another", 1, 3, 4, 6);
        Life("what lay in a chest where the admin stood isn't it", 2, 5);
        Life("an item made in a player's inventory starts there", 7, 8);
    }

    /// <summary>
    /// Clothes through the Dead mod's corpses: died in, taken from the corpse (worn down, and after the corpse came back as
    /// a new entity), died in again, looted all but didn't fit, returned by an admin, and fallen out of a rotten corpse.
    /// </summary>
    static void CorpseLife(Action<bool, string> check, Func<string> tempDb)
    {
        var db = new AuditDatabase(tempDb());
        db.Initialize();
        long t = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 3_600_000;
        const long Min = 60_000;
        long a = CaptureDead.IdOf("1b4e28ba-2fa1-11d2-883f-0016d3cca427"), b = CaptureDead.IdOf("6fa459ea-ee8a-3ca4-894e-db77e160355e"),
            c = CaptureDead.IdOf("16fd2706-8baf-433b-82eb-8c7fada847da"), d = CaptureDead.IdOf("886313e1-3b8a-5372-9b90-0c9aee199e5d");
        check(a < 0 && b < 0 && a != b && a == CaptureDead.IdOf("1b4e28ba-2fa1-11d2-883f-0016d3cca427"), "a corpse's id is lasting and never a game entity's");
        using (var w = db.OpenWriter())
        {
            w.Write(new[]
            {
                /* 1 */ Row(AuditActions.ItemPickup, "a", "Alice", t, 10, 10, AuditStackRole.PickedUp, Worn(1f)),
                /* 2 */ Row(AuditActions.PlayerDeath, "a", "Alice", t + Min, 10, 10, AuditStackRole.Put, Worn(0.9f), a),
                // Another corpse's identical clothes: not on the trail
                /* 3 */ Row(AuditActions.InventoryTake, "x", "Xavier", t + 2 * Min, 10, 11, AuditStackRole.Taken, Worn(0.8f), b),
                // Dragged far away before it was looted
                /* 4 */ Row(AuditActions.InventoryTake, "b", "Bob", t + 3 * Min, 500, 500, AuditStackRole.Taken, Worn(0.6f), a),
                /* 5 */ Row(AuditActions.DeadCorpse, "b", "Bob", t + 4 * Min, 20, 20, AuditStackRole.Put, Worn(0.6f), c),
                // Carol's inventory was full: it fell at the corpse
                /* 6 */ Row(AuditActions.DeadLootAll, "c", "Carol", t + 5 * Min, 20, 20, AuditStackRole.Contents, Worn(0.5f), c),
                /* 7 */ Row(AuditActions.ItemPickup, "d", "Dave", t + 5 * Min + 5000, 21, 20, AuditStackRole.PickedUp, Worn(0.5f)),
                /* 8 */ Row(AuditActions.DeadCreate, "d", "Dave", t + 6 * Min, 30, 30, AuditStackRole.Put, Worn(0.5f), d),
                /* 9 */ Row(AuditActions.DeadReturn, "d", "Dave", t + 7 * Min, 700, 700, AuditStackRole.Taken, Worn(0.4f), d),
                /* 10 */ Row(AuditActions.PlayerDeath, "d", "Dave", t + 8 * Min, 40, 40, AuditStackRole.Put, Worn(0.4f), b),
                /* 11 */ Row(AuditActions.DeadExpire, "", "", t + 9 * Min, 40, 40, AuditStackRole.Contents, Worn(0.1f), b).By(null, null),
                /* 12 */ Row(AuditActions.ItemPickup, "e", "Erin", t + 9 * Min + 5000, 41, 40, AuditStackRole.PickedUp, Worn(0.1f)),
            });
        }
        List<long> Follow(long entry) => db.QueryTrail(new AuditQueryRequest { FollowMode = FollowModes.Trail, FollowEntryId = entry, FollowStackIndex = 0 },
            new AuditTrail.Options(), CancellationToken.None).Entries.Where(e => !e.TrailBranch).Select(e => e.Id).Reverse().ToList();
        var all = new long[] { 1, 2, 4, 5, 6, 7, 8, 9, 10, 11, 12 };
        var life = Follow(1);
        check(life.SequenceEqual(all), "following clothes through corpses: died, looted, left later, didn't fit, returned, rotted out (got " + string.Join(",", life) + ")");
        var back = Follow(12);
        check(back.SequenceEqual(all), "the same life from the last pickup (got " + string.Join(",", back) + ")");

        var corpse = db.Query(new AuditQueryRequest { FollowMode = FollowModes.Entity, FollowEntityId = a }, 100, CancellationToken.None).Entries.Select(e => e.Id).ToList();
        check(corpse.SequenceEqual(new long[] { 4, 2 }), "following a corpse itself lists its rows only (got " + string.Join(",", corpse) + ")");

        // What didn't fit when looting all, and what a death put into the corpse
        static AuditStackData Data(AuditStackRole role, string code, int n) => new()
            { Role = role, Class = EnumItemClass.Item, Code = code, Quantity = n, Bytes = new ItemStack { Class = EnumItemClass.Item, Id = 7, StackSize = n }.ToBytes() };
        var loot = AuditRecord.Create(AuditActions.DeadLootAll).Stack(Data(AuditStackRole.Contents, "game:stick", 64))
            .Stack(Data(AuditStackRole.Contents, "game:flint", 5)).Stack(Data(AuditStackRole.Contents, "game:bone", 2));
        CaptureDead.SplitLoot(loot, new List<AuditStackData> { Data(AuditStackRole.Contents, "game:stick", 40), Data(AuditStackRole.Contents, "game:bone", 2) });
        int Sum(AuditRecord r, AuditStackRole role, string code) => r.Stacks.Where(s => s.Role == role && s.Code == code).Sum(s => s.Quantity);
        check(Sum(loot, AuditStackRole.Taken, "game:stick") == 24 && Sum(loot, AuditStackRole.Contents, "game:stick") == 40 && Sum(loot, AuditStackRole.Taken, "game:flint") == 5
            && Sum(loot, AuditStackRole.Contents, "game:bone") == 2 && Sum(loot, AuditStackRole.Taken, "game:bone") == 0 && loot.Quantity == 29
            && loot.Stacks.All(s => new ItemStack(s.Bytes).StackSize == s.Quantity), "looting all splits what was taken from what fell");
        var death = AuditRecord.Create(AuditActions.PlayerDeath).Stack(Data(AuditStackRole.Other, "game:club", 1))
            .Stack(Data(AuditStackRole.Contents, "game:stick", 3)).Stack(Data(AuditStackRole.Contents, "game:shirt", 1));
        CaptureDead.WithCorpse(death, new List<AuditStackData> { Data(AuditStackRole.Contents, "game:stick", 3) });
        check(Sum(death, AuditStackRole.Put, "game:stick") == 3 && Sum(death, AuditStackRole.Other, "game:shirt") == 1 && death.Data!["kept"] == "1",
            "a death row tells what went into the corpse from what was kept");
    }

    /// <summary>A player followed over two sessions: what others did to them, and their own downings, damage and deaths.</summary>
    static void PlayerLife(Action<bool, string> check, Func<string> tempDb)
    {
        var db = new AuditDatabase(tempDb());
        db.Initialize();
        long t = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 3_600_000;
        long al = PlayerEntity.IdOf("a"), corpse = CaptureDead.IdOf("1b4e28ba-2fa1-11d2-883f-0016d3cca427");
        check(al < 0 && al == PlayerEntity.IdOf("a") && al != PlayerEntity.IdOf("b") && al != CaptureDead.IdOf("a"), "a player's id is lasting, their own, and never a corpse's");
        int n = 0;
        AuditRecord By(string action, string uid, string name, string? target, string? about = null)
        {
            var r = AuditRecord.Create(action).By(uid, name).At(10, 100, 10).WithTarget(target);
            r.TimestampMs = t + 1000 * ++n;
            return about == null ? r : PlayerEntity.About(r, about, "game:player");
        }
        using (var w = db.OpenWriter())
        {
            w.Write(new[]
            {
                /* 1 */ By(AuditActions.PlayerDamage, "b", "Bob", "Alice", "a"),
                /* 2 */ By(AuditActions.DownedKnock, "b", "Bob", "Alice", "a"),
                /* 3 */ By(AuditActions.DownedDown, "a", "Alice", "Bob", "a"),
                /* 4 */ By(AuditActions.DownedMove, "c", "Carol", "Alice", "a"),
                /* 5 */ By(AuditActions.DownedRevive, "c", "Carol", "Alice", "a"),
                /* 6 */ By(AuditActions.PlayerLeave, "a", "Alice", null),
                /* 7 */ By(AuditActions.PlayerJoin, "a", "Alice", null),
                // Her own row about the wolf
                /* 8 */ By(AuditActions.PlayerHurt, "a", "Alice", "game:wolf").WithData("entityid", 77),
                /* 9 */ By(AuditActions.PlayerHurt, "b", "Bob", "game:wolf").WithData("entityid", 77),
                /* 10 */ By(AuditActions.DownedDown, "b", "Bob", "game:wolf", "b"),
                /* 11 */ By(AuditActions.DownedExecute, "b", "Bob", "Alice", "a"),
                // Her death, whose entity is her corpse
                /* 12 */ By(AuditActions.PlayerDeath, "a", "Alice", "Bob").WithData("entityid", corpse),
                /* 13 */ By(AuditActions.PlayerDeath, "b", "Bob", "Alice"),
                /* 14 */ By(AuditActions.PlayerKill, "a", "Alice", "Bob", "b"),
                /* 15 */ By(AuditActions.PlayerKill, "b", "Bob", "Alice", "a"),
                /* 16 */ By(AuditActions.PlayerDeath, "a", "Alice", "Bob"),
                /* 17 */ By(AuditActions.BlockBreak, "a", "Alice", "game:soil"),
            });
        }
        AuditQueryRequest Follow(string uid = "a") => new() { FollowMode = FollowModes.Entity, FollowEntityId = PlayerEntity.IdOf(uid), FollowPlayerUid = uid };
        long[] Ids(AuditQueryRequest q) => db.Query(q, 100, CancellationToken.None).Entries.Select(e => e.Id).ToArray();
        var life = new long[] { 16, 15, 12, 11, 8, 5, 4, 3, 2, 1 };
        var got = Ids(Follow());
        check(got.SequenceEqual(life), "following a player lists what happened to them across sessions, their deaths too (got " + string.Join(",", got) + ")");
        check(Ids(Follow("b")).SequenceEqual(new long[] { 14, 13, 10, 9 }), "and nothing of another player");

        var paged = new List<long>();
        var q = Follow();
        q.Limit = 3;
        for (int i = 0; i < 10; i++)
        {
            var page = db.Query(q, 100, CancellationToken.None);
            paged.AddRange(page.Entries.Select(e => e.Id));
            if (page.NextBeforeId == 0) break;
            q.BeforeId = page.NextBeforeId;
        }
        check(paged.SequenceEqual(life), "a followed player pages (got " + string.Join(",", paged) + ")");
        var up = Follow();
        up.Limit = 4;
        up.AfterId = 4;
        check(Ids(up).SequenceEqual(new long[] { 12, 11, 8, 5 }), "and pages back up");
        var deaths = Follow();
        deaths.Actions.Add(AuditActions.PlayerDeath);
        check(Ids(deaths).SequenceEqual(new long[] { 16, 12 }), "a followed player combines with the action filter");
        var byBob = Follow();
        byBob.Player = "Bob";
        check(Ids(byBob).SequenceEqual(new long[] { 15, 11, 2, 1 }), "and with the player filter");
        var bitten = Follow();
        bitten.Text = "wolf";
        check(Ids(bitten).SequenceEqual(new long[] { 8 }), "and with the text filter");

        var entries = db.Query(Follow(), 100, CancellationToken.None).Entries;
        (string, string?)? Who(long id)
        {
            var e = entries.First(x => x.Id == id);
            return PlayerEntity.Of(e, Newtonsoft.Json.JsonConvert.DeserializeObject<Dictionary<string, string>>(e.DataJson!));
        }
        check(Who(3) == ("a", "Alice") && Who(2) == ("a", "Alice"), "a row names the player it is about, on their own row and on another's");
    }

    /// <summary>For --bench: a player with many rows, one with few, and the one hurt most, with their counts.</summary>
    public static List<(string Kind, string Uid, long Rows, long Hurt)> PlayersToFollow(string file)
    {
        using var conn = new SqliteConnection($"Data Source={file};Mode=ReadOnly");
        conn.Open();
        var players = new List<(string Uid, long Rows, long Hurt)>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT p.uid, (SELECT COUNT(*) FROM entries e WHERE e.actor_id = p.id), (SELECT COUNT(*) FROM entries e INDEXED BY ix_entries_action"
            + " WHERE e.actor_id = p.id AND e.action_id IN (SELECT id FROM actions WHERE code IN ('player.death', 'player.hurt'))) FROM players p";
        using (var reader = cmd.ExecuteReader())
        {
            while (reader.Read()) players.Add((reader.GetString(0), reader.GetInt64(1), reader.GetInt64(2)));
        }
        if (players.Count == 0) return new();
        var most = players.MaxBy(p => p.Rows);
        var few = players.Where(p => p.Rows > 0).DefaultIfEmpty(most).MinBy(p => p.Rows);
        var hurt = players.MaxBy(p => p.Hurt);
        var rarely = players.OrderByDescending(p => p.Rows).Take(20).MinBy(p => p.Hurt);
        return new() { ("most active", most.Uid, most.Rows, most.Hurt), ("least active", few.Uid, few.Rows, few.Hurt),
            ("most hurt", hurt.Uid, hurt.Rows, hurt.Hurt), ("active but rarely hurt", rarely.Uid, rarely.Rows, rarely.Hurt) };
    }

    /// <summary>A craft ends its ingredients' trails and starts the crafted item's.</summary>
    static void CraftTrail(Action<bool, string> check, Func<string> tempDb)
    {
        const string Made = "game:shovel-iron";
        var db = new AuditDatabase(tempDb());
        db.Initialize();
        long t = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 3_600_000;
        const long Min = 60_000;
        var craft = AuditRecord.Create(AuditActions.Craft).By("a", "Alice").At(20, 100, 20).WithTarget(Made).Qty(1);
        craft.TimestampMs = t + Min;
        craft.Stack(new AuditStackData { Role = AuditStackRole.Created, Class = EnumItemClass.Item, Code = Made, Quantity = 1, Bytes = Bytes(id: 9) });
        craft.Stack(new AuditStackData { Role = AuditStackRole.Consumed, Class = EnumItemClass.Item, Code = Pick, Quantity = 1, Bytes = Bytes(100) });
        var putMade = AuditRecord.Create(AuditActions.InventoryPut).By("a", "Alice").At(30, 100, 30).Qty(1);
        putMade.TimestampMs = t + 3 * Min;
        putMade.Stack(new AuditStackData { Role = AuditStackRole.Put, Class = EnumItemClass.Item, Code = Made, Quantity = 1, Bytes = Bytes(id: 9) });
        using (var w = db.OpenWriter())
        {
            w.Write(new[]
            {
                /* 1 */ Row(AuditActions.InventoryTake, "a", "Alice", t, 10, 10, AuditStackRole.Taken, Bytes(100)),
                /* 2 */ craft,
                // Another identical pickaxe Alice puts away after the craft: the crafted one is gone, so not on its trail
                /* 3 */ Row(AuditActions.InventoryPut, "a", "Alice", t + 2 * Min, 30, 30, AuditStackRole.Put, Bytes(100)),
                /* 4 */ putMade,
            });
        }
        var ingredient = db.QueryTrail(new AuditQueryRequest { FollowMode = FollowModes.Trail, FollowEntryId = 1, FollowStackIndex = 0 },
            new AuditTrail.Options(), CancellationToken.None);
        var got = ingredient.Entries.Where(e => !e.TrailBranch).Select(e => e.Id).Reverse().ToList();
        check(got.SequenceEqual(new long[] { 1, 2 }), "an ingredient's trail ends at the craft that used it up (got " + string.Join(",", got) + ")");
        var made = db.QueryTrail(new AuditQueryRequest { FollowMode = FollowModes.Trail, FollowEntryId = 2, FollowStackIndex = 0 },
            new AuditTrail.Options(), CancellationToken.None);
        got = made.Entries.Where(e => !e.TrailBranch).Select(e => e.Id).Reverse().ToList();
        check(got.SequenceEqual(new long[] { 2, 4 }), "a crafted item's trail starts at the craft (got " + string.Join(",", got) + ")");
    }
}
