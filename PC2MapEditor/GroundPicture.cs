using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;

namespace PC2MapEditor
{
    /// <summary>
    /// The painted ground of a city, an uncompressed 8 bit TGA. It is edited in units of map tiles
    /// (64x32 diamonds), which keeps the size and the palette of the file.
    /// </summary>
    public sealed class GroundPicture : IDisposable
    {
        /// <summary>Pixels of a tile relative to its centre. Together the tiles cover every pixel exactly once.</summary>
        public static readonly Point[] TilePixels = CreateTilePixels();

        private readonly byte[] file;       // header, palette and pixels
        private readonly byte[] loaded;     // the same as it was when it was opened
        private readonly int[] colors = new int[256];
        private readonly int start;
        private readonly bool topDown;

        public int Width { get; private set; }
        public int Height { get; private set; }
        public Bitmap Image { get; private set; }

        public GroundPicture(byte[] tga)
        {
            if (tga.Length < 18) throw new InvalidDataException("The ground picture is damaged.");
            file = (byte[])tga.Clone();
            loaded = tga;
            Width = BitConverter.ToUInt16(file, 12);
            Height = BitConverter.ToUInt16(file, 14);
            int count = BitConverter.ToUInt16(file, 5), palette = 18 + file[0];
            if (file[2] != 1 || file[16] != 8 || file[7] != 24 || count > 256) throw new InvalidDataException("Unsupported background format.");
            start = palette + count * 3;
            topDown = (file[17] & 0x20) != 0;
            if (Width == 0 || Height == 0 || file.Length < start + Width * Height) throw new InvalidDataException("The ground picture is damaged.");
            for (int i = 0; i < count; i++)
                colors[i] = 255 << 24 | file[palette + i * 3 + 2] << 16 | file[palette + i * 3 + 1] << 8 | file[palette + i * 3];

            Image = new Bitmap(Width, Height, PixelFormat.Format32bppPArgb);
            var bits = Image.LockBits(new Rectangle(0, 0, Width, Height), ImageLockMode.WriteOnly, PixelFormat.Format32bppPArgb);
            var row = new int[Width];
            for (int y = 0; y < Height; y++)
            {
                int src = Index(0, y);
                for (int x = 0; x < Width; x++) row[x] = colors[file[src + x]];
                Marshal.Copy(row, 0, bits.Scan0 + y * bits.Stride, Width);
            }
            Image.UnlockBits(bits);
        }

        private static Point[] CreateTilePixels()
        {
            // Pixel centres never lie on a tile border, so there are no ties.
            return (from y in Enumerable.Range(-16, 32) from x in Enumerable.Range(-32, 64)
                    where Math.Abs(x + 0.5) / 32 + Math.Abs(y + 0.5) / 16 < 1 select new Point(x, y)).ToArray();
        }

        private int Index(int x, int y) { return start + (topDown ? y : Height - 1 - y) * Width + x; }

        public byte[] ToBytes() { return (byte[])file.Clone(); }
        public Color GetColor(byte index) { return Color.FromArgb(colors[index]); }


        /// <summary>Colour at a position inside of the picture (not world coordinates).</summary>
        public Color GetPixel(int x, int y) { return GetColor(file[Index(x, y)]); }

        /// <summary>The colour of the palette that is most similar.</summary>
        public byte FindColor(Color c)
        {
            int best = 0, bestDistance = int.MaxValue;
            for (int i = 0; i < colors.Length; i++)
            {
                Color p = Color.FromArgb(colors[i]);
                int r = p.R - c.R, g = p.G - c.G, b = p.B - c.B, distance = 3 * r * r + 4 * g * g + 2 * b * b;
                if (colors[i] == 0 || distance >= bestDistance) continue;
                bestDistance = distance;
                best = i;
            }
            return (byte)best;
        }

        /// <summary>True if the whole tile lies inside of the picture. Positions are world coordinates.</summary>
        public bool ContainsTile(Point center)
        {
            int x = center.X - CityMap.BackgroundX, y = center.Y - CityMap.BackgroundY;
            return x >= 32 && y >= 16 && x + 32 <= Width && y + 16 <= Height;
        }

        /// <summary>True if any part of the tile lies inside of the picture.</summary>
        public bool TouchesTile(Point center)
        {
            int x = center.X - CityMap.BackgroundX, y = center.Y - CityMap.BackgroundY;
            return x > -32 && y > -16 && x < Width + 32 && y < Height + 16;
        }

        /// <param name="original">Read the picture as it was opened instead of its current state.</param>
        public byte[] GetTile(Point center, bool original = false)
        {
            byte[] source = original ? loaded : file;
            var tile = new byte[TilePixels.Length];
            for (int i = 0; i < tile.Length; i++)
            {
                int x = center.X - CityMap.BackgroundX + TilePixels[i].X, y = center.Y - CityMap.BackgroundY + TilePixels[i].Y;
                if (x >= 0 && y >= 0 && x < Width && y < Height) tile[i] = source[Index(x, y)];
            }
            return tile;
        }

