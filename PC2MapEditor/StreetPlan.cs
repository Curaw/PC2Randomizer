using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;

namespace PC2MapEditor
{
    /// <summary>What runs over the cells of a map in one of its waypoint networks.</summary>
    public class RoadGrid
    {
        public class Lane
        {
            public bool Forward, Backward, Down, Up;    // towards higher/lower columns and rows
            public bool AlongColumns { get { return Forward || Backward; } }
            public bool AlongRows { get { return Down || Up; } }
        }

        public readonly Dictionary<int, Lane> Cells = new Dictionary<int, Lane>();

        public RoadGrid(CityMap map, Network net)
        {
            var nodes = map.Networks[(int)net];
            foreach (var n in nodes)
                foreach (int t in n.Targets)
                {
                    int from = n.Cell, to = nodes[t].Cell;
                    foreach (int cell in CellsBetween(map, from, to))
                    {
                        Lane l;
                        if (!Cells.TryGetValue(cell, out l)) Cells[cell] = l = new Lane();
                        if (from / map.Columns == to / map.Columns) { l.Forward |= to > from; l.Backward |= to < from; }
                        else { l.Down |= to > from; l.Up |= to < from; }
                    }
                }
        }

        /// <summary>All cells from one to the other, or nothing if they are not in one line.</summary>
        public static IEnumerable<int> CellsBetween(CityMap map, int from, int to)
        {
            if (from == to || from / map.Columns != to / map.Columns && from % map.Columns != to % map.Columns) yield break;
            int step = Math.Sign(to - from) * (from / map.Columns == to / map.Columns ? 1 : map.Columns);
            for (int c = from; c != to; c += step) yield return c;
            yield return to;
        }

        public bool Contains(int cell) { return Cells.ContainsKey(cell); }
    }

    /// <summary>
    /// A straight street as the original cities have them: one lane per direction, a footpath on both sides and
    /// zebra crossings two tiles away from junctions. "Along" is the position on the street, "across" the one
    /// perpendicular to it; the lanes are at across and across + 1, the footpaths at across - 1 and across + 2.
    /// </summary>
    public class StreetPlan
    {
        private const int MaxStep = 8, JoinDistance = 2, MinLength = 4;

        private readonly CityMap map;
        private readonly bool columns;      // direction of the street
        private readonly int across;
        private readonly RoadGrid roads;
        private int start, end;
        private bool startJoined, endJoined;

        /// <summary>Why the street cannot be built, or null.</summary>
        public string Error { get; private set; }
        public int Length { get { return end - start + 1; } }

        public StreetPlan(CityMap map, int from, int to)
        {
            this.map = map;
            int dCol = to % map.Columns - from % map.Columns, dRow = to / map.Columns - from / map.Columns;
            columns = Math.Abs(dCol) >= Math.Abs(dRow);
            across = columns ? from / map.Columns : from % map.Columns;
            int a = columns ? from % map.Columns : from / map.Columns, b = a + (columns ? dCol : dRow);
            start = Math.Min(a, b);
            end = Math.Max(a, b);
            roads = new RoadGrid(map, Network.Road);
            startJoined = Join(ref start, -1);
            endJoined = Join(ref end, 1);
            Error = Check();
        }

        #region Planning

        private int Cell(int along, int offset)
        {
            return columns ? map.CellIndex(along, across + offset) : map.CellIndex(across + offset, along);
        }

        private int Along(int cell) { return columns ? cell % map.Columns : cell / map.Columns; }

        private bool IsRoad(int along, int offset)
        {
            int cell = Cell(along, offset);
            return cell >= 0 && roads.Contains(cell);
        }

        private bool IsParallel(int along, int offset)
        {
            RoadGrid.Lane l;
            return roads.Cells.TryGetValue(Cell(along, offset), out l) && (columns ? l.AlongColumns : l.AlongRows);
        }

        /// <summary>A lane of another street that crosses this one or ends at it.</summary>
        private bool IsJunction(int along)
        {
            for (int i = 0; i <= 1; i++)
            {
                RoadGrid.Lane l;
                if (!roads.Cells.TryGetValue(Cell(along, i), out l) || !(columns ? l.AlongRows : l.AlongColumns)) return false;
            }
            return IsRoad(along, -1) || IsRoad(along, 2);   // otherwise it is only the turning place of a dead end
        }

        /// <summary>Moves an end that is close to another street onto its far lane.</summary>
        private bool Join(ref int position, int direction)
        {
            for (int distance = 0; distance <= JoinDistance; distance++)
                foreach (int p in new[] { position + distance * direction, position - distance * direction })
                {
                    if (!IsJunction(p)) continue;
                    position = p;
                    while (IsJunction(position + direction)) position += direction;
                    return true;
                }
            for (int distance = 0; distance <= JoinDistance; distance++)
            {
                int p = position + distance * direction;
                if (!IsParallel(p, 0) || !IsParallel(p, 1)) continue;
                position = p;       // continues a street
                return true;
            }
            return false;
        }

