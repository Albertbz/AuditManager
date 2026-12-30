using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.Server;

namespace AuditManager;

/// <summary>
/// Captures every Audit, Chat and Build line the server logs (vanilla and other mods) through
/// <see cref="ILogger.EntryAdded"/>. Lines can come from any thread, so this only parses and enqueues.
/// </summary>
internal sealed class CaptureLog : IDisposable
{
    /// <summary>"at 1, 2, 3", "at 1, 2, 3 : 1", "@ (X=1, Y=2, Z=3)", "at x=1.5, y=2, z=3", "from 1, 2, 3", "at trader 1, 2, 3".</summary>
    private static readonly Regex PositionRegex = new(
        @"(?:at(?: trader)?|@|from)\s*\(?\s*(?:[Xx]=)?(-?\d+(?:\.\d+)?),\s*(?:[Yy]=)?(-?\d+(?:\.\d+)?),\s*(?:[Zz]=)?(-?\d+(?:\.\d+)?)(?:\s*:\s*(\d+))?",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    /// <summary>An entity position: "XYZ: 1.5/2/3.25, YPR 0/0/0, Dim 0" (the decimals follow the server's culture).</summary>
    private static readonly Regex EntityPosRegex = new(
        @"XYZ:\s*(-?\d+(?:[.,]\d+)?)/(-?\d+(?:[.,]\d+)?)/(-?\d+(?:[.,]\d+)?)(?:[^\n]*?, Dim (\d+))?",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    /// <summary>"[modid] ...": some mods write their id capitalized ("[CarryOn] Recovery removed ...").</summary>
    private static readonly Regex ModPrefixRegex = new(@"^\[([A-Za-z0-9_\-]+)\]\s", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex ChatRegex = new(@"^(-?\d+) \| (.+?): (.*)$", RegexOptions.Compiled | RegexOptions.Singleline | RegexOptions.CultureInvariant);
    private static readonly Regex MarkupRegex = new(@"</?[a-zA-Z][^<>]*>", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private const string CommandPrefix = "Handling command for ";

    // Vanilla lines for actions a structured capture records in full (see CoveredByCapture)
    private static readonly Regex JoinRegex = R(@"^.+ joined\.$");
    /// <summary>"{victim} at {pos} got {damage}/{before reductions} damage {type} {item} by {attacker}" (player on player)</summary>
    private static readonly Regex PvpDamageRegex = R(@"^.+? at .+? got \S+/\S+ damage \S+ \S+ by .+$");
    private static readonly Regex KillRegex = R(@"^Player .+? killed (?<code>\S+) at -?\d");
    private static readonly Regex AfkKickRegex = R(@"^Kicking player .+? for being inactive for ");
    private static readonly Regex ChuteRegex = R(@"^.+? placed a chute at -?\d");
    /// <summary>"{0} opened held bag inventory ({3}) on entity {1}/{2}" and its "closed" line (containers on mounts).</summary>
    private static readonly Regex HeldBagRegex = R(@"^.+? (?:opened|closed) held bag inventory \(?mountedbaginv-");
    private static readonly Regex BrokeContainerRegex = R(@" broke container \S+ at .+ dropped: ");
    /// <summary>The build log's "{0} placed {1} [pre: {2}] at {3}" and "{0} removed {1} at {2}" (same events as the block capture).</summary>
    private static readonly Regex BuildPlaceBreakRegex = R(@"^.+? (?:placed \S+(?: \[pre: .*\])?|removed \S+) at -?\d");

    /// <summary>A vanilla line that is an action of its own. The actor and target groups say who did it to whom.</summary>
    private sealed record Rule(Regex Regex, string Action);

    private static readonly Rule[] Rules =
    {
        new(R(@"^(?<target>.+?) was banned by (?<actor>.+?) until "), AuditActions.AdminBan),
        new(R(@"^Existing player ban of (?<target>.+?) updated by (?<actor>.+?)\. Now until "), AuditActions.AdminBan),
        new(R(@"^(?<target>.+?) was unbanned by (?<actor>.+?)\.$"), AuditActions.AdminUnban),
        new(R(@"^(?<actor>.+?) kicks (?<target>.+?)\. Reason: "), AuditActions.AdminKick),
        new(R(@"^(?<actor>(?<target>.+?)) put himself into game mode "), AuditActions.AdminGameMode),
        new(R(@"^(?<actor>.+?) put (?<target>.+?) into game mode "), AuditActions.AdminGameMode),
        new(R(@"^(?<actor>.+?) assigned .+? the role (?<target>.+?)\.$"), AuditActions.AdminPrivilege),
        new(R(@"^(?<actor>.+?) (?:no longer denied|denied) (?<target>.+?) the privilege "), AuditActions.AdminPrivilege),
        new(R(@"^(?<actor>.+?) revoked (?<target>.+?) privilege "), AuditActions.AdminPrivilege),
        new(R(@"^(?<actor>.+?) removed the privilege deny for '.*' from player (?<target>.+)$"), AuditActions.AdminPrivilege),
        new(R(@"^Player (?<actor>.+?) granted (?<target>.+?) the privilege "), AuditActions.AdminPrivilege),
        new(R(@"^(?<actor>.+?) (?:placed|bought) an auction of "), AuditActions.Auction),
        new(R(@"^(?<actor>.+?) (?:Reclaimed selling Goods|Collected funds|Got|Retrieved) -?\d+x\S+ from \S+ Auction at "), AuditActions.Auction),
        // With the trade capture on, the structured "Traded" row takes in this line (InteractionFrame)
        new(R(@"^(?<actor>.+?) (?:sold|bought) .+ at trader "), AuditActions.Trade),
        // Items given or taken in an NPC dialogue
        new(R(@"^(?<actor>.+?) (?:Got from|Gave to) (?<target>.+?) -?\d+x\S+ at "), AuditActions.Trade),
    };

    private static Regex R(string pattern) => new(pattern, RegexOptions.Compiled | RegexOptions.Singleline | RegexOptions.CultureInvariant);

    private static readonly char[] NameTrim = { '.', ',', ':', ';', '!', '?', '\'', '"', '(', ')', '[', ']', '{', '}' };

    private readonly ILogger logger;
    private readonly IAuditLog log;
    private readonly AuditConfig config;
    private readonly string ownModId;
    // name -> uid of every player seen, so text lines can be attributed
    private readonly ConcurrentDictionary<string, string> knownPlayers;

    private static CaptureLog? instance;

    /// <summary>
    /// Opening a container on an entity is recorded as its own row (<see cref="CaptureInventory"/>), so vanilla's line
    /// for it is left out. Kept here so log parsing never loads the inventory capture's game types.
    /// </summary>
    internal static bool AttachedOpenRecorded;

    /// <summary>
    /// A helve hammer may be finishing a piece on this thread: <see cref="CaptureWorkplaces"/> records it, so vanilla's
    /// line for it, without a player (" Took 1x... from Anvil"), is left out.
    /// </summary>
    [ThreadStatic] internal static bool HelveFinishing;

    /// <summary>The world, for lines that are made into rows. Null in tests.</summary>
    internal IWorldAccessor? World;

    public CaptureLog(ILogger logger, IAuditLog log, AuditConfig config, string ownModId, ConcurrentDictionary<string, string> knownPlayers)
    {
        this.logger = logger;
        this.log = log;
        this.config = config;
        this.ownModId = ownModId;
        this.knownPlayers = knownPlayers;
        logger.EntryAdded += OnEntryAdded;
    }

    /// <summary>
    /// Opens an interaction frame around a player's command, so the admin line it logs ("put himself into game
    /// mode", "kicks", ...) and its "Handling command" line are one row (<see cref="InteractionFrame"/>).
    /// </summary>
    public void PatchCommands(Harmony harmony)
    {
        try
        {
            var execute = AccessTools.Method(AccessTools.TypeByName("Vintagestory.Common.ChatCommandApi"), "Execute",
                new[] { typeof(string), typeof(IServerPlayer), typeof(int), typeof(string), typeof(Action<TextCommandResult>) });
            if (execute == null)
            {
                logger.Warning("[auditmanager] ChatCommandApi.Execute not found; admin commands will show as two rows.");
                return;
            }
            instance = this;
            harmony.Patch(execute,
                prefix: new HarmonyMethod(typeof(CaptureLog), nameof(CommandFramePrefix)),
                finalizer: new HarmonyMethod(typeof(CaptureLog), nameof(CommandFinalizer)));
        }
        catch (Exception e)
        {
            logger.Warning("[auditmanager] Could not patch commands: {0}", e.Message);
        }
    }

    public static void CommandFramePrefix(IServerPlayer player, out bool __state)
    {
        __state = false;
        if (instance is not { } self || !self.config.CaptureVanillaAudit || player?.PlayerUID == null) return;
        try { __state = InteractionFrame.Begin(self.log, null, player.PlayerUID); }
        catch { /* never break the command */ }
    }

    public static void CommandFinalizer(bool __state)
    {
        if (__state) InteractionFrame.End();
    }

    /// <summary>A chat message (or command) a player sent, while the server handles it.</summary>
    /// <param name="GroupId">The channel it was sent in, null for a command: what it says may go to another one.</param>
    internal sealed record Speaker(string Uid, string Name, int? GroupId);

    /// <summary>Who sent the message being handled on this thread. Whatever is written to the chat log meanwhile is theirs.</summary>
    [ThreadStatic] internal static Speaker? Speaking;

    /// <summary>
    /// Notes who is speaking while their message is handled. Chat mods (The Basics' proximity chat) write lines of their
    /// own to the chat log, with a nickname and without the account, so the line alone doesn't tell whose it is.
    /// </summary>
    public void PatchChat(Harmony harmony)
    {
        try
        {
            var handle = AccessTools.Method(AccessTools.TypeByName("Vintagestory.Server.ServerMain"), "HandleChatMessage",
                new[] { typeof(IServerPlayer), typeof(int), typeof(string) });
            if (handle == null)
            {
                logger.Warning("[auditmanager] ServerMain.HandleChatMessage not found; messages of chat mods will show without their player.");
                return;
            }
            harmony.Patch(handle,
                prefix: new HarmonyMethod(typeof(CaptureLog), nameof(ChatPrefix)),
                finalizer: new HarmonyMethod(typeof(CaptureLog), nameof(ChatFinalizer)));
        }
        catch (Exception e)
        {
            logger.Warning("[auditmanager] Could not patch chat: {0}", e.Message);
        }
    }

    public static void ChatPrefix(IServerPlayer player, int groupid, string message, out Speaker? __state)
    {
        __state = Speaking;
        Speaking = player?.PlayerUID is { } uid ? new Speaker(uid, player.PlayerName, message?.StartsWith('/') == true ? null : groupid) : null;
    }

    public static void ChatFinalizer(Speaker? __state) => Speaking = __state;

    private AuditRecord ParseChat(string message)
    {
        var rec = AuditRecord.Create(AuditActions.Chat);
        var chat = ChatRegex.Match(message);
        var speaker = Speaking;
        // Not the game's own line for the message being handled: a chat mod's, whatever it looks like (what a player
        // typed can look like the game's line for someone else)
        if (speaker != null && !(chat.Success && chat.Groups[2].Value == speaker.Name
            && chat.Groups[1].Value == speaker.GroupId?.ToString(CultureInfo.InvariantCulture)))
        {
            if (speaker.GroupId is { } group) rec.WithTarget("group " + group.ToString(CultureInfo.InvariantCulture));
            // Without the colours and bold of the nickname, so it reads and is found as it was said (a typed "<" is escaped)
            return rec.By(speaker.Uid, speaker.Name).WithText(MarkupRegex.Replace(message, ""));
        }
        if (!chat.Success) return rec.WithText(message);
        string name = chat.Groups[2].Value;
        return rec.By(knownPlayers.TryGetValue(name, out var uid) ? uid : null, name)
            .WithTarget("group " + chat.Groups[1].Value)
            .WithText(chat.Groups[3].Value);
    }

    private void OnEntryAdded(EnumLogType type, string format, object[] args)
    {
        try
        {
            if (type == EnumLogType.Audit ? !config.CaptureVanillaAudit
                : type == EnumLogType.Chat ? !config.CaptureChat
                : type == EnumLogType.Build ? !config.CaptureVanillaBuildLog
                : true) return;

            string message = Format(format, args);
            var record = Parse(type, message);
            // Lines logged during a player's action are merged with its other rows (InteractionFrame)
            if (record != null) log.Record(InteractionFrame.FromLine(record, World));
        }
        catch (Exception)
        {
            // Never let auditing break the caller's log call (and never log from here: that would recurse)
        }
    }

    internal AuditRecord? Parse(EnumLogType type, string message)
    {
        if (type == EnumLogType.Chat) return ParseChat(message);

        string action = AuditActions.VanillaAudit;
        string body = message;
        string? modId = null;

        var mod = ModPrefixRegex.Match(message);
        if (mod.Success)
        {
            modId = mod.Groups[1].Value.ToLowerInvariant();
            // Our own lines (e.g. admin gives) are already recorded in structured form
            if (modId == ownModId) return null;
            // A Written Word action its capture records as a row (only while its patched method runs, on this thread)
            if (modId == CaptureWrittenWord.ModId && CaptureWrittenWord.Suppressing) return null;
            // InventoryManager's, each only once its row is recorded
            if (modId == CaptureInventoryManager.ModId && CaptureInventoryManager.Suppressing) return null;
            body = message.Substring(mod.Length);
            action = AuditActions.ModAudit;
        }

        if (HelveFinishing && body.StartsWith(" Took ", StringComparison.Ordinal)) return null;

        // Dead's lines, most without its "[dead]" prefix: the same
        if (CaptureDead.Suppresses(body)) return null;
        // Downed's, none with a prefix: each only once its row is recorded
        if (CaptureDowned.Suppresses(body)) return null;

        foreach (string skip in config.SkipVanillaLinesContaining)
        {
            if (skip.Length > 0 && body.Contains(skip, StringComparison.Ordinal)) return null;
        }

        var record = AuditRecord.Create(action).WithText(message);
        if (modId != null) record.WithTarget(modId);
        if (type == EnumLogType.Build) record.WithData("log", "build");

        if (body.StartsWith(CommandPrefix, StringComparison.Ordinal))
        {
            // "Handling command for {player} /{cmd} {args}"
            string rest = body.Substring(CommandPrefix.Length);
            int slash = rest.IndexOf(" /", StringComparison.Ordinal);
            if (slash > 0)
            {
                string name = rest.Substring(0, slash);
                record.Action = AuditActions.Command;
                record.By(knownPlayers.TryGetValue(name, out var cuid) ? cuid : null, name).WithText(rest.Substring(slash + 1).TrimEnd());
                return record;
            }
        }

        if (modId != null || type != EnumLogType.Audit || !Classify(record, body)) AttributeActor(record, body);
        if (modId == null && CoveredByCapture(type, body, record)) return null;

        var pos = PositionRegex.Match(body);
        if (pos.Success)
        {
            record.At(Floor(pos.Groups[1].Value), Floor(pos.Groups[2].Value), Floor(pos.Groups[3].Value),
                pos.Groups[4].Success ? int.Parse(pos.Groups[4].Value, CultureInfo.InvariantCulture) : 0);
        }
        else if (EntityPosRegex.Match(body) is { Success: true } epos)
        {
            record.At(Floor(epos.Groups[1].Value), Floor(epos.Groups[2].Value), Floor(epos.Groups[3].Value),
                epos.Groups[4].Success ? int.Parse(epos.Groups[4].Value, CultureInfo.InvariantCulture) : 0);
        }

        return record;
    }

    private static int Floor(string number)
        => (int)Math.Floor(double.Parse(number.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture));

    /// <summary>Gives a vanilla line that is an action of its own (bans, game modes, trades...) its action, actor and target.</summary>
    private bool Classify(AuditRecord record, string body)
    {
        foreach (var rule in Rules)
        {
            var m = rule.Regex.Match(body);
            if (!m.Success) continue;
            record.Action = rule.Action;
            string actor = PlayerName(m.Groups["actor"].Value);
            record.By(knownPlayers.TryGetValue(actor, out var uid) ? uid : null, actor);
            if (m.Groups["target"].Success) record.WithTarget(PlayerName(m.Groups["target"].Value));
            return true;
        }
        var change = TranslatedLines.Current.Config.Match(body);
        if (!change.Success) return false;
        record.Action = AuditActions.AdminConfig;
        string admin = PlayerName(change.Groups["actor"].Value);
        record.By(knownPlayers.TryGetValue(admin, out var adminUid) ? adminUid : null, admin);
        return true;
    }

    /// <summary>
    /// A command's caller name: vanilla's <c>Caller.GetName()</c> says "Player {name}" (game mode, privileges, config),
    /// so a player called "Player Bob" is only kept as is when that whole name is known.
    /// </summary>
    private string PlayerName(string name)
    {
        const string prefix = "Player ";
        if (!name.StartsWith(prefix, StringComparison.Ordinal) || knownPlayers.ContainsKey(name)) return name;
        string bare = name.Substring(prefix.Length);
        return bare.Length > 0 ? bare : name;
    }

    /// <summary>
    /// True for vanilla's line of an action that a structured capture records with more detail, while that capture is
    /// on, so the action shows once. With the capture off the line is kept, as it is then the only record.
    /// </summary>
    private bool CoveredByCapture(EnumLogType type, string body, AuditRecord record)
    {
        // The build log's place and remove lines: the "Placed block" and "Broke block" rows (chisel lines stay)
        if (type == EnumLogType.Build) return config.CaptureBlocks && BuildPlaceBreakRegex.IsMatch(body);
        // "{0} joined." (the "Left" row takes in the disconnect lines, with the kick reason: see InteractionFrame)
        if (config.CaptureSessions && (JoinRegex.IsMatch(body) || AfkKickRegex.IsMatch(body))) return true;
        // A container on a mount opened: the "Opened container" row. Closing one is no action (a chest's isn't either).
        if (config.CaptureInventory && AttachedOpenRecorded && HeldBagRegex.IsMatch(body)) return true;
        // "{0} died. Death message: {1}": the death row
        if (config.CaptureDeaths && TranslatedLines.Current.Death.IsMatch(body)) return true;
        // " broke container {1} at {2} dropped: ...", without a name: the explosion's row for the container lists its contents
        if (CaptureExplosions.Running && body.Contains("broke container ", StringComparison.Ordinal)) return true;
        // "{0} killed {1}, with item (if any): {2}": the victim's death row and the killer's kill row both name it
        bool pvpCovered = config.CaptureDeaths || config.CaptureEntityKills;
        if (pvpCovered && TranslatedLines.Current.PvpKill.IsMatch(body)) return true;
        // The player on player damage line: the attacker's "Damaged player" or kill row
        if (config.CaptureEntityDamage && PvpDamageRegex.IsMatch(body)) return true;
        // "Player {0} killed {1} at {2}"
        var kill = KillRegex.Match(body);
        if (kill.Success && (kill.Groups["code"].Value == "game:player" ? pvpCovered : config.CaptureEntityKills)) return true;
        if (config.CaptureBlocks)
        {
            // "{0} placed a chute at {1}": the place event records it
            if (ChuteRegex.IsMatch(body)) return true;
            // "{0} broke container {1} at {2} dropped: ...": the break row lists the contents. Without a player
            // (an explosion, a mod) nothing else records it.
            if (record.ActorName is { Length: > 0 } name && body.StartsWith(name + " broke container ", StringComparison.Ordinal)
                && BrokeContainerRegex.IsMatch(body)) return true;
        }
        return false;
    }

    /// <summary>
    /// Finds who the line is about: the longest known player name the line starts with (most vanilla lines start with
    /// the actor), else the first known player name anywhere in it ("Teleporting player {0}", "Kicking player {0}").
    /// </summary>
    private void AttributeActor(AuditRecord record, string body)
    {
        // Some vanilla lines (boats and armor stands picked up, berries picked) name a player by their nametag, not their
        // account: a line of the action running now that starts with it is that player's
        if (InteractionFrame.CurrentPlayer() is { } acting && MatchesNameAt(body, acting.ShownName, 0))
        {
            record.By(acting.Player);
            return;
        }
        string? bestName = null;
        foreach (var name in knownPlayers.Keys)
        {
            if (name.Length > (bestName?.Length ?? 0) && MatchesNameAt(body, name, 0)) bestName = name;
            // "Player {0} killed ..." / "Client {0} disconnected."
            else if (name.Length > (bestName?.Length ?? 0) && (MatchesNameAt(body, name, "Player ".Length) && body.StartsWith("Player ", StringComparison.Ordinal)
                || MatchesNameAt(body, name, "Client ".Length) && body.StartsWith("Client ", StringComparison.Ordinal))) bestName = name;
        }
        if (bestName != null)
        {
            record.By(knownPlayers[bestName], bestName);
            return;
        }
        foreach (string word in body.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            string token = word.Trim(NameTrim);
            // Very short names would match ordinary words
            if (token.Length >= 3 && knownPlayers.TryGetValue(token, out var uid))
            {
                record.By(uid, token);
                return;
            }
        }
    }

    private static bool MatchesNameAt(string text, string name, int at)
    {
        if (text.Length < at + name.Length || string.CompareOrdinal(text, at, name, 0, name.Length) != 0) return false;
        if (text.Length == at + name.Length) return true;
        char next = text[at + name.Length];
        return next == ' ' || next == '.' || next == ',' || next == ':' || next == '\'';
    }

    internal static string Format(string format, object[]? args)
    {
        if (args == null || args.Length == 0) return format;
        try
        {
            return string.Format(CultureInfo.InvariantCulture, format, args);
        }
        catch (FormatException)
        {
            return format + " [" + string.Join(", ", args) + "]";
        }
    }

    public void Dispose()
    {
        if (instance == this) instance = null;
        logger.EntryAdded -= OnEntryAdded;
    }
}
