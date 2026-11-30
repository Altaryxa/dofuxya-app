using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading;

namespace DofuxyaManager.Forge
{
    // Ce que l'assistant doit afficher apres une lecture.
    internal sealed class ForgeState
    {
        public IntPtr Window;
        public bool Visible;          // atelier ouvert dans la fenetre au premier plan
        public bool Busy;             // une passe vient d'etre vue, le conseil suivant arrive
        public ForgeSession Session;
        public Advice Advice;
        public ForgePass NewPass;
    }

    // Surveille l'atelier de forgemagie dans la fenetre Dofus au premier plan, sur son propre fil (priorite basse) :
    // - atelier non repere : coup d'oeil toutes les 1,2 s (reperes lus par Windows) ;
    // - atelier repere : toutes les 120 ms, seule la zone du tableau est capturee et comparee a grands traits ;
    //   apres un changement, on attend une image stable (fin de l'animation), puis on relit seulement la colonne
    //   des valeurs, les pastilles et le reliquat (lecture complete si l'atelier ne correspond plus).
    // La fenetre du jeu est capturee elle-meme (pas l'ecran) : la fenetre transparente de l'assistant n'y figure pas.
    internal sealed class ForgeWatcher
    {
        public readonly ForgeStore Store = ForgeModel.Observations = ForgeStore.Load();
        public volatile ForgeSession Session;
        public volatile bool Visible;
        // Fenetre Dofus au premier plan, donnee par l'interface (Zero : aucune). L'interface recoit les etats par Changed.
        public IntPtr Target;
        public event Action<ForgeState> Changed;

        private Thread thread;
        private volatile bool running;
        private ForgeReader.Layout layout;
        private IntPtr layoutWindow;
        private DateTime lastLocate = DateTime.MinValue;
        private byte[] previous, processed;
        private bool busySent;
        private int misses;   // lectures manquees de suite (bulle d'info du jeu par-dessus le tableau…)
        // Case de rune survolee par la souris (bulle d'info du jeu : stock et prix moyen).
        private int hoverKey = -1;
        private DateTime hoverSince;
        private bool hoverDone;
        private byte[] chatSeen, chatPrevious;   // empreintes de la derniere ligne du chat (lue / precedente)

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        private struct POINT { public int X, Y; }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool GetCursorPos(out POINT point);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool ScreenToClient(IntPtr hWnd, ref POINT point);
        private DateTime lastFull = DateTime.MinValue;
        private DateTime lastStocks = DateTime.MinValue;

        // « Nouvel exemplaire » : meme objet, nouvelle session (bilan de la precedente archive).
        public void NewCopy()
        {
            ForgeSession old = Session;
            if (old == null) return;
            Archive(old);
            ForgeSession fresh = new ForgeSession { Item = old.Item, ItemLabel = old.ItemLabel };
            if (old.Panel != null) fresh.Commit(old.Panel);
            Session = fresh;
            Journal("--- nouvel exemplaire : " + fresh.ItemLabel);
        }

        public void Start()
        {
            if (running) return;
            running = true;
            if (thread != null && thread.IsAlive) return;   // arrete puis relance avant la fin du tour en cours
            thread = new Thread(Loop) { IsBackground = true, Priority = ThreadPriority.BelowNormal, Name = "forgemagie" };
            thread.Start();
        }

        public void Stop()
        {
            running = false;
        }

        private void Loop()
        {
            while (running)
            {
                int pause = 120;
                try
                {
                    pause = Step();
                }
                catch (Exception ex)
                {
                    Journal("erreur : " + ex.Message);
                    layout = null;
                    pause = 1000;
                }
                Thread.Sleep(pause);
            }
            if (Visible) { Visible = false; Raise(new ForgeState { Visible = false, Session = Session }); }
        }

