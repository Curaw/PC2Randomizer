using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace PC2MapEditor
{
    /// <summary>Finds the game in the Steam libraries or remembers the folder chosen by the user.</summary>
    internal static class GameLocator
    {
        private static readonly string settingsFile = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PC2MapEditor", "gamefolder.txt");

        public static string Find()
        {
            try { return Candidates().FirstOrDefault(GameData.IsGameFolder); }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
        }

        private static IEnumerable<string> Candidates()
        {
            if (File.Exists(settingsFile)) yield return File.ReadAllText(settingsFile).Trim();
            var steam = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath", null) as string;
            if (steam == null) yield break;
            yield return GameFolder(steam);
            string libraries = Path.Combine(steam, "steamapps", "libraryfolders.vdf");
            if (!File.Exists(libraries)) yield break;
            foreach (Match m in Regex.Matches(File.ReadAllText(libraries), "\"path\"\\s+\"([^\"]+)\""))
                yield return GameFolder(m.Groups[1].Value.Replace(@"\\", @"\"));
        }

        private static string GameFolder(string library)
        {
            return Path.Combine(library, "steamapps", "common", "Pizza Connection 2");
        }

        public static void Remember(string folder)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(settingsFile));
                File.WriteAllText(settingsFile, folder);
            }
            catch (IOException) { }     // the user is simply asked again next time
            catch (UnauthorizedAccessException) { }
        }
    }
}
