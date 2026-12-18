using System.IO;
using Meshwright;
using Xunit;

namespace Meshwright.Tests
{
    /// <summary>
    /// That a mesh is written as analysed only while its analysis still describes it.
    ///
    /// The flag tells the engine visibility, cover and encounters are done. A run that changed the areas
    /// without tracing visibility again used to write it back as it read it, so a mesh generated from
    /// scratch with no visibility at all went out marked analysed.
    /// </summary>
    public class AnalysedFlagTests
    {
        private static NavFile Analysed()
        {
            var nav = new NavFile();
            var a = TestWorlds.Area(1, 0, 0, 50, 50, 0);
            var b = TestWorlds.Area(2, 50, 0, 100, 50, 0);
            a.Connections[NavGeometry.East].Add(2);
            b.Connections[NavGeometry.West].Add(1);
            nav.Areas.AddRange([a, b]);
            nav.MarkAnalysed();
            return nav;
        }

        private static NavFile RoundTrip(NavFile nav)
        {
            using var stream = new MemoryStream();
            using (var w = new BinaryWriter(stream, System.Text.Encoding.ASCII, leaveOpen: true))
                nav.Write(w);

            stream.Position = 0;
            using var r = new BinaryReader(stream);
            return NavFile.Read(r);
        }

        [Fact]
        public void AnUnchangedMeshStaysAnalysed()
        {
            var nav = RoundTrip(Analysed());

            Assert.True(nav.IsAnalyzed);
            Assert.True(nav.AnalysisCurrent);
            Assert.True(RoundTrip(nav).IsAnalyzed);
        }

        [Fact]
        public void MovingAnEdgeClearsIt()
        {
            var nav = RoundTrip(Analysed());
            nav.Areas[0].SeCorner[0] = 40;

            Assert.False(nav.AnalysisCurrent);
            Assert.False(RoundTrip(nav).IsAnalyzed);
        }

        [Fact]
        public void ChangingALinkClearsIt()
        {
            var nav = RoundTrip(Analysed());
            nav.Areas[0].Connections[NavGeometry.East].Clear();

            Assert.False(RoundTrip(nav).IsAnalyzed);
        }

        /// <summary>The case that was reported: the mesh thrown away and a new one generated.</summary>
        [Fact]
        public void ReplacingTheAreasClearsIt()
        {
            var nav = RoundTrip(Analysed());
            nav.Areas.Clear();
            nav.Areas.Add(TestWorlds.Area(7, 0, 0, 25, 25, 0));

            Assert.False(RoundTrip(nav).IsAnalyzed);
        }

        [Fact]
        public void AnalysingAgainRestoresIt()
        {
            var nav = RoundTrip(Analysed());
            nav.Areas[0].SeCorner[0] = 40;
            nav.MarkAnalysed();

            Assert.True(RoundTrip(nav).IsAnalyzed);
        }

        /// <summary>Taking on another mesh takes on what its analysis described, too.</summary>
        [Fact]
        public void AdoptingAMeshCarriesItsAnalysis()
        {
            var stale = RoundTrip(Analysed());
            stale.Areas[0].SeCorner[0] = 40;

            var nav = new NavFile();
            nav.AdoptFrom(stale);

            Assert.False(nav.AnalysisCurrent);
        }

        /// <summary>
        /// Through the whole pipeline: a run that generates over an analysed mesh with visibility off
        /// writes it not analysed, and says so.
        /// </summary>
        [Fact]
        public void APipelineRunWithoutVisibilityClearsIt()
        {
            var nav = RoundTrip(Analysed());
            var log = new System.Collections.Generic.List<string>();

            nav.Areas[1].Connections[NavGeometry.West].Clear();

            NavPipeline.Run(new BspFile(), TestWorlds.Ground(), nav, new NavPipeline.Options
            {
                Movement = false,
                Ladders = false,
                Spots = false,
                Visibility = false,
                Log = log.Add,
            });

            Assert.False(nav.IsAnalyzed);
            Assert.Contains(log, l => l.Contains("no longer marked analysed"));
        }
    }
}
