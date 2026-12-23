using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;

namespace PC2MapEditor
{
    /// <summary>One grid cell that carries data. Empty cells are not stored.</summary>
    public class MapCell
    {
        // Bytes between the cell index and the two sprite slots. Every field in here holds its
        // default in all shipped cities except the crossing marker, so it is kept as a blob.
        private const int MarkerOffset = 2;
        public const int AttributeSize = 26;

        public byte[] Attributes;       // i16 +24, i32 +30 (crossing), i32 +34, i32 +38, i32 +28, i32 +1C, u8[4] +2C
        public int FloorSprite = -1;    // only used by restaurant interiors
        public byte[] FloorName;
        public int Sprite = -1;
        public byte[] SpriteName;       // raw 50 byte buffer, kept so untouched files stay identical

        public MapCell()
        {
            Attributes = new byte[AttributeSize];
            BitConverter.GetBytes((short)-1).CopyTo(Attributes, 0);
            BitConverter.GetBytes(-1).CopyTo(Attributes, MarkerOffset);
            BitConverter.GetBytes(-1).CopyTo(Attributes, 18);
        }

        /// <summary>True if the cell belongs to a zebra crossing.</summary>
        public bool IsCrossing
        {
            get { return BitConverter.ToInt32(Attributes, MarkerOffset) == 0; }
            set { BitConverter.GetBytes(value ? 0 : -1).CopyTo(Attributes, MarkerOffset); }
        }

        public string Name
        {
            get { return SpriteName == null ? null : CityMap.ReadZeroTerminated(SpriteName); }
        }

        public bool IsEmpty { get { return Sprite < 0 && FloorSprite < 0 && !IsCrossing; } }

        public void SetSprite(int id, string name)
        {
            Sprite = id;
            SpriteName = null;
            if (id < 0) return;
            SpriteName = new byte[CityMap.NameSize];
            Encoding.GetEncoding(1252).GetBytes(name, 0, name.Length, SpriteName, 0);
        }

        public MapCell Clone()
        {
            var c = (MapCell)MemberwiseClone();
            c.Attributes = (byte[])Attributes.Clone();
            return c;   // name buffers are replaced, never modified, so they can be shared
        }
    }

    /// <summary>A waypoint of the footpath or road network.</summary>
    public class MapNode
    {
        public const int MaxLinks = 8;

        public byte Unknown0, Unknown3, Unknown4, Unknown33;
        public ushort Id;
        public int Cell;
        public short[] Links = { -1, -1, -1, -1, -1, -1, -1, -1 };  // indices into the same network

        public IEnumerable<int> Targets { get { return Links.Where(l => l >= 0).Select(l => (int)l); } }
        public int LinkCount { get { return Links.Count(l => l >= 0); } }

        public bool AddLink(int target)
        {
            if (Array.IndexOf(Links, (short)target) >= 0) return true;
            int free = Array.IndexOf(Links, (short)-1);
            if (free < 0) return false;
            Links[free] = (short)target;
            return true;
        }

        public void RemoveLink(int target)
        {
            Links = Pad(Links.Where(l => l >= 0 && l != target));
        }

        /// <summary>Drops links to a deleted node and closes the gap it leaves in the index.</summary>
        public void NodeDeleted(int index)
        {
            if (!Links.Any(l => l >= index)) return;
            if (Links.Any(l => l == index)) RemoveLink(index);
            for (int i = 0; i < Links.Length; i++)
                if (Links[i] > index) Links[i]--;
        }

        private static short[] Pad(IEnumerable<short> links)
        {
            return links.Concat(Enumerable.Repeat((short)-1, MaxLinks)).Take(MaxLinks).ToArray();
        }

        public MapNode Clone()
        {
            var n = (MapNode)MemberwiseClone();
            n.Links = (short[])Links.Clone();
            return n;
        }
    }

    public enum Network { Footpath = 0, Road = 1 }

    /// <summary>
    /// Reader and writer for the "Isokarten\*.iso" files. The layout follows the loader in
    /// fastfood2.exe (0x4EB900) and is described in README.md.
    /// </summary>
    public class CityMap
    {
        public const int NameSize = 50;
        public const int WorldWidth = 4608, WorldHeight = 2304;     // visible part of the grid in pixels
        public const int BackgroundX = 256, BackgroundY = 128;      // the 4096x2048 picture sits centred in it
        public const int MaxRoadLinks = 3;                          // highest number used by any shipped city

