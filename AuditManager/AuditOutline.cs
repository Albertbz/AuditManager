using System;
using System.Collections.Generic;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.MathTools;
using Vintagestory.Client.NoObf;

namespace AuditManager;

/// <summary>
/// Outlines the audit browser draws in the world, for this player only (nothing is sent to the server): the ball a
/// location search covers, the places a followed item's trail went through joined by arrowed lines, and the block of
/// the row under the mouse. Drawn like vanilla's block outline, but in front
/// of everything, so they can be seen through the ground.
/// </summary>
public sealed class AuditOutline : IRenderer
{
    private const float AreaLineWidth = 1.6f;
    private const float BlockLineWidth = 2.4f;
    // Segments per great circle of the ball. Smooth enough at the largest radius.
    private const int BallSegments = 96;
    private static readonly Vec4f AreaColor = new(0.45f, 0.85f, 1f, 0.9f);
    private static readonly Vec4f BlockColor = new(1f, 0.85f, 0.25f, 1f);
    private static readonly Vec4f TrailColor = new(0.55f, 1f, 0.45f, 0.85f);
    private static readonly Vec4f TrailLineColor = new(0.55f, 1f, 0.45f, 0.7f);
    private static readonly Vec4f TrailMarkerColor = new(1f, 1f, 1f, 1f);
    private const float TrailLineWidth = 2f;
    // Blocks between two arrowheads on a leg of the trail, and the most one leg gets
    private const float ArrowSpacing = 4f;
    private const int MaxArrowsPerLeg = 48;
    private const float ArrowLength = 0.45f, ArrowWidth = 0.25f;
    // The marker that runs along the trail, oldest place to newest: blocks per second, and how long one run lasts at least and at most
    private const float MarkerSpeed = 10f, MarkerMinSeconds = 2f, MarkerMaxSeconds = 8f;
    private const float MarkerSize = 0.3f;

    private readonly ICoreClientAPI capi;
    // Draws the outline of a unit cube, from 0 to 1 on each axis
    private readonly WireframeCube cube;
    // Draws a unit sphere (radius 1, centred on the origin), scaled to the radius. WireframeCube only holds a mesh
    // and draws it with the wireframe shader, so it carries the sphere as well.
    private readonly WireframeCube ball;
    private readonly Matrixf mvMat = new();
    // Centre block and radius of the search area. Null centre when not shown.
    private BlockPos? areaCenter;
    private int areaRadius;
    // The blocks of the row under the mouse (a stacked row has one per place it spans)
    private IReadOnlyList<BlockPos> blocks = Array.Empty<BlockPos>();
    // The places a followed item's trail went through
    private IReadOnlyList<BlockPos> trail = Array.Empty<BlockPos>();
    // The lines between the trail's places, one mesh per dimension, its vertices relative to the origin block
    private readonly List<TrailPath> paths = new();
    private float markerTime;

    private sealed class TrailPath
    {
        public int Dimension;
        public BlockPos Origin = null!;
        public WireframeCube Mesh = null!;
        // The points the marker runs through, relative to the origin, and the distance along the path to each.
        // Two points at the same distance start a new run, with no line between them.
        public readonly List<Vec3f> Points = new();
        public readonly List<float> Distances = new();
    }

    public AuditOutline(ICoreClientAPI capi)
    {
        this.capi = capi;
        cube = WireframeCube.CreateUnitCube(capi, -1);
        ball = new WireframeCube { modelRef = capi.Render.UploadMesh(BuildBallMesh(BallSegments)) };
        capi.Event.RegisterRenderer(this, EnumRenderStage.AfterFinalComposition, "auditmanager-outline");
    }

    public double RenderOrder => 0.9;

    public int RenderRange => 1;

    /// <summary>Outlines the ball of the radius around the centre block. Null centre hides it. A radius of 0 outlines just the centre block.</summary>
    public void SetArea(BlockPos? center, int radius)
    {
        areaCenter = center;
        areaRadius = radius;
    }

