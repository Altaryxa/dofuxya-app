using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;

namespace DofuxyaManager.Forge
{
    // Reconnaissance d'une rune a son icone dans l'historique de l'atelier (comme forge/icones_historique.py d'Assistant
    // Forge) : sur un echec, le tableau ne dit pas quelle rune a ete passee ; l'icone en tete de la passe, si. Les icones
    // des runes viennent des donnees du jeu (outils\icones-runes.mjs, ressources forge.rune.<id>.png).
    internal static class RuneIcons
    {
        private const int Size = 20;          // comparaison en 20 x 20 points
        private sealed class Template { public ForgeCatalog.Rune Rune; public float[] Rgb; public bool[] Mask; }
        private static List<Template> templates;
        private static readonly object gate = new object();

        private static List<Template> Templates()
        {
            lock (gate)
            {
                if (templates != null) return templates;
                templates = new List<Template>();
                foreach (ForgeCatalog.Rune rune in ForgeCatalog.Instance.Runes)
                {
                    using (Stream stream = typeof(RuneIcons).Assembly.GetManifestResourceStream("forge.rune." + rune.Id + ".png"))
                    {
                        if (stream == null) continue;
                        using (Bitmap icon = new Bitmap(stream))
                        using (Bitmap small = Resize(icon, Size))
                        {
                            float[] rgb = new float[Size * Size * 3];
                            bool[] mask = new bool[Size * Size];
                            byte[] px = Pixels(small);
                            for (int i = 0; i < Size * Size; i++)
                            {
                                mask[i] = px[i * 4 + 3] > 160;
                                for (int c = 0; c < 3; c++) rgb[i * 3 + c] = px[i * 4 + c];
                            }
                            templates.Add(new Template { Rune = rune, Rgb = rgb, Mask = mask });
                        }
                    }
                }
                return templates;
            }
        }

        // Icone de la passe la plus recente : la plus basse de la colonne des icones de l'historique (la passe vient
        // d'etre ajoutee en bas). Rectangle vide si aucune icone n'est trouvee.
        public static Rectangle LastIcon(Bitmap window, Rectangle history, float h)
        {
            int x0 = history.X + (int)(history.Width * 0.115), x1 = history.X + (int)(history.Width * 0.235);
            Rectangle zone = Rectangle.Intersect(Rectangle.FromLTRB(x0, history.Y, x1, history.Bottom), new Rectangle(0, 0, window.Width, window.Height));
            if (zone.Width < 4 || zone.Height < 8) return Rectangle.Empty;
            byte[] px;
            int stride;
            using (Bitmap crop = window.Clone(zone, PixelFormat.Format32bppArgb)) { px = Pixels(crop); stride = crop.Width * 4; }
            int minBand = Math.Max(6, (int)(h * 1.1));
            int bottom = -1, top = -1;
            for (int y = zone.Height - 1; y >= 0; y--)
            {
                int count = 0;
                for (int x = 0; x < zone.Width; x++) if (IconPixel(px, y * stride + x * 4)) count++;
                bool on = count >= 3;
                if (on && bottom < 0) bottom = y;
                if (!on && bottom >= 0)
                {
                    if (bottom - y >= minBand) { top = y + 1; break; }
                    bottom = -1;   // trop court : du bruit, on continue plus haut
                }
            }
            if (top < 0) return Rectangle.Empty;
            int left = zone.Width, right = -1;
            for (int y = top; y <= bottom; y++)
                for (int x = 0; x < zone.Width; x++)
                    if (IconPixel(px, y * stride + x * 4)) { left = Math.Min(left, x); right = Math.Max(right, x); }
            if (right < left) return Rectangle.Empty;
            // Une icone mesure environ deux fois la hauteur d'une ligne de texte : sa partie sombre n'est pas toujours vue.
            int side = Math.Max(Math.Max(bottom - top + 1, right - left + 1), (int)Math.Round(h * 2.15));
            int cx = zone.X + (left + right) / 2, cy = zone.Y + (top + bottom) / 2;
            return Rectangle.Intersect(new Rectangle(cx - side / 2, cy - side / 2, side, side), new Rectangle(0, 0, window.Width, window.Height));
        }

