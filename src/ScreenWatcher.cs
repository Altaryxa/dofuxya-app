using System;
using System.Collections.Generic;
using System.Drawing;

namespace DofuxyaManager
{
    // Lecture continue de la fenetre Dofus au premier plan (reservee a l'auteur, F-50), faite pour ne pas peser
    // sur le jeu :
    // - une lecture complete toutes les 30 s (ou au changement de fenetre) repere les zones utiles :
    //   chat, barre d'XP, fiche Caracteristiques ;
    // - chaque seconde, seules ces zones sont copiees depuis l'ecran et comparees a grands traits ;
    // - une zone n'est relue que si elle a change ET qu'elle est stable depuis la seconde precedente
    //   (on attend la fin d'un defilement avant de lire).
    // Appele toujours depuis un seul fil a la fois.
    internal class ScreenWatcher
    {
        private static readonly TimeSpan FullEvery = TimeSpan.FromSeconds(30);

        private class Watched
        {
            public ScreenReader.Zone Zone;
            public byte[] Read;       // empreinte au moment de la derniere lecture
            public byte[] Previous;   // empreinte de la seconde precedente
        }

        private IntPtr window = IntPtr.Zero;
        private DateTime lastFull = DateTime.MinValue;
        private readonly List<Watched> zones = new List<Watched>();
        // Notification « Succès déverrouillé » : elle apparait quelques secondes dans un coin de la
        // fenetre, sur fond jaune vif. Chaque seconde, on mesure seulement la part de jaune de chaque
        // coin ; son texte est lu quand une notification y est (assez de jaune) et que le coin ne montre plus ce qui a
        // ete lu la derniere fois (nouvelle notification, ou une autre qui prend sa place quand plusieurs succes
        // tombent a la suite), une fois l'image du coin stable d'une seconde a l'autre (fin de l'apparition animee ;
        // au plus 3 s d'attente).
        private class CornerState
        {
            public readonly byte[][] Pending = new byte[4][];   // empreinte en attente de stabilite
            public readonly byte[][] Read = new byte[4][];      // empreinte lue en dernier (null : pas de notification)
            public readonly int[] Tries = new int[4];
        }

        private readonly CornerState front = new CornerState();

        // Fenetres qui viennent de changer de perso : pendant une minute, une lecture complete toutes les 5 s tant que
        // la barre d'XP (ou la fiche) du nouveau perso n'est pas retrouvee, pour lire son niveau sans attendre la
        // lecture complete suivante (l'ecran de chargement peut encore etre affiche au premier essai).
        // Rempli depuis le fil de l'interface, lu par le fil de lecture.
        private static readonly TimeSpan RefreshFor = TimeSpan.FromMinutes(1);
        private static readonly TimeSpan RefreshEvery = TimeSpan.FromSeconds(5);
        private readonly Dictionary<IntPtr, DateTime> refresh = new Dictionary<IntPtr, DateTime>();

        public void Refresh(IntPtr hWnd)
        {
            lock (refresh) refresh[hWnd] = DateTime.UtcNow + RefreshFor;
        }

        // Vrai si une lecture complete est due pour cette fenetre apres un changement de perso. "lastRead" est sa
        // derniere lecture complete et "found" dit si la barre d'XP ou la fiche y a ete trouvee.
        private bool RefreshDue(IntPtr hWnd, DateTime lastRead, bool found)
        {
            lock (refresh)
            {
                DateTime until;
                if (!refresh.TryGetValue(hWnd, out until)) return false;
                if (DateTime.UtcNow > until) { refresh.Remove(hWnd); return false; }
                // Premiere lecture apres le changement : toujours ; ensuite, seulement tant que rien n'est trouve.
                if (until - RefreshFor > lastRead) return true;
                if (found) { refresh.Remove(hWnd); return false; }
                return DateTime.UtcNow - lastRead > RefreshEvery;
            }
        }

        private static bool HasLevelZone(List<Watched> list)
        {
            return list.Exists(delegate(Watched w) { return w.Zone.Kind == "xp" || w.Zone.Kind == "fiche"; });
        }

        // Salve de succes : des qu'un succes d'un de mes persos est lu, les coins de toutes les fenetres en arriere-plan
        // sont surveilles chaque seconde pendant 30 s, pour lire la notification de chaque perso (le chat, partage par
        // le groupe, ne garde pas toutes les lignes d'une grosse salve). Rempli depuis le fil de l'interface.
        private static readonly TimeSpan BurstFor = TimeSpan.FromSeconds(30);
        private long burstUntil;