    /// <summary>Outlines one block. Null hides it.</summary>
    public void SetBlock(BlockPos? pos) => blocks = pos != null ? new[] { pos } : Array.Empty<BlockPos>();

    /// <summary>Outlines each of these blocks (all the places of a stacked row). Null or empty hides them.</summary>
    public void SetBlocks(IReadOnlyList<BlockPos>? positions) => blocks = positions ?? Array.Empty<BlockPos>();

    /// <summary>
    /// Outlines every block a followed item went through, oldest first, and joins each to the next with a line whose
    /// arrowheads point the way the item went. Empty hides them.
    /// </summary>
    public void SetTrail(IReadOnlyList<BlockPos>? positions)
    {
        trail = positions ?? Array.Empty<BlockPos>();
        foreach (var path in paths) path.Mesh.Dispose();
        paths.Clear();
        markerTime = 0;

        // A leg that changes dimension has no line: its two ends aren't in the same world
        TrailPath? current = null;
        for (int i = 1; i < trail.Count; i++)
        {
            BlockPos a = trail[i - 1], b = trail[i];
            if (a.dimension != b.dimension) { current = null; continue; }
            if (current == null)
            {
                current = paths.Find(p => p.Dimension == a.dimension);
                if (current == null)
                {
                    current = new TrailPath { Dimension = a.dimension, Origin = a.Copy() };
                    paths.Add(current);
                }
                // A new run of the path in this dimension: the marker jumps to it
                current.Distances.Add(current.Points.Count == 0 ? 0 : current.Distances[^1]);
                current.Points.Add(Centre(a, current.Origin));
            }
            var end = Centre(b, current.Origin);
            current.Distances.Add(current.Distances[^1] + current.Points[^1].DistanceTo(end));
            current.Points.Add(end);
        }

        foreach (var path in paths)
        {
            path.Mesh = new WireframeCube { modelRef = capi.Render.UploadMesh(BuildTrailMesh(path.Points, path.Distances)) };
        }
    }

    /// <summary>Where a block is from the origin block.</summary>
    private static Vec3f Centre(BlockPos pos, BlockPos origin) =>
        new(pos.X - origin.X, pos.InternalY - origin.InternalY, pos.Z - origin.Z);

    public void OnRenderFrame(float deltaTime, EnumRenderStage stage)
    {
        var player = capi.World.Player?.Entity;
        if (stage != EnumRenderStage.AfterFinalComposition || player == null) return;

        // Blocks in another dimension aren't around the player, so there is nothing to draw them against
        var center = areaCenter;
        if (center != null && center.dimension == player.Pos.Dimension)
        {
            if (areaRadius == 0) DrawBlock(player, center, AreaLineWidth, AreaColor);
            else DrawBall(player, center, areaRadius, AreaLineWidth, AreaColor);
        }
        foreach (var pos in trail)
        {
            if (pos.dimension == player.Pos.Dimension) DrawBlock(player, pos, AreaLineWidth, TrailColor);
        }
        markerTime += deltaTime;
        foreach (var path in paths)
        {
            if (path.Dimension == player.Pos.Dimension) DrawTrailPath(player, path);
        }
        foreach (var pos in blocks)
        {
            if (pos.dimension == player.Pos.Dimension) DrawBlock(player, pos, BlockLineWidth, BlockColor);
        }
    }

    /// <summary>The outline of one block, where vanilla's selection outline puts it.</summary>
    private void DrawBlock(EntityPlayer player, BlockPos pos, float lineWidth, Vec4f color)
    {
        Vec3d offset = player.CameraPosOffset;
        DrawOnTop(player, cube, pos.X + offset.X, pos.InternalY + offset.Y, pos.Z + offset.Z, 1, lineWidth, color);
    }

