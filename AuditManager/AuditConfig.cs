using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;

namespace AuditManager;

/// <summary>Server config, stored as ModConfig/auditmanager.json.</summary>
public sealed class AuditConfig
{
    public const int CurrentVersion = 6;

    /// <summary>Lets new defaults reach configs written by older versions. Don't edit.</summary>
    public int ConfigVersion { get; set; }

    /// <summary>Entries older than this are deleted in the background. 0 keeps everything.</summary>
    public int RetentionDays { get; set; } = 30;
    /// <summary>
    /// For /audit import: the UTC offset (hours) the imported file's timestamps were written in. 0 = they are UTC,
    /// which is what SQLite's CURRENT_TIMESTAMP writes.
    /// </summary>
    public double ImportUtcOffsetHours { get; set; } = 0;

    // Sources
    public bool CaptureVanillaAudit { get; set; } = true;
    public bool CaptureChat { get; set; } = true;
    /// <summary>Lines of server-build.log. Off by default because block events are captured in structured form.</summary>
    public bool CaptureVanillaBuildLog { get; set; } = false;
    public bool CaptureBlocks { get; set; } = true;
    /// <summary>Stores the block entity data (e.g. a sign's text, a chest's contents) of broken blocks.</summary>
    public bool CaptureBlockEntityData { get; set; } = true;
    /// <summary>Right-clicks on blocks that respond to them: opening chests, doors and gates, flipping levers, picking up...</summary>
    public bool CaptureBlockUse { get; set; } = true;
    /// <summary>Also right-clicks on blocks that do nothing with them (plain dirt, stone...). Very noisy.</summary>
    public bool CaptureIgnoredBlockUse { get; set; } = false;
    /// <summary>Explosions: who lit the bomb, the blocks destroyed and what was in them. Kills and damage by the blast go to that player too.</summary>
    public bool CaptureExplosions { get; set; } = true;
    /// <summary>Blocks reinforced, reinforcement taken off or worn down by breaking, and padlocks put on.</summary>
    public bool CaptureReinforcement { get; set; } = true;
    /// <summary>Text on signs, signposts, labelled chests and plaques, names of chiselled blocks, and vanilla books.</summary>
    public bool CaptureWriting { get; set; } = true;
    /// <summary>Land claims made, changed and given up by players.</summary>
    public bool CaptureLandClaims { get; set; } = true;
    public bool CaptureInventory { get; set; } = true;
    /// <summary>Moves inside a player's own inventories (hotbar, backpack, armor...), followed through the cursor.</summary>
    public bool CapturePlayerInventoryShuffles { get; set; } = true;
    public bool CaptureCreative { get; set; } = true;
    /// <summary>Grid crafting: one row per craft with the ingredients used up and the items made.</summary>
    public bool CaptureCrafting { get; set; } = true;
    public bool CaptureDrops { get; set; } = true;
    public bool CapturePickups { get; set; } = true;
    public bool CaptureDeaths { get; set; } = true;
    public bool CaptureEntityKills { get; set; } = true;
    /// <summary>Damage players deal to entities and other players, one row per fight (a kill row takes in its fight).</summary>
    public bool CaptureEntityDamage { get; set; } = true;
    /// <summary>Hits by a player on the same entity are one row until no hit has landed for this many seconds.</summary>
    public int DamageMergeSeconds { get; set; } = 10;
    /// <summary>
    /// Damage players take from entities (mobs, animals, what they throw or shoot), one row per fight (a death row
    /// takes in its fight). Damage from no entity, such as falls, drowning or fire, is not recorded.
    /// </summary>
    public bool CapturePlayerDamageTaken { get; set; } = true;
    /// <summary>Healing items (bandages, poultices) players begin to apply to themselves, other players or animals, and those applied. Not healing from food.</summary>
    public bool CaptureHealing { get; set; } = true;
    public bool CaptureSessions { get; set; } = true;
    /// <summary>Players placing items that become entities: launching rafts and boats, setting up armor stands, straw dummies, creatures.</summary>
    public bool CaptureEntityPlacing { get; set; } = true;
    /// <summary>Players mounting and dismounting boats, carts, animals, beds, seats...</summary>
    public bool CaptureMounts { get; set; } = true;
    /// <summary>Blocks picked up, carried, placed down and dropped with the CarryOn mod (only when it is installed).</summary>
    public bool CaptureCarryOn { get; set; } = true;
    /// <summary>
    /// Sheets and books laid down, pinned to walls, put on lecterns, written, signed and transcribed with the Written
    /// Word mod (only when it is installed). Off: its "[writtenword]" log lines are recorded as text instead.
    /// </summary>
    public bool CaptureWrittenWord { get; set; } = true;
    /// <summary>
    /// Player corpses of the Dead mod (only when it is installed): what went into them, looting, dragging, butchering,
    /// carving, rotting away and its admin commands. Off: Dead's own log lines are recorded as text instead.
    /// </summary>
    public bool CaptureDead { get; set; } = true;
    /// <summary>
    /// Players downed, revived, executed, dragged and stowed with the Downed mod (only when it is installed), and how a
    /// downed player died. Off: Downed's own log lines are recorded as text instead.
    /// </summary>
    public bool CaptureDowned { get; set; } = true;
    /// <summary>
    /// Locks picked and opened with keys, keys made, lock tools, pickpocketing and breaching charges of the Thievery mod
    /// (only when it is installed). It logs none of them itself, so off means they are not recorded at all.
    /// </summary>
    public bool CaptureThievery { get; set; } = true;
    /// <summary>
    /// Admins opening other players' inventories with the InventoryManager mod (only when it is installed), and what they
    /// take and put. Off: its own log lines are recorded as text instead, and what moves as with any container.
    /// </summary>
    public bool CaptureInventoryManager { get; set; } = true;
    /// <summary>
    /// Purchases at the stalls of the Vinconomy mod (only when it is installed). It logs none itself, so off means that a
    /// purchase only shows as the stall being opened or used.
    /// </summary>
    public bool CaptureVinconomy { get; set; } = true;