        private static bool IconPixel(byte[] px, int i)
        {
            int b = px[i], g = px[i + 1], r = px[i + 2];
            int hi = Math.Max(r, Math.Max(g, b)), lo = Math.Min(r, Math.Min(g, b));
            return hi > 125 || (hi > 90 && hi - lo > 60);
        }

        // Runes les plus ressemblantes a l'icone (parmi `allowed` si donnee) : (rune, ecart moyen), du plus proche au plus
        // eloigne. L'icone du jeu est posee sur le fond de l'historique : la comparaison ne porte que sur ses points opaques.
        public static List<KeyValuePair<ForgeCatalog.Rune, double>> Rank(Bitmap window, Rectangle box, ICollection<int> allowed)
        {
            List<KeyValuePair<ForgeCatalog.Rune, double>> result = new List<KeyValuePair<ForgeCatalog.Rune, double>>();
            if (box.Width < 6) return result;
            // Cadrage approximatif : petits decalages et tailles voisines, le meilleur ecart de chaque rune est retenu.
            Dictionary<int, double> best = new Dictionary<int, double>();
            Rectangle bounds = new Rectangle(0, 0, window.Width, window.Height);
            int step = Math.Max(1, box.Width / 9);
            foreach (int grow in new[] { -step, 0, step })
            {
                foreach (int dy in new[] { -step, 0, step })
                {
                    foreach (int dx in new[] { -step, 0, step })
                    {
                        Rectangle r = Rectangle.Intersect(new Rectangle(box.X + dx - grow / 2, box.Y + dy - grow / 2, box.Width + grow, box.Height + grow), bounds);
                        if (r.Width < 6 || r.Height < 6) continue;
                        byte[] px;
                        using (Bitmap crop = window.Clone(r, PixelFormat.Format32bppArgb))
                        using (Bitmap small = Resize(crop, Size)) px = Pixels(small);
                        foreach (Template t in Templates())
                        {
                            if (allowed != null && !allowed.Contains(t.Rune.Id)) continue;
                            double sum = 0;
                            int n = 0;
                            for (int i = 0; i < Size * Size; i++)
                            {
                                if (!t.Mask[i]) continue;
                                for (int c = 0; c < 3; c++) sum += Math.Abs(px[i * 4 + c] - t.Rgb[i * 3 + c]);
                                n++;
                            }
                            if (n == 0) continue;
                            double score = sum / (n * 3), old;
                            if (!best.TryGetValue(t.Rune.Id, out old) || score < old) best[t.Rune.Id] = score;
                        }
                    }
                }
            }
            foreach (Template t in Templates())
            {
                double score;
                if (best.TryGetValue(t.Rune.Id, out score)) result.Add(new KeyValuePair<ForgeCatalog.Rune, double>(t.Rune, score));
            }
            result.Sort((a, b) => a.Value.CompareTo(b.Value));
            return result;
        }

        // ---------- Icones apprises (icones_apprises.py) ----------
        // Chaque passe dont la rune est sure fournit l'icone telle que le jeu l'affiche chez toi (au plus 12 par rune).
        // La reconnaissance apprise ne remplace l'officielle que si elle fait MIEUX sur tes passes sures (au moins 30
        // comparaisons, +5 points de bonnes reponses).
        private sealed class Learned
        {
            public Dictionary<int, List<float[]>> Icons { get; set; } = new Dictionary<int, List<float[]>>();
            public int Comparisons { get; set; }
            public int OfficialRight { get; set; }
            public int LearnedRight { get; set; }
        }

        private static Learned learned;
        private static string LearnedPath { get { return Path.Combine(AppPaths.DataFolder, "forgemagie-icones.json"); } }

        private static Learned LearnedIcons()
        {
            lock (gate)
            {
                if (learned != null) return learned;
                try
                {
                    if (File.Exists(LearnedPath)) learned = System.Text.Json.JsonSerializer.Deserialize<Learned>(File.ReadAllText(LearnedPath));
                }
                catch (Exception)
                {
                }
                return learned ?? (learned = new Learned());
            }
        }

