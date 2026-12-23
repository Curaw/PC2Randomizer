using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;

namespace PC2MapEditor
{
    /// <summary>
    /// Paints water. All cities show it as a basin seen from the front: below the far edges there is a planted bank,
    /// below bridges a wall with arches, and the near edges only have a kerb. The banks and bridges are taken from
    /// the original pictures of Paris and New York, which have straight ones in both directions.
    /// </summary>
    public class WaterPainter
    {
        private const int BankDepth = 87, BridgeDepth = 95, KerbReach = 8, Parapet = 8, MaxBridge = 9;

        /// <summary>A straightened wall: columns along the edge, rows below it.</summary>
        private class Wall
        {
            private readonly Color[,] pixels;
            public Wall(GroundPicture picture, int x, int y, int width, int slope)
            {
                pixels = new Color[width, Parapet + BridgeDepth];
                for (int i = 0; i < width; i++)
                    for (int t = -Parapet; t < BridgeDepth; t++)
                        pixels[i, t + Parapet] = picture.GetPixel(x + i, y + t + (slope * i >> 1));
            }
            public Color this[int u, int depth] { get { return pixels[u, depth + Parapet]; } }
        }

        /// <summary>What is above a pixel of a basin.</summary>
        private struct Edge
        {
            public int Depth;       // distance to the edge, or int.MaxValue on open water
            public bool Right;      // edge that falls to the right
            public bool Bridge;
            public int Cell;        // last cell of the basin
        }

        // Open water in the original pictures: x, y, width, height. Cities with little water use the one of New York.
        private static readonly Dictionary<string, Rectangle> OpenWater = new Dictionary<string, Rectangle>
        {
            { "yor", new Rectangle(300, 220, 330, 210) }, { "rio", new Rectangle(3500, 1600, 400, 300) },
            { "syd", new Rectangle(100, 100, 400, 300) }, { "tok", new Rectangle(3000, 1700, 300, 200) },
        };

        // Difference between their water and that of New York.
        private static readonly Dictionary<string, Point3> Tints = new Dictionary<string, Point3>
        {
            { "ber", new Point3(4, 1, -2) }, { "mad", new Point3(-5, -8, -7) }, { "par", new Point3(8, 6, 14) },
            { "lon", new Point3(6, 9, 3) }, { "mos", new Point3(2, 5, -1) }, { "rom", new Point3(4, 5, -4) },
        };

        private struct Point3
        {
            public readonly int R, G, B;
            public Point3(int r, int g, int b) { R = r; G = g; B = b; }
        }

        private readonly GroundPicture ground;
        private readonly Wall bankRight, bankLeft, bridgeRight, bridgeLeft;
        private readonly byte[,] water;
        private readonly byte kerb, joint;
        private readonly Dictionary<int, byte> nearest = new Dictionary<int, byte>();

        /// <param name="original">Returns the untouched ground picture of a city.</param>
        public WaterPainter(string city, CityMap map, GroundPicture ground, Func<string, byte[]> original)
        {
            this.ground = ground;
            using (var paris = new GroundPicture(original("par")))
            using (var newYork = new GroundPicture(original("yor")))
            {
                bankRight = new Wall(paris, 3370, 1141, 360, 1);
                bridgeLeft = new Wall(paris, 3135, 1248, 226, -1);
                bankLeft = new Wall(newYork, 2630, 1693, 360, -1);
                bridgeRight = new Wall(newYork, 3103, 1711, 164, 1);
            }
            string source = city != null && OpenWater.ContainsKey(city) ? city : "yor";
            Rectangle r = OpenWater[source];
            Point3 tint;
            if (city == null || !Tints.TryGetValue(city, out tint)) tint = new Point3();
            water = new byte[r.Width, r.Height];
            using (var picture = new GroundPicture(original(source)))
                for (int x = 0; x < r.Width; x++)
                    for (int y = 0; y < r.Height; y++)
                    {
                        Color c = picture.GetPixel(r.X + x, r.Y + y);
                        water[x, y] = Match(Color.FromArgb(Clamp(c.R + tint.R), Clamp(c.G + tint.G), Clamp(c.B + tint.B)));
                    }

            Color paving = Paving(map, ground);
            kerb = Match(Color.FromArgb(paving.R * 9 / 10, paving.G * 9 / 10, paving.B * 9 / 10));
            joint = Match(Color.FromArgb(paving.R * 45 / 100, paving.G * 45 / 100, paving.B * 45 / 100));
        }

