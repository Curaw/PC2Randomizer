using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Windows.Forms;

namespace PC2MapEditor
{
    public class EditorForm : Form
    {
        private const string Title = "PC2 Map Editor";
        private const string AllCategories = "All city objects";
        private const string BackupExtension = ".original";

        private static readonly string[,] Cities =
        {
            { "ber", "Berlin" }, { "lon", "London" }, { "mad", "Madrid" }, { "mos", "Moscow" }, { "yor", "New York" },
            { "par", "Paris" }, { "rio", "Rio de Janeiro" }, { "rom", "Rome" }, { "syd", "Sydney" }, { "tok", "Tokyo" },
        };

        private static readonly string[] Hints =
        {
            "Click an object to select it, drag to move it. R: rotate, Del: delete, Q: use as brush, arrow keys: nudge.",
            "Click to place the object. R: rotate, Q: pick the object under the cursor.",
            "Click an object to remove it.",
            "Click a tile to add or remove a zebra crossing.",
            "Click to add a waypoint connected to the selected one, drag to move, Ctrl+click another one to connect or disconnect, right click to deselect.",
            "As for footpaths, but connections are one-way: cars drive from the selected waypoint to the new one.",
            "Drag along the tiles to build a street with lanes, footpaths and crossings. Ends near another street are connected to it. Esc: cancel.",
            "Ctrl+click picks a piece of ground (cyan), then click or drag to paint with it. + and -: brush size.",
            "Drag a rectangle to turn it into water. Shift+drag fills it up with paving. Streets are spared and become bridges.",
        };

        private readonly MapView view = new MapView { Dock = DockStyle.Fill };
        private readonly ComboBox category = new ComboBox { Dock = DockStyle.Top, DropDownStyle = ComboBoxStyle.DropDownList };
        private readonly TextBox search = new TextBox { Dock = DockStyle.Top };
        private readonly ListBox palette = new ListBox { Dock = DockStyle.Fill, DrawMode = DrawMode.OwnerDrawFixed, IntegralHeight = false };
        private readonly ToolStripStatusLabel hint = new ToolStripStatusLabel { Spring = true, TextAlign = ContentAlignment.MiddleLeft };
        private readonly ToolStripStatusLabel status = new ToolStripStatusLabel();
        private readonly List<ToolStripButton> toolButtons = new List<ToolStripButton>();
        private readonly ToolStripMenuItem cityMenu = new ToolStripMenuItem("&City");
        private ToolStripMenuItem saveItem, saveAsItem, restoreItem, exportItem, undoItem, redoItem, populationItem;
        private ToolStripButton saveButton, undoButton, redoButton;

        private GameData data;
        private string fileName;
        private string cityCode;    // null if the map belongs to no known city

        public MapView View { get { return view; } }

        public EditorForm()
        {
            Text = Title;
            Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(1280, 800);
            MinimumSize = new Size(800, 500);
            AutoScaleMode = AutoScaleMode.Dpi;

            palette.ItemHeight = LogicalToDeviceUnits(76);
            var side = new Panel { Width = LogicalToDeviceUnits(240), Dock = DockStyle.Left, Padding = new Padding(4) };
            side.Controls.Add(palette);
            side.Controls.Add(search);
            side.Controls.Add(new Label { Text = "Search:", Dock = DockStyle.Top, Height = LogicalToDeviceUnits(20), TextAlign = ContentAlignment.BottomLeft });
            side.Controls.Add(category);

            var statusBar = new StatusStrip();
            statusBar.Items.AddRange(new ToolStripItem[] { hint, status });

            Controls.Add(view);
            Controls.Add(new Splitter { Dock = DockStyle.Left, Width = 5, MinSize = 150 });
            Controls.Add(side);
            Controls.Add(CreateToolBar());
            MainMenuStrip = CreateMenu();
            Controls.Add(MainMenuStrip);
            Controls.Add(statusBar);

            category.SelectedIndexChanged += (s, e) => FillPalette();
            search.TextChanged += (s, e) => FillPalette();
            palette.DrawItem += DrawPaletteItem;
            palette.SelectedIndexChanged += PaletteSelectionChanged;
            view.MapChanged += (s, e) => UpdateCommands();
            view.StatusChanged += (s, text) => status.Text = text;
            view.BrushPicked += (s, sprite) => SelectBrush(sprite);

            SelectTool(Tool.Select);
            UpdateCommands();
        }

