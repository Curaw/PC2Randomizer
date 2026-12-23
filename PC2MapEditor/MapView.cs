using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Linq;
using System.Windows.Forms;

namespace PC2MapEditor
{
    public enum Tool { Select, Place, Erase, Crossing, Footpath, Road, Street, Ground, Water }

    /// <summary>Shows a city and turns mouse input into edits.</summary>
    public class MapView : Control
    {
        private const float MinZoom = 0.15f, MaxZoom = 4f;
        private const int UndoLimit = 100;

        private class State
        {
            public CityMap Map;
            public HashSet<int> Water;              // null as long as nobody asked for it
            public Dictionary<int, byte[]> Tiles;   // repainted ground, all other tiles are as they were opened
        }

        private readonly List<State> undo = new List<State>(), redo = new List<State>();
        private Dictionary<int, byte[]> tiles = new Dictionary<int, byte[]>();
        private CityMap openedMap;                              // belongs to the ground as it was opened
        private HashSet<int> water;                             // tiles that belong to a basin, null if not known yet
        private WaterPainter waterPainter;
        private WaterPlan waterPlan;
        private int waterStart = -1, waterTarget = -1;
        private GroundPainter painter;                          // created when it is needed for the first time
        private List<KeyValuePair<int, MapCell>> paintOrder;    // cached, rebuilt after every change
        private object savedState;                              // the map instance state that is on disk

        private float zoom = 0.5f;
        private PointF origin;              // world position of the top left corner
        private Point mouseDown, lastMouse;
        private bool panning, dragging, pressed;
        private int hoverCell = -1, hoverObject = -1;
        private int selectedCell = -1, selectedNode = -1;
        private Tool tool;
        private SpriteInfo brush;
        private int streetStart = -1;
        private StreetPlan street;
        private int streetTarget = -1;
        private List<int> obstacles = new List<int>();
        private int groundSource = -1, strokeStart = -1, groundSize = 1;
        private Dictionary<int, byte[]> stroke;                 // tiles painted since the mouse button went down

        public event EventHandler MapChanged;           // content, undo state or selection
        public event EventHandler<string> StatusChanged;
        public event EventHandler<SpriteInfo> BrushPicked;

        public CityMap Map { get; private set; }
        public GameData Data { get; set; }
        public GroundPicture Ground { get; private set; }
        public bool ShowGround = true, ShowObjects = true, ShowGrid, ShowCrossings, ShowFootpaths, ShowRoads;

        public MapView()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint
                | ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
            BackColor = Color.FromArgb(40, 40, 40);
        }

        #region State

        public bool CanUndo { get { return undo.Count > 0; } }
        public bool CanRedo { get { return redo.Count > 0; } }
        public bool IsModified { get { return Map != null && Map != savedState; } }

        /// <param name="knownWater">The tiles with water if they are known, otherwise they are detected.</param>
        public void Open(CityMap map, GroundPicture ground, string city = null, HashSet<int> knownWater = null)
        {
            if (Ground != null) Ground.Dispose();
            Map = openedMap = map;
            Ground = ground;
            tiles = new Dictionary<int, byte[]>();
            painter = null;
            waterPainter = null;
            openedWater = water = knownWater;
            waterKnown = knownWater != null;
            City = city;
            groundSource = -1;
            savedState = map;
            undo.Clear();
            redo.Clear();
            ClearSelection();
            ZoomToFit();
            OnMapChanged();
        }

        /// <summary>City whose ground is shown, or null.</summary>
        public string City { get; private set; }
        private HashSet<int> openedWater;
        private bool waterKnown;        // it came with the map

        private HashSet<int> Water
        {
            get { return water ?? (water = openedWater ?? (openedWater = WaterPainter.Detect(openedMap, Ground))); }
        }

        /// <summary>The tiles with water, or null if nobody has changed them.</summary>
        public HashSet<int> KnownWater { get { return waterKnown || water != openedWater ? water : null; } }

        public void MarkSaved()
        {
            savedState = Map;
            OnMapChanged();
        }

        public Tool Tool
        {
            get { return tool; }
            set
            {
                tool = value;
                CancelDrag();
                ClearSelection();
                Cursor = tool == Tool.Select ? Cursors.Default : Cursors.Cross;
                Invalidate();
            }
        }

        public SpriteInfo Brush
        {
            get { return brush; }
            set { brush = value; Invalidate(); }
        }

        private Network ActiveNetwork { get { return tool == Tool.Road ? Network.Road : Network.Footpath; } }
        private bool IsNetworkTool { get { return tool == Tool.Road || tool == Tool.Footpath; } }
        private List<MapNode> Nodes { get { return Map.Networks[(int)ActiveNetwork]; } }

        private void ClearSelection()
        {
            selectedCell = selectedNode = hoverObject = -1;
        }