    /// <summary>
    /// Vanilla audit lines that start with one of these (after the player name) are skipped, because the
    /// structured capture already records them with full item data.
    /// </summary>
    // Replace: by default the loaded lines are added to the ones below, so the list grew on every start
    [JsonProperty(ObjectCreationHandling = ObjectCreationHandling.Replace)]
    public List<string> SkipVanillaLinesContaining { get; set; } = new()
    {
        " moved ",
        " left clicked slot ",
        " shift clicked slot ",
        "Revert itemstack move command",
        " creative mode created item stack ",
        " attached to a ",
        " removed from a ",
        " mounts/embarks a ",
        " dismounts/disembarks from a ",
        " started a fire that spread to ",
    };

    /// <summary>Applies defaults that changed since the config was written.</summary>
    public void Migrate()
    {
        SkipVanillaLinesContaining ??= new();
        TrailIgnoredAttributes ??= new();
        TrailMachines ??= new();
        // 2: own-inventory moves became meaningful (tracked per slot) and are on by default
        if (ConfigVersion < 2) CapturePlayerInventoryShuffles = true;
        // 3: items put on / taken off entities are captured with full data, skip vanilla's text lines for them
        if (ConfigVersion < 3)
        {
            foreach (string line in new[] { " attached to a ", " removed from a " })
            {
                if (!SkipVanillaLinesContaining.Contains(line)) SkipVanillaLinesContaining.Add(line);
            }
        }
        // 4: mounting is captured as its own action, skip vanilla's text lines for it
        if (ConfigVersion < 4)
        {
            CaptureMounts = true;
            foreach (string line in new[] { " mounts/embarks a ", " dismounts/disembarks from a " })
            {
                if (!SkipVanillaLinesContaining.Contains(line)) SkipVanillaLinesContaining.Add(line);
            }
        }
        // 5: fire spreading is captured as block places by the fire's starter, skip vanilla's text line for it
        if (ConfigVersion < 5 && !SkipVanillaLinesContaining.Contains(" started a fire that spread to "))
        {
            SkipVanillaLinesContaining.Add(" started a fire that spread to ");
        }
        // 6: block use only records right-clicks the block responded to, so it's useful and on by default
        if (ConfigVersion < 6) CaptureBlockUse = true;
        // Drops the copies earlier versions added on every start
        SkipVanillaLinesContaining = SkipVanillaLinesContaining.Distinct().ToList();
        ConfigVersion = CurrentVersion;
    }

    // Storage and performance
    /// <summary>Records waiting to be written. When full, the oldest are dropped (and counted) instead of slowing the server.</summary>
    public int MaxQueuedRecords { get; set; } = 200_000;
    public int WriteBatchSize { get; set; } = 1000;
    public int WriteIntervalMs { get; set; } = 250;
    public int MaxConcurrentQueries { get; set; } = 2;
    public int QueryTimeoutSeconds { get; set; } = 5;
    public int PageSize { get; set; } = 50;
    /// <summary>Minimum time between two queries of one admin.</summary>
    public int MinQueryIntervalMs { get; set; } = 150;

    // Follow
    /// <summary>A trail goes from a drop to a pickup at most this many blocks away (on each axis).</summary>
    public int TrailPickupRadius { get; set; } = 8;
    /// <summary>A trail goes from a drop to a pickup at most this many minutes later.</summary>
    public int TrailPickupMinutes { get; set; } = 15;
    /// <summary>Hops a trail follows each way from the row it started at.</summary>
    public int TrailMaxHops { get; set; } = 100;
    /// <summary>
    /// More item attributes that don't make an item another one, for mods that write something on an item while it is
    /// handled (the known ones are built in). A trail that ends at a change of such an attribute goes on once it is listed.
    /// Stored rows are updated in the background after a change.
    /// </summary>
    [JsonProperty(ObjectCreationHandling = ObjectCreationHandling.Replace)]
    public List<string> TrailIgnoredAttributes { get; set; } = new();
    /// <summary>
    /// More containers and blocks that make things out of what is put in them, for mods (the known ones are built in):
    /// the start of a row's "inventory" data up to the first dash ("mixingbowl"), or of the block's code without its domain.
    /// </summary>
    [JsonProperty(ObjectCreationHandling = ObjectCreationHandling.Replace)]
    public List<string> TrailMachines { get; set; } = new();
}
