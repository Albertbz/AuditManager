using System.Collections.Generic;
using ProtoBuf;

namespace AuditManager;

// ProtoMember numbers are the wire format: never change or reuse them.

/// <summary>Client -> server: the hotkey was pressed, please send <see cref="OpenBrowserPacket"/>.</summary>
[ProtoContract]
public sealed class OpenBrowserRequest
{
    [ProtoMember(1)] public bool Unused { get; set; }
}

/// <summary>Server -> client: open the browser (sent in reply to /audit).</summary>
[ProtoContract]
public sealed class OpenBrowserPacket
{
    [ProtoMember(1)] public List<ActionInfoDto> Actions { get; set; } = new();
    [ProtoMember(2)] public int PageSize { get; set; }
}

[ProtoContract]
public sealed class ActionInfoDto
{
    [ProtoMember(1)] public string Code { get; set; } = "";
    [ProtoMember(2)] public int Category { get; set; }
    [ProtoMember(3)] public string? LangKey { get; set; }
    /// <summary>The server config setting that is off, so this action is not being recorded. Null when it is.</summary>
    [ProtoMember(4)] public string? DisabledBy { get; set; }
    /// <summary>The supported mod whose section the action is listed in. Null lists it under its category.</summary>
    [ProtoMember(5)] public string? ModName { get; set; }
}

/// <summary>Client -> server: one page of results. All filters are optional and combined with AND.</summary>
[ProtoContract]
public sealed class AuditQueryRequest
{
    [ProtoMember(1)] public int Serial { get; set; }
    /// <summary>Substring of the actor's name (case-insensitive).</summary>
    [ProtoMember(2)] public string? Player { get; set; }
    /// <summary>Exact action codes. Empty means all.</summary>
    [ProtoMember(3)] public List<string> Actions { get; set; } = new();
    /// <summary>Unix ms, inclusive. 0 = unbounded.</summary>
    [ProtoMember(4)] public long FromMs { get; set; }
    /// <summary>Unix ms, inclusive. 0 = unbounded. Below FromMs matches nothing.</summary>
    [ProtoMember(5)] public long ToMs { get; set; }
    [ProtoMember(6)] public bool HasArea { get; set; }
    [ProtoMember(7)] public int Dimension { get; set; }
    [ProtoMember(8)] public int MinX { get; set; }
    [ProtoMember(9)] public int MinY { get; set; }
    [ProtoMember(10)] public int MinZ { get; set; }
    [ProtoMember(11)] public int MaxX { get; set; }
    [ProtoMember(12)] public int MaxY { get; set; }
    [ProtoMember(13)] public int MaxZ { get; set; }
    /// <summary>Substring of the text or target.</summary>
    [ProtoMember(14)] public string? Text { get; set; }
    /// <summary>Substring of a stack's collectible code, e.g. "ingot-gold".</summary>
    [ProtoMember(15)] public string? ItemCode { get; set; }
    /// <summary>Keyset cursor: only entries with an id below this. 0 = newest first page (ids are never 0; imported ones can be negative).</summary>
    [ProtoMember(16)] public long BeforeId { get; set; }
    [ProtoMember(17)] public int Limit { get; set; }
    /// <summary>
    /// Trims the area to a ball: blocks in Dimension whose straight-line distance from (CenterX, CenterY, CenterZ) is at
    /// most SphereRadius. Meant to be sent with the box of HasArea too, which lets the database narrow the scan first.
    /// </summary>
    [ProtoMember(18)] public bool HasSphere { get; set; }
    [ProtoMember(19)] public int CenterX { get; set; }
    [ProtoMember(20)] public int CenterY { get; set; }
    [ProtoMember(21)] public int CenterZ { get; set; }
    [ProtoMember(22)] public int SphereRadius { get; set; }
    /// <summary>Exact stack codes, e.g. "game:ingot-gold". An entry matches when one of its stacks has any of these
    /// codes, or a code containing any of <see cref="ItemPatterns"/> (or <see cref="ItemCode"/>).</summary>
    [ProtoMember(23)] public List<string> ItemCodes { get; set; } = new();
    /// <summary>Substrings of a stack's code (case-insensitive), each matching every code that contains it.</summary>
    [ProtoMember(24)] public List<string> ItemPatterns { get; set; } = new();