    /// <summary>The lines and arrowheads of one dimension's trail, and the marker running along them oldest to newest.</summary>
    private void DrawTrailPath(EntityPlayer player, TrailPath path)
    {
        Vec3d offset = player.CameraPosOffset;
        // Points are block corners relative to the origin; lines run between block middles
        double ox = path.Origin.X + 0.5 + offset.X, oy = path.Origin.InternalY + 0.5 + offset.Y, oz = path.Origin.Z + 0.5 + offset.Z;
        DrawOnTop(player, path.Mesh, ox, oy, oz, 1, TrailLineWidth, TrailLineColor);

        float length = path.Distances[^1];
        if (length <= 0) return;
        float seconds = Math.Clamp(length / MarkerSpeed, MarkerMinSeconds, MarkerMaxSeconds);
        float along = markerTime % seconds / seconds * length;
        int i = 1;
        while (i < path.Distances.Count - 1 && path.Distances[i] < along) i++;
        float legLength = path.Distances[i] - path.Distances[i - 1];
        float t = legLength <= 0 ? 1 : Math.Clamp((along - path.Distances[i - 1]) / legLength, 0, 1);
        Vec3f a = path.Points[i - 1], b = path.Points[i];
        float half = MarkerSize / 2;
        DrawOnTop(player, cube,
            ox + a.X + (b.X - a.X) * t - half, oy + a.Y + (b.Y - a.Y) * t - half, oz + a.Z + (b.Z - a.Z) * t - half,
            MarkerSize, BlockLineWidth, TrailMarkerColor);
    }

    /// <summary>
    /// The lines between consecutive points, each with arrowheads along it pointing from the older point to the newer.
    /// Two points at the same distance along the path start a new run, with no line to it.
    /// </summary>
    private static MeshData BuildTrailMesh(List<Vec3f> points, List<float> distances)
    {
        var lines = new List<(Vec3f From, Vec3f To)>();
        for (int i = 1; i < points.Count; i++)
        {
            Vec3f a = points[i - 1], b = points[i];
            float len = distances[i] - distances[i - 1];
            if (len <= 0.001f) continue;
            lines.Add((a, b));

            var dir = new Vec3f((b.X - a.X) / len, (b.Y - a.Y) / len, (b.Z - a.Z) / len);
            // Two directions across the leg, so the arrowhead reads from any side
            var helper = Math.Abs(dir.Y) < 0.9f ? new Vec3f(0, 1, 0) : new Vec3f(1, 0, 0);
            var side1 = dir.Cross(helper).Normalize();
            var side2 = dir.Cross(side1).Normalize();

            int arrows = Math.Clamp((int)(len / ArrowSpacing), 1, MaxArrowsPerLeg);
            for (int k = 0; k < arrows; k++)
            {
                // Spread evenly with half a gap at each end, so a short leg gets one in the middle
                float at = len * (k + 0.5f) / arrows + ArrowLength / 2;
                var tip = new Vec3f(a.X + dir.X * at, a.Y + dir.Y * at, a.Z + dir.Z * at);
                var back = new Vec3f(tip.X - dir.X * ArrowLength, tip.Y - dir.Y * ArrowLength, tip.Z - dir.Z * ArrowLength);
                foreach (var side in new[] { side1, side2 })
                {
                    lines.Add((tip, new Vec3f(back.X + side.X * ArrowWidth, back.Y + side.Y * ArrowWidth, back.Z + side.Z * ArrowWidth)));
                    lines.Add((tip, new Vec3f(back.X - side.X * ArrowWidth, back.Y - side.Y * ArrowWidth, back.Z - side.Z * ArrowWidth)));
                }
            }
        }

        var mesh = new MeshData();
        mesh.SetMode(EnumDrawMode.Lines);
        int vertices = Math.Max(2, lines.Count * 2);
        mesh.xyz = new float[vertices * 3];
        mesh.Rgba = new byte[vertices * 4];
        mesh.Indices = new int[vertices];
        foreach (var (from, to) in lines)
        {
            mesh.Indices[mesh.IndicesCount++] = mesh.VerticesCount;
            LineMeshUtil.AddVertex(mesh, from.X, from.Y, from.Z, -1);
            mesh.Indices[mesh.IndicesCount++] = mesh.VerticesCount;
            LineMeshUtil.AddVertex(mesh, to.X, to.Y, to.Z, -1);
        }
        // Every vertex gets the flags WireframeCube's own meshes get
        mesh.Flags = new int[mesh.VerticesCount];
        Array.Fill(mesh.Flags, 256);
        return mesh;
    }

