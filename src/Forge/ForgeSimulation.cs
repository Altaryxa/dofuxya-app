using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace DofuxyaManager.Forge
{
    // Estimations par simulation (Monte-Carlo), comme forge/estimation.py et forge/cout_exo.py d'Assistant Forge : le
    // conseil est rejoue sur une copie de l'objet ; a chaque passe l'issue est tiree avec les chances de la ligne, la loi
    // du puits est appliquee (reliquat = max(0, reliquat - poids + poids perdu)) et le poids manquant est retire a des
    // lignes tirees au hasard. Ce sont des ESTIMATIONS, pas des promesses.
    internal static class ForgeSimulation
    {
        private const double PoidsLigneLourde = 0.75;   // POIDS_LIGNE_LOURDE
        private const double PoidsLigneOver = 4.5;      // POIDS_LIGNE_OVER
        private const double PoidsLigneBase = 0.15;     // POIDS_LIGNE_BASE
        private const double PartPerteComplete = 0.1;   // PART_PERTE_COMPLETE

        public sealed class Game
        {
            public bool Done;
            public int Passes, Failures;
            public long Kamas;
            public string Status = "";
            public HashSet<string> NoPrice = new HashSet<string>();
        }

        private static double Pp(ForgeLine l) { return l.Effect != null ? l.Effect.Weight : 0; }

        // _poids_tirage : chance relative qu'une ligne encaisse une perte.
        private static double DrawWeight(ForgeLine l, double manque)
        {
            if (l.Max > 0 && l.Value > l.Max) return PoidsLigneOver;
            if (l.Max == 1 && l.Effect != null && (l.Effect.Id == 111 || l.Effect.Id == 128 || l.Effect.Id == 117)) return PoidsLigneBase;
            return Pp(l) <= manque + 1e-9 ? 1.0 : PoidsLigneLourde;
        }

        // _perdre : retire `manque` de poids a des lignes tirees au hasard ; renvoie le surplus rendu en reliquat.
        public static double Lose(ForgePanel p, double manque, Random rng, ForgeLine exclu)
        {
            for (int g = 0; g < 30 && manque > 1e-9; g++)
            {
                List<ForgeLine> cand = p.Lines.Where(l => l.Value > 0 && l != exclu && Pp(l) > 0).ToList();
                if (cand.Count == 0) cand = p.Lines.Where(l => l.Value > 0 && Pp(l) > 0).ToList();
                if (cand.Count == 0) break;
                double[] w = cand.Select(l => DrawWeight(l, manque)).ToArray();
                double r = rng.NextDouble() * w.Sum();
                int k = 0;
                while (k < w.Length - 1 && r > w[k]) { r -= w[k]; k++; }
                ForgeLine line = cand[k];
                double pp = Pp(line);
                int pts = rng.NextDouble() < PartPerteComplete ? (int)Math.Ceiling(manque / pp - 1e-9) : Math.Max(1, (int)Math.Ceiling(rng.NextDouble() * manque / pp));
                pts = Math.Min(pts, line.Value);
                line.Value -= pts;
                manque -= pts * pp;
            }
            return manque < 0 ? -manque : 0;
        }

        public static ForgePanel Copy(ForgePanel panel)
        {
            ForgePanel cp = new ForgePanel { Reliquat = panel.Reliquat, Profession = panel.Profession, ItemName = panel.ItemName, Table = panel.Table };
            foreach (ForgeLine l in panel.Lines)
                cp.Lines.Add(new ForgeLine { Effect = l.Effect, Label = l.Label, Value = l.Value, Min = l.Min, Max = l.Max, Percent = l.Percent, Row = l.Row, Cells = l.Cells, HiddenFromView = l.HiddenFromView });
            return cp;
        }

        // _une_partie : joue le conseil jusqu'a « exo » ou « atteint » (ou `cap` passes).
        public static Game Play(ForgePanel start, ItemGoal goal, ForgeStore store, ForgeSession session, Random rng, int cap, bool untilExo = true)
        {
            ForgePanel p = Copy(start);
            double rel = p.Reliquat ?? 0;
            Game game = new Game();
            while (game.Passes < cap)
            {
                p.Reliquat = Math.Round(rel, 3);
                Advice c = ForgeAdvisor.Advise(p, goal, store, session, false);
                if (c.Rune == null || c.Status == "exo" || c.Status == "atteint" || c.Line == null)
                {
                    game.Done = c.Status == "exo" || c.Status == "atteint" || c.Rune == null;
                    game.Status = c.Status;
                    return game;
                }
                long price = store.Price(c.Rune.Id);
                if (price > 0) game.Kamas += price; else game.NoPrice.Add(ForgeAdvisor.ShortName(c.Rune));
                ForgeLine l = p.Lines.Find(x => x.Effect != null && c.Line.Effect != null && x.Effect.Id == c.Line.Effect.Id);
                if (l == null) { game.Status = "inconnu"; return game; }
                Chances ch = ForgeModel.LineChances(session, l, c.Rune.Bonus, l.Value);
                double x2 = rng.NextDouble(), w = c.Weight;
                if (x2 < ch.Critical) l.Value += c.Rune.Bonus;
                else
                {
                    double pay = Math.Min(rel, w);
                    rel -= pay;
                    double besoin = w - pay;
                    bool gagne = x2 < ch.Critical + ch.Neutral;
                    if (gagne) l.Value += c.Rune.Bonus; else game.Failures++;
                    if (besoin > 1e-9) rel += Lose(p, besoin, rng, gagne ? l : null);
                }
                game.Passes++;
            }
            game.Status = "cap";
            return game;
        }

        public sealed class Estimate
        {
            public int Games, Finished, Median, P10, P90, Cap;
            public double Failures, In20, In50, In100;
            public long KamasMedian, KamasP10, KamasP90;
            public double KamasPerPass;
            public List<string> NoPrice = new List<string>();
        }

        // estimer / estimer_cout : resume de `games` parties simulees a partir de l'etat donne.
        public static Estimate Run(ForgePanel panel, ItemGoal goal, ForgeStore store, ForgeSession session, int games, int cap, int seed, TimeSpan? limit = null)
        {
            if (panel.Lines.Count == 0 || !panel.Reliquat.HasValue) return null;
            Random rng = new Random(seed);
            DateTime start = DateTime.UtcNow;
            List<Game> res = new List<Game>();
            while (res.Count < games && (res.Count < 5 || limit == null || DateTime.UtcNow - start < limit.Value))
                res.Add(Play(panel, goal, store, session, rng, cap));
            List<int> ns = res.Select(r => r.Passes).OrderBy(n => n).ToList();
            List<Game> fin = res.Where(r => r.Done).ToList();
            List<long> ks = fin.Select(r => r.Kamas).OrderBy(k => k).ToList();
            if (ks.Count == 0) ks.Add(0);
            Func<List<int>, double, int> q = (v, f) => v[Math.Min(v.Count - 1, (int)(f * v.Count))];
            Func<List<long>, double, long> qk = (v, f) => v[Math.Min(v.Count - 1, (int)(f * v.Count))];
            int passes = fin.Sum(r => r.Passes);
            return new Estimate
            {
                Games = res.Count, Finished = fin.Count, Cap = cap, Median = q(ns, 0.5), P10 = q(ns, 0.1), P90 = q(ns, 0.9),
                Failures = res.Average(r => (double)r.Failures),
                In20 = fin.Count(r => r.Passes <= 20) / (double)res.Count, In50 = fin.Count(r => r.Passes <= 50) / (double)res.Count, In100 = fin.Count(r => r.Passes <= 100) / (double)res.Count,
                KamasMedian = qk(ks, 0.5), KamasP10 = qk(ks, 0.1), KamasP90 = qk(ks, 0.9), KamasPerPass = passes > 0 ? fin.Sum(r => (double)r.Kamas) / passes : 0,
                NoPrice = res.SelectMany(r => r.NoPrice).Distinct().OrderBy(s => s).ToList(),
            };
        }

        public static string Text(Estimate e)
        {
            if (e == null) return "Estimation impossible : l'objet n'est pas lu en entier ou le reliquat est inconnu.";
            string t = "Estimation sur " + e.Games + " parties simulées : il reste en général " + e.Median + " runes (1 fois sur 10 moins de " + e.P10
                + ", 1 fois sur 10 plus de " + e.P90 + "), avec environ " + Math.Round(e.Failures) + " échecs. Chance de finir en 20 runes : " + Pct(e.In20)
                + ", en 50 : " + Pct(e.In50) + ", en 100 : " + Pct(e.In100) + ".";
            if (e.Finished < e.Games) t += " " + (e.Games - e.Finished) + " parties n'ont pas fini en " + e.Cap + " runes.";
            if (e.Finished > 0 && e.KamasMedian > 0)
            {
                t += " Coût estimé pour finir : environ " + About(e.KamasMedian) + " kamas (entre " + About(e.KamasP10) + " et " + About(e.KamasP90)
                    + " dans 8 cas sur 10), environ " + About(e.KamasPerPass) + " kamas par rune.";
            }
            if (e.NoPrice.Count > 0) t += " Runes sans prix, comptées à 0 : " + string.Join(", ", e.NoPrice.Take(6).ToArray()) + (e.NoPrice.Count > 6 ? "…" : "") + ".";
            return t + " C'est une estimation, pas une promesse.";
        }

        // texte_comparaison : objectif actuel, puis le meme avec 1 point de marge de plus sur chaque ligne.
        public static string Compare(ForgePanel panel, ItemGoal goal, ForgeStore store, ForgeSession session, int games = 40)
        {
            Estimate e1 = Run(panel, goal, store, session, games, 150, 1);
            if (e1 == null) return Text(null);
            ForgeStore souple = Soften(store);
            Estimate e2 = Run(panel, goal, souple, session, games, 150, 2);
            string t = Text(e1);
            if (e2 != null)
                t += "\n\nSi tu acceptes 1 point de moins sur chaque ligne (marge " + souple.DefaultMargin + " au lieu de " + store.DefaultMargin + ") : " + e2.Median
                    + " runes au milieu (1 fois sur 10 plus de " + e2.P90 + "), chance de finir en 50 runes " + Pct(e2.In50) + " au lieu de " + Pct(e1.In50) + ".";
            return t;
        }

        private static ForgeStore Soften(ForgeStore store)
        {
            ForgeStore s = (ForgeStore)typeof(object).GetMethod("MemberwiseClone", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic).Invoke(store, null);
            s.DefaultMargin = store.DefaultMargin + 1;
            return s;
        }

        // ---------- Cout jusqu'a l'exo (cout_exo.py) ----------

        // 1. premier essai : runes conseillees jusqu'a « tente l'exo » ; 2. cycle apres un echec : l'exo rate (son poids est paye
        // par le reliquat puis par des lignes au hasard), puis remontee jusqu'au prochain essai ; 3. nombre d'essais selon ta
        // chance d'exo ; total = premier essai + chaque echec (rune d'exo + remontee) + la rune d'exo qui passe, tire 4 000 fois.
        public static string CostToExo(ForgePanel panel, ItemGoal goal, ForgeStore store, ForgeSession session)
        {
            if (goal == null || goal.ExoList.Count == 0) return "Coche une exo dans l'onglet Objectif pour estimer le coût jusqu'à l'exo.";
            if (!panel.Reliquat.HasValue) return "Reliquat inconnu : estimation impossible.";
            Random rng = new Random(7);
            List<long> firsts = new List<long>(), cycles = new List<long>();
            List<int> firstPasses = new List<int>(), cyclePasses = new List<int>();
            ForgeCatalog.Rune exoRune = null;
            double p = store.ChanceExo;
            for (int i = 0; i < 12; i++)
            {
                ForgePanel cp = Copy(panel);
                Game g = Play(cp, goal, store, session, rng, 300);
                if (!g.Done) continue;
                firsts.Add(g.Kamas); firstPasses.Add(g.Passes);
                // Etat au moment de tenter l'exo, puis cycles d'echec + remontee.
                ForgePanel state = Advance(cp, goal, store, session, rng);
                Advice a = ForgeAdvisor.Advise(state, goal, store, session, false);
                if (a.Rune == null) continue;
                exoRune = a.Rune;
                double cpEx;
                if (goal.ExoChances.TryGetValue(a.Rune.Effect, out cpEx)) p = cpEx;
                for (int k = 0; k < 3; k++)
                {
                    double w = a.Weight, rel = state.Reliquat ?? 0;
                    double pay = Math.Min(rel, w);
                    state.Reliquat = rel - pay;
                    if (w - pay > 1e-9) state.Reliquat += Lose(state, w - pay, rng, null);
                    Game up = Play(state, goal, store, session, rng, 300);
                    if (!up.Done) break;
                    cycles.Add(up.Kamas + store.Price(a.Rune.Id)); cyclePasses.Add(up.Passes + 1);
                    state = Advance(state, goal, store, session, rng);
                }
            }
            if (firsts.Count == 0 || exoRune == null) return "Coût jusqu'à l'exo impossible à estimer : le jet n'atteint pas le presque parfait dans les parties simulées.";
            if (cycles.Count == 0) { cycles.Add(store.Price(exoRune.Id)); cyclePasses.Add(1); }
            List<double> totals = new List<double>(), passes = new List<double>();
            for (int d = 0; d < 4000; d++)
            {
                int tries = 1;
                while (rng.NextDouble() >= p && tries < 2000) tries++;
                int f = rng.Next(firsts.Count);
                double total = firsts[f] + store.Price(exoRune.Id), n = firstPasses[f] + 1;
                for (int k = 1; k < tries; k++) { int c = rng.Next(cycles.Count); total += cycles[c]; n += cyclePasses[c]; }
                totals.Add(total); passes.Add(n);
            }
            totals.Sort(); passes.Sort();
            Func<List<double>, double, double> q = (v, f) => v[Math.Min(v.Count - 1, (int)(f * v.Count))];
            string t = "Coût estimé jusqu'à l'exo (" + ForgeAdvisor.ShortName(exoRune) + ", " + (p * 100).ToString("0.###", CultureInfo.GetCultureInfo("fr-FR"))
                + " % par tentative) : environ " + About(q(totals, 0.5)) + " kamas (entre " + About(q(totals, 0.1)) + " et " + About(q(totals, 0.9))
                + " dans 8 cas sur 10), environ " + About(q(passes, 0.5)) + " runes.";
            if (store.Price(exoRune.Id) <= 0) t += " Prix de la rune d'exo inconnu (compté à 0).";
            return t + " Hypothèses non vérifiées en jeu : une exo ratée se comporte comme un échec ordinaire. Estimation, pas une promesse.";
        }

        // Rejoue le conseil (sans tirage) jusqu'a « tente l'exo » pour obtenir l'etat du moment de l'essai.
        private static ForgePanel Advance(ForgePanel start, ItemGoal goal, ForgeStore store, ForgeSession session, Random rng)
        {
            ForgePanel p = Copy(start);
            for (int i = 0; i < 300; i++)
            {
                Advice c = ForgeAdvisor.Advise(p, goal, store, session, false);
                if (c.Rune == null || c.Line == null || c.Status != "en_cours") return p;
                ForgeLine l = p.Lines.Find(x => x.Effect != null && x.Effect.Id == c.Line.Effect.Id);
                if (l == null) return p;
                Chances ch = ForgeModel.LineChances(session, l, c.Rune.Bonus, l.Value);
                double x2 = rng.NextDouble(), rel = p.Reliquat ?? 0;
                if (x2 < ch.Critical) l.Value += c.Rune.Bonus;
                else
                {
                    double pay = Math.Min(rel, c.Weight);
                    rel -= pay;
                    bool gagne = x2 < ch.Success;
                    if (gagne) l.Value += c.Rune.Bonus;
                    if (c.Weight - pay > 1e-9) rel += Lose(p, c.Weight - pay, rng, gagne ? l : null);
                    p.Reliquat = rel;
                }
            }
            return p;
        }

        // ---------- Objet neuf (simulation_objets.fabrique_neuf) ----------

        // Objet NEUF du catalogue : chaque ligne tiree au hasard entre son min et son max (jet de craft suppose uniforme, non
        // verifie), reliquat 0 ; lignes negatives ignorees.
        public static ForgePanel NewItem(ForgeCatalog.Item item, Random rng)
        {
            ForgePanel p = new ForgePanel { Reliquat = 0, ItemName = item.Name };
            foreach (int[] own in item.Lines)
            {
                ForgeCatalog.Effect e;
                if (!ForgeCatalog.Instance.Effects.TryGetValue(own[0], out e) || e.Weight <= 0 || own[1] < 0) continue;
                int min = Math.Min(own[1], own[2]), max = Math.Max(own[1], own[2]);
                p.Lines.Add(new ForgeLine { Effect = e, Label = e.Name, Min = min, Max = max, Value = rng.Next(min, max + 1), Percent = e.Percent, Cells = new System.Drawing.Rectangle[0] });
            }
            return p;
        }

        // Estimation pour un objet neuf : chaque partie part d'un nouveau tirage.
        public static Estimate RunNew(ForgeCatalog.Item item, ItemGoal goal, ForgeStore store, int games, int cap)
        {
            Random rng = new Random(3);
            ForgeSession session = new ForgeSession { Item = item };
            List<Game> res = new List<Game>();
            for (int i = 0; i < games; i++) res.Add(Play(NewItem(item, rng), goal, store, session, rng, cap));
            List<int> ns = res.Select(r => r.Passes).OrderBy(n => n).ToList();
            List<Game> fin = res.Where(r => r.Done).ToList();
            List<long> ks = fin.Select(r => r.Kamas).OrderBy(k => k).ToList();
            if (ks.Count == 0) ks.Add(0);
            Func<List<int>, double, int> q = (v, f) => v[Math.Min(v.Count - 1, (int)(f * v.Count))];
            Func<List<long>, double, long> qk = (v, f) => v[Math.Min(v.Count - 1, (int)(f * v.Count))];
            int passes = fin.Sum(r => r.Passes);
            return new Estimate
            {
                Games = res.Count, Finished = fin.Count, Cap = cap, Median = q(ns, 0.5), P10 = q(ns, 0.1), P90 = q(ns, 0.9), Failures = res.Average(r => (double)r.Failures),
                In20 = fin.Count(r => r.Passes <= 20) / (double)res.Count, In50 = fin.Count(r => r.Passes <= 50) / (double)res.Count, In100 = fin.Count(r => r.Passes <= 100) / (double)res.Count,
                KamasMedian = qk(ks, 0.5), KamasP10 = qk(ks, 0.1), KamasP90 = qk(ks, 0.9), KamasPerPass = passes > 0 ? fin.Sum(r => (double)r.Kamas) / passes : 0,
                NoPrice = res.SelectMany(r => r.NoPrice).Distinct().ToList(),
            };
        }

        private static string Pct(double p) { return Math.Round(p * 100).ToString(CultureInfo.InvariantCulture) + " %"; }

        // environ : nombre estime affiche arrondi (5 169 239 -> « 5,2 M » ; 92 383 -> « 92 000 »).
        public static string About(double x)
        {
            CultureInfo fr = CultureInfo.GetCultureInfo("fr-FR");
            if (Math.Abs(x) >= 1e6) { double m = x / 1e6; return (Math.Abs(m) >= 100 ? m.ToString("0", fr) : m.ToString("0.#", fr)) + " M"; }
            if (Math.Abs(x) < 100) return Math.Round(x).ToString(fr);
            double pas = Math.Pow(10, Math.Floor(Math.Log10(Math.Abs(x))) - 1);
            return (Math.Round(x / pas) * pas).ToString("#,0", fr).Replace(' ', ' ');
        }
    }
}