        // Un tour de boucle ; renvoie la pause avant le suivant (ms).
        private int Step()
        {
            IntPtr hWnd = Target;
            if (hWnd == IntPtr.Zero || Native.GetForegroundWindow() != hWnd || Native.IsIconic(hWnd))
            {
                return 250;   // l'assistant attend (la fenetre transparente se cache d'elle-meme)
            }

            if (layout == null || layoutWindow != hWnd)
            {
                if (DateTime.UtcNow - lastLocate < TimeSpan.FromSeconds(1.2)) return 150;
                lastLocate = DateTime.UtcNow;
                using (Bitmap image = ScreenReader.CaptureWindow(hWnd))
                {
                    if (image == null) return 500;
                    ForgeReader.Layout found = ForgeReader.Locate(image);
                    if (found == null)
                    {
                        Hide(hWnd);
                        return 150;
                    }
                    layout = found;
                    layoutWindow = hWnd;
                    ForgePanel panel = ForgeReader.Read(image, layout);
                    if (panel.Lines.Count == 0) { layout = null; Hide(hWnd); return 150; }
                    previous = processed = Signature(image, layout);
                    Process(hWnd, panel, true, image);
                    ReadStocks(hWnd, image, Session.Panel);
                    lastFull = DateTime.UtcNow;
                }
                return 120;
            }

            using (Bitmap image = ScreenReader.CaptureWindow(hWnd))
            {
                if (image == null) return 500;
                if (image.Size != layout.Client) { layout = null; return 50; }   // fenetre redimensionnee : on repere a nouveau
                ReadTooltip(hWnd, image);
                CheckChat(hWnd, image);
                byte[] signature = Signature(image, layout);
                if (!Differs(signature, processed))
                {
                    previous = signature;
                    busySent = false;
                    if (DateTime.UtcNow - lastStocks > TimeSpan.FromSeconds(15) && Session != null && Session.Panel != null) ReadStocks(hWnd, image, Session.Panel);
                    return 120;
                }
                if (Differs(signature, previous))
                {
                    // Ca bouge (passe en cours, animation) : on previent l'interface et on attend une image stable.
                    previous = signature;
                    if (!busySent && Session != null) { busySent = true; Raise(new ForgeState { Window = hWnd, Visible = true, Busy = true, Session = Session, Advice = Session.LastAdvice }); }
                    return 70;
                }
                ForgePanel known = Session != null ? Session.Panel : null;
                ForgePanel fast = ForgeReader.ReadFast(image, layout, known);
                if (fast == null)
                {
                    // L'atelier ne correspond plus (autre objet, ligne apparue, fenetre fermee, bulle d'info par-dessus…) :
                    // lecture complete. Un atelier masque garde l'etat connu un moment avant d'etre tenu pour ferme.
                    ForgeReader.Layout found = ForgeReader.Locate(image);
                    ForgePanel full = found != null ? ForgeReader.Read(image, found) : null;
                    bool hidden = full == null || full.Lines.Count == 0
                        || (known != null && full.Lines.Count < known.Lines.Count && SameItem(Session, Recognize(full), full));
                    if (hidden)
                    {
                        previous = signature;
                        // Souris sur une rune : la bulle d'info du jeu masque le tableau, l'atelier reste ouvert.
                        // Pas indefiniment : l'atelier ferme (Echap) avec la souris restee sur une case serait tenu
                        // pour ouvert et l'encadrement resterait. Rouvert, il est repere a nouveau.
                        if (++misses < (hoverKey >= 0 ? 24 : 8)) return 150;
                        misses = 0;
                        layout = null;
                        Hide(hWnd);
                        return 150;
                    }
                    layout = found;
                    lastFull = DateTime.UtcNow;
                    Process(hWnd, full, true, image);
                }
                else
                {
                    Process(hWnd, fast, false, image);
                }
                misses = 0;
                processed = previous = Signature(image, layout);
                busySent = false;
                return 100;
            }
        }

        private void Hide(IntPtr hWnd)
        {
            if (!Visible) return;
            Visible = false;
            Raise(new ForgeState { Window = hWnd, Visible = false, Session = Session });
        }

