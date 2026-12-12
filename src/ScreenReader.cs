using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;

namespace DofuxyaManager
{
    // Ce que l'outil a lu a l'ecran d'une fenetre Dofus (0 = non lu).
    internal class Reading
    {
        public int Level;
        public int Omega;
        public DateTime At;
        public string Note = "";
        public string Diagnostic = "";   // details de lecture, pour le journal seulement
        public readonly List<string> Events = new List<string>();
        // Lignes du chat visibles (texte apres l'heure), pour reperer les nouvelles d'une lecture a l'autre.
        public readonly List<string> ChatLines = new List<string>();
        // Succes debloques lus a l'ecran (« nom » ou « nom · catégorie ») : notification, fenetre des recompenses.
        public readonly List<string> Unlocked = new List<string>();
        // Lectures ecartees faute d'accord entre les lectures a plusieurs tailles (journal seulement).
        public readonly List<string> Doubts = new List<string>();
        // Ou le niveau ou l'omega a ete lu : « fiche », « popup » (fenetre de passage de niveau) ou « xp ».
        public string LevelSource = "";
        // Nombre de la pastille doree de la barre d'XP d'un perso omega (« Ω 125 »). Jamais envoye au site (un nombre
        // sur fond dore mal lu a deja invente des omegas) : il sert seulement a relier la fenetre au bon perso du site
        // parmi des homonymes. Sa presence suffit a dire que le perso est niveau 200.
        public int XpOmega;

        // Garde les valeurs d'un releve precedent que celui-ci n'a pas lues.
        public void KeepFrom(Reading previous)
        {
            if (previous == null) return;
            if (Level == 0 && Omega == 0)
            {
                Level = previous.Level;
                Omega = previous.Omega;
            }
            if (XpOmega == 0) XpOmega = previous.XpOmega;
            // Les evenements du chat deja vus restent dans l'infobulle (les 10 derniers).
            List<string> events = new List<string>(previous.Events);
            events.AddRange(Events);
            Events.Clear();
            Events.AddRange(events.GetRange(Math.Max(0, events.Count - 10), Math.Min(10, events.Count)));
        }

        public string Values()
        {
            return Level + "/" + Omega;
        }

        public string Summary()
        {
            string value = Omega > 0 ? "Niv. 200 · Ω " + Omega : Level > 0 ? "Niv. " + Level : "rien de lu";
            return value + " · relevé à " + At.ToString("HH:mm");
        }
    }

    // Lecture d'ecran (reservee a l'auteur) : capture la fenetre du jeu, la passe a la reconnaissance de
    // texte de Windows, et y cherche niveau et omega, succes debloques et quetes terminees, par leur
    // texte, ou qu'ils soient (les interfaces du jeu se deplacent). N'agit jamais sur le jeu ; l'image
    // n'est pas gardee.
    // Deux moteurs : la reconnaissance de Windows lit la fenetre entiere (rapide) pour reperer les zones utiles ;
    // PP-OCRv5 (src\PaddleOcr.cs, comme Assistant Forge) lit ces zones, car il lit ce que Windows rate (noms
    // soulignes du chat, petits chiffres, pastilles) ; une lecture peu sure (score < 0,5) est ecartee, jamais
    // devinee. Si ses modeles ne se chargent pas, Windows lit aussi les zones, a plusieurs tailles avec vote :
    // une valeur n'est gardee que si deux lectures au moins la donnent, sans lecture contraire.
    internal static class ScreenReader
    {
        private static readonly string[] Classes =
        {
            "feca", "osamodas", "enutrof", "sram", "xelor", "ecaflip", "eniripsa", "iop", "cra", "sadida",
            "sacrieur", "pandawa", "roublard", "zobal", "steamer", "eliotrope", "huppermage", "ouginak",
            "forgelance", "bellaphone",
        };

        // Categories du panneau des succes (fenetre des recompenses : « Temple Céleste … Exploration »).
        private static readonly string[] Categories =
        {
            "general", "exploration", "donjons", "monstres", "quetes", "metiers", "elevage", "evenements",
            "kolizeum", "guilde", "compagnons",
        };

        private static OcrEngine engine;

        // Relit la pastille d'omega seule avec PP-OCRv5, a trois tailles : le nombre si les trois lectures sont sures
        // (0,9 au moins) et donnent la meme valeur, sinon 0.
        private static int ReadBadge(Bitmap image, Word word)
        {
            PaddleOcr engine = Paddle();
            if (engine == null) return 0;
            // Une bande de la barre d'XP plutot que la pastille seule : sur un cadre trop serre, PP-OCRv5 voit des chiffres
            // dans les bords (icone Ω). Seul le nombre pose sur la pastille compte.
            Rectangle rect = Rectangle.Intersect(new Rectangle((int)word.X - 400, (int)word.Y - 14,
                (int)word.W + 460, (int)word.H + 28), new Rectangle(0, 0, image.Width, image.Height));
            if (rect.Width < 8 || rect.Height < 8) return 0;
            double badgeLeft = word.X - rect.X - word.W * 0.5, badgeRight = word.X - rect.X + word.W * 1.5;
            int found = 0;
            using (Bitmap part = image.Clone(rect, image.PixelFormat))
            {
                foreach (int size in new int[] { 736, 480, 320 })
                {
                    int atSize = 0;
                    foreach (PaddleOcr.Line line in engine.Read(part, size))
                    {
                        double center = line.Box.X + line.Box.Width / 2.0;
                        if (center < badgeLeft || center > badgeRight) continue;
                        int value;
                        if (line.Score < 0.9 || !int.TryParse(line.Text.Trim(), out value) || value <= 0 || value > 9999) continue;
                        if (atSize > 0 && atSize != value) return 0;
                        atSize = value;
                    }
                    if (atSize == 0 || (found > 0 && found != atSize)) return 0;
                    found = atSize;
                }
            }
            return found;
        }

        // Part des pixels dores (pastille d'omega : 255,211,54 et ses ombres) dans le cadre d'un mot.
        private static double GoldShare(Bitmap image, Word word)
        {
            int left = Math.Max(0, (int)word.X - 2), top = Math.Max(0, (int)word.Y - 2);
            int right = Math.Min(image.Width, (int)(word.X + word.W) + 2);
            int bottom = Math.Min(image.Height, (int)(word.Y + word.H) + 2);
            int gold = 0, total = 0;
            for (int y = top; y < bottom; y++)
            {
                for (int x = left; x < right; x++)
                {
                    Color p = image.GetPixel(x, y);
                    total++;
                    if (p.R > 170 && p.G > 130 && p.B < 110 && p.R - p.B > 100) gold++;
                }
            }
            return total == 0 ? 0 : (double)gold / total;
        }

