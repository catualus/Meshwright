using System.Linq;
using Meshwright;
using Xunit;

namespace Meshwright.Tests
{
    /// <summary>
    /// That an area the engine would mark blocked on load is found before the mesh is written, and
    /// given a shape the engine does not block.
    ///
    /// The engine puts a thin box at the middle of every area, half a standing body up, and blocks the
    /// area when the box starts in something solid. Each world here is flat ground with one thing
    /// standing on it or hanging over it.
    /// </summary>
    public class BlockedAreaTests
    {
        private static (BspFile.Vector3, BspFile.Vector3) Box(float x0, float y0, float z0, float x1, float y1, float z1)
            => (new BspFile.Vector3(x0, y0, z0), new BspFile.Vector3(x1, y1, z1));

        private static AreaClipper.Result Unblock(NavFile nav, BspVisibility vis, uint firstGeneratedId = 1)
        {
            var clip = new AreaClipper.Result();
            clip.Unblocked = BlockedAreas.Unblock(nav, vis, firstGeneratedId, clip);
            return clip;
        }

        [Theory]
        [InlineData(10f, 1f)]
        [InlineData(25f, 7.5f)]
        [InlineData(42f, 16f)]
        [InlineData(400f, 16f)]
        public void TheBoxIsHalfABodyOrTheAreaLessItsMargin(float size, float half)
            => Assert.Equal(half, BlockedAreas.HalfExtent(size));

        [Fact]
        public void AnAreaOnOpenGroundIsNotBlocked()
            => Assert.False(BlockedAreas.IsBlocked(TestWorlds.Ground(), TestWorlds.Area(1, 0, 0, 25, 25, 0)));

        /// <summary>
        /// The case the generator could not see: the line straight up through the middle is clear, and
        /// what the box meets is beside it.
        /// </summary>
        [Fact]
        public void SomethingBesideTheMiddleBlocksIt()
        {
            // The middle is x = 12.5 and the box reaches 5 to 20; the post starts at 16.
            var vis = StartSolidTests.Boxes(Box(16, -50, 0, 60, 50, 200));

            Assert.True(BlockedAreas.IsBlocked(vis, TestWorlds.Area(1, 0, 0, 25, 25, 0)));
        }

        /// <summary>The box is half a unit thick at 35.5, so what is under it or over it does not count.</summary>
        [Theory]
        [InlineData(20f, 35f, false)]
        [InlineData(30f, 40f, true)]
        [InlineData(37f, 60f, false)]
        public void OnlyWhatIsAtTheBoxHeightBlocks(float bottom, float top, bool blocked)
        {
            var vis = StartSolidTests.Boxes(Box(-50, -50, bottom, 50, 50, top));

            Assert.Equal(blocked, BlockedAreas.IsBlocked(vis, TestWorlds.Area(1, 0, 0, 25, 25, 0)));
        }

        [Fact]
        public void TheEdgeNearestTheObstacleIsPulledBack()
        {
            var vis = StartSolidTests.Boxes(Box(16, -50, 0, 60, 50, 200));
            var nav = new NavFile();
            nav.Areas.Add(TestWorlds.Area(1, 0, 0, 25, 25, 0));

            var clip = Unblock(nav, vis);
            var after = NavGeometry.GetBounds(nav.Areas[0]);

            Assert.Equal(1, clip.Unblocked!.Blocked);
            Assert.Equal(1, clip.Unblocked.Pulled);
            Assert.False(BlockedAreas.IsBlocked(vis, nav.Areas[0]));

            // Only the east edge moved, and only as far as leaves the box clear of the post.
            Assert.Equal((0f, 0f, 25f), (after.MinX, after.MinY, after.MaxY));
            Assert.InRange(after.MaxX, 20f, 21f);

            // And the relink is told, with the footprint the links were made on.
            Assert.Contains(1u, clip.Reshaped);
            Assert.Equal(25f, clip.Before[1].MaxX);
        }