        #region Menu and tool bar

        private MenuStrip CreateMenu()
        {
            var file = new ToolStripMenuItem("&File");
            AddItem(file, "&Open...", Keys.Control | Keys.O, OpenFile);
            saveItem = AddItem(file, "&Save", Keys.Control | Keys.S, () => Save(fileName));
            saveAsItem = AddItem(file, "Save &as...", Keys.None, () => SaveAs());
            restoreItem = AddItem(file, "&Restore original map...", Keys.None, RestoreOriginal);
            file.DropDownItems.Add(new ToolStripSeparator());
            exportItem = AddItem(file, "&Export picture...", Keys.None, ExportPicture);
            AddItem(file, "Change &game folder...", Keys.None, () => { if (ConfirmDiscard()) ChooseGameFolder(); });
            file.DropDownItems.Add(new ToolStripSeparator());
            AddItem(file, "E&xit", Keys.None, Close);

            for (int i = 0; i < Cities.GetLength(0); i++)
            {
                string code = Cities[i, 0];
                AddItem(cityMenu, Cities[i, 1], Keys.None, () => OpenCity(code));
            }

            var edit = new ToolStripMenuItem("&Edit");
            undoItem = AddItem(edit, "&Undo", Keys.Control | Keys.Z, view.Undo);
            redoItem = AddItem(edit, "&Redo", Keys.Control | Keys.Y, view.Redo);
            edit.DropDownItems.Add(new ToolStripSeparator());
            populationItem = AddItem(edit, "&Population...", Keys.Control | Keys.P, EditPopulation);

            var show = new ToolStripMenuItem("&View");
            AddToggle(show, "&Ground", Keys.None, true, v => view.ShowGround = v);
            AddToggle(show, "&Objects", Keys.F5, true, v => view.ShowObjects = v);
            AddToggle(show, "G&rid", Keys.F6, false, v => view.ShowGrid = v);
            AddToggle(show, "&Zebra crossings", Keys.F7, false, v => view.ShowCrossings = v);
            AddToggle(show, "&Footpaths", Keys.F8, false, v => view.ShowFootpaths = v);
            AddToggle(show, "Roa&ds", Keys.F9, false, v => view.ShowRoads = v);
            show.DropDownItems.Add(new ToolStripSeparator());
            AddItem(show, "Original &size", Keys.Control | Keys.D1, () => view.SetZoom(1, new Point(view.Width / 2, view.Height / 2)));
            AddItem(show, "&Whole city", Keys.Control | Keys.D0, view.ZoomToFit);

            var menu = new MenuStrip();
            menu.Items.AddRange(new ToolStripItem[] { file, cityMenu, edit, show });
            return menu;
        }

        private static ToolStripMenuItem AddItem(ToolStripMenuItem parent, string text, Keys keys, Action action)
        {
            var item = new ToolStripMenuItem(text, null, (s, e) => action());
            if (keys != Keys.None) item.ShortcutKeys = keys;
            parent.DropDownItems.Add(item);
            return item;
        }

        private void AddToggle(ToolStripMenuItem parent, string text, Keys keys, bool value, Action<bool> apply)
        {
            ToolStripMenuItem item = AddItem(parent, text, keys, () => { });
            item.Checked = value;
            item.CheckOnClick = true;
            item.CheckedChanged += (s, e) => { apply(item.Checked); view.Invalidate(); };
        }

