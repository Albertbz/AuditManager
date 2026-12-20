using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.GameContent;

namespace AuditManager;

/// <summary>
/// Explosions, on the player who lit the bomb (a bomb set off by another one keeps the first one's player).
/// <para>
/// One explosion is one <see cref="AuditActions.Explosion"/> row with the destroyed blocks added up per kind; which block
/// stood where is in the row's extra data (<see cref="BlastMap"/>), for a later rollback. Destroyed blocks with block entity
/// data get an <see cref="AuditActions.ExplosionBlock"/> row each at their own spot, like a broken block's: with their
/// contents and data, so a chest's history and an item's trail show what became of them. The browser stacks them.
/// </para>
/// <para>Who the running explosion belongs to also goes on the kills and damage it does (<see cref="Behind"/>).</para>
/// </summary>
internal sealed class CaptureExplosions : IDisposable
{
    internal static CaptureExplosions? Instance;

    private readonly ICoreServerAPI sapi;
    private readonly IAuditLog log;
    private readonly AuditConfig config;
    private readonly CaptureBlocks blocks;

    /// <summary>An explosion running on this thread.</summary>
    public sealed class Blast
    {
        public BlockPos Center = null!;
        public string? Uid, Name;
        public ItemStack? Bomb;
        public double Radius;
        /// <summary>Blocks the explosion reached, as they were before it.</summary>
        public readonly Dictionary<BlockPos, (int Id, AuditRecord? Record)> Hit = new();
        /// <summary>Locked or filled blocks whose reinforcement may take the blast, as they were (only with the Thievery mod).</summary>
        public readonly List<CaptureThievery.Guarded> Guarded = new();
        public Blast? Outer;
    }

    [ThreadStatic] private static Blast? current;
    /// <summary>The bomb going off on this thread: it removes its own block before its explosion starts.</summary>
    [ThreadStatic] private static (BlockPos Pos, ItemStack Stack)? combusting;

    public CaptureExplosions(ICoreServerAPI sapi, IAuditLog log, AuditConfig config, CaptureBlocks blocks, Harmony harmony)
    {
        this.sapi = sapi;
        this.log = log;
        this.config = config;
        this.blocks = blocks;
        Instance = this;

        Type? server = AccessTools.TypeByName("Vintagestory.Server.ServerMain");
        Patch(harmony, server == null ? null : AccessTools.Method(server, "CreateExplosion"),
            nameof(ExplosionPrefix), nameof(ExplosionFinalizer), "explosions");
        Patch(harmony, AccessTools.Method(typeof(BlockEntityBomb), "Combust"), nameof(CombustPrefix), nameof(CombustFinalizer), "bombs going off");
        int patched = ExplodedMethods().Count(m => Patch(harmony, m, nameof(BlockPrefix), null, "blocks destroyed by explosions"));
        if (patched == 0) sapi.Logger.Warning("[auditmanager] Block.OnBlockExploded not found; the blocks explosions destroy won't be listed.");
    }

    /// <summary>Every block class's own OnBlockExploded (mods' too): an override need not call the base one.</summary>
    internal static List<MethodInfo> ExplodedMethods()
    {
        var found = new List<MethodInfo>();
        foreach (var type in AccessTools.AllTypes())
        {
            if (!typeof(Block).IsAssignableFrom(type) || type.ContainsGenericParameters) continue;
            List<MethodInfo> methods;
            // A signature may name a type from a library that isn't there (client ones, on a dedicated server)
            try { methods = AccessTools.GetDeclaredMethods(type); }
            catch { continue; }
            foreach (var m in methods)
            {
                if (m.Name != nameof(Block.OnBlockExploded) || m.IsAbstract || m.IsStatic) continue;
                var ps = m.GetParameters();
                if (ps.Length >= 2 && ps[1].ParameterType == typeof(BlockPos)) found.Add(m);
            }
        }
        return found;
    }

