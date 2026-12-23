using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;

namespace AuditManager;

/// <summary>
/// Purchases at the stalls of the Vinconomy mod (when it is installed), which keeps its own sales ledger but logs nothing.
/// A purchase is a "Traded" row of the buyer at the stall: what they got (Bought; Contents when it fell on the ground) and
/// what they paid with, coupons included (Sold).
/// <list type="bullet">
/// <item>The payment mostly goes to the shop's register, another block: its position is on the row
/// (<see cref="AuditActions.PaidTo"/>), as is that of a register a teller's goods came out of
/// (<see cref="AuditActions.StockFrom"/>). Without these it is the stall itself.</item>
/// <item>A payment that went nowhere (an admin shop without a register, or one set to discard it) is used up (Consumed).
/// So is an empty bowl or bucket that was filled: it became the one bought.</item>
/// </list>
/// <para>
/// Every purchase, from the stall's dialog (a network packet) or by right-click, at any kind of stall, goes through one
/// method, and its goods and payment through another once the checks passed: a refused purchase never gets there.
/// Vinconomy's types are never referenced at compile time: its methods are found by name and patched.
/// </para>
/// </summary>
internal sealed class CaptureVinconomy : IDisposable
{
    public const string ModId = "vinconomy";

    internal static CaptureVinconomy? Instance;

    private readonly ICoreServerAPI sapi;
    private readonly IAuditLog log;
    private readonly AuditConfig config;
    private readonly CaptureBlocks blocks;

    /// <summary>A slot as it was before, with how much was in it.</summary>
    private readonly record struct Was(ItemSlot Slot, ItemStack? Stack, int Size)
    {
        public int Lost => Size - Slot.StackSize;
    }

    /// <summary>Goods on their way to the buyer: the game takes what it hands over off <paramref name="Moving"/>.</summary>
    private readonly record struct Goods(ItemStack Moving, ItemStack Copy);

    /// <summary>Where a payment goes: the slots, and how much was in them before.</summary>
    private sealed record Till(ItemSlot[] Slots, BlockPos? Pos, int Before)
    {
        public int Arrived => Math.Max(0, Total(Slots) - Before);
    }

    /// <summary>A purchase running on this thread.</summary>
    private sealed class Purchase
    {
        public Purchase? Outer;
        public BlockPos Pos = null!;
        public List<Was> Stock = new(), Vessels = new();
        /// <summary>Set once goods and payment changed hands.</summary>
        public bool Done;
        public BlockPos? StockFrom;
        public List<Goods> Goods = new();
        public List<ItemStack> Payment = new(), Coupons = new(), Filled = new();
        public Till? PaymentTill, CouponTill;
    }

    [ThreadStatic] private static Purchase? running;

    public static bool Present(ICoreAPI api) => api.ModLoader.IsModEnabled(ModId);

    public CaptureVinconomy(ICoreServerAPI sapi, IAuditLog log, AuditConfig config, CaptureBlocks blocks, Harmony harmony)
    {
        this.sapi = sapi;
        this.log = log;
        this.config = config;
        this.blocks = blocks;
        Instance = this;

        Type? core = AccessTools.TypeByName("Commercially.Vinconomy.ModSystems.VinconomyCoreSystem");
        var purchase = Method(core, "TryPurchaseItem");
        var handOver = Method(core, "ProcessTrade");
        if (purchase == null || handOver == null)
        {
            sapi.Logger.Warning("[auditmanager] Vinconomy is installed but its methods for purchases were not found (another Vinconomy version?); purchases at stalls won't be recorded.");
            return;
        }
        try
        {
            harmony.Patch(handOver, prefix: new HarmonyMethod(typeof(CaptureVinconomy), nameof(HandOverPrefix)) { priority = Priority.First });
            harmony.Patch(purchase, prefix: new HarmonyMethod(typeof(CaptureVinconomy), nameof(PurchasePrefix)) { priority = Priority.First },
                finalizer: new HarmonyMethod(typeof(CaptureVinconomy), nameof(PurchaseFinalizer)));
            sapi.Logger.Debug("[auditmanager] Recording Vinconomy natively.");
        }
        catch (Exception e)
        {
            sapi.Logger.Warning("[auditmanager] Could not patch Vinconomy; purchases at stalls won't be recorded: {0}", e.Message);
        }
    }