        /// <summary>Replaces a tile. Pixels outside of the picture are ignored.</summary>
        public void SetTile(Point center, byte[] tile)
        {
            int left = center.X - CityMap.BackgroundX, top = center.Y - CityMap.BackgroundY;
            var area = Rectangle.Intersect(new Rectangle(left - 32, top - 16, 64, 32), new Rectangle(0, 0, Width, Height));
            if (area.Width <= 0 || area.Height <= 0) return;
            var bits = Image.LockBits(area, ImageLockMode.ReadWrite, PixelFormat.Format32bppPArgb);
            for (int i = 0; i < tile.Length; i++)
            {
                int x = left + TilePixels[i].X, y = top + TilePixels[i].Y;
                if (!area.Contains(x, y)) continue;
                file[Index(x, y)] = tile[i];
                Marshal.WriteInt32(bits.Scan0, (y - area.Y) * bits.Stride + (x - area.X) * 4, colors[tile[i]]);
            }
            Image.UnlockBits(bits);
        }

        public void Dispose() { Image.Dispose(); }
    }

    /// <summary>
    /// Repaints the ground after the roads were changed. Every tile that needs a new picture gets a copy of a tile
    /// of the same city whose surroundings have the same layout of lanes and crossings and that fits its neighbours.
    /// This yields kerbs, corners, junctions and markings in the style of the city without any prepared graphics.
    /// </summary>
    public class GroundPainter
    {
        private const int Radius = 2, Side = 2 * Radius + 1, Candidates = 60, Passes = 4;
        private const byte Road = 3, Crossing = 4;      // the lower two bits are the axes of the lanes

        private static readonly int[] StepCol = { 1, -1, 0, 0 }, StepRow = { 0, 0, 1, -1 };
        private static readonly int[][] Borders = CreateBorders();      // pixels of a neighbour that touch the tile
        private static readonly int[] Weights = CreateWeights();

        private class Source
        {
            public int Col, Row;
            public byte[] Labels;
            public double Oddness;      // how far the colour is off from the usual one
        }

        private readonly CityMap map;
        private readonly GroundPicture ground;
        private readonly List<Source> sources = new List<Source>();
        private readonly Dictionary<int, byte[]> tiles = new Dictionary<int, byte[]>();

        /// <param name="map">The map that belongs to the picture as it was opened.</param>
        public GroundPainter(CityMap map, GroundPicture ground)
        {
            this.map = map;
            this.ground = ground;
            byte[] labels = GetLabels(map);
            for (int row = Radius; row < map.Rows - Radius; row++)
                for (int col = Radius; col < map.Columns - Radius; col++)
                {
                    // The neighbours are needed to judge how well a tile fits.
                    if (!Enumerable.Range(0, 4).All(d => ground.ContainsTile(map.CellCenter(map.CellIndex(col + StepCol[d], row + StepRow[d]))))) continue;
                    sources.Add(new Source { Col = col, Row = row, Labels = GetSurroundings(map, labels, col, row) });
                }

            foreach (var group in sources.GroupBy(s => (s.Labels[Side * Side / 2] & Road) != 0))
            {
                var means = group.Select(s => Mean(SourceTile(s.Col, s.Row))).ToList();
                double[] usual = Enumerable.Range(0, 3).Select(c => means.Select(m => m[c]).OrderBy(v => v).ElementAt(means.Count / 2)).ToArray();
                int i = 0;
                foreach (var s in group)
                {
                    s.Oddness = Enumerable.Range(0, 3).Sum(c => Math.Abs(means[i][c] - usual[c])) / 3;
                    i++;
                }
            }
        }

        private static int[] CreateWeights()
        {
            return (from r in Enumerable.Range(-Radius, Side) from c in Enumerable.Range(-Radius, Side)
                    let d = Math.Max(Math.Abs(r), Math.Abs(c)) select d == 0 ? 12 : d == 1 ? 4 : 1).ToArray();
        }

        private static int[][] CreateBorders()
        {
            // The neighbour in direction d touches the tile with the opposite side.
            var result = new int[4][];
            for (int d = 0; d < 4; d++)
            {
                int x = -(StepCol[d] - StepRow[d]), y = -(StepCol[d] + StepRow[d]);
                result[d] = Enumerable.Range(0, GroundPicture.TilePixels.Length).Where(i =>
                {
                    Point p = GroundPicture.TilePixels[i];
                    return (p.X + 0.5) / 32 * x + (p.Y + 0.5) / 16 * y > 0.87;
                }).ToArray();
            }
            return result;
        }

        private double[] Mean(byte[] tile)
        {
            double r = 0, g = 0, b = 0;
            foreach (byte p in tile) { Color c = ground.GetColor(p); r += c.R; g += c.G; b += c.B; }
            return new[] { r / tile.Length, g / tile.Length, b / tile.Length };
        }

        private byte[] SourceTile(int col, int row)
        {
            int cell = map.CellIndex(col, row);
            byte[] t;
            if (!tiles.TryGetValue(cell, out t)) tiles[cell] = t = ground.GetTile(map.CellCenter(cell), true);
            return t;
        }

