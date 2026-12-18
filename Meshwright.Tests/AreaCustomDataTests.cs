using System.IO;
using System.Linq;
using Meshwright;
using Xunit;

namespace Meshwright.Tests
{
    /// <summary>
    /// Bytes a game appends to every area record - TF2's four bytes of attribute flags at sub-version 2.
    ///
    /// Nothing in the header gives the record's length, and Valve's shipped TF2 meshes failed to load at
    /// all before the reader learned to work it out. Checked byte for byte against all eight of them by
    /// hand; these pin the detection and the writing back.
    /// </summary>
    public class AreaCustomDataTests
    {
        private static NavFile Mesh(uint subVersion, int customBytes)
        {
            var nav = new NavFile { SubVersion = subVersion, AreaCustomBytes = customBytes };
            var a = TestWorlds.Area(1, 0, 0, 50, 50, 0);
            var b = TestWorlds.Area(2, 50, 0, 100, 50, 0);
            a.Connections[NavGeometry.East].Add(2);
            b.Connections[NavGeometry.West].Add(1);

            if (customBytes > 0)
            {
                a.CustomData = new byte[customBytes];
                a.CustomData[0] = 0x01;
                b.CustomData = new byte[customBytes];
            }

            nav.Areas.AddRange([a, b]);
            nav.Ladders.Add(new NavLadder { Id = 9 });
            return nav;
        }

        private static byte[] Bytes(NavFile nav)
        {
            using var stream = new MemoryStream();
            using (var w = new BinaryWriter(stream, System.Text.Encoding.ASCII, leaveOpen: true))
                nav.Write(w);
            return stream.ToArray();
        }

        private static NavFile Parse(byte[] bytes)
        {
            using var r = new BinaryReader(new MemoryStream(bytes));
            return NavFile.Read(r);
        }

        [Fact]
        public void ATf2MeshIsReadWithItsFourBytesAndWrittenBackExactly()
        {
            byte[] original = Bytes(Mesh(2, 4));

            var nav = Parse(original);

            Assert.Equal(4, nav.AreaCustomBytes);
            Assert.Equal([0x01, 0x00, 0x00, 0x00], nav.Areas[0].CustomData);
            Assert.Single(nav.Ladders);
            Assert.Empty(nav.TrailingData);
            Assert.Equal(original, Bytes(nav));
        }

        [Fact]
        public void AStockMeshHasNone()
        {
            var nav = Parse(Bytes(Mesh(0, 0)));

            Assert.Equal(0, nav.AreaCustomBytes);
            Assert.All(nav.Areas, a => Assert.Empty(a.CustomData));
        }

        /// <summary>A sub-version on its own does not mean extra bytes: the one that reads cleanly wins.</summary>
        [Fact]
        public void ASubVersionWithoutExtraBytesReadsAsStock()
        {
            byte[] original = Bytes(Mesh(1, 0));

            var nav = Parse(original);

            Assert.Equal(0, nav.AreaCustomBytes);
            Assert.Equal(2, nav.Areas.Count);
            Assert.Equal(original, Bytes(nav));
        }

        /// <summary>An area made here, in a mesh that carries them, is written with zeros: no attributes.</summary>
        [Fact]
        public void AnAreaMadeHereGetsZeros()
        {
            var nav = Parse(Bytes(Mesh(2, 4)));
            nav.Areas.Add(TestWorlds.Area(3, 100, 0, 150, 50, 0));

            var reread = Parse(Bytes(nav));

            Assert.Equal(4, reread.AreaCustomBytes);
            Assert.Equal(3, reread.Areas.Count);
            Assert.Equal(new byte[4], reread.Areas[2].CustomData);
            Assert.Equal([0x01, 0x00, 0x00, 0x00], reread.Areas[0].CustomData);
        }

        [Fact]
        public void AdoptingAMeshKeepsItsRecordLength()
        {
            var nav = new NavFile();
            nav.AdoptFrom(Parse(Bytes(Mesh(2, 4))));

            Assert.Equal(4, nav.AreaCustomBytes);
            Assert.Equal(4, Parse(Bytes(nav)).AreaCustomBytes);
        }

        /// <summary>A file that is simply broken still says so, whatever length is tried.</summary>
        [Fact]
        public void ACorruptSubVersionedFileStillFails()
        {
            byte[] bytes = Bytes(Mesh(2, 4));
            byte[] truncated = bytes.Take(bytes.Length - 30).ToArray();

            var error = Record.Exception(() => Parse(truncated));
            Assert.True(error is InvalidDataException or EndOfStreamException, $"threw {error?.GetType().Name ?? "nothing"}");
        }
    }
}