        private ToolStrip CreateToolBar()
        {
            var bar = new ToolStrip { GripStyle = ToolStripGripStyle.Hidden };
            saveButton = new ToolStripButton("Save", null, (s, e) => Save(fileName));
            undoButton = new ToolStripButton("Undo", null, (s, e) => view.Undo());
            redoButton = new ToolStripButton("Redo", null, (s, e) => view.Redo());
            bar.Items.AddRange(new ToolStripItem[] { saveButton, new ToolStripSeparator(), undoButton, redoButton, new ToolStripSeparator() });

            string[] names = { "Select", "Place", "Erase", "Zebra crossings", "Footpaths", "Roads", "Street", "Ground", "Water" };
            for (int i = 0; i < names.Length; i++)
            {
                var t = (Tool)i;
                var b = new ToolStripButton(names[i], null, (s, e) => SelectTool(t)) { ToolTipText = names[i] + " (" + (i + 1) + ")\n" + Hints[i] };
                toolButtons.Add(b);
                bar.Items.Add(b);
            }
            return bar;
        }

        public void SelectTool(Tool t)
        {
            view.Tool = t;
            for (int i = 0; i < toolButtons.Count; i++) toolButtons[i].Checked = i == (int)t;
            hint.Text = Hints[(int)t];
        }

        private void UpdateCommands()
        {
            bool open = view.Map != null;
            cityMenu.Enabled = data != null;
            saveItem.Enabled = saveButton.Enabled = view.IsModified;
            saveAsItem.Enabled = exportItem.Enabled = open;
            populationItem.Enabled = open && cityCode != null;
            restoreItem.Enabled = open && File.Exists(fileName + BackupExtension);
            undoItem.Enabled = undoButton.Enabled = view.CanUndo;
            redoItem.Enabled = redoButton.Enabled = view.CanRedo;
            Text = open ? Path.GetFileName(fileName) + (view.IsModified ? "*" : "") + " - " + Title : Title;
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keys)
        {
            // Single keys only work while the map or the list has the focus, not while typing.
            if (!search.Focused && !category.Focused)
            {
                bool arrows = view.Focused;
                switch (keys)
                {
                    case Keys.Delete: view.DeleteSelection(); return true;
                    case Keys.R: view.Rotate(); return true;
                    case Keys.Q: view.PickFromMap(); return true;
                    case Keys.Add: case Keys.Oemplus: view.ResizeBrush(1); return true;
                    case Keys.Subtract: case Keys.OemMinus: view.ResizeBrush(-1); return true;
                    case Keys.Escape: view.Deselect(); return true;
                    case Keys.Left: if (arrows) { view.Nudge(-1, 0); return true; } break;
                    case Keys.Right: if (arrows) { view.Nudge(1, 0); return true; } break;
                    case Keys.Up: if (arrows) { view.Nudge(0, -1); return true; } break;
                    case Keys.Down: if (arrows) { view.Nudge(0, 1); return true; } break;
                }
                if (keys >= Keys.D1 && keys < Keys.D1 + toolButtons.Count)
                {
                    SelectTool((Tool)(keys - Keys.D1));
                    return true;
                }
            }
            return base.ProcessCmdKey(ref msg, keys);
        }

        #endregion

        #region Object list

        private void FillPalette()
        {
            if (data == null) return;
            string wanted = category.SelectedItem as string, text = search.Text.Trim();
            var items = data.Sprites.Where(s => wanted == AllCategories ? s.Category != GameData.Interior : s.Category == wanted)
                .Where(s => s.DisplayName.IndexOf(text, StringComparison.OrdinalIgnoreCase) >= 0)
                .OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase).ToArray();
            palette.BeginUpdate();
            palette.Items.Clear();
            palette.Items.AddRange(items);
            palette.EndUpdate();
        }

