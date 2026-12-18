using System;
using System.Collections.Generic;

namespace Meshwright
{
    /// <summary>
    /// The engine's own "is this area blocked" test, asked before the mesh is written rather than
    /// found out in game.
    ///
    /// When a map loads, and again whenever <c>nav_update_blocked</c> runs or a door moves, the engine
    /// puts a thin box at the middle of every area, half a standing body above it, and marks the area
    /// blocked if that box starts inside something solid. A blocked area is drawn as a blue square in
    /// <c>nav_edit</c> and the pathfinder will not route through it. None of this is stored in the
    /// .nav: it is worked out from the area's shape every time, so the only way to stop an area being
    /// blocked is to give it a shape whose middle is clear.
    ///
    /// The engine's generator does not look, and neither did this one. Measured in Garry's Mod, 10 of
    /// the 2,271 areas in the engine's own gm_construct mesh come up blocked, and 430 of the 16,922 in
    /// the mesh generated here for rp_downtown_tits_v25 - with another 187 cut off behind them. Every
    /// one of the 430 had a clear line straight up through its middle: what the box met was beside
    /// that line, a prop on 137 of them and a brush on the rest.
    /// </summary>
    public static class BlockedAreas
    {
        /// <summary>How far the box may be from the edges of the area, each way.</summary>
        private const float EdgeMargin = 5f;

        /// <summary>The box's height. It is the difference between two of the engine's constants, the
        /// top of a crouching hull at 36 and half a standing body at 35.5.</summary>
        private const float BoxHeight = 0.5f;

        /// <summary>
        /// Half the width of the box the engine tests along an axis the area is
        /// <paramref name="size"/> across: half a body, less on an area too small to hold that
        /// <see cref="EdgeMargin"/> inside its edges, and never under a unit.
        /// </summary>
        public static float HalfExtent(float size)
            => MathF.Max(1f, MathF.Min(size / 2f - EdgeMargin, NavConstants.HalfHumanWidth));

        /// <summary>
        /// Where the engine takes an area's middle to be: half way between its north-west and
        /// south-east corners, in height as well, whatever the other two corners do.
        /// </summary>
        public static BspFile.Vector3 Centre(NavArea area) => new(
            (area.NwCorner[0] + area.SeCorner[0]) / 2f,
            (area.NwCorner[1] + area.SeCorner[1]) / 2f,
            (area.NwCorner[2] + area.SeCorner[2]) / 2f);

        /// <summary>Whether the engine would mark this area blocked on load.</summary>
        public static bool IsBlocked(BspVisibility vis, NavArea area)
        {
            var b = NavGeometry.GetBounds(area);
            var c = Centre(area);
            return IsBlocked(vis, c.X, c.Y, c.Z, b.Width, b.Depth);
        }

        /// <summary>
        /// The same test for an area that does not exist yet: its middle and how far across it is.
        ///
        /// The engine's box does not move. A box that does not move is degenerate for the brush
        /// clipper here, so a flat plate the box's width is swept from its bottom to its top instead,
        /// which meets exactly what the box overlaps.
        /// </summary>
        public static bool IsBlocked(BspVisibility vis, float x, float y, float z, float width, float depth)
        {
            float hx = HalfExtent(width), hy = HalfExtent(depth);

            var from = new BspFile.Vector3(x, y, z + NavConstants.HalfHumanHeight);
            var to = new BspFile.Vector3(x, y, from.Z + BoxHeight);

            bool hit = vis.TryTraceHull(from, to,
                new BspFile.Vector3(-hx, -hy, 0f), new BspFile.Vector3(hx, hy, 0f),
                BspVisibility.GenerationMask, out float fraction, out _, out bool startSolid);

            return startSolid || (hit && fraction < 1f);
        }

        /// <summary>
        /// Narrowest an area may be for its box to be the full width of a body. Anything narrower has a
        /// box that is simply the area pulled in by <see cref="EdgeMargin"/> on each side, so moving an
        /// edge moves that side of the box with it; anything wider has a body-wide box at its middle,
        /// which moving an edge shifts by only half as far.
        /// </summary>
        private const float FullBoxWidth = 2f * (NavConstants.HalfHumanWidth + EdgeMargin);

