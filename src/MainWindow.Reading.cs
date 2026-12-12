using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Windows.Threading;

namespace DofuxyaManager
{
    // Lecture d'ecran (F-50, reservee a l'auteur : visible seulement avec « lecture_ecran=1 » dans
    // reglages.txt). Elle ne lit que le niveau et l'omega, les succes debloques et les quetes terminees,
    // et envoie ce qui change au site, sans confirmation, dans les secondes qui suivent un succes, une quete ou un passage de niveau, sinon une fois par minute.
    // Journaux (aucune image) dans %AppData%\Dofuxya : evenements.txt (messages retenus),
    // lecture-continue.txt (cout de la lecture continue), lectures-douteuses.txt (lectures ecartees
    // faute d'accord entre les lectures a plusieurs tailles, texte seulement).
    internal partial class MainWindow
    {
        private bool reading;
        private readonly DispatcherTimer autoTimer = new DispatcherTimer();
        // Lignes du chat deja vues, par fenetre : seules les nouvelles comptent.
        private readonly Dictionary<IntPtr, HashSet<string>> seenChat = new Dictionary<IntPtr, HashSet<string>>();
        private readonly ScreenWatcher watcher = new ScreenWatcher();
        private ToastWatcher toastWatcher;

        // Passage dans les fenetres en arriere-plan : une toutes les 6 secondes, chacune a son tour.
        private const int SweepEvery = 6;
        private int sweepTick;
        private int sweepIndex;

        // Mesure du cout de la lecture continue, ecrite chaque minute dans lecture-continue.txt.
        private int statTicks;
        private int statReads;
        private double statMs;
        private double statMaxMs;
        private DateTime statStart = DateTime.UtcNow;

        // ---------- Lecture continue ----------

        private void StartAutoReading()
        {
            toastWatcher = new ToastWatcher(delegate(ToastWatcher.Target target, Reading read)
            {
                Dispatcher.BeginInvoke(new Action(delegate { NoteToast(target, read); }));
            });
            autoTimer.Interval = TimeSpan.FromSeconds(1);
            autoTimer.Tick += delegate { AutoRead(); };
            autoTimer.Start();
        }

        // Notification de succes lue dans une fenetre (voir ToastWatcher), pour le perso qui y etait a la capture.
        private void NoteToast(ToastWatcher.Target target, Reading read)
        {
            GameWindow window = FindWindow(target.Handle);
            if (window == null || window.Name != target.Name) return;
            if (NoteUnlocked(window, read)) RebuildRows();
            UpdateStatus();
        }

        // Rien n'est lu pour rien : il faut au moins un perso relie au site (nom en vert). Seules les fenetres reliees
        // sont alors lues, et celles d'homonymes en attente de choix (leurs succes partiront une fois reliees).
        // Sans aucun perso relie, seule exception : la fenetre d'homonymes dont le niveau n'a pas encore ete lu, car
        // c'est cette lecture qui la relie toute seule.
        private bool anyLinked;

        private bool ShouldRead(GameWindow window)
        {
            if (!window.IsNamed || window.IsRetro) return false;
            SiteMatch match = MatchSite(window);
            if (match.Character != null) return true;
            if (!match.Ambiguous) return false;
            Reading r = window.LastReading;
            return anyLinked || r == null || (r.Level == 0 && r.Omega == 0 && r.XpOmega == 0);
        }

        // Plus aucune fenetre a lire depuis une minute : le moteur de lecture est retire de la memoire (il se recharge
        // a la premiere lecture). Pauses et reprises sont notees dans lecture-continue.txt.
        private const int ReleaseAfter = 60;
        private int idleSeconds;

