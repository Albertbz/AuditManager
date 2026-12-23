using Vintagestory.API.Common;
using Vintagestory.API.MathTools;

namespace AuditManager;

/// <summary>
/// Blocks larger than one block (a trunk, a door, many mods' cupboards and racks) fill the rest of their space with
/// filler blocks ("game:multiblock-...") that pass everything on to the block itself. A click or break of a filler is
/// one of the block it belongs to: that has the items, and is where the rows about it are.
/// </summary>
internal static class LargeBlocks
{
    /// <summary>Where the block that <paramref name="pos"/> is a part of really stands: the position itself for a normal block.</summary>
    public static BlockPos MainPos(IWorldAccessor world, BlockPos pos)
    {
        var ba = world.BlockAccessor;
        var main = ba.GetBlock(pos).GetInterface<IMultiblockOffset>(world, pos)?.GetControlBlockPos(pos);
        // (a filler left behind by a block that is gone stands for itself)
        return main == null || main.Equals(pos) || ba.GetBlock(main) is not { Id: not 0 } ? pos : main;
    }

    public static BlockPos PosOf(AuditRecord r) => new(r.X, r.Y, r.Z, r.Dimension);
}
