using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DofuxyaManager.Forge
{
    // Catalogue de la forgemagie, tire des donnees du jeu (outils\catalogue-forge.mjs, ledouxm/dofus-sqlite) et
    // range dans l'exe : effets (libelle, poids officiel d'un point), runes (bonus) et objets forgemageables
    // (lignes min/max). Charge une fois, a la premiere utilisation.
    internal sealed class ForgeCatalog
    {
        public sealed class Effect
        {
            [JsonIgnore] public int Id;
            [JsonPropertyName("name")] public string Name { get; set; }
            // Poids d'un point (effectPowerRate) ; negatif pour un malus (il rend du reliquat).
            [JsonPropertyName("weight")] public double Weight { get; set; }
            [JsonPropertyName("percent")] public bool Percent { get; set; }
            [JsonPropertyName("malus")] public bool Malus { get; set; }
            [JsonPropertyName("opposite")] public int Opposite { get; set; }
        }

        public sealed class Rune
        {
            [JsonPropertyName("id")] public int Id { get; set; }
            [JsonPropertyName("name")] public string Name { get; set; }
            [JsonPropertyName("icon")] public int Icon { get; set; }
            [JsonPropertyName("effect")] public int Effect { get; set; }
            [JsonPropertyName("bonus")] public int Bonus { get; set; }
        }

        public sealed class Item
        {
            [JsonPropertyName("id")] public int Id { get; set; }
            [JsonPropertyName("name")] public string Name { get; set; }
            [JsonPropertyName("level")] public int Level { get; set; }
            [JsonPropertyName("type")] public string Type { get; set; }
            // [effet, min, max]
            [JsonPropertyName("lines")] public int[][] Lines { get; set; }
        }

        private sealed class File
        {
            [JsonPropertyName("source")] public string Source { get; set; }
            [JsonPropertyName("generated")] public string Generated { get; set; }
            [JsonPropertyName("effects")] public Dictionary<string, Effect> Effects { get; set; }
            [JsonPropertyName("runes")] public List<Rune> Runes { get; set; }
            [JsonPropertyName("items")] public List<Item> Items { get; set; }
        }

        public readonly string Source;
        public readonly Dictionary<int, Effect> Effects = new Dictionary<int, Effect>();
        public readonly List<Rune> Runes;
        public readonly List<Item> Items;
        private readonly Dictionary<string, List<Effect>> byLabel = new Dictionary<string, List<Effect>>();

        private static ForgeCatalog instance;
        private static readonly object gate = new object();

        public static ForgeCatalog Instance
        {
            get
            {
                lock (gate)
                {
                    if (instance == null) instance = Load();
                    return instance;
                }
            }
        }

        private static ForgeCatalog Load()
        {
            using (Stream stream = typeof(ForgeCatalog).Assembly.GetManifestResourceStream("forge.catalogue.json.gz"))
            {
                if (stream == null) throw new FileNotFoundException("catalogue de la forgemagie absent de l'outil");
                using (GZipStream gzip = new GZipStream(stream, CompressionMode.Decompress))
                {
                    return new ForgeCatalog(JsonSerializer.Deserialize<File>(gzip));
                }
            }
        }

        private ForgeCatalog(File file)
        {
            Source = file.Source + " (" + file.Generated + ")";
            foreach (KeyValuePair<string, Effect> entry in file.Effects)
            {
                Effect effect = entry.Value;
                effect.Id = int.Parse(entry.Key, CultureInfo.InvariantCulture);
                Effects[effect.Id] = effect;
                string key = LabelKey(effect.Name, effect.Percent);
                List<Effect> list;
                if (!byLabel.TryGetValue(key, out list)) byLabel[key] = list = new List<Effect>();
                list.Add(effect);
            }
            Runes = file.Runes;
            Items = file.Items;
            foreach (Rune rune in Runes) forgeable.Add(rune.Effect);
        }

        // Forme comparable d'un libelle : minuscules, sans accents ni ponctuation, « % » devant s'il est en %.
        public static string LabelKey(string label, bool percent)
        {
            string decomposed = (label ?? "").ToLowerInvariant().Normalize(NormalizationForm.FormD);
            StringBuilder key = new StringBuilder(percent ? "%" : "");
            foreach (char c in decomposed)
            {
                if (char.IsLetter(c) && CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark) key.Append(c);
            }
            return key.ToString();
        }

        // Effet forgeable (bonus qui a des runes) dont le libelle lu est celui-ci, ou null s'il est inconnu ou
        // ambigu. « Dommages » et « Dommage » sont le meme effet (pluriel final ignore en second essai) ; une
        // lettre mal lue (« Infelligence ») est toleree si un seul effet est a une lettre d'ecart.
        public Effect FindEffect(string label, bool percent)
        {
            Effect found = FindKey(LabelKey(label, percent));
            // Pluriels retires mot par mot (« Dommages Neufre » -> « Dommage Neufre »), puis meme essai.
            if (found == null) found = FindKey(LabelKey(System.Text.RegularExpressions.Regex.Replace(label ?? "", @"s\b", ""), percent));
            return found;
        }

        private Effect FindKey(string key)
        {
            Effect found = Single(key);
            if (found == null && key.EndsWith("s")) found = Single(key.Substring(0, key.Length - 1));
            if (found != null || key.Length < 6) return found;
            Effect near = null;
            foreach (KeyValuePair<string, List<Effect>> entry in byLabel)
            {
                if (Math.Abs(entry.Key.Length - key.Length) > 1 || Distance(entry.Key, key) > 1) continue;
                Effect candidate = Single(entry.Key);
                if (candidate == null) continue;
                if (near != null && near != candidate) return null;
                near = candidate;
            }
            return near;
        }

        private Effect Single(string key)
        {
            List<Effect> list;
            if (!byLabel.TryGetValue(key, out list)) return null;
            Effect found = null;
            foreach (Effect effect in list)
            {
                if (effect.Malus || !forgeable.Contains(effect.Id)) continue;
                if (found != null) return null;   // deux effets forgeables du meme nom : ambigu
                found = effect;
            }
            return found;
        }

        private static int Distance(string a, string b)
        {
            int[] previous = new int[b.Length + 1], current = new int[b.Length + 1];
            for (int j = 0; j <= b.Length; j++) previous[j] = j;
            for (int i = 1; i <= a.Length; i++)
            {
                current[0] = i;
                for (int j = 1; j <= b.Length; j++)
                {
                    int cost = a[i - 1] == b[j - 1] ? 0 : 1;
                    current[j] = Math.Min(Math.Min(current[j - 1] + 1, previous[j] + 1), previous[j - 1] + cost);
                }
                int[] swap = previous; previous = current; current = swap;
            }
            return previous[b.Length];
        }

        // Effets qui ont au moins une rune de forgemagie.
        private readonly HashSet<int> forgeable = new HashSet<int>();

        // Runes d'un effet, de la plus petite a la plus grosse (Rune Vi +5, Pa Vi +15, Ra Vi +50).
        public List<Rune> RunesFor(int effect)
        {
            List<Rune> list = Runes.FindAll(delegate(Rune r) { return r.Effect == effect; });
            list.Sort(delegate(Rune a, Rune b) { return a.Bonus.CompareTo(b.Bonus); });
            return list;
        }

        // Objets dont chaque ligne lue (effet, min, max) figure telle quelle parmi leurs lignes. Plusieurs objets
        // peuvent convenir (memes lignes) : la liste est rendue, a l'appelant de juger.
        public List<Item> Match(IList<int[]> lines)
        {
            List<Item> result = new List<Item>();
            if (lines.Count == 0) return result;
            foreach (Item item in Items)
            {
                bool all = true;
                foreach (int[] line in lines)
                {
                    bool found = false;
                    foreach (int[] own in item.Lines)
                    {
                        if (own[0] == line[0] && own[1] == line[1] && own[2] == line[2]) { found = true; break; }
                    }
                    if (!found) { all = false; break; }
                }
                if (all) result.Add(item);
            }
            return result;
        }
    }
}
