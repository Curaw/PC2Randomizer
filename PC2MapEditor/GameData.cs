using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

namespace PC2MapEditor
{
    /// <summary>Access to a "Resources\*.pak" archive.</summary>
    public sealed class PakArchive : IDisposable
    {
        private const string Signature = "ResourceFile-ID-7654";
        private const int HeaderSize = 0x6C;

        private struct Entry { public int Size; public int Offset; }

        private readonly FileStream stream;
        private readonly Dictionary<string, Entry> entries = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);

        public PakArchive(string path, bool writable = false)
        {
            stream = new FileStream(path, FileMode.Open, writable ? FileAccess.ReadWrite : FileAccess.Read, writable ? FileShare.Read : FileShare.ReadWrite);
            try { ReadDirectory(); }
            catch { stream.Dispose(); throw; }
        }

        private void ReadDirectory()
        {
            byte[] head = ReadAt(0, HeaderSize);
            if (Encoding.ASCII.GetString(head, 0, Signature.Length) != Signature)
                throw new InvalidDataException(stream.Name + " is not a Pizza Connection 2 archive.");

            // The directory is obfuscated: every byte is xor'ed with 0xAA and shifted by its position.
            byte[] dir = ReadAt(HeaderSize, BitConverter.ToInt32(head, 0x60));
            for (int i = 0; i < dir.Length; i++) dir[i] = (byte)((byte)(dir[i] - i) ^ 0xAA);

            int count = BitConverter.ToInt32(dir, 0), names = 4 + count * 20;
            for (int i = 0; i < count; i++)
            {
                int e = 4 + i * 20;     // file time (8 bytes), size, offset, name offset
                int start = names + BitConverter.ToInt32(dir, e + 16);
                string name = Encoding.GetEncoding(1252).GetString(dir, start, Array.IndexOf(dir, (byte)0, start) - start);
                entries[name] = new Entry { Size = BitConverter.ToInt32(dir, e + 8), Offset = HeaderSize + BitConverter.ToInt32(dir, e + 12) };
            }
        }

        public bool Contains(string name) { return entries.ContainsKey(name); }

        public byte[] Read(string name)
        {
            Entry e;
            if (!entries.TryGetValue(name, out e)) throw new FileNotFoundException(name + " is missing in " + stream.Name);
            return ReadAt(e.Offset, e.Size);
        }

        /// <summary>Replaces a file with one of exactly the same size.</summary>
        public void Overwrite(string name, byte[] data)
        {
            Entry e;
            if (!entries.TryGetValue(name, out e)) throw new FileNotFoundException(name + " is missing in " + stream.Name);
            if (data.Length != e.Size) throw new InvalidDataException(name + " must keep its size.");
            stream.Position = e.Offset;
            stream.Write(data, 0, data.Length);
            stream.Flush(true);
        }

        private byte[] ReadAt(long offset, int size)
        {
            var b = new byte[size];
            stream.Position = offset;
            for (int n = 0; n < size;)
            {
                int k = stream.Read(b, n, size - n);
                if (k == 0) throw new EndOfStreamException();
                n += k;
            }
            return b;
        }