        private static int Clamp(int v) { return Math.Max(0, Math.Min(255, v)); }

        private byte Match(Color c)
        {
            int key = c.ToArgb();
            byte index;
            if (!nearest.TryGetValue(key, out index)) nearest[key] = index = ground.FindColor(c);
            return index;
        }

        private static Color Paving(CityMap map, GroundPicture ground)
        {
            var roads = new RoadGrid(map, Network.Road);
            var colors = new RoadGrid(map, Network.Footpath).Cells.Keys
                .Where(c => ground.ContainsTile(map.CellCenter(c)) && !Around(map, c, 1).Any(roads.Contains)).Select(c => MeanColor(map, ground, c)).ToList();
            if (colors.Count == 0) return Color.Gray;
            return Color.FromArgb(Median(colors.Select(c => (int)c.R)), Median(colors.Select(c => (int)c.G)), Median(colors.Select(c => (int)c.B)));
        }

        private static int Median(IEnumerable<int> values)
        {
            var sorted = values.OrderBy(v => v).ToList();
            return sorted[sorted.Count / 2];
        }

        private static Color MeanColor(CityMap map, GroundPicture ground, int cell)
        {
            byte[] tile = ground.GetTile(map.CellCenter(cell), true);
            int r = 0, g = 0, b = 0;
            foreach (byte p in tile) { Color c = ground.GetColor(p); r += c.R; g += c.G; b += c.B; }
            return Color.FromArgb(r / tile.Length, g / tile.Length, b / tile.Length);
        }

        /// <summary>The square of cells around a cell, including itself.</summary>
        public static IEnumerable<int> Around(CityMap map, int cell, int radius)
        {
            for (int r = -radius; r <= radius; r++)
                for (int c = -radius; c <= radius; c++)
                {
                    int near = map.CellIndex(cell % map.Columns + c, cell / map.Columns + r);
                    if (near >= 0) yield return near;
                }
        }

        private static IEnumerable<int> Beside(CityMap map, int cell)
        {
            int col = cell % map.Columns, row = cell / map.Columns;
            return new[] { map.CellIndex(col + 1, row), map.CellIndex(col - 1, row), map.CellIndex(col, row + 1), map.CellIndex(col, row - 1) }.Where(c => c >= 0);
        }

        #region Detection

        /// <summary>
        /// Finds the basins of a picture. Nothing in the game's files marks them, so they are recognized by the colour
        /// of the water, which is less brown than any paving, and the dark banks next to it.
        /// </summary>
        public static HashSet<int> Detect(CityMap map, GroundPicture ground)
        {
            Color paving = Paving(map, ground);
            double tint = (paving.B - paving.R) * 0.52, light = (paving.R + paving.G + paving.B) / 3.0, limit = Math.Min(light * 1.12, 136);
            var isWater = Enumerable.Range(0, 256).Select(i =>
            {
                Color c = ground.GetColor((byte)i);
                int sum = c.R + c.G + c.B;
                return c.B - c.R >= tint && sum > 198 && sum / 3.0 < limit && c.G - Math.Max(c.R, c.B) < 9;
            }).ToArray();

            var roads = new RoadGrid(map, Network.Road);
            var paths = new RoadGrid(map, Network.Footpath);
            var nearRoad = new HashSet<int>(roads.Cells.Keys.SelectMany(c => Around(map, c, 1)));
            var share = new Dictionary<int, double>();
            var dark = new HashSet<int>();
            for (int cell = 0; cell < map.Columns * map.Rows; cell++)
            {
                if (!map.IsVisible(cell) || !ground.ContainsTile(map.CellCenter(cell)) || paths.Contains(cell) || roads.Contains(cell)) continue;
                byte[] tile = ground.GetTile(map.CellCenter(cell), true);
                share[cell] = (double)tile.Count(p => isWater[p]) / tile.Length;
                Color mean = MeanColor(map, ground, cell);
                if ((mean.R + mean.G + mean.B) / 3.0 < light * (light < 130 ? 0.8 : 0.7)) dark.Add(cell);
            }

            var result = new HashSet<int>();
            var open = new HashSet<int>(share.Where(s => s.Value > 0.5 && !nearRoad.Contains(s.Key)).Select(s => s.Key));
            while (open.Count > 0)
            {
                var part = new HashSet<int> { open.First() };
                Grow(map, part, open.Contains, int.MaxValue);
                open.ExceptWith(part);
                if (part.Count >= 3) result.UnionWith(part);
            }
            Grow(map, result, c => share.ContainsKey(c) && share[c] > 0.35 && !nearRoad.Contains(c), int.MaxValue);
            Grow(map, result, dark.Contains, 25);
            Grow(map, result, c => share.ContainsKey(c) && Beside(map, c).Count(result.Contains) >= 3, 4);
            return result;
        }

