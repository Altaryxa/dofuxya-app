using System;
using System.Collections.Generic;
using System.Drawing;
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
        public readonly ForgeStore Store = ForgeStore.Load();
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
        private DateTime lastFull = DateTime.MinValue;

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
                    Process(hWnd, panel, true);
                    lastFull = DateTime.UtcNow;
                }
                return 120;
            }

            using (Bitmap image = ScreenReader.CaptureWindow(hWnd))
            {
                if (image == null) return 500;
                if (image.Size != layout.Client) { layout = null; return 50; }   // fenetre redimensionnee : on repere a nouveau
                byte[] signature = Signature(image, layout);
                if (!Differs(signature, processed))
                {
                    previous = signature;
                    busySent = false;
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
                        if (++misses < 8) return 150;
                        misses = 0;
                        layout = null;
                        Hide(hWnd);
                        return 150;
                    }
                    layout = found;
                    lastFull = DateTime.UtcNow;
                    Process(hWnd, full, true);
                }
                else
                {
                    Process(hWnd, fast, false);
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

        private void Process(IntPtr hWnd, ForgePanel panel, bool full)
        {
            Visible = true;
            ForgeCatalog.Item item = full || Session == null ? Recognize(panel) : Session.Item;
            if (Session == null || (full && !SameItem(Session, item, panel)))
            {
                Session = new ForgeSession { Item = item, ItemLabel = item != null ? item.Name + " (niv. " + item.Level + ")" : "Objet non reconnu" };
                Journal("--- " + Session.ItemLabel);
            }
            if (full && panel.ItemName.Length == 0 && Session.Panel != null) panel.ItemName = Session.Panel.ItemName;
            ForgePass pass = Session.Commit(panel);
            if (pass != null)
            {
                lock (Store) Store.Record(pass);
                Journal(pass.Outcome + " " + (pass.Rune != null ? pass.Rune.Name : "?") + (pass.Estimated ? " (estimée)" : "")
                    + " : " + pass.Detail + " · reliquat " + pass.ReliquatBefore + " -> " + pass.ReliquatAfter);
            }
            Advice advice;
            lock (Store) advice = ForgeAdvisor.Advise(Session.Panel, Store.GoalFor(Session.Item != null ? Session.Item.Id : 0), Store, Session);
            Session.LastAdvice = advice;
            Raise(new ForgeState { Window = hWnd, Visible = true, Session = Session, Advice = advice, NewPass = pass });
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
                if (line.Effect != null && line.Max > 0) lines.Add(new[] { line.Effect.Id, line.Min, line.Max });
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