    private bool Patch(Harmony harmony, MethodInfo? target, string prefix, string? finalizer, string what)
    {
        if (target == null)
        {
            sapi.Logger.Warning("[auditmanager] Patch target for {0} not found; it won't be audited.", what);
            return false;
        }
        try
        {
            harmony.Patch(target, prefix: new HarmonyMethod(typeof(CaptureExplosions), prefix),
                finalizer: finalizer == null ? null : new HarmonyMethod(typeof(CaptureExplosions), finalizer));
            return true;
        }
        catch (Exception e)
        {
            sapi.Logger.Warning("[auditmanager] Could not patch for {0}; it won't be audited: {1}", what, e.Message);
            return false;
        }
    }

    /// <summary>An explosion is running on this thread.</summary>
    internal static bool Running => current != null;

    private void Fail(Exception e) => sapi.Logger.Debug("[auditmanager] explosion capture failed: {0}", e.Message);

    /// <summary>The explosion behind this damage, with a player to blame for it; null for any other damage.</summary>
    internal static Blast? Behind(DamageSource? source)
        => source?.Source == EnumDamageSource.Explosion && current is { Uid: not null } blast ? blast : null;

    /// <summary>
    /// The entity behind damage to <paramref name="victim"/>: the attacker, or for an explosion the player who set it off
    /// (null while they are offline, and for their own bomb, which is like any damage without an attacker).
    /// </summary>
    internal static Entity? CauseOf(DamageSource? source, Entity victim)
        => source?.GetCauseEntity() ?? (Behind(source) != null ? IgniterOf(victim) : null);

    /// <summary>The player who set off the explosion running now, unless they are <paramref name="victim"/>.</summary>
    internal static Entity? IgniterOf(Entity victim)
        => current is { Uid: { } uid } && Instance?.sapi.World.PlayerByUid(uid)?.Entity is { } igniter && igniter != victim ? igniter : null;

    /// <summary>The bomb of the explosion running now.</summary>
    internal static ItemStack? Bomb => current?.Bomb;

    public static void CombustPrefix(BlockEntityBomb __instance)
    {
        combusting = null;
        if (Instance is not { } self || !self.config.CaptureExplosions || __instance?.Api?.Side != EnumAppSide.Server) return;
        if (__instance.Block is { Id: > 0 } block) combusting = (__instance.Pos.Copy(), new ItemStack(block));
    }

    public static void CombustFinalizer() => combusting = null;

    public static void ExplosionPrefix(BlockPos pos, double destructionRadius, string? ignitedByPlayerUid, out Blast? __state)
    {
        __state = null;
        if (Instance is not { } self || !self.config.CaptureExplosions || pos == null) return;
        try
        {
            string? uid = string.IsNullOrEmpty(ignitedByPlayerUid) ? null : ignitedByPlayerUid;
            var blast = new Blast
            {
                Center = pos.Copy(),
                Uid = uid,
                Name = uid == null ? null : self.sapi.World.PlayerByUid(uid)?.PlayerName ?? self.sapi.PlayerData.GetPlayerDataByUid(uid)?.LastKnownPlayername,
                Bomb = combusting is { } bomb && bomb.Pos.Equals(pos) ? bomb.Stack : null,
                Radius = destructionRadius,
                Outer = current,
            };
            current = __state = blast;
        }
        catch (Exception e) { self.Fail(e); }
    }

    /// <summary>A block the explosion reached, still in place with what is in it.</summary>
    public static void BlockPrefix(Block __instance, BlockPos __1)
    {
        if (current is not { } blast || Instance is not { } self || __1 == null) return;
        try
        {
            // An override calling the base method: seen already
            if (blast.Hit.ContainsKey(__1)) return;
            var pos = __1.Copy();
            AuditRecord? record = null;
            // (another bomb stays for now, and goes off with an explosion of its own)
            if (__instance is not BlockBomb && self.sapi.World.BlockAccessor.GetBlockEntity(pos) != null) record = self.blocks.BuildBreakRecord(null, pos);
            blast.Hit[pos] = (__instance.Id, record);
            if (record != null && CaptureThievery.Guard(pos) is { } guarded) blast.Guarded.Add(guarded);
        }
        catch (Exception e) { self.Fail(e); }
    }

    public static void ExplosionFinalizer(Blast? __state)
    {
        if (__state == null) return;
        current = __state.Outer;
        if (Instance is not { } self) return;
        try { self.Record(__state); }
        catch (Exception e) { self.Fail(e); }
    }