        private void UpdateReadingNeed()
        {
            bool allowed = settings.ScreenReading && settings.AutoReading && SiteLink.IsLinkedTo(settings.SiteUrl);
            anyLinked = allowed && windows.Exists(w => w.IsNamed && !w.IsRetro && MatchSite(w).Character != null);
            bool needed = allowed && windows.Exists(ShouldRead);
            if (needed)
            {
                if (idleSeconds >= ReleaseAfter) DataLog.Append("lecture-continue.txt",
                    DateTime.Now.ToString("HH:mm") + " : reprise, un perso est relié au site" + Environment.NewLine);
                idleSeconds = 0;
            }
            else if (idleSeconds < ReleaseAfter && ++idleSeconds == ReleaseAfter)
            {
                DataLog.Append("lecture-continue.txt",
                    DateTime.Now.ToString("HH:mm") + " : en pause, aucun perso relié au site" + Environment.NewLine);
                if (!forgeWatcher.Visible) ScreenReader.ReleaseEngine();
            }
        }

        // Fenetres dont les notifications sont surveillees : voir ShouldRead ; aucune sans perso relie, ou quand l'atelier
        // de forgemagie est ouvert (le conseil passe d'abord).
        private void WatchToasts()
        {
            List<ToastWatcher.Target> targets = new List<ToastWatcher.Target>();
            if (anyLinked && !forgeWatcher.Visible)
            {
                foreach (GameWindow window in BackgroundWindows(null))
                {
                    targets.Add(new ToastWatcher.Target { Handle = window.Handle, Name = window.Name });
                }
            }
            toastWatcher.Watch(targets);
        }

        // Chaque seconde : verification legere de la fenetre Dofus au premier plan (voir ScreenWatcher),
        // et d'une fenetre en arriere-plan de temps en temps, en priorite basse pour laisser la main au jeu.
        private void AutoRead()
        {
            UpdateReadingNeed();
            WatchToasts();
            if (!settings.ScreenReading)
            {
                TickForge(null);   // l'assistant s'arrete avec la lecture d'ecran
                return;
            }
            GameWindow window = FindWindow(Native.GetForegroundWindow());
            if (window != null && (!window.IsNamed || window.IsRetro)) window = null;
            TickForge(window);
            if (!settings.AutoReading) return;
            AutoSendTick();
            if (reading) return;
            if (window != null && !ShouldRead(window)) window = null;
            GameWindow other = NextBackgroundWindow(window);
            // Atelier de forgemagie ouvert : la lecture des autres zones attend (le conseil passe d'abord).
            if (forgeWatcher.Visible) { window = null; other = null; }
            if (window == null && other == null) return;
            reading = true;
            IntPtr handle = window != null ? window.Handle : IntPtr.Zero;
            string name = window != null ? window.Name : "";
            IntPtr otherHandle = other != null ? other.Handle : IntPtr.Zero;
            string otherName = other != null ? other.Name : "";
            ThreadPool.QueueUserWorkItem(delegate
            {
                Reading result = null;
                Reading otherResult = null;
                Thread.CurrentThread.Priority = ThreadPriority.BelowNormal;
                System.Diagnostics.Stopwatch clock = System.Diagnostics.Stopwatch.StartNew();
                try
                {
                    if (handle != IntPtr.Zero) result = watcher.Tick(handle, name);
                    if (otherHandle != IntPtr.Zero) otherResult = watcher.Sweep(otherHandle, otherName);
                }
                catch (Exception)
                {
                }
                finally
                {
                    Thread.CurrentThread.Priority = ThreadPriority.Normal;
                }
                double ms = clock.Elapsed.TotalMilliseconds;
                Dispatcher.BeginInvoke(new Action(delegate
                {
                    reading = false;
                    NoteCost(ms, result != null || otherResult != null);
                    bool changed = Apply(window, result) | Apply(other, otherResult);
                    if (changed) RebuildRows();
                    UpdateStatus();
                }));
            });
        }

        // Fenetres a lire (voir ShouldRead), sauf celle au premier plan, visibles ou cachees (pas reduites).
        private List<GameWindow> BackgroundWindows(GameWindow foreground)
        {
            List<GameWindow> candidates = new List<GameWindow>();
            foreach (GameWindow window in windows)
            {
                if (window != foreground && !Native.IsIconic(window.Handle) && ShouldRead(window))
                {
                    candidates.Add(window);
                }
            }
            return candidates;
        }