        private static byte[] GetLabels(CityMap m)
        {
            var labels = new byte[m.Columns * m.Rows];
            foreach (var lane in new RoadGrid(m, Network.Road).Cells)
                labels[lane.Key] = (byte)((lane.Value.AlongColumns ? 1 : 0) | (lane.Value.AlongRows ? 2 : 0));
            foreach (var c in m.Cells.Where(c => c.Value.IsCrossing)) labels[c.Key] |= Crossing;
            return labels;
        }

        private static byte[] GetSurroundings(CityMap m, byte[] labels, int col, int row)
        {
            var result = new byte[Side * Side];
            for (int r = 0, i = 0; r < Side; r++)
                for (int c = 0; c < Side; c++, i++)
                {
                    int cell = m.CellIndex(col + c - Radius, row + r - Radius);
                    if (cell >= 0) result[i] = labels[cell];
                }
            return result;
        }

        private static int LabelCost(byte[] a, byte[] b)
        {
            int cost = 0;
            for (int i = 0; i < a.Length; i++)
            {
                if (a[i] == b[i]) continue;
                bool roadA = (a[i] & Road) != 0, roadB = (b[i] & Road) != 0;
                cost += Weights[i] * (roadA != roadB ? 10 : ((a[i] ^ b[i]) & Crossing) != 0 ? 6 : 3);
            }
            return cost;
        }

        /// <summary>Returns the new pictures of all tiles that have to change from one map to the other.</summary>
        /// <param name="repave">Tiles that need a new picture in any case.</param>
        /// <param name="water">Tiles that are painted by <see cref="WaterPainter"/> instead.</param>
        public Dictionary<int, byte[]> Repaint(CityMap before, CityMap after, IEnumerable<int> repave, HashSet<int> water)
        {
            byte[] old = GetLabels(before), labels = GetLabels(after);
            var region = new SortedSet<int>(repave);
            for (int cell = 0; cell < labels.Length; cell++)
            {
                if (labels[cell] == old[cell]) continue;
                for (int r = -1; r <= 1; r++)
                    for (int c = -1; c <= 1; c++)
                    {
                        int near = after.CellIndex(cell % after.Columns + c, cell / after.Columns + r);
                        if (near >= 0 && after.IsVisible(near)) region.Add(near);
                    }
            }

            region.ExceptWith(water);

            var choices = new Dictionary<int, KeyValuePair<Source, double>[]>();
            foreach (int cell in region)
            {
                byte[] wanted = GetSurroundings(after, labels, cell % after.Columns, cell / after.Columns);
                choices[cell] = sources.Select(s => new KeyValuePair<Source, double>(s, LabelCost(wanted, s.Labels) + s.Oddness * 1.5))
                    .OrderBy(s => s.Value).Take(Candidates).ToArray();
            }

            var chosen = new Dictionary<int, Source>();
            for (int pass = 0; pass < Passes; pass++)
            {
                bool changed = false;
                foreach (int cell in pass % 2 == 0 ? region : region.Reverse())
                {
                    Source best = null;
                    double bestCost = double.MaxValue;
                    foreach (var c in choices[cell])
                    {
                        double cost = c.Value + SeamCost(after, region, water, chosen, cell, c.Key);
                        if (cost >= bestCost) continue;
                        bestCost = cost;
                        best = c.Key;
                    }
                    Source previous;
                    changed |= !chosen.TryGetValue(cell, out previous) || previous != best;
                    chosen[cell] = best;
                }
                if (!changed) break;
            }
            return chosen.Where(c => c.Value != null).ToDictionary(c => c.Key, c => SourceTile(c.Value.Col, c.Value.Row));
        }

        /// <summary>Compares what surrounds the source tile with what surrounds the place it is copied to.</summary>
        private double SeamCost(CityMap m, SortedSet<int> region, HashSet<int> water, Dictionary<int, Source> chosen, int cell, Source s)
        {
            double cost = 0;
            for (int d = 0; d < 4; d++)
            {
                int near = m.CellIndex(cell % m.Columns + StepCol[d], cell / m.Columns + StepRow[d]);
                if (near < 0) continue;
                byte[] actual;
                Source other;
                if (chosen.TryGetValue(near, out other))
                {
                    if (other.Col == s.Col + StepCol[d] && other.Row == s.Row + StepRow[d]) continue;   // adjacent in the source as well
                    actual = SourceTile(other.Col, other.Row);
                }
                else if (region.Contains(near) || water.Contains(near) || !ground.ContainsTile(m.CellCenter(near))) continue;
                else actual = ground.GetTile(m.CellCenter(near));

                byte[] expected = SourceTile(s.Col + StepCol[d], s.Row + StepRow[d]);
                int sum = 0;
                foreach (int i in Borders[d])
                {
                    Color a = ground.GetColor(actual[i]), b = ground.GetColor(expected[i]);
                    sum += Math.Abs(a.R - b.R) + Math.Abs(a.G - b.G) + Math.Abs(a.B - b.B);
                }
                cost += 4 + (double)sum / Borders[d].Length / 3;
            }
            return cost;
        }
    }
}