        // Every edit works on a fresh copy, so the previous instance is the undo step.
        private void Edit(Action<CityMap> action, Func<CityMap, Dictionary<int, byte[]>> paint = null, HashSet<int> nextWater = null)
        {
            CityMap next = Map.Clone();
            action(next);
            var nextTiles = tiles;
            if (paint != null)
            {
                nextTiles = new Dictionary<int, byte[]>(tiles);
                foreach (var t in paint(next)) nextTiles[t.Key] = t.Value;
            }
            undo.Add(new State { Map = Map, Tiles = tiles, Water = water });
            if (nextWater != null) water = nextWater;
            if (undo.Count > UndoLimit) undo.RemoveAt(0);
            redo.Clear();
            Map = next;
            ShowTiles(nextTiles);
            OnMapChanged();
        }

        public void Undo() { Step(undo, redo); }
        public void Redo() { Step(redo, undo); }

        private void Step(List<State> from, List<State> to)
        {
            if (from.Count == 0 || pressed) return;
            to.Add(new State { Map = Map, Tiles = tiles, Water = water });
            Map = from[from.Count - 1].Map;
            ShowTiles(from[from.Count - 1].Tiles);
            water = from[from.Count - 1].Water;
            from.RemoveAt(from.Count - 1);
            ClearSelection();
            OnMapChanged();
        }

        /// <summary>Updates the ground picture to another set of repainted tiles.</summary>
        private void ShowTiles(Dictionary<int, byte[]> next)
        {
            if (Ground != null && next != tiles)
                foreach (int cell in tiles.Keys.Union(next.Keys))
                {
                    byte[] a, b;
                    tiles.TryGetValue(cell, out a);
                    next.TryGetValue(cell, out b);
                    if (a != b) Ground.SetTile(Map.CellCenter(cell), b ?? Ground.GetTile(Map.CellCenter(cell), true));
                }
            tiles = next;
        }

        private void OnMapChanged()
        {
            paintOrder = null;
            if (MapChanged != null) MapChanged(this, EventArgs.Empty);
            Invalidate();
        }

        private DateTime messageUntil;

        /// <summary>Shows a message that mouse movements do not replace immediately.</summary>
        private void Status(string text)
        {
            messageUntil = DateTime.UtcNow.AddSeconds(5);
            ShowStatus(text);
        }

        private void ShowStatus(string text)
        {
            if (StatusChanged != null) StatusChanged(this, text);
        }

        #endregion

        #region Commands

        public void DeleteSelection()
        {
            if (Map == null || pressed) return;
            if (IsNetworkTool && selectedNode >= 0)
            {
                int node = selectedNode;
                selectedNode = -1;
                Edit(m => m.RemoveNode(ActiveNetwork, node));
            }
            else if (selectedCell >= 0)
            {
                int cell = selectedCell;
                selectedCell = -1;
                Edit(m => m.RemoveSprite(cell));
            }
        }

        /// <summary>Switches the selected object or the brush to its next variant.</summary>
        public void Rotate()
        {
            if (Map == null || pressed) return;
            if (tool == Tool.Place && brush != null)
            {
                PickBrush(Data.NextVariant(brush));
                return;
            }
            if (tool != Tool.Select || selectedCell < 0) return;
            SpriteInfo current = Data.Find(Map.GetCell(selectedCell).Name);
            SpriteInfo next = current == null ? null : Data.NextVariant(current);
            if (next == current) Status("This object has no other orientation.");
            else Edit(m => m.SetSprite(selectedCell, next.Id, next.Name));
        }

        /// <summary>Uses the object under the cursor (or the selected one) as brush.</summary>
        public void PickFromMap()
        {
            if (Map == null || pressed) return;
            if (tool == Tool.Ground)
            {
                PickGround(CellAt(lastMouse));
                return;
            }
            int cell = HitObject(ToWorld(lastMouse));
            if (cell < 0) cell = selectedCell;
            if (cell >= 0) PickBrush(Data.Find(Map.GetCell(cell).Name));
        }

        private void PickBrush(SpriteInfo s)
        {
            if (s != null && BrushPicked != null) BrushPicked(this, s);
        }

        public void Nudge(int dCol, int dRow)
        {
            if (Map == null || tool != Tool.Select || selectedCell < 0 || pressed) return;
            int col = selectedCell % Map.Columns + dCol, row = selectedCell / Map.Columns + dRow;
            MoveObject(selectedCell, Map.CellIndex(col, row));
        }

        public void Deselect()
        {
            CancelDrag();
            ClearSelection();
            Invalidate();
        }

        private void MoveObject(int from, int to)
        {
            if (from == to || !CanPlaceAt(to)) return;
            selectedCell = to;
            Edit(m => m.MoveSprite(from, to));
        }

        private bool CanPlaceAt(int cell)
        {
            if (cell < 0 || !Map.IsVisible(cell)) Status("This is outside of the city.");
            else if (Map.HasSprite(cell)) Status("There is already an object with its base on this tile.");
            else return true;
            return false;
        }

        #endregion

        #region Coordinates

        private PointF ToWorld(Point p) { return new PointF(p.X / zoom + origin.X, p.Y / zoom + origin.Y); }

        private int CellAt(Point p)
        {
            PointF w = ToWorld(p);
            return Map.CellAt(w.X, w.Y);
        }

