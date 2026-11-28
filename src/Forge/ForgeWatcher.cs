using System;
using System.Collections.Generic;
using System.Drawing;
using System.Text;

namespace DofuxyaManager.Forge
{
    // Ce que l'assistant doit afficher apres une lecture.
    internal sealed class ForgeState
    {
        public IntPtr Window;
        public bool Visible;          // atelier ouvert dans la fenetre au premier plan
        public ForgeSession Session;
        public Advice Advice;
        public ForgePass NewPass;
    }

    // Surveille l'atelier de forgemagie dans la fenetre Dofus au premier plan (appele depuis un seul fil, en
    // priorite basse). Atelier ferme : un coup d'oeil toutes les 2,5 s (reperes seulement) ; ouvert : lecture
    // complete a chaque appel. Observation seule.
    internal sealed class ForgeWatcher
    {
        private static readonly TimeSpan LookEvery = TimeSpan.FromSeconds(2.5);
        private DateTime lastLook = DateTime.MinValue;
        private bool visible;
        public ForgeSession Session;
        public readonly ForgeStore Store = ForgeStore.Load();

        public ForgeState Tick(IntPtr hWnd)
        {
            if (!visible && DateTime.UtcNow - lastLook < LookEvery) return null;
            lastLook = DateTime.UtcNow;
            ForgePanel panel;
            using (Bitmap image = ScreenReader.CaptureArea(hWnd, Rectangle.Empty))
            {
                if (image == null) return Hidden(hWnd);
                panel = ForgeReader.Read(image);
            }
            if (panel == null || panel.Lines.Count == 0) return Hidden(hWnd);
            visible = true;

            ForgeCatalog.Item item = Recognize(panel);
            if (Session == null || !SameItem(Session, item, panel))
            {
                Session = new ForgeSession { Item = item, ItemLabel = item != null ? item.Name + " (niv. " + item.Level + ")" : "Objet non reconnu" };
                Journal("--- " + Session.ItemLabel);
            }
            ForgePass pass = Session.Update(panel);
            if (pass != null)
            {
                Journal(pass.Outcome + " " + (pass.Rune != null ? pass.Rune.Name : "?") + (pass.Estimated ? " (estimée)" : "")
                    + " : " + pass.Detail + " · reliquat " + pass.ReliquatBefore + " -> " + pass.ReliquatAfter);
            }
            Advice advice = null;
            if (Session.Panel != null)
            {
                lock (Store)
                {
                    advice = ForgeAdvisor.Advise(Session.Panel, Store.GoalFor(Session.Item != null ? Session.Item.Id : 0), Store);
                }
                Session.LastAdvice = advice;
            }
            return new ForgeState { Window = hWnd, Visible = true, Session = Session, Advice = advice, NewPass = pass };
        }

        private ForgeState Hidden(IntPtr hWnd)
        {
            if (!visible) return null;
            visible = false;
            return new ForgeState { Window = hWnd, Visible = false, Session = Session };
        }

        // Objet reconnu a ses lignes min/max ; s'il y en a plusieurs, celui dont le nom est lu au-dessus de l'historique.
        private static ForgeCatalog.Item Recognize(ForgePanel panel)
        {
            List<int[]> lines = new List<int[]>();
            foreach (ForgeLine line in panel.Lines)
            {
                // Une ligne d'exo ou d'over n'a pas les bornes de l'objet : seules les lignes a min > 0 comptent.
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
            DataLog.Append("forgemagie.txt", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " " + text + Environment.NewLine);
        }
    }
}