        // Fenetre en arriere-plan a visiter a ce tour-ci (une toutes les 6 secondes, toutes les 2 pendant une salve de
        // succes), ou null.
        private GameWindow NextBackgroundWindow(GameWindow foreground)
        {
            if (++sweepTick < (toastWatcher.Active ? 2 : SweepEvery)) return null;
            sweepTick = 0;
            HashSet<IntPtr> open = new HashSet<IntPtr>();
            foreach (GameWindow window in windows) open.Add(window.Handle);
            watcher.Forget(open);
            List<GameWindow> candidates = BackgroundWindows(foreground);
            if (candidates.Count == 0) return null;
            sweepIndex = (sweepIndex + 1) % candidates.Count;
            return candidates[sweepIndex];
        }

        // Range un releve sur la carte du perso. Renvoie true si l'onglet doit etre redessine.
        private bool Apply(GameWindow window, Reading result)
        {
            if (window == null || result == null || !windows.Contains(window)) return false;
            string before = window.LastReading != null ? window.LastReading.Values() + "/" + window.LastReading.XpOmega : "";
            NoteDoubts(window, result);
            // Pastille d'omega lue par cette lecture (avant de reprendre les valeurs du releve precedent).
            if (result.XpOmega > 0)
            {
                if (result.XpOmega == window.XpOmegaSeen) window.XpOmegaCount++;
                else { window.XpOmegaSeen = result.XpOmega; window.XpOmegaCount = 1; }
            }
            result.KeepFrom(window.LastReading);
            window.LastReading = result;
            bool events = NoteChatEvents(window, result) | NoteUnlocked(window, result);
            return result.Values() + "/" + result.XpOmega != before || events;
        }

        // Lectures ecartees, notees une fois (une ligne douteuse reste visible dans le chat d'une lecture a l'autre).
        private readonly HashSet<string> notedDoubts = new HashSet<string>();

        private void NoteDoubts(GameWindow window, Reading result)
        {
            if (notedDoubts.Count > 1000) notedDoubts.Clear();
            StringBuilder log = new StringBuilder();
            foreach (string doubt in result.Doubts)
            {
                if (notedDoubts.Add(window.Name + "|" + doubt)) log.Append(DataLog.Line(window.Name, "écarté", doubt));
            }
            DataLog.Append("lectures-douteuses.txt", log.ToString());
        }

        private void NoteCost(double ms, bool read)
        {
            statTicks++;
            statMs += ms;
            statMaxMs = Math.Max(statMaxMs, ms);
            if (read) statReads++;
            double elapsed = (DateTime.UtcNow - statStart).TotalMilliseconds;
            if (elapsed < 60000) return;
            DataLog.Append("lecture-continue.txt", DateTime.Now.ToString("HH:mm") + " : " + statTicks + " vérifications, "
                + (statMs / statTicks).ToString("0") + " ms en moyenne (au plus " + statMaxMs.ToString("0") + " ms), "
                + statReads + " avec lecture de texte, soit " + (statMs * 100 / elapsed).ToString("0.0")
                + " % d'un cœur du processeur" + Environment.NewLine);
            statStart = DateTime.UtcNow;
            statTicks = 0;
            statReads = 0;
            statMs = 0;
            statMaxMs = 0;
        }

