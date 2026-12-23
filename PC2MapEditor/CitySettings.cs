using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace PC2MapEditor
{
    /// <summary>
    /// Population settings from "daten\*.ini" in main.pak. Only the numbers are replaced and the file keeps
    /// its exact size, so it can be written back in place without touching the rest of the archive.
    /// </summary>
    public class CitySettings
    {
        public static readonly string[] Groups = { "Kids", "Teens", "Students", "Workers", "Clerks", "Rich", "Seniors", "Tourists" };
        public const int MinPopulation = 10, MaxPopulation = 500;

        private static readonly Encoding encoding = Encoding.GetEncoding(28591);    // maps every byte to one character
        private static readonly Regex sharesLine = new Regex(@"^(VOLK)((?:[ \t]+\d+){8})", RegexOptions.Multiline);
        private static readonly Regex populationLine = new Regex(@"^(BEVOELKERUNG[ \t]+)(\d+)", RegexOptions.Multiline);
        private static readonly Regex commentLine = new Regex(@"^//[^\r\n]*", RegexOptions.Multiline);

        private readonly string text;

        /// <summary>Percentage of every group in <see cref="Groups"/>.</summary>
        public int[] Shares { get; set; }
        /// <summary>Number of people in percent of the normal amount, 180 to 350 in the original cities.</summary>
        public int Population { get; set; }

        public CitySettings(byte[] ini)
        {
            text = encoding.GetString(ini);
            Match shares = sharesLine.Match(text), population = populationLine.Match(text);
            if (!shares.Success || !population.Success) throw new InvalidDataException("The city settings have an unknown format.");
            Shares = Regex.Matches(shares.Groups[2].Value, @"\d+").Cast<Match>().Select(m => int.Parse(m.Value)).ToArray();
            Population = int.Parse(population.Groups[2].Value);
        }

        public byte[] ToBytes()
        {
            int i = 0;
            string s = sharesLine.Replace(text, m => m.Groups[1].Value + Regex.Replace(m.Groups[2].Value, @"\d+", _ => Shares[i++].ToString()), 1);
            s = populationLine.Replace(s, m => m.Groups[1].Value + Population, 1);
            return encoding.GetBytes(FitLength(s, text.Length));
        }

        /// <summary>Makes up for numbers with more or fewer digits by padding or shortening comments.</summary>
        private static string FitLength(string s, int length)
        {
            if (s.Length < length)
            {
                Match m = commentLine.Match(s);
                if (m.Success) s = s.Insert(m.Index + m.Length, new string(' ', length - s.Length));
            }
            // Blanks from earlier padding go first, then the ends of comments.
            foreach (string pattern in new[] { @"^//[^\r\n]*?([ \t]+)(?=\r?$)", @"^//([^\r\n]+)" })
                while (s.Length > length)
                {
                    Match m = Regex.Match(s, pattern, RegexOptions.Multiline);
                    if (!m.Success) break;
                    Group g = m.Groups[1];
                    int cut = Math.Min(g.Length, s.Length - length);
                    s = s.Remove(g.Index + g.Length - cut, cut);
                }
            if (s.Length != length) throw new InvalidDataException("The city settings do not fit into the archive.");
            return s;
        }

        #region Access to the game

        private static string PakFile(string gameFolder) { return Path.Combine(gameFolder, "Resources", "main.pak"); }
        private static string IniName(string city) { return @"daten\" + city + ".ini"; }
        private static string BackupFile(string gameFolder, string city) { return Path.Combine(gameFolder, "Isokarten", city + ".ini.original"); }

        public static CitySettings Load(string gameFolder, string city)
        {
            using (var pak = new PakArchive(PakFile(gameFolder))) return new CitySettings(pak.Read(IniName(city)));
        }

        /// <summary>The untouched settings, or null if they were never changed.</summary>
        public static CitySettings LoadOriginal(string gameFolder, string city)
        {
            string backup = BackupFile(gameFolder, city);
            return File.Exists(backup) ? new CitySettings(File.ReadAllBytes(backup)) : null;
        }

        public void Save(string gameFolder, string city)
        {
            using (var pak = new PakArchive(PakFile(gameFolder), true))
            {
                string backup = BackupFile(gameFolder, city);
                if (!File.Exists(backup)) File.WriteAllBytes(backup, pak.Read(IniName(city)));
                pak.Overwrite(IniName(city), ToBytes());
            }
        }

        #endregion
    }
}
