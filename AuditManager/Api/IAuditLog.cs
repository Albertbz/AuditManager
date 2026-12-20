using System.Collections.Generic;

namespace AuditManager;

/// <summary>
/// Entry point for other mods (server side only). Get it with
/// <c>sapi.ModLoader.GetModSystem&lt;AuditManagerModSystem&gt;()?.Log</c>.
///
/// Mods that don't want a compile-time dependency can instead push a tree on the event bus:
/// <code>
/// var tree = new TreeAttribute();
/// tree.SetString("action", "mymod:trade");    // required
/// tree.SetString("playeruid", player.PlayerUID);   // optional, the actor
/// tree.SetString("playername", player.PlayerName); // optional, looked up from the uid when missing
/// tree.SetInt("x", pos.X); tree.SetInt("y", pos.Y); tree.SetInt("z", pos.Z); tree.SetInt("dim", pos.dimension); // optional
/// tree.SetString("target", "mymod:stall");    // optional
/// tree.SetInt("qty", 3);                      // optional
/// tree.SetString("text", "sold 3 bread");     // optional
/// tree.SetString("category", "Mod");          // optional, an AuditCategory name, used when the action is new
/// var stacks = new TreeAttribute();           // optional, any number of stacks
/// stacks.SetItemstack("0", stack); stacks.SetString("0-role", "Sold");
/// tree["stacks"] = stacks;
/// var data = new TreeAttribute(); data.SetString("price", "12"); tree["data"] = data; // optional
/// sapi.Event.PushEvent(AuditManagerModSystem.EventBusRecord, tree);
/// </code>
/// Any line written with <c>Logger.Audit(...)</c> is captured as well, as plain text.
/// </summary>
public interface IAuditLog
{
    /// <summary>Queues the record for storage. Thread-safe and never blocks.</summary>
    void Record(AuditRecord record);

    /// <summary>
    /// Registers an action so it shows with a proper name and category in the browser's filter.
    /// Unregistered actions are still stored and shown, with their code as the name.
    /// </summary>
    /// <param name="code">E.g. "mymod:trade".</param>
    /// <param name="category">Used for grouping and colour.</param>
    /// <param name="langKey">Optional lang key for the display name, e.g. "mymod:audit-trade".</param>
    void RegisterAction(string code, AuditCategory category, string? langKey = null);

    IReadOnlyCollection<AuditActionInfo> Actions { get; }
}