        public static string LearnedSummary()
        {
            Learned l = LearnedIcons();
            int icons = 0;
            foreach (List<float[]> v in l.Icons.Values) icons += v.Count;
            return icons + " icône(s) apprise(s) pour " + l.Icons.Count + " rune(s) ; sur " + l.Comparisons + " passes sûres : officielles justes "
                + l.OfficialRight + ", apprises justes " + l.LearnedRight + (Trusted() ? " : les apprises sont utilisées." : " : les officielles restent utilisées.");
        }

        private static bool Trusted()
        {
            Learned l = LearnedIcons();
            return l.Comparisons >= 30 && l.LearnedRight * 100 >= l.OfficialRight * 100 + 5 * l.Comparisons;
        }

        private static float[] Vector(Bitmap window, Rectangle box)
        {
            byte[] px;
            using (Bitmap crop = window.Clone(Rectangle.Intersect(box, new Rectangle(0, 0, window.Width, window.Height)), PixelFormat.Format32bppArgb))
            using (Bitmap small = Resize(crop, Size)) px = Pixels(small);
            float[] v = new float[Size * Size * 3];
            for (int i = 0; i < Size * Size; i++) for (int c = 0; c < 3; c++) v[i * 3 + c] = px[i * 4 + c];
            return v;
        }

        private static ForgeCatalog.Rune MatchLearned(float[] v, ICollection<int> allowed)
        {
            Learned l = LearnedIcons();
            ForgeCatalog.Rune best = null;
            double bestScore = double.MaxValue, second = double.MaxValue;
            foreach (KeyValuePair<int, List<float[]>> entry in l.Icons)
            {
                if (allowed != null && !allowed.Contains(entry.Key)) continue;
                double score = double.MaxValue;
                foreach (float[] icon in entry.Value)
                {
                    double sum = 0;
                    for (int i = 0; i < v.Length; i++) sum += Math.Abs(v[i] - icon[i]);
                    score = Math.Min(score, sum / v.Length);
                }
                ForgeCatalog.Rune rune = ForgeCatalog.Instance.Runes.Find(r => r.Id == entry.Key);
                if (rune == null) continue;
                if (score < bestScore) { second = bestScore; bestScore = score; best = rune; }
                else if (score < second) second = score;
            }
            if (best == null || bestScore > 30 || second - bestScore < 5) return null;
            return best;
        }

        // Passe a rune sure : chaque methode a-t-elle trouve la bonne rune ? Puis l'icone est gardee.
        public static void Learn(Bitmap window, Rectangle box, ForgeCatalog.Rune rune, ICollection<int> allowed)
        {
            float[] v = Vector(window, box);
            string detail;
            ForgeCatalog.Rune official = IdentifyOfficial(window, box, allowed, out detail);
            ForgeCatalog.Rune mine = MatchLearned(v, allowed);
            Learned l = LearnedIcons();
            lock (gate)
            {
                l.Comparisons++;
                if (official != null && official.Id == rune.Id) l.OfficialRight++;
                if (mine != null && mine.Id == rune.Id) l.LearnedRight++;
                List<float[]> list;
                if (!l.Icons.TryGetValue(rune.Id, out list)) l.Icons[rune.Id] = list = new List<float[]>();
                bool duplicate = list.Exists(icon => { double s = 0; for (int i = 0; i < v.Length; i++) s += Math.Abs(v[i] - icon[i]); return s / v.Length < 3; });
                if (!duplicate && list.Count < 12) list.Add(v);
                try { File.WriteAllText(LearnedPath, System.Text.Json.JsonSerializer.Serialize(l)); } catch (Exception) { }
            }
        }

        // Rune reconnue : icones apprises si elles ont fait leurs preuves, sinon icones officielles.
        public static ForgeCatalog.Rune Identify(Bitmap window, Rectangle box, ICollection<int> allowed, out string detail)
        {
            if (Trusted() && box.Width >= 6)
            {
                ForgeCatalog.Rune mine = MatchLearned(Vector(window, box), allowed);
                if (mine != null) { detail = "icône apprise : " + mine.Name; return mine; }
            }
            return IdentifyOfficial(window, box, allowed, out detail);
        }