        private const int HeaderInts = 20;

        private int[] header;
        private byte[] backgroundName;
        private ushort lastNodeId;
        private int unknownF0;
        private int[] trailer;      // optional list at the end, unused by the shipped maps
        private int trailerFlag;

        public SortedDictionary<int, MapCell> Cells { get; private set; }
        public List<MapNode>[] Networks { get; private set; }

        public int Columns { get { return header[6]; } }
        public int Rows { get { return header[7]; } }
        public bool IsCity { get { return header[2] == 64 && header[3] == 32; } }
        public string BackgroundName { get { return ReadZeroTerminated(backgroundName); } }
        private int OriginX { get { return header[10]; } }
        private int OriginY { get { return header[11]; } }

        private CityMap() { }

        #region Reading and writing

        public static CityMap Load(string path) { return Parse(File.ReadAllBytes(path)); }

        public static CityMap Parse(byte[] data)
        {
            try
            {
                using (var r = new BinaryReader(new MemoryStream(data)))
                {
                    var map = new CityMap();
                    map.Read(r);
                    if (r.BaseStream.Position != data.Length)
                        throw new InvalidDataException("Unexpected data after the end of the map.");
                    return map;
                }
            }
            catch (EndOfStreamException)
            {
                throw new InvalidDataException("The file ends unexpectedly. It is not a valid map.");
            }
        }

        private void Read(BinaryReader r)
        {
            header = new int[HeaderInts];
            for (int i = 0; i < HeaderInts; i++) header[i] = r.ReadInt32();
            if (header[0] != 16 || header[1] != 0 || Columns <= 0 || Rows <= 0 || Columns > 1000 || Rows > 1000)
                throw new InvalidDataException("This is not a Pizza Connection 2 map, or it uses an unknown version.");

            backgroundName = ReadExact(r, 30);
            lastNodeId = r.ReadUInt16();
            unknownF0 = r.ReadInt32();

            int[] counts = { r.ReadInt32(), r.ReadInt32() };
            Networks = new List<MapNode>[2];
            for (int k = 0; k < 2; k++)
            {
                if (counts[k] < 0 || counts[k] > short.MaxValue) throw new InvalidDataException("Invalid number of waypoints.");
                Networks[k] = new List<MapNode>(counts[k]);
                for (int i = 0; i < counts[k]; i++) Networks[k].Add(ReadNode(r, counts[k]));
            }

            Cells = new SortedDictionary<int, MapCell>();
            for (int i = 0; i < Columns * Rows;)
            {
                int flag = r.ReadInt32();
                if (flag == 1)      // run of empty cells
                {
                    int count = r.ReadInt32();
                    if (count <= 0) throw new InvalidDataException("Invalid run of empty cells.");
                    i += count;
                    continue;
                }
                int index = r.ReadInt32();
                if (flag != 0 || index != i) throw new InvalidDataException("Cell " + i + " is damaged.");
                var c = new MapCell { Attributes = ReadExact(r, MapCell.AttributeSize) };
                c.FloorSprite = r.ReadInt32();
                if (c.FloorSprite >= 0) c.FloorName = ReadExact(r, NameSize);
                c.Sprite = r.ReadInt32();
                if (c.Sprite >= 0) c.SpriteName = ReadExact(r, NameSize);
                Cells.Add(i++, c);
            }

            trailerFlag = r.ReadInt32();
            if (trailerFlag != 1) return;
            int n = r.ReadInt32();
            if (n < 0 || n > 1000000) throw new InvalidDataException("Invalid trailer.");
            trailer = new int[n + 1];
            for (int i = 0; i <= n; i++) trailer[i] = r.ReadInt32();
        }

        private MapNode ReadNode(BinaryReader r, int count)
        {
            var n = new MapNode { Unknown0 = r.ReadByte(), Id = r.ReadUInt16(), Unknown3 = r.ReadByte(), Unknown4 = r.ReadByte(), Cell = r.ReadInt32() };
            int x = r.ReadInt32(), y = r.ReadInt32();
            if (n.Cell < 0 || n.Cell >= Columns * Rows || new Point(x, y) != NodePosition(n.Cell))
                throw new InvalidDataException("Waypoint " + n.Id + " has an invalid position.");
            for (int i = 0; i < MapNode.MaxLinks; i++)
            {
                n.Links[i] = r.ReadInt16();
                if (n.Links[i] < -1 || n.Links[i] >= count) throw new InvalidDataException("Waypoint " + n.Id + " has an invalid link.");
            }
            n.Unknown33 = r.ReadByte();
            return n;
        }

