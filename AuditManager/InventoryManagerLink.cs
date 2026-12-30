using Vintagestory.API.Client;
using Vintagestory.API.Datastructures;

namespace AuditManager;

/// <summary>
/// Opens a player's inventory with the InventoryManager mod, when it is installed. It listens for an event on the client,
/// so this mod needs no reference to it. Its server checks the privilege and tells the admin why if it can't be opened.
/// </summary>
public static class InventoryManagerLink
{
    private const string ModId = "playerinventorymanager";
    private const string OpenEvent = "playerinventorymanager:open";

    /// <summary>Whether to offer it for this player. Admins can't open their own inventory that way.</summary>
    public static bool CanOpen(ICoreClientAPI capi, string? playerUid)
        => !string.IsNullOrEmpty(playerUid) && playerUid != capi.World.Player?.PlayerUID && capi.ModLoader.IsModEnabled(ModId);

    public static void Open(ICoreClientAPI capi, string playerUid)
    {
        var tree = new TreeAttribute();
        tree.SetString("playeruid", playerUid);
        capi.Event.PushEvent(OpenEvent, tree);
    }
}