        // Rune reconnue sans ambiguite (ecart faible et nettement plus proche que la suivante), sinon null.
        private static ForgeCatalog.Rune IdentifyOfficial(Bitmap window, Rectangle box, ICollection<int> allowed, out string detail)
        {
            List<KeyValuePair<ForgeCatalog.Rune, double>> ranked = Rank(window, box, allowed);
            detail = ranked.Count == 0 ? "aucune icône" : string.Join(", ", ranked.GetRange(0, Math.Min(3, ranked.Count)).ConvertAll(k => k.Key.Name + " " + k.Value.ToString("0")).ToArray());
            if (ranked.Count == 0 || ranked[0].Value > 45) return null;
            if (ranked.Count > 1 && ranked[1].Value - ranked[0].Value < 6) return null;
            return ranked[0].Key;
        }

        // Essai : « Dofuxya.exe --essai-icones sortie.txt capture.png … » : pour chaque icone de l'historique, les runes les
        // plus proches (parmi celles des lignes de l'objet, puis parmi toutes).
        public static void Test(string[] args)
        {
            System.Text.StringBuilder report = new System.Text.StringBuilder();
            for (int i = 2; i < args.Length; i++)
            {
                report.AppendLine("=== " + Path.GetFileName(args[i]));
                using (Bitmap source = new Bitmap(args[i]))
                using (Bitmap image = source.Clone(new Rectangle(0, 0, source.Width, source.Height), PixelFormat.Format32bppArgb))
                {
                    ForgeReader.Layout layout = ForgeReader.Locate(image);
                    if (layout == null) { report.AppendLine("pas d'atelier"); continue; }
                    ForgePanel panel = ForgeReader.Read(image, layout);
                    HashSet<int> allowed = AllowedFor(panel);
                    foreach (HistoryRow row in panel.History)
                    {
                        if (!row.Icon) continue;
                        Rectangle sub = Rectangle.FromLTRB(layout.History.X, layout.History.Y, layout.History.Right, row.Y + (int)(layout.H * 1.2f));
                        Rectangle box = LastIcon(image, sub, layout.H);
                        string all, item;
                        Identify(image, box, null, out all);
                        ForgeCatalog.Rune found = Identify(image, box, allowed, out item);
                        report.AppendLine("  " + row.Text + "  ->  " + (found != null ? found.Name : "?") + "   [objet : " + item + "]   [toutes : " + all + "]");
                    }
                    string d;
                    Rectangle lastBox = LastIcon(image, layout.History, layout.H);
                    ForgeCatalog.Rune last = Identify(image, lastBox, allowed, out d);
                    report.AppendLine("  dernière passe : " + (last != null ? last.Name : "?") + " (" + d + ") boîte " + lastBox + " historique " + layout.History + " h " + layout.H);
                }
            }
            File.WriteAllText(args[1], report.ToString(), System.Text.Encoding.UTF8);
        }

        // Runes possibles sur cet objet : celles des lignes lues.
        public static HashSet<int> AllowedFor(ForgePanel panel)
        {
            HashSet<int> allowed = new HashSet<int>();
            foreach (ForgeLine l in panel.Lines)
                if (l.Effect != null) foreach (ForgeCatalog.Rune r in ForgeCatalog.Instance.RunesFor(l.Effect.Id)) allowed.Add(r.Id);
            return allowed;
        }

        private static Bitmap Resize(Bitmap image, int size)
        {
            Bitmap result = new Bitmap(size, size, PixelFormat.Format32bppArgb);
            using (Graphics g = Graphics.FromImage(result))
            {
                g.InterpolationMode = InterpolationMode.HighQualityBilinear;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.DrawImage(image, new Rectangle(0, 0, size, size));
            }
            return result;
        }

        private static byte[] Pixels(Bitmap image)
        {
            BitmapData data = image.LockBits(new Rectangle(0, 0, image.Width, image.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            byte[] bytes = new byte[image.Width * image.Height * 4];
            for (int y = 0; y < image.Height; y++) Marshal.Copy(new IntPtr(data.Scan0.ToInt64() + (long)y * data.Stride), bytes, y * image.Width * 4, image.Width * 4);
            image.UnlockBits(data);
            return bytes;
        }
    }
}
