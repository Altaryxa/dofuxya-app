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
            if (max <= 0) return NoMax;
            if (value >= max || value + bonus > max) return Over;
            double f = Math.Max(0, value) / (double)max;
            return f < 0.8 ? Below80 : f < 0.95 ? From80To95 : From95;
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

        public static Advice Advise(ForgePanel panel, ItemGoal goal, ForgeStore store)
        {
            Advice advice = new Advice();
            ForgeCatalog catalog = ForgeCatalog.Instance;
            double reliquat = panel.Reliquat ?? 0;
            if (!panel.Reliquat.HasValue) advice.Warnings.Add("Reliquat non lu : compté à 0.");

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

            // Candidats (ligne, rune). On evite qu'une rune depasse la cible quand une plus petite convient.
            Candidate best = null;
            foreach (ForgeLine line in needs)
            {
                LineGoal lineGoal = GoalOf(goal, line);
                int target = TargetOf(lineGoal, line);
                List<ForgeCatalog.Rune> runes = RunesOf(catalog, line.Effect.Id);
                for (int i = 0; i < runes.Count; i++)
                {
                    ForgeCatalog.Rune rune = runes[i];
                    if (line.Value + rune.Bonus > target && i > 0) continue;
                    Candidate c = new Candidate();
                    c.Line = line;
                    c.Rune = rune;
                    c.Cell = i;
                    c.Weight = rune.Bonus * line.Effect.Weight;
                    c.Chances = ForgeModel.For(line.Value, rune.Bonus, line.Max);
                    c.Safe = c.Weight <= reliquat + 1e-9;
                    c.Missing = (target - line.Value) * line.Effect.Weight;
                    // Rune sure d'abord (le plus de poids gagne par passe) ; sinon la plus legere (le moins de risque).
                    c.Score = c.Safe ? 1e6 + c.Weight * c.Chances.Success + c.Missing * 1e-3 : -c.Weight + c.Missing * 1e-3;
                    if (best == null || c.Score > best.Score) best = c;
                }
            }
            if (best == null)
            {
                advice.Status = "Aucune rune connue pour les lignes à monter.";
                return advice;
            }
            Fill(advice, best, reliquat, store);
            advice.Status = needs.Count == 1 ? "Dernière ligne à monter." : needs.Count + " lignes à monter.";
            MakePlan(advice, panel, goal, store, catalog);
            return advice;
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
            advice.Rune = rune;
            advice.Chances = ForgeModel.Exo();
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
            double cost = 0;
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
                long price = store.Price(bestRune.Id);
                if (price > 0 && chances.Success > 0) cost += price / chances.Success;
            }
            advice.PlanCost = (long)cost;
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

        // Nouvel etat lu. Renvoie la passe deduite (ou null). Un etat n'est retenu qu'une fois lu deux fois de suite.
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
            }
            else
            {
                pass.Outcome = Outcome.Failure;
                pass.Rune = LastAdvice != null ? LastAdvice.Rune : null;
                pass.Effect = LastAdvice != null && LastAdvice.Line != null ? LastAdvice.Line.Effect : null;
                pass.Estimated = true;
                if (gains.Count > 1) pass.Detail += " (plusieurs runes entre deux lectures)";
            }
            return pass;
        }
    }
}