        public void Dispose() { stream.Dispose(); }
    }

    /// <summary>A decoded picture and where to draw it relative to the centre of its cell.</summary>
    public class Sprite
    {
        public Bitmap Image;
        public int OffsetX, OffsetY;
    }

    public class SpriteInfo
    {
        public int Id;
        public string Name;
        public string Category;
        public string DisplayName { get { return Path.GetFileNameWithoutExtension(Name); } }
        public bool IsBuilding { get { return Name.StartsWith("H_", StringComparison.OrdinalIgnoreCase) || Name.StartsWith("W_", StringComparison.OrdinalIgnoreCase) || Category == "Landmarks"; } }
        public override string ToString() { return DisplayName; }
    }

    /// <summary>Sprite index, sprites and city backgrounds from iso.pak.</summary>
    public sealed class GameData : IDisposable
    {
        public string Folder { get; private set; }
        public string MapFolder { get { return Path.Combine(Folder, "Isokarten"); } }
        public List<SpriteInfo> Sprites { get; private set; }

        private readonly PakArchive pak;
        private readonly Dictionary<string, SpriteInfo> byName = new Dictionary<string, SpriteInfo>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, Sprite> cache = new Dictionary<string, Sprite>(StringComparer.OrdinalIgnoreCase);

        public GameData(string folder)
        {
            Folder = folder;
            pak = new PakArchive(Path.Combine(folder, "Resources", "iso.pak"));
            try { ReadIndex(pak.Read(@"isodaten\isodaten.idx")); }
            catch { pak.Dispose(); throw; }
        }

        public static bool IsGameFolder(string folder)
        {
            return !string.IsNullOrEmpty(folder) && File.Exists(Path.Combine(folder, "Resources", "iso.pak"))
                && Directory.Exists(Path.Combine(folder, "Isokarten"));
        }

        private void ReadIndex(byte[] data)
        {
            Sprites = new List<SpriteInfo>();
            using (var r = new BinaryReader(new MemoryStream(data)))
            {
                int count = r.ReadInt32();
                for (int i = 0; i < count; i++)
                {
                    r.ReadByte();
                    var s = new SpriteInfo { Id = i, Name = CityMap.ReadZeroTerminated(r.ReadBytes(50)) };
                    r.ReadBytes(12);                            // flags: has .s / .m / .f picture
                    r.ReadBytes(r.ReadInt32() * (4 + 15 + 50)); // animations
                    s.Category = Categorize(s.Name);
                    Sprites.Add(s);
                    byName[s.Name] = s;
                }
            }
        }

        public SpriteInfo Find(string name)
        {
            SpriteInfo s;
            return name != null && byName.TryGetValue(name, out s) ? s : null;
        }

        /// <summary>Next picture of the same object, e.g. H_HOTEL0 -> H_HOTEL1 -> ... -> H_HOTEL0.</summary>
        public SpriteInfo NextVariant(SpriteInfo s)
        {
            string stem = s.DisplayName;
            char last = stem[stem.Length - 1];
            if (last < '0' || last > '9') return s;
            stem = stem.Substring(0, stem.Length - 1);
            for (int i = 1; i <= 10; i++)
            {
                SpriteInfo next = Find(stem + (char)('0' + (last - '0' + i) % 10) + ".SPR");
                if (next != null) return next;
            }
            return s;
        }

        #region Categories

        public const string Interior = "Restaurant interior";

        private static readonly string[,] Prefixes =
        {
            // The first match wins, so longer prefixes have to come first.
            { "H_UBAHN", "Subway" }, { "H_LEERPIZZ", "Empty restaurants" }, { "H_LAGERLE", "Empty warehouses" },
            { "H_", "Special buildings" }, { "W_", "Residential buildings" },
            { "S_BERLIN", "Landmarks" }, { "S_BIGBEN", "Landmarks" }, { "S_MADRID", "Landmarks" }, { "S_MOSKAU", "Landmarks" },
            { "S_NEWYORK", "Landmarks" }, { "S_PARIS", "Landmarks" }, { "S_RIO", "Landmarks" }, { "S_ROM", "Landmarks" },
            { "S_SYDNEY", "Landmarks" }, { "S_TOKIO", "Landmarks" }, { "SIEGESSAEULE", "Landmarks" }, { "ZEUS", "Landmarks" },
            { "MADONNA", "Landmarks" }, { "STATUE", "Landmarks" }, { "RUINE", "Landmarks" }, { "BRUNNEN", "Landmarks" },
            { "S_", "Road signs" }, { "AMPEL", "Traffic lights" }, { "LATERNE", "Street lamps" }, { "BLINKI", "Animations" },
            { "B_", "Trees and bushes" }, { "KMAUER", "Quay walls" }, { "ZAUN", "Fences and bollards" }, { "POLLER", "Fences and bollards" },
            { "BAU", "Construction sites" },
            { "FI_", Interior }, { "DEKO_", Interior }, { "GERAET_", Interior }, { "OFEN_", Interior }, { "STUHL_", Interior },
            { "TISCH_", Interior }, { "TRENNWAND_", Interior }, { "KUECHE", Interior }, { "TRESEN", Interior }, { "BODENMODUL", Interior },
            { "MODUL16", Interior }, { "KISTE", Interior }, { "KITCHEN", Interior }, { "APPEAR", Interior }, { "CONCRETE", Interior },
            { "EXIT", Interior }, { "FORSERVICE", Interior }, { "OUTSIDE", Interior }, { "STOCK", Interior },
        };

        private static string Categorize(string name)
        {
            for (int i = 0; i < Prefixes.GetLength(0); i++)
                if (name.StartsWith(Prefixes[i, 0], StringComparison.OrdinalIgnoreCase)) return Prefixes[i, 1];
            return "Street furniture";
        }

        #endregion

        #region Pictures

        /// <summary>Returns null if the game has no picture of that name.</summary>
        public Sprite GetSprite(string name)
        {
            Sprite s;
            if (cache.TryGetValue(name, out s)) return s;
            string path = @"isodaten\sprites\" + name;
            s = pak.Contains(path) ? DecodeSprite(pak.Read(path)) : null;
            cache[name] = s;
            return s;
        }

        private static Sprite DecodeSprite(byte[] d)
        {
            const int headerSize = 33;
            int length = BitConverter.ToInt32(d, 0);
            int w = BitConverter.ToInt16(d, 7), h = BitConverter.ToInt16(d, 9);
            int x = BitConverter.ToInt16(d, 11), y = BitConverter.ToInt16(d, 13);
            int canvasW = BitConverter.ToUInt16(d, 19), canvasH = BitConverter.ToUInt16(d, 21);
            byte transparent = d[29];
            if (d[4] != 8 || d[6] != 8) throw new InvalidDataException("Unsupported sprite format.");
            if (w <= 0 || h <= 0) return CreatePlaceholder();
            if ((d[5] & 4) == 0) x = y = 0;     // offsets are not valid

            // Pixels are palette indices, the transparent index is followed by a run length.
            var pixels = new int[w * h];
            for (int p = headerSize, i = 0; i < pixels.Length;)
            {
                byte v = d[p++];
                if (v == transparent) { i += d[p++]; continue; }
                int c = headerSize + length + v * 3;
                pixels[i++] = 255 << 24 | d[c + 2] << 16 | d[c + 1] << 8 | d[c];
            }
            var bmp = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
            var bits = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format32bppPArgb);
            Marshal.Copy(pixels, 0, bits.Scan0, pixels.Length);
            bmp.UnlockBits(bits);

            // Same placement as the game (0x4ED780), but relative to the cell centre at +32/+48.
            return new Sprite
            {
                Image = bmp,
                OffsetX = x - canvasW / 2,
                OffsetY = y - 48 + (canvasW > 64 ? 96 - canvasH : 0)
            };
        }

        /// <summary>Marker for objects like BLINKI that only consist of an animation.</summary>
        private static Sprite CreatePlaceholder()
        {
            var bmp = new Bitmap(24, 24, PixelFormat.Format32bppPArgb);
            using (var g = Graphics.FromImage(bmp))
            {
                g.FillEllipse(Brushes.Gold, 3, 3, 17, 17);
                g.DrawEllipse(Pens.Black, 3, 3, 17, 17);
                g.FillEllipse(Brushes.Black, 9, 9, 5, 5);
            }
            return new Sprite { Image = bmp, OffsetX = -12, OffsetY = -12 };
        }

        private static string GroundName(string city) { return @"backgrounds\" + city + ".tga"; }
        private string GroundBackup(string city) { return Path.Combine(MapFolder, city + ".ground.original"); }

        /// <summary>Picture of the ground of a city ("ber", "lon", ...) as a TGA file, or null.</summary>
        public byte[] LoadGround(string city)
        {
            return pak.Contains(GroundName(city)) ? pak.Read(GroundName(city)) : null;
        }

        /// <summary>Replaces the ground of a city inside of iso.pak. The original is kept in the map folder.</summary>
        public void SaveGround(string city, byte[] tga)
        {
            byte[] old = LoadGround(city);
            if (old.SequenceEqual(tga)) return;
            string backup = GroundBackup(city);
            if (!File.Exists(backup))
            {
                File.WriteAllBytes(backup + ".tmp", old);   // a half written file must never pass as the original
                File.Move(backup + ".tmp", backup);
            }
            using (var writable = new PakArchive(Path.Combine(Folder, "Resources", "iso.pak"), true)) writable.Overwrite(GroundName(city), tga);
        }

        /// <summary>The ground as it was shipped, even if it has been edited since.</summary>
        public byte[] LoadOriginalGround(string city)
        {
            return HasOriginalGround(city) ? File.ReadAllBytes(GroundBackup(city)) : LoadGround(city);
        }

        public bool HasOriginalGround(string city) { return File.Exists(GroundBackup(city)); }

        public void RestoreGround(string city) { SaveGround(city, File.ReadAllBytes(GroundBackup(city))); }

        #endregion

        public void Dispose()
        {
            foreach (var s in cache.Values.Where(s => s != null)) s.Image.Dispose();
            cache.Clear();
            pak.Dispose();
        }
    }
}