        public void Burst()
        {
            System.Threading.Interlocked.Exchange(ref burstUntil, (DateTime.UtcNow + BurstFor).Ticks);
        }

        public bool InBurst
        {
            get { return DateTime.UtcNow.Ticks < System.Threading.Interlocked.Read(ref burstUntil); }
        }

        private readonly Dictionary<IntPtr, CornerState> backCorners = new Dictionary<IntPtr, CornerState>();

        // Notifications de succes des fenetres en arriere-plan (capturees meme cachees). Une lecture par fenetre
        // qui en montre une nouvelle, null pour les autres.
        public Reading[] SweepToasts(IntPtr[] handles, string[] names)
        {
            Reading[] readings = new Reading[handles.Length];
            CornerState[] states = new CornerState[handles.Length];
            for (int n = 0; n < handles.Length; n++)
            {
                if (!backCorners.TryGetValue(handles[n], out states[n])) backCorners[handles[n]] = states[n] = new CornerState();
            }
            // Captures de toutes les fenetres a la fois : les notifications s'y succedent toutes les 2 s environ, une
            // fenetre apres l'autre les ferait rater. Le texte est lu ensuite, une fenetre apres l'autre (un seul
            // moteur de lecture).
            Bitmap[] images = new Bitmap[handles.Length];
            Bitmap[][] parts = new Bitmap[handles.Length][];
            System.Threading.Tasks.Parallel.For(0, handles.Length, delegate(int n)
            {
                Bitmap image = ScreenReader.CaptureWindow(handles[n]);
                if (image == null) return;
                images[n] = image;
                Rectangle[] corners = ScreenReader.Corners(handles[n]);
                parts[n] = new Bitmap[corners.Length];
                for (int i = 0; i < corners.Length; i++)
                {
                    Rectangle rect = Rectangle.Intersect(corners[i], new Rectangle(0, 0, image.Width, image.Height));
                    if (rect.Width >= 20 && rect.Height >= 10) parts[n][i] = image.Clone(rect, image.PixelFormat);
                }
            });
            try
            {
                for (int n = 0; n < handles.Length; n++)
                {
                    if (images[n] == null) continue;
                    readings[n] = CheckCorners(states[n], parts[n], names[n], true);
                    Diagnose(images[n], parts[n], names[n], readings[n]);
                }
            }
            finally
            {
                for (int n = 0; n < handles.Length; n++)
                {
                    if (images[n] != null) images[n].Dispose();
                    if (parts[n] != null) foreach (Bitmap part in parts[n]) if (part != null) part.Dispose();
                }
            }
            return readings;
        }

        // Diagnostic des salves (temporaire) : part de jaune des coins dans salves.txt, et une image a demi-taille de
        // chaque fenetre toutes les 2 s dans le dossier « salves » (300 images au plus), pour voir comment le jeu
        // affiche plusieurs notifications de succes dans une fenetre en arriere-plan.
        private readonly Dictionary<string, DateTime> diagnosed = new Dictionary<string, DateTime>();

        private void Diagnose(Bitmap image, Bitmap[] parts, string name, Reading reading)
        {
            lock (diagnosed) DiagnoseLocked(image, parts, name, reading);
        }

        private void DiagnoseLocked(Bitmap image, Bitmap[] parts, string name, Reading reading)
        {
            try
            {
                System.Text.StringBuilder line = new System.Text.StringBuilder();
                line.Append(DateTime.Now.ToString("HH:mm:ss.f")).Append(' ').Append(name).Append(" jaune");
                foreach (Bitmap part in parts)
                {
                    line.Append(' ').Append(part != null ? ScreenReader.YellowShare(part).ToString("0.00") : "-");
                }
                if (reading != null) line.Append(" lu : ").Append(string.Join(" | ", reading.Unlocked.ToArray()));
                DataLog.Append("salves.txt", line.Append(Environment.NewLine).ToString());

                // Image a chaque notification (assez de jaune dans un coin), sinon toutes les 2 s. Les plus anciennes
                // sont effacees au-dela de 300.
                bool toast = false;
                foreach (Bitmap part in parts) if (part != null && ScreenReader.YellowShare(part) > 0.1) toast = true;
                DateTime last;
                if (!toast && diagnosed.TryGetValue(name, out last) && DateTime.UtcNow - last < TimeSpan.FromSeconds(2)) return;
                diagnosed[name] = DateTime.UtcNow;
                string folder = System.IO.Path.Combine(AppPaths.DataFolder, "salves");
                System.IO.Directory.CreateDirectory(folder);
                string[] files = System.IO.Directory.GetFiles(folder, "*.jpg");
                if (files.Length >= 300)
                {
                    Array.Sort(files, StringComparer.Ordinal);
                    for (int i = 0; i <= files.Length - 300; i++) System.IO.File.Delete(files[i]);
                }
                using (Bitmap half = new Bitmap(image, image.Width / 2, image.Height / 2))
                {
                    half.Save(System.IO.Path.Combine(folder, DateTime.Now.ToString("yyyyMMdd-HHmmss-f") + "-" + name + ".jpg"),
                        System.Drawing.Imaging.ImageFormat.Jpeg);
                }
            }
            catch (Exception)
            {
            }
        }