    /// <summary>
    /// Follow (see <see cref="FollowModes"/>). Trail and Similar start from the stack
    /// (<see cref="FollowEntryId"/>, <see cref="FollowStackIndex"/>), Entity follows <see cref="FollowEntityId"/>.
    /// Similar and Entity combine with the other filters and page as usual; Trail ignores the other filters and
    /// answers in one response, newest first.
    /// </summary>
    [ProtoMember(25)] public int FollowMode { get; set; }
    [ProtoMember(26)] public long FollowEntryId { get; set; }
    [ProtoMember(27)] public int FollowStackIndex { get; set; }
    [ProtoMember(28)] public long FollowEntityId { get; set; }

    /// <summary>
    /// Keyset cursor the other way: the page of entries just above this id (the oldest of the newer ones), still sent newest
    /// first. Lets the browser load back rows it dropped from its top. Ignored when <see cref="BeforeId"/> is set.
    /// </summary>
    [ProtoMember(29)] public long AfterId { get; set; }

    /// <summary>
    /// For a Trail: the ways chosen at its forks, five numbers each: the hop's entry id and stack index, 1 to go on
    /// to newer rows (0 back to older ones), and the entry id and stack index to go to (see <see cref="AuditTrail.Choice"/>).
    /// </summary>
    [ProtoMember(30)] public List<long> TrailChoices { get; set; } = new();

    /// <summary>For Entity, when <see cref="FollowEntityId"/> is a player's lasting id: their uid. Their own deaths and the damage they took are listed too.</summary>
    [ProtoMember(31)] public string? FollowPlayerUid { get; set; }

    /// <summary>The most exact codes and patterns one query uses; the rest are ignored.</summary>
    public const int MaxItemCodes = 500;
    public const int MaxItemPatterns = 10;
}

/// <summary>Client -> server: which item codes appear in the log, from index <see cref="Known"/> of the server's list on.</summary>
[ProtoContract]
public sealed class LoggedItemCodesRequest
{
    /// <summary>How many codes the client already has. The server's list only grows, so these are its first codes.</summary>
    [ProtoMember(1)] public int Known { get; set; }
}

/// <summary>Server -> client: the logged item codes the client didn't have yet.</summary>
[ProtoContract]
public sealed class LoggedItemCodesPacket
{
    /// <summary>The index of the first code sent in the server's list (the request's Known, or 0 if the list was rebuilt).</summary>
    [ProtoMember(1)] public int From { get; set; }
    [ProtoMember(2)] public List<string> Codes { get; set; } = new();
}

[ProtoContract]
public sealed class AuditQueryResponse
{
    [ProtoMember(1)] public int Serial { get; set; }
    [ProtoMember(2)] public List<AuditEntryDto> Entries { get; set; } = new();
    /// <summary>Cursor for the next page, 0 when there are no more.</summary>
    [ProtoMember(3)] public long NextBeforeId { get; set; }
    [ProtoMember(4)] public string? Error { get; set; }
    /// <summary>True when this answers a request with BeforeId set (append instead of replace).</summary>
    [ProtoMember(5)] public bool IsContinuation { get; set; }
    /// <summary>A trail: the entries are newest first, each with <see cref="AuditEntryDto.TrailStack"/> set.</summary>
    [ProtoMember(6)] public bool IsTrail { get; set; }
    /// <summary>A trail that stopped at the hop limit at its newest (or oldest) end, so it may go on.</summary>
    [ProtoMember(7)] public bool TrailCutNewest { get; set; }
    [ProtoMember(8)] public bool TrailCutOldest { get; set; }
    /// <summary>A Follow answer while older rows are still being prepared for Follow: it may be missing some of them.</summary>
    [ProtoMember(9)] public bool FollowIncomplete { get; set; }
    /// <summary>True when this answers a request with <see cref="AuditQueryRequest.AfterId"/> set (prepend instead of replace).</summary>
    [ProtoMember(10)] public bool IsNewer { get; set; }
    /// <summary>For <see cref="IsNewer"/>: the cursor for the page above this one, 0 when this page reaches the newest entry.</summary>
    [ProtoMember(11)] public long NextAfterId { get; set; }
}