        public byte[] ToBytes()
        {
            var ms = new MemoryStream();
            using (var w = new BinaryWriter(ms))
            {
                foreach (int v in header) w.Write(v);
                w.Write(backgroundName);
                w.Write(lastNodeId);
                w.Write(unknownF0);
                foreach (var net in Networks) w.Write(net.Count);
                foreach (var n in Networks.SelectMany(net => net))
                {
                    Point p = NodePosition(n.Cell);
                    w.Write(n.Unknown0); w.Write(n.Id); w.Write(n.Unknown3); w.Write(n.Unknown4);
                    w.Write(n.Cell); w.Write(p.X); w.Write(p.Y);
                    foreach (short l in n.Links) w.Write(l);
                    w.Write(n.Unknown33);
                }

                int next = 0;
                foreach (var pair in Cells)
                {
                    WriteEmptyRun(w, pair.Key - next);
                    next = pair.Key + 1;
                    MapCell c = pair.Value;
                    w.Write(0);
                    w.Write(pair.Key);
                    w.Write(c.Attributes);
                    w.Write(c.FloorSprite);
                    if (c.FloorSprite >= 0) w.Write(c.FloorName);
                    w.Write(c.Sprite);
                    if (c.Sprite >= 0) w.Write(c.SpriteName);
                }
                WriteEmptyRun(w, Columns * Rows - next);

                w.Write(trailerFlag);
                if (trailerFlag == 1)
                {
                    w.Write(trailer.Length - 1);
                    foreach (int v in trailer) w.Write(v);
                }
            }
            return ms.ToArray();
        }

        private static void WriteEmptyRun(BinaryWriter w, int count)
        {
            if (count <= 0) return;
            w.Write(1);
            w.Write(count);
        }

        private static byte[] ReadExact(BinaryReader r, int count)
        {
            byte[] b = r.ReadBytes(count);
            if (b.Length != count) throw new EndOfStreamException();
            return b;
        }

        internal static string ReadZeroTerminated(byte[] b)
        {
            int n = Array.IndexOf(b, (byte)0);
            return Encoding.GetEncoding(1252).GetString(b, 0, n < 0 ? b.Length : n);
        }

        #endregion

        #region Geometry - "world" coordinates have their origin at the top left of the visible area

        private Point NodePosition(int cell)
        {
            int row = cell / Columns, col = cell % Columns;
            return new Point((Rows - row + col) * 32 + 32, (row + col) * 16 + 48);
        }

        /// <summary>Centre of the 64x32 diamond that a cell covers on the ground.</summary>
        public Point CellCenter(int cell)
        {
            Point p = NodePosition(cell);
            return new Point(p.X - OriginX, p.Y - OriginY);
        }

        /// <summary>Cell under a world position, or -1 outside the visible area.</summary>
        public int CellAt(double x, double y)
        {
            if (x < 0 || y < 0 || x > WorldWidth || y > WorldHeight) return -1;
            double diff = (x + OriginX - 32) / 32 - Rows;   // col - row
            double sum = (y + OriginY - 48) / 16;           // col + row
            int col = (int)Math.Floor((sum + diff) / 2 + 0.5), row = (int)Math.Floor((sum - diff) / 2 + 0.5);
            int cell = CellIndex(col, row);
            return cell >= 0 && IsVisible(cell) ? cell : -1;
        }

        public int CellIndex(int col, int row)
        {
            return col < 0 || row < 0 || col >= Columns || row >= Rows ? -1 : row * Columns + col;
        }

        /// <summary>The game throws away cells outside of this area, so nothing may be put there.</summary>
        public bool IsVisible(int cell)
        {
            Point p = CellCenter(cell);
            return p.X >= 0 && p.Y >= 0 && p.X <= WorldWidth && p.Y <= WorldHeight;
        }

        /// <summary>Cells in the order in which the game paints them (back to front).</summary>
        public IEnumerable<KeyValuePair<int, MapCell>> CellsInPaintOrder()
        {
            return Cells.OrderBy(c => c.Key / Columns + c.Key % Columns).ThenBy(c => c.Key % Columns);
        }

