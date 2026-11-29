using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace DofuxyaManager.Forge
{
    // Conseil de rune : portage des regles d'Assistant Forge (SiclUve, licence MIT : forge/conseil.py,
    // forge/strategie_optimisee.py, forge/planif.py). Observation seule : il conseille, il n'agit jamais dans le jeu.
    //
    // Etapes (comme _conseiller) : etat des lignes -> exo -> exo obtenue (STOP) -> remise d'une ligne de base -> fin du
    // jet (presque parfait : remise de base, phase over, remise des lignes sacrifiees, recharge, reliquat restant) ->
    // reserve d'exo -> tampon -> rune du jet (_choisir_rune, attente d'une chute, ligne vide d'abord, _cle_sure / rune
    // risquee) ; puis report du dernier point en malus, strategie optimisee, chances et risques, lignes fragiles.

    internal sealed class Advice
    {
        public string Status = "";           // en_cours | exo | atteint (texte affiche : StatusText)
        public string Phase = "";            // tampon | remise | reliquat_restant | exo_obtenue | ""
        public ForgeLine Line;               // ligne a travailler (null pour une exo absente du tableau)
        public ForgeCatalog.Rune Rune;
        public int Cell = -1;                // case de la rune dans la ligne (0 simple, 1 Pa, 2 Ra)
        public Chances Chances;
        public double ChanceMargin;          // incertitude sur l'echec (un ecart-type)
        public int Seen;                     // passes de cette rune a ce niveau sur cet objet
        public double Weight;
        public bool Safe;                    // poids <= reliquat
        public bool LossTolerable;           // poids > reliquat mais perte tolerable
        public string Title = "";
        public string StatusText = "";
        public string Reason = "";
        public string Strategy = "conseil";  // conseil | optimisee | repli_optimise
        public string StrategyNote = "";
        public readonly List<string> Warnings = new List<string>();
        public readonly List<string> ExoNotes = new List<string>();
        public ForgeCatalog.Rune ExoRune;
        public readonly List<string> Plan = new List<string>();
        public double PlanNeed;              // reliquat a depenser pour finir le jet (sans echec)
        public long PlanCost;
        public double PlanPasses;
        public int Stock = -1;
        public double ExpectedLoss;          // perte attendue sur les lignes
    }

    internal static class ForgeAdvisor
    {
        // ---------- Reglages repris d'Assistant Forge (memes noms en commentaire) ----------
        private const int SeuilMalus = 20;                 // SEUIL_MALUS
        private const double SeuilExoLegere = 20;          // SEUIL_EXO_LEGERE
        private const double QuasiRetard = 0.02, QuasiRetardMax = 3;
        private const double CoutMalus = 1.7;              // COUT_MALUS
        private const double PoidsLourd = 16;              // modele_rune.POIDS_LOURD (EVITER_RUNES_LOURDES)
        private const int AttenteMax = 3;                  // ATTENTE_MAX
        private const int TamponStopAvantExo = 3;          // TAMPON_STOP_AVANT_EXO
        private const double ChanceArretMalus = 0.5;       // CHANCE_ARRET_MALUS
        private const int SerieEchecsMax = 3;              // SERIE_ECHECS_MAX
        private const double SerieEchecsTolerance = 0.02;  // SERIE_ECHECS_TOLERANCE
        private const double MargeAutoTolerance = 0.02, MargeAutoSeuil = 3.0;   // MARGE_AUTO_*
        private const double GainMiniReliquat = 0.3;       // GAIN_MINI_RELIQUAT
        private const double KamasParPasse = 300;          // KAMAS_PAR_PASSE
        private const double ReportRemplissage = 0.8, ReportSeuilPasses = 1.0;  // REPORT_MALUS_*
        private const double ChanceNormale = 0.85;         // CHANCE_NORMALE
        private const double Mu = 0.5;                     // planif.MU
        public const double OverLimit = 101;               // limite_poids_over

        // PA, PM, Portee, Invocation : sacrifiables par defaut (SACRIFIABLES_PAR_DEFAUT : pa, pm, invocation).
        private static readonly int[] DefaultSacrifices = { 111, 128, 182 };
        private static readonly int[] BaseEffects = { 111, 128, 117 };   // _ligne_de_base : pa, pm, po

        // Exos proposees (data/stats.json « exo_choix ») : effet, chance de succes critique documentee (null : aucune).
        public sealed class ExoChoice { public int Effect; public string Name; public double? Chance; }

        private static List<ExoChoice> exoChoices;
        public static List<ExoChoice> ExoChoices
        {
            get
            {
                if (exoChoices != null) return exoChoices;
                List<ExoChoice> list = new List<ExoChoice>();
                ForgeCatalog catalog = ForgeCatalog.Instance;
                foreach (int id in new[] { 111, 128, 117, 182 })
                {
                    ForgeCatalog.Effect e;
                    if (catalog.Effects.TryGetValue(id, out e)) list.Add(new ExoChoice { Effect = id, Name = e.Name, Chance = 0.01 });
                }
                // % Dommages aux sorts / a distance / en melee / d'armes : runes « Do Per … ».
                foreach (ForgeCatalog.Rune rune in catalog.Runes)
                {
                    ForgeCatalog.Effect e;
                    if (!rune.Name.StartsWith("Rune Do Per") || !catalog.Effects.TryGetValue(rune.Effect, out e)) continue;
                    if (!list.Exists(x => x.Effect == rune.Effect)) list.Add(new ExoChoice { Effect = rune.Effect, Name = "% " + e.Name, Chance = null });
                }
                return exoChoices = list;
            }
        }

        // Compatibilite (fenetre) : effets proposes en exo.
        public static int[] ExoEffects { get { return ExoChoices.Select(x => x.Effect).ToArray(); } }

        // ---------- Lignes ----------

        public static bool IsExoLine(ForgeLine l) { return l.Max <= 0 && l.Value > 0 && l.Min == 0; }
        public static bool IsMalus(ForgeLine l) { return l.Value < 0 || l.Max < 0 || l.Min < 0; }
        private static double Pp(ForgeLine l) { return l.Effect != null ? l.Effect.Weight : 0; }

        // _ligne_de_base : PA / PM / PO d'origine (Min >= 1, pas une exo).
        public static bool IsBaseLine(ForgeLine l)
        {
            return l.Effect != null && Array.IndexOf(BaseEffects, l.Effect.Id) >= 0 && l.Min >= 1 && l.Max > 0;
        }

        // Objectif effectif d'une ligne : reglage de l'objet, sinon defaut (PA, PM, Invocation sacrifiables, sauf ligne
        // de base protegee : _base_protegee, elle n'est source que si tu l'as cochee toi-meme).
        public static LineGoal GoalOf(ItemGoal goal, ForgeLine line)
        {
            LineGoal g;
            if (goal != null && line.Effect != null && goal.Lines.TryGetValue(line.Effect.Id, out g)) return g;
            LineGoal d = new LineGoal();
            if (line.Effect != null && Array.IndexOf(DefaultSacrifices, line.Effect.Id) >= 0 && !IsBaseLine(line)) d.Role = LineRole.Sacrifice;
            return d;
        }

        public static int TargetOf(LineGoal goal, ForgeLine line) { return goal.Target != 0 ? goal.Target : line.Max; }

        // marge_ligne : reglee pour la ligne telle quelle (au plus la cible) ; sinon marge par defaut plafonnee au quart.
        public static int MarginOf(LineGoal goal, ForgeLine line, ForgeStore store)
        {
            int cible = Math.Max(0, TargetOf(goal, line));
            if (goal.Margin >= 0) return Math.Max(0, Math.Min(goal.Margin, cible));
            return Math.Min(store.DefaultMargin, cible / 4);
        }

        // tampon_voulu : valeur minimale a garder sur une ligne sacrifiable (1 pour une ligne legere, 0 sinon).
        private static int TamponOf(LineGoal goal, ForgeLine line)
        {
            if (goal.Tampon >= 0) return goal.Tampon;
            return Pp(line) <= 10 ? 1 : 0;
        }

        private static int Rank(LineGoal goal) { return goal.Priority > 0 ? goal.Priority : 101; }

        // Poids de l'objet (poids_objet) : somme des valeurs positives x poids d'un point.
        public static double TotalWeight(ForgePanel panel)
        {
            double t = 0;
            foreach (ForgeLine l in panel.Lines) if (Pp(l) > 0 && l.Value > 0) t += l.Value * Pp(l);
            return t;
        }

        // Runes d'un effet affichees dans les cases de la ligne, de la plus petite a la plus grosse.
        public static List<ForgeCatalog.Rune> RunesOf(ForgeCatalog catalog, int effect)
        {
            List<ForgeCatalog.Rune> runes = catalog.RunesFor(effect);
            if (runes.Count > 3) runes = runes.GetRange(0, 3);
            return runes;
        }

        // ---------- Objectif d'une ligne (LigneObjectif) ----------

        private sealed class LineState
        {
            public ForgeLine Line;
            public LineGoal Goal;
            public string Role;   // obligatoire | source | ignoree | exo | sans_cible
            public int Target, Margin, Missing;
            public bool Ok;
        }

        private sealed class Ctx
        {
            public ForgePanel Panel;
            public ItemGoal Goal;
            public ForgeStore Store;
            public ForgeSession Session;
            public double Puits, Total;
            public HashSet<int> Excluded = new HashSet<int>();   // lignes reportees (_reporter_malus)
        }

        private static List<LineState> LineStates(Advice c, Ctx x, bool overActive)
        {
            List<LineState> states = new List<LineState>();
            foreach (ForgeLine l in x.Panel.Lines)
            {
                if (l.Effect == null) continue;
                LineGoal g = GoalOf(x.Goal, l);
                string role;
                bool isExoTarget = x.Goal != null && x.Goal.ExoList.Contains(l.Effect.Id);
                if (isExoTarget) role = "exo";
                else if (g.Role == LineRole.Ignore || x.Excluded.Contains(l.Effect.Id)) role = "ignoree";
                else if (g.Role == LineRole.Sacrifice) role = "source";
                else role = "obligatoire";
                int cible = TargetOf(g, l);
                if (role == "obligatoire" && (cible == 0 && l.Max == 0 || IsMalus(l))) role = "sans_cible";
                if (overActive && role == "obligatoire" && g.Over > 0)
                {
                    int plafond = Pp(l) > 0 ? (int)Math.Floor(OverLimit / Pp(l)) : g.Over;
                    int sup = g.Over;
                    if (sup > plafond)
                    {
                        string msg = "Over " + l.Effect.Name + " : " + sup + " points dépassent le plafond des guides (" + plafond
                            + " points = " + OverLimit + " de poids) ; objectif ramené à +" + plafond + ".";
                        if (!c.Warnings.Contains(msg)) c.Warnings.Add(msg);
                        sup = plafond;
                    }
                    cible += sup;
                }
                LineState s = new LineState { Line = l, Goal = g, Role = role, Target = cible };
                s.Missing = role == "obligatoire" ? Math.Max(0, cible - l.Value) : 0;
                s.Margin = MarginOf(new LineGoal { Target = cible, Margin = g.Margin }, l, x.Store);
                s.Ok = role != "obligatoire" || l.Value >= cible - s.Margin;
                if (!s.Ok && ArretEnMalus(x, l, cible, s.Margin)) s.Ok = true;
                else if (!s.Ok && DepasseraitMax(x, l, cible)) s.Ok = true;
                else if (!s.Ok && DerniersPointsTropChers(x, l, cible, s.Margin))
                {
                    s.Ok = true;
                    string msg = l.Effect.Name + " : laissée à " + l.Value + " (cible " + (cible - s.Margin) + ") : les derniers points ratent trop souvent à ce niveau.";
                    if (!c.Warnings.Contains(msg)) c.Warnings.Add(msg);
                }
                else if (!s.Ok && SerieBloquee(x, l, cible - s.Margin) > 0)
                {
                    s.Ok = true;
                    string msg = l.Effect.Name + " : " + SerieBloquee(x, l, cible - s.Margin) + " échecs de suite à " + l.Value
                        + " : on la laisse pour l'instant (elle sera reprise si sa valeur change).";
                    if (!c.Warnings.Contains(msg)) c.Warnings.Add(msg);
                }
                else if (!s.Ok && x.Session != null && x.Session.Blocked.Contains(l.Effect.Id))
                {
                    s.Ok = true;
                    string msg = l.Effect.Name + " : refusée par le jeu (« ne peut pas être davantage améliorée ») : laissée.";
                    if (!c.Warnings.Contains(msg)) c.Warnings.Add(msg);
                }
                states.Add(s);
            }
            return states;
        }

        // _arret_en_malus : meme la plus petite rune depasse la cible et elle est en malus avec moins de 50 % de reussite.
        private static bool ArretEnMalus(Ctx x, ForgeLine l, int cible, int marge)
        {
            List<ForgeCatalog.Rune> runes = RunesOf(ForgeCatalog.Instance, l.Effect.Id);
            if (runes.Count == 0) return false;
            int petite = runes[0].Bonus;
            int deficit = cible - marge - l.Value;
            if (deficit <= 0 || deficit >= petite) return false;
            if (l.Max <= 0 && l.Value < SeuilMalus * petite) return false;
            return ForgeModel.LineChances(x.Session, l, petite, l.Value).Success < ChanceArretMalus;
        }

        // _depasserait_max : la plus petite rune depasse ce qui manque ET ferait passer la ligne au-dessus du maximum
        // (sauf rune sure et petit over permis : OVER_SANS_RISQUE).
        private static bool DepasseraitMax(Ctx x, ForgeLine l, int cible)
        {
            List<ForgeCatalog.Rune> runes = RunesOf(ForgeCatalog.Instance, l.Effect.Id);
            if (runes.Count == 0 || l.Max <= 0 || cible > l.Max) return false;
            int petite = runes[0].Bonus;
            double pp = Pp(l);
            if (pp > 0 && petite * pp <= x.Puits && l.Value + petite - l.Max <= (int)Math.Floor(OverLimit / pp)) return false;
            return petite > cible - l.Value && l.Value + petite > l.Max;
        }

        // _derniers_points_trop_chers : a 2 % du max ou moins de « cible - marge », finir coute plus de 3 passes par point
        // de poids (plan de la ligne avec tes chances : planif).
        private static bool DerniersPointsTropChers(Ctx x, ForgeLine l, int cible, int marge)
        {
            List<ForgeCatalog.Rune> runes = RunesOf(ForgeCatalog.Instance, l.Effect.Id);
            if (l.Max <= 0 || runes.Count == 0 || Pp(l) <= 0 || cible > l.Max) return false;
            int voulu = cible - marge, manque = voulu - l.Value;
            if (manque <= 0 || manque > Math.Max(1, (int)(MargeAutoTolerance * l.Max))) return false;
            double cost;
            int next;
            if (!PlanLine(x.Session, l, l.Value, voulu, cible, runes.Select(r => r.Bonus).ToArray(), Pp(l), out next, out cost)) return true;
            return cost / Math.Max(1e-9, manque * Pp(l)) > MargeAutoSeuil;
        }

        // _serie_bloquee : 3 echecs de suite a la meme valeur, ligne a 2 % du max ou moins de sa cible.
        private static int SerieBloquee(Ctx x, ForgeLine l, int cible)
        {
            if (x.Session == null) return 0;
            int[] s;
            if (!x.Session.Series.TryGetValue(l.Effect.Id, out s) || s[0] != l.Value || s[1] < SerieEchecsMax) return 0;
            if (l.Max > 0 && cible - l.Value > SerieEchecsTolerance * l.Max) return 0;
            return s[1];
        }

        // planif.table / prochaine : suite de runes la moins chere en esperance pour passer de v a au moins voulu sans
        // depasser cap ; cout d'une rune = (1 + MU x poids perdu hors critique) / chance de reussite + suite.
        public static bool PlanLine(ForgeSession session, ForgeLine l, int valeur, int voulu, int cap, int[] tailles, double pp, out int next, out double cost)
        {
            next = 0; cost = 0;
            if (valeur < 0 || valeur > cap) return false;
            double[] cout = new double[cap + 1];
            int[] rune = new int[cap + 1];
            const double Infini = 1e9;
            for (int v = cap; v >= 0; v--)
            {
                if (v >= voulu) { cout[v] = 0; continue; }
                double best = Infini; int choix = 0;
                foreach (int s in tailles)
                {
                    if (s <= 0 || v + s > cap || cout[v + s] >= Infini) continue;
                    Chances ch = ForgeModel.LineChances(session, l, s, v);
                    if (ch.Success <= 0) continue;
                    double c = (1 + Mu * s * pp * (1 - ch.Critical)) / ch.Success + cout[v + s];
                    if (c < best) { best = c; choix = s; }
                }
                cout[v] = best; rune[v] = choix;
            }
            if (cout[valeur] >= Infini) return false;
            next = rune[valeur]; cost = cout[valeur];
            return true;
        }

        // ---------- Choix de la rune d'une ligne (_choisir_rune) ----------

        private sealed class Pick
        {
            public ForgeLine Line;
            public ForgeCatalog.Rune Rune;
            public int Cell;
            public double Weight;
            public bool Sure, Depasse, PerteFaible, Malus;
            public Pick PlusSure;
            public int Bonus { get { return Rune.Bonus; } }
        }

        // _perte_tolerable : perte au plus min(manque de reliquat, poids de l'objet), acceptee si sous 10 % du poids de la
        // rune ou sous la tolerance (15 % du poids de l'objet par defaut).
        private static bool PerteTolerable(double w, double puits, double total, ForgeStore store)
        {
            double perte = Math.Min(Math.Max(0, w - puits), total);
            return perte <= w / 10 || perte <= Math.Max(0, Math.Min(50, store.Tolerance)) / 100.0 * total;
        }

        private static Pick ChooseRune(Ctx x, ForgeLine l, int manque, double puits)
        {
            List<ForgeCatalog.Rune> tailles = RunesOf(ForgeCatalog.Instance, l.Effect.Id);
            double pp = Pp(l);
            if (tailles.Count == 0 || pp <= 0) return null;
            List<int> idx = Enumerable.Range(0, tailles.Count).ToList();
            List<int> permises = idx.Where(i => tailles[i].Bonus <= manque && x.Store.StockOf(tailles[i].Id) != 0
                && ForgeModel.Forbidden(x.Panel.Lines, l, tailles[i].Bonus) == null).ToList();
            bool depasse = permises.Count == 0;
            if (depasse)
            {
                int first = idx.FirstOrDefault(i => x.Store.StockOf(tailles[i].Id) != 0 && ForgeModel.Forbidden(x.Panel.Lines, l, tailles[i].Bonus) == null, -1);
                if (first < 0) return null;
                permises = new List<int> { first };
            }
            else
            {
                // EVITER_RUNES_LOURDES : une rune de poids >= 16 ne reussit qu'une fois sur deux : on prefere les plus petites.
                List<int> legeres = permises.Where(i => tailles[i].Bonus * pp < PoidsLourd).ToList();
                if (legeres.Count > 0) permises = legeres;
            }
            Func<int, bool> penalisee = i => l.Value >= SeuilMalus * tailles[i].Bonus;
            Func<int, bool> supportable = i => tailles[i].Bonus * pp <= puits || PerteTolerable(tailles[i].Bonus * pp, puits, x.Total, x.Store);
            List<int> sansMalus = permises.Where(i => !penalisee(i)).ToList();
            List<int> choix = sansMalus.Where(supportable).ToList();
            if (choix.Count == 0) choix = sansMalus;
            if (choix.Count == 0) choix = permises.Where(supportable).ToList();
            if (choix.Count == 0) choix = permises.GetRange(0, 1);
            int pick = choix[choix.Count - 1];
            bool prices = x.Store.Economy && permises.All(i => x.Store.Price(tailles[i].Id) > 0);
            if (!depasse && !x.Store.Economy && l.Value >= 0)
            {
                // _chemin (v122) : une plus petite rune MAINTENANT (sans malus) evite plus tard des runes en malus.
                int first;
                double reste, cout;
                if (Chemin(l.Value, manque, permises.Select(i => tailles[i].Bonus).ToList(), out reste, out cout, out first) && first > 0
                    && first != tailles[pick].Bonus)
                {
                    double gReste, gCout;
                    CoutGlouton(l.Value, manque, permises.Select(i => tailles[i].Bonus).ToList(), out gReste, out gCout);
                    int t = permises.FirstOrDefault(i => tailles[i].Bonus == first, -1);
                    if (t >= 0 && (reste < gReste || (reste == gReste && cout < gCout - 1e-9)) && !penalisee(t) && supportable(t)) pick = t;
                }
            }
            if (prices && choix.Count > 1)
            {
                // Mode economie : cout d'un point = (prix + KAMAS_PAR_PASSE) / (points x chance de passer).
                pick = choix.OrderBy(i =>
                {
                    double p = l.Max > 0 ? ForgeModel.LineChances(x.Session, l, tailles[i].Bonus, l.Value).Success : 0.9;
                    return (x.Store.Price(tailles[i].Id) + KamasParPasse) / (tailles[i].Bonus * Math.Max(0.05, p));
                }).ThenBy(i => -tailles[i].Bonus).First();
            }
            Pick r = Make(l, tailles, pick, puits, depasse);
            r.PerteFaible = !r.Sure && supportable(pick);
            r.Malus = penalisee(pick);
            List<int> plusLegeres = permises.Where(i => tailles[i].Bonus < tailles[pick].Bonus && tailles[i].Bonus * pp <= puits).ToList();
            if (!r.Sure && plusLegeres.Count > 0)
            {
                int t = plusLegeres[plusLegeres.Count - 1];
                r.PlusSure = Make(l, tailles, t, puits, depasse);
                r.PlusSure.Malus = penalisee(t);
            }
            return r;
        }

        private static Pick Make(ForgeLine l, List<ForgeCatalog.Rune> tailles, int i, double puits, bool depasse)
        {
            double w = tailles[i].Bonus * Pp(l);
            return new Pick { Line = l, Rune = tailles[i], Cell = i, Weight = w, Sure = w <= puits + 1e-9, Depasse = depasse };
        }

        // _chemin (v122) : meilleure suite de runes de valeur a valeur + manque sans depasser ; on minimise (points restant
        // impossibles, cout en passes), une passe en malus (valeur >= 20 x bonus) comptant COUT_MALUS.
        private static bool Chemin(int valeur, int manque, List<int> tailles, out double reste, out double cout, out int first)
        {
            reste = 0; cout = 0; first = 0;
            if (manque <= 0 || tailles.Count == 0) return false;
            int fin = valeur + manque;
            Dictionary<int, Tuple<double, double, int>> best = new Dictionary<int, Tuple<double, double, int>>();
            for (int v = fin; v >= valeur; v--)
            {
                Tuple<double, double, int> option = Tuple.Create((double)(fin - v), 0.0, 0);
                foreach (int m in tailles)
                {
                    if (m <= 0 || v + m > fin) continue;
                    Tuple<double, double, int> suite = best[v + m];
                    Tuple<double, double, int> cand = Tuple.Create(suite.Item1, suite.Item2 + (Math.Max(0, v) >= SeuilMalus * m ? CoutMalus : 1.0), m);
                    if (cand.Item1 < option.Item1 || (cand.Item1 == option.Item1 && (Math.Round(cand.Item2, 6) < Math.Round(option.Item2, 6)
                        || (Math.Round(cand.Item2, 6) == Math.Round(option.Item2, 6) && cand.Item3 > option.Item3)))) option = cand;
                }
                best[v] = option;
            }
            reste = best[valeur].Item1; cout = best[valeur].Item2; first = best[valeur].Item3;
            return true;
        }

        // _cout_glouton : plus grosse rune sans malus, sinon plus grosse rune, repetee.
        private static void CoutGlouton(int valeur, int manque, List<int> tailles, out double reste, out double cout)
        {
            int v = valeur, fin = valeur + manque;
            cout = 0;
            while (true)
            {
                List<int> ok = tailles.Where(t => t > 0 && t <= fin - v).ToList();
                if (ok.Count == 0) { reste = fin - v; return; }
                List<int> sans = ok.Where(t => !(Math.Max(0, v) >= SeuilMalus * t)).ToList();
                int t2 = (sans.Count > 0 ? sans : ok).Last();
                cout += sans.Count > 0 ? 1.0 : CoutMalus;
                v += t2;
            }
        }

        // ---------- Exo (_exo) ----------

        private sealed class ExoPlan { public ExoChoice Choice; public ForgeCatalog.Rune Rune; public double W, P; public int Sures, Total; public bool Abordable; }

        private static ExoPlan Exo(Advice c, Ctx x)
        {
            ItemGoal goal = x.Goal;
            if (goal == null || goal.ExoList.Count == 0) return null;
            ForgeCatalog catalog = ForgeCatalog.Instance;
            if (x.Store.SingleExo && goal.ExoList.Count > 1)
            {
                foreach (int id in goal.ExoList)
                {
                    ForgeLine l = x.Panel.Lines.Find(y => y.Effect != null && y.Effect.Id == id && IsExoLine(y));
                    if (l != null && l.Value >= ExoTarget(goal, id))
                    {
                        c.ExoNotes.Add("Exo " + l.Effect.Name + " : obtenue (" + l.Value + "). Tu as coché plusieurs exos comme alternatives : STOP, "
                            + "ne tente pas l'autre et ne pose plus de rune d'un autre type (elle mangerait l'exo en premier).");
                        return null;
                    }
                }
            }
            double cumul = 0;
            List<ExoPlan> candidats = new List<ExoPlan>();
            foreach (int id in goal.ExoList)
            {
                ExoChoice choice = ExoChoices.Find(e => e.Effect == id);
                ForgeCatalog.Effect effect;
                if (choice == null || !catalog.Effects.TryGetValue(id, out effect)) continue;
                ForgeLine ligne = x.Panel.Lines.Find(y => y.Effect != null && y.Effect.Id == id);
                int cible = ExoTarget(goal, id);
                if (ligne != null && ligne.Value >= cible) { c.ExoNotes.Add("Exo " + choice.Name + " : obtenue (" + ligne.Value + ")."); continue; }
                List<ForgeCatalog.Rune> runes = catalog.RunesFor(id);
                if (runes.Count == 0 || effect.Weight <= 0) { c.Warnings.Add("Exo " + choice.Name + " : poids de rune inconnu, pas d'estimation."); continue; }
                if (ligne != null && ligne.Max > 0)
                    c.Warnings.Add("Exo " + choice.Name + " : cet objet a déjà " + effect.Name + " dans son jet normal (min " + ligne.Min + ", max " + ligne.Max + ") : ce n'est pas une exo, vérifie ta cible.");
                double pp = effect.Weight;
                ForgeCatalog.Rune rune = runes[0];
                int montant = rune.Bonus;
                double w = montant * pp;
                cumul += cible * pp;
                int n = (int)Math.Floor(x.Puits / w + 1e-9);
                int actuelle = ligne != null ? ligne.Value : 0;
                double poidsApres = (actuelle + montant) * pp;
                bool legere = poidsApres <= SeuilExoLegere;
                double p;
                if (!goal.ExoChances.TryGetValue(id, out p)) p = x.Store.ChanceExo;
                if (legere && !goal.ExoChances.ContainsKey(id))
                {
                    Chances? passe = ForgeModel.PassChances(x.Panel);
                    if (passe.HasValue) p = Math.Min(0.99, passe.Value.Success);
                }
                string txt = "Exo " + choice.Name + " : chaque tentative coûte " + Num(w) + " de reliquat quand elle échoue ; un succès critique ne change pas le reliquat (d'après les guides). ";
                if (legere) txt += "Stat à " + Num(poidsApres) + " de poids une fois posée (sous " + SeuilExoLegere + ") : cette exo passe aussi en succès NEUTRE, payé par le reliquat : il en faut au moins " + Num(w) + " pour tenter. ";
                else if (pp <= SeuilExoLegere) txt += effect.Name + " est déjà à " + actuelle + " : ce point porterait la stat à " + Num(poidsApres) + " de poids (au-dessus de " + SeuilExoLegere + ") : seul le succès critique passe. ";
                if (n == 0) txt += "Avec " + Num(x.Puits) + " de reliquat, aucune tentative n'est sûre." + PertePossible(w - x.Puits, x.Total);
                else
                {
                    double chance = 1 - Math.Pow(1 - p, n);
                    txt += "Avec " + Num(x.Puits) + " de reliquat, tu finances " + n + " tentative(s) sûre(s) ; chance d'au moins un " + (legere ? "succès" : "succès critique")
                        + " ≈ " + (chance * 100).ToString("0.0", CultureInfo.GetCultureInfo("fr-FR")) + " % (" + (p * 100).ToString("0.###", CultureInfo.GetCultureInfo("fr-FR")) + " % par tentative). Après " + n + ", la suivante ne sera plus sûre.";
                }
                double sacrifiable = 0;
                foreach (ForgeLine s in x.Panel.Lines)
                    if (s.Effect != null && s.Effect.Id != id && GoalOf(goal, s).Role == LineRole.Sacrifice && !IsMalus(s) && s.Value > 0) sacrifiable += Pp(s) * s.Value;
                double munition = x.Puits + sacrifiable;
                if (sacrifiable > 0)
                    txt += " Munition : reliquat " + Num(x.Puits) + " + lignes sacrifiables " + Num(sacrifiable) + " = " + Num(munition) + ", soit " + (int)Math.Floor(munition / w)
                        + " tentative(s) sans toucher au reste du jet (remets les lignes sacrifiées avec le reliquat restant une fois l'exo finie).";
                int nTotal = (int)Math.Floor((x.Puits + x.Total) / w);
                if (nTotal > n)
                    txt += " Au-delà, chaque échec brûle au moins le poids manquant sur tes lignes : reliquat + poids de l'objet (" + Num(x.Puits + x.Total) + ") financent au plus "
                        + nTotal + " tentatives (≈ " + ((1 - Math.Pow(1 - p, nTotal)) * 100).ToString("0.0", CultureInfo.GetCultureInfo("fr-FR")) + " %), mais l'objet serait vidé.";
                if (choice.Chance == null && !legere) txt += " Les guides ne donnent aucune chance de succès critique pour cette exo : estimation à toi.";
                c.ExoNotes.Add(txt);
                candidats.Add(new ExoPlan { Choice = choice, Rune = rune, W = w, P = p, Sures = n, Total = nTotal, Abordable = w <= x.Puits + 1e-9 });
            }
            ExoPlan meilleur = null;
            if (candidats.Count > 0)
            {
                if (!candidats.Any(d => d.Abordable)) meilleur = candidats.OrderBy(d => -d.W).ThenBy(d => d.W / d.P).First();
                else meilleur = candidats.OrderBy(d => !d.Abordable).ThenBy(d => d.W / d.P).ThenBy(d => d.W).First();
                c.ExoRune = meilleur.Rune;
                if (candidats.Count > 1)
                    c.ExoNotes.Insert(0, "Exos cochées (d'abord celles que ton reliquat finance, puis la moins chère en reliquat par succès) : "
                        + string.Join(", ", candidats.Select(d => d.Choice.Name + " : " + Num(d.W) + " par tentative, " + (d.P * 100).ToString("0.###") + " %").ToArray())
                        + ". Je propose " + meilleur.Choice.Name + ".");
            }
            double over = PoidsOver(x.Panel);
            if (over > 0 && cumul > 0 && over + cumul > OverLimit)
                c.Warnings.Add("Over présent (poids " + Num(over) + ") + exo visée (poids " + Num(cumul) + ") dépassent 101 : l'exo ne passera pas tant que l'over reste.");
            if (cumul > OverLimit) c.Warnings.Add("Les exos visées pèsent " + Num(cumul) + " au total : exo + over sont plafonnés à 101 par objet, certaines ne passeront pas.");
            return meilleur;
        }

        private static int ExoTarget(ItemGoal goal, int id) { int t; return goal.ExoTargets.TryGetValue(id, out t) ? t : 1; }

        private static double PoidsOver(ForgePanel panel)
        {
            double total = 0;
            foreach (ForgeLine l in panel.Lines) if (Pp(l) > 0 && l.Max > 0 && l.Value > l.Max) total += (l.Value - l.Max) * Pp(l);
            return total;
        }

        private static string PertePossible(double manque, double total)
        {
            if (manque >= total) return " ATTENTION : un échec effacerait TOUTES les lignes de l'objet (il manque " + Num(manque) + " de reliquat, l'objet ne pèse que " + Num(total) + ").";
            return " Un échec ferait perdre au moins " + Num(manque) + " de poids sur tes lignes (l'objet pèse " + Num(total) + " au total).";
        }

        // ---------- Point d'entree ----------

        // plan : faux pour les simulations (le plan n'y sert pas et coute 16 conseils de plus).
        public static Advice Advise(ForgePanel panel, ItemGoal goal, ForgeStore store, ForgeSession session = null, bool plan = true)
        {
            Advice c = Conseiller(panel, goal, store, session, new HashSet<int>());
            c = ReporterMalus(c, panel, goal, store, session);
            if (store.Strategy == "optimisee") Optimise(c, panel, goal, store, session);
            Finish(c, panel, goal, store, session);
            if (plan && c.Status == "en_cours" && c.Rune != null && c.Phase == "") MakePlan(c, panel, goal, store, session);
            return c;
        }

        private static Advice Conseiller(ForgePanel panel, ItemGoal goal, ForgeStore store, ForgeSession session, HashSet<int> excluded)
        {
            Advice c = new Advice();
            if (panel.Lines.Count == 0) { c.Reason = "Aucune ligne lue : pas de conseil."; c.StatusText = c.Reason; return c; }
            if (!panel.Reliquat.HasValue)
            {
                c.Warnings.Add("Reliquat non lu : conseil impossible.");
                c.Reason = "Le reliquat n'a pas pu être lu : aucun conseil tant qu'il est inconnu.";
                c.StatusText = c.Reason;
                return c;
            }
            Ctx x = new Ctx { Panel = panel, Goal = goal, Store = store, Session = session, Puits = panel.Reliquat.Value, Total = TotalWeight(panel), Excluded = excluded };

            List<string> hidden = panel.Lines.Where(l => l.HiddenFromView && l.Effect != null).Select(l => l.Effect.Name).ToList();
            if (hidden.Count > 0) c.Warnings.Add(hidden.Count + " ligne(s) hors vue (" + string.Join(", ", hidden.ToArray()) + ") : dernière valeur lue. Fais défiler le tableau pour les relire.");
            if (session != null && session.Item != null)
            {
                int never = session.Item.Lines.Count(own => !panel.Lines.Exists(l => l.Effect != null && l.Effect.Id == own[0]));
                if (never > 0) c.Warnings.Add(never + " ligne(s) du tableau n'ont jamais été vues (barre de défilement) : le conseil les ignore. Fais défiler le tableau une fois pour qu'elles soient lues.");
            }

            List<LineState> lignes = LineStates(c, x, false);
            ExoPlan exoPlan = Exo(c, x);
            foreach (LineState s in lignes)
                if (s.Role == "sans_cible" && s.Line.Max != 0 && !IsMalus(s.Line)) c.Warnings.Add(s.Line.Effect.Name + " : maximum inconnu, ligne non suivie (donne une cible dans l'onglet Objectif).");
            List<string> sources = lignes.Where(s => s.Role == "source" && s.Line.Value > 0).Select(s => s.Line.Effect.Name + " " + s.Line.Value).ToList();
            List<string> risque = lignes.Where(s => s.Role == "obligatoire" && s.Line.Value > 0).Select(s => s.Line.Effect.Name).ToList();

            List<LineState> visees = lignes.Where(s => s.Role == "obligatoire").ToList();
            bool exoATenter = c.ExoNotes.Any(t => !t.Contains("obtenue"));
            bool overVoulu = visees.Any(s => s.Goal.Over > 0);
            if (visees.Count == 0)
            {
                if (exoATenter) { c.Status = "en_cours"; c.Reason = "Il ne reste que l'exo à tenter."; SetExo(c, exoPlan); }
                else c.Reason = "Aucune ligne à viser : vérifie l'onglet Objectif.";
                c.StatusText = c.Reason;
                return c;
            }
            // Exo visee posee sur l'objet : STOP (une rune d'un autre type qui ne passe pas en critique peut la faire sauter).
            List<ForgeLine> obtenues = panel.Lines.Where(l => l.Effect != null && goal != null && goal.ExoList.Contains(l.Effect.Id) && IsExoLine(l)
                && l.Value >= ExoTarget(goal, l.Effect.Id)).ToList();
            if (obtenues.Count > 0)
            {
                List<string> reste = visees.Where(s => !s.Ok).Select(s => s.Line.Effect.Name + " (manque " + s.Missing + ")").ToList();
                c.Status = "atteint"; c.Phase = "exo_obtenue";
                c.Reason = "Exo obtenue (" + string.Join(", ", obtenues.Select(l => l.Effect.Name).ToArray()) + ") : STOP, ne passe plus aucune rune sur cet objet. "
                    + "Une rune d'un autre type qui ne passe pas en critique peut faire sauter l'exo en premier." + (reste.Count > 0 ? " Le jet reste tel quel : " + string.Join(", ", reste.ToArray()) + "." : "");
                c.StatusText = "Exo obtenue : STOP.";
                return c;
            }
            if (RemiseBase(c, x, "faible")) return c;
            List<LineState> enRetard = visees.Where(s => !s.Ok).ToList();
            bool phaseOver = false, quasi = false;
            if (enRetard.Count > 0 && exoATenter && x.Puits < 1)
            {
                double reste = 0;
                foreach (LineState s in enRetard) reste += Math.Max(0, s.Target - s.Margin - s.Line.Value) * Pp(s.Line);
                if (reste <= QuasiRetard * x.Total && reste <= QuasiRetardMax) { quasi = true; enRetard.Clear(); }
            }
            if (enRetard.Count == 0)
            {
                if (RemiseBase(c, x, store.ForceBaseRestore ? "force" : "faible")) return c;
                if (overVoulu)
                {
                    lignes = LineStates(c, x, true);
                    visees = lignes.Where(s => s.Role == "obligatoire").ToList();
                    enRetard = visees.Where(s => !s.Ok).ToList();
                    phaseOver = true;
                }
                if (enRetard.Count == 0) return EtapeFin(c, x, visees, exoATenter, quasi, phaseOver, overVoulu, exoPlan);
            }

            c.Status = "en_cours";
            for (int i = 0; i < c.ExoNotes.Count; i++)
                if (!c.ExoNotes[i].Contains("obtenue")) c.ExoNotes[i] = "Après le presque parfait : " + char.ToLower(c.ExoNotes[i][0]) + c.ExoNotes[i].Substring(1);
            double reserve = 0;
            if (store.ReserveExo > 0 && exoPlan != null && !phaseOver)
            {
                reserve = store.ReserveExo * exoPlan.W;
                if (x.Puits - reserve < 0)
                {
                    c.Status = "exo";
                    c.Reason = "Il te reste " + Num(x.Puits) + " de reliquat, moins que les " + store.ReserveExo + " tentative(s) d'exo gardées en réserve (" + Num(reserve) + ") : le jet ne monte plus, c'est le moment de tenter l'exo.";
                    c.StatusText = "Tente l'exo (réserve atteinte).";
                    SetExo(c, exoPlan);
                    return c;
                }
            }
            double coutJet = 0;
            foreach (LineState s in enRetard) coutJet += Math.Max(0, s.Target - s.Margin - s.Line.Value) * Pp(s.Line);
            bool exoProche = exoATenter && RunesRestantes(x, enRetard) <= TamponStopAvantExo;
            bool tamponOn = store.EmptyFirst;
            if (tamponOn && !phaseOver && !exoProche && Tampon(c, x, true)) return c;
            double puitsJet = x.Puits - reserve;
            List<Tuple<LineState, Pick>> candidats = new List<Tuple<LineState, Pick>>();
            foreach (LineState s in enRetard)
            {
                Pick r = ChooseRune(x, s.Line, s.Missing, puitsJet);
                if (r != null && reserve > 0 && !r.Sure) r = r.PlusSure;
                if (r != null) candidats.Add(Tuple.Create(s, r));
                else c.Warnings.Add(s.Line.Effect.Name + " : aucune rune possible (stock, règles du jeu ou runes inconnues).");
            }
            if (candidats.Count == 0 && reserve > 0)
            {
                c.Status = "exo";
                c.Reason = "Aucune rune ne tient dans le reliquat disponible (" + Num(puitsJet) + ") sans entamer les " + store.ReserveExo + " tentative(s) d'exo gardées en réserve : le jet s'arrête ici, tente l'exo.";
                c.StatusText = "Tente l'exo.";
                SetExo(c, exoPlan);
                return c;
            }
            if (candidats.Count == 0) { c.Reason = "Aucune rune conseillable pour les lignes en retard."; c.StatusText = c.Reason; return c; }
            List<Tuple<LineState, Pick>> sures = candidats.Where(t => t.Item2.Sure || t.Item2.PerteFaible).ToList();
            List<Tuple<LineState, Pick, int>> attentes = new List<Tuple<LineState, Pick, int>>();
            foreach (var t in sures) { int k = AttenteChute(t.Item1, t.Item2); if (k > 0) attentes.Add(Tuple.Create(t.Item1, t.Item2, k)); }
            if (attentes.Count > 0 && attentes.Count < sures.Count)
            {
                HashSet<LineState> enAttente = new HashSet<LineState>(attentes.Select(a => a.Item1));
                sures = sures.Where(t => !enAttente.Contains(t.Item1)).ToList();
                foreach (var a in attentes)
                    c.Warnings.Add(a.Item1.Line.Effect.Name + " attend : à " + a.Item1.Line.Value + ", la plus grosse rune dépasserait de " + a.Item3
                        + ". Si la ligne perd " + a.Item3 + " point(s) ou plus, passe la grosse rune plutôt que de petites runes.");
            }
            List<Tuple<LineState, Pick>> vides = tamponOn ? sures.Where(t => t.Item1.Line.Value == 0).ToList() : new List<Tuple<LineState, Pick>>();
            if (vides.Count > 0 && !exoProche) sures = vides;
            if (sures.Count > 0)
            {
                var best = sures.OrderByDescending(t => CleSure(x, t.Item1, t.Item2), new KeyComparer()).First();
                Apply(c, best.Item2);
                RaisonSure(c, x, best.Item1, best.Item2, puitsJet, reserve, phaseOver, store);
                return c;
            }
            if (tamponOn && Tampon(c, x, false)) return c;
            var risky = candidats.OrderBy(t => CleNonSure(x, t.Item2), new KeyComparer()).First();
            Apply(c, risky.Item2);
            RaisonRisquee(c, x, risky.Item2, risque, sources);
            return c;
        }

        private static void SetExo(Advice c, ExoPlan plan)
        {
            if (plan == null) return;
            c.Rune = plan.Rune;
            c.Weight = plan.W;
            c.Chances = ForgeModel.Exo();
        }

        private static void Apply(Advice c, Pick p)
        {
            c.Line = p.Line;
            c.Rune = p.Rune;
            c.Cell = p.Cell < p.Line.Cells.Length ? p.Cell : -1;
            c.Weight = p.Weight;
            c.Safe = p.Sure;
            c.LossTolerable = p.PerteFaible;
        }

        // _attente_chute : points a perdre pour que la plus grosse rune passe (1 a 3), si la rune choisie est plus petite.
        private static int AttenteChute(LineState s, Pick r)
        {
            List<ForgeCatalog.Rune> runes = RunesOf(ForgeCatalog.Instance, s.Line.Effect.Id);
            if (runes.Count == 0) return 0;
            int plusGrosse = runes.Max(x => x.Bonus);
            int k = plusGrosse - s.Missing;
            return r.Bonus < plusGrosse && k > 0 && k <= AttenteMax ? k : 0;
        }

        // Cles d'ordre (tuples compares element par element).
        private sealed class KeyComparer : IComparer<double[]>
        {
            public int Compare(double[] a, double[] b)
            {
                for (int i = 0; i < Math.Min(a.Length, b.Length); i++) { int c = a[i].CompareTo(b[i]); if (c != 0) return c; }
                return a.Length.CompareTo(b.Length);
            }
        }

        // _cle_sure : rang, pas de depassement, pas de malus, puis gain NET attendu de la passe avec tes chances sur la
        // ligne (critique = +poids ; neutre = +poids moins la part non couverte par le reliquat ; echec = cette part perdue).
        private static double[] CleSure(Ctx x, LineState s, Pick r)
        {
            double pp = Pp(s.Line), w = r.Weight;
            double[] tete = { -Rank(s.Goal), r.Depasse ? 0 : 1, r.Malus ? 0 : 1 };
            if (s.Line.Max <= 0) return tete.Concat(new[] { Math.Min(w, s.Missing * pp), s.Missing * pp }).ToArray();
            Chances ch = ForgeModel.LineChances(x.Session, s.Line, r.Bonus, s.Line.Value);
            double trou = 0.8 * Math.Max(0, w - x.Puits);
            double net = ch.Critical * w + ch.Neutral * (w - trou) - ch.Failure * Math.Max(trou, 0.8 * w);
            return tete.Concat(new[] { net, s.Missing * pp }).ToArray();
        }

        // _cle_non_sure : aucune rune sure : la plus legere d'abord (perte la plus faible), a poids egal la ligne la plus lourde.
        private static double[] CleNonSure(Ctx x, Pick r)
        {
            return new[] { r.Depasse ? 1.0 : 0.0, r.Malus ? 1.0 : 0.0, r.Weight - x.Puits, -Pp(r.Line) };
        }

        // _runes_restantes : tentatives attendues pour finir le jet.
        private static double RunesRestantes(Ctx x, List<LineState> enRetard)
        {
            double n = 0;
            foreach (LineState s in enRetard)
            {
                List<ForgeCatalog.Rune> runes = RunesOf(ForgeCatalog.Instance, s.Line.Effect.Id);
                if (runes.Count == 0) { n += 1; continue; }
                int reste = Math.Max(1, s.Target - s.Margin - s.Line.Value), valeur = s.Line.Value;
                foreach (int t in runes.Select(r => r.Bonus).OrderByDescending(b => b))
                {
                    int k = reste / t;
                    reste %= t;
                    if (k > 0)
                    {
                        n += k / Math.Max(0.05, ForgeModel.LineChances(x.Session, s.Line, t, valeur).Success);
                        valeur += k * t;
                    }
                }
                if (reste > 0) n += 1 / ChanceNormale;
            }
            return n;
        }

        // _tampon : monter les lignes sacrifiables restees sous leur tampon (une ligne a 0 ne peut pas sauter).
        private static bool Tampon(Advice c, Ctx x, bool toujours)
        {
            if (x.Puits > 0 && !toujours) return false;
            List<Tuple<ForgeLine, Pick, double, int>> candidats = new List<Tuple<ForgeLine, Pick, double, int>>();
            foreach (ForgeLine l in x.Panel.Lines)
            {
                if (l.Effect == null || IsMalus(l)) continue;
                LineGoal g = GoalOf(x.Goal, l);
                if (g.Role != LineRole.Sacrifice || (x.Goal != null && x.Goal.ExoList.Contains(l.Effect.Id))) continue;
                int voulu = TamponOf(g, l);
                if (toujours) voulu = Math.Max(voulu, 1);
                if (Pp(l) <= 0 || l.Value >= voulu) continue;
                Pick r = ChooseRune(x, l, voulu - l.Value, x.Puits);
                if (r != null && (r.Sure || (toujours && r.PerteFaible)) && !r.Depasse) candidats.Add(Tuple.Create(l, r, Pp(l), voulu));
            }
            if (candidats.Count == 0) return false;
            var best = candidats.OrderByDescending(t => t.Item3).ThenBy(t => t.Item2.Weight).First();
            c.Status = "en_cours"; c.Phase = "tampon";
            Apply(c, best.Item2);
            c.Reason = best.Item1.Effect.Name + " est à " + best.Item1.Value + " : une ligne à 0 ne peut pas sauter, donc une perte tomberait sur tes autres lignes. "
                + "Monte-la à " + best.Item4 + " avec la " + best.Item2.Rune.Name + " (poids " + Num(best.Item2.Weight) + ") : elle servira de tampon et sautera à la place d'une ligne utile. À faire avant de prendre un risque.";
            c.StatusText = "Tampon : " + best.Item1.Effect.Name + ".";
            return true;
        }

        // _remise_base : ligne de base (PA / PM / PO d'origine) sous son Min : remise avant tout le reste, si la rune est
        // sure ou la perte tolerable (mode « faible »), ou dans tous les cas (« force »).
        private static bool RemiseBase(Advice c, Ctx x, string mode)
        {
            foreach (ForgeLine l in x.Panel.Lines.OrderByDescending(Pp))
            {
                if (!IsBaseLine(l) || GoalOf(x.Goal, l).Role == LineRole.Ignore || l.Value >= l.Min) continue;
                Pick r = ChooseRune(x, l, l.Min - l.Value, x.Puits);
                if (r == null) continue;
                bool couverte = mode == "force" || r.Sure || r.PerteFaible;
                if (!couverte) continue;
                c.Status = "en_cours"; c.Phase = "remise";
                Apply(c, r);
                c.Reason = l.Effect.Name + " est à " + l.Value + " pour un minimum de " + l.Min + " : c'est une ligne d'origine de l'objet, "
                    + (mode != "force" ? "remets-la tout de suite, pendant que le reliquat qu'elle a donné en sautant est encore là" : "remets-la avant l'over ou l'exo")
                    + ", avec la " + r.Rune.Name + " (poids " + Num(r.Weight) + ", reliquat " + Num(x.Puits) + ").";
                c.StatusText = "Remise de " + l.Effect.Name + ".";
                return true;
            }
            return false;
        }

        // _restaurer : presque parfait (sans exo ni over pose) : le reliquat restant remet les lignes sacrifiees (sures).
        private static bool Restaurer(Advice c, Ctx x)
        {
            if (x.Panel.Lines.Any(l => l.Effect != null && l.Value > 0 && ((x.Goal != null && x.Goal.ExoList.Contains(l.Effect.Id) && IsExoLine(l)) || (l.Max > 0 && l.Value > l.Max)))) return false;
            if (x.Puits <= 0) return false;
            List<Tuple<ForgeLine, Pick, double>> candidats = new List<Tuple<ForgeLine, Pick, double>>();
            foreach (ForgeLine l in x.Panel.Lines)
            {
                if (l.Effect == null || IsMalus(l)) continue;
                LineGoal g = GoalOf(x.Goal, l);
                if (g.Role != LineRole.Sacrifice || (x.Goal != null && x.Goal.ExoList.Contains(l.Effect.Id))) continue;
                int cible = TargetOf(g, l);
                if (cible <= 0 || Pp(l) <= 0 || l.Value >= cible) continue;
                Pick r = ChooseRune(x, l, cible - l.Value, x.Puits);
                if (r != null && r.Sure && !r.Depasse) candidats.Add(Tuple.Create(l, r, Pp(l)));
            }
            if (candidats.Count == 0) return false;
            var best = candidats.OrderByDescending(t => t.Item3).ThenByDescending(t => t.Item2.Weight).First();
            c.Status = "en_cours"; c.Phase = "remise";
            Apply(c, best.Item2);
            c.Reason = "Presque parfait atteint et plus de tentative d'exo sûre : remets " + best.Item1.Effect.Name + " (à " + best.Item1.Value + ") avec le reliquat restant ("
                + Num(x.Puits) + "). Cette ligne avait libéré du reliquat en sautant : la remettre redonne de la stat à sacrifier plus tard. La " + best.Item2.Rune.Name
                + " pèse " + Num(best.Item2.Weight) + " : si elle échoue tu ne perds que du reliquat.";
            c.StatusText = "Remise de " + best.Item1.Effect.Name + ".";
            return true;
        }

        // _recharge : reliquat a sec avant l'exo : remettre une ligne lourde sacrifiee a 0 (Invocation…), qui rendra son
        // poids en reliquat si elle saute pendant la tentative.
        private static bool Recharge(Advice c, Ctx x, ExoPlan plan)
        {
            if (plan == null || plan.Sures > 0 || x.Puits >= plan.W) return false;
            List<Tuple<ForgeLine, Pick, double>> candidats = new List<Tuple<ForgeLine, Pick, double>>();
            foreach (ForgeLine l in x.Panel.Lines)
            {
                if (l.Effect == null || IsMalus(l)) continue;
                LineGoal g = GoalOf(x.Goal, l);
                if (g.Role != LineRole.Sacrifice || x.Goal.ExoList.Contains(l.Effect.Id) || Pp(l) <= 0 || l.Value > 0) continue;
                int cible = Pp(l) >= 20 ? Math.Max(1, TargetOf(g, l)) : TamponOf(g, l);
                if (cible <= 0) continue;
                Pick r = ChooseRune(x, l, cible - l.Value, x.Puits);
                if (r != null && !r.Depasse) candidats.Add(Tuple.Create(l, r, Pp(l)));
            }
            if (candidats.Count == 0) return false;
            var best = candidats.OrderByDescending(t => t.Item3).First();
            c.Status = "en_cours"; c.Phase = "remise";
            Apply(c, best.Item2);
            double manque = Math.Max(0, best.Item2.Weight - x.Puits);
            c.Reason = "Reliquat " + Num(x.Puits) + " : la tentative d'exo n'est pas sûre. " + best.Item1.Effect.Name + " est à 0 : remets-la avec la " + best.Item2.Rune.Name
                + " (poids " + Num(best.Item2.Weight) + "). Si elle saute pendant la tentative, un seul point perdu te rend environ " + Num(best.Item3)
                + " de reliquat. Attention : sans reliquat, la remise elle-même peut faire perdre jusqu'à " + Num(manque) + " de poids sur tes autres lignes.";
            c.StatusText = "Recharge avant l'exo : " + best.Item1.Effect.Name + ".";
            return true;
        }

        // _reliquat_restant : presque parfait avec du reliquat : une rune sure gagnante en moyenne (critique - echec) x poids.
        private static bool ReliquatRestant(Advice c, Ctx x, List<LineState> visees)
        {
            if (x.Puits <= 0) return false;
            Tuple<double, LineState, Pick> best = null;
            foreach (LineState s in visees)
            {
                if (s.Missing <= 0 || IsMalus(s.Line)) continue;
                Pick r = ChooseRune(x, s.Line, s.Missing, x.Puits);
                if (r != null && !r.Sure) r = r.PlusSure;
                if (r == null || !r.Sure || r.Depasse || s.Line.Max <= 0) continue;
                Chances ch = ForgeModel.LineChances(x.Session, s.Line, r.Bonus, s.Line.Value);
                double gain = (ch.Critical - ch.Failure) * r.Weight;
                if (gain >= GainMiniReliquat && (best == null || gain > best.Item1)) best = Tuple.Create(gain, s, r);
            }
            if (best == null) return false;
            c.Status = "en_cours"; c.Phase = "reliquat_restant";
            Apply(c, best.Item3);
            c.Reason = "Presque parfait atteint, mais il reste " + Num(x.Puits) + " de reliquat : la " + best.Item3.Rune.Name + " (poids " + Num(best.Item3.Weight)
                + ") tient dedans, donc aucune ligne ne peut sauter. Sur " + best.Item2.Line.Effect.Name + " (" + best.Item2.Line.Value + ", cible " + best.Item2.Target
                + ") elle rapporte en moyenne +" + best.Item1.ToString("0.0", CultureInfo.GetCultureInfo("fr-FR")) + " de poids par passe. Près du maximum, ce n'est plus rentable : on passe alors à la suite.";
            c.StatusText = "Reliquat restant : " + best.Item2.Line.Effect.Name + ".";
            return true;
        }

        private static Advice EtapeFin(Advice c, Ctx x, List<LineState> visees, bool exoATenter, bool quasi, bool phaseOver, bool overVoulu, ExoPlan plan)
        {
            if (!exoATenter)
            {
                if (Restaurer(c, x)) return c;
            }
            else if (Recharge(c, x, plan)) return c;
            if (!phaseOver && ReliquatRestant(c, x, visees)) return c;
            c.Status = exoATenter ? "exo" : "atteint";
            List<string> encore = visees.Where(s => s.Missing > 0).Select(s => s.Line.Effect.Name + " (manque " + s.Missing + ")").ToList();
            c.Reason = "Presque parfait atteint : toutes les lignes visées sont à leur cible moins leur marge ou mieux."
                + (encore.Count > 0 ? " Pour viser le maximum : " + string.Join(", ", encore.ToArray()) + "." : "")
                + " (" + x.Panel.Lines.Count + " lignes lues : vérifie qu'il n'en manque aucune.)"
                + (exoATenter ? " Il reste l'exo à tenter." : "")
                + (quasi ? " Reliquat épuisé et retard faible : on passe à l'exo sans insister sur le jet." : "")
                + (phaseOver ? " Over visé aussi : atteint." : "")
                + (overVoulu && exoATenter && !phaseOver ? " Ensuite : over demandé." : "");
            c.StatusText = exoATenter ? "Presque parfait : tente l'exo." : "Objectif atteint : jet presque parfait.";
            if (exoATenter) SetExo(c, plan);
            return c;
        }

        private static void RaisonSure(Advice c, Ctx x, LineState s, Pick r, double puitsJet, double reserve, bool phaseOver, ForgeStore store)
        {
            if (reserve > 0) c.Warnings.Add("Réserve d'exo : " + Num(reserve) + " de reliquat gardé pour " + store.ReserveExo + " tentative(s) ; reliquat utilisable pour le jet : " + Num(puitsJet) + ".");
            if (phaseOver) c.Warnings.Add("Phase over : un échec ou un succès neutre retire d'abord l'over (puis le reliquat), avant le jet normal.");
            string tete = s.Line.Effect.Name + " est à " + s.Line.Value + " pour une cible de " + s.Target + " (manque " + s.Missing + "). ";
            if (r.PerteFaible)
            {
                double perte = Math.Min(r.Weight - x.Puits, x.Total);
                c.Reason = tete + "La " + r.Rune.Name + " pèse " + Num(r.Weight) + " pour un reliquat de " + Num(x.Puits) + " : si elle échoue, tu peux perdre jusqu'à "
                    + Num(perte) + " de poids (" + (x.Total > 0 ? Num(perte / x.Total * 100) : "0") + " % de l'objet qui pèse " + Num(x.Total) + "), ce qui reste tolérable. "
                    + "On prend la plus grosse rune qui ne dépasse pas la cible : moins de tentatives à faire.";
                if (r.PlusSure != null) c.Reason += " Option 100 % sûre pour le reliquat : " + r.PlusSure.Rune.Name + (r.PlusSure.Malus ? " (mais la ligne est déjà haute pour cette petite rune : chance réduite)." : ".");
            }
            else c.Reason = tete + "La " + r.Rune.Name + " pèse " + Num(r.Weight) + " pour un reliquat de " + Num(x.Puits) + " : si elle échoue, tu ne perds que du reliquat, aucune ligne.";
            if (r.Depasse) c.Reason += " Attention : la plus petite rune de cette stat dépasse la cible de " + (r.Bonus - s.Missing) + ".";
            if (r.Malus) c.Reason += " Note : " + s.Line.Effect.Name + " est à " + s.Line.Value + ", soit 20 fois le bonus de cette rune ou plus ; elle passe moins bien, mais aucune rune plus grosse n'est possible sans dépasser la cible.";
            c.StatusText = (s.Line.Effect.Name + " : manque " + s.Missing + ".");
        }

        private static void RaisonRisquee(Advice c, Ctx x, Pick r, List<string> risque, List<string> sources)
        {
            double manquePuits = r.Weight - x.Puits;
            c.Reason = "Aucune rune sûre : rune conseillée " + r.Rune.Name + ", poids " + Num(r.Weight) + " pour un reliquat de " + Num(x.Puits) + " (il manque " + Num(manquePuits) + ").";
            List<ForgeCatalog.Rune> runes = RunesOf(ForgeCatalog.Instance, r.Line.Effect.Id);
            if (runes.Count > 0 && runes[0].Bonus < r.Bonus)
            {
                double w0 = runes[0].Bonus * Pp(r.Line);
                c.Reason += " Plus légère sur cette ligne : " + runes[0].Name + " (+" + runes[0].Bonus + "), poids " + Num(w0) + ", il manquerait " + Num(Math.Max(0, w0 - x.Puits))
                    + " : moins de perte possible, mais moins de points par passe.";
            }
            c.Reason += PertePossible(manquePuits, x.Total);
            c.Reason += " La perte tombe sur des lignes au hasard. Lignes qui peuvent perdre des points : " + (risque.Count > 0 ? string.Join(", ", risque.ToArray()) : "aucune") + ".";
            if (sources.Count > 0) c.Reason += " Lignes source de puits présentes : " + string.Join(", ", sources.ToArray()) + " : si l'une d'elles saute, le reliquat remonte nettement.";
            c.Reason += " Tu peux aussi t'arrêter ici.";
            c.StatusText = "Aucune rune sûre : risque de perte.";
        }

        // ---------- Report du dernier point en malus (_reporter_malus) ----------

        public static double? PassesParPoint(ForgeSession session, ForgeLine l, int bonus, int valeur, double w)
        {
            if (l.Max <= 0) return null;
            double e = ForgeModel.LineChances(session, l, bonus, valeur).Failure;
            return 1.0 / Math.Max(1e-6, (1.0 - e) * w);
        }

        private static bool DernierPointMalus(Advice c, ForgeSession session)
        {
            if (c.Status != "en_cours" || c.Phase != "" || c.Rune == null || c.Line == null) return false;
            ForgeLine l = c.Line;
            if (l.Max <= 0 || l.Value < ReportRemplissage * l.Max) return false;
            double? ppp = PassesParPoint(session, l, c.Rune.Bonus, l.Value, c.Weight);
            return ppp.HasValue && ppp.Value > ReportSeuilPasses;
        }

        private static Advice ReporterMalus(Advice c, ForgePanel panel, ItemGoal goal, ForgeStore store, ForgeSession session)
        {
            if (!DernierPointMalus(c, session)) return c;
            HashSet<int> exclues = new HashSet<int>();
            Advice c2 = c;
            bool found = false;
            for (int i = 0; i < 3; i++)
            {
                exclues.Add(c2.Line.Effect.Id);
                c2 = Conseiller(panel, goal, store, session, new HashSet<int>(exclues));
                if (c2.Status != "en_cours" || c2.Phase != "" || c2.Rune == null) return c;
                if (!DernierPointMalus(c2, session)) { found = true; break; }
            }
            if (!found) return c;
            double? ppp = PassesParPoint(session, c.Line, c.Rune.Bonus, c.Line.Value, c.Weight);
            foreach (string w in c.Warnings) if (!c2.Warnings.Contains(w)) c2.Warnings.Insert(0, w);
            c2.Reason = "Dernier point de " + c.Line.Effect.Name + " reporté (" + c.Rune.Name + (ppp.HasValue ? " : environ " + ppp.Value.ToString("0.0", CultureInfo.GetCultureInfo("fr-FR"))
                + " passes attendues par point de poids, contre environ 0,15 pour monter une autre ligne" : "") + " ; il sera proposé quand il ne restera rien d'autre). " + c2.Reason;
            return c2;
        }

        // ---------- Strategie optimisee (strategie_optimisee.py) ----------

        private static void Optimise(Advice c, ForgePanel panel, ItemGoal goal, ForgeStore store, ForgeSession session)
        {
            Pick baseRune = c.Rune != null && c.Line != null ? new Pick { Line = c.Line, Rune = c.Rune, Cell = c.Cell, Weight = c.Weight, Sure = c.Safe } : null;
            bool finiParLeConseil = c.Status == "atteint" || (c.Status == "en_cours" && c.Rune == null);
            string raison;
            Tuple<ForgeLine, ForgeCatalog.Rune, Chances, int, int> choix = null;
            if (c.Phase != "" || !(c.Status == "en_cours" || finiParLeConseil)) raison = "exo, reliquat ou remise : géré par le conseil habituel";
            else choix = Choisir(panel, goal, store, session, out raison);
            if (choix == null)
            {
                c.Strategy = "repli_optimise";
                c.StrategyNote = "Conseil optimisé : " + raison + " -> conseil habituel affiché.";
                c.Warnings.Add(c.StrategyNote);
                return;
            }
            ForgeLine l = choix.Item1;
            ForgeCatalog.Rune rune = choix.Item2;
            Chances ch = choix.Item3;
            bool meme = baseRune != null && baseRune.Line == l && baseRune.Rune.Id == rune.Id;
            string ancien = baseRune != null ? baseRune.Rune.Name : null;
            double puits = panel.Reliquat ?? 0, total = TotalWeight(panel);
            if (!meme)
            {
                c.Line = l; c.Rune = rune; c.Cell = choix.Item4 < l.Cells.Length ? choix.Item4 : -1;
                c.Weight = rune.Bonus * Pp(l); c.Safe = c.Weight <= puits + 1e-9;
                c.LossTolerable = !c.Safe && PerteTolerable(c.Weight, puits, total, store);
            }
            c.Strategy = "optimisee";
            if (finiParLeConseil) c.Status = "en_cours";
            c.StrategyNote = "Conseil optimisé : meilleure chance par kamas selon le modèle de réussite (SC " + Chances.Percent(ch.Critical) + ", SN " + Chances.Percent(ch.Neutral)
                + ", EC " + Chances.Percent(ch.Failure) + " ; estimation). " + (meme ? "Même rune que le conseil habituel." : ancien != null ? "Conseil habituel : " + ancien + "."
                : "Le conseil habituel s'arrêtait ici ; " + l.Effect.Name + " est encore sous ta cible.");
            if (raison.Length > 0) c.StrategyNote += " Attention : " + raison + ".";
            if (choix.Item5 > 0) c.StrategyNote += " OVER : " + l.Effect.Name + " passera " + choix.Item5 + " au-dessus du max du jeu si la rune réussit (un over se perd en premier lors d'un échec).";
            if (!c.Safe)
            {
                // _rune : rune plus legere et sure, proposee en alternative quand la rune choisie ne l'est pas.
                ForgeCatalog.Rune lighter = RunesOf(ForgeCatalog.Instance, l.Effect.Id).Where(r => r.Bonus < rune.Bonus && r.Bonus * Pp(l) <= puits + 1e-9).LastOrDefault();
                if (lighter != null) c.StrategyNote += " Option 100 % sûre pour le reliquat : " + lighter.Name + (l.Value >= SeuilMalus * lighter.Bonus ? " (ligne déjà haute pour cette petite rune : chance réduite)." : ".");
            }
            c.Reason = c.StrategyNote;
            c.StatusText = l.Effect.Name + " : rune optimisée.";
        }

        // choisir : parmi les lignes qui manquent, la rune qui donne le plus de poids utile par kamas :
        //   score = (SC + SN) x poids utile / prix - 0,5 x EC x poids de la rune / prix.
        // Jamais au-dessus du max du jeu (ni de ton maximum) ; regles dures : pas de ligne negative, exo, source, exo visee,
        // ligne ignoree ; PA / PM / PO jamais choisies ici ; rune sans prix ignoree.
        private static Tuple<ForgeLine, ForgeCatalog.Rune, Chances, int, int> Choisir(ForgePanel panel, ItemGoal goal, ForgeStore store, ForgeSession session, out string raison)
        {
            raison = "";
            int level = session != null && session.Item != null ? session.Item.Level : 200;
            List<ForgeLine> lignes = panel.Lines.Where(l => l.Effect != null).ToList();
            if (panel.Warnings.Count > 0 && panel.Warnings.Any(w => w.StartsWith("libellé inconnu") || w.Contains("min ou max"))) { raison = "tableau douteux (lecture à vérifier)"; return null; }
            if (lignes.Count < 3) { raison = "objet inconnu ou trop peu de lignes lues"; return null; }
            foreach (ForgeLine l in lignes)
            {
                if (Array.IndexOf(new[] { 111, 128, 117 }, l.Effect.Id) < 0 && GoalOf(goal, l).Role != LineRole.Ignore && !IsExoLine(l) && l.Max == 0)
                { raison = "maximum non lu (" + l.Effect.Name + ")"; return null; }
            }
            bool exoPosee = lignes.Any(l => IsExoLine(l) && l.Value > 0);
            Tuple<double, Tuple<ForgeLine, ForgeCatalog.Rune, Chances, int, int>> meilleur = null;
            int sansPrix = 0, manqueLignes = 0;
            List<ForgeLine> bloquees = new List<ForgeLine>();
            foreach (ForgeLine l in lignes)
            {
                LineGoal g = GoalOf(goal, l);
                if (Array.IndexOf(new[] { 111, 128, 117 }, l.Effect.Id) >= 0 || g.Role != LineRole.Target || (goal != null && goal.ExoList.Contains(l.Effect.Id))
                    || IsExoLine(l) || l.Max <= 0 || l.Value < 0) continue;
                if (session != null && session.Blocked.Contains(l.Effect.Id)) continue;
                List<ForgeCatalog.Rune> runes = RunesOf(ForgeCatalog.Instance, l.Effect.Id);
                if (runes.Count == 0 || Pp(l) <= 0) continue;
                int cible = TargetOf(g, l);
                int lim = Math.Max(l.Max, cible);
                if (g.Maximum > 0) lim = Math.Min(lim, g.Maximum);
                int v = l.Value;
                if (v >= cible - MarginOf(g, l, store)) continue;
                manqueLignes++;
                double w = Pp(l);
                if (runes.All(r => v + r.Bonus > lim)) bloquees.Add(l);
                int limOver = exoPosee || g.Maximum > 0 ? lim : int.MaxValue;
                for (int i = 0; i < runes.Count; i++)
                {
                    int m = runes[i].Bonus;
                    if (v + m > limOver || store.StockOf(runes[i].Id) == 0) continue;
                    long px = store.Price(runes[i].Id);
                    if (px <= 0) { sansPrix++; continue; }
                    if (ForgeModel.Forbidden(panel.Lines, l, m) != null) continue;
                    Chances ch = ForgeModel.Theoretical(panel.Lines, l, m, level);
                    double s = ch.Success * Math.Min(m, Math.Max(0, cible - v)) * w / px - 0.5 * ch.Failure * m * w / px;
                    if (meilleur == null || s > meilleur.Item1) meilleur = Tuple.Create(s, Tuple.Create(l, runes[i], ch, i, Math.Max(0, v + m - l.Max)));
                }
            }
            if (meilleur != null) { if (sansPrix > 0) raison = sansPrix + " rune(s) sans prix ignorée(s) : remplis l'onglet Stock et coûts"; return meilleur.Item2; }
            if (!exoPosee)
            {
                foreach (ForgeLine l in bloquees)
                {
                    LineGoal g = GoalOf(goal, l);
                    int cible = TargetOf(g, l);
                    if (g.Maximum > 0 || cible > l.Max) continue;
                    List<ForgeCatalog.Rune> runes = RunesOf(ForgeCatalog.Instance, l.Effect.Id);
                    ForgeCatalog.Rune r = runes[0];
                    long px = store.Price(r.Id);
                    if (px <= 0) { sansPrix++; continue; }
                    if (ForgeModel.Forbidden(panel.Lines, l, r.Bonus) != null) continue;
                    Chances ch = ForgeModel.Theoretical(panel.Lines, l, r.Bonus, level);
                    double w = Pp(l);
                    double s = ch.Success * Math.Min(r.Bonus, Math.Max(0, cible - l.Value)) * w / px - 0.5 * ch.Failure * r.Bonus * w / px;
                    if (meilleur == null || s > meilleur.Item1) meilleur = Tuple.Create(s, Tuple.Create(l, r, ch, 0, l.Value + r.Bonus - l.Max));
                }
                if (meilleur != null) { if (sansPrix > 0) raison = sansPrix + " rune(s) sans prix ignorée(s)"; return meilleur.Item2; }
            }
            raison = sansPrix > 0 ? "prix des runes inconnus (remplis l'onglet Stock et coûts)" : manqueLignes == 0 ? "ta cible est atteinte" : "aucune rune ne rentre sous le maximum";
            return null;
        }

        // ---------- Chances, risques et lignes fragiles (fin de _conseiller_complet) ----------

        private static void Finish(Advice c, ForgePanel panel, ItemGoal goal, ForgeStore store, ForgeSession session)
        {
            double puits = panel.Reliquat ?? 0;
            if (c.Rune != null && c.Line != null)
            {
                Chances ch = c.Strategy == "optimisee"
                    ? ForgeModel.Theoretical(panel.Lines, c.Line, c.Rune.Bonus, session != null && session.Item != null ? session.Item.Level : 200)
                    : ForgeModel.LineChances(session, c.Line, c.Rune.Bonus, c.Line.Value);
                c.Chances = ch;
                c.Seen = session != null ? (int)Math.Round(session.LiveCount(c.Line, c.Rune.Bonus, c.Line.Value)) : 0;
                double tot = c.Seen + ForgeModel.Prior;
                c.ChanceMargin = Math.Max(0.05, Math.Sqrt(ch.Failure * (1 - ch.Failure) / (tot + 1)));
                c.ExpectedLoss = ch.Failure * c.Weight + ch.Neutral * Math.Max(0, c.Weight - puits);
                c.Reason += " Risque de cette rune : poids " + Num(c.Weight) + ", ≈" + Chances.Percent(ch.Failure) + " d'échec (± " + Chances.Percent(c.ChanceMargin) + " ; "
                    + (c.Seen > 0 ? c.Seen + " passes de cette rune à ce niveau sur cet objet" : "aucune passe de cette rune à ce niveau sur cet objet, estimation générale")
                    + "), perte attendue sur tes lignes ≈ " + Num(c.ExpectedLoss) + " de poids.";
                Chances? passe = ForgeModel.PassChances(panel);
                if (passe.HasValue && ForgeModel.Fill(panel) >= 0.8) c.Reason += " Plus l'objet approche de son maximum, plus les échecs augmentent.";
                c.Title = ShortName(c.Rune) + " sur " + c.Line.Effect.Name;
                c.Stock = store.StockOf(c.Rune.Id);
                if (c.Stock >= 0 && c.Stock <= 3) c.Warnings.Add("Plus que " + c.Stock + " " + ShortName(c.Rune) + " en stock.");
                List<string> fragiles = new List<string>(), exposees = new List<string>();
                foreach (ForgeLine l in panel.Lines)
                {
                    if (l.Effect == null || l.Value <= 0 || l == c.Line) continue;
                    LineGoal g = GoalOf(goal, l);
                    bool exoPosee = goal != null && goal.ExoList.Contains(l.Effect.Id) && IsExoLine(l);
                    bool surOver = l.Max > 0 && l.Value > l.Max && g.Over <= 0;
                    if (exoPosee || surOver) fragiles.Add(l.Effect.Name);
                    else if (g.Role == LineRole.Target && ((l.Max > 0 && l.Value > l.Max && g.Over > 0) || (IsExoLine(l) && (goal == null || !goal.ExoList.Contains(l.Effect.Id)))))
                        exposees.Add(l.Effect.Name + (l.Max > 0 ? " (over)" : " (exo)"));
                }
                if (fragiles.Count > 0)
                {
                    c.Warnings.Insert(0, "ATTENTION : " + string.Join(", ", fragiles.ToArray()) + " est en exo/over. Une rune d'un AUTRE type qui ne passe pas en succès critique retire d'abord cette ligne, "
                        + "AVANT le reliquat. Même une rune « sûre » peut la coûter. Finis le jet avant de tenter l'exo, puis arrête-toi.");
                    c.Reason = "⚠ " + string.Join(", ", fragiles.ToArray()) + " (exo/over posé) risque de sauter à la prochaine rune d'un autre type, même sûre : si l'exo compte plus que ce qui manque, arrête-toi ici. " + c.Reason;
                }
                if (exposees.Count > 0 && !c.Safe)
                    c.Warnings.Add("Déjà sur l'objet : " + string.Join(", ", exposees.ToArray()) + ". La rune conseillée pèse plus que le reliquat : si elle ne passe pas en critique, la perte peut tomber d'abord sur ces lignes.");
            }
            else if (c.Rune != null)
            {
                c.Title = ShortName(c.Rune) + " (exo)";
                c.Stock = store.StockOf(c.Rune.Id);
                c.Warnings.Add("La rune d'exo se prend dans l'inventaire (elle n'est pas dans les cases du tableau).");
            }
            if (c.StatusText.Length == 0) c.StatusText = c.Status == "atteint" ? "Objectif atteint." : c.Status == "exo" ? "Tente l'exo." : c.Reason;
        }

        // ---------- Plan (plan_runes) ----------

        // Suite de runes pour finir le jet en supposant que chaque rune reussit ; s'arrete des qu'une rune n'est plus sure
        // (ni a perte tolerable) : au-dela, le resultat depend d'un echec possible. Besoin = reliquat pour finir le jet.
        private static void MakePlan(Advice advice, ForgePanel panel, ItemGoal goal, ForgeStore store, ForgeSession session)
        {
            ForgePanel cp = Clone(panel);
            double besoin = 0;
            foreach (ForgeLine l in cp.Lines)
            {
                if (l.Effect == null) continue;
                LineGoal g = GoalOf(goal, l);
                if (g.Role != LineRole.Target || IsMalus(l)) continue;
                int cible = TargetOf(g, l);
                besoin += Math.Max(0, cible - MarginOf(g, l, store) - l.Value) * Pp(l);
            }
            advice.PlanNeed = besoin;
            double cost = 0, passes = 0;
            for (int step = 0; step < 16; step++)
            {
                Advice c = Conseiller(cp, goal, store, session, new HashSet<int>());
                if (c.Status != "en_cours" || c.Rune == null || c.Line == null) break;
                if (!(c.Safe || c.LossTolerable)) break;
                advice.Plan.Add(ShortName(c.Rune));
                Chances ch = ForgeModel.LineChances(session, c.Line, c.Rune.Bonus, c.Line.Value);
                if (ch.Success > 0) { passes += 1 / ch.Success; long px = store.Price(c.Rune.Id); if (px > 0) cost += px / ch.Success; }
                ForgeLine target = cp.Lines.Find(l => l == c.Line);
                if (target == null) break;
                target.Value += c.Rune.Bonus;
                cp.Reliquat = Math.Max(0, (cp.Reliquat ?? 0) - c.Weight);
            }
            advice.PlanPasses = passes;
            advice.PlanCost = (long)cost;
        }

        private static ForgePanel Clone(ForgePanel panel)
        {
            ForgePanel cp = new ForgePanel { Reliquat = panel.Reliquat, Profession = panel.Profession, ItemName = panel.ItemName, Table = panel.Table };
            foreach (ForgeLine l in panel.Lines)
                cp.Lines.Add(new ForgeLine { Effect = l.Effect, Label = l.Label, Value = l.Value, Min = l.Min, Max = l.Max, Percent = l.Percent, Row = l.Row, Cells = l.Cells, HiddenFromView = l.HiddenFromView });
            return cp;
        }

        // ---------- Regles du jeu supplementaires (plafonds 101) ----------

        public static string Allowed(ForgePanel panel, ForgeLine line, int bonus)
        {
            if (line.Effect == null || line.Effect.Weight <= 0) return null;
            string forbidden = ForgeModel.Forbidden(panel.Lines, line, bonus);
            if (forbidden != null) return forbidden;
            if (line.Max > 0 && line.Value + bonus > line.Max && panel.Lines.Exists(l => l != line && IsExoLine(l))) return "over impossible avec une exo posée";
            return null;
        }

        // ---------- Textes ----------

        public static string ShortName(ForgeCatalog.Rune rune) { return rune.Name.StartsWith("Rune ") ? rune.Name.Substring(5) : rune.Name; }
        public static string Number(double value) { return Num(value); }
        private static string Num(double value) { return Math.Round(value, 2).ToString("0.##", CultureInfo.GetCultureInfo("fr-FR")); }
        public static string Kamas(long value) { return value.ToString("#,0", CultureInfo.GetCultureInfo("fr-FR")).Replace(' ', ' ') + " k"; }
    }
}