        private void SelectBrush(SpriteInfo s)
        {
            if (!palette.Items.Contains(s))
            {
                search.Text = "";
                category.SelectedItem = s.Category == GameData.Interior ? GameData.Interior : AllCategories;
            }
            palette.SelectedItem = s;
        }

        private void PaletteSelectionChanged(object sender, EventArgs e)
        {
            var s = palette.SelectedItem as SpriteInfo;
            if (s == null) return;
            view.Brush = s;
            if (view.Tool != Tool.Place) SelectTool(Tool.Place);
        }

        private void DrawPaletteItem(object sender, DrawItemEventArgs e)
        {
            e.DrawBackground();
            if (e.Index < 0 || data == null) return;
            var s = (SpriteInfo)palette.Items[e.Index];
            int box = e.Bounds.Height - 6;
            Sprite sprite = data.GetSprite(s.Name);
            if (sprite != null)
            {
                Bitmap b = sprite.Image;
                float scale = Math.Min(1.5f, Math.Min((float)box / b.Width, (float)box / b.Height));
                float w = b.Width * scale, h = b.Height * scale;
                e.Graphics.InterpolationMode = InterpolationMode.HighQualityBilinear;
                e.Graphics.DrawImage(b, e.Bounds.X + 3 + (box - w) / 2, e.Bounds.Y + 3 + (box - h) / 2, w, h);
            }
            var text = Rectangle.FromLTRB(e.Bounds.X + box + 10, e.Bounds.Y, e.Bounds.Right, e.Bounds.Bottom);
            TextRenderer.DrawText(e.Graphics, s.DisplayName, e.Font, text, e.ForeColor, TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
            e.DrawFocusRectangle();
        }

        #endregion

        #region Game folder

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            if (data != null) return;
            string folder = GameLocator.Find();
            if (folder == null || !LoadGame(folder)) ChooseGameFolder();
        }

        private void ChooseGameFolder()
        {
            using (var dialog = new FolderBrowserDialog { Description = "Select the Pizza Connection 2 folder (it contains fastfood2.exe).", ShowNewFolderButton = false })
            {
                if (data != null) dialog.SelectedPath = data.Folder;
                while (dialog.ShowDialog(this) == DialogResult.OK)
                {
                    if (!GameData.IsGameFolder(dialog.SelectedPath))
                        ShowError("There is no Resources\\iso.pak and Isokarten folder in " + dialog.SelectedPath + ".");
                    else if (LoadGame(dialog.SelectedPath))
                    {
                        GameLocator.Remember(dialog.SelectedPath);
                        return;
                    }
                }
            }
        }

        public bool LoadGame(string folder)
        {
            GameData loaded;
            try { loaded = new GameData(folder); }
            catch (Exception ex) when (IsFileError(ex)) { ShowError("The game data could not be read.\n" + ex.Message); return false; }

            GameData old = data;
            data = loaded;
            fileName = null;
            view.Data = data;
            view.Brush = null;
            view.Open(null, null);
            if (old != null) old.Dispose();

            category.Items.Clear();
            category.Items.Add(AllCategories);
            category.Items.AddRange(data.Sprites.Select(s => s.Category).Distinct().OrderBy(c => c == GameData.Interior).ThenBy(c => c).ToArray());
            category.SelectedIndex = 0;
            UpdateCommands();
            return true;
        }

        #endregion

        #region Files

        private void OpenCity(string code)
        {
            string file = Directory.EnumerateFiles(data.MapFolder, code + ".iso").FirstOrDefault();
            if (file == null) ShowError("The map of this city is missing in " + data.MapFolder + ".");
            else if (ConfirmDiscard()) Open(file);
        }

        private void OpenFile()
        {
            if (data == null || !ConfirmDiscard()) return;
            using (var dialog = new OpenFileDialog { Filter = "City maps (*.iso)|*.iso|All files|*.*", InitialDirectory = data.MapFolder })
                if (dialog.ShowDialog(this) == DialogResult.OK) Open(dialog.FileName);
        }