        private class Word
        {
            public string Text;
            public int Line;
            public double X, Y, W, H;

            public double CenterY { get { return Y + H / 2; } }
            public double Right { get { return X + W; } }
        }

        // A appeler hors du fil de l'interface : capture et lecture prennent quelques centaines de ms.
        // "log" recoit le texte lu (positions comprises) pour regler la lecture ; aucune image.
        public static Reading Read(IntPtr hWnd, string name, StringBuilder log)
        {
            Reading reading = new Reading();
            reading.At = DateTime.Now;
            if (Native.IsIconic(hWnd))
            {
                reading.Note = "fenêtre réduite";
            }
            else
            {
                using (Bitmap image = Capture(hWnd))
                {
                    if (image == null) reading.Note = "capture impossible (image noire)";
                    else ReadImage(reading, image, name, log);
                }
            }
            if (log != null)
            {
                if (reading.Note.Length > 0 && reading.Level == 0) log.AppendLine("=== " + name);
                log.AppendLine("--> " + reading.Summary() + (reading.Note.Length > 0 ? " [" + reading.Note + "]" : ""));
                if (reading.Diagnostic.Length > 0) log.AppendLine("    " + reading.Diagnostic);
                log.AppendLine();
            }
            return reading;
        }

        // Lecture d'une image deja capturee (sert aussi aux essais sur des captures d'ecran).
        public static void ReadImage(Reading reading, Bitmap image, string name, StringBuilder log)
        {
            List<Word> words;
            List<string> lines;
            Recognize(image, out words, out lines, 1);
            if (log != null)
            {
                log.AppendLine("=== " + name + " (" + image.Width + "x" + image.Height + ")");
                foreach (string line in lines) log.AppendLine(line);
            }
            Parse(reading, words, lines, image, name);
        }

        // ---------- Lecture continue (voir ScreenWatcher) ----------

        // Zone utile de la fenetre : chat, barre d'XP, fiche Caracteristiques, notification de succes.
        public class Zone
        {
            public string Kind;
            public Rectangle Rect;
        }

        // Lecture complete d'une image, avec les zones utiles reperees (coordonnees de l'image). Niveau, omega
        // et chat sont ensuite confirmes par la lecture a plusieurs tailles de leur zone (l'image entiere est
        // trop grande pour etre agrandie) ; la fenetre de passage de niveau, en grandes lettres, est gardee telle quelle.
        public static void ReadFull(Reading reading, Bitmap image, string name, List<Zone> zones)
        {
            List<Word> words;
            List<string> lines;
            Recognize(image, out words, out lines, 1);
            Parse(reading, words, lines, image, name);
            FindZones(words, lines, new Rectangle(0, 0, image.Width, image.Height), zones);

            Reading confirmed = new Reading();
            bool levelZone = false, chatZone = false;
            foreach (Zone zone in zones)
            {
                if (zone.Kind != "xp" && zone.Kind != "fiche" && zone.Kind != "chat") continue;
                if (zone.Kind == "chat") chatZone = true;
                else levelZone = true;
                using (Bitmap part = image.Clone(zone.Rect, image.PixelFormat))
                {
                    ReadZone(confirmed, part, name, zone.Kind);
                }
            }
            if (levelZone && reading.LevelSource != "popup")
            {
                reading.Level = confirmed.Level;
                reading.Omega = confirmed.Omega;
                reading.LevelSource = confirmed.LevelSource;
            }
            if (chatZone)
            {
                reading.ChatLines.Clear();
                reading.ChatLines.AddRange(confirmed.ChatLines);
            }
            reading.Doubts.AddRange(confirmed.Doubts);
        }

        // Lecture d'une zone deja decoupee (image de la zone seule) : PP-OCRv5, ou Windows a plusieurs tailles.
        public static void ReadZone(Reading reading, Bitmap zoneImage, string name, string kind)
        {
            PaddleOcr engine = Paddle();
            if (engine != null) ReadPaddle(reading, zoneImage, name, kind, engine);
            else Vote(reading, ReadScaled(zoneImage, name), kind);
        }

        // ---------- PP-OCRv5 ----------

        private static PaddleOcr paddle;
        private static string paddleError;   // pourquoi les modeles n'ont pas pu etre charges (Windows prend le relais)
        private const double MinScore = 0.5;

        // Moteur des zones, pour le diagnostic.
        public static string Engine
        {
            get
            {
                Paddle();
                return paddle != null ? "PP-OCRv5" : "reconnaissance de Windows (PP-OCRv5 indisponible : " + paddleError + ")";
            }
        }

        private static readonly object paddleLock = new object();

        // Appele depuis plusieurs fils (lecture continue, notifications) : le moteur n'est charge qu'une fois.
        private static PaddleOcr Paddle()
        {
            lock (paddleLock)
            if (paddle == null && paddleError == null)
            {
                try
                {
                    paddle = PaddleOcr.FromResources();
                }
                catch (Exception ex)
                {
                    paddleError = ex.Message;
                }
            }
            return paddle;
        }

        // Retire le moteur de la memoire ; il se recharge a la prochaine lecture. Une lecture en cours garde le sien
        // jusqu'au bout (libere ensuite par le ramasse-miettes).
        public static void ReleaseEngine()
        {
            lock (paddleLock)
            {
                if (paddle == null) return;
                paddle = null;
            }
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }

        private static void ReadPaddle(Reading target, Bitmap image, string name, string kind, PaddleOcr engine)
        {
            System.Diagnostics.Stopwatch clock = System.Diagnostics.Stopwatch.StartNew();
            List<PaddleOcr.Line> kept = new List<PaddleOcr.Line>();
            foreach (PaddleOcr.Line line in engine.Read(image))
            {
                if (line.Score >= MinScore) kept.Add(line);
                else if (line.Text.Length >= 3)
                    target.Doubts.Add(kind + " : « " + line.Text + " » lecture peu sûre (" + line.Score.ToString("0.00") + ")");
            }

            // Rangees : morceaux a la meme hauteur, de gauche a droite ; une rangee = une ligne de texte.
            kept.Sort(delegate(PaddleOcr.Line a, PaddleOcr.Line b) { return CenterY(a).CompareTo(CenterY(b)); });
            List<List<PaddleOcr.Line>> rows = new List<List<PaddleOcr.Line>>();
            foreach (PaddleOcr.Line line in kept)
            {
                List<PaddleOcr.Line> row = rows.Count > 0 ? rows[rows.Count - 1] : null;
                if (row != null && Math.Abs(CenterY(line) - CenterY(row[0])) < Math.Min(line.Box.Height, row[0].Box.Height) * 0.5)
                    row.Add(line);
                else
                    rows.Add(new List<PaddleOcr.Line> { line });
            }

            List<Word> words = new List<Word>();
            List<string> lines = new List<string>();
            foreach (List<PaddleOcr.Line> row in rows)
            {
                row.Sort(delegate(PaddleOcr.Line a, PaddleOcr.Line b) { return a.Box.X.CompareTo(b.Box.X); });
                List<string> texts = new List<string>();
                foreach (PaddleOcr.Line part in row)
                {
                    texts.Add(part.Text);
                    // Un morceau peut contenir plusieurs mots : leur place est estimee d'apres leur rang dans le texte.
                    double width = (double)part.Box.Width / part.Text.Length;
                    int index = 0;
                    foreach (string token in part.Text.Split(' '))
                    {
                        if (token.Length > 0)
                        {
                            words.Add(new Word { Text = token, Line = lines.Count, X = part.Box.X + index * width,
                                Y = part.Box.Y, W = token.Length * width, H = part.Box.Height });
                        }
                        index += token.Length + 1;
                    }
                }
                lines.Add(string.Format("[{0,4},{1,4}] {2}", row[0].Box.X, row[0].Box.Y, string.Join(" ", texts.ToArray())));
            }

            Reading read = new Reading();
            Parse(read, words, lines, image, name);
            Merge(target, read, read.Level, read.Omega);
            target.Unlocked.AddRange(read.Unlocked);
            target.ChatLines.AddRange(read.ChatLines);
            if (detail != null)
            {
                detail.AppendLine("--- " + kind + " " + image.Width + "x" + image.Height + " lue par PP-OCRv5 en "
                    + clock.ElapsedMilliseconds + " ms");
                foreach (string line in lines) detail.AppendLine(line);
            }
        }

        private static double CenterY(PaddleOcr.Line line)
        {
            return line.Box.Y + line.Box.Height / 2.0;
        }

        // ---------- Lecture a plusieurs tailles et vote ----------

        private static readonly double[] VoteScales = { 1, 1.5, 2, 2.5, 3, 4 };

        // Texte lu a chaque taille, pour les essais sur des captures seulement (null en jeu).
        private static StringBuilder detail;

        // Une lecture par taille (x1, x2, x3), tant que l'image agrandie reste dans la limite du moteur.
        private static List<Reading> ReadScaled(Bitmap image, string name)
        {
            List<Reading> reads = new List<Reading>();
            long max = OcrEngine.MaxImageDimension;
            foreach (double scale in VoteScales)
            {
                if (scale > 1 && Math.Max(image.Width, image.Height) * scale > max) break;
                List<Word> words;
                List<string> lines;
                System.Diagnostics.Stopwatch clock = System.Diagnostics.Stopwatch.StartNew();
                if (scale == 1)
                {
                    Recognize(image, out words, out lines, 1);
                }
                else
                {
                    using (Bitmap big = Enlarge(image, scale)) Recognize(big, out words, out lines, scale);
                }
                Reading read = new Reading();
                Parse(read, words, lines, image, name);
                reads.Add(read);
                if (detail != null)
                {
                    detail.AppendLine("--- " + image.Width + "x" + image.Height + " lue x" + scale + " en "
                        + clock.ElapsedMilliseconds + " ms");
                    foreach (string line in lines) detail.AppendLine(line);
                }
            }
            return reads;
        }

        // Mots lus par la reconnaissance de Windows sur une image entiere (reperes de l'atelier de forgemagie).
        public static List<KeyValuePair<string, RectangleF>> WindowsWords(Bitmap image)
        {
            List<Word> words;
            List<string> lines;
            Recognize(image, out words, out lines, 1);
            List<KeyValuePair<string, RectangleF>> result = new List<KeyValuePair<string, RectangleF>>();
            foreach (Word word in words)
            {
                result.Add(new KeyValuePair<string, RectangleF>(word.Text, new RectangleF((float)word.X, (float)word.Y, (float)word.W, (float)word.H)));
            }
            return result;
        }

        // PP-OCRv5, s'il est disponible (null sinon).
        public static PaddleOcr PaddleEngine()
        {
            return Paddle();
        }

        // Lignes lues par la reconnaissance de Windows a une taille donnee (essai --essai-ocr).
        public static List<string> RawLines(Bitmap image, double scale)
        {
            List<Word> words;
            List<string> lines;
            if (scale == 1) Recognize(image, out words, out lines, 1);
            else using (Bitmap big = Enlarge(image, scale)) Recognize(big, out words, out lines, scale);
            return lines;
        }

        private static Bitmap Enlarge(Bitmap image, double scale)
        {
            Bitmap big = new Bitmap((int)Math.Round(image.Width * scale), (int)Math.Round(image.Height * scale), PixelFormat.Format32bppArgb);
            using (Graphics graphics = Graphics.FromImage(big))
            using (ImageAttributes edges = new ImageAttributes())
            {
                graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
                graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
                edges.SetWrapMode(WrapMode.TileFlipXY);   // pas de liseré clair sur les bords
                graphics.DrawImage(image, new Rectangle(0, 0, big.Width, big.Height),
                    0, 0, image.Width, image.Height, GraphicsUnit.Pixel, edges);
            }
            return big;
        }

        // Garde ce que les lectures confirment (au moins deux identiques, aucune contraire) ; note le reste.
        // Une seule lecture (zone trop grande pour etre agrandie) est gardee telle quelle, comme avant.
        private static void Vote(Reading target, List<Reading> reads, string kind)
        {
            if (reads.Count == 0) return;
            if (reads.Count == 1)
            {
                Merge(target, reads[0], reads[0].Level, reads[0].Omega);
                target.Unlocked.AddRange(reads[0].Unlocked);
                target.ChatLines.AddRange(reads[0].ChatLines);
                return;
            }
            List<int> levels = new List<int>(), omegas = new List<int>();
            foreach (Reading read in reads)
            {
                levels.Add(read.Level);
                omegas.Add(read.Omega);
            }
            int level = Agreed(levels), omega = Agreed(omegas);
            if (level == 0 && levels.Exists(delegate(int v) { return v > 0; }))
                target.Doubts.Add(kind + " : niveau " + Join(levels));
            if (omega == 0 && omegas.Exists(delegate(int v) { return v > 0; }))
                target.Doubts.Add(kind + " : oméga " + Join(omegas));
            // L'omega fixe le niveau a 200 : sans omega confirme, ce 200 ne vaut rien.
            if (omega == 0 && level == 200 && omegas.Exists(delegate(int v) { return v > 0; })) level = 0;
            Reading source = reads.Find(delegate(Reading r) { return r.Level == level && r.Omega == omega; });
            if (level > 0 || omega > 0)
            {
                Merge(target, source ?? reads[0], level, omega);
            }

            foreach (string text in Confirmed(reads, delegate(Reading r) { return r.Unlocked; }, target, kind, false))
                target.Unlocked.Add(text);
            foreach (string text in Confirmed(reads, delegate(Reading r) { return r.ChatLines; }, target, kind, true))
                target.ChatLines.Add(text);
        }