        private static void Grow(CityMap map, HashSet<int> area, Func<int, bool> allowed, int rounds)
        {
            var front = area.ToList();
            for (; rounds > 0 && front.Count > 0; rounds--)
            {
                front = front.SelectMany(c => Beside(map, c)).Where(c => !area.Contains(c) && allowed(c)).Distinct().ToList();
                area.UnionWith(front);
            }
        }

        #endregion

        #region Painting

        /// <summary>Updates all tiles that look different after the basins have changed.</summary>
        /// <param name="getTile">Returns the present picture of a tile.</param>
        public void Paint(CityMap map, HashSet<int> before, HashSet<int> after, Func<int, byte[]> getTile, Dictionary<int, byte[]> tiles)
        {
            var roads = new RoadGrid(map, Network.Road);
            var region = new HashSet<int>();
            foreach (int cell in before.Except(after).Concat(after.Except(before)))
                for (int c = -1; c <= 5; c++)       // the banks reach down over several tiles
                    for (int r = -1; r <= 5; r++)
                    {
                        int near = map.CellIndex(cell % map.Columns + c, cell / map.Columns + r);
                        if (near >= 0 && map.IsVisible(near)) region.Add(near);
                    }
            foreach (int cell in region.Where(after.Contains)) PaintCell(map, roads, before, after, cell, getTile, tiles);
            foreach (int cell in region.Where(after.Contains))
                foreach (bool right in new[] { true, false })
                    if (IsFarEdge(map, after, cell, right) && IsBridge(map, roads, after, cell, right)
                        && !(before.Contains(cell) && IsFarEdge(map, before, cell, right) && IsBridge(map, roads, before, cell, right) && !Behind(map, cell, right).Any(tiles.ContainsKey)))
                        PaintParapet(map, roads, after, cell, right, getTile, tiles);
        }

        private void PaintCell(CityMap map, RoadGrid roads, HashSet<int> before, HashSet<int> after, int cell, Func<int, byte[]> getTile, Dictionary<int, byte[]> tiles)
        {
            Point center = map.CellCenter(cell);
            bool isNew = !before.Contains(cell), changed = false;
            byte[] tile = (byte[])getTile(cell).Clone();
            for (int i = 0; i < tile.Length; i++)
            {
                int x = center.X + GroundPicture.TilePixels[i].X, y = center.Y + GroundPicture.TilePixels[i].Y;
                Edge edge = FindEdge(map, roads, after, cell, x, y);
                int front = FrontDistance(map, after, cell, x, y);
                if (!isNew)
                {
                    Edge old = FindEdge(map, roads, before, cell, x, y);
                    if (old.Depth == edge.Depth && old.Bridge == edge.Bridge && old.Right == edge.Right && FrontDistance(map, before, cell, x, y) == front) continue;
                }
                tile[i] = front < 2 ? kerb : front == 2 ? joint : edge.Depth == int.MaxValue ? Water(x, y) : Match(WallColor(map, roads, after, edge, x));
                changed = true;
            }
            if (changed) tiles[cell] = tile;
        }

        private static bool IsFarEdge(CityMap map, HashSet<int> basin, int cell, bool right)
        {
            int above = right ? map.CellIndex(cell % map.Columns, cell / map.Columns - 1) : map.CellIndex(cell % map.Columns - 1, cell / map.Columns);
            return above >= 0 && !basin.Contains(above);
        }

        /// <summary>The tiles that the raised wall of a bridge can cover.</summary>
        private static IEnumerable<int> Behind(CityMap map, int cell, bool right)
        {
            int col = cell % map.Columns, row = cell / map.Columns;
            return new[] { right ? map.CellIndex(col, row - 1) : map.CellIndex(col - 1, row), map.CellIndex(col - 1, row - 1),
                right ? map.CellIndex(col + 1, row - 1) : map.CellIndex(col - 1, row + 1) }.Where(c => c >= 0);
        }