/// <summary>Values of <see cref="AuditQueryRequest.FollowMode"/>.</summary>
public static class FollowModes
{
    public const int None = 0;
    /// <summary>The stack's hops: from holder to holder (player, container, ground, block, trader), both ways.</summary>
    public const int Trail = 1;
    /// <summary>Every entry with a stack of the same fingerprint.</summary>
    public const int Similar = 2;
    public const int Entity = 3;
}

[ProtoContract]
public sealed class AuditEntryDto
{
    [ProtoMember(1)] public long Id { get; set; }
    [ProtoMember(2)] public long TimestampMs { get; set; }
    [ProtoMember(3)] public string Action { get; set; } = "";
    [ProtoMember(4)] public string? ActorUid { get; set; }
    [ProtoMember(5)] public string? ActorName { get; set; }
    [ProtoMember(6)] public bool HasPosition { get; set; }
    [ProtoMember(7)] public int Dimension { get; set; }
    [ProtoMember(8)] public int X { get; set; }
    [ProtoMember(9)] public int Y { get; set; }
    [ProtoMember(10)] public int Z { get; set; }
    [ProtoMember(11)] public string? Target { get; set; }
    [ProtoMember(12)] public int Quantity { get; set; }
    [ProtoMember(13)] public string? Text { get; set; }
    /// <summary>JSON object of the record's extra data.</summary>
    [ProtoMember(14)] public string? DataJson { get; set; }
    [ProtoMember(15)] public List<AuditStackDto> Stacks { get; set; } = new();
    /// <summary>In a trail (<see cref="AuditQueryResponse.IsTrail"/>): the <see cref="AuditStackDto.Index"/> of the followed stack.</summary>
    [ProtoMember(16)] public int TrailStack { get; set; }
    /// <summary>In a trail: the hop into this entry had another candidate close by, so it may be another, identical item.</summary>
    [ProtoMember(17)] public bool Uncertain { get; set; }
    /// <summary>
    /// In a trail: not a hop but another way the trail could have gone at a fork, listed next to the hop it forks from
    /// (<see cref="BranchFromId"/>, <see cref="BranchFromStack"/>), on to newer rows (<see cref="BranchForward"/>) or back.
    /// </summary>
    [ProtoMember(18)] public bool TrailBranch { get; set; }
    [ProtoMember(19)] public long BranchFromId { get; set; }
    [ProtoMember(20)] public int BranchFromStack { get; set; }
    [ProtoMember(21)] public bool BranchForward { get; set; }
    /// <summary>In a trail: the hop into this entry made a new item out of the one followed (cooked, ground, smithed...).</summary>
    [ProtoMember(22)] public bool TrailMade { get; set; }
}

[ProtoContract]
public sealed class AuditStackDto
{
    /// <summary>Index within the entry, used to ask the server for this exact stack.</summary>
    [ProtoMember(1)] public int Index { get; set; }
    [ProtoMember(2)] public int Role { get; set; }
    [ProtoMember(3)] public int Class { get; set; }
    [ProtoMember(4)] public string Code { get; set; } = "";
    [ProtoMember(5)] public int Quantity { get; set; }
    [ProtoMember(6)] public byte[] Bytes { get; set; } = System.Array.Empty<byte>();
}

/// <summary>Client -> server: give me a copy of this logged stack. The server reads the stack from its own database.</summary>
[ProtoContract]
public sealed class GiveStackRequest
{
    [ProtoMember(1)] public long EntryId { get; set; }
    [ProtoMember(2)] public int StackIndex { get; set; }
    /// <summary>0 = the logged quantity.</summary>
    [ProtoMember(3)] public int Quantity { get; set; }
    /// <summary>When set, give the stack stored at this path inside the logged stack (backpack contents...).</summary>
    [ProtoMember(4)] public string? ContentPath { get; set; }
}

[ProtoContract]
public sealed class GiveStackResult
{
    [ProtoMember(1)] public bool Success { get; set; }
    [ProtoMember(2)] public string Message { get; set; } = "";
}

/// <summary>Client -> server: teleport me to this logged position (absolute coordinates).</summary>
[ProtoContract]
public sealed class TeleportRequest
{
    [ProtoMember(1)] public int X { get; set; }
    [ProtoMember(2)] public int Y { get; set; }
    [ProtoMember(3)] public int Z { get; set; }
    [ProtoMember(4)] public int Dimension { get; set; }
}