    private static MethodInfo? Method(Type? type, string name)
        => type == null ? null : AccessTools.GetDeclaredMethods(type).FirstOrDefault(m => m.Name == name && m.GetParameters().Length == 1);

    /// <summary>A field or property of one of Vinconomy's objects.</summary>
    private static object? Get(object? of, string name)
    {
        if (of == null) return null;
        var type = of.GetType();
        return type.GetProperty(name, AccessTools.all) is { } p ? p.GetValue(of) : type.GetField(name, AccessTools.all)?.GetValue(of);
    }

    private static object? Call(object? of, string name, params object?[] args)
        => of?.GetType().GetMethods(AccessTools.all).FirstOrDefault(m => m.Name == name && m.GetParameters().Length == args.Length)?.Invoke(of, args);

    private static int Total(IEnumerable<ItemSlot> slots) => slots.Sum(s => s?.StackSize ?? 0);

    private static List<Was> Snapshot(object? slots, bool copies)
        => slots is IEnumerable list ? list.OfType<ItemSlot>().Select(s => new Was(s, copies ? s.Itemstack?.Clone() : null, s.StackSize)).ToList() : new();

    /// <summary>The stacks of one of Vinconomy's lists of stacks.</summary>
    private static List<ItemStack> StacksOf(object? aggregated)
        => Get(aggregated, "Slots") is IEnumerable list ? list.OfType<ItemStack>().Where(s => s.StackSize > 0).ToList() : new();

    private static List<ItemStack> CopiesOf(object? aggregated) => StacksOf(aggregated).Select(s => s.Clone()).ToList();

    /// <summary>The currency or coupon slots a purchase pays into, null when it has none.</summary>
    private static Till? TillOf(object? stallSlot, object request, string getter, string slots)
        => Get(Call(stallSlot, getter, request), slots) is ItemSlot[] { Length: > 0 } into
            ? new Till(into, into[0].Inventory?.Pos?.Copy(), Total(into)) : null;

    public static void PurchasePrefix(object __0, out bool __state)
    {
        __state = false;
        if (Instance is not { } self || !self.config.CaptureVinconomy) return;
        try
        {
            if (Get(__0, "SellingEntity") is not BlockEntityBehavior { Blockentity.Pos: { } pos }) return;
            running = new Purchase
            {
                Outer = running,
                Pos = pos.Copy(),
                Stock = Snapshot(Call(Get(__0, "StallSlot"), "GetStockSlots"), copies: false),
                Vessels = Snapshot(Get(__0, "ContainerSourceSlots"), copies: true),
            };
            __state = true;
        }
        catch (Exception e) { self.sapi.Logger.Debug("[auditmanager] Vinconomy purchase snapshot failed: {0}", e.Message); }
    }

    /// <summary>The goods are out of the stall and the payment out of the buyer's inventory, but neither has gone anywhere yet.</summary>
    public static void HandOverPrefix(object __0)
    {
        if (running is not { } p || Instance is not { } self) return;
        try
        {
            object? request = Get(__0, "Request"), stallSlot = Get(request, "StallSlot");
            if (request == null) return;
            var sources = p.Stock.Where(s => s.Lost > 0).Select(s => s.Slot.Inventory?.Pos).ToList();
            // A stall that also falls back on its register is the source when it gave any of it
            if (sources.Count > 0 && !sources.Any(s => s == null || s.Equals(p.Pos))) p.StockFrom = sources[0]!.Copy();
            p.Goods = StacksOf(Get(__0, "ProductStacks")).Select(s => new Goods(s, s.Clone())).ToList();
            p.Payment = CopiesOf(Get(__0, "CurrencyStacks"));
            p.Coupons = CopiesOf(Get(__0, "CouponStacks"));
            foreach (var v in p.Vessels)
            {
                if (v.Stack == null || v.Lost <= 0) continue;
                v.Stack.StackSize = v.Lost;
                p.Filled.Add(v.Stack);
            }
            p.PaymentTill = TillOf(stallSlot, request, "GetCurrencySink", "CurrencySlots");
            p.CouponTill = TillOf(stallSlot, request, "GetCouponSink", "CouponSlots");
            p.Done = true;
        }
        catch (Exception e) { self.sapi.Logger.Debug("[auditmanager] Vinconomy purchase capture failed: {0}", e.Message); }
    }