        /// <summary>The wall of a bridge rises a bit above the ground.</summary>
        private void PaintParapet(CityMap map, RoadGrid roads, HashSet<int> basin, int cell, bool right, Func<int, byte[]> getTile, Dictionary<int, byte[]> tiles)
        {
            Point center = map.CellCenter(cell);
            foreach (int behind in Behind(map, cell, right))
            {
                if (basin.Contains(behind) || !map.IsVisible(behind)) continue;
                Point p = map.CellCenter(behind);
                byte[] tile = null;
                for (int i = 0; i < GroundPicture.TilePixels.Length; i++)
                {
                    int x = p.X + GroundPicture.TilePixels[i].X, y = p.Y + GroundPicture.TilePixels[i].Y, dx = x - center.X;
                    int depth = y - (center.Y - 16 + Math.Abs(2 * dx + 1) / 4);
                    if (depth < -Parapet || depth >= 0 || (right ? dx < 0 || dx >= 32 : dx >= 0 || dx < -32)) continue;
                    if (tile == null) tile = (byte[])getTile(behind).Clone();
                    tile[i] = Match(WallColor(map, roads, basin, new Edge { Depth = depth, Right = right, Bridge = true, Cell = cell }, x));
                }
                if (tile != null) tiles[behind] = tile;
            }
        }

        private byte Water(int x, int y)
        {
            return water[Mirror(x, water.GetLength(0)), Mirror(y, water.GetLength(1))];
        }

        private static int Mirror(int value, int size)
        {
            value %= 2 * size;
            return value < size ? value : 2 * size - 1 - value;
        }

        private Color WallColor(CityMap map, RoadGrid roads, HashSet<int> basin, Edge e, int x)
        {
            if (!e.Bridge) return e.Right ? bankRight[Mirror(x, 360), e.Depth] : bankLeft[95 + Mirror(x, 265), e.Depth];

            // The arches are two tiles wide. They are stretched a little if the length of the bridge is odd.
            int step = e.Right ? 1 : map.Columns, first = e.Cell, last = e.Cell;
            while (basin.Contains(first - step) && IsBridge(map, roads, basin, first - step, e.Right)) first -= step;
            while (basin.Contains(last + step) && IsBridge(map, roads, basin, last + step, e.Right)) last += step;
            int length = (last - first) / step + 1, arches = Math.Max(1, (length + 1) / 2);
            // Edges falling to the right start at the top corner of the first cell, the others at the left corner of the last.
            int start = map.CellCenter(e.Right ? first : last).X - (e.Right ? 0 : 32);
            int u = Math.Max(0, Math.Min(length * 32 - 1, x - start)) * arches * 64 / (length * 32) % 64;
            bool shade = e.Depth > 66;      // below the arches there is only dark water, taken from where nothing covers it
            if (e.Right) return bridgeRight[shade ? 24 + u / 2 : 18 + u, e.Depth];
            return bridgeLeft[shade ? 105 + u : 83 + u, e.Depth];
        }

        /// <summary>Walks up from a pixel to the edge of the basin.</summary>
        private static Edge FindEdge(CityMap map, RoadGrid roads, HashSet<int> basin, int cell, int x, int y)
        {
            while (true)
            {
                Point c = map.CellCenter(cell);
                int top = c.Y - 16 + Math.Abs(2 * (x - c.X) + 1) / 4, depth = y - top;
                if (depth >= BridgeDepth) break;
                bool right = x >= c.X;
                int above = right ? map.CellIndex(cell % map.Columns, cell / map.Columns - 1) : map.CellIndex(cell % map.Columns - 1, cell / map.Columns);
                if (above < 0) break;
                if (basin.Contains(above)) { cell = above; continue; }
                bool bridge = IsBridge(map, roads, basin, cell, right);
                if (depth >= (bridge ? BridgeDepth : BankDepth)) break;
                return new Edge { Depth = Math.Max(0, depth), Right = right, Bridge = bridge, Cell = cell };
            }
            return new Edge { Depth = int.MaxValue };
        }