        #endregion

        #region Editing

        public MapCell GetCell(int cell)
        {
            MapCell c;
            return Cells.TryGetValue(cell, out c) ? c : null;
        }

        public bool HasSprite(int cell)
        {
            MapCell c = GetCell(cell);
            return c != null && c.Sprite >= 0;
        }

        public void SetSprite(int cell, int id, string name) { Change(cell, c => c.SetSprite(id, name)); }

        public void RemoveSprite(int cell) { Change(cell, c => c.SetSprite(-1, null)); }

        public void MoveSprite(int from, int to)
        {
            MapCell c = GetCell(from);
            int id = c.Sprite;
            string name = c.Name;
            RemoveSprite(from);
            SetSprite(to, id, name);
        }

        public void ToggleCrossing(int cell) { Change(cell, c => c.IsCrossing = !c.IsCrossing); }

        public void SetCrossing(int cell, bool value) { Change(cell, c => c.IsCrossing = value); }

        private void Change(int cell, Action<MapCell> action)
        {
            MapCell c = GetCell(cell) ?? new MapCell();
            action(c);
            if (c.IsEmpty) Cells.Remove(cell);
            else Cells[cell] = c;
        }

        public int FindNode(Network net, int cell) { return Networks[(int)net].FindIndex(n => n.Cell == cell); }

        public int AddNode(Network net, int cell)
        {
            var list = Networks[(int)net];
            list.Add(new MapNode { Id = NextNodeId(), Cell = cell });
            return list.Count - 1;
        }

        private ushort NextNodeId()
        {
            if (lastNodeId < ushort.MaxValue) return ++lastNodeId;
            var used = new HashSet<ushort>(Networks.SelectMany(n => n).Select(n => n.Id));
            for (ushort id = 1; id < ushort.MaxValue; id++)
                if (!used.Contains(id)) return id;
            throw new InvalidOperationException("Too many waypoints.");
        }

        public void RemoveNode(Network net, int index)
        {
            var list = Networks[(int)net];
            list.RemoveAt(index);
            foreach (var n in list) n.NodeDeleted(index);
        }

        /// <summary>Adds or removes a link. Footpaths are always walkable both ways, roads are one-way.</summary>
        /// <returns>false if one of the waypoints has no room for another link.</returns>
        public bool ToggleLink(Network net, int from, int to)
        {
            var list = Networks[(int)net];
            MapNode a = list[from], b = list[to];
            if (a.Targets.Contains(to))
            {
                a.RemoveLink(to);
                if (net == Network.Footpath) b.RemoveLink(from);
                return true;
            }
            if (!CanLink(net, from)) return false;
            if (net == Network.Road) return a.AddLink(to);
            if (!CanLink(net, to)) return false;
            return a.AddLink(to) && b.AddLink(from);
        }

        /// <summary>Makes sure that there is a waypoint on the cell and that all connections over the cell use it.</summary>
        public int Split(Network net, int cell)
        {
            var list = Networks[(int)net];
            int node = FindNode(net, cell);
            if (node < 0) node = AddNode(net, cell);
            for (int i = 0; i < list.Count; i++)
                foreach (int t in list[i].Targets.ToList())
                {
                    if (list[i].Cell == cell || list[t].Cell == cell || !RoadGrid.CellsBetween(this, list[i].Cell, list[t].Cell).Contains(cell)) continue;
                    list[i].RemoveLink(t);
                    list[i].AddLink(node);
                    list[node].AddLink(t);
                }
            return node;
        }

        /// <summary>Connects the waypoints of two cells if they are not connected yet.</summary>
        public void Link(Network net, int fromCell, int toCell)
        {
            var list = Networks[(int)net];
            int from = FindNode(net, fromCell), to = FindNode(net, toCell);
            if (!list[from].AddLink(to) || net == Network.Footpath && !list[to].AddLink(from))
                throw new InvalidOperationException("A waypoint has too many connections.");
        }

        /// <summary>Removes the connections between two cells in both directions.</summary>
        public void RemoveLinks(Network net, int cellA, int cellB)
        {
            var list = Networks[(int)net];
            foreach (var n in list.Where(n => n.Cell == cellA || n.Cell == cellB))
                foreach (int t in n.Targets.Where(t => list[t].Cell == (n.Cell == cellA ? cellB : cellA)).ToList()) n.RemoveLink(t);
        }