        public bool Open(string file)
        {
            try
            {
                Cursor = Cursors.WaitCursor;
                CityMap map = CityMap.Load(file);
                if (!map.IsCity) throw new InvalidDataException("This is the inside of a restaurant. Only city maps can be edited.");
                string city = GuessCity(file, map);
                byte[] picture = File.Exists(GroundFile(file)) && !IsGameMap(file, city) ? File.ReadAllBytes(GroundFile(file)) : city == null ? null : data.LoadGround(city);
                GroundPicture ground = picture == null ? null : new GroundPicture(picture);
                fileName = file;
                cityCode = city;
                view.Open(map, ground, city, LoadWater(file, map));
                view.Focus();
                return true;
            }
            catch (Exception ex) when (IsFileError(ex))
            {
                ShowError(Path.GetFileName(file) + " could not be opened.\n" + ex.Message);
                return false;
            }
            finally { Cursor = Cursors.Default; }
        }

        /// <summary>The game derives the background from the city, not from the name stored in the map.</summary>
        private static string GuessCity(string file, CityMap map)
        {
            string name = Path.GetFileNameWithoutExtension(file).ToLowerInvariant();
            string stored = map.BackgroundName.ToLowerInvariant();
            var codes = Enumerable.Range(0, Cities.GetLength(0)).Select(i => Cities[i, 0]).ToList();
            if (codes.Contains(name)) return name;
            if (stored.StartsWith("newyork")) return "yor";
            if (stored.StartsWith("sidney")) return "syd";
            return codes.FirstOrDefault(c => stored.StartsWith(c));
        }

        private bool ConfirmDiscard()
        {
            if (!view.IsModified) return true;
            switch (MessageBox.Show(this, "Save the changes to " + Path.GetFileName(fileName) + "?", Title, MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question))
            {
                case DialogResult.Yes: return Save(fileName);
                case DialogResult.No: return true;
                default: return false;
            }
        }

        private bool SaveAs()
        {
            using (var dialog = new SaveFileDialog { Filter = "City maps (*.iso)|*.iso", FileName = Path.GetFileName(fileName), InitialDirectory = Path.GetDirectoryName(fileName) })
                return dialog.ShowDialog(this) == DialogResult.OK && Save(dialog.FileName);
        }