        // Renvoie un releve quand quelque chose a ete lu, sinon null.
        public Reading Tick(IntPtr hWnd, string name)
        {
            bool due = RefreshDue(hWnd, hWnd == window ? lastFull : DateTime.MinValue, hWnd == window && HasLevelZone(zones));
            if (due || hWnd != window || DateTime.UtcNow - lastFull > FullEvery) return Full(hWnd, name);

            Reading reading = WatchCorners(hWnd, name);
            foreach (Watched watched in zones)
            {
                using (Bitmap image = ScreenReader.CaptureArea(hWnd, watched.Zone.Rect))
                {
                    if (image == null) continue;
                    byte[] signature = ScreenReader.Signature(image);
                    bool stable = !ScreenReader.Differs(signature, watched.Previous);
                    watched.Previous = signature;
                    if (!stable || !ScreenReader.Differs(signature, watched.Read)) continue;
                    watched.Read = signature;
                    if (reading == null) reading = new Reading { At = DateTime.Now };
                    ScreenReader.ReadZone(reading, image, name, watched.Zone.Kind);
                }
            }
            return reading;
        }

        // ---------- Fenetres en arriere-plan ----------

        // Un passage dans une fenetre en arriere-plan : seulement son chat et sa barre d'XP, reperes
        // par une lecture complete (la premiere fois, puis toutes les 5 minutes). La fenetre est
        // capturee meme cachee ; le texte n'est lu que si une de ces zones a change et qu'elle n'a plus
        // bouge depuis le passage precedent (fin d'un defilement).
        private static readonly TimeSpan BackgroundFullEvery = TimeSpan.FromMinutes(5);

        private class Background
        {
            public DateTime LastFull;
            public readonly List<Watched> Zones = new List<Watched>();
        }

        private readonly Dictionary<IntPtr, Background> background = new Dictionary<IntPtr, Background>();

        public Reading Sweep(IntPtr hWnd, string name)
        {
            Background state;
            using (Bitmap image = ScreenReader.CaptureWindow(hWnd))
            {
                if (image == null) return null;
                bool known = background.TryGetValue(hWnd, out state);
                if (!known || RefreshDue(hWnd, state.LastFull, HasLevelZone(state.Zones))
                    || DateTime.UtcNow - state.LastFull > BackgroundFullEvery)
                {
                    state = new Background { LastFull = DateTime.UtcNow };
                    background[hWnd] = state;
                    Reading full = new Reading { At = DateTime.Now };
                    List<ScreenReader.Zone> found = new List<ScreenReader.Zone>();
                    ScreenReader.ReadFull(full, image, name, found);
                    foreach (ScreenReader.Zone zone in found)
                    {
                        if (zone.Kind == "chat" || zone.Kind == "xp") state.Zones.Add(Watch(image, zone));
                    }
                    return full;
                }

                Reading reading = null;
                foreach (Watched watched in state.Zones)
                {
                    Rectangle rect = Rectangle.Intersect(watched.Zone.Rect, new Rectangle(0, 0, image.Width, image.Height));
                    if (rect.Width < 20 || rect.Height < 10) continue;
                    using (Bitmap part = image.Clone(rect, image.PixelFormat))
                    {
                        byte[] signature = ScreenReader.Signature(part);
                        bool stable = !ScreenReader.Differs(signature, watched.Previous);
                        watched.Previous = signature;
                        if (!stable || !ScreenReader.Differs(signature, watched.Read)) continue;
                        watched.Read = signature;
                        if (reading == null) reading = new Reading { At = DateTime.Now };
                        ScreenReader.ReadZone(reading, part, name, watched.Zone.Kind);
                    }
                }
                return reading;
            }
        }