        // Nouvelles lignes du chat sur la progression du perso de la fenetre : succes debloque, quete
        // terminee, niveau ou omega. Notees dans evenements.txt (les lignes qui en parlent sans etre
        // reconnues aussi, pour apprendre leur format) et affichees dans la barre d'etat.
        private bool NoteChatEvents(GameWindow window, Reading result)
        {
            if (result.ChatLines.Count == 0) return false;
            HashSet<string> seen;
            // Premiere lecture du chat de cette fenetre : ce qui s'y trouve deja ne compte pas.
            bool first = !seenChat.TryGetValue(window.Handle, out seen);
            if (first) seenChat[window.Handle] = seen = new HashSet<string>();
            List<string> fresh = new List<string>();
            foreach (string line in result.ChatLines)
            {
                string key = ScreenReader.ChatKey(line);
                if (key.Length < 6 || !seen.Add(key) || first) continue;
                if (ScreenReader.IsProgressLine(line)) fresh.Add(line);
            }
            if (fresh.Count == 0) return false;
            StringBuilder log = new StringBuilder();
            string message = null;
            bool credited = false;
            foreach (string line in fresh)
            {
                string kind = "chat";
                string achievement = ScreenReader.UnlockedAchievement(line);
                string quest = ScreenReader.CompletedQuest(line);
                int value;
                bool omega;
                if (achievement != null) achievement = Complete(achievement);
                if (achievement != null)
                {
                    kind = "succès";
                    if (!window.AddUnlocked(achievement)) { result.Events.Add(line); continue; }
                    message = window.Name + " : succès « " + achievement + " » débloqué.";
                    MarkSure(achievement);
                    SendSoon();
                }
                else if (quest != null)
                {
                    kind = "quête";
                    if (!window.AddQuest(quest)) { result.Events.Add(line); continue; }
                    message = window.Name + " : quête « " + quest + " » terminée.";
                    SendSoon();
                }
                else if (ScreenReader.LevelUpOf(line, window.Name, out value, out omega))
                {
                    kind = omega ? "oméga" : "niveau";
                    if (omega && value > result.Omega) { result.Omega = value; result.Level = 200; }
                    if (!omega && value <= 200 && value > result.Level) result.Level = value;
                    message = window.Name + " : " + (omega ? "oméga " : "niveau ") + value + ".";
                    SendSoon();
                }
                else if (NoteCrossLine(line, log) != null)
                {
                    credited = true;
                }
                log.Append(DataLog.Line(window.Name, kind, line));
                result.Events.Add(line);
            }
            DataLog.Append("evenements.txt", log.ToString());
            if (message != null) lastMessage = message;
            else if (!credited) lastMessage = window.Name + " : " + fresh[fresh.Count - 1];
            return true;
        }

        // Annonces du chat qui nomment un de mes persos (« Bloodesh a déverrouillé le succès [Y] », « Altaryxa vient de
        // passer Oméga 126 ») : la fenetre qui les lit n'est pas forcement celle du perso, dont le chat peut defiler avant
        // d'etre lu. Creditees au perso nomme une fois lues deux fois (deux fenetres, ou deux lectures) : un succes ou un
        // niveau mal lu ne s'efface pas du site. Cle : perso, puis succes ou valeur.
        private readonly Dictionary<string, int> crossVotes = new Dictionary<string, int>();