        private void Process(IntPtr hWnd, ForgePanel panel, bool full, Bitmap image)
        {
            Visible = true;
            if (full) CompleteBounds(panel);
            if (full && image != null && layout != null) panelHistory = panel.History;
            ForgeCatalog.Item item = full || Session == null ? Recognize(panel) : Session.Item;
            if (Session == null || (full && !SameItem(Session, item, panel)))
            {
                Archive(Session);
                Session = new ForgeSession { Item = item, ItemLabel = item != null ? item.Name + " (niv. " + item.Level + ")" : "Objet non reconnu" };
                Journal("--- " + Session.ItemLabel);
            }
            if (full && panel.ItemName.Length == 0 && Session.Panel != null) panel.ItemName = Session.Panel.ItemName;
            // Sur un echec, la rune est reconnue a son icone (la plus basse de l'historique : la passe qui vient d'avoir lieu),
            // parmi les runes des lignes de l'objet et des exos.
            ForgeReader.Layout shape = layout;
            Func<ForgeCatalog.Rune> identify = image == null || shape == null ? (Func<ForgeCatalog.Rune>)null : delegate
            {
                HashSet<int> allowed = RuneIcons.AllowedFor(panel);
                foreach (ForgeAdvisor.ExoChoice exo in ForgeAdvisor.ExoChoices)
                    foreach (ForgeCatalog.Rune r in ForgeCatalog.Instance.RunesFor(exo.Effect)) allowed.Add(r.Id);
                string detail;
                ForgeCatalog.Rune seen = RuneIcons.Identify(image, RuneIcons.LastIcon(image, shape.History, shape.H), allowed, out detail);
                Journal("icône de l'échec : " + (seen != null ? seen.Name : "non reconnue") + " (" + detail + ")");
                return seen;
            };
            ForgePanel beforePanel = Session.Panel;
            ForgePass pass = Session.Commit(panel, identify);
            List<ForgePass> recorded = new List<ForgePass>();
            if (pass != null && pass.Multi && image != null && shape != null)
            {
                // Plusieurs runes entre deux lectures : l'historique dit lesquelles (alignement avec la lecture precedente).
                List<HistoryRow> history = ForgeReader.ReadHistoryOnly(image, shape);
                List<List<HistoryRow>> entries = ForgeSession.NewEntries(Session.LastHistory, history);
                if (entries != null && entries.Count > 1)
                {
                    HashSet<int> allowed = RuneIcons.AllowedFor(panel);
                    recorded = Session.Split(pass, entries, delegate(int e)
                    {
                        HistoryRow first = entries[e][0];
                        Rectangle sub = Rectangle.FromLTRB(shape.History.X, shape.History.Y, shape.History.Right, first.Y + (int)(shape.H * 1.2f));
                        string d;
                        return RuneIcons.Identify(image, RuneIcons.LastIcon(image, sub, shape.H), allowed, out d);
                    }, beforePanel, panel);
                    Journal("plusieurs runes séparées par l'historique : " + recorded.Count + " passes"
                        + (recorded.All(p => p.Coherent) ? ", états reconstruits : apprises" : ", état final différent du tableau : pas apprises"));
                }
                Session.LastHistory = history;
            }
            else if (full && panelHistory != null) Session.LastHistory = panelHistory;
            if (pass != null && recorded.Count == 0) recorded.Add(pass);
            if (pass != null) Analyse(beforePanel, panel, recorded);
            foreach (ForgePass extra in recorded) if (extra != pass) lock (Store) Store.Record(extra, Session.ItemLabel);
            if (pass != null && recorded.Contains(pass))
            {
                lock (Store) Store.Record(pass, Session.ItemLabel);
                // Passe dont la rune est SURE (un gain d'une taille de rune qui existe) : son icone, telle que le jeu l'affiche
                // chez toi, est apprise (icones_apprises).
                if (image != null && layout != null && !pass.Estimated && pass.Rune != null && pass.Outcome != Outcome.Failure)
                {
                    Rectangle box = RuneIcons.LastIcon(image, layout.History, layout.H);
                    if (!box.IsEmpty) RuneIcons.Learn(image, box, pass.Rune, RuneIcons.AllowedFor(panel));
                }
                Journal(pass.Outcome + " " + (pass.Rune != null ? pass.Rune.Name : "?") + (pass.Estimated ? " (estimée)" : "")
                    + " : " + pass.Detail + " · reliquat " + pass.ReliquatBefore + " -> " + pass.ReliquatAfter);
            }
            Advice advice;
            lock (Store) advice = ForgeAdvisor.Advise(Session.Panel, Store.GoalFor(Session.Item != null ? Session.Item.Id : 0), Store, Session);
            Session.LastAdvice = advice;
            Raise(new ForgeState { Window = hWnd, Visible = true, Session = Session, Advice = advice, NewPass = pass });
            // Historique de reference a jour apres chaque passe (relu une fois le conseil affiche) : la prochaine passe multiple
            // s'alignera sur lui.
            if (pass != null && !pass.Multi && !full && image != null && shape != null) Session.LastHistory = ForgeReader.ReadHistoryOnly(image, shape);
        }