        private string Check()
        {
            if (Length < MinLength) return "The street is too short.";
            for (int p = start; p <= end; p++)
                for (int i = -1; i <= 2; i++)
                {
                    int cell = Cell(p, i);
                    if (cell < 0 || !map.IsVisible(cell)) return "The street does not fit into the city.";
                    if (!IsParallel(p, i)) continue;
                    RoadGrid.Lane l = roads.Cells[cell];
                    bool path = i < 0 || i > 1;
                    bool opposite = !path && (IsForward(i) ? l.Backward && columns || l.Up && !columns : l.Forward && columns || l.Down && !columns);
                    // Streets that end here or cross may touch the first and the last tiles.
                    if ((path || opposite) && !NearJunction(p)) return "The street is too close to another one in the same direction.";
                }
            return null;
        }

        private bool NearJunction(int along) { return IsJunction(along - 1) || IsJunction(along) || IsJunction(along + 1); }

        /// <summary>Whether the lane at the offset leads to higher positions. Depends on the side people drive on.</summary>
        private bool IsForward(int offset) { return (offset == 1) == (columns != DrivesLeft); }

        private bool? drivesLeft;
        private bool DrivesLeft
        {
            get
            {
                if (drivesLeft == null)
                {
                    int left = 0, right = 0;
                    foreach (var c in roads.Cells)
                    {
                        RoadGrid.Lane next;
                        if (!roads.Cells.TryGetValue(c.Key + map.Columns, out next)) continue;
                        if (c.Value.Forward && !c.Value.Backward && next.Backward && !next.Forward) left++;
                        if (c.Value.Backward && !c.Value.Forward && next.Forward && !next.Backward) right++;
                    }
                    drivesLeft = left > right;
                }
                return drivesLeft.Value;
            }
        }

        /// <summary>Cells covered by the lanes and, if wanted, by the footpaths.</summary>
        public IEnumerable<int> GetCells(bool footpaths)
        {
            for (int p = start; p <= end; p++)
                for (int i = footpaths ? -1 : 0; i <= (footpaths ? 2 : 1); i++)
                    if (Cell(p, i) >= 0) yield return Cell(p, i);
        }

        #endregion

        #region Building

        /// <summary>Adds the waypoints and crossings to a map.</summary>
        public void Build(CityMap m)
        {
            BuildLanes(m);
            var lanes = new RoadGrid(m, Network.Road);
            ClearFootpaths(m);
            BuildFootpaths(m, lanes);
            BuildCrossings(m, lanes);
            UpdateCrossings(m);
        }

        private void BuildLanes(CityMap m)
        {
            // Turning places of former dead ends in the middle of the street are no longer needed.
            for (int p = start; p <= end; p++)
                if ((p > start || startJoined) && (p < end || endJoined) && !IsJunction(p))
                    m.RemoveLinks(Network.Road, Cell(p, 0), Cell(p, 1));

            for (int i = 0; i <= 1; i++)
            {
                if (IsForward(i)) Connect(m, Network.Road, start, end, i);
                else Connect(m, Network.Road, end, start, i);
            }
            int forward = IsForward(0) ? 0 : 1;
            if (!endJoined) m.Link(Network.Road, Cell(end, forward), Cell(end, 1 - forward));
            if (!startJoined) m.Link(Network.Road, Cell(start, 1 - forward), Cell(start, forward));
        }

        /// <summary>Lays a line of waypoints that shares its waypoints with everything it crosses.</summary>
        private void Connect(CityMap m, Network net, int from, int to, int offset)
        {
            var grid = new RoadGrid(m, net);
            int last = from, step = Math.Sign(to - from);
            m.Split(net, Cell(from, offset));
            for (int p = from + step; p != to + step; p += step)
            {
                if (p != to && !grid.Contains(Cell(p, offset)) && Math.Abs(p - last) < MaxStep) continue;
                m.Split(net, Cell(p, offset));
                m.Link(net, Cell(last, offset), Cell(p, offset));
                last = p;
            }
        }

        private void ClearFootpaths(CityMap m)
        {
            var grid = new RoadGrid(m, Network.Footpath);
            for (int p = start; p <= end; p++)
                foreach (int i in new[] { -1, 2 })
                    if (grid.Contains(Cell(p, i))) m.Split(Network.Footpath, Cell(p, i));
            for (int i = 0; i <= 1; i++)
                foreach (int p in new[] { start - 1, end + 1 })
                    if (Cell(p, i) >= 0 && grid.Contains(Cell(p, i))) m.Split(Network.Footpath, Cell(p, i));
            m.ClearCells(Network.Footpath, new HashSet<int>(GetCells(false)));
        }