        private static void Merge(Reading target, Reading source, int level, int omega)
        {
            if (level > 0) target.Level = level;
            if (omega > 0) target.Omega = omega;
            if (level > 0 || omega > 0) target.LevelSource = source.LevelSource;
        }

        // Valeur donnee par au moins deux lectures, aucune ne disant autre chose (0 = « rien lu ») ; sinon 0.
        private static int Agreed(List<int> values)
        {
            int found = 0, count = 0;
            foreach (int value in values)
            {
                if (value <= 0) continue;
                if (found == 0) found = value;
                else if (value != found) return 0;
                count++;
            }
            return count >= 2 ? found : 0;
        }

        private static string Join(List<int> values)
        {
            List<string> parts = values.ConvertAll(delegate(int v) { return v > 0 ? v.ToString() : "-"; });
            return string.Join(" / ", parts.ToArray());
        }

        // Textes donnes par au moins deux lectures, compares sur leurs lettres et chiffres seulement (« ] » lu
        // « ) » ne compte pas, « Osmalle » contre « Osmalie » si) ; la forme gardee est la plus souvent lue. Ceux
        // qu'une seule lecture donne sont notes (pour le chat, seulement ceux qui parlent de progression).
        private static List<string> Confirmed(List<Reading> reads, Converter<Reading, List<string>> pick,
            Reading target, string kind, bool chat)
        {
            Dictionary<string, int> counts = new Dictionary<string, int>();
            Dictionary<string, Dictionary<string, int>> forms = new Dictionary<string, Dictionary<string, int>>();
            List<string> order = new List<string>();
            foreach (Reading read in reads)
            {
                HashSet<string> once = new HashSet<string>();
                foreach (string text in pick(read))
                {
                    string key = VoteKey(text);
                    if (key.Length == 0 || !once.Add(key)) continue;
                    int n;
                    counts.TryGetValue(key, out n);
                    counts[key] = n + 1;
                    Dictionary<string, int> seen;
                    if (!forms.TryGetValue(key, out seen)) { forms[key] = seen = new Dictionary<string, int>(); order.Add(key); }
                    string form = Spaces(text);
                    seen.TryGetValue(form, out n);
                    seen[form] = n + 1;
                }
            }
            List<string> result = new List<string>();
            foreach (string key in order)
            {
                string best = null;
                int bestCount = 0;
                foreach (KeyValuePair<string, int> form in forms[key])
                {
                    if (form.Value > bestCount) { best = form.Key; bestCount = form.Value; }
                }
                if (counts[key] >= 2) result.Add(best);
                else if (!chat || IsProgressLine(best))
                    target.Doubts.Add(kind + " : « " + best + " » lu une seule fois sur " + reads.Count);
            }
            return result;
        }

        private static string VoteKey(string text)
        {
            StringBuilder key = new StringBuilder();
            foreach (char c in text.ToLowerInvariant())
            {
                if (char.IsLetterOrDigit(c)) key.Append(c);
            }
            return key.ToString();
        }

        private static string Spaces(string text)
        {
            return Regex.Replace(text, @"\s+", " ").Trim();
        }

        private static void FindZones(List<Word> words, List<string> lines, Rectangle bounds, List<Zone> zones)
        {
            // Chat : l'ensemble des lignes qui commencent par une heure.
            Rectangle chat = Rectangle.Empty;
            for (int i = 0; i < lines.Count; i++)
            {
                if (!ChatLine.IsMatch(lines[i].Substring(12))) continue;
                foreach (Word word in words)
                {
                    if (word.Line != i) continue;
                    Rectangle r = new Rectangle((int)word.X, (int)word.Y, (int)word.W + 1, (int)word.H + 1);
                    chat = chat.IsEmpty ? r : Rectangle.Union(chat, r);
                }
            }
            if (!chat.IsEmpty)
            {
                // Large marge : la lecture de l'image entiere (sans agrandissement) rate souvent des lignes ou
                // la fin des lignes en petits caracteres ; la zone, elle, est relue agrandie.
                int width = Math.Max(chat.Width + 400, bounds.Width * 2 / 5);
                chat = new Rectangle(chat.X - 40, chat.Y - 60, width + 40, chat.Height + 84);
                Add(zones, "chat", chat, bounds);
            }

            // Notification de succes : elle ne reste que quelques secondes, sa place est retenue (ScreenWatcher).
            foreach (Word word in words)
            {
                if (IsToastAnchor(words, word))
                {
                    // Au plus juste dans la notification (opaque) : le decor anime autour ne doit pas compter.
                    Add(zones, "notification", new Rectangle((int)word.X - 60, (int)word.Y - 10, 300, (int)word.H * 3 + 14), bounds);
                }
            }

            // Barre d'XP (« NIV. 152 ») et fiche Caracteristiques (« OMÉGA 152 | ENUTROF »).
            foreach (Word word in words)
            {
                if ((word.Text == "NIV" || word.Text == "NIV.") && !ProfessionAbove(words, word))
                {
                    Add(zones, "xp", new Rectangle((int)word.X - 20, (int)word.Y - 14, 200, (int)word.H + 28), bounds);
                }
                if ((word.Text == "OMEGA" || word.Text == "OMÉGA" || word.Text == "NIVEAU") && ClassOnRow(words, word))
                {
                    Add(zones, "fiche", new Rectangle((int)word.X - 20, (int)word.Y - 20, 420, (int)word.H + 40), bounds);
                }
            }
        }

        private static void Add(List<Zone> zones, string kind, Rectangle rect, Rectangle bounds)
        {
            rect.Intersect(bounds);
            if (rect.Width < 20 || rect.Height < 10) return;
            zones.Add(new Zone { Kind = kind, Rect = rect });
        }

        private static readonly Regex ChatLine =
            new Regex(@"^.{0,5}?[\[(]?\s*[CI]?\d{1,2}\s*[:.]?\s*\d{2}\s*[\]1l)]\]?\s*\|?\s*(.+)$");

