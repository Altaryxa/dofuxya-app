using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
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
        // Formule « theorique » des guides de forgemagie (reprise d'Assistant Forge, strategie optimisee) : difficulte S
        //   S = 5 + 4 x poids de la rune x max(0, valeur / bonus - 14) + 60 x qualite^12
        //       + 65 + 4 x poids au-dessus du max (over), ou + 45 si la ligne atteint 80 % de sa fourchette
        //       - 20 x max(0, 1,1 - qualite) sous le niveau 170, - 15 sous le niveau 100
        // qualite = remplissage pondere des autres lignes de l'objet (1 si une exo PA ou PM est posee).
        // Puis SC = max(2, (100 - S) / 2), SN autour de 50 %, EC le reste. Une petite rune sur une ligne haute
        // (valeur > 14 x bonus) est donc tres penalisee : Cha (+1) sur 58 de Chance echoue presque toujours.
        public const double Limit = 101;
        private const double Eps = 1e-9;

        private static int ValueOf(ForgeLine line, Func<ForgeLine, int> valueOf)
        {
            return valueOf != null ? valueOf(line) : line.Value;
        }

        private static double W(ForgeLine line)
        {
            return line.Effect != null ? line.Effect.Weight : 0;
        }

        // Poids « over + exo » de l'objet (sauf la ligne donnee ; valeur remplacee par `changed` pour la ligne `line`).
        public static double Charge(IList<ForgeLine> lines, Func<ForgeLine, int> valueOf, ForgeLine except)
        {
            double total = 0;
            foreach (ForgeLine l in lines)
            {
                double w = W(l);
                int v = ValueOf(l, valueOf);
                if (l == except || w <= 0 || v <= 0) continue;
                if (l.Max <= 0) total += v * w;
                else if (v > l.Max) total += (v - l.Max) * w;
            }
            return total;
        }

        // Regle du jeu qui interdit la rune, ou null : plafond de la ligne (max(maximum, 101 / poids d'un point)) et
        // plafond « over + exo » de l'objet (101 ; en over, poids entier de la ligne + over et exo du reste).
        public static string Forbidden(IList<ForgeLine> lines, ForgeLine line, int bonus, Func<ForgeLine, int> valueOf = null)
        {
            double w = W(line);
            if (w <= 0 || line.Max <= 0) return null;
            int o = ValueOf(line, valueOf), after = o + bonus;
            int cap = Math.Max(line.Max, (int)Math.Floor(Limit / w + Eps));
            if (after > cap) return "plafond de la ligne : " + cap;
            Func<ForgeLine, int> changed = delegate(ForgeLine l) { return l == line ? after : ValueOf(l, valueOf); };
            if (Charge(lines, changed, null) > Limit + Eps) return "over + exo de l'objet > 101";
            if (after > line.Max && after * w + Charge(lines, valueOf, line) > Limit + Eps) return "over + exo de l'objet > 101";
            return null;
        }

        public static double Difficulty(IList<ForgeLine> lines, ForgeLine line, int bonus, int level, Func<ForgeLine, int> valueOf, out bool over)
        {
            double w = W(line);
            int o = ValueOf(line, valueOf), d = Math.Max(1, bonus);
            int mx = line.Max, mn = line.Max > 0 ? Math.Min(line.Min, line.Max) : 0;
            double num = 0, den = 0;
            bool exoPa = false;
            foreach (ForgeLine l in lines)
            {
                double lw = W(l);
                int v = ValueOf(l, valueOf);
                if (l.Max <= 0) { if (l.Effect != null && (l.Effect.Id == 111 || l.Effect.Id == 128) && v > 0) exoPa = true; continue; }
                if (l == line || lw <= 0) continue;
                num += lw * Math.Min(Math.Max(0, v), l.Max);
                den += lw * l.Max;
            }
            double quality = exoPa ? 1 : den > 0 ? num / den : 0;
            over = o + d > mx;
            bool fixedLine = mx == mn;
            double position = fixedLine || mx <= mn ? 1 : (o + d - mn) / (double)(mx - mn);
            double S = 5 + 4 * w * d * Math.Max(0, o / (double)d - 14) + 60 * Math.Pow(quality, 12);
            if (over) S += 65 + 4 * Math.Max(0, (o + d - mx) * w);
            else if (!fixedLine && position >= 0.8 - Eps) S += 45;
            if (level < 170) S -= 20 * Math.Max(0, 1.1 - quality);
            if (level < 100) S -= 15;
            return S;
        }

        public static Chances FromDifficulty(double S, bool over)
        {
            double sc = Math.Max(2, (100 - S) / 2), sn;
            if (over) sn = Math.Max(5, 40 - 0.375 * (S - 100));
            else sn = S <= 100 ? Math.Min(50, 100 - sc) : 50 - 0.375 * (S - 100);
            sn = Math.Min(Math.Max(sn, 0), 100 - sc);
            return new Chances { Critical = sc / 100, Neutral = sn / 100, Failure = (100 - sc - sn) / 100 };
        }

        public static Chances Theoretical(IList<ForgeLine> lines, ForgeLine line, int bonus, int level, Func<ForgeLine, int> valueOf = null)
        {
            bool over;
            double S = Difficulty(lines, line, bonus, level, valueOf, out over);
            return FromDifficulty(S, over);
        }

        // Tranche de difficulte (apprentissage des chances par tes passes).
        public static string Key(IList<ForgeLine> lines, ForgeLine line, int bonus, int level, Func<ForgeLine, int> valueOf = null)
        {
            bool over;
            double S = Difficulty(lines, line, bonus, level, valueOf, out over);
            return KeyOf(S, over);
        }

        public static readonly string[] Bins = { "S<25", "S25-50", "S50-75", "S75-100", "S100-150", "S150+" };

        public static string KeyOf(double S, bool over)
        {
            string bin = S < 25 ? Bins[0] : S < 50 ? Bins[1] : S < 75 ? Bins[2] : S < 100 ? Bins[3] : S < 150 ? Bins[4] : Bins[5];
            return (over ? "over " : "") + bin;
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

        // ---------- Modele habituel (forge/modele_rune.py, forge/chances_lignes.py) ----------

        // Cases par position de la ligne par rapport a son maximum (v129 : 18 155 passes de 49 sessions).
        private static readonly Chances Below80 = new Chances { Critical = 0.385, Neutral = 0.493, Failure = 0.122 };
        private static readonly Chances From80To95 = new Chances { Critical = 0.223, Neutral = 0.553, Failure = 0.224 };
        private static readonly Chances From95 = new Chances { Critical = 0.027, Neutral = 0.250, Failure = 0.723 };
        private static readonly Chances OverMax = new Chances { Critical = 0.040, Neutral = 0.223, Failure = 0.737 };

        public static Chances Position(int value, int bonus, int max)
        {
            if (value >= max || value + bonus > max) return OverMax;
            double f = Math.Max(0, value) / (double)max;
            return f < 0.8 ? Below80 : f < 0.95 ? From80To95 : From95;
        }

        // Sans maximum connu : ancien modele valeur / bonus (malus a 20 fois le bonus, facteur de poids de la rune).
        public static Chances Legacy(int value, int bonus, double runeWeight)
        {
            if (bonus <= 0) return new Chances { Critical = 0.35, Neutral = 0.52, Failure = 0.13 };
            double ratio = Math.Max(0, value) / (double)bonus;
            double factor = runeWeight < 6 ? 1.0 : runeWeight < 16 ? 0.90 : 0.55;
            double success, crit;
            if (ratio < 20) { success = 0.87 * factor; crit = 0.35 * factor; }
            else { success = ratio < 25 ? 0.58 : 0.85; crit = 0.05; }
            return new Chances { Critical = crit, Neutral = Math.Max(0, success - crit), Failure = 1 - success };
        }

        public const double Prior = 8.0;          // chances_lignes.PRIOR

        // Chances d'une passe de la rune de bonus `bonus` sur la ligne `line` a la valeur `value` : modele par position,
        // corrige par les passes de l'OBJET EN COURS (tables ligne x rune x tranche de 5 %, PRIOR passes du modele),
        // puis par le decalage appris de l'objet (critiques / echecs).
        public static Chances LineChances(ForgeSession session, ForgeLine line, int bonus, int value)
        {
            if (line.Max <= 0 || bonus <= 0 || line.Effect == null)
            {
                Chances legacy = Legacy(value, bonus, bonus * (line.Effect != null ? line.Effect.Weight : 0));
                return LearnedRune(line, bonus, value, legacy);
            }
            Chances b = Position(value, bonus, line.Max);
            if (session == null) return b;
            return session.Shift(session.Raw(line, bonus, value, b));
        }

        // apprentissage.chance : taux de reussite appris de la rune (au moins 15 passes lues), melange a la valeur de depart
        // comptee comme 10 passes, borne entre 5 et 98 % ; la part de critiques suit la valeur de depart.
        private static Chances LearnedRune(ForgeLine line, int bonus, int value, Chances d)
        {
            ForgeStore store = Observations;
            if (store == null || line.Effect == null) return d;
            ForgeCatalog.Rune rune = ForgeCatalog.Instance.RunesFor(line.Effect.Id).Find(r => r.Bonus == bonus);
            int[] l = null;
            if (rune != null) lock (store) store.RuneLearn.TryGetValue(rune.Id, out l);
            if (l == null) return d;
            int o = value >= 20 * bonus ? 3 : 0;
            if (l[o] < 15) return d;
            double p = Math.Min(0.98, Math.Max(0.05, (l[o + 1] + 10 * d.Success) / (l[o] + 10.0)));
            double crit = d.Success > 0 ? d.Critical / d.Success * p : 0;
            return new Chances { Critical = crit, Neutral = p - crit, Failure = 1 - p };
        }

        // Compatibilite (fenetre) : chances d'une rune sur sa ligne.
        public static Chances Learned(IList<ForgeLine> lines, ForgeLine line, int bonus, ForgeStore store, ForgeSession session, Func<ForgeLine, int> valueOf = null)
        {
            return LineChances(session, line, bonus, valueOf != null ? valueOf(line) : line.Value);
        }

        // Remplissage de l'objet (poids actuel / poids maximum des lignes a max connu) et chances d'une passe de jet a ce
        // remplissage (conseil.chances_passe : 1 306 passes observees).
        public static double Fill(ForgePanel panel)
        {
            double actuel = 0, maxi = 0;
            foreach (ForgeLine l in panel.Lines)
            {
                if (l.Effect == null || l.Effect.Weight <= 0 || l.Max <= 0 || l.Value < 0) continue;
                actuel += l.Effect.Weight * l.Value;
                maxi += l.Effect.Weight * l.Max;
            }
            return maxi > 0 ? actuel / maxi : -1;
        }

        // Tranches par defaut (TRANCHES_DEFAUT) : remplissage maximum, critique, succes, echec.
        public static readonly double[][] FillSlices =
        {
            new[] { 0.65, 0.34, 0.54, 0.12 }, new[] { 0.80, 0.23, 0.47, 0.30 }, new[] { 0.90, 0.29, 0.46, 0.25 }, new[] { 9.99, 0.12, 0.29, 0.59 },
        };
        public const double ObservationPrior = 30;   // les valeurs par defaut comptent comme 30 passes par tranche
        public static ForgeStore Observations;       // passes observees (onglet Observation), donnees par l'assistant

        public static int FillSlice(double fill)
        {
            for (int i = 0; i < FillSlices.Length; i++) if (fill < FillSlices[i][0]) return i;
            return FillSlices.Length - 1;
        }

        public static Chances DefaultSlice(int i) { return new Chances { Critical = FillSlices[i][1], Neutral = FillSlices[i][2], Failure = FillSlices[i][3] }; }

        // Chances d'une passe a la tranche i, affinees par TES passes (melange pondere).
        public static Chances Slice(int i)
        {
            Chances d = DefaultSlice(i);
            int[] c = null;
            ForgeStore store = Observations;
            if (store != null) lock (store) store.ObservedFill.TryGetValue(i, out c);
            if (c == null) return d;
            double n = c[0] + c[1] + c[2], tot = n + ObservationPrior;
            if (n <= 0) return d;
            return new Chances { Critical = (c[0] + ObservationPrior * d.Critical) / tot, Neutral = (c[1] + ObservationPrior * d.Neutral) / tot, Failure = (c[2] + ObservationPrior * d.Failure) / tot };
        }

        public static Chances? PassChances(ForgePanel panel)
        {
            double r = Fill(panel);
            if (r < 0) return null;
            return Slice(FillSlice(r));
        }

        // Exo (PA, PM, PO… absents de l'objet) : seul un succes critique compte ; Ankama annonce au moins 1 %.
        public static Chances Exo()
        {
            return new Chances { Critical = 0.04, Neutral = 0.223, Failure = 0.737 };
        }
    }

    // ---------- Objectifs et reglages (forgemagie.json) ----------

    internal enum LineRole { Target, Sacrifice, Ignore }

    internal sealed class LineGoal
    {
        [JsonPropertyName("cible")] public int Target { get; set; }        // 0 = maximum de la ligne
        [JsonPropertyName("marge")] public int Margin { get; set; } = -1;  // -1 = marge par defaut
        [JsonPropertyName("role")] public LineRole Role { get; set; }
        [JsonPropertyName("over")] public int Over { get; set; }           // points d'over voulus au-dessus du maximum
        [JsonPropertyName("tampon")] public int Tampon { get; set; } = -1; // valeur minimale d'une ligne sacrifiable (-1 : defaut)
        [JsonPropertyName("priorite")] public int Priority { get; set; }   // 1 = travaillee en premier ; 0 = apres
        [JsonPropertyName("maximum")] public int Maximum { get; set; }     // limite facultative (strategie optimisee)

        public LineGoal Copy() { return (LineGoal)MemberwiseClone(); }
    }

    internal sealed class ItemGoal
    {
        [JsonPropertyName("lignes")] public Dictionary<int, LineGoal> Lines { get; set; } = new Dictionary<int, LineGoal>();
        [JsonPropertyName("exo")] public int Exo { get; set; }             // ancien reglage (une seule exo), repris dans ExoList
        [JsonPropertyName("exos")] public List<int> ExoList { get; set; } = new List<int>();
        [JsonPropertyName("exo_cibles")] public Dictionary<int, int> ExoTargets { get; set; } = new Dictionary<int, int>();
        [JsonPropertyName("chances_exo")] public Dictionary<int, double> ExoChances { get; set; } = new Dictionary<int, double>();
    }

    internal sealed class ForgeStore
    {
        [JsonPropertyName("marge")] public int DefaultMargin { get; set; } = 1;
        // Reglages de l'objectif (objectif.py) communs a tous les objets.
        [JsonPropertyName("tolerance")] public int Tolerance { get; set; } = 15;           // % du poids de l'objet risque
        [JsonPropertyName("reserve_exo")] public int ReserveExo { get; set; }              // tentatives d'exo sures gardees
        [JsonPropertyName("chance_exo")] public double ChanceExo { get; set; } = 0.01;     // ton estimation par tentative
        [JsonPropertyName("un_seul_exo")] public bool SingleExo { get; set; } = true;      // plusieurs exos = alternatives
        [JsonPropertyName("vides_d_abord")] public bool EmptyFirst { get; set; }           // lignes sacrifiables a 0 d'abord
        [JsonPropertyName("strategie")] public string Strategy { get; set; } = "optimisee"; // optimisee | conseil
        [JsonPropertyName("economie")] public bool Economy { get; set; }                   // a chance egale, moins chere par point
        [JsonPropertyName("remise_base_forcee")] public bool ForceBaseRestore { get; set; }
        // Memoire de tes reglages par ligne (priorite, marge, source, tampon), reappliquee sur chaque nouvel objet.
        [JsonPropertyName("profil")] public Dictionary<int, LineGoal> Profile { get; set; } = new Dictionary<int, LineGoal>();
        // Onglet Observation (observation.py) : issues par tranche de remplissage de l'objet [SC, SN, EC] ; lignes qui ont
        // perdu des points (puits) et poids perdu ; runes passees : [SC, SN, EC, conseillee, passes].
        [JsonPropertyName("observation")] public Dictionary<int, int[]> ObservedFill { get; set; } = new Dictionary<int, int[]>();
        [JsonPropertyName("puits")] public Dictionary<int, int> LossLines { get; set; } = new Dictionary<int, int>();
        [JsonPropertyName("poids_perdu")] public double LossWeight { get; set; }
        [JsonPropertyName("runes_passees")] public Dictionary<int, int[]> RuneStats { get; set; } = new Dictionary<int, int[]>();
        // apprentissage.py : par rune, [passes, reussites, critiques] hors malus puis en malus (valeur >= 20 x bonus) ; seules
        // les passes dont la rune est lue exactement et coherentes comptent ; sert aux lignes sans maximum connu.
        [JsonPropertyName("chances_apprises")] public Dictionary<int, int[]> RuneLearn { get; set; } = new Dictionary<int, int[]>();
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
            if (!Items.TryGetValue(itemId, out goal))
            {
                Items[itemId] = goal = new ItemGoal();
                // Nouvel objet : tes reglages habituels par ligne (priorite, marge, source, tampon), sans cible ni over.
                foreach (KeyValuePair<int, LineGoal> entry in Profile)
                    goal.Lines[entry.Key] = new LineGoal { Priority = entry.Value.Priority, Margin = entry.Value.Margin, Role = entry.Value.Role, Tampon = entry.Value.Tampon };
            }
            if (goal.Exo > 0 && !goal.ExoList.Contains(goal.Exo)) goal.ExoList.Add(goal.Exo);
            goal.Exo = 0;
            return goal;
        }

        // Reglage d'une ligne modifie : retenu pour cet objet et dans ta memoire de reglages (profil).
        public void SetLine(ItemGoal goal, int effect, LineGoal line)
        {
            goal.Lines[effect] = line;
            Profile[effect] = new LineGoal { Priority = line.Priority, Margin = line.Margin, Role = line.Role, Tampon = line.Tampon };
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

        // Une passe observee : decompte la rune (si son stock est connu), apprend l'issue (tranche de remplissage, rune, puits)
        // et l'ecrit au registre (forgemagie-registre.jsonl : une ligne par rune, avec son degre de certitude).
        public void Record(ForgePass pass, string item)
        {
            if (pass.Rune != null && Stock.ContainsKey(pass.Rune.Id)) Stock[pass.Rune.Id] = Math.Max(0, Stock[pass.Rune.Id] - 1);
            if (pass.Case != null)
            {
                int[] counts;
                if (!Observed.TryGetValue(pass.Case, out counts)) Observed[pass.Case] = counts = new int[3];
                counts[(int)pass.Outcome]++;
            }
            if (pass.Coherent && !pass.Estimated && pass.Rune != null && pass.ValueBefore != int.MinValue && !pass.Detail.Contains("icône"))
            {
                int[] l;
                if (!RuneLearn.TryGetValue(pass.Rune.Id, out l)) RuneLearn[pass.Rune.Id] = l = new int[6];
                int o = pass.ValueBefore >= 20 * pass.Rune.Bonus ? 3 : 0;
                l[o]++;
                if (pass.Outcome != Outcome.Failure) l[o + 1]++;
                if (pass.Outcome == Outcome.Critical) l[o + 2]++;
            }
            if (pass.FillBefore >= 0 && pass.Coherent)
            {
                int t = ForgeModel.FillSlice(pass.FillBefore);
                int[] counts;
                if (!ObservedFill.TryGetValue(t, out counts)) ObservedFill[t] = counts = new int[3];
                counts[(int)pass.Outcome]++;
            }
            foreach (KeyValuePair<int, int> loss in pass.Losses)
            {
                int n;
                LossLines.TryGetValue(loss.Key, out n);
                LossLines[loss.Key] = n + 1;
            }
            LossWeight += pass.LossWeight;
            if (pass.Rune != null)
            {
                int[] r;
                if (!RuneStats.TryGetValue(pass.Rune.Id, out r)) RuneStats[pass.Rune.Id] = r = new int[5];
                r[(int)pass.Outcome]++;
                if (pass.Advised != null && pass.Advised.Id == pass.Rune.Id) r[3]++;
                r[4]++;
            }
            Save();
            string certitude = pass.Rune == null ? "inconnue" : !pass.Estimated ? (pass.Detail.Contains("icône") ? "icone" : "lue") : "conseillee";
            Dictionary<string, object> row = new Dictionary<string, object>
            {
                { "heure", pass.At.ToString("yyyy-MM-dd HH:mm:ss") }, { "objet", item }, { "rune", pass.Rune != null ? pass.Rune.Name : null },
                { "certitude", certitude }, { "issue", pass.Outcome == Outcome.Critical ? "SC" : pass.Outcome == Outcome.Neutral ? "SN" : "EC" },
                { "conseillee", pass.Advised != null ? pass.Advised.Name : null }, { "reliquat_avant", pass.ReliquatBefore }, { "reliquat_apres", pass.ReliquatAfter },
                { "remplissage", pass.FillBefore >= 0 ? Math.Round(pass.FillBefore, 3) : (double?)null }, { "detail", pass.Detail },
                { "q_etat", pass.Coherent ? "coherent" : "incoherent" },
            };
            DataLog.Append("forgemagie-registre.jsonl", JsonSerializer.Serialize(row) + Environment.NewLine);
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
        public double FillBefore = -1;       // remplissage de l'objet avant la passe
        public int ValueBefore = int.MinValue;   // valeur de la ligne de la rune avant la passe
        public bool Coherent = true;         // tableau et reliquat avant -> apres = exactement l'effet de cette passe
        public bool Multi;                   // plusieurs runes entre deux lectures (separees par l'historique)
        public ForgeCatalog.Rune Advised;    // rune conseillee avant la passe
        public readonly Dictionary<int, int> Losses = new Dictionary<int, int>();   // points perdus par ligne
        public double LossWeight;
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
        public List<HistoryRow> LastHistory;  // historique de la derniere lecture complete (alignement des passes)
        // Echecs de suite par ligne : [valeur, nombre] (SERIE_ECHECS).
        public readonly Dictionary<int, int[]> Series = new Dictionary<int, int[]>();
        // Tables apprises en direct sur cet objet : (ligne, bonus, tranche de 5 %) -> [SC, SN, EC] (EN_DIRECT).
        private readonly Dictionary<string, double[]> live = new Dictionary<string, double[]>();
        // Decalage de l'objet (OBJET_DECALAGE), appris passe apres passe.
        private double shiftCritical, shiftFailure;
        private const double LearningRate = 0.04;   // APPRENTISSAGE_OBJET
        private ForgePanel pending;          // etat lu une fois, en attente de confirmation

        private static string Key(ForgeLine line, int bonus, int value)
        {
            int tranche = Math.Min((int)(Math.Max(0, value) / (double)line.Max * 20), 20);
            return line.Effect.Id + "|" + bonus + "|" + tranche;
        }

        public double LiveCount(ForgeLine line, int bonus, int value)
        {
            if (line.Effect == null || line.Max <= 0) return 0;
            double[] c;
            return live.TryGetValue(Key(line, bonus, value), out c) ? c[0] + c[1] + c[2] : 0;
        }

        // Chances brutes : modele par position melange aux passes de l'objet (PRIOR passes du modele).
        public Chances Raw(ForgeLine line, int bonus, int value, Chances b)
        {
            double[] c;
            if (!live.TryGetValue(Key(line, bonus, value), out c)) return b;
            double n = c[0] + c[1] + c[2];
            if (n <= 0) return b;
            double tot = n + ForgeModel.Prior;
            return new Chances { Critical = (c[0] + ForgeModel.Prior * b.Critical) / tot, Neutral = (c[1] + ForgeModel.Prior * b.Neutral) / tot, Failure = (c[2] + ForgeModel.Prior * b.Failure) / tot };
        }

        // Decalage de l'objet applique en echelle logarithmique (_decaler).
        public Chances Shift(Chances ch)
        {
            if (shiftCritical == 0 && shiftFailure == 0) return ch;
            double zc = Math.Log(Math.Max(1e-4, ch.Critical)) + shiftCritical, zs = Math.Log(Math.Max(1e-4, ch.Neutral)), zf = Math.Log(Math.Max(1e-4, ch.Failure)) + shiftFailure;
            double m = Math.Max(zc, Math.Max(zs, zf));
            double ec = Math.Exp(zc - m), es = Math.Exp(zs - m), ef = Math.Exp(zf - m), t = ec + es + ef;
            return new Chances { Critical = ec / t, Neutral = es / t, Failure = ef / t };
        }

        // apprendre_passe : chaque rune possible recoit sa part de la passe, au prorata de la chance qu'elle avait de donner
        // cette issue (une rune reconnue : une seule ; un echec a rune inconnue : rune conseillee et rune de la passe d'avant).
        private void Learn(ForgePanel before, ForgePass pass)
        {
            List<Tuple<ForgeLine, int, int>> cs = new List<Tuple<ForgeLine, int, int>>();
            Action<ForgeCatalog.Effect, ForgeCatalog.Rune> add = delegate(ForgeCatalog.Effect effect, ForgeCatalog.Rune rune)
            {
                if (effect == null || rune == null) return;
                ForgeLine l = before.Lines.Find(x => x.Effect != null && x.Effect.Id == effect.Id);
                if (l == null || l.Max <= 0 || cs.Exists(t => t.Item1 == l && t.Item2 == rune.Bonus)) return;
                cs.Add(Tuple.Create(l, rune.Bonus, l.Value));
            };
            if (!pass.Estimated) add(pass.Effect, pass.Rune);
            else
            {
                add(pass.Effect, pass.Rune);
                ForgePass previous = Passes.Count >= 2 ? Passes[Passes.Count - 2] : null;
                if (previous != null && !previous.Estimated) add(previous.Effect, previous.Rune);
            }
            if (cs.Count == 0) return;
            int o = (int)pass.Outcome;
            List<Chances> raws = cs.Select(t => Raw(t.Item1, t.Item2, t.Item3, ForgeModel.Position(t.Item3, t.Item2, t.Item1.Max))).ToList();
            List<Chances> qs = raws.Select(Shift).ToList();
            Func<Chances, double> pick = ch => o == 0 ? ch.Critical : o == 1 ? ch.Neutral : ch.Failure;
            double py = qs.Sum(pick);
            if (py <= 0) py = 1e-9;
            for (int i = 0; i < cs.Count; i++)
            {
                double part = pick(qs[i]) / py;
                shiftCritical += LearningRate * part * ((o == 0 ? 1 : 0) - qs[i].Critical);
                shiftFailure += LearningRate * part * ((o == 2 ? 1 : 0) - qs[i].Failure);
                string k = Key(cs[i].Item1, cs[i].Item2, cs[i].Item3);
                double[] c;
                if (!live.TryGetValue(k, out c)) live[k] = c = new double[3];
                c[o] += part;
            }
        }

        // etat_coherent / analyser_tentative : le tableau avant -> apres est exactement l'effet de cette passe (une seule ligne
        // gagne, du bonus de la rune) et le reliquat suit la loi du puits : inchange sur un succes critique, sinon
        // max(0, reliquat - poids de la rune + poids perdu). Une passe incoherente (lecture douteuse, plusieurs runes) n'apprend rien.
        private static bool Coherent(ForgePanel before, ForgePanel after, ForgePass pass)
        {
            if (pass.Multi || pass.Rune == null) return false;
            if (pass.Outcome != Outcome.Failure)
            {
                ForgeLine b = before.Lines.Find(l => l.Effect != null && l.Effect.Id == pass.Rune.Effect);
                ForgeLine a = after.Lines.Find(l => l.Effect != null && l.Effect.Id == pass.Rune.Effect);
                if (b == null || a == null || a.Value - b.Value != pass.Rune.Bonus) return false;
            }
            if (!before.Reliquat.HasValue || !after.Reliquat.HasValue) return true;
            ForgeCatalog.Effect effect;
            if (!ForgeCatalog.Instance.Effects.TryGetValue(pass.Rune.Effect, out effect)) return true;
            double w = pass.Rune.Bonus * Math.Max(0, effect.Weight);
            double expected = pass.Outcome == Outcome.Critical ? before.Reliquat.Value : Math.Max(0, before.Reliquat.Value - w + pass.LossWeight);
            return Math.Abs(expected - after.Reliquat.Value) <= 0.25 + 0.05 * w;
        }

        // historique.nouvelles_entrees : rangees ajoutees en bas entre deux lectures (la plus recente en bas, les plus anciennes
        // disparaissent par le haut), ou null si les deux listes ne s'alignent pas avec certitude. Chaque icone ouvre une passe.
        public static List<List<HistoryRow>> NewEntries(List<HistoryRow> before, List<HistoryRow> after)
        {
            if (before == null || after == null) return null;
            Func<HistoryRow, string> key = r => ForgeCatalog.LabelKey(r.Text, false) + "|" + r.Color;
            int overlap = -1;
            for (int o = Math.Min(before.Count, after.Count); o >= 0; o--)
            {
                bool same = true;
                for (int i = 0; i < o && same; i++) same = key(before[before.Count - o + i]) == key(after[i]);
                if (same) { overlap = o; break; }
            }
            if (overlap < 0 || (overlap == 0 && before.Count > 0 && after.Count >= before.Count)) return null;
            List<List<HistoryRow>> entries = new List<List<HistoryRow>>();
            for (int i = overlap; i < after.Count; i++)
            {
                if (after[i].Icon || entries.Count == 0) entries.Add(new List<HistoryRow>());
                entries[entries.Count - 1].Add(after[i]);
            }
            return entries;
        }

        // Une passe multiple (plusieurs runes entre deux lectures) est remplacee par une passe par entree de l'historique :
        // rune du gain (un effet positif d'une taille de rune qui existe), issue d'apres la couleur (vert : critique, rouge :
        // echec, sinon neutre si un gain est lu). Comme Assistant Forge (« etat AVANT reconstruit »), l'etat avant chaque passe
        // est reconstruit en appliquant les effets lus dans l'historique, dans l'ordre, a l'etat connu avant le lot : si
        // l'etat final reconstruit est exactement le tableau lu, chaque passe est coherente et apprend comme une passe isolee
        // (case de chances, series d'echecs, tables de l'objet) ; sinon (ou rangee incomplete) le lot n'apprend rien.
        public List<ForgePass> Split(ForgePass multi, List<List<HistoryRow>> entries, Func<int, ForgeCatalog.Rune> iconRune,
            ForgePanel before = null, ForgePanel after = null)
        {
            List<ForgePass> passes = new List<ForgePass>();
            List<ForgePanel> states = Reconstruct(before, after, entries);   // etat avant chaque passe, ou null
            for (int e = 0; e < entries.Count; e++)
            {
                List<HistoryRow> rows = entries[e];
                HistoryRow gain = rows.Find(r => r.Effect != null && r.Amount > 0 && !r.Incomplete);
                ForgePass pass = new ForgePass { At = multi.At, Coherent = false, Multi = true, Advised = multi.Advised };
                if (gain != null)
                {
                    pass.Effect = gain.Effect;
                    pass.Rune = ForgeCatalog.Instance.RunesFor(gain.Effect.Id).Find(r => r.Bonus == gain.Amount);
                    pass.Outcome = rows[0].Color == 'v' && rows.Count(r => r.Effect != null) == 1 ? Outcome.Critical : Outcome.Neutral;
                }
                else
                {
                    pass.Outcome = Outcome.Failure;
                    pass.Rune = iconRune != null ? iconRune(e) : null;
                    pass.Estimated = pass.Rune == null;
                    ForgeCatalog.Effect effect;
                    if (pass.Rune != null && ForgeCatalog.Instance.Effects.TryGetValue(pass.Rune.Effect, out effect)) pass.Effect = effect;
                }
                pass.Detail = string.Join(", ", rows.Select(r => r.Text).ToArray()) + " (passe " + (e + 1) + " sur " + entries.Count + ", lue dans l'historique)";
                foreach (HistoryRow r in rows)
                {
                    if (r.Effect == null || r.Amount >= 0) continue;
                    int n;
                    pass.Losses.TryGetValue(r.Effect.Id, out n);
                    pass.Losses[r.Effect.Id] = n - r.Amount;
                    pass.LossWeight += -r.Amount * Math.Max(0, r.Effect.Weight);
                }
                if (states != null && pass.Rune != null)
                {
                    ForgePanel state = states[e];
                    ForgeLine line = state.Lines.Find(l => l.Effect != null && l.Effect.Id == pass.Rune.Effect);
                    pass.FillBefore = ForgeModel.Fill(state);
                    if (line != null)
                    {
                        pass.ValueBefore = line.Value;
                        pass.Case = ForgeModel.Key(state.Lines, line, pass.Rune.Bonus, Item != null ? Item.Level : 200);
                    }
                    pass.Coherent = true;
                    pass.Multi = false;
                    // Apprend comme une passe isolee, sur l'etat reconstruit avant elle.
                    Passes.Add(pass);
                    NoteSeries(state, pass);
                    Learn(state, pass);
                    Passes.Remove(pass);
                }
                passes.Add(pass);
            }
            int at = Passes.IndexOf(multi);
            if (at >= 0 && passes.Count > 0) { Passes.RemoveAt(at); Passes.InsertRange(at, passes); }
            return passes;
        }

        // Etats avant chaque passe du lot, reconstruits avec les effets lus ; null si une rangee est incomplete ou si l'etat
        // final reconstruit n'est pas exactement le tableau lu (l'initiative, souvent mal lue, n'est pas comparee).
        private static List<ForgePanel> Reconstruct(ForgePanel before, ForgePanel after, List<List<HistoryRow>> entries)
        {
            if (before == null || after == null) return null;
            if (entries.Any(rows => rows.Any(r => r.Incomplete))) return null;
            List<ForgePanel> states = new List<ForgePanel>();
            ForgePanel state = ForgeSimulation.Copy(before);
            foreach (List<HistoryRow> rows in entries)
            {
                states.Add(ForgeSimulation.Copy(state));
                foreach (HistoryRow r in rows)
                {
                    if (r.Effect == null) continue;
                    ForgeLine line = state.Lines.Find(l => l.Effect != null && l.Effect.Id == r.Effect.Id);
                    if (line == null)
                    {
                        // Ligne nouvelle (exo posee) : elle apparait avec la valeur de la passe.
                        line = new ForgeLine { Effect = r.Effect, Label = r.Effect.Name, Cells = new System.Drawing.Rectangle[0] };
                        state.Lines.Add(line);
                    }
                    line.Value += r.Amount;
                }
            }
            foreach (ForgeLine l in after.Lines)
            {
                if (l.Effect == null || l.HiddenFromView || l.Effect.Id == 174) continue;
                ForgeLine rebuilt = state.Lines.Find(x => x.Effect != null && x.Effect.Id == l.Effect.Id);
                if ((rebuilt != null ? rebuilt.Value : 0) != l.Value) return null;
            }
            foreach (ForgeLine l in state.Lines)
            {
                if (l.Effect == null || l.Effect.Id == 174 || l.Value == 0) continue;
                if (!after.Lines.Exists(x => x.Effect != null && x.Effect.Id == l.Effect.Id)) return null;
            }
            return states;
        }

        // noter_issue : echecs de suite d'une ligne a une meme valeur ; un succes efface la serie.
        private void NoteSeries(ForgePanel before, ForgePass pass)
        {
            if (pass.Effect == null) return;
            ForgeLine l = before.Lines.Find(x => x.Effect != null && x.Effect.Id == pass.Effect.Id);
            if (l == null) return;
            if (pass.Outcome == Outcome.Failure)
            {
                int[] s;
                if (Series.TryGetValue(l.Effect.Id, out s) && s[0] == l.Value) s[1]++;
                else Series[l.Effect.Id] = new[] { l.Value, 1 };
            }
            else Series.Remove(l.Effect.Id);
        }

        // Lignes sorties de la vue (tableau defile) : gardees avec leur derniere valeur lue.
        private static void KeepHidden(ForgePanel before, ForgePanel after)
        {
            if (before == null) return;
            foreach (ForgeLine old in before.Lines)
            {
                if (old.Effect == null || after.Lines.Exists(l => l.Effect != null && l.Effect.Id == old.Effect.Id)) continue;
                after.Lines.Add(new ForgeLine { Effect = old.Effect, Label = old.Label, Value = old.Value, Min = old.Min, Max = old.Max, Percent = old.Percent,
                    Row = old.Row, Cells = new System.Drawing.Rectangle[0], HiddenFromView = true });
            }
        }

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
        // identify : sur un echec, rune reconnue a son icone dans l'historique (RuneIcons), ou null.
        public ForgePass Commit(ForgePanel panel, Func<ForgeCatalog.Rune> identify = null)
        {
            KeepHidden(Panel, panel);
            if (Panel == null || Signature(panel) == Signature(Panel)) { Panel = panel; return null; }
            ForgePanel before = Panel;
            Panel = panel;
            pending = null;
            ForgePass pass = Compare(before, panel);
            if (pass != null && pass.Estimated && pass.Outcome == Outcome.Failure && identify != null)
            {
                ForgeCatalog.Rune seen = identify();
                ForgeCatalog.Effect effect;
                if (seen != null && ForgeCatalog.Instance.Effects.TryGetValue(seen.Effect, out effect))
                {
                    pass.Rune = seen;
                    pass.Effect = effect;
                    pass.Estimated = false;
                    pass.Detail += " (rune reconnue à son icône)";
                }
            }
            if (pass != null)
            {
                pass.Coherent = Coherent(before, panel, pass);
                if (!pass.Coherent) pass.Detail += " (passe incohérente : pas apprise)";
                Passes.Add(pass);
                if (pass.Detail.Contains(" -") || pass.Detail.StartsWith("-")) Blocked.Clear();   // du poids s'est libere
                if (pass.Coherent)
                {
                    NoteSeries(before, pass);
                    Learn(before, pass);
                }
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
            ForgePass pass = new ForgePass { At = DateTime.Now, ReliquatBefore = before.Reliquat, ReliquatAfter = after.Reliquat,
                FillBefore = ForgeModel.Fill(before), Advised = LastAdvice != null ? LastAdvice.Rune : null };
            foreach (ForgeLine line in after.Lines)
            {
                if (line.Effect == null) continue;
                ForgeLine old = before.Lines.Find(l => l.Effect != null && l.Effect.Id == line.Effect.Id);
                if (old != null && line.Value < old.Value)
                {
                    pass.Losses[line.Effect.Id] = old.Value - line.Value;
                    pass.LossWeight += (old.Value - line.Value) * Math.Max(0, line.Effect.Weight);
                }
            }
            pass.Detail = string.Join(", ", gains.ToArray()) + (losses.Count > 0 ? (gains.Count > 0 ? " ; " : "") + string.Join(", ", losses.ToArray()) : "");
            if (gains.Count == 1)
            {
                pass.Effect = gained.Effect;
                pass.Outcome = losses.Count == 0 ? Outcome.Critical : Outcome.Neutral;
                pass.Rune = ForgeCatalog.Instance.RunesFor(gained.Effect.Id).Find(delegate(ForgeCatalog.Rune r) { return r.Bonus == gain; });
                if (pass.Rune == null) { pass.Rune = LastAdvice != null ? LastAdvice.Rune : null; pass.Estimated = true; }
                ForgeLine old = before.Lines.Find(delegate(ForgeLine l) { return l.Effect != null && l.Effect.Id == gained.Effect.Id; });
                if (pass.Rune != null && old != null) pass.Case = ForgeModel.Key(before.Lines, old, pass.Rune.Bonus, Item != null ? Item.Level : 200);
                if (old != null) pass.ValueBefore = old.Value;
            }
            else
            {
                pass.Outcome = Outcome.Failure;
                pass.Rune = LastAdvice != null ? LastAdvice.Rune : null;
                pass.Effect = LastAdvice != null && LastAdvice.Line != null ? LastAdvice.Line.Effect : null;
                pass.Estimated = true;
                if (gains.Count == 0 && LastAdvice != null && LastAdvice.Line != null && LastAdvice.Rune != null)
                {
                    ForgeLine old = before.Lines.Find(delegate(ForgeLine l) { return l.Effect != null && l.Effect.Id == LastAdvice.Line.Effect.Id; });
                    if (old != null) pass.Case = ForgeModel.Key(before.Lines, old, LastAdvice.Rune.Bonus, Item != null ? Item.Level : 200);
                }
                if (gains.Count > 1) { pass.Detail += " (plusieurs runes entre deux lectures)"; pass.Multi = true; }
                else if (pass.Effect != null)
                {
                    ForgeLine old = before.Lines.Find(l => l.Effect != null && l.Effect.Id == pass.Effect.Id);
                    if (old != null) pass.ValueBefore = old.Value;
                }
            }
            return pass;
        }
    }
}
