using System;
using System.Collections.Concurrent;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.Server;

namespace AuditManager;

/// <summary>
/// Reads the player of the server's internal <c>ConnectedClient</c>, which many patched packet handlers get instead
/// of the player. In 1.22 <c>Player</c> is a public field, not a property (reading it as a property silently gave
/// null, so every capture that needed it did nothing). Both are accepted, in case it changes again.
/// </summary>
internal static class ConnectedClients
{
    private static readonly ConcurrentDictionary<Type, System.Func<object, object?>?> getters = new();

    public static IServerPlayer? PlayerOf(object? client)
    {
        if (client == null) return null;
        var getter = getters.GetOrAdd(client.GetType(), Getter);
        return getter?.Invoke(client) as IServerPlayer;
    }

    private static System.Func<object, object?>? Getter(Type type)
    {
        if (AccessTools.Field(type, "Player") is { } field) return o => field.GetValue(o);
        if (AccessTools.Property(type, "Player") is { } property) return o => property.GetValue(o);
        return null;
    }

    /// <summary>Warns once at startup when the client type has no readable player, so the failure isn't silent.</summary>
    public static void Check(ILogger logger)
    {
        Type? type = AccessTools.TypeByName("Vintagestory.Server.ConnectedClient");
        if (type == null || Getter(type) == null)
        {
            logger.Warning("[auditmanager] ConnectedClient.Player not found; right-click transfers, block use details, decor breaks and creative items won't be audited.");
        }
    }
}