        // Bulle d'info d'une rune (souris posee sur une case du tableau) : « Quantité en inventaire » et « Prix moyen »
        // sont lus et ranges pour cette rune. La rune est connue par la case survolee (ligne et taille), pas par le texte.
        // Nombres de la bulle : chiffres groupes par trois pour les milliers (« 2 339 ») ; un nombre colle a la ligne
        // suivante (« 1 » puis « 62017 » de la banque) n'est pas pris en entier.
        private static readonly System.Text.RegularExpressions.Regex Quantity = new System.Text.RegularExpressions.Regex(
            @"QUANTIT\S*\s*EN\s*INVENTAIRE\D{0,6}?(\d{1,3}(?:[   ]\d{3}(?!\d))*)(?!\d)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        private static readonly System.Text.RegularExpressions.Regex AveragePrice = new System.Text.RegularExpressions.Regex(
            @"PRIX\s*MOYEN\D{0,6}?(\d{1,3}(?:[   ]\d{3}(?!\d))*)(?!\d)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        private void ReadTooltip(IntPtr hWnd, Bitmap image)
        {
            ForgePanel panel = Session != null ? Session.Panel : null;
            if (panel == null) { hoverKey = -1; return; }
            POINT p;
            if (!GetCursorPos(out p) || !ScreenToClient(hWnd, ref p)) return;
            ForgeLine hovered = null;
            int cell = -1;
            foreach (ForgeLine line in panel.Lines)
            {
                if (line.Effect == null) continue;
                for (int k = 0; k < line.Cells.Length; k++)
                    if (line.Cells[k].Contains(p.X, p.Y)) { hovered = line; cell = k; }
            }
            List<ForgeCatalog.Rune> runes = hovered != null ? ForgeAdvisor.RunesOf(ForgeCatalog.Instance, hovered.Effect.Id) : null;
            if (hovered == null || cell >= runes.Count) { hoverKey = -1; return; }
            int key = hovered.Effect.Id * 10 + cell;
            if (key != hoverKey) { hoverKey = key; hoverSince = DateTime.UtcNow; hoverDone = false; return; }
            if (hoverDone || DateTime.UtcNow - hoverSince < TimeSpan.FromMilliseconds(450)) return;
            hoverDone = true;

            PaddleOcr engine = ScreenReader.PaddleEngine();
            if (engine == null) return;
            Rectangle zone = Rectangle.Intersect(new Rectangle(p.X - 560, p.Y - 460, 1120, 920), new Rectangle(0, 0, image.Width, image.Height));
            if (zone.Width < 50 || zone.Height < 50) return;
            System.Text.StringBuilder text = new System.Text.StringBuilder();
            using (Bitmap crop = image.Clone(zone, System.Drawing.Imaging.PixelFormat.Format24bppRgb))
            {
                foreach (PaddleOcr.Line line in engine.Read(crop, 480)) if (line.Score >= 0.6) text.Append(line.Text).Append(' ');
            }
            string all = text.ToString();
            System.Text.RegularExpressions.Match q = Quantity.Match(all), m = AveragePrice.Match(all);
            if (!q.Success) return;
            ForgeCatalog.Rune rune = runes[cell];
            int quantity = int.Parse(Digits(q.Groups[1].Value));
            long price = m.Success ? long.Parse(Digits(m.Groups[1].Value)) : 0;
            lock (Store)
            {
                Store.Stock[rune.Id] = quantity;
                if (price > 0) Store.Prices[rune.Id] = price;
                Store.Save();
            }
            Journal("bulle " + rune.Name + " : " + quantity + " en stock" + (price > 0 ? ", prix moyen " + price : ""));
            Process(hWnd, panel, false, null);   // conseil a jour (stock, couts)
        }

        // Derniere ligne du chat : si le jeu refuse la rune (« Cette caractéristique ne peut pas être davantage améliorée
        // sur cet objet actuellement »), la ligne conseillee est bloquee pour cet objet et le conseil passe a une autre.
        private void CheckChat(IntPtr hWnd, Bitmap image)
        {
            if (layout.Chat.IsEmpty || Session == null || Session.Panel == null) return;
            byte[] chat = Area(image, layout.Chat);
            if (!Differs(chat, chatSeen)) { chatPrevious = chat; return; }
            if (Differs(chat, chatPrevious)) { chatPrevious = chat; return; }   // attendre une image stable
            chatSeen = chat;
            string text = ForgeReader.ReadChat(image, layout);
            string key = ForgeCatalog.LabelKey(text, false);
            if (!key.Contains("davantageameliore") && !key.Contains("peutpasetredavantage")) return;
            Advice last = Session.LastAdvice;
            if (last == null || last.Line == null || last.Line.Effect == null) return;
            Session.Blocked.Add(last.Line.Effect.Id);
            Journal("refusée par le jeu : " + last.Line.Effect.Name + " (" + text + ")");
            Process(hWnd, Session.Panel, false, null);
        }

        private static byte[] Area(Bitmap image, Rectangle area)
        {
            Rectangle zone = Rectangle.Intersect(area, new Rectangle(0, 0, image.Width, image.Height));
            if (zone.Width < 2 || zone.Height < 2) return new byte[0];
            List<byte> samples = new List<byte>();
            System.Drawing.Imaging.BitmapData data = image.LockBits(zone, System.Drawing.Imaging.ImageLockMode.ReadOnly,
                System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            byte[] row = new byte[zone.Width * 4];
            for (int y = 0; y < zone.Height; y += 2)
            {
                System.Runtime.InteropServices.Marshal.Copy(new IntPtr(data.Scan0.ToInt64() + (long)y * data.Stride), row, 0, row.Length);
                for (int x = 0; x < zone.Width; x += 2) samples.Add((byte)((row[x * 4] + row[x * 4 + 1] * 2 + row[x * 4 + 2]) / 4));
            }
            image.UnlockBits(data);
            return samples.ToArray();
        }

        private static string Digits(string text)
        {
            System.Text.StringBuilder digits = new System.Text.StringBuilder();
            foreach (char c in text) if (char.IsDigit(c)) digits.Append(c);
            return digits.Length > 0 ? digits.ToString() : "0";
        }

        // Bilan d'une session (objet), ajoute a forgemagie-sessions.txt quand on passe a un autre objet.
        private void Archive(ForgeSession session)
        {
            if (session == null || session.Passes.Count == 0) return;
            long spent;
            lock (Store) spent = session.Spent(Store);
            DataLog.Append("forgemagie-sessions.txt", DateTime.Now.ToString("yyyy-MM-dd HH:mm") + " · " + session.ItemLabel + " · "
                + session.Passes.Count + " passes (" + session.Count(Outcome.Critical) + " SC, " + session.Count(Outcome.Neutral) + " SN, "
                + session.Count(Outcome.Failure) + " EC) · " + ForgeAdvisor.Kamas(spent) + Environment.NewLine);
        }

        // _completer_bornes / objets.completer_bornes : un Min ou Max non lu est repris de la lecture precedente de la meme ligne
        // (si c'est bien le meme objet : plus de la moitie des lignes en commun), sinon de l'objet reconnu ; jamais une borne
        // lue n'est changee. Une ligne qui reste sans borne est ecartee.
        private void CompleteBounds(ForgePanel panel)
        {
            if (!panel.Lines.Exists(l => l.BoundsMissing)) return;
            ForgePanel previous = Session != null ? Session.Panel : null;
            int common = previous == null ? 0 : panel.Lines.Count(l => l.Effect != null && previous.Lines.Exists(p => p.Effect != null && p.Effect.Id == l.Effect.Id));
            bool same = previous != null && 2 * common > panel.Lines.Count;
            ForgeCatalog.Item item = Recognize(panel);
            foreach (ForgeLine l in panel.Lines.Where(x => x.BoundsMissing && x.Effect != null).ToList())
            {
                ForgeLine old = same ? previous.Lines.Find(p => p.Effect != null && p.Effect.Id == l.Effect.Id && !p.BoundsMissing) : null;
                int[] own = item != null ? item.Lines.FirstOrDefault(o => o[0] == l.Effect.Id && (l.Min == int.MinValue || o[1] == l.Min) && (l.Max == int.MinValue || o[2] == l.Max)) : null;
                if (l.Min == int.MinValue) l.Min = old != null ? old.Min : own != null ? own[1] : int.MinValue;
                if (l.Max == int.MinValue) l.Max = old != null ? old.Max : own != null ? own[2] : int.MinValue;
                l.BoundsMissing = l.Min == int.MinValue || l.Max == int.MinValue;
            }
            foreach (ForgeLine l in panel.Lines.Where(x => x.BoundsMissing).ToList())
            {
                panel.Warnings.Add("ligne « " + l.Label + " » : min ou max non lu");
                panel.Lines.Remove(l);
            }
        }

        private List<HistoryRow> panelHistory;

        // Stock lu sur les cases du tableau (cases_runes) : a l'ouverture puis toutes les 15 s quand rien ne bouge ; une case
        // illisible ne change rien.
        private void ReadStocks(IntPtr hWnd, Bitmap image, ForgePanel panel)
        {
            lastStocks = DateTime.UtcNow;
            Dictionary<int, int> stocks = ForgeReader.ReadCellStocks(image, panel);
            if (stocks.Count == 0) return;
            bool changed = false;
            lock (Store)
            {
                foreach (KeyValuePair<int, int> s in stocks)
                {
                    int old;
                    if (!Store.Stock.TryGetValue(s.Key, out old) || old != s.Value) { Store.Stock[s.Key] = s.Value; changed = true; }
                }
                if (changed) Store.Save();
            }
            if (changed) Process(hWnd, panel, false, null);
        }

        // analyse.py : une ligne par passe (objet avant / apres : valeur, min, max de chaque ligne et reliquat ; runes lues).
        private void Analyse(ForgePanel before, ForgePanel after, List<ForgePass> passes)
        {
            Func<ForgePanel, object> state = p => p == null ? null : new Dictionary<string, object>
            {
                { "reliquat", p.Reliquat },
                { "lignes", p.Lines.Where(l => l.Effect != null).Select(l => new Dictionary<string, object> { { "ligne", l.Effect.Name }, { "valeur", l.Value }, { "min", l.Min }, { "max", l.Max } }).ToList() },
            };
            Dictionary<string, object> row = new Dictionary<string, object>
            {
                { "heure", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") }, { "objet", Session != null ? Session.ItemLabel : "" }, { "avant", state(before) }, { "apres", state(after) },
                { "runes", passes.Select(p => new Dictionary<string, object> { { "rune", p.Rune != null ? p.Rune.Name : null }, { "issue", p.Outcome.ToString() }, { "estimee", p.Estimated }, { "detail", p.Detail } }).ToList() },
            };
            DataLog.Append("forgemagie-analyse.jsonl", System.Text.Json.JsonSerializer.Serialize(row) + Environment.NewLine);
        }

        private void Raise(ForgeState state)
        {
            Action<ForgeState> handler = Changed;
            if (handler != null) handler(state);
        }

        // Empreinte fine de la colonne des valeurs et du reliquat (la ou une passe change quelque chose) : luminosite
        // d'un point sur deux. Un chiffre qui change suffit a la faire varier (voir Differs).
        private static byte[] Signature(Bitmap image, ForgeReader.Layout layout)
        {
            List<byte> samples = new List<byte>();
            foreach (Rectangle area in new[] { layout.Values, layout.ReliquatZone })
            {
                Rectangle zone = Rectangle.Intersect(area, new Rectangle(0, 0, image.Width, image.Height));
                if (zone.Width < 2 || zone.Height < 2) continue;
                System.Drawing.Imaging.BitmapData data = image.LockBits(zone, System.Drawing.Imaging.ImageLockMode.ReadOnly,
                    System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                byte[] row = new byte[zone.Width * 4];
                for (int y = 0; y < zone.Height; y += 2)
                {
                    System.Runtime.InteropServices.Marshal.Copy(new IntPtr(data.Scan0.ToInt64() + (long)y * data.Stride), row, 0, row.Length);
                    for (int x = 0; x < zone.Width; x += 2)
                    {
                        int i = x * 4;
                        samples.Add((byte)((row[i] + row[i + 1] * 2 + row[i + 2]) / 4));
                    }
                }
                image.UnlockBits(data);
            }
            return samples.ToArray();
        }

        // Vrai si au moins 6 points ont nettement change (un chiffre, une pastille).
        private static bool Differs(byte[] a, byte[] b)
        {
            if (a == null || b == null || a.Length != b.Length) return true;
            int changed = 0;
            for (int i = 0; i < a.Length; i++)
            {
                if (Math.Abs(a[i] - b[i]) > 40 && ++changed >= 6) return true;
            }
            return false;
        }

        // Objet reconnu a ses lignes min/max ; s'il y en a plusieurs, celui dont le nom est lu au-dessus de l'historique.
        private static ForgeCatalog.Item Recognize(ForgePanel panel)
        {
            List<int[]> lines = new List<int[]>();
            foreach (ForgeLine line in panel.Lines)
            {
                // Une ligne d'exo n'a pas de bornes : seules les lignes a max > 0 comptent.
                if (line.Effect != null && line.Max > 0 && !line.BoundsMissing) lines.Add(new[] { line.Effect.Id, line.Min, line.Max });
            }
            List<ForgeCatalog.Item> items = ForgeCatalog.Instance.Match(lines);
            if (items.Count == 0) return null;
            if (items.Count > 1 && panel.ItemName.Length > 0)
            {
                string name = ForgeCatalog.LabelKey(panel.ItemName, false);
                ForgeCatalog.Item named = items.Find(delegate(ForgeCatalog.Item i) { return ForgeCatalog.LabelKey(i.Name, false) == name; });
                if (named != null) return named;
            }
            return items[0];
        }

        // Meme objet : meme fiche du catalogue et memes lignes (effet, min, max) que la session en cours.
        private static bool SameItem(ForgeSession session, ForgeCatalog.Item item, ForgePanel panel)
        {
            if ((session.Item == null) != (item == null)) return false;
            if (item != null && session.Item.Id != item.Id) return false;
            ForgePanel known = session.Panel;
            if (known == null) return true;
            foreach (ForgeLine line in panel.Lines)
            {
                if (line.Effect == null || line.Max == 0) continue;   // une exo apparue ne change pas d'objet
                if (!known.Lines.Exists(delegate(ForgeLine l) { return l.Effect != null && l.Effect.Id == line.Effect.Id && l.Min == line.Min && l.Max == line.Max; }))
                    return false;
            }
            return true;
        }

        // Journal texte (aucune image) : forgemagie.txt dans %AppData%\Dofuxya.
        private static void Journal(string text)
        {
            DataLog.Append("forgemagie.txt", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + " " + text + Environment.NewLine);
        }
    }
}