        // Mon perso nomme au debut d'une ligne du chat (premiers mots, bruit de lecture tolere : « Evalyricsa », « Klyha »).
        private GameWindow NamedIn(string before)
        {
            string[] tokens = before.Split(new char[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < tokens.Length && i < 3; i++)
            {
                string token = ScreenReader.ChatKey(tokens[i]);
                if (token.Length < 3) continue;
                foreach (GameWindow window in NamedWindows())
                {
                    if (window.IsRetro) continue;
                    string name = ScreenReader.ChatKey(window.Name);
                    if (token == name || (token.Length == name.Length + 1 && token.StartsWith(name)
                        && "aα".IndexOf(token[token.Length - 1]) >= 0)) return window;
                }
            }
            return null;
        }

        // Succes dont le nom est sur : lu dans la notification d'un de mes persos, ou credite apres deux lectures. Une
        // annonce du chat qui en nomme un pour un de mes persos suffit alors d'une seule lecture (le nom du perso, lui,
        // doit etre exact : voir NamedIn). Cle : lettres du nom, sans categorie ; valeur : le nom tel que lu.
        private readonly Dictionary<string, string> sureAchievements = new Dictionary<string, string>();

        // Nom coupe au bord du chat (termine par « … », voir ScreenReader.ClosedName) ou abrege par le jeu dans une
        // notification (« Une de perdue, six de retr... ») : le seul nom connu qui commence ainsi (succes sur, ou annonce
        // en attente), sinon null. Coupe avant la parenthese, « Échos Hiératiques... » peut etre le mode normal, aventure
        // ou un autre : il n'est jamais complete par un nom a parenthese. Un nom entier est rendu tel quel.
        private static bool IsCut(string achievement)
        {
            string trimmed = achievement.TrimEnd();
            return trimmed.EndsWith("…") || trimmed.EndsWith("..");
        }

        private string Complete(string achievement)
        {
            if (!IsCut(achievement)) return achievement;
            string prefix = AchievementKey(achievement.TrimEnd().TrimEnd('…', '.'));
            if (prefix.Length < 6) return null;
            List<string> known = new List<string>(sureAchievements.Values);
            foreach (PendingCross pending in pendingCross) known.Add(pending.Achievement);
            string found = null;
            foreach (string name in known)
            {
                string key = AchievementKey(name);
                if (!key.StartsWith(prefix, StringComparison.Ordinal)) continue;
                if (name.IndexOf('(') >= 0 && achievement.IndexOf('(') < 0) return null;
                if (found != null && AchievementKey(found) != key) return null;
                found = name;
            }
            return found;
        }

        // Noms abreges lus avant le nom entier : repris des qu'il est connu, pendant 10 minutes.
        private sealed class PendingCut
        {
            public GameWindow Target;
            public string Key;
            public string Achievement;
            public DateTime At;
        }
        private readonly List<PendingCut> pendingCuts = new List<PendingCut>();

        private void KeepCut(GameWindow window, string achievement)
        {
            if (!IsCut(achievement)) return;
            if (pendingCuts.Exists(p => p.Target == window && p.Key == window.Key && p.Achievement == achievement)) return;
            if (pendingCuts.Count > 200) pendingCuts.RemoveAt(0);
            pendingCuts.Add(new PendingCut { Target = window, Key = window.Key, Achievement = achievement, At = DateTime.Now });
        }

        private void RetryCuts()
        {
            pendingCuts.RemoveAll(p => (DateTime.Now - p.At).TotalMinutes > 10 || p.Target.Key != p.Key);
            foreach (PendingCut cut in pendingCuts.ToArray())
            {
                string name = Complete(cut.Achievement);
                if (name == null) continue;
                pendingCuts.Remove(cut);
                if (!cut.Target.AddUnlocked(name)) continue;
                DataLog.Append("evenements.txt", DataLog.Line(cut.Target.Name, "succès", name + " (lu « " + cut.Achievement + " »)"));
                lastMessage = cut.Target.Name + " : succès « " + name + " » débloqué.";
                SendSoon();
            }
        }

        // Annonces lues une seule fois pour un succes pas encore sur : creditees si son nom le devient dans les 10 minutes.
        private sealed class PendingCross
        {
            public GameWindow Target;
            public string Key;
            public string Achievement;
            public string Line;
            public DateTime At;
        }
        private readonly List<PendingCross> pendingCross = new List<PendingCross>();

        private static string AchievementKey(string achievement)
        {
            return ScreenReader.ChatKey(GameWindow.BaseName(achievement));
        }

        // Le nom de ce succes est sur : credite les annonces en attente qui le nomment.
        private void MarkSure(string achievement)
        {
            string key = AchievementKey(achievement);
            if (key.Length == 0) return;
            if (sureAchievements.Count > 2000) sureAchievements.Clear();
            sureAchievements[key] = achievement;
            StringBuilder log = new StringBuilder();
            pendingCross.RemoveAll(p => (DateTime.Now - p.At).TotalMinutes > 10 || p.Target.Key != p.Key);
            foreach (PendingCross pending in pendingCross.FindAll(p => AchievementKey(p.Achievement) == key))
            {
                pendingCross.Remove(pending);
                if (!pending.Target.AddUnlocked(pending.Achievement)) continue;
                log.Append(DataLog.Line(pending.Target.Name, "succès", pending.Line));
                lastMessage = pending.Target.Name + " : succès « " + pending.Achievement + " » débloqué.";
                SendSoon();
            }
            DataLog.Append("evenements.txt", log.ToString());
            RetryCuts();
        }

        private bool CrossVote(string key)
        {
            int count;
            crossVotes.TryGetValue(key, out count);
            crossVotes[key] = ++count;
            if (crossVotes.Count > 2000) crossVotes.Clear();
            return count == 2;
        }

        // Ligne nouvelle d'un chat : si elle annonce un succes ou un passage pour un de mes persos, le lui credite
        // (a la deuxieme lecture, ou des la premiere pour un succes dont le nom est sur). Renvoie la fenetre creditee, ou null.
        private GameWindow NoteCrossLine(string line, StringBuilder log)
        {
            string before;
            string achievement = ScreenReader.OtherUnlocked(line, out before);
            if (achievement != null) achievement = Complete(achievement);
            if (achievement != null)
            {
                GameWindow target = NamedIn(before);
                if (target == null) return null;
                bool second = CrossVote(target.Key + "\ts\t" + ScreenReader.ChatKey(achievement));
                if (!second && !sureAchievements.ContainsKey(AchievementKey(achievement)))
                {
                    if (pendingCross.Count > 200) pendingCross.RemoveAt(0);
                    pendingCross.Add(new PendingCross { Target = target, Key = target.Key, Achievement = achievement, Line = line, At = DateTime.Now });
                    RetryCuts();
                    return null;
                }
                if (!target.AddUnlocked(achievement)) return null;
                log.Append(DataLog.Line(target.Name, "succès", line));
                lastMessage = target.Name + " : succès « " + achievement + " » débloqué.";
                SendSoon();
                if (second) MarkSure(achievement);
                return target;
            }
            string named;
            int value;
            bool omega;
            if (ScreenReader.LevelUpAny(line, out named, out value, out omega))
            {
                GameWindow target = NamedIn(named);
                if (target == null || (!omega && value > 200)) return null;
                if (!CrossVote(target.Key + (omega ? "\to\t" : "\tn\t") + value)) return null;
                Reading reading = target.LastReading;
                if (reading == null) target.LastReading = reading = new Reading { At = DateTime.Now };
                bool raised = false;
                if (omega && value > reading.Omega) { reading.Omega = value; reading.Level = 200; raised = true; }
                if (!omega && value > reading.Level && reading.Omega == 0) { reading.Level = value; raised = true; }
                if (!raised) return null;
                log.Append(DataLog.Line(target.Name, omega ? "oméga" : "niveau", line));
                lastMessage = target.Name + " : " + (omega ? "oméga " : "niveau ") + value + ".";
                SendSoon();
                return target;
            }
            return null;
        }

        // Succes lus dans la notification ou la fenetre des recompenses : retenus pour le perso, notes une fois.
        private bool NoteUnlocked(GameWindow window, Reading result)
        {
            StringBuilder log = new StringBuilder();
            foreach (string read in result.Unlocked)
            {
                string unlocked = Complete(read);
                if (unlocked == null) KeepCut(window, read);
                if (unlocked == null || !window.AddUnlocked(unlocked)) continue;
                MarkSure(unlocked);
                SendSoon();
                log.Append(DataLog.Line(window.Name, "succès", unlocked));
                lastMessage = window.Name + " : succès « " + unlocked + " » débloqué.";
            }
            DataLog.Append("evenements.txt", log.ToString());
            return log.Length > 0;
        }

        // ---------- Envoi au site ----------
        // Ce qui a change depuis le dernier envoi (niveau, omega, succes debloques, quetes terminees)
        // part tout seul si l'outil est lie au site : 3 s apres un succes, une quete ou un passage lu, sinon une fois par minute.

        private const int SendEvery = 60;
        private int sendTick;
        private bool sending;
        private readonly Dictionary<string, string> sentValues = new Dictionary<string, string>();
        private readonly Dictionary<string, HashSet<string>> sentUnlocked = new Dictionary<string, HashSet<string>>();
        private readonly Dictionary<string, HashSet<string>> sentQuests = new Dictionary<string, HashSet<string>>();

        // Un succes, une quete, un niveau ou un omega de mes persos vient d'etre lu : envoi dans 3 secondes (le temps de
        // reunir les autres lignes de la meme salve), sans attendre l'envoi de chaque minute.
        private const int SendDelay = 3;

        private void SendSoon()
        {
            if (sendTick < SendEvery - SendDelay) sendTick = SendEvery - SendDelay;
        }

        // Appele chaque seconde par la lecture continue.
        private void AutoSendTick()
        {
            if (++sendTick < SendEvery) return;
            // Envoi precedent pas encore termine : on reessaie a la seconde suivante.
            if (sending) { sendTick = SendEvery - 1; return; }
            sendTick = 0;
            if (SiteLink.IsLinkedTo(settings.SiteUrl)) SendToSite();
        }

        // Noms pas encore envoyes pour ce perso (50 au plus).
        private static List<string> Unsent(IEnumerable<string> names, Dictionary<string, HashSet<string>> sent, string character)
        {
            HashSet<string> done;
            if (!sent.TryGetValue(character, out done)) done = new HashSet<string>();
            List<string> fresh = new List<string>();
            foreach (string name in names)
            {
                if (!done.Contains(name) && !fresh.Contains(name) && fresh.Count < 50) fresh.Add(name);
            }
            return fresh;
        }

        private static void MarkSent(Dictionary<string, HashSet<string>> sent, string character, object names)
        {
            List<string> list = names as List<string>;
            if (list == null) return;
            HashSet<string> done;
            if (!sent.TryGetValue(character, out done)) sent[character] = done = new HashSet<string>();
            foreach (string name in list) done.Add(name);
        }

        // Releves a envoyer : seulement ce qui a change depuis le dernier envoi.
        private List<Dictionary<string, object>> CollectReadings()
        {
            List<Dictionary<string, object>> readings = new List<Dictionary<string, object>>();
            foreach (GameWindow window in NamedWindows())
            {
                if (window.IsRetro) continue;
                // Homonymes non departages, ou « Ne pas relier » : rien ne part pour cette fenetre. Une fenetre
                // reliee envoie l'identifiant de son perso, que le site prefere au nom.
                SiteMatch match = MatchSite(window);
                if (match.Ambiguous || match.Reason == "aucun") continue;
                // Liste des persos du site pas encore recue (demarrage, reponse vide) : la fenetre n'est reliee a rien et
                // partirait avec son seul nom, que le site refuse si deux persos le portent. On attend la liste.
                if (match.Character == null && siteCharacters.Count == 0) continue;
                string key = SentKey(window, match);
                Dictionary<string, object> item = new Dictionary<string, object>();
                item["name"] = window.Name;
                if (match.Character != null) item["id"] = match.Character.Id;
                int level, omega;
                string values = EffectiveValues(window, match, out level, out omega);
                string sent;
                if (values != null && (!sentValues.TryGetValue(key, out sent) || sent != values))
                {
                    if (level > 0) item["level"] = level;
                    if (omega > 0) item["omega"] = omega;
                }
                List<string> achievements = Unsent(window.Unlocked.ConvertAll(GameWindow.BaseName), sentUnlocked, key);
                if (achievements.Count > 0) item["achievements"] = achievements;
                List<string> quests = Unsent(window.Quests, sentQuests, key);
                if (quests.Count > 0) item["quests"] = quests;
                if (achievements.Count > 0 || quests.Count > 0 || item.ContainsKey("level") || item.ContainsKey("omega"))
                {
                    readings.Add(item);
                }
            }
            return readings;
        }

        // Niveau et omega a envoyer pour une fenetre (« niveau/omega »), ou null sans releve. L'omega vient de ce qui est
        // ecrit en toutes lettres (fiche, fenetre de passage, chat). Rattrapage d'un passage rate : la pastille de la
        // barre d'XP compte si deux lectures completes de suite l'ont lue avec la meme valeur (chacune sure et identique
        // a trois tailles, voir ScreenReader.ReadBadge), que la fenetre est reliee a son perso du site et qu'elle depasse
        // l'omega du site (un omega ne redescend jamais sur le site : une lecture douteuse n'est jamais envoyee).
        private static string EffectiveValues(GameWindow window, SiteMatch match, out int level, out int omega)
        {
            Reading r = window.LastReading;
            level = r != null ? r.Level : 0;
            omega = r != null ? r.Omega : 0;
            if (omega == 0 && match.Character != null && window.XpOmegaCount >= 2)
            {
                int site = match.Character.Omega;
                int seen = window.XpOmegaSeen;
                if (seen > site)
                {
                    omega = seen;
                    level = 200;
                }
            }
            if (r == null && omega == 0) return null;
            return level + "/" + omega;
        }

        // Cle de ce qui a deja ete envoye pour une fenetre : le perso du site s'il est connu (deux homonymes ne se
        // melangent pas), sinon le nom.
        private static string SentKey(GameWindow window, SiteMatch match)
        {
            return match.Character != null ? match.Character.Id : window.Name;
        }

        private void SendToSite()
        {
            List<Dictionary<string, object>> readings = CollectReadings();
            if (readings.Count == 0) return;
            // Ce qui part maintenant, pour le marquer envoye si le site l'accepte.
            Dictionary<string, string> values = new Dictionary<string, string>();
            foreach (GameWindow window in NamedWindows())
            {
                if (window.IsRetro) continue;
                SiteMatch match = MatchSite(window);
                int level, omega;
                string effective = EffectiveValues(window, match, out level, out omega);
                if (effective != null) values[SentKey(window, match)] = effective;
            }
            sending = true;
            string site = settings.SiteUrl;
            ThreadPool.QueueUserWorkItem(delegate
            {
                Dictionary<string, object> answer = null;
                string error = null;
                try
                {
                    answer = SiteLink.Apply(site, readings);
                }
                catch (Exception ex)
                {
                    error = ex.Message;
                }
                Dispatcher.BeginInvoke(new Action(delegate
                {
                    sending = false;
                    if (error != null)
                    {
                        lastMessage = "Envoi au site impossible : " + error;
                    }
                    else
                    {
                        // Releves sans identifiant refuses par le site (plusieurs persos de ce nom) : rien n'est marque
                        // envoye, ils repartiront avec l'identifiant une fois la fenetre reliee a son perso.
                        List<string> refused = SiteLink.Texts(answer, "ambiguous");
                        StringBuilder log = new StringBuilder();
                        foreach (Dictionary<string, object> item in readings)
                        {
                            if (!item.ContainsKey("id") && refused.Exists(n => string.Equals(n, Convert.ToString(item["name"]), StringComparison.OrdinalIgnoreCase)))
                            {
                                log.Append(DataLog.Line(Convert.ToString(item["name"]), "envoi", "refusé par le site (plusieurs persos de ce nom, relevé sans identifiant) : sera renvoyé"));
                                continue;
                            }
                            string name = Convert.ToString(item.ContainsKey("id") ? item["id"] : item["name"]);
                            string value;
                            if (values.TryGetValue(name, out value)) sentValues[name] = value;
                            object list;
                            if (item.TryGetValue("achievements", out list)) MarkSent(sentUnlocked, name, list);
                            if (item.TryGetValue("quests", out list)) MarkSent(sentQuests, name, list);
                        }
                        DataLog.Append("evenements.txt", log.ToString());
                        lastMessage = SendSummary(answer);
                    }
                    UpdateStatus();
                }));
            });
        }

        // « Envoyé au site : 2 perso(s) mis à jour, 3 succès, 1 quête. Non reconnus : … »
        private static string SendSummary(Dictionary<string, object> answer)
        {
            string text = "Envoyé au site : " + SiteLink.Number(answer, "updated") + " perso(s) mis à jour, "
                + SiteLink.Number(answer, "achievements") + " succès et " + SiteLink.Number(answer, "quests")
                + " quête(s) validé(s).";
            List<string> unknown = SiteLink.Texts(answer, "unknown");
            if (unknown.Count > 0) text += " Succès non reconnus : " + string.Join(", ", unknown.ToArray()) + ".";
            List<string> unknownQuests = SiteLink.Texts(answer, "unknownQuests");
            if (unknownQuests.Count > 0) text += " Quêtes non reconnues : " + string.Join(", ", unknownQuests.ToArray()) + ".";
            List<string> ambiguous = SiteLink.Texts(answer, "ambiguous");
            if (ambiguous.Count > 0) text += " Plusieurs persos du même nom, renvoyé plus tard : " + string.Join(", ", ambiguous.ToArray()) + ".";
            return text;
        }
    }
}