        private void BuildFootpaths(CityMap m, RoadGrid lanes)
        {
            foreach (int i in new[] { -1, 2 })
            {
                int first = -1;
                for (int p = start; p <= end + 1; p++)
                {
                    bool free = p <= end && !lanes.Contains(Cell(p, i));
                    if (free && first < 0) first = p;
                    if (free || first < 0) continue;
                    if (p - 1 > first) Connect(m, Network.Footpath, first, p - 1, i);
                    first = -1;
                }
            }
            if (!startJoined) BuildEnd(m, lanes, start, -1);
            if (!endJoined) BuildEnd(m, lanes, end, 1);
        }

        /// <summary>Leads the footpath around a dead end.</summary>
        private void BuildEnd(CityMap m, RoadGrid lanes, int position, int direction)
        {
            int outside = position + direction;
            var cells = Enumerable.Range(-1, 4).Select(i => Cell(outside, i)).ToList();
            if (cells.Any(c => c < 0 || !map.IsVisible(c) || lanes.Contains(c))) return;
            Connect(m, Network.Footpath, position, outside, -1);
            Connect(m, Network.Footpath, position, outside, 2);
            ConnectAcross(m, outside, -1, 2);
        }

        private void ConnectAcross(CityMap m, int along, int from, int to)
        {
            var grid = new RoadGrid(m, Network.Footpath);
            int last = from;
            m.Split(Network.Footpath, Cell(along, from));
            for (int i = from + 1; i <= to; i++)
            {
                if (i != to && !grid.Contains(Cell(along, i))) continue;
                m.Split(Network.Footpath, Cell(along, i));
                m.Link(Network.Footpath, Cell(along, last), Cell(along, i));
                last = i;
            }
        }

        private void BuildCrossings(CityMap m, RoadGrid lanes)
        {
            for (int p = start; p <= end; p++)
            {
                if (!IsJunction(p)) continue;
                int first = p;
                while (p < end && IsJunction(p + 1)) p++;
                BuildOwnCrossing(m, first, -1);
                BuildOwnCrossing(m, p, 1);
                BuildSideCrossing(m, lanes, first, p, -1);
                BuildSideCrossing(m, lanes, first, p, 2);
            }
        }

        /// <summary>Crossing over the new street on one side of a junction.</summary>
        private void BuildOwnCrossing(CityMap m, int junction, int direction)
        {
            int p = junction + 2 * direction;
            if (p < start || p > end) return;
            for (int k = 1; k <= 3; k++)
                if (IsJunction(junction + k * direction)) return;
            if (IsRoad(p, -1) || IsRoad(p, 2)) return;
            ConnectAcross(m, p, -1, 2);
        }

        /// <summary>Crossing over the other street, whose old crossing may have been where the new street is now.</summary>
        private void BuildSideCrossing(CityMap m, RoadGrid lanes, int first, int last, int side)
        {
            int direction = side < 0 ? -1 : 1, row = side + direction;
            var paths = new RoadGrid(m, Network.Footpath);
            for (int i = 0; i < 4; i++)     // the other street has to go on, without a crossing or a junction close by
                for (int p = first; p <= last; p++)
                {
                    RoadGrid.Lane l;
                    int cell = Cell(p, side + i * direction);
                    if (cell < 0 || !lanes.Cells.TryGetValue(cell, out l) || (columns ? l.AlongColumns : l.AlongRows) || paths.Contains(cell)) return;
                }
            foreach (int p in new[] { first - 1, last + 1 })
                for (int i = 0; i <= 1; i++)
                {
                    int cell = Cell(p, side + i * direction);
                    if (cell < 0 || !map.IsVisible(cell) || lanes.Contains(cell)) return;
                }
            foreach (int p in new[] { first - 1, last + 1 }) ConnectAcross(m, p, Math.Min(side, row), Math.Max(side, row));
            Connect(m, Network.Footpath, first - 1, last + 1, row);
        }

        /// <summary>A cell is a zebra crossing where a footpath runs over a lane. This is true in every shipped city.</summary>
        private void UpdateCrossings(CityMap m)
        {
            Func<CityMap, HashSet<int>> find = x =>
            {
                var paths = new RoadGrid(x, Network.Footpath);
                return new HashSet<int>(new RoadGrid(x, Network.Road).Cells.Keys.Where(paths.Contains));
            };
            HashSet<int> before = find(map), after = find(m);
            foreach (int cell in before.Except(after)) m.SetCrossing(cell, false);
            foreach (int cell in after.Except(before)) m.SetCrossing(cell, true);
        }

        #endregion
    }
}
