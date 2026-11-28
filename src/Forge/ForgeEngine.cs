using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DofuxyaManager.Forge
{
    // Moteur de l'assistant de forgemagie. Principes et mesures repris d'Assistant Forge (SiclUve, licence MIT,
    // voir assets\forge\LICENSE-AssistantForge.txt) ; poids officiels tires des donnees du jeu (catalogue).
    // Observation seule : il conseille, il n'agit jamais dans le jeu.

    // ---------- Chances d'une passe ----------

    internal struct Chances
    {
        public double Critical, Neutral, Failure;
        public double Success { get { return Critical + Neutral; } }

        public override string ToString()
        {
            return "SC " + Percent(Critical) + " · SN " + Percent(Neutral) + " · EC " + Percent(Failure);
        }

        public static string Percent(double p)
        {
            return Math.Round(p * 100).ToString(CultureInfo.InvariantCulture) + " %";
        }
    }

    internal static class ForgeModel
    {
        // Modele par position de la ligne par rapport a son maximum (Assistant Forge, v129 : 18 155 passes de 49
        // sessions) : c'est la position qui predit le mieux l'issue, plus que le poids de la rune.
        private static readonly Chances Below80 = new Chances { Critical = 0.385, Neutral = 0.493, Failure = 0.122 };
        private static readonly Chances From80To95 = new Chances { Critical = 0.223, Neutral = 0.553, Failure = 0.224 };
        private static readonly Chances From95 = new Chances { Critical = 0.027, Neutral = 0.250, Failure = 0.723 };
        private static readonly Chances Over = new Chances { Critical = 0.040, Neutral = 0.223, Failure = 0.737 };
        private static readonly Chances NoMax = new Chances { Critical = 0.331, Neutral = 0.494, Failure = 0.175 };

        public static Chances For(int value, int bonus, int max)
        {
            switch (Case(value, bonus, max))
            {
                case "sans_max": return NoMax;
                case "depasse": return Over;
                case "f<80": return Below80;
                case "f80-95": return From80To95;
                default: return From95;
            }
        }

        // Case du modele : position de la ligne par rapport a son maximum.
        public static string Case(int value, int bonus, int max)
        {
            if (max <= 0) return "sans_max";
            if (value >= max || value + bonus > max) return "depasse";
            double f = Math.Max(0, value) / (double)max;
            return f < 0.8 ? "f<80" : f < 0.95 ? "f80-95" : "f>=95";
        }

        // Chances apprises en direct : le modele (equivalent de 200 passes) corrige par tes passes de toutes les
        // sessions (forgemagie.json), puis par celles de l'objet en cours (equivalent de 30 passes). Une passe
        // dont la rune est estimee (echec) compte aussi.
        public static Chances Learned(int value, int bonus, int max, ForgeStore store, ForgeSession session)
        {
            Chances prior = For(value, bonus, max);
            string key = Case(value, bonus, max);
            int[] global = null;
            if (store != null) store.Observed.TryGetValue(key, out global);
            prior = Blend(prior, global, 200);
            if (session != null)
            {
                int[] own = new int[3];
                foreach (ForgePass pass in session.Passes) if (pass.Case == key) own[(int)pass.Outcome]++;
                prior = Blend(prior, own, 30);
            }
            return prior;
        }

        private static Chances Blend(Chances prior, int[] counts, double weight)
        {
            if (counts == null) return prior;
            int n = counts[0] + counts[1] + counts[2];
            if (n == 0) return prior;
            return new Chances
            {
                Critical = (prior.Critical * weight + counts[0]) / (weight + n),
                Neutral = (prior.Neutral * weight + counts[1]) / (weight + n),
                Failure = (prior.Failure * weight + counts[2]) / (weight + n),
            };
        }

        // Exo (PA, PM, PO… absents de l'objet) : seul un succes critique compte ; Ankama annonce au moins 1 %.
        public static Chances Exo()
        {
            return Over;
        }
    }

    // ---------- Objectifs et reglages (forgemagie.json) ----------

    internal enum LineRole { Target, Sacrifice, Ignore }

    internal sealed class LineGoal
    {
        [JsonPropertyName("cible")] public int Target { get; set; }        // 0 = maximum de la ligne
        [JsonPropertyName("marge")] public int Margin { get; set; } = -1;  // -1 = marge par defaut
        [JsonPropertyName("role")] public LineRole Role { get; set; }
    }

    internal sealed class ItemGoal
    {
        [JsonPropertyName("lignes")] public Dictionary<int, LineGoal> Lines { get; set; } = new Dictionary<int, LineGoal>();
        [JsonPropertyName("exo")] public int Exo { get; set; }             // effet vise en exo, 0 = aucun
    }

    internal sealed class ForgeStore
    {
        [JsonPropertyName("marge")] public int DefaultMargin { get; set; } = 1;
        [JsonPropertyName("prix")] public Dictionary<int, long> Prices { get; set; } = new Dictionary<int, long>();
        [JsonPropertyName("objets")] public Dictionary<int, ItemGoal> Items { get; set; } = new Dictionary<int, ItemGoal>();
        // Place du panneau de l'assistant (pixels WPF), gardee d'une session a l'autre ; 0 = place par defaut.
        [JsonPropertyName("panneau")] public double[] PanelBounds { get; set; }
        // Stock de chaque rune (saisi, puis decompte a chaque passe) ; absent = inconnu.
        [JsonPropertyName("stock")] public Dictionary<int, int> Stock { get; set; } = new Dictionary<int, int>();
        // Issues observees par case du modele : [succes critiques, neutres, echecs] (apprentissage des chances).
        [JsonPropertyName("observe")] public Dictionary<string, int[]> Observed { get; set; } = new Dictionary<string, int[]>();

        private static string Path { get { return System.IO.Path.Combine(AppPaths.DataFolder, "forgemagie.json"); } }

        public static ForgeStore Load()
        {
            try
            {
                if (File.Exists(Path)) return JsonSerializer.Deserialize<ForgeStore>(File.ReadAllText(Path, Encoding.UTF8)) ?? new ForgeStore();
            }
            catch (Exception)
            {
            }
            return new ForgeStore();
        }

        public void Save()
        {
            try
            {
                File.WriteAllText(Path, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }), Encoding.UTF8);
            }
            catch (Exception)
            {
            }
        }

        public ItemGoal GoalFor(int itemId)
        {
            ItemGoal goal;
            if (!Items.TryGetValue(itemId, out goal)) Items[itemId] = goal = new ItemGoal();
            return goal;
        }

        public long Price(int runeId)
        {
            long price;
            return Prices.TryGetValue(runeId, out price) ? price : 0;
        }

        // Stock connu de la rune, ou -1 s'il n'est pas saisi.
        public int StockOf(int runeId)
        {
            int count;
            return Stock.TryGetValue(runeId, out count) ? count : -1;
        }

        // Une passe observee : decompte la rune (si son stock est connu) et apprend l'issue.
        public void Record(ForgePass pass)
        {
            if (pass.Rune != null && Stock.ContainsKey(pass.Rune.Id)) Stock[pass.Rune.Id] = Math.Max(0, Stock[pass.Rune.Id] - 1);
            if (pass.Case != null)
            {
                int[] counts;
                if (!Observed.TryGetValue(pass.Case, out counts)) Observed[pass.Case] = counts = new int[3];
                counts[(int)pass.Outcome]++;
            }
            Save();
        }
    }

    // ---------- Conseil ----------

    internal sealed class Advice
    {
        public ForgeLine Line;              // ligne a travailler (null pour une exo absente du tableau)
        public ForgeCatalog.Rune Rune;
        public int Cell = -1;               // case de la rune dans la ligne (0 simple, 1 Pa, 2 Ra)
        public Chances Chances;
        public double Weight;               // poids de la rune
        public bool Safe;                   // poids <= reliquat : un echec ne coute que du reliquat
        public string Title = "";           // « Pa Sa sur Sagesse »
        public string Reason = "";
        public string Status = "";          // « Jet presque parfait », « Objectif atteint »…
        public readonly List<string> Plan = new List<string>();
        public long PlanCost;               // kamas esperes pour finir le plan (runes sans prix non comptees)
        public int Stock = -1;              // stock connu de la rune conseillee (-1 : non saisi)
        public double PlanPasses;           // passes esperees pour finir le plan (somme de 1 / chance de reussite)
        public readonly List<string> Warnings = new List<string>();
    }

    internal static class ForgeAdvisor
    {
        // PA, PM, Portee, Invocation : lignes proposees en exo.
        public static readonly int[] ExoEffects = { 111, 128, 117, 182 };

        public static LineGoal GoalOf(ItemGoal goal, ForgeLine line)
        {
            LineGoal lineGoal;
            if (goal != null && line.Effect != null && goal.Lines.TryGetValue(line.Effect.Id, out lineGoal)) return lineGoal;
            return new LineGoal();
        }

        public static int TargetOf(LineGoal goal, ForgeLine line)
        {
            return goal.Target > 0 ? goal.Target : line.Max;
        }

        // Marge reglee pour la ligne telle quelle ; marge par defaut plafonnee au quart de la cible (pas de
        // tolerance sur un PA de 1 ou 2).
        public static int MarginOf(LineGoal goal, ForgeLine line, ForgeStore store)
        {
            if (goal.Margin >= 0) return goal.Margin;
            return Math.Min(store.DefaultMargin, TargetOf(goal, line) / 4);
        }

        public static Advice Advise(ForgePanel panel, ItemGoal goal, ForgeStore store, ForgeSession session = null)
        {
            Advice advice = new Advice();
            ForgeCatalog catalog = ForgeCatalog.Instance;
            double reliquat = panel.Reliquat ?? 0;
            if (!panel.Reliquat.HasValue) advice.Warnings.Add("Reliquat non lu : compté à 0.");
            // Lignes de l'objet absentes du tableau (barre de defilement) : non lues, donc ignorees par le conseil.
            if (session != null && session.Item != null)
            {
                int hidden = 0;
                foreach (int[] own in session.Item.Lines)
                {
                    if (!panel.Lines.Exists(delegate(ForgeLine l) { return l.Effect != null && l.Effect.Id == own[0]; })) hidden++;
                }
                if (hidden > 0) advice.Warnings.Add(hidden + " ligne(s) de l'objet hors vue : fais défiler le tableau pour qu'elles soient lues.");
            }

            List<ForgeLine> needs = new List<ForgeLine>();
            foreach (ForgeLine line in panel.Lines)
            {
                if (line.Effect == null) continue;
                LineGoal lineGoal = GoalOf(goal, line);
                if (lineGoal.Role != LineRole.Target) continue;
                if (line.Value < TargetOf(lineGoal, line) - MarginOf(lineGoal, line, store)) needs.Add(line);
            }

            if (needs.Count == 0)
            {
                ForgeLine exoLine = goal != null && goal.Exo > 0
                    ? panel.Lines.Find(delegate(ForgeLine l) { return l.Effect != null && l.Effect.Id == goal.Exo; }) : null;
                if (goal != null && goal.Exo > 0 && (exoLine == null || exoLine.Value <= 0))
                    return AdviseExo(advice, panel, goal, catalog, reliquat, store);
                advice.Status = goal != null && goal.Exo > 0 ? "Objectif atteint, exo comprise." : "Objectif atteint : jet presque parfait.";
                return advice;
            }

            // Candidats (ligne, rune). On evite qu'une rune depasse la cible quand une plus petite convient, et on
            // respecte les regles du jeu (voir Allowed).
            Candidate best = null;
            List<string> refused = new List<string>();
            foreach (ForgeLine line in needs)
            {
                LineGoal lineGoal = GoalOf(goal, line);
                int target = TargetOf(lineGoal, line);
                if (session != null && session.Blocked.Contains(line.Effect.Id))
                {
                    refused.Add(line.Effect.Name + " (refusée par le jeu)");
                    continue;
                }
                if (line.Value < 0) continue;   // jamais de rune sur une ligne negative
                List<ForgeCatalog.Rune> runes = RunesOf(catalog, line.Effect.Id);
                for (int i = 0; i < runes.Count; i++)
                {
                    ForgeCatalog.Rune rune = runes[i];
                    if (line.Value + rune.Bonus > target && i > 0) continue;
                    if (store.StockOf(rune.Id) == 0) continue;   // plus de cette rune
                    string why = Allowed(panel, line, rune.Bonus);
                    if (why != null) { if (!refused.Contains(line.Effect.Name + " (" + why + ")")) refused.Add(line.Effect.Name + " (" + why + ")"); continue; }
                    Candidate c = new Candidate();
                    c.Line = line;
                    c.Rune = rune;
                    c.Cell = i;
                    c.Weight = rune.Bonus * line.Effect.Weight;
                    c.Chances = ForgeModel.Learned(line.Value, rune.Bonus, line.Max, store, session);
                    c.Safe = c.Weight <= reliquat + 1e-9;
                    c.Missing = (target - line.Value) * line.Effect.Weight;
                    // Rune sure d'abord (le plus de poids gagne par passe) ; sinon la plus legere (le moins de risque).
                    c.Score = c.Safe ? 1e6 + c.Weight * c.Chances.Success + c.Missing * 1e-3 : -c.Weight + c.Missing * 1e-3;
                    if (best == null || c.Score > best.Score) best = c;
                }
            }
            if (best == null)
            {
                advice.Status = refused.Count > 0 ? "Aucune rune possible : " + string.Join(", ", refused.ToArray()) + "."
                    : "Aucune rune disponible pour les lignes à monter (stock épuisé ?).";
                return advice;
            }
            if (refused.Count > 0) advice.Warnings.Add("Écartées : " + string.Join(", ", refused.ToArray()) + ".");
            // Aucune rune sure : avant de prendre le risque, monter une ligne sacrifiable restee a 0 (un echec aura de
            // quoi puiser ailleurs que dans les lignes visees), si sa rune n'est pas plus lourde que celle du risque.
            if (!best.Safe)
            {
                Candidate tampon = Tampon(panel, goal, store, session, catalog, reliquat, best.Weight);
                if (tampon != null)
                {
                    Fill(advice, tampon, reliquat, store);
                    advice.Reason = "Tampon : on monte d'abord « " + tampon.Line.Effect.Name + " » (sacrifiable, à 0) avant une rune risquée. "
                        + advice.Reason;
                    advice.Status = needs.Count + " ligne(s) à monter.";
                    MakePlan(advice, panel, goal, store, catalog);
                    return advice;
                }
            }
            // Prix connus : sur la ligne choisie, la rune la moins chere par point de poids gagne (parmi les sures si la
            // rune choisie est sure, sans depasser la cible quand une plus petite convient).
            Candidate cheaper = Cheaper(panel, best, goal, store, session, catalog, reliquat);
            bool byCost = cheaper != null && cheaper.Rune.Id != best.Rune.Id;
            if (cheaper != null) best = cheaper;
            Fill(advice, best, reliquat, store);
            if (byCost) advice.Reason = "Taille choisie au prix : la moins chère par point gagné. " + advice.Reason;
            advice.Status = needs.Count == 1 ? "Dernière ligne à monter." : needs.Count + " lignes à monter.";
            MakePlan(advice, panel, goal, store, catalog);
            return advice;
        }

        // Regles du jeu (guides de forgemagie, reprises d'Assistant Forge) : null si la rune peut passer, sinon la raison.
        // - « over + exo » de l'objet (poids au-dessus des maximums et poids des lignes exo) plafonne a 101 ;
        // - l'over d'une ligne ne depasse pas 101 de poids ;
        // - pas d'over tant qu'une exo est posee.
        public const double OverLimit = 101;

        public static string Allowed(ForgePanel panel, ForgeLine line, int bonus)
        {
            if (line.Effect == null || line.Effect.Weight <= 0) return null;
            int after = line.Value + bonus;
            if (line.Max <= 0 || after <= line.Max) return null;   // sous le maximum (ou ligne exo, voir AdviseExo)
            double lineOver = (after - line.Max) * line.Effect.Weight;
            if (lineOver > OverLimit + 1e-9) return "over de la ligne > 101";
            if (HasExo(panel, null)) return "over impossible avec une exo posée";
            double total = OverWeight(panel, line) + lineOver;
            if (total > OverLimit + 1e-9) return "over + exo de l'objet > 101";
            return null;
        }

        // Poids « over + exo » de l'objet, sans la ligne donnee.
        public static double OverWeight(ForgePanel panel, ForgeLine except)
        {
            double total = 0;
            foreach (ForgeLine l in panel.Lines)
            {
                if (l == except || l.Effect == null || l.Effect.Weight <= 0 || l.Value <= 0) continue;
                if (l.Max <= 0) total += l.Value * l.Effect.Weight;             // exo
                else if (l.Value > l.Max) total += (l.Value - l.Max) * l.Effect.Weight;   // over
            }
            return total;
        }

        private static bool HasExo(ForgePanel panel, ForgeLine except)
        {
            return panel.Lines.Exists(delegate(ForgeLine l) { return l != except && l.Effect != null && l.Max <= 0 && l.Value > 0; });
        }

        private static Candidate Cheaper(ForgePanel panel, Candidate best, ItemGoal goal, ForgeStore store, ForgeSession session,
            ForgeCatalog catalog, double reliquat)
        {
            ForgeLine line = best.Line;
            int target = TargetOf(GoalOf(goal, line), line);
            List<ForgeCatalog.Rune> runes = RunesOf(catalog, line.Effect.Id);
            Candidate cheapest = null;
            double bestCost = double.MaxValue;
            for (int i = 0; i < runes.Count; i++)
            {
                ForgeCatalog.Rune rune = runes[i];
                long price = store.Price(rune.Id);
                if (price <= 0) return null;   // un prix manque : pas de comparaison (la regle habituelle s'applique)
                if (line.Value + rune.Bonus > target && i > 0) continue;
                if (store.StockOf(rune.Id) == 0 || Allowed(panel, line, rune.Bonus) != null) continue;
                double weight = rune.Bonus * line.Effect.Weight;
                bool safe = weight <= reliquat + 1e-9;
                if (best.Safe && !safe) continue;
                Chances chances = ForgeModel.Learned(line.Value, rune.Bonus, line.Max, store, session);
                if (chances.Success <= 0) continue;
                double cost = price / (weight * chances.Success);
                if (cost < bestCost)
                {
                    bestCost = cost;
                    cheapest = new Candidate { Line = line, Rune = rune, Cell = i, Weight = weight, Chances = chances, Safe = safe };
                }
            }
            return cheapest;
        }

        private static Candidate Tampon(ForgePanel panel, ItemGoal goal, ForgeStore store, ForgeSession session,
            ForgeCatalog catalog, double reliquat, double riskWeight)
        {
            foreach (ForgeLine line in panel.Lines)
            {
                if (line.Effect == null || line.Value > 0 || GoalOf(goal, line).Role != LineRole.Sacrifice) continue;
                List<ForgeCatalog.Rune> runes = RunesOf(catalog, line.Effect.Id);
                if (runes.Count == 0 || store.StockOf(runes[0].Id) == 0) continue;
                double weight = runes[0].Bonus * line.Effect.Weight;
                if (weight > riskWeight) continue;
                return new Candidate
                {
                    Line = line, Rune = runes[0], Cell = 0, Weight = weight,
                    Chances = ForgeModel.Learned(line.Value, runes[0].Bonus, line.Max, store, session),
                    Safe = weight <= reliquat + 1e-9,
                };
            }
            return null;
        }

        private sealed class Candidate
        {
            public ForgeLine Line;
            public ForgeCatalog.Rune Rune;
            public int Cell;
            public double Weight, Missing, Score;
            public Chances Chances;
            public bool Safe;
        }

        // Runes d'un effet affichees dans les cases de la ligne, de la plus petite a la plus grosse (les runes
        // d'exo « Ga » ne sont pas dans les cases).
        public static List<ForgeCatalog.Rune> RunesOf(ForgeCatalog catalog, int effect)
        {
            List<ForgeCatalog.Rune> runes = catalog.RunesFor(effect);
            if (runes.Count > 3) runes = runes.GetRange(0, 3);
            return runes;
        }

        private static void Fill(Advice advice, Candidate c, double reliquat, ForgeStore store)
        {
            advice.Line = c.Line;
            advice.Rune = c.Rune;
            advice.Cell = c.Cell < c.Line.Cells.Length ? c.Cell : -1;
            advice.Chances = c.Chances;
            advice.Weight = c.Weight;
            advice.Safe = c.Safe;
            advice.Title = ShortName(c.Rune) + " sur " + c.Line.Effect.Name;
            string weight = Number(c.Weight);
            if (c.Safe)
            {
                advice.Reason = "Rune sûre : poids " + weight + " ≤ reliquat " + Number(reliquat)
                    + ", un échec ne coûte que du reliquat.";
            }
            else
            {
                advice.Reason = "Aucune rune sûre (reliquat " + Number(reliquat) + ") : la plus légère, poids " + weight
                    + ". Un échec peut faire perdre au moins " + Number(c.Weight - reliquat) + " de poids sur d'autres lignes.";
            }
            if (c.Line.Value + c.Rune.Bonus > c.Line.Max) advice.Warnings.Add("La rune ferait dépasser le maximum (over) : chances faibles.");
            long price = store.Price(c.Rune.Id);
            if (price > 0 && c.Chances.Success > 0)
                advice.Reason += " Coût espéré : " + Kamas((long)(price / c.Chances.Success)) + " par réussite.";
            advice.Stock = store.StockOf(c.Rune.Id);
            if (advice.Stock >= 0 && advice.Stock <= 3) advice.Warnings.Add("Plus que " + advice.Stock + " " + ShortName(c.Rune) + " en stock.");
        }

        private static Advice AdviseExo(Advice advice, ForgePanel panel, ItemGoal goal, ForgeCatalog catalog, double reliquat, ForgeStore store)
        {
            List<ForgeCatalog.Rune> runes = catalog.RunesFor(goal.Exo);
            ForgeCatalog.Effect effect;
            if (runes.Count == 0 || !catalog.Effects.TryGetValue(goal.Exo, out effect))
            {
                advice.Status = "Jet presque parfait. Pas de rune connue pour l'exo choisie.";
                return advice;
            }
            ForgeCatalog.Rune rune = runes[0];
            double exoWeight = rune.Bonus * effect.Weight;
            if (OverWeight(panel, null) + exoWeight > OverLimit + 1e-9)
            {
                advice.Status = "Jet presque parfait. Exo impossible : over présent (poids " + Number(OverWeight(panel, null))
                    + ") + exo (" + Number(exoWeight) + ") dépasseraient 101.";
                return advice;
            }
            advice.Rune = rune;
            advice.Chances = ForgeModel.Exo();
            advice.Stock = store.StockOf(rune.Id);
            advice.Weight = rune.Bonus * effect.Weight;
            advice.Safe = advice.Weight <= reliquat + 1e-9;
            advice.Title = ShortName(rune) + " (exo " + effect.Name + ")";
            advice.Status = "Jet presque parfait : tentative d'exo.";
            advice.Reason = "Seul un succès critique donne l'exo (" + Chances.Percent(advice.Chances.Critical) + " environ). "
                + (advice.Safe ? "Reliquat suffisant (" + Number(reliquat) + " ≥ " + Number(advice.Weight) + ") : un échec ne coûte que du reliquat."
                    : "Reliquat " + Number(reliquat) + " < poids " + Number(advice.Weight)
                        + " : un échec fera perdre des points. Mieux vaut d'abord remonter le reliquat (lignes sacrifiables).");
            // La rune d'exo n'est pas dans les cases du tableau : elle se pose depuis l'inventaire.
            advice.Warnings.Add("La rune d'exo se prend dans l'inventaire (elle n'est pas dans les cases du tableau).");
            return advice;
        }

        // Suite de runes pour finir le jet en supposant que chaque rune reussit (simulation).
        private static void MakePlan(Advice advice, ForgePanel panel, ItemGoal goal, ForgeStore store, ForgeCatalog catalog)
        {
            Dictionary<ForgeLine, int> values = new Dictionary<ForgeLine, int>();
            foreach (ForgeLine line in panel.Lines) values[line] = line.Value;
            double cost = 0, passes = 0;
            for (int step = 0; step < 40; step++)
            {
                ForgeLine bestLine = null;
                ForgeCatalog.Rune bestRune = null;
                double bestGain = -1;
                foreach (ForgeLine line in panel.Lines)
                {
                    if (line.Effect == null) continue;
                    LineGoal lineGoal = GoalOf(goal, line);
                    if (lineGoal.Role != LineRole.Target) continue;
                    int target = TargetOf(lineGoal, line);
                    if (values[line] >= target - MarginOf(lineGoal, line, store)) continue;
                    List<ForgeCatalog.Rune> runes = RunesOf(catalog, line.Effect.Id);
                    for (int i = runes.Count - 1; i >= 0; i--)
                    {
                        if (values[line] + runes[i].Bonus > target && i > 0) continue;
                        double gain = runes[i].Bonus * line.Effect.Weight;
                        if (gain > bestGain) { bestGain = gain; bestLine = line; bestRune = runes[i]; }
                        break;
                    }
                }
                if (bestLine == null) break;
                values[bestLine] += bestRune.Bonus;
                advice.Plan.Add(ShortName(bestRune));
                Chances chances = ForgeModel.For(values[bestLine] - bestRune.Bonus, bestRune.Bonus, bestLine.Max);
                if (chances.Success > 0) passes += 1 / chances.Success;
                long price = store.Price(bestRune.Id);
                if (price > 0 && chances.Success > 0) cost += price / chances.Success;
            }
            advice.PlanCost = (long)cost;
            advice.PlanPasses = passes;
        }

        // « Rune Pa Sa » -> « Pa Sa ».
        public static string ShortName(ForgeCatalog.Rune rune)
        {
            return rune.Name.StartsWith("Rune ") ? rune.Name.Substring(5) : rune.Name;
        }

        public static string Number(double value)
        {
            return Math.Round(value, 2).ToString("0.##", CultureInfo.GetCultureInfo("fr-FR"));
        }

        public static string Kamas(long value)
        {
            return value.ToString("#,0", CultureInfo.GetCultureInfo("fr-FR")).Replace(' ', ' ') + " k";
        }
    }

    // ---------- Suivi d'une session ----------

    internal enum Outcome { Critical, Neutral, Failure }

    internal sealed class ForgePass
    {
        public DateTime At;
        public ForgeCatalog.Effect Effect;   // ligne de la rune (null si inconnue)
        public ForgeCatalog.Rune Rune;       // rune reconnue a son bonus, ou rune conseillee (estimee) sur un echec
        public bool Estimated;
        public Outcome Outcome;
        public string Case;                  // case du modele avant la passe (apprentissage), null si inconnue
        public double? ReliquatBefore, ReliquatAfter;
        public string Detail = "";
    }

    // Une session = un exemplaire d'objet dans l'atelier. Les passes sont deduites des changements du tableau entre
    // deux lectures concordantes (une lecture douteuse ne remplace jamais l'etat connu).
    internal sealed class ForgeSession
    {
        public ForgeCatalog.Item Item;
        public string ItemLabel = "";
        public ForgePanel Panel;             // dernier etat confirme
        public readonly List<ForgePass> Passes = new List<ForgePass>();
        public Advice LastAdvice;
        // Lignes refusees par le jeu (« ne peut pas être davantage améliorée ») : levees des qu'une ligne baisse.
        public readonly HashSet<int> Blocked = new HashSet<int>();
        private ForgePanel pending;          // etat lu une fois, en attente de confirmation

        public int Count(Outcome outcome)
        {
            return Passes.FindAll(delegate(ForgePass p) { return p.Outcome == outcome; }).Count;
        }

        public long Spent(ForgeStore store)
        {
            long total = 0;
            foreach (ForgePass pass in Passes) if (pass.Rune != null) total += store.Price(pass.Rune.Id);
            return total;
        }

        // Signature d'un etat : valeurs des lignes et reliquat.
        public static string Signature(ForgePanel panel)
        {
            StringBuilder s = new StringBuilder();
            foreach (ForgeLine line in panel.Lines) s.Append(line.Effect != null ? line.Effect.Id : 0).Append(':').Append(line.Value).Append(';');
            s.Append('r').Append(panel.Reliquat.HasValue ? panel.Reliquat.Value.ToString(CultureInfo.InvariantCulture) : "?");
            return s.ToString();
        }

        // Nouvel etat lu sur une image deja stable (ForgeWatcher attend la fin de l'animation) : retenu tout de suite.
        public ForgePass Commit(ForgePanel panel)
        {
            if (Panel == null || Signature(panel) == Signature(Panel)) { Panel = panel; return null; }
            ForgePanel before = Panel;
            Panel = panel;
            pending = null;
            ForgePass pass = Compare(before, panel);
            if (pass != null)
            {
                Passes.Add(pass);
                if (pass.Detail.Contains(" -") || pass.Detail.StartsWith("-")) Blocked.Clear();   // du poids s'est libere
            }
            return pass;
        }

        // Nouvel etat lu (essais sur captures). Renvoie la passe deduite (ou null). Un etat n'est retenu qu'une fois
        // lu deux fois de suite.
        public ForgePass Update(ForgePanel panel)
        {
            if (Panel == null)
            {
                if (pending != null && Signature(pending) == Signature(panel)) { Panel = panel; pending = null; }
                else pending = panel;
                return null;
            }
            if (Signature(panel) == Signature(Panel)) { pending = null; Panel = panel; return null; }
            if (pending == null || Signature(pending) != Signature(panel)) { pending = panel; return null; }
            ForgePanel before = Panel;
            Panel = panel;
            pending = null;
            ForgePass pass = Compare(before, panel);
            if (pass != null) Passes.Add(pass);
            return pass;
        }

        private ForgePass Compare(ForgePanel before, ForgePanel after)
        {
            List<string> gains = new List<string>(), losses = new List<string>();
            ForgeLine gained = null;
            int gain = 0;
            foreach (ForgeLine line in after.Lines)
            {
                if (line.Effect == null) continue;
                ForgeLine old = before.Lines.Find(delegate(ForgeLine l) { return l.Effect != null && l.Effect.Id == line.Effect.Id; });
                int previous = old != null ? old.Value : 0;
                int delta = line.Value - previous;
                if (delta > 0) { gains.Add("+" + delta + " " + line.Effect.Name); gained = line; gain = delta; }
                else if (delta < 0) losses.Add(delta + " " + line.Effect.Name);
            }
            if (gains.Count == 0 && losses.Count == 0 && before.Reliquat == after.Reliquat) return null;
            ForgePass pass = new ForgePass { At = DateTime.Now, ReliquatBefore = before.Reliquat, ReliquatAfter = after.Reliquat };
            pass.Detail = string.Join(", ", gains.ToArray()) + (losses.Count > 0 ? (gains.Count > 0 ? " ; " : "") + string.Join(", ", losses.ToArray()) : "");
            if (gains.Count == 1)
            {
                pass.Effect = gained.Effect;
                pass.Outcome = losses.Count == 0 ? Outcome.Critical : Outcome.Neutral;
                pass.Rune = ForgeCatalog.Instance.RunesFor(gained.Effect.Id).Find(delegate(ForgeCatalog.Rune r) { return r.Bonus == gain; });
                if (pass.Rune == null) { pass.Rune = LastAdvice != null ? LastAdvice.Rune : null; pass.Estimated = true; }
                ForgeLine old = before.Lines.Find(delegate(ForgeLine l) { return l.Effect != null && l.Effect.Id == gained.Effect.Id; });
                if (pass.Rune != null) pass.Case = ForgeModel.Case(old != null ? old.Value : 0, pass.Rune.Bonus, gained.Max);
            }
            else
            {
                pass.Outcome = Outcome.Failure;
                pass.Rune = LastAdvice != null ? LastAdvice.Rune : null;
                pass.Effect = LastAdvice != null && LastAdvice.Line != null ? LastAdvice.Line.Effect : null;
                pass.Estimated = true;
                if (gains.Count == 0 && LastAdvice != null && LastAdvice.Line != null && LastAdvice.Rune != null)
                    pass.Case = ForgeModel.Case(LastAdvice.Line.Value, LastAdvice.Rune.Bonus, LastAdvice.Line.Max);
                if (gains.Count > 1) pass.Detail += " (plusieurs runes entre deux lectures)";
            }
            return pass;
        }
    }
}