        /// <summary>Removes everything that runs over the cells, and waypoints that lose all connections by that.</summary>
        public void ClearCells(Network net, HashSet<int> cells)
        {
            var list = Networks[(int)net];
            var affected = new HashSet<MapNode>();
            foreach (var n in list)
                foreach (int t in n.Targets.ToList())
                {
                    if (!RoadGrid.CellsBetween(this, n.Cell, list[t].Cell).Any(cells.Contains)) continue;
                    n.RemoveLink(t);
                    affected.Add(n);
                    affected.Add(list[t]);
                }
            for (int i = list.Count - 1; i >= 0; i--)
                if (cells.Contains(list[i].Cell) || affected.Contains(list[i]) && list[i].LinkCount == 0) RemoveNode(net, i);
        }

        public bool CanLink(Network net, int index)
        {
            return Networks[(int)net][index].LinkCount < (net == Network.Road ? MaxRoadLinks : MapNode.MaxLinks);
        }

        public CityMap Clone()
        {
            var m = (CityMap)MemberwiseClone();
            m.Cells = new SortedDictionary<int, MapCell>();
            foreach (var c in Cells) m.Cells.Add(c.Key, c.Value.Clone());
            m.Networks = Networks.Select(n => n.Select(x => x.Clone()).ToList()).ToArray();
            return m;
        }

        #endregion

        /// <summary>Number of separate pieces of a network, ignoring the direction of lanes and lonely waypoints.</summary>
        public int CountParts(Network net)
        {
            var list = Networks[(int)net];
            var parent = Enumerable.Range(0, list.Count).ToArray();
            Func<int, int> root = i => { while (parent[i] != i) i = parent[i] = parent[parent[i]]; return i; };
            for (int i = 0; i < list.Count; i++)
                foreach (int t in list[i].Targets) parent[root(i)] = root(t);
            return Enumerable.Range(0, list.Count).Where(i => list[i].LinkCount > 0).Select(root).Distinct().Count();
        }

        // Building types that every shipped city contains at least once.
        private static readonly string[,] ExpectedBuildings =
        {
            { "H_LEERPIZZ", "empty restaurant" }, { "H_LAGERLE", "empty warehouse" }, { "H_LIEFERANT", "supplier" },
            { "H_BANK", "bank" }, { "H_KNAST", "prison" }, { "H_STADTVER", "town hall" }, { "H_STADION", "stadium" },
            { "H_BAHNHOF", "railway station" }, { "H_BUERO", "office" }, { "H_FABRIK", "factory" }, { "H_HOTEL", "hotel" },
            { "H_KAUFHAUS", "department store" }, { "H_KINO", "cinema" }, { "H_KIRCHE", "church" }, { "H_KNEIPE", "pub" },
            { "H_OPER", "opera" }, { "H_SCHULE", "school" }, { "H_UBAHN", "subway entrance" }, { "H_UNI", "university" },
        };

        /// <summary>Lists everything that never occurs in a shipped city and may therefore upset the game.</summary>
        public List<string> Validate()
        {
            var result = new List<string>();
            var names = Cells.Values.Where(c => c.Sprite >= 0).Select(c => c.Name).ToList();
            for (int i = 0; i < ExpectedBuildings.GetLength(0); i++)
                if (!names.Any(n => n.StartsWith(ExpectedBuildings[i, 0], StringComparison.OrdinalIgnoreCase)))
                    result.Add("No " + ExpectedBuildings[i, 1] + " (" + ExpectedBuildings[i, 0] + "...)");

            int lonely = Networks[0].Count(n => n.LinkCount == 0);
            if (lonely > 0) result.Add(lonely + " footpath waypoint(s) without a connection");
            int deadEnds = Networks[1].Count(n => n.LinkCount == 0);
            if (deadEnds > 0) result.Add(deadEnds + " road waypoint(s) that lead nowhere");
            int parts = CountParts(Network.Footpath);
            if (parts > 1) result.Add("The footpaths consist of " + parts + " parts that are not connected");
            parts = CountParts(Network.Road);
            if (parts > 1) result.Add("The roads consist of " + parts + " parts that are not connected");
            if (Networks[0].Count == 0) result.Add("No footpaths");
            if (Networks[1].Count == 0) result.Add("No roads");
            return result;
        }
    }
}