        /// <summary>Furthest one edge is pulled back to clear the box.</summary>
        private const float MaximumPull = 64f;

        /// <summary>
        /// The most of an area a pull may cost while the area is big enough to be split instead. A
        /// pull takes a strip the whole length of the edge, so on a long area with a post in the
        /// middle it throws away floor either side of the post that a split keeps.
        /// </summary>
        private const float MaximumPullLoss = 0.25f;

        /// <summary>How many times one area may be split, pieces included.</summary>
        private const int MaximumSplits = 4;

        /// <summary>What <see cref="Unblock"/> found and did.</summary>
        public sealed class Result
        {
            /// <summary>Generated areas the engine would have marked blocked.</summary>
            public int Blocked;

            /// <summary>Areas, pieces of split ones included, cleared by pulling one edge back.</summary>
            public int Pulled;

            /// <summary>Areas cut in two.</summary>
            public int Split;

            /// <summary>Areas and pieces neither move cleared that no body fits in anywhere, removed.</summary>
            public int Removed;

            /// <summary>Areas and pieces still blocked afterwards that a body does fit in, left as they were.</summary>
            public int Left;

            /// <summary>Square units given up by the pulls.</summary>
            public float Reclaimed;

            /// <summary>The ids still blocked, in the order they were reached.</summary>
            public readonly List<uint> LeftIds = [];
        }

        /// <summary>
        /// Reshapes the generated areas the engine would mark blocked until it would not.
        ///
        /// Two moves, both of which a person fixing this by hand in <c>nav_edit</c> makes. An edge is
        /// pulled back off whatever the box met: the cheapest of the four that clears it, and never so
        /// far that the area is left narrower than the clip would keep. Or, where the area is big enough
        /// and a pull would cost more than <see cref="MaximumPullLoss"/> of it or would only shift a
        /// full-width box off the obstacle (<see cref="FullBoxWidth"/>), it is cut in two through
        /// its middle - which is where the obstacle is - and each half is looked at again, so the
        /// halves' edges are what get pulled back from the obstacle and the floor either side is kept.
        ///
        /// An area neither move clears goes if no crouching body stands anywhere on it
        /// (<see cref="PocketRemover.HasRoom"/>): blocked and with no room, it is not ground. One a
        /// body does fit in is left alone and counted. It is blocked in game either way; removing it
        /// would also remove it from the editor, where someone could still fix it.
        ///
        /// Straight after the clip and before the relink, which is why it takes the clip's result: every
        /// area it moves or makes goes into <see cref="AreaClipper.Result.Reshaped"/> with the footprint
        /// its links were made on, and <see cref="ConnectionBuilder.Relink"/> and
        /// <see cref="ConnectionBuilder.DropStale"/> then treat it like any other clipped area. Only
        /// what this run generated is touched, and never a jump area, as in the clip.
        /// </summary>
        public static Result Unblock(NavFile nav, BspVisibility vis, uint firstGeneratedId, AreaClipper.Result clip)
        {
            var result = new Result();
            var queue = new Queue<(NavArea Area, int Depth)>();
            var doomed = new HashSet<uint>();
            uint nextId = 1;

            foreach (var area in nav.Areas)
                nextId = Math.Max(nextId, area.Id + 1);

            foreach (var area in Find(vis, nav))
            {
                if (area.Id < firstGeneratedId)
                    continue;

                if (((NavAttributes)area.AttributeFlags & NavAttributes.Jump) != 0)
                    continue;

                result.Blocked++;
                queue.Enqueue((area, 0));
            }

            while (queue.Count > 0)
            {
                var (area, depth) = queue.Dequeue();

                if (!IsBlocked(vis, area))
                    continue;

                var b = NavGeometry.GetBounds(area);
                bool found = TryFindPull(vis, area, b, out int edge, out float distance, out float lost);
                bool canSplit = depth < MaximumSplits && MathF.Max(b.Width, b.Depth) >= FullBoxWidth;

                // Across an axis wide enough for a full box, a pull only shifts the box by half as far
                // as the edge moves, so what it gives up is open floor and not the obstacle.
                bool trims = found &&
                    (edge is NavGeometry.East or NavGeometry.West ? b.Width : b.Depth) < FullBoxWidth &&
                    lost <= MaximumPullLoss * b.Width * b.Depth;

                if (found && (!canSplit || trims))
                {
                    if (clip.Reshaped.Add(area.Id))
                        clip.Before[area.Id] = b;

                    Pull(area, b, edge, distance);
                    result.Pulled++;
                    result.Reclaimed += lost;
                    continue;
                }

                if (canSplit)
                {
                    var half = Split(nav, area, b, alongX: b.Width >= b.Depth, nextId++);

                    // The links were made on the whole area; from here on each half answers for the
                    // part of them that falls to it, and for the new link to the other half.
                    clip.Reshaped.Add(area.Id);
                    clip.Reshaped.Add(half.Id);
                    clip.Before[area.Id] = NavGeometry.GetBounds(area);
                    clip.Before[half.Id] = NavGeometry.GetBounds(half);

                    result.Split++;
                    queue.Enqueue((area, depth + 1));
                    queue.Enqueue((half, depth + 1));
                    continue;
                }

                // Blocked whatever shape it is given, and nowhere on it a body stands: not ground.
                if (!PocketRemover.HasRoom(vis, area))
                {
                    doomed.Add(area.Id);
                    continue;
                }

                result.Left++;
                result.LeftIds.Add(area.Id);
            }

            if (doomed.Count > 0)
            {
                result.Removed = NavIntegrity.RemoveAreas(nav, doomed);
                clip.Reshaped.ExceptWith(doomed);

                foreach (uint id in doomed)
                    clip.Before.Remove(id);
            }

            return result;
        }