        // Oublie les fenetres fermees.
        public void Forget(ICollection<IntPtr> open)
        {
            List<IntPtr> gone = new List<IntPtr>();
            foreach (IntPtr hWnd in background.Keys)
            {
                if (!open.Contains(hWnd)) gone.Add(hWnd);
            }
            foreach (IntPtr hWnd in gone) background.Remove(hWnd);
            gone.Clear();
            foreach (IntPtr hWnd in backCorners.Keys)
            {
                if (!open.Contains(hWnd)) gone.Add(hWnd);
            }
            foreach (IntPtr hWnd in gone) backCorners.Remove(hWnd);
        }

        private Reading WatchCorners(IntPtr hWnd, string name)
        {
            Rectangle[] corners = ScreenReader.Corners(hWnd);
            Bitmap[] parts = new Bitmap[corners.Length];
            try
            {
                for (int i = 0; i < corners.Length; i++) parts[i] = ScreenReader.CaptureArea(hWnd, corners[i]);
                // Notification au premier plan : les autres persos du groupe recoivent souvent les memes en meme temps.
                return CheckCorners(front, parts, name, false, Burst);
            }
            finally
            {
                foreach (Bitmap part in parts) if (part != null) part.Dispose();
            }
        }

        // Lit la notification de succes des coins qui en montrent une nouvelle (voir CornerState). "immediate" : sans
        // attendre que l'image soit stable (fenetres en arriere-plan pendant une salve : les notifications s'y
        // succedent plus vite que les passages).
        private static Reading CheckCorners(CornerState state, Bitmap[] corners, string name, bool immediate, Action onToast = null)
        {
            Reading reading = null;
            for (int i = 0; i < corners.Length && i < 4; i++)
            {
                Bitmap image = corners[i];
                if (image == null) continue;
                // La notification occupe environ 13 % d'un coin et y est jaune aux deux tiers.
                if (ScreenReader.YellowShare(image) <= 0.1)
                {
                    state.Pending[i] = null;
                    state.Read[i] = null;
                    continue;
                }
                byte[] signature = ScreenReader.Signature(image);
                if (immediate)
                {
                    if (state.Read[i] != null && !ScreenReader.Differs(signature, state.Read[i])) continue;
                    state.Read[i] = signature;
                    if (reading == null) reading = new Reading { At = DateTime.Now };
                    ScreenReader.ReadZone(reading, image, name, "notification");
                    continue;
                }
                if (state.Pending[i] == null)
                {
                    if (state.Read[i] == null || ScreenReader.Differs(signature, state.Read[i]))
                    {
                        if (onToast != null) onToast();
                        state.Pending[i] = signature;
                        state.Tries[i] = 0;
                    }
                    continue;
                }
                bool stable = !ScreenReader.Differs(signature, state.Pending[i]);
                state.Pending[i] = signature;
                if (!stable && ++state.Tries[i] < 3) continue;
                state.Pending[i] = null;
                state.Read[i] = signature;
                if (reading == null) reading = new Reading { At = DateTime.Now };
                ScreenReader.ReadZone(reading, image, name, "notification");
            }
            return reading;
        }

        private Reading Full(IntPtr hWnd, string name)
        {
            window = hWnd;
            lastFull = DateTime.UtcNow;
            zones.Clear();
            using (Bitmap image = ScreenReader.CaptureArea(hWnd, Rectangle.Empty))
            {
                if (image == null) return null;
                Reading reading = new Reading { At = DateTime.Now };
                List<ScreenReader.Zone> found = new List<ScreenReader.Zone>();
                ScreenReader.ReadFull(reading, image, name, found);
                foreach (ScreenReader.Zone zone in found)
                {
                    // Les coins sont surveilles a part (WatchCorners).
                    if (zone.Kind != "notification") zones.Add(Watch(image, zone));
                }
                return reading;
            }
        }

        // Zone a surveiller, avec l'empreinte de son etat actuel.
        private static Watched Watch(Bitmap image, ScreenReader.Zone zone)
        {
            using (Bitmap part = image.Clone(zone.Rect, image.PixelFormat))
            {
                byte[] signature = ScreenReader.Signature(part);
                return new Watched { Zone = zone, Read = signature, Previous = signature };
            }
        }
    }
}