    /// <summary>
    /// Draws a wireframe mesh like WireframeCube.Render does, but without the depth test, so the lines show through
    /// terrain and anything else in front of them.
    /// </summary>
    private void DrawOnTop(EntityPlayer player, WireframeCube mesh, double x, double y, double z, float scale, float lineWidth, Vec4f color)
    {
        IRenderAPI render = capi.Render;
        mvMat.Identity().Set(render.CameraMatrixOrigin)
            .Translate(x - player.CameraPos.X, y - player.CameraPos.Y, z - player.CameraPos.Z)
            .Scale(scale, scale, scale);

        IShaderProgram program = capi.Shader.GetProgram((int)EnumShaderProgram.Wireframe);
        program.Use();
        render.LineWidth = lineWidth;
        render.GLDisableDepthTest();
        render.GLDepthMask(false);
        render.GlToggleBlend(true);
        program.Uniform("origin", 0f, 0f, 0f);
        program.UniformMatrix("projectionMatrix", render.CurrentProjectionMatrix);
        program.UniformMatrix("modelViewMatrix", mvMat.Values);
        program.Uniform("colorIn", color);
        render.RenderMesh(mesh.modelRef);
        program.Stop();
        render.LineWidth = 1.6f;
        render.GLDepthMask(true);
        render.GLEnableDepthTest();
    }

    /// <summary>
    /// The ball around the middle of the centre block. Its radius is the search radius plus half a block, so it runs
    /// past the outer faces of the blocks it covers along each axis.
    /// </summary>
    private void DrawBall(EntityPlayer player, BlockPos center, int radius, float lineWidth, Vec4f color)
    {
        Vec3d offset = player.CameraPosOffset;
        float size = radius + 0.5f;
        DrawOnTop(player, ball,
            center.X + 0.5 + offset.X, center.InternalY + 0.5 + offset.Y, center.Z + 0.5 + offset.Z,
            size, lineWidth, color);
    }

    /// <summary>A unit sphere as three great circles, round the X, Y and Z axes, as line segments.</summary>
    private static MeshData BuildBallMesh(int segments)
    {
        var mesh = new MeshData();
        mesh.SetMode(EnumDrawMode.Lines);
        int vertices = 3 * segments;
        mesh.xyz = new float[vertices * 3];
        mesh.Rgba = new byte[vertices * 4];
        mesh.Indices = new int[vertices * 2];
        for (int circle = 0; circle < 3; circle++)
        {
            int first = mesh.VerticesCount;
            for (int i = 0; i < segments; i++)
            {
                double angle = 2 * Math.PI * i / segments;
                float u = (float)Math.Cos(angle), v = (float)Math.Sin(angle);
                // Circle 0 lies in the XY plane, circle 1 in XZ and circle 2 in YZ
                if (circle == 0) LineMeshUtil.AddVertex(mesh, u, v, 0, -1);
                else if (circle == 1) LineMeshUtil.AddVertex(mesh, u, 0, v, -1);
                else LineMeshUtil.AddVertex(mesh, 0, u, v, -1);
            }
            for (int i = 0; i < segments; i++)
            {
                mesh.Indices[mesh.IndicesCount++] = first + i;
                mesh.Indices[mesh.IndicesCount++] = first + (i + 1) % segments;
            }
        }
        // Every vertex gets the flags WireframeCube's own meshes get
        mesh.Flags = new int[mesh.VerticesCount];
        Array.Fill(mesh.Flags, 256);
        return mesh;
    }

    public void Dispose()
    {
        capi.Event.UnregisterRenderer(this, EnumRenderStage.AfterFinalComposition);
        cube.Dispose();
        ball.Dispose();
        foreach (var path in paths) path.Mesh.Dispose();
        paths.Clear();
    }
}