        // Essai hors jeu : « Dofuxya.exe --essai-lecture sortie.txt image1.png image2.png… ».
        public static void TestFiles(string[] args)
        {
            StringBuilder report = new StringBuilder();
            detail = new StringBuilder();
            detail.AppendLine("Moteur des zones : " + Engine);
            for (int i = 2; i < args.Length; i++)
            {
                detail.AppendLine("=== " + System.IO.Path.GetFileName(args[i]));
                Reading reading = new Reading();
                reading.At = DateTime.Now;
                using (Bitmap source = new Bitmap(args[i]))
                using (Bitmap image = new Bitmap(source.Width, source.Height, PixelFormat.Format32bppArgb))
                {
                    using (Graphics graphics = Graphics.FromImage(image)) graphics.DrawImage(source, 0, 0, source.Width, source.Height);
                    ReadFull(reading, image, System.IO.Path.GetFileNameWithoutExtension(args[i]), new List<Zone>());
                }
                report.AppendLine(System.IO.Path.GetFileName(args[i]) + " : " + reading.Summary()
                    + (reading.Note.Length > 0 ? " [" + reading.Note + "]" : ""));
                if (reading.XpOmega > 0) report.AppendLine("  barre d'XP d'un perso oméga : " + reading.XpOmega);
                foreach (string doubt in reading.Doubts) report.AppendLine("  écarté : " + doubt);
                foreach (string unlocked in reading.Unlocked) report.AppendLine("  récompense de succès : " + unlocked);
                foreach (string line in reading.ChatLines)
                {
                    string achievement = UnlockedAchievement(line);
                    int value;
                    bool omega;
                    string quest = CompletedQuest(line);
                    if (achievement != null) report.AppendLine("  succès débloqué : " + achievement);
                    else if (quest != null) report.AppendLine("  quête terminée : " + quest);
                    else
                    {
                        Match level = LevelUp.Match(line);
                        if (level.Success && LevelUpOf(line, level.Groups[1].Value, out value, out omega))
                            report.AppendLine("  " + (omega ? "oméga " : "niveau ") + value + " (" + level.Groups[1].Value + ")");
                    }
                }
            }
            System.IO.File.WriteAllText(args[1], report.ToString(), Encoding.UTF8);
            // Detail des lectures a chaque taille (« sortie.detail.txt »), pour regler la lecture.
            System.IO.File.WriteAllText(System.IO.Path.ChangeExtension(args[1], ".detail.txt"), detail.ToString(), Encoding.UTF8);
            detail = null;
        }

        // ---------- Capture ----------

        [DllImport("user32.dll")]
        private static extern bool PrintWindow(IntPtr hWnd, IntPtr hdc, uint flags);

        [DllImport("user32.dll")]
        private static extern bool GetClientRect(IntPtr hWnd, out Native.RECT rect);

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT
        {
            public int X;
            public int Y;
        }

        [DllImport("user32.dll")]
        private static extern bool ClientToScreen(IntPtr hWnd, ref POINT point);

        private const uint PW_CLIENTONLY = 1;
        private const uint PW_RENDERFULLCONTENT = 2;

        // Zone client de la fenetre, meme cachee derriere une autre ; sinon, l'ecran a son
        // emplacement si elle est au premier plan. null si l'image reste noire.
        private static Bitmap Capture(IntPtr hWnd)
        {
            Native.RECT client;
            if (!GetClientRect(hWnd, out client)) return null;
            int width = client.Right - client.Left;
            int height = client.Bottom - client.Top;
            if (width < 100 || height < 100) return null;

            Bitmap image = new Bitmap(width, height, PixelFormat.Format32bppArgb);
            using (Graphics graphics = Graphics.FromImage(image))
            {
                IntPtr hdc = graphics.GetHdc();
                try
                {
                    PrintWindow(hWnd, hdc, PW_CLIENTONLY | PW_RENDERFULLCONTENT);
                }
                finally
                {
                    graphics.ReleaseHdc(hdc);
                }
            }
            if (!IsBlack(image)) return image;

            if (Native.GetForegroundWindow() == hWnd)
            {
                POINT origin = new POINT();
                ClientToScreen(hWnd, ref origin);
                using (Graphics graphics = Graphics.FromImage(image))
                {
                    graphics.CopyFromScreen(origin.X, origin.Y, 0, 0, new Size(width, height));
                }
                if (!IsBlack(image)) return image;
            }
            image.Dispose();
            return null;
        }

        // Zone client entiere (area vide) ou partie de la fenetre au premier plan, copiee depuis
        // l'ecran (rapide) ; PrintWindow en secours pour la fenetre entiere.
        public static Bitmap CaptureArea(IntPtr hWnd, Rectangle area)
        {
            Native.RECT client;
            if (!GetClientRect(hWnd, out client)) return null;
            if (area.IsEmpty) area = new Rectangle(0, 0, client.Right - client.Left, client.Bottom - client.Top);
            if (area.Width < 20 || area.Height < 10) return null;
            if (Native.GetForegroundWindow() != hWnd) return area.X == 0 && area.Y == 0 ? Capture(hWnd) : null;
            POINT origin = new POINT();
            ClientToScreen(hWnd, ref origin);
            Bitmap image = new Bitmap(area.Width, area.Height, PixelFormat.Format32bppArgb);
            using (Graphics graphics = Graphics.FromImage(image))
            {
                graphics.CopyFromScreen(origin.X + area.X, origin.Y + area.Y, 0, 0, area.Size);
            }
            return image;
        }

        public static Size ClientSize(IntPtr hWnd)
        {
            Native.RECT client;
            return GetClientRect(hWnd, out client) ? new Size(client.Right - client.Left, client.Bottom - client.Top) : Size.Empty;
        }

        // Dessine la fenetre, meme cachee, dans un contexte deja pret (voir ToastWatcher).
        public static bool Draw(IntPtr hWnd, IntPtr hdc)
        {
            return PrintWindow(hWnd, hdc, PW_CLIENTONLY | PW_RENDERFULLCONTENT);
        }

        // Fenetre entiere, meme cachee derriere une autre (PrintWindow) ; null si l'image reste noire.
        public static Bitmap CaptureWindow(IntPtr hWnd)
        {
            return Native.IsIconic(hWnd) ? null : Capture(hWnd);
        }

        // Les quatre coins d'une fenetre (taille proportionnelle a la fenetre, 460 x 220 a 2560 px de large).
        public static Rectangle[] Corners(int width, int height)
        {
            double scale = Math.Max(0.5, width / 2560.0);
            int w = Math.Min(width / 2, (int)(460 * scale)), h = Math.Min(height / 2, (int)(220 * scale));
            return new[]
            {
                new Rectangle(0, 0, w, h), new Rectangle(width - w, 0, w, h),
                new Rectangle(0, height - h, w, h), new Rectangle(width - w, height - h, w, h),
            };
        }