    // A finalizer: Vinconomy can fail after everything changed hands (a stall without a register has nowhere to put coupons)
    public static void PurchaseFinalizer(object __0, bool __state)
    {
        if (!__state || running is not { } p) return;
        running = p.Outer;
        if (!p.Done || Instance is not { } self) return;
        try { self.Record(p, __0); }
        catch (Exception e) { self.sapi.Logger.Debug("[auditmanager] Vinconomy purchase record failed: {0}", e.Message); }
    }

    private void Record(Purchase p, object request)
    {
        var buyer = Get(request, "Customer") as IPlayer;
        object? stall = Get(request, "SellingEntity");
        var row = AuditRecord.Create(AuditActions.Trade).By(buyer).At(p.Pos)
            .WithTarget(sapi.World.BlockAccessor.GetBlock(p.Pos).Code?.ToString())
            .Stack(AuditStackRole.Container, blocks.BlockStack(p.Pos), 1);

        var moved = new List<(AuditStackRole Role, ItemStack Stack, int Count)>();
        foreach (var g in p.Goods)
        {
            // What the buyer had no room for is what is left of it, and lies on the ground
            int fell = Math.Clamp(g.Moving.StackSize, 0, g.Copy.StackSize);
            Add(moved, AuditStackRole.Bought, g.Copy, g.Copy.StackSize - fell);
            Add(moved, AuditStackRole.Contents, g.Copy, fell);
        }
        Pay(moved, p.Payment, p.PaymentTill?.Arrived ?? 0);
        // Coupons that went to another block than the money: the row only says where the money went
        bool sameTill = p.CouponTill != null && (p.PaymentTill == null || Equals(p.CouponTill.Pos, p.PaymentTill.Pos));
        Pay(moved, p.Coupons, sameTill ? p.CouponTill!.Arrived : 0);
        foreach (var vessel in p.Filled) Add(moved, AuditStackRole.Consumed, vessel, vessel.StackSize);
        foreach (var (role, stack, count) in moved) row.Stack(role, stack, count);

        if (Get(stall, "OwnerUID") is string uid && uid != buyer?.PlayerUID) row.WithData("owner", Get(stall, "OwnerName") as string ?? uid);
        if (Get(request, "IsAdminShop") is true) row.WithData(AuditActions.AdminShop, "true");
        else if (p.StockFrom != null) row.WithData(AuditActions.StockFrom, PosText(p.StockFrom));
        var paidTo = (p.PaymentTill ?? p.CouponTill)?.Pos;
        if (paidTo != null && !paidTo.Equals(p.Pos) && moved.Any(m => m.Role == AuditStackRole.Sold)) row.WithData(AuditActions.PaidTo, PosText(paidTo));
        log.Record(row.Qty(moved.Sum(m => m.Count)));
    }

    /// <summary>What was paid with: Sold as far as it arrived in the till, the rest is gone.</summary>
    private void Pay(List<(AuditStackRole, ItemStack, int)> moved, List<ItemStack> payment, int arrived)
    {
        foreach (var stack in payment)
        {
            int kept = Math.Min(arrived, stack.StackSize);
            arrived -= kept;
            Add(moved, AuditStackRole.Sold, stack, kept);
            Add(moved, AuditStackRole.Consumed, stack, stack.StackSize - kept);
        }
    }

    /// <summary>Adds the stack, counted with an identical one (the same goods come out of several slots).</summary>
    private void Add(List<(AuditStackRole Role, ItemStack Stack, int Count)> moved, AuditStackRole role, ItemStack stack, int count)
    {
        if (count <= 0) return;
        int same = moved.FindIndex(m => m.Role == role && m.Stack.Class == stack.Class && m.Stack.Id == stack.Id && m.Stack.Equals(sapi.World, stack));
        if (same < 0) moved.Add((role, stack, count));
        else moved[same] = (role, stack, moved[same].Count + count);
    }

    private static string PosText(BlockPos pos) => $"{pos.X},{pos.Y},{pos.Z},{pos.dimension}";

    public void Dispose()
    {
        running = null;
        if (ReferenceEquals(Instance, this)) Instance = null;
    }
}