        /// <summary>
        /// A post in the middle of a long area: pulling an edge back would throw away half of it, so it
        /// is cut through the post and each half pulled back from it.
        /// </summary>
        [Fact]
        public void ALongAreaIsSplitAtAnObstacleInItsMiddle()
        {
            var vis = StartSolidTests.Boxes(Box(94, 19, 0, 106, 31, 200));
            var nav = new NavFile();

            var long_ = TestWorlds.Area(1, 0, 0, 200, 50, 0);
            var west = TestWorlds.Area(2, -50, 0, 0, 50, 0);
            var east = TestWorlds.Area(3, 200, 0, 250, 50, 0);
            var north = TestWorlds.Area(4, 120, -50, 180, 0, 0);

            long_.Connections[NavGeometry.West].Add(2);
            long_.Connections[NavGeometry.East].Add(3);
            long_.Connections[NavGeometry.North].Add(4);
            west.Connections[NavGeometry.East].Add(1);
            east.Connections[NavGeometry.West].Add(1);
            north.Connections[NavGeometry.South].Add(1);

            nav.Areas.AddRange([long_, west, east, north]);

            var clip = Unblock(nav, vis);

            Assert.Equal(1, clip.Unblocked!.Split);
            Assert.Equal(0, clip.Unblocked.Left);
            Assert.Equal(5, nav.Areas.Count);
            Assert.DoesNotContain(nav.Areas, a => BlockedAreas.IsBlocked(vis, a));

            var half = nav.Areas.Single(a => a.Id > 4);

            // The low half keeps the id and the west neighbour; the high half takes everything east.
            Assert.Equal([2u], long_.Connections[NavGeometry.West]);
            Assert.Equal([half.Id], long_.Connections[NavGeometry.East]);
            Assert.Empty(long_.Connections[NavGeometry.North]);
            Assert.Equal([3u], half.Connections[NavGeometry.East]);
            Assert.Equal([1u], half.Connections[NavGeometry.West]);
            Assert.Equal([4u], half.Connections[NavGeometry.North]);

            Assert.Equal([1u], west.Connections[NavGeometry.East]);
            Assert.Equal([half.Id], east.Connections[NavGeometry.West]);
            Assert.Equal([half.Id], north.Connections[NavGeometry.South]);

            // Nearly all the floor is kept: only the strips against the post go.
            float kept = new[] { long_, half }.Sum(a => NavGeometry.GetBounds(a).Width * NavGeometry.GetBounds(a).Depth);
            Assert.True(kept > 0.9f * 200f * 50f, $"kept {kept}");

            Assert.Contains(half.Id, clip.Reshaped);
            Assert.Equal(0, NavIntegrity.Prune(nav).Total);
        }

        /// <summary>Under a shelf that covers all of it, no shape is clear and no body stands: not ground.</summary>
        [Fact]
        public void AnAreaNoShapeClearsAndNoBodyFitsInIsRemoved()
        {
            var vis = StartSolidTests.Boxes(Box(-100, -100, 30, 100, 100, 40));
            var nav = new NavFile();
            var open = TestWorlds.Area(2, 500, 0, 525, 25, 0);
            open.Connections[NavGeometry.West].Add(1);
            nav.Areas.AddRange([TestWorlds.Area(1, 0, 0, 25, 25, 0), open]);

            var clip = Unblock(nav, vis);

            Assert.Equal(1, clip.Unblocked!.Removed);
            Assert.Equal([2u], nav.Areas.Select(a => a.Id));
            Assert.Empty(open.Connections[NavGeometry.West]);
            Assert.DoesNotContain(1u, clip.Reshaped);
        }

        /// <summary>An area someone drew is theirs, blocked or not.</summary>
        [Fact]
        public void AnAreaTheRunDidNotGenerateIsLeftAlone()
        {
            var vis = StartSolidTests.Boxes(Box(16, -50, 0, 60, 50, 200));
            var nav = new NavFile();
            nav.Areas.Add(TestWorlds.Area(1, 0, 0, 25, 25, 0));

            var clip = Unblock(nav, vis, firstGeneratedId: 2);

            Assert.Equal(0, clip.Unblocked!.Blocked);
            Assert.Equal(25f, NavGeometry.GetBounds(nav.Areas[0]).MaxX);
            Assert.Empty(clip.Reshaped);
        }
    }
}