        /// <summary>
        /// The cheapest single edge to pull back that leaves the area unblocked: which edge (a
        /// <see cref="NavGeometry"/> direction), how far, and the floor it gives up. Tried a unit at a
        /// time, and never past where the area would be narrower than the clip keeps.
        /// </summary>
        private static bool TryFindPull(BspVisibility vis, NavArea area, NavGeometry.Bounds b,
            out int edge, out float distance, out float lost)
        {
            edge = -1;
            distance = 0f;
            lost = float.MaxValue;

            var start = AreaClipper.Snapshot(area);

            for (int direction = 0; direction < NavGeometry.DirectionCount; direction++)
            {
                bool alongX = direction is NavGeometry.East or NavGeometry.West;
                float size = alongX ? b.Width : b.Depth;
                float other = alongX ? b.Depth : b.Width;
                float furthest = MathF.Min(MaximumPull, size - AreaClipper.MinimumUsableWidth);

                for (float d = 1f; d <= furthest; d += 1f)
                {
                    // Nothing further along this edge can beat what another edge already offers.
                    if (d * other >= lost)
                        break;

                    Pull(area, b, direction, d);
                    bool clear = !IsBlocked(vis, area);
                    AreaClipper.Restore(area, start);

                    if (!clear)
                        continue;

                    edge = direction;
                    distance = d;
                    lost = d * other;
                    break;
                }
            }

            return edge >= 0;
        }

        private static void Pull(NavArea area, NavGeometry.Bounds b, int edge, float distance)
        {
            switch (edge)
            {
                case NavGeometry.North: AreaClipper.SetMinY(area, b.MinY + distance); break;
                case NavGeometry.South: AreaClipper.SetMaxY(area, b.MaxY - distance); break;
                case NavGeometry.West: AreaClipper.SetMinX(area, b.MinX + distance); break;
                default: AreaClipper.SetMaxX(area, b.MaxX - distance); break;
            }
        }