    private void Record(Blast blast)
    {
        var ba = sapi.World.BlockAccessor;
        var kinds = new Dictionary<int, int>();
        var map = new List<(int X, int Y, int Z, string Code)>();
        var own = new List<AuditRecord>();
        int held = 0;
        foreach (var (pos, (id, record)) in blast.Hit)
        {
            Block? block = sapi.World.GetBlock(id);
            if (ba.GetBlock(pos).Id == id)
            {
                // Still there: its reinforcement took the blast (other survivors are bombs about to go off)
                if (block != null && block is not BlockBomb && block.HasBehavior<BlockBehaviorReinforcable>()) held++;
                continue;
            }
            if (record != null)
            {
                record.Action = AuditActions.ExplosionBlock;
                own.Add(record.By(blast.Uid, blast.Name));
                continue;
            }
            if (block?.Code == null) continue;
            kinds[id] = kinds.GetValueOrDefault(id) + 1;
            map.Add((pos.X - blast.Center.X, pos.Y - blast.Center.Y, pos.Z - blast.Center.Z, block.Code.ToString()));
        }

        var row = AuditRecord.Create(AuditActions.Explosion).By(blast.Uid, blast.Name).At(blast.Center)
            .WithTarget(blast.Bomb?.Collectible?.Code?.ToString()).Qty(map.Count + own.Count)
            .Stack(AuditStackRole.Container, blast.Bomb)
            .WithData("radius", blast.Radius.ToString("0.#", CultureInfo.InvariantCulture));
        // The most common first: a row holds a limited number of stacks (the map has every block)
        foreach (var (id, count) in kinds.OrderByDescending(k => k.Value)) row.Stack(AuditStackRole.Broken, new ItemStack(sapi.World.GetBlock(id), count));
        if (held > 0) row.WithData("withstood", held);
        if (map.Count > 0) row.WithExtra(BlastMap.Write(map));
        foreach (var r in own) log.Record(r);
        CaptureThievery.RecordLosses(blast.Guarded, blast.Uid, blast.Name);
        log.Record(row);
    }

    public void Dispose()
    {
        if (Instance == this) Instance = null;
    }
}

/// <summary>
/// Which block stood where before an explosion, as a tree like the other extra data: "codes" (the block codes) and "blocks"
/// (deflated, 5 bytes per block: its x, y and z from the explosion's centre as signed bytes, and the index of its code as a
/// little endian ushort).
/// </summary>
internal static class BlastMap
{
    public static byte[] Write(IReadOnlyList<(int X, int Y, int Z, string Code)> blocks)
    {
        var index = new Dictionary<string, int>();
        using var packed = new MemoryStream();
        using (var writer = new BinaryWriter(new DeflateStream(packed, CompressionLevel.Fastest, leaveOpen: true)))
        {
            foreach (var b in blocks)
            {
                if (!index.TryGetValue(b.Code, out int i)) index[b.Code] = i = index.Count;
                writer.Write((sbyte)b.X);
                writer.Write((sbyte)b.Y);
                writer.Write((sbyte)b.Z);
                writer.Write((ushort)i);
            }
        }
        var tree = new TreeAttribute();
        tree["codes"] = new StringArrayAttribute(index.OrderBy(kv => kv.Value).Select(kv => kv.Key).ToArray());
        tree.SetBytes("blocks", packed.ToArray());
        return tree.ToBytes();
    }

    public static List<(int X, int Y, int Z, string Code)> Read(byte[] extra)
    {
        var tree = new TreeAttribute();
        tree.FromBytes(extra);
        var codes = ((StringArrayAttribute)tree["codes"]).value;
        using var plain = new MemoryStream();
        using (var deflate = new DeflateStream(new MemoryStream(tree.GetBytes("blocks")), CompressionMode.Decompress)) deflate.CopyTo(plain);
        plain.Position = 0;
        var result = new List<(int, int, int, string)>();
        using var reader = new BinaryReader(plain);
        while (plain.Position < plain.Length)
        {
            result.Add((reader.ReadSByte(), reader.ReadSByte(), reader.ReadSByte(), codes[reader.ReadUInt16()]));
        }
        return result;
    }
}
