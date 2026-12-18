using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Meshwright
{
    /// <summary>
    /// Generates nav areas for walkable ground the existing mesh does not cover.
    ///
    /// This is the one gap the other passes cannot close. Ladders, connections and visibility all refine
    /// a mesh that already exists; a rooftop the generator's flood fill never reached has no areas at
    /// all, and nothing can be connected to nothing.
    ///
    /// **Reachability is the whole problem.** An earlier version sampled the world on a grid and kept
    /// everything walkable. On gm_construct that called 3.11 million of 3.16 million sampled points
    /// walkable and produced 87,537 areas, essentially all isolated - because the top of every wall,
    /// the inside of the skybox and every out-of-bounds ledge passes a headroom-and-slope test. Valve's
    /// generator never has this problem because it floods outward from player spawns rather than
    /// sampling everywhere.
    ///
    /// So this floods too, but from seeds chosen to reach what the engine misses: the existing mesh
    /// (so the flood can spread off the edges of what is already known and cross it freely), the top of
    /// every ladder brush, and every resting height of every lift. Those last two are exactly the
    /// routes the engine's own fill cannot take, which is why the surfaces beyond them are missing.
    /// </summary>
    public static class AreaGenerator
    {
        /// <summary>
        /// Grid spacing, matching the engine's own GenerationStepSize. Sampling finer would find detail
        /// the area representation cannot express anyway - areas are axis-aligned quads.
        /// </summary>
        public const float StepSize = 25f;

        /// <summary>Vertical clearance a sample needs to be stood in.</summary>
        private const float RequiredHeadroom = NavConstants.HumanHeight;

        /// <summary>
        /// How much room a sample has above it, and so whether a player can be there at all.
        ///
        /// The middle case is the one that did not exist before. Sampling asked a yes/no question against
        /// the full standing height, so every vent, crawlspace, under-stair gap and low tunnel came back
        /// "no" and was discarded outright - not merely left unmarked, but treated as somewhere a player
        /// cannot go, which also stops the flood passing through and cuts off whatever lies beyond.
        /// Valve's own gm_construct mesh marks 13 areas <c>NAV_MESH_CROUCH</c>; this produced none,
        /// because nothing below 71 units of headroom was ever sampled in the first place.
        /// </summary>
        public enum Clearance
        {
            /// <summary>No room for a player, ground too broken to stand on, or ground inside a
            /// kill volume (<see cref="BspVisibility.IsInKillVolume"/>).</summary>
            None,

            /// <summary>Room to crouch but not to stand: <c>HumanCrouchHeight</c>, not <c>HumanHeight</c>.</summary>
            Crouch,

            /// <summary>Full standing room.</summary>
            Stand,
        }

        /// <summary>A sample this close in height to an existing area's surface is already covered.</summary>
        private const float CoveredTolerance = 24f;

        /// <summary>Ceiling on the flood, so a leak into the void cannot run away with the machine.</summary>
        private const int MaxVisited = 3_000_000;

        public sealed class Result
        {
            public int Seeds;
            public int Visited;
            public int Uncovered;
            /// <summary>
            /// Areas this run created, and the size of the mesh afterwards.
            ///
            /// Two numbers because one was doing the work of both and getting it wrong. A single field
            /// held <c>nav.Areas.Count</c> - the total - and every caller printed it as "added", so a
            /// run over an existing 2,271-area mesh that found 1,540 new ones reported 3,811 added. The
            /// distinction matters most exactly where the old number was least true: on a seeded run,
            /// which is the normal way to use this.
            /// </summary>
            public int Added;

            /// <inheritdoc cref="Added"/>
            public int Total;

            /// <summary>
            /// The lowest id this run handed out. Everything at or above it was created here;
            /// everything below was in the mesh before the run started.
            ///
            /// Carried on the result because the passes that need it do not all run inside
            /// <see cref="Generate"/> - <see cref="ClipToGeometry"/> is deliberately deferred until
            /// after the connection graph exists - and it is only knowable before the first new area is
            /// made.
            /// </summary>
            public uint FirstGeneratedId;

            public readonly List<string> Notes = [];
        }

        private readonly record struct Cell(int Gx, int Gy, float Z);

        /// <summary>
        /// Pulls area boundaries back out of the geometry they overhang.
        ///
        /// Deliberately not part of <see cref="Generate"/>, and deliberately run after connections have
        /// been built. It is the only pass that moves an edge to somewhere no node sits, and everything
        /// that decides whether two areas are neighbours works off those edges: merging matches them
        /// exactly, and connecting needs them to still abut. Clipping first leaves gaps where areas used
        /// to touch, and the connection pass then has nothing to join. Measured on rp_downtown_meowy,
        /// clipping before connecting cost 144 areas that ended up with no connections at all and about
        /// 1,600 connections overall - a whole sewer room among them, four same-height neighbours sitting
        /// a few units off its edge with nothing linking them.
        /// </summary>
        /// <param name="firstGeneratedId">
        /// <see cref="Result.FirstGeneratedId"/> from the <see cref="Generate"/> call this is finishing.
        /// Required rather than defaulted, because a caller that forgets it does not get a worse mesh -
        /// it gets somebody's hand-edited areas pulled about and their slivers deleted, silently.
        /// </param>
        public static AreaClipper.Result ClipToGeometry(NavFile nav, BspVisibility vis,
            uint firstGeneratedId, NavProgress? progress = null)
        {
            progress?.Enter(NavPipeline.PhaseClipping);
            var clipped = AreaClipper.Clip(nav, vis, StepSize, progress, firstGeneratedId);

            // Straight after, so the areas it moves and makes are relinked with the clip's own.
            clipped.Unblocked = BlockedAreas.Unblock(nav, vis, firstGeneratedId, clipped);
            return clipped;
        }

        public static Result Generate(NavFile nav, BspVisibility vis, BspFile bsp, NavFile? reference = null,
            bool squareUp = true, NavProgress? progress = null)
        {
            var result = new Result();

            // Established before the first early return, not alongside the areas it describes. Every
            // pass downstream reads it to tell what this run made from what it was handed, and a run
            // that bails out here has made nothing - so leaving it at zero would tell the clipper that
            // the entire loaded mesh was fair game, on a map it could not even sample.
            foreach (var existing in nav.Areas)
                result.FirstGeneratedId = Math.Max(result.FirstGeneratedId, existing.Id + 1);

            // Counted here rather than at the end, for the same reason FirstGeneratedId is: by the time
            // the passes below have run there is no way to tell what was already present.
            int existingAreas = nav.Areas.Count;

            if (!TryGetLattice(bsp, nav.Areas, out var mins, out var maxs))
            {
                result.Notes.Add("BSP has no world model bounds; cannot sample");
                return result;
            }

            var world = new World(vis, mins, maxs);
            var index = new NavGeometry.Index(nav.Areas);

            if (vis.KillVolumeCount > 0)
                result.Notes.Add($"kill volumes: {vis.KillVolumeCount:N0} trigger_hurt kept out of the mesh");

            // Level-synchronous BFS: expand the whole frontier at once across every core, then swap in
            // what it produced. Ordinary BFS is sequential, and nearly all the cost here is the floor
            // probing each cell triggers - many traces per column - so the frontier is where the time
            // goes and where the parallelism belongs.
            //
            // Nothing here is a concurrent collection. The visited set is only ever written between
            // the parallel loops, each level's output is gathered per thread, and accepted cells are
            // appended in order after the coverage test - so the parallel loops share nothing they
            // write. The world's column caches are the one shared, written state; see World.
            var visited = new Visited(world.Columns, world.Rows);
            var accepted = new List<Cell>();
            int uncovered = 0;

            var frontier = new List<Cell>();
            foreach (var seed in Seeds(nav, bsp, vis, world, result))
            {
                if (!visited.Claim(seed.Cell))
                    continue;

                frontier.Add(seed.Cell);

                // A seed set down on its column's floor is a cell like any other, and has to be accepted
                // as one. Only neighbours used to be: a floor cell was accepted when some other cell's
                // expansion first reached it, and a seed's own column was already marked visited by then
                // - under the key of the seed's raw height, which for a spawn standing on its floor is
                // the floor's key too. So the 25 unit square under every spawn, ladder dismount and lift
                // stop got no node and no area: on gm_construct not one of 33 spawns had an area under
                // it, against all 33 in the engine's own mesh.
                if (seed.OnFloor)
                {
                    var at = world.PositionOf(seed.Cell.Gx, seed.Cell.Gy, seed.Cell.Z);

                    if (index.FindAt(at.X, at.Y, at.Z, CoveredTolerance) < 0)
                    {
                        accepted.Add(seed.Cell);
                        uncovered++;
                    }
                }
            }

            result.Seeds = frontier.Count;
            int visitedCount = 0;

            var reached = new List<Cell>();
            var next = new List<Cell>();
            var uncoveredAt = Array.Empty<bool>();
            Expansion? spare = null;

            while (frontier.Count > 0 && visited.Count < MaxVisited)
            {
                reached.Clear();
                Expansion? finished = null;

                // Expansion only reads the visited set; nothing is claimed until the whole level is in.
                // Claiming inside the parallel loop made the first thread to arrive the winner, and two
                // floors of one column within the same eight units share a key: which of them became
                // the cell - and so which height its node, its links and its area got - depended on
                // thread timing. rp_downtown_tits_v25 came out 17,189 areas on one run and 17,191 on
                // the next, from the same build at the same thread count.
                //
                // Each worker gathers what it reaches into its own lists and hands them over once, at
                // the end of the level, by pushing them onto a chain with a compare-exchange. This used
                // to be a ConcurrentBag created afresh every level and never disposed: its per-thread
                // storage is a ThreadLocal, and finalising those cost the finalizer thread a tenth of
                // the stage's CPU on the benchmark maps. The lists are kept for the next level.
                Parallel.ForEach(frontier, NavConcurrency.Options,
                    () =>
                    {
                        // Popped lock-free. Nothing is pushed back while the loop runs, so a list
                        // cannot leave the chain and return to it under a racing pop.
                        while (true)
                        {
                            var top = Volatile.Read(ref spare);
                            if (top is null)
                                return new Expansion();

                            if (Interlocked.CompareExchange(ref spare, top.Next, top) == top)
                                return top;
                        }
                    },
                    (cell, _, local) =>
                    {
                        local.Neighbours.Clear();
                        Neighbours(world, cell, local.Neighbours, local.Passed);

                        foreach (var neighbour in local.Neighbours)
                        {
                            if (!visited.Seen(neighbour))
                                local.Reached.Add(neighbour);
                        }

                        return local;
                    },
                    local =>
                    {
                        do local.Next = Volatile.Read(ref finished);
                        while (Interlocked.CompareExchange(ref finished, local, local.Next) != local.Next);
                    });

                while (finished is not null)
                {
                    var local = finished;
                    finished = local.Next;

                    reached.AddRange(local.Reached);
                    local.Reached.Clear();

                    local.Next = spare;
                    spare = local;
                }

                visitedCount += frontier.Count;

                // Settled in a fixed order, so the same cell wins a shared key every run: the lowest
                // floor, which is the order the result is sorted in further down. The order the
                // workers handed their lists over in is gone after the sort - every element is
                // ordered by its whole value, and two that compare equal are the same cell.
                reached.Sort(CompareCells);

                next.Clear();
                foreach (var cell in reached)
                {
                    if (visited.Claim(cell))
                        next.Add(cell);
                }

                // Cells already represented still propagate - the flood has to be able to cross existing
                // mesh to reach the far side of it - but they contribute no new area. Tested in
                // parallel into a flag per cell, then appended in the order the cells were claimed.
                if (uncoveredAt.Length < next.Count)
                    uncoveredAt = new bool[Math.Max(next.Count, uncoveredAt.Length * 2)];

                Parallel.For(0, next.Count, NavConcurrency.Options, i =>
                {
                    var cell = next[i];
                    var at = world.PositionOf(cell.Gx, cell.Gy, cell.Z);

                    uncoveredAt[i] = index.FindAt(at.X, at.Y, cell.Z, CoveredTolerance) < 0;
                });

                for (int i = 0; i < next.Count; i++)
                {
                    if (!uncoveredAt[i])
                        continue;

                    accepted.Add(next[i]);
                    uncovered++;
                }

                (frontier, next) = (next, frontier);

                // No denominator exists here - the flood finds out how much ground there is by walking
                // it - so this reports what it has found rather than inventing a percentage.
                progress?.Counted(visitedCount);
            }

            result.Visited = visitedCount;
            result.Uncovered = uncovered;

            if (visited.Count >= MaxVisited)
                result.Notes.Add($"flood hit the {MaxVisited:N0} cell ceiling; output may be incomplete");

            // Sorted so the node grid, and therefore the mesh, is built column by column, lowest floor
            // first, rather than in the order the flood happened to reach the cells.
            var ordered = accepted;
            ordered.Sort(CompareCells);

            // Accepted cells become nodes carrying the ground normal already sampled for them, and
            // areas are built from those - so corner heights come from real sampled points and an area
            // on a slope is actually sloped.
            var grid = new NavNodeGrid();
            foreach (var cell in ordered)
            {
                foreach (var surface in world.SurfacesIn(cell.Gx, cell.Gy))
                {
                    if (MathF.Abs(surface.Position.Z - cell.Z) > NavNodeGrid.HeightGranularity)
                        continue;

                    var node = grid.Add(cell.Gx, cell.Gy, surface.Position, surface.Normal);

                    // Ground too steep to stand on is not thrown away; it becomes a jump area, exactly
                    // as MarkJumpAreas does. Discarding it was why coverage fell when areas started
                    // being built from nodes - the steep ground simply vanished instead of turning into
                    // the connection across it. NoMerge keeps these from being absorbed by the walkable
                    // areas around them, and the differing attributes stop them sharing an area at all.
                    if (!node.IsWalkable)
                    {
                        node.Attributes = NavAttributes.Jump | NavAttributes.NoMerge;
                    }
                    else if (world.ClearanceAt(cell.Gx, cell.Gy, cell.Z) == Clearance.Crouch)
                    {
                        // Nothing further is needed to keep these out of the standing areas around
                        // them: NodeAreaBuilder.Accepts already refuses to grow an area across nodes
                        // whose attributes differ from the seed's, which is Valve's own rule - every node
                        // inside a candidate area has to share the same attributes. That gate was
                        // written and then had nothing to gate on, because no node ever carried an
                        // attribute a walkable neighbour lacked.
                        node.Attributes = NavAttributes.Crouch;
                    }

                    break;
                }
            }

            int crouchNodes = 0;
            foreach (var node in grid.Nodes)
            {
                if ((node.Attributes & NavAttributes.Crouch) != 0)
                    crouchNodes++;
            }

            if (crouchNodes > 0)
                result.Notes.Add($"crouch: {crouchNodes:N0} nodes");

            progress?.Enter(NavPipeline.PhaseLinking);
            var (linksMade, linksRefused) = LinkNodes(grid, vis, world, progress);
            result.Notes.Add($"links {linksMade:N0} made, {linksRefused:N0} refused as blocked");

            progress?.Enter(NavPipeline.PhaseAreas);
            var built = NodeAreaBuilder.Build(nav, grid, StepSize, progress);
            result.Notes.Add($"nodes {grid.Nodes.Count:N0}, consumed {built.NodesConsumed:N0}, " +
                             $"rejected {built.Rejected:N0}");

            // Merge, then square up - in that order, and as a pair. Growing rectangles out of a grid
            // leaves seams wherever a row happened to stop; merging closes them, and only then is
            // splitting long areas a tidy-up rather than pure fragmentation. Squaring up alone measured
            // worse than doing nothing.
            //
            // Both are handed the id this run started at, and both only touch areas at or above it.
            // Neither is a pass over "the mesh" - they are the second and third steps of turning a node
            // grid into areas, and a mesh that was already there did not come from this node grid.
            progress?.Enter(NavPipeline.PhaseMerging);
            var merged = AreaMerger.Merge(nav, vis, result.FirstGeneratedId);
            if (merged.Merges > 0)
            {
                result.Notes.Add($"merged {merged.Merges:N0} areas in {merged.Passes:N0} passes; " +
                                 $"left unmerged: {merged.NoPartner:N0} no partner presenting the same span, " +
                                 $"{merged.HeightMismatch:N0} step at the seam, " +
                                 $"{merged.NotCoplanar:N0} gradient break at the seam, " +
                                 $"{merged.TooBig:N0} too big");
            }

            if (squareUp)
            {
                var squared = AreaSquarer.SquareUp(nav, result.FirstGeneratedId);
                if (squared.Split > 0)
                    result.Notes.Add($"split {squared.Split:N0} long areas into {squared.Split + squared.Created:N0}");
            }

            result.Total = nav.Areas.Count;
            result.Added = nav.Areas.Count - existingAreas;

            if (reference is not null)
                Classify(reference, nav, world, visited, [.. ordered.Select(Key)], result);

            return result;
        }

        /// <summary>
        /// Explains every reference area the generated mesh fails to cover.
        ///
        /// A coverage percentage says how much is missing but not why, and the causes need opposite
        /// fixes: ground the flood never reached is a movement-limit problem, ground it rejected is a
        /// walkability problem, and ground it accepted but did not emit is a merge problem. Guessing
        /// between them is how the earlier versions of this pass went wrong.
        ///
        /// Two things this deliberately does not claim. It runs before the clip, so the mesh it judges
        /// is not quite the one that gets written - the clip pulls edges back and discards what is left
        /// too narrow, and on rp_downtown_tits_v2 that is another 2,584 areas after this has spoken.
        /// And the cell it looks up is the one the sampler rounds the point to, which can be up to half
        /// a step away, so "accepted" means the ground near the point was walked rather than the point
        /// itself.
        ///
        /// The last category used to read "dropped by the merge", which was a guess and a wrong one.
        /// Nothing was being dropped: areas sat half a sampling step east and south of their own nodes,
        /// so the reference point fell just outside an area that was otherwise right. Centring areas on
        /// their nodes took that category from 348 to 2 on that map.
        /// </summary>
        private static void Classify(NavFile reference, NavFile generated, World world, Visited visited,
            HashSet<(int, int, int)> accepted, Result result)
        {
            var generatedIndex = new NavGeometry.Index(generated.Areas);
            var reasons = new SortedDictionary<string, int>();
            var samples = new Dictionary<string, List<string>>();
            BspFile.Vector3 at = default;

            void Note(string reason)
            {
                reasons[reason] = reasons.GetValueOrDefault(reason) + 1;

                if (!samples.TryGetValue(reason, out var where))
                    samples[reason] = where = [];

                if (where.Count < 5)
                    where.Add($"({at.X:F0} {at.Y:F0} {at.Z:F0})");
            }

            foreach (var area in reference.Areas)
            {
                var b = NavGeometry.GetBounds(area);
                float cx = (b.MinX + b.MaxX) / 2f;
                float cy = (b.MinY + b.MaxY) / 2f;
                float cz = NavGeometry.SurfaceZ(area, cx, cy);
                at = new BspFile.Vector3(cx, cy, cz);

                if (generatedIndex.FindAt(cx, cy, cz, 48f) >= 0)
                    continue; // covered, nothing to explain

                if (!world.TryCell(cx, cy, cz, out var cell))
                {
                    Note("outside the sampled bounds");
                    continue;
                }

                float? floor = null;
                foreach (var surface in world.FloorsIn(cell.Gx, cell.Gy))
                {
                    if (MathF.Abs(surface.Position.Z - cz) > 48f) continue;
                    floor = surface.Position.Z;
                    break;
                }

                if (floor is null)
                {
                    Note("no floor found in that column");
                    continue;
                }

                var key = Key(new Cell(cell.Gx, cell.Gy, floor.Value));

                if (!world.IsStandable(cell.Gx, cell.Gy, floor.Value))
                    Note("floor found but not standable");
                else if (!visited.Seen(new Cell(cell.Gx, cell.Gy, floor.Value)))
                    Note("standable but the flood never reached it");
                else if (!accepted.Contains(key))
                    Note("reached, but treated as already covered");
                else
                    Note("accepted, but no area ended up covering it");
            }

            foreach (var (reason, count) in reasons)
            {
                result.Notes.Add($"miss: {reason} - {count:N0}");

                // A count says how much is missing; a position says where to go and look. Without these
                // the only way to act on the number is to guess at causes, which is how two plausible
                // theories about the largest category turned out to be wrong.
                if (samples.TryGetValue(reason, out var where))
                    result.Notes.Add($"      e.g. {string.Join("  ", where)}");
            }
        }


        /// <summary>
        /// Wires each node to the neighbour it can actually reach in each direction.
        ///
        /// One-way on purpose, matching Valve: a node can link down to a ledge below without the ledge
        /// linking back up, because the drop is traversable and the climb is not. Collapsing that would
        /// lose the difference between a step and a fall.
        ///
        /// Every link is confirmed against the world before it is made. These links are the only thing
        /// areas are allowed to grow along, so a link is a promise that the ground is continuous - and
        /// an unchecked one across a wall is precisely how a floor area came to run on into the wall
        /// behind it, and how a doorway came to be swallowed by the room on either side instead of
        /// narrowing to the opening.
        /// </summary>
        private static (int Made, int Refused) LinkNodes(NavNodeGrid grid, BspVisibility vis, World world,
            NavProgress? progress)
        {
            int made = 0, refused = 0, done = 0;
            double total = Math.Max(1, grid.Nodes.Count);

            ReadOnlySpan<(int Dx, int Dy, int Direction)> steps =
            [
                (0, -1, NavGeometry.North),
                (1, 0, NavGeometry.East),
                (0, 1, NavGeometry.South),
                (-1, 0, NavGeometry.West),
            ];

            // The trace dominates, and every node is independent of every other, so this is the same
            // level-synchronous shape as the flood: read-only shared grid, one writer per node.
            var directions = steps.ToArray();

            Parallel.ForEach(grid.Nodes, NavConcurrency.Options, node =>
            {
                foreach (var (dx, dy, direction) in directions)
                {
                    NavNode? best = null;
                    float bestClimb = float.MaxValue;

                    foreach (var candidate in grid.At(node.Gx + dx, node.Gy + dy))
                    {
                        float climb = candidate.Z - node.Z;

                        if (climb > NavConstants.JumpCrouchHeight || climb < -NavConstants.DeathDrop)
                            continue;

                        float cost = MathF.Abs(climb);
                        if (cost >= bestClimb) continue;

                        // The flood swept this exact step already, from this exact node, if it took it -
                        // and the sweep is deterministic, so asking again can only give the same answer
                        // at the same cost. Only the steps the flood never took are swept here.
                        if (!world.Passed(node.Gx, node.Gy, node.Z, dx, dy, candidate.Z) &&
                            !Traversability.CanStep(vis, node.Position, candidate.Position))
                        {
                            Interlocked.Increment(ref refused);
                            continue;
                        }

                        bestClimb = cost;
                        best = candidate;
                    }

                    if (best is not null)
                    {
                        node.ConnectTo(direction, best);
                        Interlocked.Increment(ref made);
                    }
                }

                progress?.Report(Interlocked.Increment(ref done) / total);
            });

            return (made, refused);
        }

        /// <summary>Height is quantised so two probes of the same surface hash to the same cell.</summary>
        private static (int, int, int) Key(Cell c) => (c.Gx, c.Gy, Band(c.Z));

        /// <summary>The eight-unit height band a cell's <see cref="Key"/> files it under.</summary>
        private static int Band(float z) => (int)MathF.Round(z / 8f);

        /// <summary>
        /// How close two floors of one column have to be to count as one cell even when they fall either
        /// side of the edge of a <see cref="Key"/> band: half a band, so any two within it are one cell
        /// wherever the edges fall, as two in the same band already were.
        /// </summary>
        private const float SameFloor = NavNodeGrid.HeightGranularity / 2f;

        /// <summary>
        /// The cells the flood has claimed: at most one per <see cref="Key"/>, with the height it was
        /// claimed at.
        ///
        /// A chain of claims per grid column, in flat arrays, rather than a dictionary keyed on the cell.
        /// It used to be a ConcurrentDictionary, read from every core during expansion, and spinning on
        /// its locks - with those of the world's caches - was two thirds of the sampling stage's CPU;
        /// every entry was also a heap node the GC carried through each generation. Nothing about this
        /// set needs a concurrent collection: it is written only by <see cref="Claim"/>, which runs on
        /// one thread between the parallel loops, and only read inside them, so the readers never
        /// overlap a writer. A column holds one claim per floor, which is one or two almost everywhere,
        /// so walking its chain costs less than hashing the key did.
        ///
        /// Every cell asked about is inside the grid - seeds are placed with <see cref="World.TryCell"/>
        /// and neighbours come out of columns that exist - and a cell outside it is refused outright,
        /// since its index would land in some other column.
        /// </summary>
        private sealed class Visited
        {
            private readonly int columns;
            private readonly int rows;

            /// <summary>Per column, one more than the index of its latest claim; zero for none.</summary>
            private readonly int[] heads;

            private Claimed[] claims = new Claimed[4096];

            private readonly record struct Claimed(int Band, float Z, int Next);

            public Visited(int columns, int rows)
            {
                this.columns = columns;
                this.rows = rows;
                heads = new int[checked(columns * rows)];
            }

            /// <summary>How many cells have been claimed.</summary>
            public int Count { get; private set; }

            private int ColumnOf(Cell c)
            {
                if (c.Gx < 0 || c.Gy < 0 || c.Gx >= columns || c.Gy >= rows)
                    throw new ArgumentOutOfRangeException(nameof(c), c, "cell is outside the sampling grid");

                return c.Gy * columns + c.Gx;
            }

            /// <summary>
            /// Whether the flood has already claimed this cell: its own band, or a floor of the same column in
            /// the band either side within <see cref="SameFloor"/> of it.
            ///
            /// The band alone was the test, so two floors of one column a unit apart were one cell or two
            /// depending on where the band edges fell between them. The sewers of both roleplay maps are
            /// terrain laid 1.3 units over the brush face it was built from, at z=-195.7 over z=-197, with
            /// the edge between two bands at z=-196: the flood took both floors of every column there, the
            /// generator gave each its own node, and areas were laid one over the other. On
            /// rp_downtown_tits_v25 it handed the connection builder 371 pairs of areas overlapping by more
            /// than two units both ways at heights within a step, 288 of them within a unit. The finished
            /// meshes of the twelve benchmark maps held 365 and 381 such pairs on the roleplay maps and up to
            /// 12 on the TF2 maps; with this they hold 0 to 2. Where one copy was a strip nothing linked to,
            /// it was kept as a cut-off group a body fits in - six on each roleplay map, every one lying
            /// inside an area the spawns reach.
            /// </summary>
            public bool Seen(Cell c)
            {
                int band = Band(c.Z);
                var all = claims;

                for (int i = heads[ColumnOf(c)] - 1; i >= 0; i = all[i].Next - 1)
                {
                    ref readonly var claim = ref all[i];

                    if (claim.Band == band ||
                        claim.Band == band - 1 && c.Z - claim.Z < SameFloor ||
                        claim.Band == band + 1 && claim.Z - c.Z < SameFloor)
                        return true;
                }

                return false;
            }

            /// <summary>
            /// Claims a cell for the flood unless <see cref="Seen"/> already, recording the height it was
            /// claimed at. Called only from one thread at a time, in a fixed order, so the same floor of a
            /// pair always wins - and never while anything is reading.
            /// </summary>
            public bool Claim(Cell c)
            {
                if (Seen(c))
                    return false;

                // Not Seen means nothing holds this cell's band in its column, so there is no claim to
                // replace: one claim per key, as the dictionary's TryAdd kept it.
                if (Count == claims.Length)
                    Array.Resize(ref claims, claims.Length * 2);

                int column = ColumnOf(c);
                claims[Count] = new Claimed(Band(c.Z), c.Z, heads[column]);
                heads[column] = ++Count;
                return true;
            }
        }

        /// <summary>Column by column, lowest floor first: the one order cells are ever settled in.</summary>
        private static int CompareCells(Cell a, Cell b)
        {
            int byX = a.Gx.CompareTo(b.Gx);
            if (byX != 0) return byX;

            int byY = a.Gy.CompareTo(b.Gy);
            return byY != 0 ? byY : a.Z.CompareTo(b.Z);
        }

        /// <summary>
        /// One expansion of the flood from one cell, for tests.
        ///
        /// The flood's rules are the whole of what decides where a mesh may exist, and until this
        /// existed none of them could be exercised without a real BSP on disk. <see cref="Generate"/>
        /// needs a <see cref="BspFile"/> for bounds, spawns, ladders and lifts, none of which the
        /// question "may the sampler step from here to there" depends on. This is the smallest seam that
        /// asks it directly, and deliberately goes through <see cref="Neighbours"/> and the real
        /// <see cref="World"/> rather than reimplementing either.
        /// </summary>
        internal static List<(int Gx, int Gy, float Z)> SampleNeighbours(BspVisibility vis,
            BspFile.Vector3 mins, BspFile.Vector3 maxs, int gx, int gy, float z)
        {
            var world = new World(vis, mins, maxs);
            var cells = new List<Cell>();
            Neighbours(world, new Cell(gx, gy, z), cells, []);

            return [.. cells.Select(cell => (cell.Gx, cell.Gy, cell.Z))];
        }

        /// <summary>
        /// How much room the sampler finds at one cell, for tests - the same seam as
        /// <see cref="SampleNeighbours"/>, for the question of whether a player fits there at all.
        /// Several heights are asked of one world, in order, so its cache sits between them as it
        /// does in the flood - for the heights that are floors of the column, which are the only ones
        /// it keeps.
        /// </summary>
        internal static Clearance[] SampleClearance(BspVisibility vis,
            BspFile.Vector3 mins, BspFile.Vector3 maxs, int gx, int gy, params float[] heights)
        {
            var world = new World(vis, mins, maxs);
            return [.. heights.Select(z => world.ClearanceAt(gx, gy, z))];
        }

        /// <summary>
        /// For tests: every floor of every column of the grid, with the clearance there, asked of one
        /// world by <paramref name="threads"/> threads at once.
        ///
        /// The threads start together and walk the columns in the same order, so they race for each
        /// column and each floor's clearance slot as they would on a busy frontier. What the caches
        /// promise is that the race is invisible: every thread gets the same answers, and the very same
        /// array of floors for a column, as one thread asking alone would. <paramref name="agreed"/> is
        /// whether they did; the answers returned are the first thread's.
        /// </summary>
        internal static (float Z, Clearance Clearance)[][] SampleColumns(BspVisibility vis,
            BspFile.Vector3 mins, BspFile.Vector3 maxs, int threads, out bool agreed)
        {
            var world = new World(vis, mins, maxs);
            int count = world.Columns * world.Rows;

            var answers = new (float Z, Clearance Clearance)[threads][][];
            var arrays = new World.Surface[threads][][];
            var failures = new Exception?[threads];

            using var start = new Barrier(threads);
            var workers = new Thread[threads];

            for (int t = 0; t < threads; t++)
            {
                int me = t;
                workers[t] = new Thread(() =>
                {
                    var mine = answers[me] = new (float, Clearance)[count][];
                    var got = arrays[me] = new World.Surface[count][];
                    start.SignalAndWait();

                    try
                    {
                        for (int i = 0; i < count; i++)
                        {
                            int gx = i % world.Columns, gy = i / world.Columns;
                            var floors = got[i] = world.SurfacesIn(gx, gy);

                            mine[i] = [.. floors.Select(f => (f.Position.Z, world.ClearanceAt(gx, gy, f.Position.Z)))];
                        }
                    }
                    catch (Exception e)
                    {
                        failures[me] = e;
                    }
                });

                workers[t].Start();
            }

            foreach (var worker in workers)
                worker.Join();

            if (failures.FirstOrDefault(e => e is not null) is { } failure)
                throw new AggregateException(failure);

            agreed = true;
            for (int t = 1; t < threads; t++)
            {
                for (int i = 0; i < count; i++)
                {
                    agreed &= ReferenceEquals(arrays[t][i], arrays[0][i]) &&
                              answers[t][i].AsSpan().SequenceEqual(answers[0][i]);
                }
            }

            return answers[0];
        }

        /// <summary>
        /// For tests: records the steps out of each of <paramref name="expanded"/>, split across
        /// <paramref name="threads"/> threads recording at once, then asks the world whether each of
        /// <paramref name="asked"/> was swept - the record LinkNodes reads instead of sweeping again.
        /// </summary>
        internal static bool[] SamplePassages(BspVisibility vis, BspFile.Vector3 mins, BspFile.Vector3 maxs,
            IReadOnlyList<(int Gx, int Gy, float Z, (int Dx, int Dy, float Z)[] Steps)> expanded, int threads,
            IReadOnlyList<(int Gx, int Gy, float Z, int Dx, int Dy, float ToZ)> asked)
        {
            var world = new World(vis, mins, maxs);

            Parallel.For(0, threads, new ParallelOptions { MaxDegreeOfParallelism = threads }, t =>
            {
                for (int i = t; i < expanded.Count; i += threads)
                {
                    var (gx, gy, z, steps) = expanded[i];
                    world.RecordPassages(new Cell(gx, gy, z), [.. steps]);
                }
            });

            return [.. asked.Select(a => world.Passed(a.Gx, a.Gy, a.Z, a.Dx, a.Dy, a.ToZ))];
        }

        /// <summary>
        /// For tests: claims each of <paramref name="claimed"/> in order in a fresh visited set over a
        /// grid of <paramref name="columns"/> by <paramref name="rows"/>, and returns whether each claim
        /// was granted, then whether each of <paramref name="asked"/> counts as seen.
        /// </summary>
        internal static (bool[] Claimed, bool[] Seen) SampleClaims(int columns, int rows,
            IReadOnlyList<(int Gx, int Gy, float Z)> claimed, IReadOnlyList<(int Gx, int Gy, float Z)> asked)
        {
            var visited = new Visited(columns, rows);

            bool[] granted = [.. claimed.Select(c => visited.Claim(new Cell(c.Gx, c.Gy, c.Z)))];
            bool[] seen = [.. asked.Select(c => visited.Seen(new Cell(c.Gx, c.Gy, c.Z)))];

            return (granted, seen);
        }

        /// <summary>
        /// A place the flood starts from, and whether it was set down on a standable floor of its own
        /// column - only then is the cell itself ground the mesh may cover.
        /// </summary>
        private readonly record struct Seed(Cell Cell, bool OnFloor);

        /// <summary>
        /// How far above a spawn its floor is looked for: the height of a crouched player's hull, which
        /// is where the engine's <c>FindGroundForNode</c> starts the trace it seeds from
        /// (<c>VEC_DUCK_HULL_MAX.z</c>, 36 in Garry's Mod and Half-Life 2). Down, it looks as far as a
        /// survivable drop, as the engine does.
        /// </summary>
        private const float SpawnFloorAbove = 36f;

        /// <summary>
        /// Where the flood starts.
        ///
        /// The existing mesh is included so the fill can spread off its edges and travel across it.
        /// Ladders and lift stops are the interesting ones: they are precisely the routes the engine's
        /// own generator will not take, so the ground beyond them is what went missing.
        ///
        /// Every seed but the existing areas is set down on the floor of its own column, the way the
        /// engine drops each spawn onto the ground before seeding from it. A seed is a point - a spawn's
        /// origin, the top of a ladder brush, the height a platform stops at - and the ground there sits
        /// at some other height, so seeding the raw point gave the flood a cell that was not ground, and
        /// (keyed to the same eight units as the floor beside it) one that hid the floor from being
        /// accepted at all. Existing areas are left as they are: their surface already is the ground,
        /// and the mesh already covers it.
        /// </summary>
        private static IEnumerable<Seed> Seeds(NavFile nav, BspFile bsp, BspVisibility vis, World world,
            Result result)
        {
            // Player spawns, which is what the engine itself floods from. These are the only seeds that
            // do not presuppose a mesh, so they are what lets this run against an empty one.
            int spawns = 0, spawnsOnFloor = 0;
            foreach (var origin in SpawnPositions(bsp))
            {
                if (!world.TryCell(origin.X, origin.Y, origin.Z, out var spawn))
                    continue;

                var seed = world.OntoFloor(spawn, SpawnFloorAbove, NavConstants.DeathDrop);

                spawns++;
                if (seed.OnFloor) spawnsOnFloor++;

                yield return seed;
            }

            foreach (var area in nav.Areas)
            {
                var b = NavGeometry.GetBounds(area);
                float cx = (b.MinX + b.MaxX) / 2f;
                float cy = (b.MinY + b.MaxY) / 2f;

                if (world.TryCell(cx, cy, NavGeometry.SurfaceZ(area, cx, cy), out var cell))
                    yield return new Seed(cell, OnFloor: false);
            }

            int ladderTops = 0, ladderBases = 0;
            foreach (var ladder in LadderFinder.Find(bsp, vis))
            {
                // Just off the climbing face at the top, which is where a climber steps off, and on the
                // landing there - which sits anywhere from a step above the top of the brush to a
                // player's height below it, the same window LadderBuilder looks for the top area in.
                // Where no floor in that window can be reached from the ladder, the raw point is seeded
                // as it always was, so the flood still has whatever it reached from there before.
                foreach (var (dx, dy) in Offsets(StepSize))
                {
                    if (!world.TryCell(ladder.Top.X + dx, ladder.Top.Y + dy, ladder.Top.Z, out var cell))
                        continue;

                    var seed = world.OntoFloor(cell, LadderBuilder.TopLandingAbove, LadderBuilder.TopLandingBelow);

                    ladderTops++;
                    yield return seed.OnFloor && ReachableFromLadder(vis, world, ladder, seed.Cell)
                        ? seed
                        : new Seed(cell, OnFloor: false);
                }

                // And at the foot. A ladder is a route both ways, and the engine's flood cannot take it
                // down any more than up: gm_construct's pit is reached only by its ladder, so a run seeded
                // from the top alone never found the floor the ladder stands on, and the ladder was
                // skipped for having no area at its base. Only a floor the climber can step onto from the
                // ladder is seeded, in the window LadderBuilder matches the base in - nothing raw, since
                // the floor is the one thing worth starting from here.
                foreach (var (dx, dy) in Offsets(StepSize))
                {
                    if (!world.TryCell(ladder.Bottom.X + dx, ladder.Bottom.Y + dy, ladder.Bottom.Z, out var cell))
                        continue;

                    var seed = world.OntoFloor(cell,
                        LadderBuilder.BottomHeightTolerance, LadderBuilder.BottomHeightTolerance);

                    if (!seed.OnFloor || !ReachableFromLadder(vis, world, ladder, seed.Cell))
                        continue;

                    ladderBases++;
                    yield return seed;
                }
            }

            int lifts = 0;
            foreach (var stop in ElevatorConnector.PlatformStops(bsp, vis))
            {
                if (!world.TryCell(stop.Position.X, stop.Position.Y, stop.Position.Z, out var cell))
                    continue;

                // Down as far as the platform's own underside reaches, plus the usual slack: at a stop
                // where the platform is not part of the sampled geometry, what a rider stands on is
                // whatever the platform comes to rest on.
                lifts++;
                yield return world.OntoFloor(cell, NavConstants.StepHeight, stop.Depth + ElevatorConnector.StopTolerance);
            }

            result.Notes.Add($"seeded from {spawns} player spawns ({spawnsOnFloor} on a floor), " +
                             $"{nav.Areas.Count:N0} existing areas, {ladderTops} ladder tops, " +
                             $"{ladderBases} ladder bases, {lifts} lift stops");
        }

        /// <summary>
        /// Whether a climber on the ladder could step across to a seed's floor, rather than the floor
        /// lying on the far side of the wall the ladder is fixed to - the same test LadderBuilder puts
        /// every top and bottom area through. Seeding the room behind the wall would flood a place
        /// nothing can walk into.
        /// </summary>
        private static bool ReachableFromLadder(BspVisibility vis, World world, LadderFinder.LadderBrush ladder,
            Cell floor)
        {
            var at = world.PositionOf(floor.Gx, floor.Gy, floor.Z);

            return LadderBuilder.IsReachable(vis, LadderBuilder.StepOff(ladder, at.X, at.Y, floor.Z), at);
        }

        /// <summary>
        /// Where players enter the map. A spawn is guaranteed to be somewhere a person can stand, which
        /// makes it the one seed that needs nothing to already exist.
        ///
        /// Everything that wants the map's spawns comes through here - the flood's seeds, the
        /// reachability check, and the commands that score against what a spawn can reach - so they
        /// all agree on what a spawn is.
        /// </summary>
        public static IEnumerable<BspFile.Vector3> SpawnPositions(BspFile bsp) => SpawnPositions(bsp.EntityLump);

        /// <summary>The one class TF2 spawns players at; see <see cref="NavConstants.PlayersSpawnOnlyAtTeamSpawns"/>.</summary>
        private const string TeamSpawnClass = "info_player_teamspawn";

        /// <inheritdoc cref="SpawnPositions(BspFile)"/>
        internal static IEnumerable<BspFile.Vector3> SpawnPositions(string entityLump)
        {
            var entities = BspEntities.Parse(entityLump).ToList();

            // TF2 puts a player on the team's info_player_teamspawns and nowhere else, so on a TF2 map
            // that has them, the other spawn classes are not where anyone enters. Seeding from them
            // anyway is not harmless: cp_granary carries 30 info_player_start left over from
            // development, eight of them on the floor of the sealed space under its terrain - 52 units
            // beneath the displacement the yard is walked on. The flood started there and meshed the
            // whole cavity, 335 areas, 152 of them crouch areas because the terrain overhead dips to
            // within crouching height. Flooding that space from every one of its edges found no way up
            // and out of it, and Valve's mesh has nothing there. Only when a teamspawn exists, so a TF2
            // map built without them still has somewhere to start.
            bool teamSpawnsOnly = NavConstants.PlayersSpawnOnlyAtTeamSpawns &&
                                  entities.Any(e => e.TryGetValue("classname", out string? c) &&
                                                    c.Equals(TeamSpawnClass, StringComparison.OrdinalIgnoreCase));

            foreach (var entity in entities)
            {
                if (!entity.TryGetValue("classname", out string? classname) || !IsSpawnClass(classname))
                    continue;

                if (teamSpawnsOnly && !classname.Equals(TeamSpawnClass, StringComparison.OrdinalIgnoreCase))
                    continue;

                if (!entity.TryGetValue("origin", out string? origin))
                    continue;

                var parts = origin.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 3) continue;

                var c = System.Globalization.CultureInfo.InvariantCulture;
                if (float.TryParse(parts[0], c, out float x) &&
                    float.TryParse(parts[1], c, out float y) &&
                    float.TryParse(parts[2], c, out float z))
                {
                    yield return new BspFile.Vector3(x, y, z);
                }
            }
        }

        /// <summary>
        /// Whether Garry's Mod spawns players at entities of this class.
        ///
        /// The list is the base gamemode's own: the table GM:PlayerSelectSpawn starts from
        /// (gamemodes/base/gamemode/player.lua), plus the classes gmod_player_start registers for the
        /// other Source games' maps it can load (entities/gmod_player_start.lua). Matching only the
        /// info_player_ prefix, as this once did, missed gmod_player_start - GMod's own - and Insurgency,
        /// Age of Chivalry, Dystopia and DIPRIP maps entirely, so a map spawning players only through
        /// one of those gave a from-scratch run nothing to flood from and reachability no spawn on any
        /// run.
        ///
        /// info_survivor_position is left out because GMod leaves it out: Left 4 Dead's c1m4_atrium has
        /// one in a box under the map. The info_player_ prefix still counts on its own, as it always
        /// has here, for any other game's spawn class that follows the convention.
        /// </summary>
        internal static bool IsSpawnClass(string classname) =>
            SpawnClasses.Contains(classname) ||
            classname.StartsWith("info_player_", StringComparison.OrdinalIgnoreCase);

        private static readonly HashSet<string> SpawnClasses = new(StringComparer.OrdinalIgnoreCase)
        {
            "info_player_start", "info_player_combine", "info_player_rebel", "gmod_player_start",
            "info_player_teamspawn", "info_player_blue", "info_player_red", "info_player_coop",
            "info_player_deathmatch", "info_player_zombiemaster", "info_spawnpoint",
            "info_player_counterterrorist", "info_player_terrorist", "info_player_allies",
            "info_player_axis", "info_player_knight", "info_player_pirate", "info_player_viking",
            "info_survivor_rescue", "info_player_human", "info_player_zombie",
            "diprip_start_team_red", "diprip_start_team_blue", "info_player_fof",
            "info_player_desperado", "info_player_vigilante", "info_player_attacker",
            "info_player_defender", "info_player_usa", "info_player_vc", "info_zombie_spawn",
            "info_deathmatch_spawn", "info_coop_spawn", "ins_spawnpoint", "dys_spawn_point",
            "aoc_spawnpoint", "info_ff_teamspawn",
        };

        private static IEnumerable<(float, float)> Offsets(float d)
        {
            yield return (d, 0);
            yield return (-d, 0);
            yield return (0, d);
            yield return (0, -d);
        }

        /// <summary>
        /// Four-way only. Diagonal movement was tried and made no difference whatsoever - identical
        /// visited count, byte-identical output - because anywhere a diagonal step reaches, the two
        /// orthogonal steps already reached. Not worth the extra work per cell.
        /// </summary>
        private static readonly (int Dx, int Dy)[] Directions = [(1, 0), (-1, 0), (0, 1), (0, -1)];

        /// <summary>
        /// One worker's scratch for a level of the flood: the cells it reached that the visited set had
        /// not, and the lists <see cref="Neighbours"/> fills, reused from cell to cell.
        /// </summary>
        private sealed class Expansion
        {
            public readonly List<Cell> Reached = [];
            public readonly List<Cell> Neighbours = [];
            public readonly List<(int Dx, int Dy, float Z)> Passed = [];

            /// <summary>The next in whichever chain this is on: spare, or handed over this level.</summary>
            public Expansion? Next;
        }

        /// <summary>
        /// Cells a walker could move to from here: the four grid neighbours, at whichever storey is
        /// within reach. Reach is asymmetric on purpose - up is capped by a crouch jump, down by the
        /// drop the engine treats as survivable.
        ///
        /// Appends to <paramref name="into"/>, in direction order and top down within a column, rather
        /// than returning a sequence: this runs for every cell the flood expands, on every core, and an
        /// iterator plus the array of directions it used to build each time were garbage made at the
        /// busiest point in the sampler. <paramref name="passed"/> is scratch, cleared here.
        /// </summary>
        private static void Neighbours(World world, Cell cell, List<Cell> into, List<(int Dx, int Dy, float Z)> passed)
        {
            passed.Clear();

            foreach (var (dgx, dgy) in Directions)
            {
                int gx = cell.Gx + dgx;
                int gy = cell.Gy + dgy;

                foreach (var surface in world.FloorsIn(gx, gy))
                {
                    float z = surface.Position.Z;
                    float climb = z - cell.Z;
                    if (climb > NavConstants.JumpCrouchHeight || climb < -NavConstants.DeathDrop)
                        continue;

                    if (!world.IsStandable(gx, gy, z))
                        continue;

                    // And that no other floor in the same column stands between here and there.
                    //
                    // Being within falling distance is not the same as being able to get there. A column
                    // routinely holds several floors, and stepping sideways off one of them does not let
                    // a walker pass through the ones underneath - but the flood was free to pick any of
                    // them, so it fell through solid ground into whatever was below.
                    //
                    // Terrain is where it showed worst. A displacement is a sheet raised off the brush
                    // face it was built from, and the space between the two is air, so under every hill
                    // on the map there is a sealed cavity with a real floor at the bottom. On
                    // gm_construct the grass sits at about z=+129 and that floor at z=-156, comfortably
                    // inside falling range. The flood stepped off the hillside, dropped through the sheet
                    // it had been standing on a moment earlier, and carried on sampling the cavity
                    // underneath. Nothing about the result looked wrong to any check: that floor is real,
                    // it is simply on the other side of the ground.
                    //
                    // Deliberately geometric rather than traced. An earlier attempt fired a ray down the
                    // destination column and missed this entirely, because it started just below the
                    // height being left - which in that column is already underneath the sheet, so the
                    // sheet was never in the way. The floors are already known here; asking whether one
                    // of them sits in between needs no trace at all, and so costs nothing.
                    if (Shadowed(world, gx, gy, z, cell.Z))
                        continue;

                    // The same on the way up, in the column being left. A climb has to rise through the
                    // space over the walker's own head, and a floor there - the top of whatever the
                    // ceiling is made of - means there is no such space. The sweep below cannot see it:
                    // it runs flat at the height of the higher surface, which on a climb out from under a
                    // thin roof is already above the roof, in open air. Crouch-only ground is where this
                    // bit: on rp_downtown_tits_v25 an attic floor 64 units under a tiled roof stepped
                    // straight up onto the roof's eave, and the flood spread 99 areas over a roof nothing
                    // can reach.
                    if (Shadowed(world, cell.Gx, cell.Gy, cell.Z, z))
                        continue;

                    // And that a body can actually be dragged from here to there.
                    //
                    // Everything above this line reasons about the destination column alone: is there a
                    // floor, is it in reach, is there room to stand, is another floor of the same column
                    // in the way. None of it consults the space between the two samples, so the flood
                    // was free to walk through anything standing in it. A wall thinner than the 25 unit
                    // sampling step has both of its sides in adjacent columns and nothing at all in
                    // between, which is most of the walls on a map - so the flood stepped straight
                    // through them into whatever they were holding back.
                    //
                    // That is how mesh ends up sealed inside the world. A cavity is only ever closed
                    // laterally: the nodraw top of a brush under a suspended walkway, the void behind a
                    // facade, the inside of a hollow structure all have ordinary standable ground with
                    // ordinary standing headroom above it, so ClearanceAt passes them without hesitation
                    // and the checks above have nothing to object to. Once one cell of such a place is
                    // accepted the flood spreads through the whole of it, because inside the cavity the
                    // sampling really is continuous.
                    //
                    // Valve's SampleStep sweeps the generation hull from the node it is standing on to
                    // each candidate before accepting it, and this is that sweep. Traversability.CanStep
                    // already existed here for exactly this question - it is what decides whether two
                    // accepted nodes may share an area - and was simply never asked during the flood,
                    // which is the pass where being wrong costs a node rather than a link.
                    //
                    // Drops survive it. The sweep runs flat at the height of the *higher* of the two
                    // surfaces, so stepping off a ledge sweeps through the air above the fall and is
                    // clear; what it refuses is a sideways step to ground that is underneath something,
                    // which is the shape of every sealed floor and of no legitimate walk.
                    //
                    // Left until last on purpose. It is the only test here that costs a trace - the
                    // three above it are cached column lookups - so it is only paid for candidates that
                    // have already survived them.
                    if (!world.CanReach(cell, gx, gy, z))
                        continue;

                    passed.Add((dgx, dgy, z));
                    into.Add(new Cell(gx, gy, z));
                }
            }

            // Kept so LinkNodes need not sweep the same steps again. Recorded once the cell has been
            // fully expanded; anything not recorded, LinkNodes simply sweeps.
            if (passed.Count > 0)
                world.RecordPassages(cell, passed);
        }

        /// <summary>
        /// Whether another floor in the same column lies between the walker and the one being considered.
        ///
        /// The blocker has to be meaningfully above the candidate - more than a step - or the treads of a
        /// staircase would shadow each other. It also has to be at or below the height being left, plus a
        /// step: a floor above the walker's head is a ceiling, not something they would land on the far
        /// side of.
        /// </summary>
        private static bool Shadowed(World world, int gx, int gy, float candidate, float from)
        {
            float ceiling = from + NavConstants.StepHeight;
            float floor = candidate + NavConstants.StepHeight;

            foreach (var surface in world.FloorsIn(gx, gy))
            {
                float other = surface.Position.Z;

                if (other > floor && other <= ceiling)
                    return true;
            }

            return false;
        }

        /// <summary>
        /// Where the sampling grid starts, and how far the world goes.
        ///
        /// On a run that finishes an existing mesh, the grid is lined up with that mesh. Areas are built
        /// half a step either side of their nodes, so where the nodes sit decides where every generated
        /// edge falls, and it used to be the world's minimum that decided it. The engine's own meshes
        /// have their edges on multiples of 25 - 98.4% of gm_construct's corners and every one of
        /// gm_flatgrass's - and the world's minimum is wherever the map happens to end: 20 and 14 units
        /// past a multiple of 25 on ctf_2fort, 2 on rp_downtown_tits. Every generated area along a seam
        /// with the existing mesh then overlapped its neighbour by more than ConnectionBuilder accepts
        /// as touching, so the new ground was never linked to the old: 323 of 338 such seams on
        /// ctf_2fort, 1,387 of 1,586 on cp_dustbowl. So the grid takes the phase most of the existing
        /// mesh's edges share - a multiple of 25 for the engine's, whatever an earlier run of this used
        /// for its own - and generated edges land on them.
        ///
        /// A run from scratch keeps the world's minimum. Lining it up with the engine's grid there as
        /// well was tried and measured, and it moved the whole sample grid for nothing a seam could gain:
        /// on ctf_2fort it put a column of samples on a bevelled threshold across the spawn room's exit,
        /// which is too steep to stand on, and the flood never left the spawn - 40 areas instead of
        /// 1,014. Which phase meets such a strip is luck either way, and the grid fresh runs have always
        /// used is the one every measurement of them was taken on.
        /// </summary>
        internal static bool TryGetLattice(BspFile bsp, IReadOnlyList<NavArea> existing,
            out BspFile.Vector3 origin, out BspFile.Vector3 maxs)
        {
            origin = default;
            maxs = default;

            if (bsp.BrushModelBounds.Length == 0)
                return false;

            var world = bsp.BrushModelBounds[0];
            maxs = world.Maxs;

            if (!(maxs.X > world.Mins.X && maxs.Y > world.Mins.Y && maxs.Z > world.Mins.Z))
                return false;

            origin = world.Mins;

            if (EdgePhase(existing, x: true) is float phaseX && EdgePhase(existing, x: false) is float phaseY)
                origin = new BspFile.Vector3(LatticeStart(world.Mins.X, phaseX), LatticeStart(world.Mins.Y, phaseY), world.Mins.Z);

            return true;
        }

        /// <summary>
        /// The first node position at or below <paramref name="min"/> that puts the edges of the areas
        /// built around nodes - half a step either side - on <paramref name="edgePhase"/> plus a multiple
        /// of the step. Less than one step outside the world, where its column simply finds no floor;
        /// the grid's other end still reaches the maximum.
        /// </summary>
        internal static float LatticeStart(float min, float edgePhase)
        {
            float nodePhase = edgePhase + StepSize / 2f;
            return MathF.Floor((min - nodePhase) / StepSize) * StepSize + nodePhase;
        }

        /// <summary>
        /// Where along one axis, modulo a step, most of a mesh's area edges sit - or null for no mesh.
        /// Counted in quarter units, ties going to the smaller phase, so the answer is the same however
        /// the areas are ordered.
        /// </summary>
        internal static float? EdgePhase(IReadOnlyList<NavArea> areas, bool x)
        {
            if (areas.Count == 0)
                return null;

            const int Buckets = (int)(StepSize * 4);
            var counts = new int[Buckets];

            void Count(float edge)
            {
                float phase = edge % StepSize;
                if (phase < 0) phase += StepSize;

                counts[(int)MathF.Round(phase * 4) % Buckets]++;
            }

            foreach (var area in areas)
            {
                var b = NavGeometry.GetBounds(area);

                Count(x ? b.MinX : b.MinY);
                Count(x ? b.MaxX : b.MaxY);
            }

            int best = 0;
            for (int i = 1; i < Buckets; i++)
            {
                if (counts[i] > counts[best])
                    best = i;
            }

            return best / 4f;
        }

        /// <summary>
        /// The sampled world: grid coordinates, floor heights per column, and standability. Results are
        /// cached because the flood revisits the same column from several directions, and a column costs
        /// a full set of traces to resolve.
        ///
        /// **The caches live in one array with an entry per grid column**, not in dictionaries. They
        /// were three ConcurrentDictionaries - surfaces by column, clearance by column and exact height,
        /// passages by cell - and the parallel frontier hammered them from every core: on the benchmark
        /// maps two thirds of the sampling stage's CPU went to spinning on their locks, and the stage ran
        /// barely four times faster on eight threads than on one. Their entries were also heap nodes
        /// that lived for the whole stage, so the GC copied every one of them through each generation.
        ///
        /// Each part of a column's entry is filled lock-free, with a compare-exchange: whoever works it
        /// out first publishes it, and anyone who raced them and lost throws their copy away and uses
        /// the published one. That is safe because every cached value depends only on its key - which
        /// column, and which floor of it - and on the world's geometry, which nothing writes to while the
        /// flood runs; nothing else the traces read is shared or remembered between calls. Two threads
        /// that both resolve a column get the same floors, and two that both judge a floor get the same
        /// clearance, so the race costs the duplicated work and nothing else, and every reader sees the
        /// one value that won.
        /// </summary>
        private sealed class World(BspVisibility vis, BspFile.Vector3 mins, BspFile.Vector3 maxs)
        {
            public int Columns { get; } = Extent(mins.X, maxs.X);
            public int Rows { get; } = Extent(mins.Y, maxs.Y);

            private static int Extent(float min, float max) => (int)MathF.Ceiling((max - min) / StepSize);

            /// <summary>Each column's cached state, by <c>gy * Columns + gx</c>.</summary>
            private readonly Column[] columns = new Column[checked(Extent(mins.X, maxs.X) * Extent(mins.Y, maxs.Y))];

            /// <summary>
            /// Everything cached about one grid column: its floors, the clearance of each, and the steps
            /// the flood swept out of it. A struct in the one array, so a column costs no object of its
            /// own - only its floors, when it has any, and its passages.
            /// </summary>
            private struct Column
            {
                /// <summary>
                /// The column's floors, top down; null until resolved. Shared with every caller, so
                /// never written to.
                /// </summary>
                public Surface[]? Surfaces;

                /// <summary>
                /// <see cref="ClearanceAt"/> for each of <see cref="Surfaces"/>, two bits apiece by
                /// index: zero until judged, then the answer plus one. A column has at most
                /// <see cref="MaxFloors"/> floors, so sixteen pairs of bits hold them all. Set with a
                /// compare-exchange that only ever fills an empty pair, so the first answer stored for
                /// a floor is the only one ever read.
                /// </summary>
                public uint Clearance;

                /// <summary>The newest of the column's <see cref="Passage"/> records, pushed lock-free.</summary>
                public Passage? Passages;
            }

            /// <summary>The most floors one column is searched for.</summary>
            private const int MaxFloors = 16;

            /// <summary>
            /// The steps out of one expanded cell that passed <see cref="CanReach"/>, chained to the
            /// column's previous record. <see cref="Band"/> is the cell's key within its column.
            /// </summary>
            private sealed class Passage(int band, float fromZ, (int Dx, int Dy, float Z)[] steps)
            {
                public readonly int Band = band;
                public readonly float FromZ = fromZ;
                public readonly (int Dx, int Dy, float Z)[] Steps = steps;
                public Passage? Next;
            }

            private bool InGrid(int gx, int gy) => gx >= 0 && gy >= 0 && gx < Columns && gy < Rows;

            /// <summary>A column's cached state. The column must be <see cref="InGrid"/>.</summary>
            private ref Column ColumnAt(int gx, int gy) => ref columns[gy * Columns + gx];

            /// <summary>
            /// A column's floors, resolving them if nobody has yet. Lock-free: the first thread to
            /// publish them wins, and a thread that raced it adopts the winner's.
            /// </summary>
            private Surface[] FloorsOf(ref Column column, int gx, int gy)
            {
                if (Volatile.Read(ref column.Surfaces) is { } cached)
                    return cached;

                var fresh = FindSurfaces(mins.X + gx * StepSize, mins.Y + gy * StepSize);

                return Interlocked.CompareExchange(ref column.Surfaces, fresh, null) ?? fresh;
            }

            public bool TryCell(float x, float y, float z, out Cell cell)
            {
                int gx = (int)MathF.Round((x - mins.X) / StepSize);
                int gy = (int)MathF.Round((y - mins.Y) / StepSize);
                cell = new Cell(gx, gy, z);

                return InGrid(gx, gy);
            }

            /// <summary>The world position of a sampled cell.</summary>
            public BspFile.Vector3 PositionOf(int gx, int gy, float z)
                => new(mins.X + gx * StepSize, mins.Y + gy * StepSize, z);

            /// <summary>
            /// A seed moved onto the floor of its own column: the first floor met coming down from
            /// <paramref name="above"/> over it, no further than <paramref name="below"/> under it.
            ///
            /// The first floor or none, rather than the first standable one. A floor that cannot be
            /// stood on is still what the seed would land on, and looking past it would set the seed
            /// down in whatever is underneath - the room below a steep roof. When there is no floor to
            /// land on, the seed comes back as it was, at its raw height, which is how every seed was
            /// used before this existed.
            /// </summary>
            public Seed OntoFloor(Cell seed, float above, float below)
            {
                foreach (var surface in FloorsIn(seed.Gx, seed.Gy))
                {
                    float z = surface.Position.Z;

                    // Top down, so everything above the window comes first and everything after the
                    // first floor below it can be skipped.
                    if (z > seed.Z + above)
                        continue;

                    if (z < seed.Z - below)
                        break;

                    return IsStandable(seed.Gx, seed.Gy, z)
                        ? new Seed(seed with { Z = z }, OnFloor: true)
                        : new Seed(seed, OnFloor: false);
                }

                return new Seed(seed, OnFloor: false);
            }

            /// <summary>
            /// Whether a walker could get from one sampled cell to a floor in the column beside it,
            /// swept as a body rather than inferred from the two ends.
            ///
            /// Deliberately uncached, unlike the column lookups around it. A cell is expanded once - the
            /// visited set sees to that - so each directed edge is asked about exactly once, and a cache
            /// keyed on a pair of cells would cost more to maintain than the single sweep it saves.
            /// </summary>
            public bool CanReach(Cell from, int gx, int gy, float z)
                => Traversability.CanStep(vis,
                    PositionOf(from.Gx, from.Gy, from.Z), PositionOf(gx, gy, z));

            /// <summary>
            /// Records the steps out of an expanded cell that passed <see cref="CanReach"/>, by grid
            /// offset and the exact destination height. One record per cell the flood expanded - the
            /// visited set guarantees that is once - and usually one step per direction.
            ///
            /// Kept on the cell's column, pushed onto its chain with a compare-exchange: two cells of
            /// one column can be expanded by two threads in the same level. A cell outside the grid has
            /// no column, and nothing records it; no node <see cref="Passed"/> is asked about lies
            /// outside the grid, so nothing is lost.
            /// </summary>
            public void RecordPassages(Cell from, List<(int Dx, int Dy, float Z)> steps)
            {
                if (!InGrid(from.Gx, from.Gy))
                    return;

                ref var column = ref ColumnAt(from.Gx, from.Gy);
                var record = new Passage(Band(from.Z), from.Z, [.. steps]);

                do record.Next = Volatile.Read(ref column.Passages);
                while (Interlocked.CompareExchange(ref column.Passages, record, record.Next) != record.Next);
            }

            /// <summary>
            /// Whether the flood already swept exactly this step and found it clear.
            ///
            /// Both ends compared exactly, not by the quantised cell key. The key rounds heights to
            /// eight units, so the cell the flood expanded under a key need not be the node now asking:
            /// a seed is expanded at its raw height - a ladder top, a lift stop - and a node can sit on a
            /// floor a few units from it. Matching on the key alone reused a sweep made from a
            /// different height, and changed which links were made. Exact heights are safe to compare
            /// because both sides come from the same cached column of surfaces; anything that does not
            /// match is simply swept again.
            /// </summary>
            public bool Passed(int gx, int gy, float z, int dx, int dy, float toZ)
            {
                if (!InGrid(gx, gy))
                    return false;

                // The newest record under the cell's key, as the dictionary this replaced kept it.
                int band = Band(z);
                var entry = Volatile.Read(ref ColumnAt(gx, gy).Passages);

                while (entry is not null && entry.Band != band)
                    entry = entry.Next;

                if (entry is null || entry.FromZ != z)
                    return false;

                foreach (var step in entry.Steps)
                    if (step.Dx == dx && step.Dy == dy && step.Z == toZ)
                        return true;

                return false;
            }

        /// <summary>
        /// The floor heights in a column, read straight off the cached surfaces.
        ///
        /// This used to copy them into a fresh float[] on every call, and it is called eight times per
        /// cell the flood expands: four in <see cref="Neighbours"/> and four more in
        /// <see cref="Shadowed"/>, for the same four columns. The surfaces themselves are already
        /// cached, so the array was pure garbage generated at the busiest point in the sampler, on
        /// every core at once.
        ///
        /// Returning the cached array and letting callers read Position.Z costs nothing and allocates
        /// nothing. The array is the cache's own, so it must not be written to; every caller only reads.
        /// </summary>
        public Surface[] FloorsIn(int gx, int gy) => SurfacesIn(gx, gy);

            /// <summary>
            /// Every floor in a column with the normal of each, resolved in the same pass that finds it.
            ///
            /// Computing the normal here rather than as a separate query is the difference between it
            /// being free and costing a second full trace per sample - which, measured, was a nine-fold
            /// slowdown for less coverage.
            /// </summary>
            public Surface[] SurfacesIn(int gx, int gy)
                => InGrid(gx, gy) ? FloorsOf(ref ColumnAt(gx, gy), gx, gy) : [];

            /// <summary>A sampled floor: where it is, which way it faces, and whether it is drawn.</summary>
            public readonly record struct Surface(
                BspFile.Vector3 Position, BspFile.Vector3 Normal, bool Nodraw);

            /// <summary>
            /// Every floor surface in a column, top down - a road grate over a sewer being the case
            /// that motivated getting this right. The walk itself lives in
            /// <see cref="BspVisibility.EnumerateFloors"/>, which documents why it is not built out of
            /// Valve's <c>GetGroundHeight</c> despite that being the obvious-looking reuse.
            /// </summary>
            private Surface[] FindSurfaces(float x, float y)
            {
                Span<BspVisibility.FloorSample> samples = stackalloc BspVisibility.FloorSample[MaxFloors];
                int count = vis.EnumerateFloors(x, y, maxs.Z, mins.Z, samples);

                if (count == 0)
                    return [];

                var found = new Surface[count];
                for (int i = 0; i < count; i++)
                {
                    found[i] = new Surface(
                        new BspFile.Vector3(x, y, samples[i].Z), samples[i].Normal, samples[i].Nodraw);
                }

                return found;
            }

            /// <summary>
            /// Whether a person fits standing here, on ground level enough to stand on.
            ///
            /// Both halves matter. Headroom alone lets the flood climb the face of a wall, because a
            /// vertical surface has all the clearance in the world above it; the local slope test is
            /// what keeps it on ground rather than on geometry that merely has sky above it.
            /// </summary>
            /// <summary>Whether a player can occupy this sample at all, standing or crouched.</summary>
            public bool IsStandable(int gx, int gy, float z) => ClearanceAt(gx, gy, z) != Clearance.None;

            /// <inheritdoc cref="Clearance"/>
            public Clearance ClearanceAt(int gx, int gy, float z)
            {
                // Keyed on the exact height, not the eight-unit bucket the visited set uses. Two floors of
                // one column in the same bucket can have different answers - a tread and the landing a
                // few units under it, one with room to stand and one without - and a bucketed cache
                // handed both whichever answer was computed first, which on a parallel flood depends on
                // thread timing.
                //
                // So the cache has a slot per floor of the column, and a height is matched to its floor
                // bit for bit. Every height the flood asks about is one of the column's own sampled
                // floors, so the slots serve every repeat; any other height - which only the test seam
                // asks about - is simply worked out each time, which gives the same answer.
                if (!InGrid(gx, gy))
                    return Judge(gx, gy, z);

                ref var column = ref ColumnAt(gx, gy);
                var floors = FloorsOf(ref column, gx, gy);
                int bits = BitConverter.SingleToInt32Bits(z);
                int floor = 0;

                while (floor < floors.Length && BitConverter.SingleToInt32Bits(floors[floor].Position.Z) != bits)
                    floor++;

                if (floor == floors.Length || floor >= MaxFloors)
                    return Judge(gx, gy, z);

                int shift = floor * 2;
                uint word = Volatile.Read(ref column.Clearance);
                uint known = (word >> shift) & 3u;

                if (known != 0)
                    return (Clearance)(known - 1);

                uint judged = (uint)Judge(gx, gy, z) + 1;

                // Another floor of the column may be filled in between the read and the exchange, which
                // fails it without touching this floor's bits; read again and retry until this floor's
                // pair is either filled by us or found filled by someone else.
                while (true)
                {
                    uint seen = Interlocked.CompareExchange(ref column.Clearance, word | judged << shift, word);

                    if (seen == word)
                        return (Clearance)(judged - 1);

                    word = seen;
                    known = (word >> shift) & 3u;

                    if (known != 0)
                        return (Clearance)(known - 1);
                }
            }

            /// <summary><see cref="ClearanceAt"/> worked out from the geometry, uncached.</summary>
            private Clearance Judge(int gx, int gy, float z)
            {
                float x = mins.X + gx * StepSize;
                float y = mins.Y + gy * StepSize;

                // GenerationMask, not the sight-only default: headroom is asking whether a player's
                // body fits here, and a grate blocks a body while correctly not blocking a bot's sight.
                // Kept as a line rather than the generation hull, against expectation. Swapping this
                // for a zero-length sweep of NavTraceMins/Maxs - which is what Valve's
                // FindGroundForNode checks - measured clearly worse: gm_construct's isolated areas went
                // 46 -> 321, rp_downtown_meowy's 2,033 -> 3,390, coverage 98.1% -> 97.7% and stairs 4
                // -> 0. It became *more* permissive, not less, and fragmented the mesh.
                //
                // That was originally blamed on the hull sweep not consulting displacements. It was not
                // the reason, or not the whole one: displacement sweeping now exists
                // (BspDisplacements.TryTraceHull, validated to agree with a line trace on 99.99% of
                // 20,000 random segments), the experiment was repeated, and it still fails - neutral on
                // gm_construct but taking rp_downtown_meowy from 20,921 areas to 28,195 and its isolated
                // areas from 967 to 3,746.
                //
                // The actual reason is that this is a *point* question and a sweep is a segment
                // algorithm. Asking for clearance at one spot means a zero-length sweep, and a segment
                // of no length is degenerate for the brush clipper the same way a zero-extent box is
                // degenerate against a triangle: entry and exit coincide and the overlap frequently
                // registers as nothing at all. It fails open, which is why the mesh grew rather than
                // shrank. A hull is the right tool for "can a body get from here to there", which is
                // what Traversability.CanStep asks and now gets a correct answer to; it is the wrong
                // tool for "is there room right here" until the degenerate case is handled properly.
                // Headroom first, then the ground test, because the order is what it costs. The headroom
                // line is one trace; IsLevelEnough is four floor probes, each of which is a descending
                // sweep. A sample with no room above it at all is the common rejection, so paying one
                // trace to rule it out before paying four is worth the slightly awkward shape.
                //
                // A line starting inside a brush is blocked; one starting inside a prop crosses nothing
                // until it leaves, so the foot of the line is asked about props first. Without that, a
                // sample under a prop's underside - or on floor the prop stands in - had all the room
                // in the world wherever the prop was taller than a player.
                var foot = new BspFile.Vector3(x, y, z + 2f);
                bool buried = vis.IsInsideProp(foot, BspVisibility.GenerationMask);

                bool stand = !buried && vis.IsLineClear(
                    foot,
                    new BspFile.Vector3(x, y, z + RequiredHeadroom),
                    BspVisibility.GenerationMask);

                bool crouch = stand || !buried && vis.IsLineClear(
                    foot,
                    new BspFile.Vector3(x, y, z + NavConstants.HumanCrouchHeight),
                    BspVisibility.GenerationMask);

                // Two gates, and which one applies depends on how much room there is.
                //
                // Standing ground is judged by the surface normal alone - `nav_slope_limit`, Valve's own
                // rule, read off the normal that finding the floor already produced. That is both more
                // correct than inferring the slope from four neighbouring heights and very much cheaper:
                // the neighbour probe costs four descending sweeps per sample, and dropping it for the
                // common case took generation on gm_construct from 4.7s to 3.3s while *improving* how
                // closely areas sit on the ground (median error 0.7 -> 0.3).
                //
                // Crouch-height ground keeps the old neighbour probe as well. The normal test on its own
                // is too permissive here, because a low ceiling is exactly what you find over the ragged
                // little nooks the neighbour probe exists to reject - under a prop, behind a pipe, in the
                // gap between two crates. With the normal test alone gm_construct produced 431 crouch
                // areas against the 13 in the engine's own mesh. It is only paid on samples that already
                // failed the standing test, which is a small minority, so the speed-up survives.
                bool walkable = IsWalkableGround(gx, gy, z)
                                && (stand || IsLevelEnough(x, y, z) && CrouchingBodyFits(x, y, z));

                var result = !crouch || !walkable
                    ? Clearance.None
                    : stand ? Clearance.Stand : Clearance.Crouch;

                // Room to stand in a death pit is not somewhere to stand. Refused here, where every way
                // into the flood is decided - neighbours, seeds and ladder and lift stops all ask - so
                // the ground under a kill volume gets no node and no area, and nothing is linked into it
                // later because there is nothing there to link. Asked last because it is the rarest
                // refusal, and free on the many maps with no kill volume at all.
                if (result != Clearance.None && vis.IsInKillVolume(x, y, z))
                    result = Clearance.None;

                return result;
            }

            /// <summary>
            /// Whether the ground here is shallow enough to walk on, read straight off the surface
            /// normal the way `nav_slope_limit` does.
            ///
            /// This replaces probing four neighbouring columns and comparing heights, which was an
            /// inference about the surface rather than a measurement of it - wrong at every edge,
            /// several traces more expensive, and with a threshold that had to be tuned by hand.
            /// Checked against Valve's own gm_construct mesh, 97.4% of its areas sit on ground passing
            /// this test, which is what an engine-made mesh should look like.
            /// </summary>
            private bool IsWalkableGround(int gx, int gy, float z)
            {
                foreach (var surface in SurfacesIn(gx, gy))
                {
                    if (MathF.Abs(surface.Position.Z - z) > NavNodeGrid.HeightGranularity)
                        continue;

                    // Nodraw faces count as ground, as they do for the engine's nav_generate.
                    //
                    // They used to be refused, on the reasoning that mappers nodraw only what nothing
                    // will ever see, and that this sampler - which also seeds from ladder tops and lift
                    // stops - could reach such places where the engine's spawn-rooted flood could not.
                    // Since the flood sweeps a body between samples it no longer walks through thin walls
                    // into sealed space, and the guard cost far more than it saved: Valve puts nodraw
                    // collision under non-solid prop floors, so 20% of pl_badwater's ground and everything
                    // beyond it went missing (9% of Valve's routes, 97% without the guard), while on
                    // gm_construct the mesh came out byte-identical either way.
                    return surface.Normal.Z >= NavConstants.SlopeLimit;
                }

                return false;
            }

            /// <summary>
            /// Whether a crouching player's body fits between the floor and the ceiling here - the
            /// whole 32 unit footprint, not just the line straight up from the sample.
            ///
            /// The headroom line is infinitely thin, and under a low ceiling that is not the same
            /// question. Crouch-only ground is by definition somewhere the ceiling is already within a
            /// few units of the head, so anything closing in beside the sample - a slot between two
            /// walls, the underside of a staircase, a sloping rock face - can leave the line clear and
            /// no room for a body. Across the eight TF2 maps 26 crouch areas off Valve's ground had no
            /// room for a crouching body anywhere in them.
            ///
            /// The body may stand anywhere in the sample's own cell, up to half a step off it in each
            /// direction, not only centred on it. A crawlspace under a sloping ceiling is a wedge, and
            /// the node nearest its low side has the slope within 16 units on one side: koth_viaduct's
            /// mirrored pair of crouch spots are that shape, and Valve marks them crouch. Asking
            /// for a centred body lost them, and one on cp_granary and one on cp_badlands, along with a
            /// tenth of a point of coverage on each map, for the sake of the few ledges a body only fits
            /// on by its edge.
            ///
            /// The sweep runs upward from half a step, as Traversability.CanStep does - anything lower
            /// is stepped over, not crouched under - to the crouching height. It is a sweep with length
            /// rather than a point query, so the degenerate case the headroom line avoids does not
            /// arise; a box that starts in solid fails it as surely as one that hits the ceiling. Only
            /// paid on crouch-only samples, after every cheaper test has passed, and the centred body
            /// is tried first because it is the one that usually fits.
            /// </summary>
            private bool CrouchingBodyFits(float x, float y, float z)
            {
                const float Half = NavConstants.HalfHumanWidth;
                const float Lift = NavConstants.StepHeight / 2f;
                const float Shift = StepSize / 2f;

                foreach (var (dx, dy) in BodyShifts)
                {
                    float bx = x + dx * Shift, by = y + dy * Shift;

                    bool hit = vis.TryTraceHull(
                        new BspFile.Vector3(bx, by, z + Lift),
                        new BspFile.Vector3(bx, by, z + NavConstants.HumanCrouchHeight),
                        new BspFile.Vector3(-Half, -Half, 0f), new BspFile.Vector3(Half, Half, 0f),
                        BspVisibility.GenerationMask, out float fraction, out _, out bool startSolid);

                    // Start-solid is refused whether or not the sweep reports a hit. A plate that
                    // begins inside a brush and rises out of it enters nothing, so the sweep says "no
                    // hit", and that used to be taken as a fit: a body half inside a wall or a crate
                    // beside the sample passed as long as whatever it started in ended below the
                    // crouching height. On the twelve benchmark maps that was 182 crouch samples, up to
                    // 81 on one map and none on five - cp_dustbowl's row along the foot of a 48 unit
                    // block under sloping terrain, with no room for a body anywhere in the cell, is the
                    // typical one. None of the ones checked lay under an area of the reference meshes.
                    //
                    // Not relaxed for ground the body would stand on, though a plate lifted half a
                    // step does start inside a steep enough brush ramp. Terrain has always been
                    // refused here for exactly that: a plate overlapping a displacement reports a hit
                    // at fraction zero, not a miss, so a crouch sample on a terrain slope never got
                    // this pass. Lifting a start-solid plate to a full step and asking again was
                    // measured: it kept about two thirds of them, brush ramps under gm_construct among
                    // them, but also let in some 400 crouch samples on terrain slopes, 350 of them on
                    // the two RP maps, that had always been refused.
                    if (!startSolid && (!hit || fraction >= 1f))
                        return true;
                }

                return false;
            }

            /// <summary>The centre first, then half a step along each axis and each diagonal.</summary>
            private static readonly (int Dx, int Dy)[] BodyShifts =
                [(0, 0), (1, 0), (-1, 0), (0, 1), (0, -1), (1, 1), (1, -1), (-1, 1), (-1, -1)];

            /// <summary>
            /// Whether the surface immediately around a point is close to level. Probes a short way out
            /// on each axis - far enough to catch a slope, near enough to stay on the same surface.
            /// </summary>
            private bool IsLevelEnough(float x, float y, float z)
            {
                // Shrunk from 10 after measuring on a real map with narrow interior stairs
                // (rp_downtown_meowy): a probe reaching 10 units out from a sample on one tread lands
                // past its edge and into the riser of the next step often enough to cost real coverage -
                // 6 recovered 7.6% more areas there with no cost to shape or solid overlap (aspect p90
                // unchanged, solid-touching areas 4.1% -> 3.9%). Neutral on gm_construct's displacement
                // terrain, the map the original 10 was tuned against - 2,468 areas against 2,475, the
                // same handful of standability misses either way. This does not fully explain the
                // fragmented stair coverage reported in game; it is a measured improvement, not a fix
                // for that specific complaint.
                const float Reach = 6f;
                const float Tolerance = NavConstants.StepHeight;

                // An edge is normal ground, not a disqualification. Requiring floor on all four sides
                // rejects every ledge, walkway and stair lip - and because a rejected cell also stops
                // the flood passing through it, that walls off whatever lies beyond. Measured on
                // gm_construct, 214 of 258 missed areas were standable ground the flood simply could
                // not reach. Only a cell with nothing around it at all is a pillar rather than an edge.
                // A single outlier neighbour used to veto the whole point outright, which was
                // inconsistent with the tolerance missing floor already gets above - and it landed
                // hardest exactly where a staircase most needs to connect: the top and bottom, where a
                // flight meets a landing. Traced one such case to ground on rp_downtown_meowy: the tread
                // surfaces themselves were already accepted correctly (flat, all four neighbours within
                // a couple of units), but the landing at the top was rejected because one of its four
                // probes - six units off, at a decorative overlap sitting on the same footprint - landed
                // 72 units higher, and Source's own stairs routinely put an unrelated feature that close
                // without it meaning anything about the tread underneath.
                //
                // Tolerating up to two mismatched neighbours (not just missing ones) recovered most of
                // what tolerating one did on the same map - stairs correctly marked 25 to 67, 19.6% more
                // area coverage overall - for a solid-overlap cost on gm_construct of 0.07% to 0.25% of
                // sampled footprint. That is a real cost, not a free change, but it is still under a
                // third of what solid overlap measured before this session's clipping work (0.71%), and
                // the map that motivated it made the coverage loss the more visible problem in practice.
                const int MaxMismatch = 2;

                // Each probe starts under a crouching player's head, not a standing one's. The answer only
                // counts for a sample with crouching room and no more - ClearanceAt settles standing
                // ground on the normal alone - so the ceiling over it sits somewhere between 55 and 71
                // units up, and a probe started at 71 began inside it. It then found the
                // ceiling's own solid as the "floor", 60-odd units above the sample, on all four sides,
                // and every crouch-only sample came back as broken ground: gm_construct made no crouch
                // area at all against 13 in the engine's mesh. Started just under 55, the probes find
                // the floor beside the sample as they were meant to. gm_construct then gets 7 crouch
                // areas, every one of them at the two places the engine marks crouch, and covers 98.4%
                // of the engine's reachable ground rather than 98.1%, with no more ground the engine
                // does not have. rp_downtown_tits_v25 goes from 40 crouch areas to 193, under low
                // ceilings, stairs and props.
                const float ProbeTop = NavConstants.HumanCrouchHeight - 1f;

                int missing = 0;
                int mismatched = 0;

                foreach (var (dx, dy) in Offsets(Reach))
                {
                    if (!StairMarker.TryFindFloor(vis, x + dx, y + dy, z + ProbeTop,
                            ProbeTop + Tolerance * 2f, out float nz))
                    {
                        missing++;
                        continue;
                    }

                    if (MathF.Abs(nz - z) > Tolerance)
                        mismatched++;
                }

                return missing < 4 && mismatched <= MaxMismatch;
            }
        }

        public sealed class ReachReport
        {
            public bool StartHasFloor;
            public bool StartStandable;
            public int LocalComponentSize;
            public float MinZ = float.MaxValue, MaxZ = float.MinValue;
            public readonly List<string> DeadEnds = [];
            public readonly List<string> Notes = [];

            /// <summary>
            /// The single biggest one-way step found on the shortest path back to the lowest point
            /// reached - a climb this search could descend through (up to 200 units at once) but which
            /// an upward flood starting from ground could not, since it may only climb 58 at a time.
            /// A value over that cap is the concrete answer to "why didn't the flood reach this": not a
            /// bug, a real cliff, and whatever is on the other side needs a ladder or a lift, not a
            /// bigger climb allowance.
            /// </summary>
            public float LargestOneWayDrop;
            public string? LargestOneWayDropAt;
        }

        /// <summary>
        /// Floods locally from one point, using the exact same rules the real generator does, and reports
        /// the shape of what it finds - answering "is this point cut off, and if so where" for a miss
        /// the coverage numbers alone cannot explain.
        ///
        /// Bounded to a box around the start rather than the whole map: this is meant to be read, not to
        /// re-run the entire flood, and a miss that is reachable at all is reachable within a few hundred
        /// units of itself or it would not read as one connected structure in game either.
        /// </summary>
        public static ReachReport DiagnoseReach(BspVisibility vis, BspFile bsp, BspFile.Vector3 start,
            float radius = 800f)
        {
            var report = new ReachReport();

            if (!TryGetLattice(bsp, [], out var mins, out var maxs))
            {
                report.Notes.Add("BSP has no world model bounds");
                return report;
            }

            var world = new World(vis, mins, maxs);

            if (!world.TryCell(start.X, start.Y, start.Z, out var startCell))
            {
                report.Notes.Add("start point is outside the sampled bounds");
                return report;
            }

            bool foundFloor = false;
            float floorZ = start.Z;
            foreach (var surface in world.FloorsIn(startCell.Gx, startCell.Gy))
            {
                if (MathF.Abs(surface.Position.Z - start.Z) > 48f) continue;
                foundFloor = true;
                floorZ = surface.Position.Z;
                break;
            }

            report.StartHasFloor = foundFloor;
            if (!foundFloor)
            {
                report.Notes.Add("no floor sampled within 48 units of the given Z at this column");
                return report;
            }

            startCell = new Cell(startCell.Gx, startCell.Gy, floorZ);
            report.StartStandable = world.IsStandable(startCell.Gx, startCell.Gy, floorZ);

            int radiusCells = (int)(radius / StepSize);
            var visited = new HashSet<(int, int, int)>();
            var parent = new Dictionary<(int, int, int), Cell>();
            var frontier = new Queue<Cell>();

            visited.Add(Key(startCell));
            frontier.Enqueue(startCell);

            int deadEndsLogged = 0;
            Cell lowest = startCell;
            var neighbours = new List<Cell>();
            var passed = new List<(int Dx, int Dy, float Z)>();

            while (frontier.Count > 0)
            {
                var cell = frontier.Dequeue();

                report.MinZ = MathF.Min(report.MinZ, cell.Z);
                report.MaxZ = MathF.Max(report.MaxZ, cell.Z);
                if (cell.Z < lowest.Z) lowest = cell;

                bool anyNeighbour = false;

                neighbours.Clear();
                Neighbours(world, cell, neighbours, passed);

                foreach (var neighbour in neighbours)
                {
                    if (Math.Abs(neighbour.Gx - startCell.Gx) > radiusCells ||
                        Math.Abs(neighbour.Gy - startCell.Gy) > radiusCells)
                        continue;

                    anyNeighbour = true;

                    if (visited.Add(Key(neighbour)))
                    {
                        parent[Key(neighbour)] = cell;
                        frontier.Enqueue(neighbour);
                    }
                }

                if (!anyNeighbour && deadEndsLogged < 10)
                {
                    deadEndsLogged++;
                    report.DeadEnds.Add(
                        $"({mins.X + cell.Gx * StepSize:F0} {mins.Y + cell.Gy * StepSize:F0} {cell.Z:F0}) " +
                        "- no standable, in-reach neighbour in any direction");
                }
            }

            report.LocalComponentSize = visited.Count;

            // Walk back from the lowest point reached to the start, over the same edges the search
            // actually used, and report the sharpest single step - the one an upward flood would have
            // had to climb in one 25-unit stride to get this far by the same route.
            var at = lowest;
            while (parent.TryGetValue(Key(at), out var back))
            {
                float drop = at.Z - back.Z;
                if (MathF.Abs(drop) > report.LargestOneWayDrop)
                {
                    report.LargestOneWayDrop = MathF.Abs(drop);
                    report.LargestOneWayDropAt =
                        $"({mins.X + back.Gx * StepSize:F0} {mins.Y + back.Gy * StepSize:F0} {back.Z:F0}) " +
                        $"-> ({mins.X + at.Gx * StepSize:F0} {mins.Y + at.Gy * StepSize:F0} {at.Z:F0})  " +
                        $"({drop:F0} units over one {StepSize:F0} unit step)";
                }

                at = back;
            }

            return report;
        }
    }
}
