using System.Collections.Generic;
using Vintagestory.API.Common;

namespace AuditManager;

/// <summary>
/// A player as what a row is about (killed, hurt, downed, dragged...). The server gives a player's entity a new id every
/// time they join, so these rows have a lasting id made from the player's uid instead: following it finds the player's
/// rows over time, not those of one session.
/// </summary>
internal static class PlayerEntity
{
    /// <summary>Data key: the uid of the player the row's "entityid" stands for.</summary>
    public const string UidKey = "playeruid";

    /// <summary>The player's lasting id. Negative, which the game's entity ids never are, and never a corpse's (see <see cref="CaptureDead.IdOf(string)"/>).</summary>
    public static long IdOf(string uid) => CaptureDead.IdOf("player:" + uid);

    /// <summary>Makes the row one about this player. The name is for the caller to put on it: the target, or the row's own player.</summary>
    public static AuditRecord About(AuditRecord rec, string uid, string? entityCode)
        => rec.WithData("entity", entityCode ?? "game:player").WithData("entityid", IdOf(uid)).WithData(UidKey, uid);

    /// <summary>
    /// The player an entry is about, by uid and name; null when it is about none. On a row of what happened to the
    /// player themself the name is the row's player, as its target is who did it.
    /// </summary>
    public static (string Uid, string? Name)? Of(AuditEntryDto e, Dictionary<string, string>? data)
        => data?.GetValueOrDefault(UidKey) is { Length: > 0 } uid ? (uid, e.ActorUid == uid ? e.ActorName : e.Target) : null;
}