        /// <summary>
        /// Cuts an area in two through its middle and returns the new half. The area keeps its id and
        /// its low side - west, or north - and the new one takes the high side.
        ///
        /// Connections follow the ground. What the area reached across its high edge now belongs to the
        /// new half, and what reached it across that edge now reaches the new half; along the two sides
        /// the cut crosses, each neighbour stays with whichever halves it runs alongside. A link to
        /// something alongside neither - one the jump-area stitcher made - stays where it was. The two
        /// halves are joined to each other, and whether a body gets between them past whatever stood in
        /// the middle is for <see cref="ConnectionBuilder.DropStale"/> to say once their edges have moved.
        /// </summary>
        private static NavArea Split(NavFile nav, NavArea area, NavGeometry.Bounds b, bool alongX, uint id)
        {
            float at = alongX ? (b.MinX + b.MaxX) / 2f : (b.MinY + b.MaxY) / 2f;
            int low = alongX ? NavGeometry.West : NavGeometry.North;
            int high = NavGeometry.Opposite(low);

            var half = new NavArea
            {
                Id = id,
                AttributeFlags = area.AttributeFlags,
                PlaceIndex = area.PlaceIndex,
                NwCorner = (float[])area.NwCorner.Clone(),
                SeCorner = (float[])area.SeCorner.Clone(),
                NeZ = area.NeZ,
                SwZ = area.SwZ,
                EarliestOccupyTime = (float[])area.EarliestOccupyTime.Clone(),
                LightIntensity = (float[])area.LightIntensity.Clone(),
                CustomData = (byte[])area.CustomData.Clone(),
            };

            if (alongX)
            {
                AreaClipper.SetMinX(half, at);
                AreaClipper.SetMaxX(area, at);
            }
            else
            {
                AreaClipper.SetMinY(half, at);
                AreaClipper.SetMaxY(area, at);
            }

            var byId = new Dictionary<uint, NavArea>(nav.Areas.Count);
            foreach (var other in nav.Areas)
                byId.TryAdd(other.Id, other);

            // Whether a neighbour runs alongside the low half, and alongside the high one.
            (bool Low, bool High) Alongside(uint otherId)
            {
                if (!byId.TryGetValue(otherId, out var other))
                    return (true, false);

                var o = NavGeometry.GetBounds(other);
                var (min, max) = alongX ? (o.MinX, o.MaxX) : (o.MinY, o.MaxY);
                float from = alongX ? b.MinX : b.MinY, to = alongX ? b.MaxX : b.MaxY;

                bool alongLow = MathF.Min(max, at) - MathF.Max(min, from) > 0f;
                bool alongHigh = MathF.Min(max, to) - MathF.Max(min, at) > 0f;
                return alongLow || alongHigh ? (alongLow, alongHigh) : (true, false);
            }

            // Out of the area.
            half.Connections[high].AddRange(area.Connections[high]);
            area.Connections[high].Clear();

            for (int direction = 0; direction < NavGeometry.DirectionCount; direction++)
            {
                if (direction == low || direction == high)
                    continue;

                var kept = new List<uint>();

                foreach (uint to in area.Connections[direction])
                {
                    var (alongLow, alongHigh) = Alongside(to);

                    if (alongLow) kept.Add(to);
                    if (alongHigh) half.Connections[direction].Add(to);
                }

                area.Connections[direction].Clear();
                area.Connections[direction].AddRange(kept);
            }

            // Into it. The direction is the one the other area looks in, so an area that reaches this
            // one by looking towards the low side stands beyond the high edge.
            foreach (var other in nav.Areas)
            {
                if (other.Id == area.Id)
                    continue;

                for (int direction = 0; direction < NavGeometry.DirectionCount; direction++)
                {
                    var list = other.Connections[direction];
                    int index = list.IndexOf(area.Id);

                    if (index < 0)
                        continue;

                    if (direction == low)
                    {
                        list[index] = half.Id;
                    }
                    else if (direction != high)
                    {
                        var (alongLow, alongHigh) = Alongside(other.Id);

                        if (alongHigh)
                            list.Insert(index + 1, half.Id);

                        if (!alongLow)
                            list.RemoveAt(index);
                    }
                }
            }

            area.Connections[high].Add(half.Id);
            half.Connections[low].Add(area.Id);

            nav.Areas.Insert(nav.Areas.IndexOf(area) + 1, half);
            return half;
        }

        /// <summary>Every area the engine would mark blocked, in the order the mesh holds them.</summary>
        public static List<NavArea> Find(BspVisibility vis, NavFile nav)
        {
            var flags = new bool[nav.Areas.Count];

            System.Threading.Tasks.Parallel.For(0, nav.Areas.Count, NavConcurrency.Options,
                i => flags[i] = IsBlocked(vis, nav.Areas[i]));

            var blocked = new List<NavArea>();

            for (int i = 0; i < flags.Length; i++)
                if (flags[i])
                    blocked.Add(nav.Areas[i]);

            return blocked;
        }
    }
}
