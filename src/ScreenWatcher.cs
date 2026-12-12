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

        // Renvoie un releve quand quelque chose a ete lu, sinon null.
        public Reading Tick(IntPtr hWnd, string name)
        {
            bool due = RefreshDue(hWnd, hWnd == window ? lastFull : DateTime.MinValue, hWnd == window && HasLevelZone(zones));
            if (due || hWnd != window || DateTime.UtcNow - lastFull > FullEvery) return Full(hWnd, name);

            Reading reading = null;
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
                    // Les notifications sont surveillees a part (ToastWatcher).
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
