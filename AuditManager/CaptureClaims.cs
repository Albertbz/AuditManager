using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.API.Util;

namespace AuditManager;

/// <summary>
/// Land claims made, changed and given up: where, whose and what changed. They are made with the /land command, whose row
/// the claim's takes in (<see cref="InteractionFrame"/>); the player who typed it is the actor, so an admin freeing someone
/// else's claim shows as the admin. Claims the world makes for its own structures (traders, story locations) belong to no
/// player and are left out.
/// </summary>
internal sealed class CaptureClaims : IDisposable
{
    internal static CaptureClaims? Instance;

    private readonly ICoreServerAPI sapi;
    private readonly IAuditLog log;
    private readonly AuditConfig config;

    /// <summary>Inside UpdateClaim, which removes the old claim and adds the new one.</summary>
    [ThreadStatic] private static int updating;

    public CaptureClaims(ICoreServerAPI sapi, IAuditLog log, AuditConfig config, Harmony harmony)
    {
        this.sapi = sapi;
        this.log = log;
        this.config = config;
        Instance = this;
        Type? map = AccessTools.TypeByName("Vintagestory.Server.ServerWorldMap");
        Type[] one = { typeof(LandClaim) };
        Patch(harmony, map == null ? null : AccessTools.Method(map, "Add", one), null, nameof(AddPostfix), null, "land claims");
        Patch(harmony, map == null ? null : AccessTools.Method(map, "Remove", one), null, nameof(RemovePostfix), null, "land claims given up");
        Patch(harmony, map == null ? null : AccessTools.Method(map, "UpdateClaim"), nameof(UpdatePrefix), nameof(UpdatePostfix), nameof(UpdateFinalizer), "land claim changes");
    }

    private void Patch(Harmony harmony, MethodInfo? target, string? prefix, string postfix, string? finalizer, string what)
    {
        if (target == null)
        {
            sapi.Logger.Warning("[auditmanager] Patch target for {0} not found; it won't be audited.", what);
            return;
        }
        try
        {
            harmony.Patch(target,
                prefix: prefix == null ? null : new HarmonyMethod(typeof(CaptureClaims), prefix),
                postfix: new HarmonyMethod(typeof(CaptureClaims), postfix),
                finalizer: finalizer == null ? null : new HarmonyMethod(typeof(CaptureClaims), finalizer));
        }
        catch (Exception e)
        {
            sapi.Logger.Warning("[auditmanager] Could not patch for {0}; it won't be audited: {1}", what, e.Message);
        }
    }

    public static void AddPostfix(LandClaim __0)
    {
        if (updating == 0) Instance?.Record(AuditActions.ClaimAdd, __0, null);
    }

    public static void RemovePostfix(LandClaim __0, bool __result)
    {
        if (__result && updating == 0) Instance?.Record(AuditActions.ClaimRemove, __0, null);
    }

    public static void UpdatePrefix() => updating++;

    public static void UpdatePostfix(LandClaim __0, LandClaim __1) => Instance?.Record(AuditActions.ClaimChange, __1, __0);

    public static void UpdateFinalizer() => updating = Math.Max(0, updating - 1);

    private void Record(string action, LandClaim? claim, LandClaim? before)
    {
        if (claim == null || !config.CaptureLandClaims) return;
        try
        {
            string? uid = InteractionFrame.CurrentPlayerUid;
            if (uid == null && string.IsNullOrEmpty(claim.OwnedByPlayerUid) && claim.OwnedByPlayerGroupUid == 0) return;
            var row = Row(action, claim, before).By(uid, uid == null ? null : sapi.World.PlayerByUid(uid)?.PlayerName);
            // The claim that is gone or was changed, whole, for a later rollback
            if (action != AuditActions.ClaimAdd) row.WithExtra(SerializerUtil.Serialize(before ?? claim));
            log.Record(row);
        }
        catch (Exception e) { sapi.Logger.Debug("[auditmanager] land claim capture failed: {0}", e.Message); }
    }