        // Part de pixels jaune vif (fond de la notification de succes), un point sur trois.
        public static double YellowShare(Bitmap image)
        {
            Rectangle area = new Rectangle(0, 0, image.Width, image.Height);
            BitmapData data = image.LockBits(area, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            byte[] row = new byte[data.Stride];
            int yellow = 0, total = 0;
            for (int y = 0; y < image.Height; y += 3)
            {
                Marshal.Copy(new IntPtr(data.Scan0.ToInt64() + (long)y * data.Stride), row, 0, row.Length);
                for (int x = 0; x < image.Width; x += 3)
                {
                    int i = x * 4;
                    int b = row[i], g = row[i + 1], r = row[i + 2];
                    total++;
                    if (r > 215 && g > 150 && b < 110 && r - b > 130) yellow++;
                }
            }
            image.UnlockBits(data);
            return total == 0 ? 0 : (double)yellow / total;
        }

        // Empreinte grossiere d'une image (une luminosite sur 16 tous les 4 pixels) pour voir si
        // elle a change, sans reconnaissance de texte.
        public static byte[] Signature(Bitmap image)
        {
            Rectangle area = new Rectangle(0, 0, image.Width, image.Height);
            BitmapData data = image.LockBits(area, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            byte[] row = new byte[data.Stride];
            byte[] samples = new byte[((image.Height + 3) / 4) * ((image.Width + 3) / 4)];
            int n = 0;
            for (int y = 0; y < image.Height; y += 4)
            {
                Marshal.Copy(new IntPtr(data.Scan0.ToInt64() + (long)y * data.Stride), row, 0, row.Length);
                for (int x = 0; x < image.Width; x += 4)
                {
                    int i = x * 4;
                    samples[n++] = (byte)((row[i] + row[i + 1] * 2 + row[i + 2]) / 64);
                }
            }
            image.UnlockBits(data);
            return samples;
        }

        // Vrai si deux empreintes different sur plus de 1 % des points.
        public static bool Differs(byte[] a, byte[] b)
        {
            if (a == null || b == null || a.Length != b.Length) return true;
            int changed = 0;
            for (int i = 0; i < a.Length; i++)
            {
                if (a[i] != b[i]) changed++;
            }
            return changed * 100 > a.Length;
        }

        private static bool IsBlack(Bitmap image)
        {
            for (int i = 1; i < 12; i++)
            {
                for (int j = 1; j < 12; j++)
                {
                    Color c = image.GetPixel(image.Width * i / 12, image.Height * j / 12);
                    if (c.R + c.G + c.B > 30) return false;
                }
            }
            return true;
        }

        // ---------- Reconnaissance de texte ----------

        private static T Wait<T>(Windows.Foundation.IAsyncOperation<T> operation)
        {
            while (operation.Status == Windows.Foundation.AsyncStatus.Started) Thread.Sleep(3);
            return operation.GetResults();
        }

        // scale : facteur d'agrandissement de l'image lue ; positions ramenees a l'image d'origine.
        private static void Recognize(Bitmap image, out List<Word> words, out List<string> lines, double scale)
        {
            if (engine == null)
            {
                engine = OcrEngine.TryCreateFromLanguage(new Language("fr-FR"))
                    ?? OcrEngine.TryCreateFromUserProfileLanguages();
                if (engine == null) throw new InvalidOperationException(
                    "reconnaissance de texte indisponible (langue française absente de Windows)");
            }
            Rectangle area = new Rectangle(0, 0, image.Width, image.Height);
            BitmapData data = image.LockBits(area, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            byte[] pixels = new byte[data.Stride * image.Height];
            Marshal.Copy(data.Scan0, pixels, 0, pixels.Length);
            image.UnlockBits(data);
            for (int i = 3; i < pixels.Length; i += 4) pixels[i] = 255;

            Windows.Storage.Streams.IBuffer buffer =
                Windows.Security.Cryptography.CryptographicBuffer.CreateFromByteArray(pixels);
            SoftwareBitmap bitmap = SoftwareBitmap.CreateCopyFromBuffer(buffer, BitmapPixelFormat.Bgra8,
                image.Width, image.Height, BitmapAlphaMode.Premultiplied);
            OcrResult result = Wait(engine.RecognizeAsync(bitmap));

            words = new List<Word>();
            lines = new List<string>();
            int index = 0;
            foreach (OcrLine line in result.Lines)
            {
                Windows.Foundation.Rect first = line.Words[0].BoundingRect;
                lines.Add(string.Format("[{0,4},{1,4}] {2}", (int)(first.X / scale), (int)(first.Y / scale), line.Text));
                foreach (OcrWord word in line.Words)
                {
                    Windows.Foundation.Rect r = word.BoundingRect;
                    words.Add(new Word { Text = word.Text, Line = index, X = r.X / scale, Y = r.Y / scale,
                        W = r.Width / scale, H = r.Height / scale });
                }
                index++;
            }
        }

        // ---------- Interpretation ----------

        private static void Parse(Reading reading, List<Word> words, List<string> lines, Bitmap image, string name)
        {
            // Fiche Caracteristiques : « OMÉGA 152 | ENUTROF » ou « NIVEAU 152 | SRAM » (en capitales,
            // ce qui l'ecarte du « Niveau 160 » de la zone).
            foreach (Word word in words)
            {
                bool omega = word.Text == "OMEGA" || word.Text == "OMÉGA";
                bool level = word.Text == "NIVEAU";
                if ((!omega && !level) || !ClassOnRow(words, word)) continue;
                int value = NumberRightOf(words, word, 160);
                if (value <= 0) continue;
                if (omega) reading.Omega = value;
                else if (value <= 200) reading.Level = value;
                reading.LevelSource = "fiche";
            }

            // Fenetre de passage de niveau : bandeau « NIVEAU 2 » au-dessus du bouton « CARACTÉRISTIQUES ».
            foreach (Word word in words)
            {
                bool omega = word.Text == "OMEGA" || word.Text == "OMÉGA";
                if (word.Text != "NIVEAU" && !omega) continue;
                bool popup = false;
                foreach (Word other in words)
                {
                    if ((other.Text == "CARACTÉRISTIQUES" || other.Text == "CARACTERISTIQUES" || other.Text == "AUGMENTATIONS")
                        && other.Y > word.Y && other.Y - word.Y < 320 && Math.Abs(other.X - word.X) < 300) popup = true;
                }
                if (!popup) continue;
                int value = NumberRightOf(words, word, 120);
                if (omega && value > 0 && value > reading.Omega) { reading.Omega = value; reading.LevelSource = "popup"; }
                else if (!omega && value > 0 && value <= 200 && value > reading.Level) { reading.Level = value; reading.LevelSource = "popup"; }
            }

            // Notification « SUCCÈS DÉVERROUILLÉ ! » avec le nom du succes juste dessous.
            foreach (Word anchor in words)
            {
                if (!IsToastAnchor(words, anchor)) continue;
                List<Word> below = new List<Word>();
                Word first = null;
                foreach (Word other in words)
                {
                    if (other.Y <= anchor.Y + anchor.H * 0.6 || other.Y > anchor.Y + anchor.H * 3) continue;
                    if (other.X < anchor.X - 30 || other.X > anchor.X + 420) continue;
                    if (first == null || other.Y < first.Y) first = other;
                    below.Add(other);
                }
                if (first == null) continue;
                List<Word> row = below.FindAll(delegate(Word w) { return SameRow(w, first); });
                row.Sort(delegate(Word a, Word b) { return a.X.CompareTo(b.X); });
                StringBuilder label = new StringBuilder();
                foreach (Word part in row) label.Append(label.Length > 0 ? " " : "").Append(part.Text);
                // Nom long passe a la ligne : « Échos Hiératiques » puis « (Aventure) » juste dessous.
                Word next = null;
                foreach (Word other in words)
                {
                    if (other.Y <= first.Y + first.H * 0.6 || other.Y > first.Y + first.H * 2.2) continue;
                    if (other.X < anchor.X - 30 || other.X > anchor.X + 420) continue;
                    if (next == null || other.Y < next.Y || (SameRow(other, next) && other.X < next.X)) next = other;
                }
                if (next != null && next.Text.StartsWith("("))
                {
                    List<Word> more = below.FindAll(delegate(Word w) { return SameRow(w, next); });
                    if (more.Count == 0) more.Add(next);
                    more.Sort(delegate(Word a, Word b) { return a.X.CompareTo(b.X); });
                    foreach (Word part in more) label.Append(' ').Append(part.Text);
                }
                if (label.Length > 1) reading.Unlocked.Add(label.ToString());
            }

            // Fenetre des recompenses de succes : « Temple Céleste … Exploration », puis « RÉCUPÉRER » dessous.
            foreach (Word category in words)
            {
                string normalized = Normalize(category.Text);
                if (Array.IndexOf(Categories, normalized) < 0) continue;
                bool reward = false;
                foreach (Word other in words)
                {
                    string text = Normalize(other.Text);
                    if ((text == "recuperer" || text == "xp") && other.Y > category.Y && other.Y - category.Y < 90
                        && Math.Abs(other.X - category.X) < 200) reward = true;
                }
                if (!reward) continue;
                List<Word> title = new List<Word>();
                foreach (Word other in words)
                {
                    if (other != category && SameRow(other, category) && other.Right < category.X - 30
                        && category.X - other.X < 700) title.Add(other);
                }
                if (title.Count == 0) continue;
                title.Sort(delegate(Word a, Word b) { return a.X.CompareTo(b.X); });
                StringBuilder label = new StringBuilder();
                foreach (Word part in title) label.Append(label.Length > 0 ? " " : "").Append(part.Text);
                reading.Unlocked.Add(label + GameWindow.CategoryMark + category.Text);
            }

            // Barre d'XP : « NIV. 152 » (sans omega ; l'omega y est une icone, pas lue).
            if (reading.Level == 0 && reading.Omega == 0)
            {
                foreach (Word word in words)
                {
                    if ((word.Text != "NIV" && word.Text != "NIV.") || ProfessionAbove(words, word)) continue;
                    int value = NumberRightOf(words, word, 120);
                    if (value > 0 && value <= 200) { reading.Level = value; reading.LevelSource = "xp"; }
                }
            }

            // L'omega n'est pris que la ou il est ecrit en toutes lettres (fiche, fenetre de passage,
            // chat) : un nombre sur fond dore ou une icone mal lue donnaient des omegas inventes.
            if (reading.Omega > 0) reading.Level = 200;

            // Barre d'XP d'un perso omega : « XP ▬▬ Ω 125 », le nombre sur une pastille doree tout en bas de la
            // fenetre. Garde a part (XpOmega), pour relier la fenetre au bon perso du site seulement.
            foreach (Word word in words)
            {
                if (word.Y < image.Height * 0.9) continue;
                int value;
                if (!int.TryParse(word.Text, out value) || value <= 0 || value > 9999) continue;
                if (GoldShare(image, word) < 0.2) continue;
                // La lecture de l'image entiere confond des chiffres (143 lu 145) : la pastille seule est relue
                // par PP-OCRv5, et gardee seulement si cette lecture est sure.
                int confirmed = ReadBadge(image, word);
                if (confirmed > 0) reading.XpOmega = confirmed;
            }

            // Chat : lignes commencant par une heure (« [17:28] … », souvent mal lue : « [17:281 »).
            foreach (string line in lines)
            {
                Match chat = ChatLine.Match(line.Substring(12));
                if (chat.Success) reading.ChatLines.Add(chat.Groups[1].Value.Trim());
            }
        }

        // Messages du chat sur la progression du perso de la fenetre :
        // « Succès déverrouillé : [Bord de la forêt maléfique] » (ceux des autres joueurs s'ecrivent
        // « X a déverrouillé le succès [Y] » et ne correspondent pas) ;
        // « Osmalie vient de passer au niveau 92. » ou « Osmalie vient de passer Oméga 45. ».
        private static readonly Regex OwnAchievement = new Regex(
            @"succ\S{0,2}s\s+d\S{0,2}v\S{0,2}rrouill\S{0,2}\s*:?\s*\[([^\]]+)", RegexOptions.IgnoreCase);
        // Annonce pour un autre perso (groupe, guilde) : « Bloodesh a déverrouillé le succès [Y] », lue avec du bruit
        // (« Neaze a 1 déverrouillé », « Evalyricsa déverrouillé », « , Anthyze : α déverrouillé »). Groupe 1 : ce
        // qui precede « déverrouillé » (le nom s'y cherche), groupe 2 : le nom du succes.
        private static readonly Regex OtherAchievement = new Regex(
            @"^(.{2,40}?)\s*d\S{0,2}v\S{0,2}rrouill\S{0,3}\s+(?:\S{1,2}\s+)?l\S{0,2}s?\s+succ\S{0,3}\s*\S?\s*\[([^\]]+)",
            RegexOptions.IgnoreCase);
        private static readonly Regex LevelUp = new Regex(
            @"(\S+)\s+vient\s+de\s+passer\s+(?:au\s+niveau\s*:?\s*)?(om\S{0,2}ga\s*:?\s*)?(\d{1,4})", RegexOptions.IgnoreCase);

        // Quete terminee par le perso de la fenetre : message du jeu pour soi seul, en debut de ligne,
        // « Quête terminée : La fureur de la protectrice » (vu le 08/12/2026). Les autres messages sur les
        // quetes (« Quête mise à jour : », « Nouvelle quête : ») et ceux des autres joueurs ne comptent pas.
        // Lecture tolerante (« ferminée », deux-points perdu) ; un nombre lu a la suite (autre zone de
        // l'ecran, « … protectrice 4243 ») est retire.
        private static readonly Regex QuestDone = new Regex(
            @"^\W{0,3}qu\S{0,2}te\s+\S{0,2}ermin(?:ée|ee|é|e)?s?\s*:?\s*(.{2,120}?)(?:\s+[\d\s]+)?\s*\.?\s*$",
            RegexOptions.IgnoreCase);

        // Nom de la quete terminee par le perso de la fenetre, ou null.
        public static string CompletedQuest(string line)
        {
            Match match = QuestDone.Match(line);
            return match.Success ? match.Groups[1].Value.Trim() : null;
        }

        // Nom du succes debloque par le perso de la fenetre, ou null.
        public static string UnlockedAchievement(string line)
        {
            Match match = OwnAchievement.Match(line);
            return match.Success ? ClosedName(line, match.Groups[1]) : null;
        }

        // Nom entre crochets d'une ligne du chat. Le crochet fermant est souvent lu « ) » ou « | » (sans parenthese
        // ouvrante dans le nom). Sans aucun signe de fin, la ligne est coupee au bord du chat
        // (« [Échos Hiératiques (Aventu ») : le nom est rendu termine par « … », que GameWindow.AddUnlocked refuse
        // (« Échos Hiératiques » est aussi le nom d'un autre succes, celui du mode normal).
        private static readonly Regex NameTail = new Regex(@"^(.*?[\)\|])[\s\.\d\W]*$");

        private static string ClosedName(string line, Group group)
        {
            string name = group.Value.Trim();
            int end = group.Index + group.Length;
            if (end >= line.Length || line[end] != ']')
            {
                Match tail = NameTail.Match(name);
                if (!tail.Success) return name.Length > 0 ? name + "…" : null;
                name = tail.Groups[1].Value.TrimEnd();
            }
            if ((name.EndsWith(")") && name.IndexOf('(') < 0) || name.EndsWith("|")) name = name.Substring(0, name.Length - 1).TrimEnd();
            return name.Length > 0 ? name : null;
        }

        // Annonce d'un succes pour un perso nomme : le debut de ligne (ou chercher le nom) et le succes, ou null.
        public static string OtherUnlocked(string line, out string before)
        {
            before = null;
            Match match = OtherAchievement.Match(line);
            if (!match.Success) return null;
            before = match.Groups[1].Value;
            return ClosedName(line, match.Groups[2]);
        }

        // Passage de niveau ou d'omega annonce dans le chat : le nom lu et la valeur, ou false.
        public static bool LevelUpAny(string line, out string name, out int value, out bool omega)
        {
            name = null;
            value = 0;
            omega = false;
            Match match = LevelUp.Match(line);
            if (!match.Success) return false;
            name = match.Groups[1].Value;
            omega = match.Groups[2].Success;
            return int.TryParse(match.Groups[3].Value, out value) && value > 0;
        }

        // Passage de niveau du perso nomme : renvoie true et la valeur (omega ou niveau).
        public static bool LevelUpOf(string line, string name, out int value, out bool omega)
        {
            value = 0;
            omega = false;
            Match match = LevelUp.Match(line);
            if (!match.Success || ChatKey(match.Groups[1].Value) != ChatKey(name)) return false;
            omega = match.Groups[2].Success;
            return int.TryParse(match.Groups[3].Value, out value) && value > 0;
        }

        // Ligne du chat qui parle d'un succes, d'une quete, d'un niveau ou de l'omega.
        public static bool IsProgressLine(string line)
        {
            string lower = line.ToLowerInvariant();
            return lower.Contains("succès") || lower.Contains("succes") || lower.Contains("niveau")
                || lower.Contains("oméga") || lower.Contains("omega") || lower.Contains("quête")
                || lower.Contains("quete");
        }

        // Forme comparable d'une ligne du chat (la lecture varie un peu d'une capture a l'autre).
        public static string ChatKey(string line)
        {
            StringBuilder key = new StringBuilder();
            foreach (char c in line.ToLowerInvariant())
            {
                if (char.IsLetter(c)) key.Append(c);
            }
            return key.ToString();
        }

        // « SUCCÈS » en capitales suivi de « DÉVERROUILLÉ » sur la meme ligne (notification du jeu).
        private static bool IsToastAnchor(List<Word> words, Word anchor)
        {
            if (anchor.Text != "SUCCÈS" && anchor.Text != "SUCCES") return false;
            foreach (Word other in words)
            {
                if (SameRow(other, anchor) && other.X > anchor.X && other.X - anchor.Right < 40
                    && Normalize(other.Text) == "deverrouille") return true;
            }
            return false;
        }

        // « NIV. 200 » d'un metier (fenetre de forgemagie : « JOAILLOMAGE » juste au-dessus), pas du perso.
        private static bool ProfessionAbove(List<Word> words, Word anchor)
        {
            foreach (Word word in words)
            {
                if (word.CenterY >= anchor.CenterY || anchor.CenterY - word.CenterY > anchor.H * 2.5) continue;
                if (Math.Abs(word.X - anchor.X) > anchor.H * 2) continue;
                string text = word.Text.ToUpperInvariant();
                if (text == word.Text && (text.EndsWith("MAGE") || text.EndsWith("MAGIE"))) return true;
            }
            return false;
        }

        private static bool ClassOnRow(List<Word> words, Word anchor)
        {
            foreach (Word word in words)
            {
                if (!SameRow(word, anchor) || word.X < anchor.X || word.X - anchor.Right > 400) continue;
                string normalized = Normalize(word.Text);
                foreach (string cls in Classes)
                {
                    // Le nom peut etre coupe par le panneau (« FORGELAN »).
                    if (normalized == cls || (normalized.Length >= 4 && cls.StartsWith(normalized))) return true;
                }
            }
            return false;
        }

        private static int NumberRightOf(List<Word> words, Word anchor, double maxGap)
        {
            Word best = null;
            foreach (Word word in words)
            {
                if (word == anchor || !SameRow(word, anchor) || word.X < anchor.Right - 2) continue;
                if (word.X - anchor.Right > maxGap) continue;
                if (!Regex.IsMatch(word.Text, @"^\d{1,4}$")) continue;
                if (best == null || word.X < best.X) best = word;
            }
            return best != null ? int.Parse(best.Text) : 0;
        }

        private static bool SameRow(Word a, Word b)
        {
            return Math.Abs(a.CenterY - b.CenterY) < Math.Max(a.H, b.H) * 0.6;
        }

        private static string Normalize(string text)
        {
            string decomposed = text.ToLowerInvariant().Normalize(NormalizationForm.FormD);
            StringBuilder result = new StringBuilder();
            foreach (char c in decomposed)
            {
                if (char.IsLetter(c) && CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)
                {
                    result.Append(c);
                }
            }
            return result.ToString();
        }
    }
}