        /// <summary>Distance to a near edge of the basin, up to the width that a kerb in the original pictures can have.</summary>
        private static int FrontDistance(CityMap map, HashSet<int> basin, int cell, int x, int y)
        {
            Point c = map.CellCenter(cell);
            int distance = c.Y + 15 - Math.Abs(2 * (x - c.X) + 1) / 4 - y;
            if (distance >= KerbReach) return KerbReach;
            int below = x >= c.X ? map.CellIndex(cell % map.Columns + 1, cell / map.Columns) : map.CellIndex(cell % map.Columns, cell / map.Columns + 1);
            return below < 0 || basin.Contains(below) ? KerbReach : Math.Max(0, distance);
        }

        /// <summary>True if a street runs along the far edge of the cell and the water goes on behind it.</summary>
        private static bool IsBridge(CityMap map, RoadGrid roads, HashSet<int> basin, int cell, bool right)
        {
            int col = cell % map.Columns, row = cell / map.Columns;
            bool road = false;
            for (int i = 1; i <= MaxBridge; i++)
            {
                int c = right ? map.CellIndex(col, row - i) : map.CellIndex(col - i, row);
                if (c < 0) return false;
                if (basin.Contains(c)) return road;
                road |= roads.Contains(c);
            }
            return false;
        }

        #endregion
    }

    /// <summary>Turns tiles into water or back into solid ground. Streets are spared, so they become bridges.</summary>
    public class WaterPlan
    {
        private readonly CityMap map;
        private readonly bool fill;

        public HashSet<int> Cells { get; private set; }

        public WaterPlan(CityMap map, GroundPicture ground, HashSet<int> water, int from, int to, bool fill)
        {
            this.map = map;
            this.fill = fill;
            Cells = new HashSet<int>();
            var roads = new RoadGrid(map, Network.Road);
            int c0 = Math.Min(from % map.Columns, to % map.Columns), c1 = Math.Max(from % map.Columns, to % map.Columns);
            int r0 = Math.Min(from / map.Columns, to / map.Columns), r1 = Math.Max(from / map.Columns, to / map.Columns);
            for (int r = r0; r <= r1; r++)
                for (int c = c0; c <= c1; c++)
                {
                    int cell = map.CellIndex(c, r);
                    if (!map.IsVisible(cell) || !ground.TouchesTile(map.CellCenter(cell)) || !fill && water.Contains(cell)) continue;
                    if (WaterPainter.Around(map, cell, 1).Any(roads.Contains) && !(fill && water.Contains(cell))) continue;
                    Cells.Add(cell);
                }
        }

        /// <summary>Removes the footpaths from new water and leads them around it instead.</summary>
        public void Build(CityMap m)
        {
            if (fill) return;
            var paths = new RoadGrid(m, Network.Footpath);
            if (!Cells.Any(paths.Contains)) return;
            var ring = new HashSet<int>(Cells.SelectMany(c => WaterPainter.Around(m, c, 1)).Where(c => !Cells.Contains(c)));
            foreach (int cell in ring.Where(paths.Contains)) m.Split(Network.Footpath, cell);
            m.ClearCells(Network.Footpath, Cells);

            var roads = new RoadGrid(m, Network.Road);
            paths = new RoadGrid(m, Network.Footpath);
            ring.RemoveWhere(c => roads.Contains(c) || !map.IsVisible(c) || blocked.Contains(c));
            while (ring.Count > 0)
            {
                // Only parts that lead somewhere are useful.
                var part = new HashSet<int>();
                var open = new Stack<int>(new[] { ring.First() });
                while (open.Count > 0)
                {
                    int cell = open.Pop();
                    if (!ring.Remove(cell)) continue;
                    part.Add(cell);
                    foreach (int n in new[] { cell + 1, cell - 1, cell + m.Columns, cell - m.Columns }) if (ring.Contains(n)) open.Push(n);
                }
                if (part.Count < 2 || !part.Any(paths.Contains)) continue;
                foreach (int cell in part) m.Split(Network.Footpath, cell);
                foreach (int cell in part)
                    foreach (int n in new[] { cell + 1, cell + m.Columns })
                        if (part.Contains(n)) m.Link(Network.Footpath, cell, n);
            }
        }

        private HashSet<int> blocked = new HashSet<int>();

        /// <summary>The basins after the change.</summary>
        public HashSet<int> Apply(HashSet<int> water)
        {
            blocked = water;
            var result = new HashSet<int>(water);
            if (fill) result.ExceptWith(Cells); else result.UnionWith(Cells);
            return result;
        }
    }
}
