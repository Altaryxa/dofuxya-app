using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace DofuxyaManager.Forge
{
    // Une ligne du tableau de l'atelier : « 21 | 35 | 23 Vitalité | -3 | cases de runes ».
    internal sealed class ForgeLine
    {
        public ForgeCatalog.Effect Effect;   // null si le libelle n'est pas reconnu
        public string Label = "";
        public int Value, Min, Max;
        public bool Percent;
        public int? Modif;                   // pastille « -3 » / « +1 » de la derniere passe
        public Rectangle Row;                // rangee entiere (coordonnees de la fenetre)
        // Cases des runes de la ligne, de la plus petite a la plus grosse (simple, Pa, Ra) : coordonnees de la fenetre.
        public Rectangle[] Cells = new Rectangle[0];
        public bool HiddenFromView;          // ligne sortie de la vue (tableau defile) : derniere valeur lue
        public bool BoundsMissing;           // Min ou Max non lu : a reprendre de la lecture precedente ou de l'objet

        public override string ToString()
        {
            return Min + "-" + Max + " " + Value + (Percent ? "%" : "") + " " + Label
                + (Modif.HasValue ? " (" + (Modif.Value > 0 ? "+" : "") + Modif.Value + ")" : "")
                + (Effect == null ? " [libellé inconnu]" : " #" + Effect.Id);
        }
    }

    // Une rangee de l'historique (a gauche du tableau). La plus recente est en bas.
    internal sealed class HistoryRow
    {
        public string Text = "";
        public bool Icon;            // une icone de rune en tete : debut d'une passe
        public double IconShare;     // part de points d'icone dans la colonne des icones (diagnostic)
        public char Color = ' ';     // 'v' vert (succes critique), 'b' blanc (succes neutre), 'r' rouge (echec)
        public int Y;
        public ForgeCatalog.Effect Effect;
        public int Amount;           // valeur signee (-3, 1…) ; 0 pour une rangee de reliquat
        public int Reliquat;         // +1 « + reliquat », -1 « - reliquat », 0 sinon
        public bool Incomplete;      // effet dont le nombre n'a pas ete lu (coop : « -i Dommage ») : jamais devine

        public override string ToString()
        {
            return (Icon ? "◆ " : "  ") + "[" + Color + "] " + Text + "   (" + IconShare.ToString("0.00") + ")";
        }
    }

    // Ce que l'atelier affiche a un instant donne.
    internal sealed class ForgePanel
    {
        public string Profession = "";       // « JOAILLOMAGE »
        public string ItemName = "";         // au-dessus de l'historique, une fois une rune passee
        public double? Reliquat;
        public readonly List<ForgeLine> Lines = new List<ForgeLine>();
        public readonly List<HistoryRow> History = new List<HistoryRow>();
        public bool EmptyHistory;            // « Il n'y a pas d'historique actuellement. »
        public bool Coop;                    // atelier en cooperation (cooperation.py)
        public Rectangle Table;              // zone du tableau (fenetre)
        public readonly List<string> Warnings = new List<string>();
    }

    // Lecture de l'atelier de forgemagie dans une capture de la fenetre du jeu (observation seule). La reconnaissance
    // de Windows trouve les reperes (« Min Max », « Effets / Carac. », « Modif. », « Pa Ra », « reliquat ») ; PP-OCRv5
    // lit le tableau et l'historique. Une ligne ambigue n'est jamais devinee : elle est ecartee et signalee.
    internal static class ForgeReader
    {
        internal sealed class Anchor
        {
            public string Text;
            public RectangleF Box;
            public float CenterX { get { return Box.X + Box.Width / 2; } }
            public float CenterY { get { return Box.Y + Box.Height / 2; } }
        }

        // Geometrie de l'atelier, reperee une fois par la reconnaissance de Windows puis reutilisee a chaque lecture
        // rapide (coordonnees de la fenetre).
        internal sealed class Layout
        {
            public RectangleF Min, Max, Effets, Ra;
            public RectangleF? Modif;
            public float PaX, Step, H, U;
            public Rectangle Table, History, ReliquatZone, Values;
            public Rectangle Chat;           // derniere ligne du chat (messages du jeu sur la forgemagie)
            public bool Coop;                // fenetre de forgemagie en cooperation (« CLIENT »)
            public string Profession = "";
            public Size Client;
            internal List<Anchor> Words;
        }

        // Reperes de l'atelier dans une capture de la fenetre, ou null s'il n'est pas ouvert.
        public static Layout Locate(Bitmap window)
        {
            List<Anchor> words = new List<Anchor>();
            foreach (KeyValuePair<string, RectangleF> w in ScreenReader.WindowsWords(window))
                words.Add(new Anchor { Text = w.Key, Box = w.Value });

            Anchor min = words.Find(delegate(Anchor a) { return a.Text == "Min"; });
            if (min == null) return null;
            Anchor max = SameRow(words, min, "Max");
            Anchor modif = SameRow(words, min, "Modif.") ?? SameRow(words, min, "Modif");
            Anchor ra = SameRow(words, min, "Ra");
            Anchor pa = SameRow(words, min, "Pa") ?? SameRow(words, min, "pa");
            Anchor effets = SameRow(words, min, "Effets");
            if (max == null || ra == null || effets == null) return null;

            Layout layout = new Layout { Words = words, Client = window.Size };
            layout.Min = min.Box;
            layout.Max = max.Box;
            layout.Effets = effets.Box;
            layout.Ra = ra.Box;
            if (modif != null) layout.Modif = modif.Box;
            float h = min.Box.Height, u = ra.CenterX - min.CenterX;
            float step = pa != null ? ra.CenterX - pa.CenterX : u * 0.09f;
            layout.H = h;
            layout.U = u;
            layout.Step = step;
            layout.PaX = pa != null ? pa.CenterX : ra.CenterX - step;

            Anchor job = words.Find(delegate(Anchor a) { return a.Text.Length > 5 && a.Text == a.Text.ToUpperInvariant()
                && (a.Text.EndsWith("MAGE") || a.Text.EndsWith("MAGIE")) && Math.Abs(a.Box.X - min.Box.X + u * 0.42f) < u * 0.2f; });
            if (job != null) layout.Profession = job.Text;
            // Pied de l'historique : « VIDER L'HISTORIQUE », et en cooperation « Sac d'ingrédients » et « Paiement » (cooperation.py :
            // on coupe la zone au-dessus du pied, texte ET image).
            Anchor clear = null;
            foreach (Anchor a in words)
            {
                bool pied = a.Text == "VIDER" || a.Text.StartsWith("Sac", StringComparison.Ordinal) || a.Text.StartsWith("Paiement", StringComparison.Ordinal);
                if (pied && a.Box.Y > min.Box.Y && a.Box.Right < min.Box.X && (clear == null || a.Box.Y < clear.Box.Y)) clear = a;
            }
            layout.Coop = words.Exists(delegate(Anchor a) { return a.Text == "CLIENT"; });

            // Tableau : sous l'en-tete, de « Min » a la colonne Ra.
            int top = (int)(min.Box.Bottom + h * 0.4f);
            int bottom = clear != null ? (int)clear.Box.Y : (int)Math.Min(window.Height, top + u * 1.3f);
            layout.Table = Clip(Rectangle.FromLTRB((int)(min.Box.X - u * 0.06f), top, (int)(ra.Box.Right + step * 0.9f), bottom), window);
            // Colonnes relues a chaque passe : valeur et libelle, pastille « Modif. ».
            int valuesRight = modif != null ? (int)(modif.Box.Right + step * 0.5f) : (int)(layout.PaX - step * 1.6f);
            layout.Values = Clip(Rectangle.FromLTRB((int)(effets.Box.X - step * 0.8f), top, valuesRight, bottom), window);
            // Historique : a gauche du tableau, du nom de l'objet a « VIDER L'HISTORIQUE ».
            layout.History = Clip(Rectangle.FromLTRB((int)(min.Box.X - u * 0.6f), (int)(min.Box.Y - h * 1.6f),
                (int)(min.Box.X - u * 0.065f), clear != null ? (int)(clear.Box.Y - h * 0.3f) : bottom), window);
            // Reliquat : « reliquat : 2,6 » au-dessus du tableau.
            Anchor reliquat = words.Find(delegate(Anchor a) { return a.Text.StartsWith("reliquat", StringComparison.OrdinalIgnoreCase) && a.Box.Y < min.Box.Y; });
            if (reliquat != null)
            {
                layout.ReliquatZone = Clip(Rectangle.FromLTRB((int)(reliquat.Box.X - h * 0.3f), (int)(reliquat.Box.Y - h * 0.6f),
                    (int)(reliquat.Box.Right + h * 5), (int)(reliquat.Box.Bottom + h * 0.6f)), window);
            }
            // Derniere ligne du chat : la plus basse qui commence par une heure (« [20:36] »).
            Anchor lastChat = null;
            foreach (Anchor a in words)
            {
                if (!ChatTime.IsMatch(a.Text)) continue;
                if (lastChat == null || a.Box.Y > lastChat.Box.Y) lastChat = a;
            }
            if (lastChat != null)
            {
                layout.Chat = Clip(Rectangle.FromLTRB((int)(lastChat.Box.X - h * 0.5f), (int)(lastChat.Box.Y - lastChat.Box.Height * 0.6f),
                    (int)(lastChat.Box.X + window.Width * 0.42f), (int)(lastChat.Box.Bottom + lastChat.Box.Height * 0.6f)), window);
            }
            return layout;
        }

        private static readonly Regex ChatTime = new Regex(@"^\[?\d{1,2}:\d{2}[\]1l)]?$");

        // Message du jeu dans la derniere ligne du chat (PP-OCRv5), ou "" s'il n'y a rien de lisible.
        public static string ReadChat(Bitmap window, Layout layout)
        {
            PaddleOcr engine = ScreenReader.PaddleEngine();
            if (engine == null || layout.Chat.Width < 30 || layout.Chat.Height < 8) return "";
            StringBuilder text = new StringBuilder();
            using (Bitmap crop = window.Clone(layout.Chat, PixelFormat.Format24bppRgb))
            {
                foreach (PaddleOcr.Line line in engine.Read(crop, 320)) if (line.Score >= 0.6) text.Append(line.Text).Append(' ');
            }
            return text.ToString().Trim();
        }

        // Lecture complete (reperes, tableau, historique, reliquat) ; null si aucun atelier n'est visible.
        public static ForgePanel Read(Bitmap window)
        {
            Layout layout = Locate(window);
            return layout == null ? null : Read(window, layout);
        }

        // Historique seul (plusieurs runes passees entre deux lectures : il dit lesquelles).
        public static List<HistoryRow> ReadHistoryOnly(Bitmap window, Layout layout)
        {
            ForgePanel panel = new ForgePanel();
            ReadHistory(window, layout.History, panel);
            return panel.History;
        }

        public static ForgePanel Read(Bitmap window, Layout layout)
        {
            ForgePanel panel = new ForgePanel { Profession = layout.Profession, Table = layout.Table, Coop = layout.Coop };
            ReadTable(window, layout, panel);
            ReadHistory(window, layout.History, panel);
            panel.Reliquat = layout.Coop ? ReadReliquatCoop(window, layout) : ReadReliquat(window, layout.Words);
            if (panel.Reliquat == null) panel.Warnings.Add("reliquat non lu");
            return panel;
        }

        // Lecture rapide apres une passe : seulement la colonne des valeurs, les pastilles et le reliquat ; min, max,
        // lignes et cases viennent de l'etat connu (meme objet). null si l'atelier ne correspond plus (ligne apparue
        // ou disparue, libelle different, reliquat illisible) : il faut alors une lecture complete.
        // Pourquoi la derniere lecture rapide a ete refusee (journal et essais).
        public static string FastFailure = "";

        public static ForgePanel ReadFast(Bitmap window, Layout layout, ForgePanel known)
        {
            FastFailure = "";
            PaddleOcr engine = ScreenReader.PaddleEngine();
            if (engine == null || known == null || known.Lines.Count == 0 || layout.Values.Width < 30 || layout.ReliquatZone.Width < 10) return null;
            List<PaddleOcr.Line> found;
            // Reliquat lu en meme temps que les valeurs (zones decoupees d'abord : une image ne se partage pas entre fils).
            Bitmap reliquatCrop = window.Clone(layout.ReliquatZone, PixelFormat.Format24bppRgb);
            System.Threading.Tasks.Task<double?> reliquatTask = System.Threading.Tasks.Task.Run(delegate
            {
                using (reliquatCrop) return ReliquatFrom(engine.Read(reliquatCrop, 320));
            });
            using (Bitmap crop = window.Clone(layout.Values, PixelFormat.Format24bppRgb)) found = engine.Read(crop, 320);
            double? reliquatRead = reliquatTask.Result;

            ForgePanel panel = new ForgePanel { Profession = known.Profession, ItemName = known.ItemName, Table = known.Table };
            Dictionary<ForgeLine, ForgeLine> fresh = new Dictionary<ForgeLine, ForgeLine>();
            foreach (PaddleOcr.Line part in found)
            {
                if (part.Score < 0.5) continue;
                string text = part.Text.Trim();
                float cy = layout.Values.Y + Cy(part), x = layout.Values.X + part.Box.X + part.Box.Width / 2f;
                ForgeLine owner = null;
                foreach (ForgeLine line in known.Lines)
                {
                    float rowY = line.Row.Y + line.Row.Height / 2f;
                    if (Math.Abs(rowY - cy) < layout.H * 1.3f) { owner = line; break; }
                }
                Match m = ValueLabel.Match(text), zero = ZeroLabel.Match(text);
                bool isModif = layout.Modif.HasValue && Signed.IsMatch(text) && Math.Abs(x - (layout.Modif.Value.X + layout.Modif.Value.Width / 2)) < layout.Step * 1.2f;
                if (!isModif && !m.Success && !zero.Success) continue;
                if (owner == null) { FastFailure = "texte sur une rangée inconnue : " + text; return null; }   // ligne apparue
                ForgeLine line2;
                if (!fresh.TryGetValue(owner, out line2))
                {
                    line2 = new ForgeLine { Effect = owner.Effect, Label = owner.Label, Min = owner.Min, Max = owner.Max, Percent = owner.Percent, Row = owner.Row, Cells = owner.Cells, Value = int.MinValue };
                    fresh[owner] = line2;
                }
                if (isModif) { line2.Modif = Int(text); continue; }
                string label = m.Success ? m.Groups[3].Value.Trim() : zero.Groups[2].Value.Trim();
                ForgeCatalog.Effect effect = ForgeCatalog.Instance.FindEffect(label, m.Success ? m.Groups[2].Value == "%" : zero.Groups[1].Value == "%");
                if (owner.Effect != null && effect != null && effect.Id != owner.Effect.Id) { FastFailure = "autre ligne à la place de " + owner.Label; return null; }
                line2.Value = m.Success ? Int(m.Groups[1].Value) : 0;
            }
            foreach (ForgeLine line in known.Lines)
            {
                ForgeLine read;
                if (!fresh.TryGetValue(line, out read) || read.Value == int.MinValue) { FastFailure = "valeur non lue : " + line.Label; return null; }
                panel.Lines.Add(read);
            }
            panel.Reliquat = reliquatRead;
            if (panel.Reliquat == null) { FastFailure = "reliquat non lu"; return null; }
            return panel;
        }

        private static Anchor SameRow(List<Anchor> words, Anchor anchor, string text)
        {
            return words.Find(delegate(Anchor a)
            {
                return a.Text == text && Math.Abs(a.CenterY - anchor.CenterY) < anchor.Box.Height * 0.7f && a.Box.X > anchor.Box.X;
            });
        }

        private static Rectangle Clip(Rectangle r, Bitmap image)
        {
            r.Intersect(new Rectangle(0, 0, image.Width, image.Height));
            return r;
        }

        // ---------- Stock lu sur les cases (cases_runes.py) ----------
        // Chaque ligne a 1 a 3 cases (une par taille de rune) ; une case pleine affiche la quantite en haut a gauche, une case
        // vide est une boite sombre unie (0). Les chiffres blancs sont isoles a trois seuils (170, 150, 190) et lus par
        // PP-OCRv5 sans reperage ; un nombre n'est garde que si au moins deux lectures donnent le meme et qu'aucune ne dit
        // autre chose. Illisible : on ne touche pas au stock connu.
        private static readonly int[] WhiteThresholds = { 170, 150, 190 };
        public static string DebugFolder;   // essais : images des chiffres envoyees a la lecture

        public static Dictionary<int, int> ReadCellStocks(Bitmap window, ForgePanel panel)
        {
            Dictionary<int, int> stocks = new Dictionary<int, int>();
            PaddleOcr engine = ScreenReader.PaddleEngine();
            if (engine == null) return stocks;
            List<Bitmap> crops = new List<Bitmap>();
            List<Tuple<int, int>> owners = new List<Tuple<int, int>>();   // (rune, seuil)
            try
            {
                foreach (ForgeLine line in panel.Lines)
                {
                    if (line.Effect == null || line.HiddenFromView || line.Cells.Length == 0) continue;
                    List<ForgeCatalog.Rune> runes = ForgeAdvisor.RunesOf(ForgeCatalog.Instance, line.Effect.Id);
                    for (int k = 0; k < runes.Count && k < line.Cells.Length; k++)
                    {
                        Rectangle cell = Rectangle.Intersect(line.Cells[k], new Rectangle(0, 0, window.Width, window.Height));
                        if (cell.Width < 8) continue;
                        string state = CellState(window, cell);
                        if (state == "vide") { stocks[runes[k].Id] = 0; continue; }
                        if (state != "pleine") continue;
                        int size = cell.Width;
                        // Le nombre commence au bord gauche de l'icone et peut deborder a droite jusqu'a la case suivante.
                        int right = k + 1 < line.Cells.Length ? line.Cells[k + 1].X - 2 : cell.Right + size / 3;
                        Rectangle digits = Rectangle.Intersect(Rectangle.FromLTRB(cell.X - size / 10, cell.Y - size / 5, right, cell.Y + size * 3 / 4),
                            new Rectangle(0, 0, window.Width, window.Height));
                        foreach (int threshold in WhiteThresholds)
                        {
                            crops.Add(WhiteDigits(window, digits, threshold));
                            owners.Add(Tuple.Create(runes[k].Id, threshold));
                        }
                    }
                }
                if (crops.Count == 0) return stocks;
                if (DebugFolder != null) for (int i = 0; i < crops.Count; i++) crops[i].Save(System.IO.Path.Combine(DebugFolder, "case-" + owners[i].Item1 + "-" + owners[i].Item2 + ".png"));
                double[] scores;
                string[] texts = engine.RecognizeCrops(crops, out scores);
                Dictionary<int, List<string>> reads = new Dictionary<int, List<string>>();
                for (int i = 0; i < texts.Length; i++)
                {
                    string t = Digits(texts[i]);
                    List<string> list;
                    if (!reads.TryGetValue(owners[i].Item1, out list)) reads[owners[i].Item1] = list = new List<string>();
                    if (t != null) list.Add(t);
                }
                foreach (KeyValuePair<int, List<string>> entry in reads)
                {
                    if (entry.Value.Count < 2 || entry.Value.Distinct().Count() != 1) continue;
                    stocks[entry.Key] = int.Parse(entry.Value[0], CultureInfo.InvariantCulture);
                }
            }
            finally
            {
                foreach (Bitmap b in crops) b.Dispose();
            }
            return stocks;
        }

        // « pleine » (icone + nombre), « vide » (boite sombre unie) ou « autre » (fiche posee par-dessus…) : ecart-type et
        // mediane de la clarte de la case (_etat_case).
        private static string CellState(Bitmap window, Rectangle cell)
        {
            int stride;
            byte[] px;
            using (Bitmap crop = window.Clone(cell, PixelFormat.Format24bppRgb)) px = Pixels(crop, out stride);
            List<int> v = new List<int>();
            for (int y = 0; y < cell.Height; y++)
                for (int x = 0; x < cell.Width; x++) { int i = y * stride + x * 3; v.Add(Math.Max(px[i], Math.Max(px[i + 1], px[i + 2]))); }
            v.Sort();
            double median = v[v.Count / 2], mean = v.Average(), sd = Math.Sqrt(v.Average(z => (z - mean) * (z - mean)));
            if (median < 40 || median > 120) return "autre";
            if (sd < 6) return "vide";
            return sd >= 20 ? "pleine" : "autre";
        }

        // Chiffres blancs seuls (texte noir sur fond blanc), agrandis trois fois avec une marge : ce que PP-OCRv5 lit le mieux.
        private static Bitmap WhiteDigits(Bitmap window, Rectangle zone, int threshold)
        {
            int stride;
            byte[] px;
            using (Bitmap crop = window.Clone(zone, PixelFormat.Format24bppRgb)) px = Pixels(crop, out stride);
            int scale = 3, pad = 12;
            Bitmap result = new Bitmap(zone.Width * scale + 2 * pad, zone.Height * scale + 2 * pad, PixelFormat.Format24bppRgb);
            using (Graphics g = Graphics.FromImage(result))
            {
                g.Clear(Color.White);
                using (SolidBrush black = new SolidBrush(Color.Black))
                {
                    for (int y = 0; y < zone.Height; y++)
                        for (int x = 0; x < zone.Width; x++)
                        {
                            int i = y * stride + x * 3;
                            if (Math.Min(px[i], Math.Min(px[i + 1], px[i + 2])) > threshold) g.FillRectangle(black, pad + x * scale, pad + y * scale, scale, scale);
                        }
                }
            }
            return result;
        }

        // Texte lu -> chiffres (confusions courantes corrigees), ou null s'il ne ressemble pas a une quantite.
        private static string Digits(string text)
        {
            StringBuilder s = new StringBuilder();
            foreach (char c in (text ?? "").Trim())
            {
                if (char.IsDigit(c)) s.Append(c);
                else if ("LlIi|!".IndexOf(c) >= 0) s.Append('1');
                else if ("OoQD".IndexOf(c) >= 0) s.Append('0');
                else if ("Ss".IndexOf(c) >= 0) s.Append('5');
                else if (c == 'B') s.Append('8');
                else if (c == 'Z') s.Append('2');
                else if (c == ' ' || c == ' ') continue;
                else return null;
            }
            return s.Length > 0 && s.Length <= 5 ? s.ToString() : null;
        }

        // ---------- Tableau ----------

        private static readonly Regex ValueLabel = new Regex(@"(-?\d{1,5})\s*(%?)\s*([A-Za-zÀ-ÿ][A-Za-zÀ-ÿ' ]{1,40})$");
        private static readonly Regex ZeroLabel = new Regex(@"^\S?\s*[oO]\s*(%?)\s*([A-Za-zÀ-ÿ][A-Za-zÀ-ÿ' ]{2,40})$");
        private static readonly Regex Number = new Regex(@"^-?\d{1,5}$");
        private static readonly Regex Signed = new Regex(@"^[+-]\d{1,4}$");

        private static void ReadTable(Bitmap window, Layout layout, ForgePanel panel)
        {
            Rectangle table = layout.Table;
            RectangleF min = layout.Min, max = layout.Max, effets = layout.Effets;
            RectangleF? modif = layout.Modif;
            float paX = layout.PaX, step = layout.Step, h = layout.H;
            PaddleOcr engine = ScreenReader.PaddleEngine();
            if (engine == null || table.Width < 50 || table.Height < 20)
            {
                panel.Warnings.Add("tableau illisible (PP-OCRv5 indisponible ou zone vide)");
                return;
            }
            List<PaddleOcr.Line> found;
            using (Bitmap crop = window.Clone(table, PixelFormat.Format24bppRgb)) found = engine.Read(crop, 736);

            // Rangees : morceaux a la meme hauteur.
            found.Sort(delegate(PaddleOcr.Line a, PaddleOcr.Line b) { return Cy(a).CompareTo(Cy(b)); });
            List<List<PaddleOcr.Line>> rows = new List<List<PaddleOcr.Line>>();
            foreach (PaddleOcr.Line line in found)
            {
                if (line.Score < 0.5) continue;
                List<PaddleOcr.Line> row = rows.Count > 0 ? rows[rows.Count - 1] : null;
                if (row != null && Math.Abs(Cy(line) - Cy(row[0])) < h * 1.2f) row.Add(line);
                else rows.Add(new List<PaddleOcr.Line> { line });
            }

            ForgeCatalog catalog = ForgeCatalog.Instance;
            foreach (List<PaddleOcr.Line> row in rows)
            {
                ForgeLine line = new ForgeLine();
                bool hasMin = false, hasMax = false, hasValue = false;
                int y0 = int.MaxValue, y1 = 0;
                foreach (PaddleOcr.Line part in row)
                {
                    float x = table.X + part.Box.X + part.Box.Width / 2f;   // centre, coordonnees de la fenetre
                    string text = part.Text.Trim();
                    y0 = Math.Min(y0, table.Y + part.Box.Y);
                    y1 = Math.Max(y1, table.Y + part.Box.Bottom);
                    if (Number.IsMatch(text) && Math.Abs(x - (min.X + min.Width / 2)) < step * 0.8f) { line.Min = Int(text); hasMin = true; }
                    else if (Number.IsMatch(text) && Math.Abs(x - (max.X + max.Width / 2)) < step * 0.8f) { line.Max = Int(text); hasMax = true; }
                    else if (modif.HasValue && Signed.IsMatch(text) && Math.Abs(x - (modif.Value.X + modif.Value.Width / 2)) < step * 1.2f) line.Modif = Int(text);
                    else if (!hasValue && table.X + part.Box.X < (modif.HasValue ? modif.Value.X : paX - step * 2))
                    {
                        Match m = ValueLabel.Match(text);
                        Match zero = ZeroLabel.Match(text);
                        if (m.Success && table.X + part.Box.Right > effets.X)
                        {
                            line.Value = Int(m.Groups[1].Value);
                            line.Percent = m.Groups[2].Value == "%";
                            line.Label = m.Groups[3].Value.Trim();
                            hasValue = true;
                        }
                        else if (zero.Success && table.X + part.Box.Right > effets.X)
                        {
                            // « 0 Prospection » lu « o Prospection » : seul cas ou la valeur n'est pas un chiffre.
                            line.Value = 0;
                            line.Percent = zero.Groups[1].Value == "%";
                            line.Label = zero.Groups[2].Value.Trim();
                            hasValue = true;
                            panel.Warnings.Add("ligne « " + line.Label + " » : valeur 0 lue « o »");
                        }
                    }
                }
                if (!hasValue)
                {
                    // Rangee sans libelle (bruit, icones) : notee pour l'essai seulement.
                    List<string> texts = row.ConvertAll(delegate(PaddleOcr.Line p) { return p.Text; });
                    if (texts.Exists(delegate(string t) { return t.Length > 3; }))
                        panel.Warnings.Add("rangée ignorée : " + string.Join(" | ", texts.ToArray()));
                    continue;
                }
                if (hasMin != hasMax)
                {
                    // Min ou Max mal lu : la ligne est gardee, sa borne manquante sera reprise de la lecture precedente ou
                    // de l'objet reconnu (_completer_bornes) ; sinon elle sera ecartee.
                    line.BoundsMissing = true;
                    if (!hasMin) line.Min = int.MinValue;
                    if (!hasMax) line.Max = int.MinValue;
                }
                // Ni min ni max : ligne ajoutee par la forgemagie (exo), sans bornes (Min = Max = 0).
                line.Effect = catalog.FindEffect(line.Label, line.Percent);
                if (line.Effect == null) panel.Warnings.Add("libellé inconnu : « " + line.Label + " »");
                int cy = (y0 + y1) / 2;
                line.Row = Rectangle.FromLTRB(table.X, cy - (int)(h * 1.4f), table.Right, cy + (int)(h * 1.4f));
                // Les icones sont a droite des titres « Pa » / « Ra » (mesure sur les captures : centre a +26 % d'un pas).
                int size = (int)(step * 0.88f);
                float shift = step * 0.26f;
                line.Cells = new[]
                {
                    Cell(paX - step + shift, cy, size), Cell(paX + shift, cy, size), Cell(paX + step + shift, cy, size),
                };
                panel.Lines.Add(line);
            }
        }

        private static Rectangle Cell(float centerX, int centerY, int size)
        {
            return new Rectangle((int)(centerX - size / 2f), centerY - size / 2, size, size);
        }

        private static float Cy(PaddleOcr.Line line)
        {
            return line.Box.Y + line.Box.Height / 2f;
        }

        private static int Int(string text)
        {
            return int.Parse(text.Replace("+", ""), CultureInfo.InvariantCulture);
        }

        // ---------- Historique ----------

        private static readonly Regex HistoryEffect = new Regex(@"^[^\d+-]{0,3}([+-]?\s*\d{1,4})\s*(%?)\s*([A-Za-zÀ-ÿ][A-Za-zÀ-ÿ' ]{1,40})$");
        // reliquat : variantes vues en coop (« relquat », « relqugt », « rellguat », « reliquq1 »).
        private static readonly Regex HistoryReliquat = new Regex(@"^[^+-]{0,3}([+-])\s*r[eé]l{1,2}[il1]{0,2}[qg][a-z1]{1,4}\b", RegexOptions.IgnoreCase);
        // Perte dont le chiffre est perdu : « -i Dommoge Terre », « w-i Tacle » (le « -1 » devenu lettre).
        private static readonly Regex NoDigit = new Regex(@"^[^\d]{0,3}?[+\-−–]\s*[ilI|!]?\s*(%)?\s*([A-Za-zÀ-ÿ][A-Za-zÀ-ÿ' ]{2,})$");

        private static void ReadHistory(Bitmap window, Rectangle area, ForgePanel panel)
        {
            PaddleOcr engine = ScreenReader.PaddleEngine();
            if (engine == null || area.Width < 40 || area.Height < 20) return;
            List<PaddleOcr.Line> found;
            byte[] pixels;
            int stride;
            using (Bitmap crop = window.Clone(area, PixelFormat.Format24bppRgb))
            {
                found = engine.Read(crop, 480);
                pixels = Pixels(crop, out stride);
            }
            found.Sort(delegate(PaddleOcr.Line a, PaddleOcr.Line b) { return Cy(a).CompareTo(Cy(b)); });
            ForgeCatalog catalog = ForgeCatalog.Instance;
            foreach (PaddleOcr.Line line in found)
            {
                if (line.Score < 0.5) continue;
                string text = line.Text.Trim();
                if (text.IndexOf("historique", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    if (text.IndexOf("pas d'historique", StringComparison.OrdinalIgnoreCase) >= 0) panel.EmptyHistory = true;
                    continue;
                }
                HistoryRow row = new HistoryRow { Text = text, Y = area.Y + (int)Cy(line) };
                Match reliquat = HistoryReliquat.Match(text);
                Match effect = HistoryEffect.Match(text);
                if (reliquat.Success)
                {
                    row.Reliquat = reliquat.Groups[1].Value == "+" ? 1 : -1;
                }
                else if (effect.Success)
                {
                    row.Amount = Int(effect.Groups[1].Value.Replace(" ", ""));
                    row.Effect = catalog.FindEffect(effect.Groups[3].Value.Trim(), effect.Groups[2].Value == "%");
                }
                else if (NoDigit.IsMatch(text) && !Regex.IsMatch(text, @"\d"))
                {
                    // Effet reconnu mais nombre perdu : la passe est incomplete, aucun chiffre n'est invente.
                    Match nd = NoDigit.Match(text);
                    row.Effect = catalog.FindEffect(nd.Groups[2].Value.Trim(), nd.Groups[1].Value == "%");
                    if (row.Effect == null) continue;
                    row.Incomplete = true;
                }
                else
                {
                    // Nom de l'objet (capitales, en haut) ou bruit.
                    if (panel.History.Count == 0 && text == text.ToUpperInvariant() && text.Length > 3)
                        panel.ItemName = (panel.ItemName + " " + text).Trim();
                    continue;
                }
                row.Color = TextColor(pixels, stride, line.Box);
                row.IconShare = IconShare(pixels, stride, line.Box, area.Width);
                panel.History.Add(row);
            }
            // Seuil propre a chaque capture (le fond de l'historique peut etre plus ou moins clair) : au milieu du plus
            // grand ecart entre deux parts voisines, la plus haute d'au moins 0,3 (rangees avec / sans icone).
            List<double> shares = panel.History.ConvertAll(delegate(HistoryRow r) { return r.IconShare; });
            shares.Sort();
            double threshold = 0.3, gap = 0;
            for (int i = 1; i < shares.Count; i++)
            {
                if (shares[i] < 0.3 || shares[i] - shares[i - 1] <= gap) continue;
                gap = shares[i] - shares[i - 1];
                threshold = (shares[i] + shares[i - 1]) / 2;
            }
            foreach (HistoryRow row in panel.History) row.Icon = row.IconShare >= threshold;
        }

        // Couleur dominante du texte d'une rangee : vert, rouge ou blanc (gris clair).
        private static char TextColor(byte[] bgr, int stride, Rectangle box)
        {
            int green = 0, red = 0, white = 0;
            int height = bgr.Length / stride;
            for (int y = Math.Max(0, box.Y); y < Math.Min(height, box.Bottom); y++)
            {
                for (int x = Math.Max(0, box.X); x < Math.Min(stride / 3, box.Right); x++)
                {
                    int i = y * stride + x * 3;
                    int b = bgr[i], g = bgr[i + 1], r = bgr[i + 2];
                    if (g > 150 && g - r > 40 && g - b > 60) green++;
                    else if (r > 170 && r - g > 70 && r - b > 70) red++;
                    else if (r > 185 && g > 185 && b > 185) white++;
                }
            }
            if (green > red && green > white / 2) return 'v';
            if (red > green && red > white / 2) return 'r';
            return white > 0 ? 'b' : ' ';
        }

        // Icone de rune en tete de rangee : points clairs ou vifs dans la colonne des icones (de 3 a 20 % de la
        // largeur de l'historique, fond sombre, jamais de texte ; les symboles d'effet sont plus a droite).
        private static double IconShare(byte[] bgr, int stride, Rectangle box, int width)
        {
            int height = bgr.Length / stride;
            int vivid = 0, total = 0;
            int x0 = (int)(width * 0.115), x1 = (int)(width * 0.235);
            // Bande etroite au centre de la rangee : les boites lues debordent sur l'icone des rangees voisines.
            int cy = box.Y + box.Height / 2, half = Math.Max(2, box.Height / 5);
            for (int y = Math.Max(0, cy - half); y < Math.Min(height, cy + half); y++)
            {
                for (int x = x0; x < x1; x++)
                {
                    int i = y * stride + x * 3;
                    int b = bgr[i], g = bgr[i + 1], r = bgr[i + 2];
                    int hi = Math.Max(r, Math.Max(g, b)), lo = Math.Min(r, Math.Min(g, b));
                    total++;
                    if (hi > 125 || (hi > 90 && hi - lo > 60)) vivid++;
                }
            }
            return total > 0 ? (double)vivid / total : 0;
        }

        // ---------- Reliquat ----------

        private static readonly Regex ReliquatValue = new Regex(@"^\d{1,4}(?:[.,]\d{1,2})?$");

        private static double? ReadReliquat(Bitmap window, List<Anchor> words)
        {
            Anchor word = words.Find(delegate(Anchor a) { return a.Text.StartsWith("reliquat", StringComparison.OrdinalIgnoreCase)
                && a.Box.Y < words.Find(delegate(Anchor m) { return m.Text == "Min"; }).Box.Y; });
            if (word == null) return null;
            // Windows lit souvent « reliquat : 2,6 » ; PP-OCRv5 relit la petite zone en cas de doute.
            Anchor number = words.Find(delegate(Anchor a)
            {
                return ReliquatValue.IsMatch(a.Text) && Math.Abs(a.CenterY - word.CenterY) < word.Box.Height * 0.7f
                    && a.Box.X > word.Box.Right && a.Box.X - word.Box.Right < word.Box.Height * 4;
            });
            string windowsText = number != null ? number.Text : null;
            string paddleText = null;
            PaddleOcr engine = ScreenReader.PaddleEngine();
            if (engine != null)
            {
                Rectangle zone = Clip(Rectangle.FromLTRB((int)word.Box.Right, (int)(word.Box.Y - word.Box.Height * 0.6f),
                    (int)(word.Box.Right + word.Box.Height * 5), (int)(word.Box.Bottom + word.Box.Height * 0.6f)), window);
                if (zone.Width > 8 && zone.Height > 8)
                {
                    using (Bitmap crop = window.Clone(zone, PixelFormat.Format24bppRgb))
                    {
                        foreach (PaddleOcr.Line line in engine.Read(crop, 320))
                        {
                            string t = line.Text.Trim(' ', ':', '.');
                            if (ReliquatValue.IsMatch(t) && line.Score >= 0.8) paddleText = t;
                        }
                    }
                }
            }
            // Les deux lectures doivent concorder quand elles existent toutes les deux (on ne devine pas).
            string chosen = windowsText ?? paddleText;
            if (windowsText != null && paddleText != null && windowsText != paddleText) return null;
            if (chosen == null) return null;
            return double.Parse(chosen.Replace(',', '.'), CultureInfo.InvariantCulture);
        }

        // Reliquat lu par PP-OCRv5 sur la seule zone « reliquat : 2,6 » (lecture rapide).
        private static readonly Regex ReliquatEnd = new Regex(@"(\d{1,4}(?:[.,]\d{1,2})?)\s*$");
        private static readonly Regex ReliquatLabel = new Regex(@"r[eé]l{1,2}[il1]{0,2}[qg][a-z1]{1,4}", RegexOptions.IgnoreCase);

        // Coop : le chiffre du reliquat est souvent colle aux cases de runes (« reliquat : CLIENT »). Relecture de la zone a
        // trois agrandissements : le nombre n'est garde que si au moins deux lectures donnent exactement le meme et qu'aucune
        // ne dit autre chose (cooperation.relire_reliquat) ; sinon le reliquat reste inconnu.
        private static double? ReadReliquatCoop(Bitmap window, Layout layout)
        {
            PaddleOcr engine = ScreenReader.PaddleEngine();
            if (engine == null || layout.ReliquatZone.Width < 10) return ReadReliquat(window, layout.Words);
            List<double> reads = new List<double>();
            using (Bitmap crop = window.Clone(layout.ReliquatZone, PixelFormat.Format24bppRgb))
            {
                foreach (int side in new[] { 240, 320, 480 })
                {
                    double? v = ReliquatFrom(engine.Read(crop, side));
                    if (v.HasValue) reads.Add(v.Value);
                }
            }
            if (reads.Count < 2 || reads.Distinct().Count() != 1) return null;
            return reads[0];
        }

        private static double? ReadReliquatZone(Bitmap window, Rectangle zone)
        {
            PaddleOcr engine = ScreenReader.PaddleEngine();
            if (engine == null || zone.Width < 10 || zone.Height < 8) return null;
            List<PaddleOcr.Line> found;
            using (Bitmap crop = window.Clone(zone, PixelFormat.Format24bppRgb)) found = engine.Read(crop, 320);
            return ReliquatFrom(found);
        }

        private static double? ReliquatFrom(List<PaddleOcr.Line> found)
        {
            // Les morceaux peu surs (icone de rune voisine lue comme une lettre) sont ignores ; le reste doit etre net.
            StringBuilder text = new StringBuilder();
            foreach (PaddleOcr.Line line in found)
            {
                if (line.Score >= 0.75) text.Append(line.Text).Append(' ');
            }
            string all = text.ToString().Trim();
            Match label = ReliquatLabel.Match(all);
            if (!label.Success) return null;
            Match m = ReliquatEnd.Match(all.Substring(label.Index + label.Length).Trim(' ', ':', '.').Replace("CLIENT", "").Trim());
            if (!m.Success) return null;
            return double.Parse(m.Groups[1].Value.Replace(',', '.'), CultureInfo.InvariantCulture);
        }

        private static byte[] Pixels(Bitmap image, out int stride)
        {
            BitmapData data = image.LockBits(new Rectangle(0, 0, image.Width, image.Height), ImageLockMode.ReadOnly,
                PixelFormat.Format24bppRgb);
            stride = data.Stride;
            byte[] bytes = new byte[data.Stride * image.Height];
            Marshal.Copy(data.Scan0, bytes, 0, bytes.Length);
            image.UnlockBits(data);
            return bytes;
        }

        // Essai du conseil sur un etat decrit en texte : « Dofuxya.exe --essai-conseil sortie.txt etat.txt ». Fichier :
        // « reliquat 2,2 », puis une ligne par caracteristique « min max valeur libelle » (min = max = 0 pour une exo).
        public static void TestAdvice(string[] args)
        {
            ForgePanel panel = new ForgePanel();
            foreach (string raw in System.IO.File.ReadAllLines(args[2], Encoding.UTF8))
            {
                string text = raw.Trim();
                if (text.Length == 0) continue;
                if (text.StartsWith("reliquat")) { panel.Reliquat = double.Parse(text.Substring(8).Trim().Replace(',', '.'), CultureInfo.InvariantCulture); continue; }
                Match m = Regex.Match(text, @"^(-?\d+)\s+(-?\d+)\s+(-?\d+)\s*(%?)\s+(.+)$");
                if (!m.Success) continue;
                ForgeLine line = new ForgeLine { Min = int.Parse(m.Groups[1].Value), Max = int.Parse(m.Groups[2].Value), Value = int.Parse(m.Groups[3].Value),
                    Percent = m.Groups[4].Value == "%", Label = m.Groups[5].Value.Trim(), Cells = new Rectangle[3] };
                line.Effect = ForgeCatalog.Instance.FindEffect(line.Label, line.Percent);
                panel.Lines.Add(line);
            }
            List<int[]> signature = new List<int[]>();
            foreach (ForgeLine line in panel.Lines) if (line.Effect != null && line.Max > 0) signature.Add(new[] { line.Effect.Id, line.Min, line.Max });
            List<ForgeCatalog.Item> items = ForgeCatalog.Instance.Match(signature);
            ForgeSession session = new ForgeSession { Item = items.Count > 0 ? items[0] : null };
            session.Commit(panel);
            System.Diagnostics.Stopwatch clock = System.Diagnostics.Stopwatch.StartNew();
            Advice advice = ForgeAdvisor.Advise(panel, new ItemGoal(), new ForgeStore(), session);
            long first = clock.ElapsedMilliseconds;
            clock.Restart();
            ForgeAdvisor.Advise(panel, new ItemGoal(), new ForgeStore(), session);
            StringBuilder report = new StringBuilder();
            report.AppendLine("conseil calculé en " + first + " ms (premier), puis " + clock.ElapsedMilliseconds + " ms");
            report.AppendLine("objet : " + (session.Item != null ? session.Item.Name + " (niv. " + session.Item.Level + ")" : "inconnu"));
            foreach (ForgeLine line in panel.Lines)
            {
                if (line.Effect == null) { report.AppendLine("  " + line.Label + " : libellé inconnu"); continue; }
                List<ForgeCatalog.Rune> runes = ForgeAdvisor.RunesOf(ForgeCatalog.Instance, line.Effect.Id);
                List<string> parts = new List<string>();
                foreach (ForgeCatalog.Rune rune in runes)
                {
                    string forbidden = ForgeAdvisor.Allowed(panel, line, rune.Bonus);
                    parts.Add(ForgeAdvisor.ShortName(rune) + " " + (forbidden != null ? "interdite (" + forbidden + ")" : ForgeModel.Learned(panel.Lines, line, rune.Bonus, null, session).ToString()));
                }
                report.AppendLine("  " + line.Value + "/" + line.Max + " " + line.Effect.Name + " : " + string.Join(" | ", parts.ToArray()));
            }
            report.AppendLine("CONSEIL : " + advice.Status + (advice.Rune != null ? " → " + advice.Title + " · " + advice.Chances : ""));
            if (advice.Reason.Length > 0) report.AppendLine("  " + advice.Reason);
            foreach (string w in advice.Warnings) report.AppendLine("  ⚠ " + w);
            if (advice.Plan.Count > 0) report.AppendLine("  plan : " + string.Join(", ", advice.Plan.ToArray()) + " · ≈ " + Math.Ceiling(advice.PlanPasses) + " passes");
            clock.Restart();
            report.AppendLine();
            report.AppendLine("SIMULATION : " + ForgeSimulation.Compare(panel, new ItemGoal(), new ForgeStore(), session) + " (" + clock.ElapsedMilliseconds + " ms)");
            if (session.Item != null)
            {
                clock.Restart();
                report.AppendLine("OBJET NEUF : " + ForgeSimulation.Text(ForgeSimulation.RunNew(session.Item, new ItemGoal(), new ForgeStore(), 30, 300)) + " (" + clock.ElapsedMilliseconds + " ms)");
                clock.Restart();
                ItemGoal exo = new ItemGoal();
                exo.ExoList.Add(111);
                report.AppendLine("COÛT JUSQU'À L'EXO PA : " + ForgeSimulation.CostToExo(panel, exo, new ForgeStore(), session) + " (" + clock.ElapsedMilliseconds + " ms)");
            }
            System.IO.File.WriteAllText(args[1], report.ToString(), Encoding.UTF8);
        }

        // Essai hors jeu : « Dofuxya.exe --essai-forge sortie.txt capture1.png … ».
        public static void TestFiles(string[] args)
        {
            StringBuilder report = new StringBuilder();
            report.AppendLine("Catalogue : " + ForgeCatalog.Instance.Source);
            // Session simulee : chaque capture lue « deux fois » (comme deux lectures concordantes en jeu).
            ForgeSession session = new ForgeSession();
            ForgeStore store = new ForgeStore();
            List<HistoryRow> previousHistory = null;
            ForgePanel previousPanel = null;
            for (int i = 2; i < args.Length; i++)
            {
                report.AppendLine();
                report.AppendLine("=== " + System.IO.Path.GetFileName(args[i]));
                System.Diagnostics.Stopwatch clock = System.Diagnostics.Stopwatch.StartNew();
                using (Bitmap source = new Bitmap(args[i]))
                using (Bitmap image = source.Clone(new Rectangle(0, 0, source.Width, source.Height), PixelFormat.Format32bppArgb))
                {
                    Layout layout = Locate(image);
                    long locate = clock.ElapsedMilliseconds;
                    if (layout != null) report.AppendLine("chat (dernière ligne) : « " + ReadChat(image, layout) + " »");
                    ForgePanel panel = layout != null ? Read(image, layout) : null;
                    if (panel == null) { report.AppendLine("pas d'atelier"); continue; }
                    long full = clock.ElapsedMilliseconds;
                    ScreenReader.PaddleEngine();
                    System.Diagnostics.Stopwatch fastClock = System.Diagnostics.Stopwatch.StartNew();
                    ForgePanel fast = ReadFast(image, layout, panel);
                    long fastMs = fastClock.ElapsedMilliseconds;
                    fastClock.Restart();
                    ReadFast(image, layout, panel);
                    report.AppendLine("repérage " + locate + " ms, lecture complète " + (full - locate) + " ms, lecture rapide "
                        + fastMs + " ms puis " + fastClock.ElapsedMilliseconds + " ms : "
                        + (fast == null ? "ÉCHEC (" + FastFailure + ")" : ForgeSession.Signature(fast) == ForgeSession.Signature(panel) ? "identique" : "DIFFÉRENTE " + ForgeSession.Signature(fast) + " / " + ForgeSession.Signature(panel)));
                    report.AppendLine("lu en " + clock.ElapsedMilliseconds + " ms · " + panel.Profession + " · reliquat "
                        + (panel.Reliquat.HasValue ? panel.Reliquat.Value.ToString(CultureInfo.InvariantCulture) : "?")
                        + (panel.ItemName.Length > 0 ? " · objet « " + panel.ItemName + " »" : ""));
                    List<int[]> signature = new List<int[]>();
                    foreach (ForgeLine line in panel.Lines)
                    {
                        report.AppendLine("  " + line + "   cases x " + line.Cells[0].X + "/" + line.Cells[1].X + "/" + line.Cells[2].X + " y " + line.Cells[1].Y);
                        if (line.Effect != null) signature.Add(new[] { line.Effect.Id, line.Min, line.Max });
                    }
                    List<ForgeCatalog.Item> items = ForgeCatalog.Instance.Match(signature);
                    report.AppendLine("  objet reconnu : " + (items.Count == 0 ? "aucun" : string.Join(", ", items.ConvertAll(delegate(ForgeCatalog.Item it) { return it.Name + " (niv. " + it.Level + ")"; }).ToArray())));
                    if (panel.EmptyHistory) report.AppendLine("  historique vide");
                    DebugFolder = System.IO.Path.GetDirectoryName(args[1]);
                    Dictionary<int, int> cellStocks = ReadCellStocks(image, panel);
                    DebugFolder = null;
                    report.AppendLine("  stock lu sur les cases : " + string.Join(", ", cellStocks.Select(kv => ForgeCatalog.Instance.Runes.Find(r => r.Id == kv.Key).Name + " " + kv.Value).ToArray()));
                    foreach (HistoryRow row in panel.History) report.AppendLine("  " + row);
                    foreach (string warning in panel.Warnings) report.AppendLine("  ! " + warning);

                    List<List<HistoryRow>> entries = ForgeSession.NewEntries(previousHistory, panel.History);
                    if (previousHistory != null)
                        report.AppendLine("  historique aligné sur la capture précédente : " + (entries == null ? "impossible" : entries.Count + " passe(s) nouvelle(s) : "
                            + string.Join(" | ", entries.Select(e => string.Join(", ", e.Select(r => r.Text).ToArray())).ToArray())));
                    if (entries != null && entries.Count > 1 && previousPanel != null)
                    {
                        ForgeSession trial = new ForgeSession();
                        ForgePass multi = new ForgePass { Multi = true, Coherent = false };
                        trial.Passes.Add(multi);
                        List<ForgePass> split = trial.Split(multi, entries, null, previousPanel, panel);
                        report.AppendLine("  états reconstruits : " + (split.All(x => x.Coherent) ? "état final = tableau lu, les " + split.Count + " passes apprennent" : "état final différent du tableau, pas d'apprentissage"));
                        foreach (ForgePass x in split) report.AppendLine("    " + x.Outcome + " " + (x.Rune != null ? x.Rune.Name : "?") + " · valeur avant " + (x.ValueBefore == int.MinValue ? "?" : x.ValueBefore.ToString()) + " · remplissage " + Math.Round(x.FillBefore, 3));
                    }
                    previousHistory = panel.History;
                    previousPanel = panel;
                    session.Update(panel);
                    ForgePass pass = session.Update(panel);
                    if (pass != null)
                        report.AppendLine("  passe déduite : " + pass.Outcome + " " + (pass.Rune != null ? pass.Rune.Name : "?")
                            + (pass.Estimated ? " (estimée)" : "") + " : " + pass.Detail + " · reliquat " + pass.ReliquatBefore + " -> " + pass.ReliquatAfter);
                    Advice advice = ForgeAdvisor.Advise(session.Panel, store.GoalFor(items.Count > 0 ? items[0].Id : 0), store);
                    session.LastAdvice = advice;
                    report.AppendLine("  CONSEIL : " + advice.Status + (advice.Rune != null ? " → " + advice.Title + " · " + advice.Chances + " · case " + advice.Cell : ""));
                    if (advice.Reason.Length > 0) report.AppendLine("    " + advice.Reason);
                    foreach (string w in advice.Warnings) report.AppendLine("    ⚠ " + w);
                    if (advice.Plan.Count > 0) report.AppendLine("    plan : " + string.Join(", ", advice.Plan.ToArray()));

                    // Cadres dessines sur une copie de la capture (verification de leur place).
                    using (Graphics g = Graphics.FromImage(image))
                    using (Pen gold = new Pen(Color.FromArgb(242, 201, 76), 3))
                    using (Pen cyan = new Pen(Color.FromArgb(63, 224, 255), 4))
                    {
                        if (advice.Line != null) g.DrawRectangle(gold, advice.Line.Row);
                        if (advice.Line != null && advice.Cell >= 0) g.DrawRectangle(cyan, advice.Line.Cells[advice.Cell]);
                        g.DrawRectangle(Pens.Magenta, panel.Table);
                    }
                    image.Save(System.IO.Path.ChangeExtension(args[1], null) + "-" + (i - 1) + ".png", ImageFormat.Png);
                }
            }
            System.IO.File.WriteAllText(args[1], report.ToString(), Encoding.UTF8);
        }
    }
}