        public void ZoomToFit()
        {
            if (Width <= 0 || Height <= 0) return;
            const int w = CityMap.WorldWidth - CityMap.BackgroundX, h = CityMap.WorldHeight - CityMap.BackgroundY;
            zoom = Math.Max(MinZoom, Math.Min((float)Width / w, (float)Height / h));
            origin = new PointF((CityMap.WorldWidth - Width / zoom) / 2, (CityMap.WorldHeight - Height / zoom) / 2);
            Invalidate();
        }

        public void SetZoom(float value, Point anchor)
        {
            PointF w = ToWorld(anchor);
            zoom = Math.Max(MinZoom, Math.Min(MaxZoom, value));
            if (Math.Abs(zoom - 1) < 0.08f) zoom = 1;   // snap to the original size
            origin = new PointF(w.X - anchor.X / zoom, w.Y - anchor.Y / zoom);
            LimitOrigin();
            Invalidate();
        }

        private void LimitOrigin()
        {
            float halfW = Width / zoom / 2, halfH = Height / zoom / 2;
            origin.X = Math.Max(-halfW, Math.Min(CityMap.WorldWidth - halfW, origin.X));
            origin.Y = Math.Max(-halfH, Math.Min(CityMap.WorldHeight - halfH, origin.Y));
        }

        public float Zoom { get { return zoom; } }

        /// <summary>Topmost object with a visible pixel at the position, or -1.</summary>
        private int HitObject(PointF w)
        {
            if (!ShowObjects) return -1;
            var order = PaintOrder;
            for (int i = order.Count - 1; i >= 0; i--)
            {
                Sprite s = GetSprite(order[i].Value);
                if (s == null) continue;
                Point c = Map.CellCenter(order[i].Key);
                int x = (int)Math.Floor(w.X) - c.X - s.OffsetX, y = (int)Math.Floor(w.Y) - c.Y - s.OffsetY;
                if (x >= 0 && y >= 0 && x < s.Image.Width && y < s.Image.Height && s.Image.GetPixel(x, y).A > 0)
                    return order[i].Key;
            }
            return -1;
        }

        private int HitNode(Point p)
        {
            int best = -1;
            float bestDistance = 9;     // screen pixels
            for (int i = 0; i < Nodes.Count; i++)
            {
                PointF s = ToScreen(Map.CellCenter(Nodes[i].Cell));
                float d = Math.Max(Math.Abs(s.X - p.X), Math.Abs(s.Y - p.Y));
                if (d >= bestDistance) continue;
                bestDistance = d;
                best = i;
            }
            return best;
        }

        private PointF ToScreen(Point world) { return new PointF((world.X - origin.X) * zoom, (world.Y - origin.Y) * zoom); }

        #endregion