    /// <summary>The row of a claim: its owner, name and area, and for a change (<paramref name="before"/>) what is different.</summary>
    internal static AuditRecord Row(string action, LandClaim claim, LandClaim? before)
    {
        var row = AuditRecord.Create(action)
            .WithTarget(string.IsNullOrEmpty(claim.LastKnownOwnerName) ? claim.OwnedByPlayerUid : claim.LastKnownOwnerName);
        if (!string.IsNullOrEmpty(claim.Description)) row.WithText(claim.Description);
        if (claim.Areas.Count > 0) row.At(Middle(claim));
        AddArea(row, claim, "from", "to");
        if (claim.Areas.Count > 1) row.WithData("areas", claim.Areas.Count);
        if (before == null) return row;

        if (!SameAreas(claim, before)) AddArea(row, before, "old from", "old to");
        if ((before.Description ?? "") != (claim.Description ?? "")) row.WithData("was", string.IsNullOrEmpty(before.Description) ? "-" : before.Description);
        var now = Access(claim);
        var then = Access(before);
        var granted = now.Except(then).ToList();
        var revoked = then.Where(t => now.All(n => n.Who != t.Who)).ToList();
        if (granted.Count > 0) row.WithData("granted", string.Join(", ", granted.Select(a => $"{a.Who} ({a.Flags})")));
        if (revoked.Count > 0) row.WithData("revoked", string.Join(", ", revoked.Select(a => a.Who)));
        return row;
    }

    private static (int X1, int Y1, int Z1, int X2, int Y2, int Z2) Around(LandClaim claim) => (
        claim.Areas.Min(a => a.MinX), claim.Areas.Min(a => a.MinY), claim.Areas.Min(a => a.MinZ),
        // An area ends before its Max
        claim.Areas.Max(a => a.MaxX) - 1, claim.Areas.Max(a => a.MaxY) - 1, claim.Areas.Max(a => a.MaxZ) - 1);

    private static BlockPos Middle(LandClaim claim)
    {
        var (x1, y1, z1, x2, y2, z2) = Around(claim);
        return new BlockPos((x1 + x2) / 2, (y1 + y2) / 2, (z1 + z2) / 2);
    }

    /// <summary>The first and last block of the claim, around all its areas.</summary>
    private static void AddArea(AuditRecord row, LandClaim claim, string from, string to)
    {
        if (claim.Areas.Count == 0) return;
        var (x1, y1, z1, x2, y2, z2) = Around(claim);
        row.WithData(from, $"{x1},{y1},{z1},0").WithData(to, $"{x2},{y2},{z2},0");
    }

    private static bool SameAreas(LandClaim a, LandClaim b)
    {
        static IEnumerable<(int, int, int, int, int, int)> Boxes(LandClaim c)
            => c.Areas.Select(r => (r.MinX, r.MinY, r.MinZ, r.MaxX, r.MaxY, r.MaxZ)).OrderBy(r => r);
        return Boxes(a).SequenceEqual(Boxes(b));
    }

    /// <summary>Who besides the owner may do what there.</summary>
    private static List<(string Who, string Flags)> Access(LandClaim claim)
    {
        var all = new List<(string, string)>();
        foreach (var (uid, flags) in claim.PermittedPlayerUids ?? new())
        {
            all.Add((claim.PermittedPlayerLastKnownPlayerName != null && claim.PermittedPlayerLastKnownPlayerName.TryGetValue(uid, out var name) ? name : uid, flags.ToString()));
        }
        foreach (var (group, flags) in claim.PermittedPlayerGroupIds ?? new()) all.Add(("group " + group, flags.ToString()));
        if (claim.AllowUseEveryone) all.Add(("everyone", "Use"));
        if (claim.AllowTraverseEveryone) all.Add(("everyone passing", "Traverse"));
        return all;
    }

    public void Dispose()
    {
        if (Instance == this) Instance = null;
    }
}