        private bool Save(string file)
        {
            List<string> warnings = view.Map.Validate();
            if (warnings.Count > 0 && MessageBox.Show(this,
                "No original city looks like this, so the game may have trouble with it:\n\n- " + string.Join("\n- ", warnings) + "\n\nSave anyway?",
                Title, MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return false;
            return WriteMap(file);
        }

        /// <summary>Writes the map. The first time a file is overwritten, the original is kept next to it.</summary>
        public bool WriteMap(string file)
        {
            string temp = file + ".tmp";
            try
            {
                byte[] bytes = view.Map.ToBytes();
                CityMap.Parse(bytes);   // never replace a map with something that cannot be read again
                SaveGround(file);
                if (File.Exists(file) && !File.Exists(file + BackupExtension)) File.Copy(file, file + BackupExtension);
                File.WriteAllBytes(temp, bytes);
                File.Copy(temp, file, true);
                fileName = file;
                view.MarkSaved();
                status.Text = "Saved " + file;
                return true;
            }
            catch (Exception ex) when (IsFileError(ex))
            {
                ShowError("The map could not be saved. Close the game if it is running.\n" + ex.Message);
                return false;
            }
            finally
            {
                try { File.Delete(temp); }
                catch (Exception ex) when (IsFileError(ex)) { }
            }
        }

        /// <summary>Ground of a map that is not one of the game's own, which have theirs in iso.pak.</summary>
        private static string GroundFile(string map) { return Path.ChangeExtension(map, ".ground.tga"); }

        private bool IsGameMap(string file, string city)
        {
            return city != null && string.Equals(Path.GetFullPath(file), Path.GetFullPath(Path.Combine(data.MapFolder, city + ".iso")), StringComparison.OrdinalIgnoreCase);
        }

        // Which tiles are water cannot be seen reliably once the picture has been edited, so it is stored next to the map.
        private static string WaterFile(string map) { return Path.ChangeExtension(map, ".water"); }

        private static HashSet<int> LoadWater(string file, CityMap map)
        {
            if (!File.Exists(WaterFile(file))) return null;
            var cells = new HashSet<int>();
            foreach (string line in File.ReadAllLines(WaterFile(file)))
            {
                int cell;
                if (int.TryParse(line, out cell) && cell >= 0 && cell < map.Columns * map.Rows) cells.Add(cell);
            }
            return cells;
        }

        private void SaveGround(string file)
        {
            if (view.Ground == null) return;
            if (view.KnownWater != null) File.WriteAllLines(WaterFile(file), view.KnownWater.OrderBy(c => c).Select(c => c.ToString()));
            else File.Delete(WaterFile(file));
            byte[] picture = view.Ground.ToBytes();
            if (IsGameMap(file, cityCode)) data.SaveGround(cityCode, picture);
            else if (File.Exists(GroundFile(file)) || cityCode == null || !data.LoadGround(cityCode).SequenceEqual(picture)) File.WriteAllBytes(GroundFile(file), picture);
        }

        private void RestoreOriginal()
        {
            if (MessageBox.Show(this, "Replace " + Path.GetFileName(fileName) + " with the original map and ground? All changes to it are lost.", Title,
                MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) != DialogResult.OK) return;
            try
            {
                if (File.Exists(fileName + BackupExtension)) File.Copy(fileName + BackupExtension, fileName, true);
                if (IsGameMap(fileName, cityCode) && data.HasOriginalGround(cityCode)) data.RestoreGround(cityCode);
                File.Delete(WaterFile(fileName));
            }
            catch (Exception ex) when (IsFileError(ex)) { ShowError("The map could not be restored.\n" + ex.Message); return; }
            Open(fileName);
        }

        private void EditPopulation()
        {
            string city = Enumerable.Range(0, Cities.GetLength(0)).Where(i => Cities[i, 0] == cityCode).Select(i => Cities[i, 1]).First();
            try
            {
                CitySettings settings = CitySettings.Load(data.Folder, cityCode);
                using (var dialog = new PopulationDialog(city, settings, CitySettings.LoadOriginal(data.Folder, cityCode)))
                {
                    if (dialog.ShowDialog(this) != DialogResult.OK) return;
                    settings.Save(data.Folder, cityCode);
                    status.Text = "Population of " + city + " saved. It applies to new games.";
                }
            }
            catch (Exception ex) when (IsFileError(ex)) { ShowError("The population settings could not be changed. Close the game if it is running.\n" + ex.Message); }
        }

        private void ExportPicture()
        {
            using (var dialog = new SaveFileDialog { Filter = "PNG picture (*.png)|*.png", FileName = Path.GetFileNameWithoutExtension(fileName) + ".png", InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures) })
            {
                if (dialog.ShowDialog(this) != DialogResult.OK) return;
                try
                {
                    using (Bitmap b = view.RenderImage()) b.Save(dialog.FileName, ImageFormat.Png);
                }
                catch (Exception ex) when (IsFileError(ex)) { ShowError("The picture could not be saved.\n" + ex.Message); }
            }
        }

        private static bool IsFileError(Exception ex)
        {
            return ex is IOException || ex is UnauthorizedAccessException || ex is InvalidDataException
                || ex is System.Runtime.InteropServices.ExternalException;
        }

        private void ShowError(string text)
        {
            MessageBox.Show(this, text, Title, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!ConfirmDiscard()) e.Cancel = true;
            base.OnFormClosing(e);
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing && data != null) data.Dispose();
        }

        #endregion
    }
}