        #region Mouse

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            Focus();
            if (Map == null || pressed || panning) return;
            mouseDown = lastMouse = e.Location;
            if (e.Button == MouseButtons.Right || e.Button == MouseButtons.Middle) panning = true;
            else if (e.Button == MouseButtons.Left) LeftDown(e.Location);
            Invalidate();
        }

        private void LeftDown(Point p)
        {
            int cell = CellAt(p);
            switch (tool)
            {
                case Tool.Select:
                    selectedCell = HitObject(ToWorld(p));
                    pressed = selectedCell >= 0;
                    break;
                case Tool.Place:
                    if (brush == null) Status("Choose an object from the list first.");
                    else if (CanPlaceAt(cell)) Edit(m => m.SetSprite(cell, brush.Id, brush.Name));
                    break;
                case Tool.Erase:
                    int hit = HitObject(ToWorld(p));
                    hoverObject = -1;
                    if (hit >= 0) Edit(m => m.RemoveSprite(hit));
                    break;
                case Tool.Crossing:
                    if (cell >= 0) Edit(m => m.ToggleCrossing(cell));
                    break;
                case Tool.Street:
                    if (Ground == null) Status("There is no ground picture for this map.");
                    else if (cell < 0) Status("This is outside of the city.");
                    else
                    {
                        streetStart = cell;
                        pressed = true;
                        PlanStreet(cell);
                    }
                    break;
                case Tool.Water:
                    if (Ground == null) Status("There is no ground picture for this map.");
                    else if (cell < 0) Status("This is outside of the city.");
                    else
                    {
                        waterStart = cell;
                        pressed = true;
                        PlanWater(cell);
                    }
                    break;
                case Tool.Ground:
                    if (Ground == null) Status("There is no ground picture for this map.");
                    else if ((ModifierKeys & Keys.Control) != 0) PickGround(cell);
                    else if (groundSource < 0) Status("Ctrl+click a tile first to choose what to paint.");
                    else if (cell >= 0)
                    {
                        strokeStart = cell;
                        stroke = new Dictionary<int, byte[]>();
                        pressed = true;
                        PaintGround(cell);
                    }
                    break;
                default:
                    NetworkDown(p, cell);
                    break;
            }
        }

        #region Streets and ground

        private void CancelDrag()
        {
            pressed = dragging = false;
            streetStart = streetTarget = strokeStart = waterStart = waterTarget = -1;
            street = null;
            waterPlan = null;
            obstacles.Clear();
            if (stroke == null) return;
            foreach (int cell in stroke.Keys) Ground.SetTile(Map.CellCenter(cell), CurrentTile(cell));
            stroke = null;
        }

        /// <summary>Picture of a tile without the stroke that is being painted.</summary>
        private byte[] CurrentTile(int cell)
        {
            byte[] t;
            return tiles.TryGetValue(cell, out t) ? t : Ground.GetTile(Map.CellCenter(cell), true);
        }

        private void PlanStreet(int target)
        {
            if (target < 0 || target == streetTarget) return;
            streetTarget = target;
            street = new StreetPlan(Map, streetStart, target);
            obstacles = FindObstacles(street.GetCells(false), street.GetCells(true));
        }

        private void PlanWater(int target)
        {
            if (target < 0 || target == waterTarget) return;
            waterTarget = target;
            bool fill = (ModifierKeys & Keys.Shift) != 0;
            waterPlan = new WaterPlan(Map, Ground, Water, waterStart, target, fill);
            obstacles = fill ? new List<int>() : FindObstacles(waterPlan.Cells, waterPlan.Cells);
        }

        private void FinishWater()
        {
            WaterPlan plan = waterPlan;
            var small = obstacles.Where(o => !IsBuilding(o)).ToList();
            int buildings = obstacles.Count - small.Count;
            CancelDrag();
            if (plan == null) return;
            if (plan.Cells.Count == 0) { Status("There is nothing to change here. Water keeps one tile away from streets."); return; }
            HashSet<int> next = plan.Apply(Water);
            Rebuild(m =>
            {
                foreach (int cell in small) m.RemoveSprite(cell);
                plan.Build(m);
            }, next, plan.Cells);
            Status((small.Count > 0 ? "Removed " + small.Count + " small object(s). " : "")
                + (buildings > 0 ? buildings + " building(s) stand in the water: move or delete them. " : "")
                + (Map.CountParts(Network.Footpath) > openedMap.CountParts(Network.Footpath) ? "Some footpaths are cut off now." : ""));
        }

        /// <summary>Changes the map and paints the ground to match the new streets and basins.</summary>
        private void Rebuild(Action<CityMap> action, HashSet<int> nextWater, IEnumerable<int> repave)
        {
            Cursor old = Cursor;
            Cursor = Cursors.WaitCursor;
            try
            {
                if (painter == null) painter = new GroundPainter(openedMap, Ground);
                CityMap before = Map;
                HashSet<int> beforeWater = Water;
                Edit(action, m =>
                {
                    var result = painter.Repaint(before, m, repave.Concat(beforeWater.Except(nextWater).SelectMany(c => BehindBridge(before, beforeWater, c))), nextWater);
                    if (!beforeWater.SetEquals(nextWater))
                    {
                        if (waterPainter == null) waterPainter = new WaterPainter(City, openedMap, Ground, Data.LoadOriginalGround);
                        waterPainter.Paint(m, beforeWater, nextWater, c => result.ContainsKey(c) ? result[c] : CurrentTile(c), result);
                    }
                    return result;
                }, nextWater);
            }
            finally { Cursor = old; }
        }

        /// <summary>Tiles behind filled water that may show the wall of a bridge.</summary>
        private static IEnumerable<int> BehindBridge(CityMap map, HashSet<int> water, int cell)
        {
            var roads = new RoadGrid(map, Network.Road);
            return new[] { map.CellIndex(cell % map.Columns - 1, cell / map.Columns), map.CellIndex(cell % map.Columns, cell / map.Columns - 1) }
                .Where(c => c >= 0 && !water.Contains(c) && WaterPainter.Around(map, c, 1).Any(roads.Contains));
        }

        private void FinishStreet()
        {
            StreetPlan plan = street;
            int buildings = obstacles.Count(IsBuilding);
            var small = obstacles.Where(o => !IsBuilding(o)).ToList();
            CancelDrag();
            if (plan == null) return;
            if (plan.Error != null) { Status(plan.Error); return; }

            try
            {
                CityMap before = Map;
                var next = new HashSet<int>(Water);
                next.ExceptWith(plan.GetCells(true));       // turns the street into a bridge
                Rebuild(m =>
                {
                    foreach (int cell in small) m.RemoveSprite(cell);
                    plan.Build(m);
                }, next, new int[0]);
                Status("Street of " + plan.Length + " tiles built."
                    + (Map.CountParts(Network.Road) > before.CountParts(Network.Road) ? " It is not connected to another street yet." : "")
                    + (small.Count > 0 ? " Removed " + small.Count + " small object(s) from the lanes." : "")
                    + (buildings > 0 ? " " + buildings + " building(s) are in the way: move or delete them." : ""));
            }
            catch (InvalidOperationException ex) { Status(ex.Message); }
        }

        private bool IsBuilding(int cell)
        {
            SpriteInfo s = Data.Find(Map.GetCell(cell).Name);
            return s != null && s.IsBuilding;
        }

        /// <summary>Small objects on the lanes and buildings whose base reaches into the street.</summary>
        private List<int> FindObstacles(IEnumerable<int> forbidden, IEnumerable<int> covered)
        {
            var lanes = new HashSet<int>(forbidden);
            var all = covered.Select(Map.CellCenter).ToList();
            var result = new List<int>();
            foreach (var c in PaintOrder)
            {
                if (!IsBuilding(c.Key))
                {
                    if (lanes.Contains(c.Key)) result.Add(c.Key);
                    continue;
                }
                Sprite s = GetSprite(c.Value);
                if (s == null) continue;
                // The base is a diamond that is as wide as the picture and ends at its bottom.
                Point p = Map.CellCenter(c.Key);
                double half = s.Image.Width / 2.0, x = p.X + s.OffsetX + half, y = p.Y + s.OffsetY + s.Image.Height - half / 2;
                if (all.Any(a => Math.Abs(a.X - x) / half + Math.Abs(a.Y - y) / (half / 2) < 0.95)) result.Add(c.Key);
            }
            return result;
        }

        private void PickGround(int cell)
        {
            if (Ground == null || cell < 0 || !Ground.ContainsTile(Map.CellCenter(cell))) { Status("There is no ground here."); return; }
            groundSource = cell;
            Status("Paints with this piece of ground now.");
            Invalidate();
        }

        /// <summary>Changes the size of the ground brush.</summary>
        public void ResizeBrush(int change)
        {
            if (tool != Tool.Ground || pressed) return;
            groundSize = Math.Max(1, Math.Min(12, groundSize + change));
            Status("Brush size: " + groundSize + " x " + groundSize + " tiles");
            Invalidate();
        }

        /// <summary>The square of tiles that the ground brush covers.</summary>
        private IEnumerable<int> BrushCells(int center)
        {
            if (center < 0) yield break;
            int first = -(groundSize - 1) / 2;
            for (int r = first; r < first + groundSize; r++)
                for (int c = first; c < first + groundSize; c++)
                {
                    int cell = Map.CellIndex(center % Map.Columns + c, center / Map.Columns + r);
                    if (cell >= 0) yield return cell;
                }
        }

        private void PaintGround(int center)
        {
            foreach (int cell in BrushCells(center))
            {
                // The picked tile goes where the stroke starts, everything else keeps its distance to it.
                int source = Map.CellIndex(cell % Map.Columns - strokeStart % Map.Columns + groundSource % Map.Columns,
                    cell / Map.Columns - strokeStart / Map.Columns + groundSource / Map.Columns);
                if (source < 0 || stroke.ContainsKey(cell) || !Map.IsVisible(cell) || !Ground.ContainsTile(Map.CellCenter(source))) continue;
                stroke[cell] = CurrentTile(source);
                Ground.SetTile(Map.CellCenter(cell), stroke[cell]);
            }
        }

        private void FinishStroke()
        {
            var painted = stroke;
            CancelDrag();
            if (painted != null && painted.Count > 0) Edit(m => { }, m => painted);
        }

        private void DrawStreetPlan(Graphics g)
        {
            if (street == null) { OutlineCell(g, hoverCell, Color.White); return; }
            Color color = street.Error == null ? Color.Yellow : Color.Red;
            using (var lane = new SolidBrush(Color.FromArgb(150, color)))
            using (var path = new SolidBrush(Color.FromArgb(70, color)))
            {
                var lanes = new HashSet<int>(street.GetCells(false));
                foreach (int cell in street.GetCells(true)) g.FillPolygon(lanes.Contains(cell) ? lane : path, Diamond(Map.CellCenter(cell)));
            }
            foreach (int cell in obstacles) OutlineObject(g, cell, Color.Red);
        }

        #endregion

        private void NetworkDown(Point p, int cell)
        {
            Network net = ActiveNetwork;
            int node = HitNode(p), from = selectedNode;
            if (node >= 0)
            {
                if ((ModifierKeys & Keys.Control) != 0 && from >= 0 && from != node)
                {
                    bool linked = Nodes[from].Targets.Contains(node);
                    if (!linked && (!Map.CanLink(net, from) || net == Network.Footpath && !Map.CanLink(net, node)))
                        Status("This waypoint cannot take another connection.");
                    else
                        Edit(m => m.ToggleLink(net, from, node));
                    return;
                }
                selectedNode = node;
                pressed = true;
                return;
            }
            if (cell < 0) { Status("This is outside of the city."); return; }
            if (Map.FindNode(net, cell) >= 0) { Status("There is already a waypoint on this tile."); return; }
            if (from >= 0 && !Map.CanLink(net, from)) { Status("This waypoint cannot take another connection."); return; }
            if (Nodes.Count >= short.MaxValue) { Status("The map cannot hold more waypoints."); return; }
            Edit(m =>
            {
                int added = m.AddNode(net, cell);
                if (from >= 0) m.ToggleLink(net, from, added);
                selectedNode = added;
            });
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (Map == null) return;
            if (panning)
            {
                origin.X -= (e.X - lastMouse.X) / zoom;
                origin.Y -= (e.Y - lastMouse.Y) / zoom;
                LimitOrigin();
            }
            lastMouse = e.Location;
            if (pressed && !dragging)
                dragging = Math.Abs(e.X - mouseDown.X) > 4 || Math.Abs(e.Y - mouseDown.Y) > 4;

            hoverCell = CellAt(e.Location);
            if (!panning && !dragging && (tool == Tool.Select || tool == Tool.Erase)) hoverObject = HitObject(ToWorld(e.Location));
            if (pressed && tool == Tool.Street) PlanStreet(hoverCell);
            if (pressed && tool == Tool.Water) PlanWater(hoverCell);
            if (pressed && tool == Tool.Ground)
                foreach (int cell in Trail(lastPainted, hoverCell)) PaintGround(cell);
            lastPainted = hoverCell;
            if (street != null) ShowStatus(street.Error ?? "Length: " + street.Length + " tiles" + (obstacles.Any(IsBuilding) ? ", buildings in the way" : ""));
            else if (waterPlan != null) ShowStatus(waterPlan.Cells.Count + " tiles" + (obstacles.Any(IsBuilding) ? ", buildings in the way" : ""));
            else if (!panning && DateTime.UtcNow > messageUntil) ShowStatus(DescribePosition());
            Invalidate();
        }

        private int lastPainted = -1;

        /// <summary>Fills the gaps that a quick mouse movement leaves.</summary>
        private IEnumerable<int> Trail(int from, int to)
        {
            if (to < 0) yield break;
            if (from < 0) from = to;
            int c0 = from % Map.Columns, r0 = from / Map.Columns, dc = to % Map.Columns - c0, dr = to / Map.Columns - r0;
            int steps = Math.Max(1, Math.Max(Math.Abs(dc), Math.Abs(dr)));
            for (int i = 0; i <= steps; i++)
                yield return Map.CellIndex(c0 + (int)Math.Round((double)dc * i / steps), r0 + (int)Math.Round((double)dr * i / steps));
        }

        private string DescribePosition()
        {
            if (hoverCell < 0) return "";
            string s = "Column " + hoverCell % Map.Columns + ", row " + hoverCell / Map.Columns;
            if (hoverObject >= 0 && Map.HasSprite(hoverObject)) s += "   " + Map.GetCell(hoverObject).Name;
            MapCell c = Map.GetCell(hoverCell);
            if (c != null && c.IsCrossing) s += "   (zebra crossing)";
            return s;
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (Map == null) return;
            if (panning && e.Button != MouseButtons.Left)
            {
                panning = false;
                bool click = Math.Abs(e.X - mouseDown.X) < 4 && Math.Abs(e.Y - mouseDown.Y) < 4;
                if (click && e.Button == MouseButtons.Right) Deselect();
            }
            else if (pressed && e.Button == MouseButtons.Left && tool == Tool.Street) FinishStreet();
            else if (pressed && e.Button == MouseButtons.Left && tool == Tool.Water) FinishWater();
            else if (pressed && e.Button == MouseButtons.Left && tool == Tool.Ground) FinishStroke();
            else if (pressed && e.Button == MouseButtons.Left)
            {
                bool drop = dragging;
                pressed = dragging = false;
                if (drop) Drop(DragTarget());
            }
            Invalidate();
        }

        protected override void OnMouseCaptureChanged(EventArgs e)
        {
            base.OnMouseCaptureChanged(e);
            if (Capture) return;
            CancelDrag();
            panning = false;
            Invalidate();
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            hoverCell = hoverObject = -1;
            Invalidate();
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            if (Map != null) SetZoom(zoom * (e.Delta > 0 ? 1.25f : 0.8f), e.Location);
        }

        private int DragSource { get { return IsNetworkTool ? Nodes[selectedNode].Cell : selectedCell; } }

        /// <summary>Keeps the distance between the cursor and the base of the dragged thing.</summary>
        private int DragTarget()
        {
            Point c = Map.CellCenter(DragSource);
            return Map.CellAt(c.X + (lastMouse.X - mouseDown.X) / zoom, c.Y + (lastMouse.Y - mouseDown.Y) / zoom);
        }

        private void Drop(int target)
        {
            if (target == DragSource) return;
            if (!IsNetworkTool) { MoveObject(selectedCell, target); return; }
            Network net = ActiveNetwork;
            int node = selectedNode;
            if (target < 0) Status("This is outside of the city.");
            else if (Map.FindNode(net, target) >= 0) Status("There is already a waypoint on this tile.");
            else Edit(m => m.Networks[(int)net][node].Cell = target);
        }

        #endregion

        #region Painting

        private List<KeyValuePair<int, MapCell>> PaintOrder
        {
            get { return paintOrder ?? (paintOrder = Map.CellsInPaintOrder().Where(c => c.Value.Sprite >= 0).ToList()); }
        }

        private Sprite GetSprite(MapCell c) { return Data.GetSprite(c.Name); }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            if (Map == null)
            {
                TextRenderer.DrawText(g, "Choose a city to start.", Font, ClientRectangle, Color.Silver);
                return;
            }
            Setup(g, zoom, origin);
            var view = new RectangleF(origin.X, origin.Y, Width / zoom, Height / zoom);
            DrawScene(g, view);
            DrawTools(g);
        }

        private static void Setup(Graphics g, float zoom, PointF origin)
        {
            g.ScaleTransform(zoom, zoom);
            g.TranslateTransform(-origin.X, -origin.Y);
            g.InterpolationMode = zoom < 1 ? InterpolationMode.Bilinear : InterpolationMode.NearestNeighbor;
            g.PixelOffsetMode = PixelOffsetMode.Half;
        }

        /// <summary>Draws the whole city at its original size.</summary>
        public Bitmap RenderImage()
        {
            var bmp = new Bitmap(CityMap.WorldWidth, CityMap.WorldHeight, PixelFormat.Format24bppRgb);
            using (var g = Graphics.FromImage(bmp))
            {
                Setup(g, 1, PointF.Empty);
                DrawScene(g, new RectangleF(0, 0, bmp.Width, bmp.Height));
            }
            return bmp;
        }

        private void DrawScene(Graphics g, RectangleF view)
        {
            if (ShowGround && Ground != null)
                g.DrawImage(Ground.Image, new Rectangle(CityMap.BackgroundX, CityMap.BackgroundY, Ground.Width, Ground.Height));
            else
                g.FillRectangle(Brushes.DimGray, 0, 0, CityMap.WorldWidth, CityMap.WorldHeight);
            if (ShowGrid) DrawGrid(g);
            if (ShowCrossings || tool == Tool.Crossing) DrawCrossings(g, view);
            if (ShowObjects)
                foreach (var c in PaintOrder)
                {
                    if (dragging && !IsNetworkTool && c.Key == selectedCell) continue;
                    DrawSprite(g, GetSprite(c.Value), c.Key, view, 1);
                }
            if (ShowFootpaths || tool == Tool.Footpath) DrawNetwork(g, Network.Footpath, view);
            if (ShowRoads || tool == Tool.Road) DrawNetwork(g, Network.Road, view);
        }

        private void DrawSprite(Graphics g, Sprite s, int cell, RectangleF view, float opacity)
        {
            if (s == null) return;
            Point c = Map.CellCenter(cell);
            var r = new Rectangle(c.X + s.OffsetX, c.Y + s.OffsetY, s.Image.Width, s.Image.Height);
            if (!view.IntersectsWith(r)) return;
            if (opacity >= 1) { g.DrawImage(s.Image, r); return; }
            using (var a = new ImageAttributes())
            {
                a.SetColorMatrix(new ColorMatrix { Matrix33 = opacity });
                g.DrawImage(s.Image, r, 0, 0, r.Width, r.Height, GraphicsUnit.Pixel, a);
            }
        }

        private void DrawGrid(Graphics g)
        {
            // Tile borders lie halfway between the centres, i.e. on lines with x/2 +- y = const.
            Point c = Map.CellCenter(Map.CellAt(CityMap.WorldWidth / 2, CityMap.WorldHeight / 2));
            const int w = CityMap.WorldWidth, h = CityMap.WorldHeight;
            var clip = g.Save();
            g.SetClip(new Rectangle(0, 0, w, h), CombineMode.Intersect);
            using (var pen = new Pen(Color.FromArgb(90, 255, 255, 255), 1 / zoom))
            {
                int start = ((c.Y + 16 - c.X / 2) % 32 + 32) % 32;
                for (int y = start - w / 2 - 32; y < h; y += 32) g.DrawLine(pen, 0, y, w, y + w / 2);
                start = ((c.Y + 16 + c.X / 2) % 32 + 32) % 32;
                for (int y = start; y < h + w / 2 + 32; y += 32) g.DrawLine(pen, 0, y, w, y - w / 2);
            }
            g.Restore(clip);
        }

        private static Point[] Diamond(Point c)
        {
            return new[] { new Point(c.X - 32, c.Y), new Point(c.X, c.Y - 16), new Point(c.X + 32, c.Y), new Point(c.X, c.Y + 16) };
        }

        private void DrawCrossings(Graphics g, RectangleF view)
        {
            using (var fill = new SolidBrush(Color.FromArgb(130, 230, 60, 220)))
                foreach (var c in Map.Cells.Where(c => c.Value.IsCrossing))
                {
                    Point p = Map.CellCenter(c.Key);
                    if (view.IntersectsWith(new RectangleF(p.X - 32, p.Y - 16, 64, 32))) g.FillPolygon(fill, Diamond(p));
                }
        }

        private void DrawNetwork(Graphics g, Network net, RectangleF view)
        {
            var nodes = Map.Networks[(int)net];
            float unit = 1 / zoom;
            Color color = net == Network.Road ? Color.OrangeRed : Color.LimeGreen;
            view.Inflate(8 * unit, 8 * unit);
            using (var pen = new Pen(color, 1.5f * unit))
            using (var fill = new SolidBrush(color))
            {
                for (int i = 0; i < nodes.Count; i++)
                {
                    PointF a = Map.CellCenter(nodes[i].Cell);
                    foreach (int t in nodes[i].Targets)
                    {
                        if (net == Network.Footpath && t < i) continue;     // drawn from the other end
                        PointF b = Map.CellCenter(nodes[t].Cell);
                        var bounds = RectangleF.FromLTRB(Math.Min(a.X, b.X) - 1, Math.Min(a.Y, b.Y) - 1, Math.Max(a.X, b.X) + 1, Math.Max(a.Y, b.Y) + 1);
                        if (!view.IntersectsWith(bounds)) continue;
                        g.DrawLine(pen, a, b);
                        if (net == Network.Road) DrawArrow(g, fill, a, b, 6 * unit);
                    }
                }
                foreach (var n in nodes)
                {
                    PointF c = Map.CellCenter(n.Cell);
                    if (view.Contains(c)) g.FillRectangle(fill, c.X - 2.5f * unit, c.Y - 2.5f * unit, 5 * unit, 5 * unit);
                }
            }
        }

        private static void DrawArrow(Graphics g, Brush fill, PointF a, PointF b, float size)
        {
            float dx = b.X - a.X, dy = b.Y - a.Y, length = (float)Math.Sqrt(dx * dx + dy * dy);
            if (length < size * 2) return;
            dx *= size / length;
            dy *= size / length;
            float x = (a.X + b.X) / 2, y = (a.Y + b.Y) / 2;
            g.FillPolygon(fill, new[]
            {
                new PointF(x + dx, y + dy), new PointF(x - dx - dy * 0.7f, y - dy + dx * 0.7f), new PointF(x - dx + dy * 0.7f, y - dy - dx * 0.7f)
            });
        }

        private void DrawTools(Graphics g)
        {
            var all = new RectangleF(-9999, -9999, 99999, 99999);
            if (IsNetworkTool)
            {
                if (selectedNode < 0) { OutlineCell(g, hoverCell, Color.White); return; }
                Point a = Map.CellCenter(Nodes[selectedNode].Cell);
                using (var pen = new Pen(Color.White, 2 / zoom))
                {
                    g.DrawEllipse(pen, a.X - 7 / zoom, a.Y - 7 / zoom, 14 / zoom, 14 / zoom);
                    int target = dragging ? DragTarget() : hoverCell;
                    if (target < 0) return;
                    pen.DashStyle = DashStyle.Dash;
                    g.DrawLine(pen, a, Map.CellCenter(target));
                }
                OutlineCell(g, dragging ? DragTarget() : hoverCell, Color.White);
                return;
            }
            switch (tool)
            {
                case Tool.Street:
                    DrawStreetPlan(g);
                    break;
                case Tool.Water:
                    if (waterPlan == null) { OutlineCell(g, hoverCell, Color.White); break; }
                    using (var fill = new SolidBrush(Color.FromArgb(130, (ModifierKeys & Keys.Shift) != 0 ? Color.SandyBrown : Color.DodgerBlue)))
                        foreach (int cell in waterPlan.Cells) g.FillPolygon(fill, Diamond(Map.CellCenter(cell)));
                    foreach (int cell in obstacles) OutlineObject(g, cell, Color.Red);
                    break;
                case Tool.Ground:
                    OutlineCell(g, groundSource, Color.Cyan);
                    foreach (int cell in BrushCells(hoverCell)) OutlineCell(g, cell, Color.White);
                    break;
                case Tool.Select:
                    if (dragging)
                    {
                        int target = DragTarget();
                        if (target < 0) target = selectedCell;
                        bool free = target == selectedCell || !Map.HasSprite(target);
                        DrawSprite(g, GetSprite(Map.GetCell(selectedCell)), target, all, 0.7f);
                        OutlineCell(g, target, free ? Color.Yellow : Color.Red);
                        break;
                    }
                    if (hoverObject != selectedCell) OutlineObject(g, hoverObject, Color.White);
                    OutlineObject(g, selectedCell, Color.Yellow);
                    OutlineCell(g, selectedCell, Color.Yellow);
                    break;
                case Tool.Place:
                    if (hoverCell < 0) break;
                    if (brush != null) DrawSprite(g, Data.GetSprite(brush.Name), hoverCell, all, 0.7f);
                    OutlineCell(g, hoverCell, Map.HasSprite(hoverCell) ? Color.Red : Color.Yellow);
                    break;
                case Tool.Erase:
                    OutlineObject(g, hoverObject, Color.Red);
                    break;
                case Tool.Crossing:
                    OutlineCell(g, hoverCell, Color.Magenta);
                    break;
            }
        }

        private void OutlineCell(Graphics g, int cell, Color color)
        {
            if (cell < 0) return;
            using (var pen = new Pen(color, 2 / zoom)) g.DrawPolygon(pen, Diamond(Map.CellCenter(cell)));
        }

        private void OutlineObject(Graphics g, int cell, Color color)
        {
            if (cell < 0 || !Map.HasSprite(cell)) return;
            Sprite s = GetSprite(Map.GetCell(cell));
            if (s == null) return;
            Point c = Map.CellCenter(cell);
            using (var pen = new Pen(color, 1.5f / zoom))
                g.DrawRectangle(pen, c.X + s.OffsetX - 1, c.Y + s.OffsetY - 1, s.Image.Width + 2, s.Image.Height + 2);
        }

        #endregion

        protected override void Dispose(bool disposing)
        {
            if (disposing && Ground != null) Ground.Dispose();
            base.Dispose(disposing);
        }
    }
}
