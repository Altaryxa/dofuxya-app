using System;
using System.Collections.Generic;
using System.Linq;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace DofuxyaManager.Forge
{
    // Panneau de l'assistant de forgemagie, en onglets : Suivi (prochaine rune, lignes et leur etat), Objectif (cible,
    // marge, role de chaque ligne, exo), Stock et couts (stock et prix des runes), Analyse (passes de la session,
    // taux observes et chances apprises). Translucide, au premier plan, il s'ouvre tout seul avec l'atelier (sans
    // prendre la main au jeu) et se referme avec lui ; sa place et sa taille sont gardees dans forgemagie.json. Il se
    // cache quand ni le jeu ni Dofuxya ne sont au premier plan.
    internal sealed class ForgeWindow : Window
    {
        private static readonly string[] Tabs = { "Suivi", "Objectif", "Stock et coûts", "Simuler", "Analyse" };
        private readonly ForgeWatcher watcher;
        private readonly StackPanel body = new StackPanel();
        private readonly List<Button> tabButtons = new List<Button>();
        private int tab;
        private IntPtr game;                 // fenetre du jeu dont l'atelier est ouvert
        private bool wanted;                 // atelier ouvert et panneau pas ferme a la main
        private readonly System.Windows.Threading.DispatcherTimer saveTimer = new System.Windows.Threading.DispatcherTimer();

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

        public ForgeWindow(ForgeWatcher watcher)
        {
            this.watcher = watcher;
            Title = "Dofuxya - forgemagie";
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            ResizeMode = ResizeMode.CanResizeWithGrip;
            Background = Brushes.Transparent;
            Topmost = true;
            ShowInTaskbar = false;
            ShowActivated = false;   // s'ouvre sans prendre la main au jeu
            MinWidth = 380;
            MinHeight = 260;
            RestorePlace();

            Border frame = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(0xD9, 0x2a, 0x2d, 0x33)),   // translucide
                BorderBrush = Ui.Paint("#f2c94c"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
            };
            DockPanel root = new DockPanel();
            frame.Child = root;

            // Barre de titre : on y attrape le panneau pour le deplacer.
            DockPanel title = new DockPanel { Background = new SolidColorBrush(Color.FromArgb(0xE6, 0x1d, 0x20, 0x25)) };
            Button close = Ui.MakeFlat("×", delegate { wanted = false; Hide(); });
            close.FontSize = 16;
            close.Padding = new Thickness(12, 2, 12, 4);
            close.ToolTip = "Masquer jusqu'à la prochaine ouverture de l'atelier";
            DockPanel.SetDock(close, Dock.Right);
            title.Children.Add(close);
            TextBlock caption = Ui.Text("Forgemagie", 13, true, "#f2c94c");
            caption.Margin = new Thickness(12, 6, 0, 6);
            caption.VerticalAlignment = VerticalAlignment.Center;
            title.Children.Add(caption);
            title.MouseLeftButtonDown += delegate(object sender, System.Windows.Input.MouseButtonEventArgs e)
            {
                if (e.ButtonState == System.Windows.Input.MouseButtonState.Pressed) DragMove();
            };
            DockPanel.SetDock(title, Dock.Top);
            root.Children.Add(title);

            StackPanel bar = new StackPanel { Orientation = Orientation.Horizontal };
            for (int i = 0; i < Tabs.Length; i++)
            {
                int index = i;
                Button button = Ui.MakeFlat(Tabs[i], delegate { tab = index; Rebuild(); });
                button.FontSize = 14;
                button.Padding = new Thickness(12, 8, 12, 8);
                tabButtons.Add(button);
                bar.Children.Add(button);
            }
            DockPanel.SetDock(bar, Dock.Top);
            root.Children.Add(bar);
            body.Margin = new Thickness(18, 12, 18, 18);
            root.Children.Add(new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = body });
            Content = frame;

            // Place gardee : enregistree une demi-seconde apres le dernier deplacement ou redimensionnement.
            saveTimer.Interval = TimeSpan.FromMilliseconds(500);
            saveTimer.Tick += delegate { saveTimer.Stop(); SavePlace(); };
            LocationChanged += delegate { saveTimer.Stop(); saveTimer.Start(); };
            SizeChanged += delegate { saveTimer.Stop(); saveTimer.Start(); };

            // Visible seulement quand le jeu (ou Dofuxya) est au premier plan.
            System.Windows.Threading.DispatcherTimer follow = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
            follow.Tick += delegate { Follow(); };
            follow.Start();
            Rebuild();
        }

        // Atelier ouvert ou ferme (fil de l'interface).
        public void Atelier(bool open, IntPtr window)
        {
            if (open && !wanted && game != window) { wanted = true; Rebuild(); }
            if (open) game = window;
            if (!open) { wanted = false; game = IntPtr.Zero; Hide(); }
            Follow();
        }

        // Ouverture a la main (bouton des Options) : visible tant qu'on ne le ferme pas, meme sans atelier.
        public void ShowNow()
        {
            wanted = true;
            Rebuild();
            Show();
            Activate();
        }

        private void Follow()
        {
            if (!wanted) { if (IsVisible) Hide(); return; }
            IntPtr foreground = Native.GetForegroundWindow();
            uint process;
            GetWindowThreadProcessId(foreground, out process);
            bool ours = process == (uint)Environment.ProcessId;
            bool show = ours || (game != IntPtr.Zero ? foreground == game : true);
            if (show && !IsVisible) Show();
            else if (!show && IsVisible) Hide();
        }

        private void RestorePlace()
        {
            double[] b = watcher.Store.PanelBounds;
            if (b != null && b.Length == 4 && b[2] >= 300 && b[3] >= 200
                && b[0] >= SystemParameters.VirtualScreenLeft - 50 && b[1] >= SystemParameters.VirtualScreenTop - 20
                && b[0] < SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth - 80
                && b[1] < SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight - 60)
            {
                WindowStartupLocation = WindowStartupLocation.Manual;
                Left = b[0];
                Top = b[1];
                Width = b[2];
                Height = b[3];
                return;
            }
            // Premiere fois : a droite de l'ecran principal.
            Width = 700;
            Height = 720;
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = SystemParameters.WorkArea.Right - Width - 20;
            Top = SystemParameters.WorkArea.Top + 80;
        }

        private void SavePlace()
        {
            if (WindowState != WindowState.Normal || ActualWidth < 1) return;
            lock (watcher.Store)
            {
                watcher.Store.PanelBounds = new[] { Left, Top, ActualWidth, ActualHeight };
                watcher.Store.Save();
            }
        }

        // Apres chaque lecture de l'atelier : Suivi et Analyse se mettent a jour ; les onglets de saisie attendent
        // que tu aies fini d'ecrire.
        public void Refresh()
        {
            if (tab == 0 || tab == 4 || (tab != 3 && !IsKeyboardFocusWithin)) Rebuild();
        }

        private void Rebuild()
        {
            for (int i = 0; i < tabButtons.Count; i++)
                tabButtons[i].Foreground = Ui.Paint(i == tab ? Ui.ColAccent : Ui.ColMuted);
            body.Children.Clear();
            ForgeSession session = watcher.Session;
            if (tab == 3) { BuildSimulate(session); return; }
            if (session == null || session.Panel == null)
            {
                body.Children.Add(Section("Aucun atelier lu pour l'instant."));
                body.Children.Add(Hint("Ouvre l'atelier de forgemagie dans la fenêtre Dofus au premier plan : l'objet est reconnu et "
                    + "une fenêtre transparente encadre la ligne et la rune conseillées."));
                if (tab == 1) AddDefaultMargin(watcher.Store);
                return;
            }
            body.Children.Add(Ui.Text(session.ItemLabel, 17, true, Ui.ColText));
            switch (tab)
            {
                case 0: BuildFollow(session); break;
                case 1: BuildGoals(session); break;
                case 2: BuildStock(session); break;
                default: BuildAnalysis(session); break;
            }
        }

        // ---------- Suivi ----------

        private void BuildFollow(ForgeSession session)
        {
            ForgeStore store = watcher.Store;
            Advice advice = session.LastAdvice;
            if (advice != null)
            {
                StackPanel card = new StackPanel();
                string kind = advice.Rune == null ? "Conseil" : advice.Safe ? "Prochaine rune · sûre" : advice.LossTolerable ? "Prochaine rune · perte tolérable" : "Prochaine rune · risquée";
                if (advice.Phase.Length > 0) kind += " · " + (advice.Phase == "tampon" ? "tampon" : advice.Phase == "remise" ? "remise" : advice.Phase == "reliquat_restant" ? "reliquat restant" : "exo obtenue");
                if (advice.Strategy == "optimisee") kind += " · optimisé";
                card.Children.Add(Ui.Text(kind, 12, true, advice.Safe ? Ui.ColAccent : Ui.ColWarning));
                if (advice.Rune != null)
                {
                    card.Children.Add(Ui.Text(advice.Title, 18, true, "#f2c94c"));
                    card.Children.Add(Ui.Text(advice.Chances + " (± " + Chances.Percent(advice.ChanceMargin) + ") · poids " + ForgeAdvisor.Number(advice.Weight)
                        + (advice.Stock >= 0 ? " · " + advice.Stock + " en stock" : ""), 13, true, Ui.ColText));
                }
                card.Children.Add(Colored(advice.StatusText, Ui.ColText));
                if (advice.Reason.Length > 0) card.Children.Add(Hint(advice.Reason));
                foreach (string warning in advice.Warnings) card.Children.Add(Colored("⚠ " + warning, Ui.ColWarning));
                foreach (string note in advice.ExoNotes) card.Children.Add(Hint("Exo · " + note));
                if (advice.Plan.Count > 0)
                    card.Children.Add(Hint("Plan (tant que les runes restent sûres ou à perte tolérable) : " + string.Join(", ", advice.Plan.ToArray())
                        + " · ≈ " + Math.Ceiling(advice.PlanPasses) + " passes espérées" + (advice.PlanCost > 0 ? " · coût espéré ≈ " + ForgeAdvisor.Kamas(advice.PlanCost) : "")
                        + " · reliquat à dépenser pour finir le jet : " + ForgeAdvisor.Number(advice.PlanNeed)));
                body.Children.Add(new Border
                {
                    Background = Ui.Paint(Ui.ColDeep), BorderBrush = Ui.Paint("#f2c94c"), BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(8), Padding = new Thickness(12, 10, 12, 10), Margin = new Thickness(0, 10, 0, 6), Child = card,
                });
            }

            Button copy = Ui.MakeButton("Nouvel exemplaire", false, delegate { watcher.NewCopy(); Rebuild(); });
            copy.HorizontalAlignment = HorizontalAlignment.Left;
            copy.Margin = new Thickness(0, 4, 0, 4);
            Ui.SetTip(copy, "Même objet, nouvel exemplaire : nouvelle session (passes, coûts, séries d'échecs) ; le bilan de la précédente est archivé.");
            body.Children.Add(copy);

            Chances? passe = ForgeModel.PassChances(session.Panel);
            double fill = ForgeModel.Fill(session.Panel);
            body.Children.Add(Section("Caractéristiques · reliquat " + (session.Panel.Reliquat.HasValue ? ForgeAdvisor.Number(session.Panel.Reliquat.Value) : "?")
                + " · poids " + ForgeAdvisor.Number(ForgeAdvisor.TotalWeight(session.Panel)) + (fill >= 0 ? " · rempli à " + Chances.Percent(fill) : "")));
            if (passe.HasValue) body.Children.Add(Hint("Chances d'une passe de jet à ce remplissage : " + passe.Value + "."));
            Grid grid = Columns(46, 46, 180, 70, 60, 150);
            AddRow(grid, 0, Head("Min"), Head("Max"), Head("Effet"), Head("Valeur"), Head("Cible"), Head("État"));
            ItemGoal goal;
            lock (store) goal = store.GoalFor(session.Item != null ? session.Item.Id : 0);
            int r = 1;
            foreach (ForgeLine line in session.Panel.Lines)
            {
                if (line.Effect == null) { AddRow(grid, r++, Cell(""), Cell(""), Colored(line.Label + " (inconnue)", Ui.ColWarning), Cell(line.Value.ToString()), Cell(""), Cell("")); continue; }
                LineGoal lineGoal = ForgeAdvisor.GoalOf(goal, line);
                int target = ForgeAdvisor.TargetOf(lineGoal, line), margin = ForgeAdvisor.MarginOf(lineGoal, line, store);
                string state;
                string color = Ui.ColText;
                if (goal.ExoList.Contains(line.Effect.Id)) { state = "exo visée"; color = Ui.ColAccent; }
                else if (lineGoal.Role == LineRole.Sacrifice) { state = "sacrifiable"; color = Ui.ColMuted; }
                else if (lineGoal.Role == LineRole.Ignore) { state = "ignorée"; color = Ui.ColMuted; }
                else if (ForgeAdvisor.IsMalus(line)) { state = "malus"; color = Ui.ColMuted; }
                else if (line.Value >= target - margin) { state = line.Value >= target ? "OK" : "OK (" + (line.Value - target) + ")"; color = Ui.ColAccent; }
                else state = "manque " + (target - line.Value);
                if (line.HiddenFromView) state += " · hors vue";
                if (session.Blocked.Contains(line.Effect.Id)) state += " · refusée";
                bool advised = advice != null && advice.Line != null && advice.Line.Effect != null && advice.Line.Effect.Id == line.Effect.Id;
                TextBlock name = Colored(line.Effect.Name + (line.Modif.HasValue ? "  (" + (line.Modif.Value > 0 ? "+" : "") + line.Modif.Value + ")" : ""), advised ? "#f2c94c" : Ui.ColText);
                if (advised) name.FontWeight = FontWeights.Bold;
                AddRow(grid, r++, Cell(line.Max == 0 ? "-" : line.Min.ToString()), Cell(line.Max == 0 ? "-" : line.Max.ToString()), name,
                    Cell(line.Value + (line.Percent ? " %" : "")), Cell(target + (lineGoal.Over > 0 ? " +" + lineGoal.Over : "")), Colored(state, color));
                // vue_chances : chances SC / SN / EC de chaque rune de la ligne (Ba, Pa, Ra), estimations mesurées, pas la formule du jeu.
                List<string> per = new List<string>();
                foreach (ForgeCatalog.Rune rune in ForgeAdvisor.RunesOf(ForgeCatalog.Instance, line.Effect.Id))
                {
                    Chances ch = ForgeModel.LineChances(session, line, rune.Bonus, line.Value);
                    int stock = store.StockOf(rune.Id);
                    per.Add(ForgeAdvisor.ShortName(rune) + " " + Chances.Percent(ch.Critical) + " / " + Chances.Percent(ch.Neutral) + " / " + Chances.Percent(ch.Failure)
                        + (stock >= 0 ? " (" + stock + ")" : ""));
                }
                if (per.Count > 0)
                {
                    TextBlock detail = Hint(string.Join("  ·  ", per.ToArray()));
                    detail.FontSize = 11;
                    detail.Margin = new Thickness(2, 0, 2, 4);
                    grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                    Grid.SetRow(detail, r++);
                    Grid.SetColumn(detail, 2);
                    Grid.SetColumnSpan(detail, 4);
                    grid.Children.Add(detail);
                }
            }
            body.Children.Add(grid);
            if (session.Passes.Count > 0)
            {
                ForgePass last = session.Passes[session.Passes.Count - 1];
                body.Children.Add(Hint("Dernière passe : " + OutcomeName(last.Outcome) + " · " + (last.Rune != null ? ForgeAdvisor.ShortName(last.Rune) : "?")
                    + (last.Estimated ? " (estimée)" : "") + " · " + last.Detail));
            }
        }

        // ---------- Objectif ----------

        private void BuildGoals(ForgeSession session)
        {
            ForgeStore store = watcher.Store;
            ItemGoal goal;
            lock (store) goal = store.GoalFor(session.Item != null ? session.Item.Id : 0);
            body.Children.Add(Hint("Cible vide : maximum de la ligne. Marge : points sous la cible acceptés (« presque parfait »). Over : points voulus "
                + "au-dessus du maximum, tentés une fois le jet presque parfait (plafond 101 de poids). Tampon : valeur à garder sur une ligne "
                + "sacrifiable. Priorité : 1 = travaillée en premier. Max : limite facultative (stratégie optimisée). Rôle « sacrifiable » : source "
                + "de reliquat, jamais visée (PA, PM, Invocation par défaut, sauf ligne d'origine de l'objet). Tes réglages par ligne (priorité, "
                + "marge, rôle, tampon) sont retenus pour les prochains objets."));
            Grid grid = Columns(150, 64, 52, 46, 46, 46, 46, 50, 140);
            AddRow(grid, 0, Head("Ligne"), Head("Actuel"), Head("Cible"), Head("Marge"), Head("Over"), Head("Tampon"), Head("Prio."), Head("Max"), Head("Rôle"));
            int r = 1;
            foreach (ForgeLine line in session.Panel.Lines)
            {
                if (line.Effect == null) continue;
                ForgeLine current = line;
                LineGoal lineGoal = ForgeAdvisor.GoalOf(goal, line);
                TextBox target = Field(lineGoal.Target != 0 ? lineGoal.Target.ToString() : "", "max " + line.Max);
                TextBox margin = Field(lineGoal.Margin >= 0 ? lineGoal.Margin.ToString() : "", ForgeAdvisor.MarginOf(lineGoal, line, store).ToString());
                TextBox over = Field(lineGoal.Over > 0 ? lineGoal.Over.ToString() : "", "0");
                TextBox tampon = Field(lineGoal.Tampon >= 0 ? lineGoal.Tampon.ToString() : "", "défaut");
                TextBox priority = Field(lineGoal.Priority > 0 ? lineGoal.Priority.ToString() : "", "aucune");
                TextBox maximum = Field(lineGoal.Maximum > 0 ? lineGoal.Maximum.ToString() : "", "aucun");
                ComboBox role = new ComboBox { Margin = new Thickness(2) };
                role.Items.Add("À monter");
                role.Items.Add("Sacrifiable");
                role.Items.Add("Ignorée");
                role.SelectedIndex = (int)lineGoal.Role;
                Action save = delegate
                {
                    lock (store)
                    {
                        store.SetLine(goal, current.Effect.Id, new LineGoal
                        {
                            Target = ParseInt(target.Text, 0), Margin = ParseInt(margin.Text, -1), Role = (LineRole)Math.Max(0, role.SelectedIndex),
                            Over = Math.Max(0, ParseInt(over.Text, 0)), Tampon = ParseInt(tampon.Text, -1), Priority = Math.Max(0, Math.Min(99, ParseInt(priority.Text, 0))),
                            Maximum = Math.Max(0, ParseInt(maximum.Text, 0)),
                        });
                        store.Save();
                    }
                };
                foreach (TextBox box in new[] { target, margin, over, tampon, priority, maximum }) box.LostFocus += delegate { save(); };
                role.SelectionChanged += delegate { save(); };
                string name = line.Effect.Name + (ForgeAdvisor.IsExoLine(line) ? " (exo)" : ForgeAdvisor.IsBaseLine(line) ? " (origine)" : "");
                AddRow(grid, r++, Cell(name), Cell(line.Value + " / " + line.Max), target, margin, over, tampon, priority, maximum, role);
            }
            body.Children.Add(grid);

            // Exos visees (plusieurs = alternatives si « une seule exo »), valeur visee et chance estimee par tentative.
            body.Children.Add(Section("Exo"));
            Grid exos = Columns(200, 70, 90);
            AddRow(exos, 0, Head("Exo visée"), Head("Valeur"), Head("Chance %"));
            int e = 1;
            foreach (ForgeAdvisor.ExoChoice choice in ForgeAdvisor.ExoChoices)
            {
                ForgeAdvisor.ExoChoice current = choice;
                System.Windows.Controls.Primitives.ToggleButton check = Ui.MakeCheck(choice.Name, goal.ExoList.Contains(choice.Effect), delegate(bool on)
                {
                    lock (store)
                    {
                        if (on && !goal.ExoList.Contains(current.Effect)) goal.ExoList.Add(current.Effect);
                        if (!on) goal.ExoList.Remove(current.Effect);
                        store.Save();
                    }
                });
                int t;
                double ch;
                TextBox value = Field(goal.ExoTargets.TryGetValue(choice.Effect, out t) ? t.ToString() : "", "1");
                TextBox chance = Field(goal.ExoChances.TryGetValue(choice.Effect, out ch) ? (ch * 100).ToString("0.###", CultureInfo.InvariantCulture) : "",
                    choice.Chance.HasValue ? (choice.Chance.Value * 100).ToString("0.###", CultureInfo.InvariantCulture) + " (guides)" : "à toi");
                value.LostFocus += delegate { lock (store) { int v = ParseInt(value.Text, 0); if (v >= 1) goal.ExoTargets[current.Effect] = Math.Min(10, v); else goal.ExoTargets.Remove(current.Effect); store.Save(); } };
                chance.LostFocus += delegate
                {
                    lock (store)
                    {
                        double v;
                        if (double.TryParse(chance.Text.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out v) && v > 0) goal.ExoChances[current.Effect] = Math.Min(1, v / 100);
                        else goal.ExoChances.Remove(current.Effect);
                        store.Save();
                    }
                };
                AddRow(exos, e++, check, value, chance);
            }
            body.Children.Add(exos);

            body.Children.Add(Section("Réglages communs"));
            AddCheck("Plusieurs exos cochées = alternatives (dès que l'une est obtenue, on arrête)", store.SingleExo, v => store.SingleExo = v);
            AddCheck("Remonter d'abord les lignes sacrifiables restées à 0 (tampon)", store.EmptyFirst, v => store.EmptyFirst = v);
            AddCheck("Mode économie : à chance égale, la rune la moins chère par point gagné", store.Economy, v => store.Economy = v);
            AddCheck("Remise forcée d'une ligne d'origine (PA, PM, PO) au presque parfait, même risquée", store.ForceBaseRestore, v => store.ForceBaseRestore = v);
            AddCheck("Stratégie optimisée (meilleure chance par kamas ; prix des runes nécessaires, sinon conseil habituel)", store.Strategy == "optimisee",
                v => store.Strategy = v ? "optimisee" : "conseil");
            AddNumber("Tolérance de perte (% du poids de l'objet risqué avec une rune plus lourde que le reliquat ; 0 = runes sûres seulement)", store.Tolerance.ToString(),
                text => store.Tolerance = Math.Max(0, Math.Min(50, ParseInt(text, 15))));
            AddNumber("Réserve d'exo (tentatives sûres gardées tant que le jet monte)", store.ReserveExo.ToString(), text => store.ReserveExo = Math.Max(0, Math.Min(50, ParseInt(text, 0))));
            AddNumber("Chance d'exo par défaut (% par tentative, ton estimation)", (store.ChanceExo * 100).ToString("0.###", CultureInfo.InvariantCulture), text =>
            {
                double v;
                if (double.TryParse(text.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out v) && v > 0) store.ChanceExo = Math.Max(0.0001, Math.Min(1, v / 100));
            });
            AddNumber("Marge par défaut (plafonnée au quart de la cible)", store.DefaultMargin.ToString(), text => store.DefaultMargin = Math.Max(0, Math.Min(5, ParseInt(text, 1))));
        }

        private void AddCheck(string label, bool value, Action<bool> set)
        {
            ForgeStore store = watcher.Store;
            System.Windows.Controls.Primitives.ToggleButton check = Ui.MakeCheck(label, value, delegate(bool on) { lock (store) { set(on); store.Save(); } });
            check.Margin = new Thickness(0, 2, 0, 6);
            body.Children.Add(check);
        }

        private void AddNumber(string label, string value, Action<string> set)
        {
            ForgeStore store = watcher.Store;
            DockPanel row = new DockPanel { Margin = new Thickness(0, 2, 0, 6) };
            TextBox field = Field(value, "");
            field.Width = 70;
            DockPanel.SetDock(field, Dock.Right);
            row.Children.Add(field);
            row.Children.Add(Colored(label, Ui.ColText));
            field.LostFocus += delegate { lock (store) { set(field.Text); store.Save(); } };
            body.Children.Add(row);
        }

        private void AddDefaultMargin(ForgeStore store)
        {
            AddNumber("Marge par défaut (plafonnée au quart de la cible)", store.DefaultMargin.ToString(), text => store.DefaultMargin = Math.Max(0, Math.Min(5, ParseInt(text, 1))));
        }

        // ---------- Stock et couts ----------

        private void BuildStock(ForgeSession session)
        {
            ForgeStore store = watcher.Store;
            body.Children.Add(Hint("Stock et prix se remplissent tout seuls quand tu survoles une rune du tableau (bulle d'info du jeu : "
                + "quantité en inventaire et prix moyen) ; tu peux aussi les saisir. Le stock se décompte à chaque passe (rune estimée "
                + "sur un échec) ; une rune à 0 n'est plus conseillée. Avec les prix, la taille de rune est choisie au coût par point."));
            List<int> effects = new List<int>();
            foreach (ForgeLine line in session.Panel.Lines) if (line.Effect != null) effects.Add(line.Effect.Id);
            foreach (int id in ForgeAdvisor.ExoEffects) if (!effects.Contains(id)) effects.Add(id);
            Grid grid = Columns(170, 100, 110, 160);
            AddRow(grid, 0, Head("Rune"), Head("Stock"), Head("Prix (k)"), Head("Coût par réussite"));
            int r = 1;
            foreach (int effect in effects)
            {
                foreach (ForgeCatalog.Rune rune in ForgeCatalog.Instance.RunesFor(effect))
                {
                    ForgeCatalog.Rune current = rune;
                    int stock;
                    long price;
                    lock (store) { stock = store.StockOf(rune.Id); price = store.Price(rune.Id); }
                    TextBox stockField = Field(stock >= 0 ? stock.ToString() : "", "inconnu");
                    TextBox priceField = Field(price > 0 ? price.ToString() : "", "");
                    stockField.LostFocus += delegate
                    {
                        lock (store)
                        {
                            int value = ParseInt(stockField.Text, -1);
                            if (value >= 0) store.Stock[current.Id] = value; else store.Stock.Remove(current.Id);
                            store.Save();
                        }
                    };
                    priceField.LostFocus += delegate
                    {
                        lock (store)
                        {
                            long value = ParseLong(priceField.Text);
                            if (value > 0) store.Prices[current.Id] = value; else store.Prices.Remove(current.Id);
                            store.Save();
                        }
                    };
                    // Cout par reussite sur la ligne de l'objet (chances apprises), si le prix est connu.
                    string cost = "";
                    ForgeLine line = session.Panel.Lines.Find(delegate(ForgeLine l) { return l.Effect != null && l.Effect.Id == current.Effect; });
                    if (price > 0 && line != null)
                    {
                        Chances c = ForgeModel.Learned(session.Panel.Lines, line, rune.Bonus, store, session);
                        if (c.Success > 0) cost = ForgeAdvisor.Kamas((long)(price / c.Success));
                    }
                    AddRow(grid, r++, Cell(ForgeAdvisor.ShortName(rune) + " (+" + rune.Bonus + ")"), stockField, priceField, Cell(cost));
                }
            }
            body.Children.Add(grid);
            // Liste de courses (courses.py) : runes du plan en cours (rune conseillee + suite, sans echec) comparees au stock.
            Advice plan = session.LastAdvice;
            if (plan != null && plan.Rune != null)
            {
                Dictionary<string, int> needs = new Dictionary<string, int>();
                List<string> names = new List<string> { ForgeAdvisor.ShortName(plan.Rune) };
                if (plan.Plan.Count > 0) names = plan.Plan;
                foreach (string name in names) { int n; needs.TryGetValue(name, out n); needs[name] = n + 1; }
                List<string> buy = new List<string>();
                foreach (KeyValuePair<string, int> need in needs)
                {
                    ForgeCatalog.Rune rune = ForgeCatalog.Instance.Runes.Find(r => ForgeAdvisor.ShortName(r) == need.Key);
                    int stock = rune != null ? store.StockOf(rune.Id) : -1;
                    int missing = stock < 0 ? need.Value : Math.Max(0, need.Value - stock);
                    if (missing > 0) buy.Add(missing + " × " + (rune != null ? rune.Name : need.Key) + (stock < 0 ? " (stock inconnu)" : ""));
                }
                body.Children.Add(Section("Liste de courses (plan en cours, sans échec)"));
                body.Children.Add(buy.Count > 0 ? Cell(string.Join(" · ", buy.ToArray())) : Hint("Ton stock couvre le plan en cours."));
                body.Children.Add(Hint("Nom à coller dans la recherche de l'hôtel de vente : le nom de la rune tel qu'affiché ci-dessus."));
            }
            body.Children.Add(Section("Session"));
            body.Children.Add(Cell(session.Passes.Count + " passe(s) · dépensé " + ForgeAdvisor.Kamas(session.Spent(store)) + " (runes sans prix non comptées)."));
            if (session.LastAdvice != null && session.LastAdvice.PlanCost > 0)
                body.Children.Add(Cell("Pour finir le jet : ≈ " + ForgeAdvisor.Kamas(session.LastAdvice.PlanCost) + " espérés."));
        }

        // ---------- Analyse ----------

        private void BuildAnalysis(ForgeSession session)
        {
            ForgeStore store = watcher.Store;
            body.Children.Add(Section(session.Passes.Count + " passe(s) : " + session.Count(Outcome.Critical) + " SC · "
                + session.Count(Outcome.Neutral) + " SN · " + session.Count(Outcome.Failure) + " EC"));
            for (int i = session.Passes.Count - 1; i >= Math.Max(0, session.Passes.Count - 25); i--)
            {
                ForgePass pass = session.Passes[i];
                body.Children.Add(Hint(pass.At.ToString("HH:mm:ss") + " · " + OutcomeName(pass.Outcome) + " · "
                    + (pass.Rune != null ? ForgeAdvisor.ShortName(pass.Rune) : "?") + (pass.Estimated ? " (estimée)" : "") + " · " + pass.Detail
                    + " · reliquat " + Num(pass.ReliquatBefore) + " → " + Num(pass.ReliquatAfter)));
            }

            body.Children.Add(Section("Chances apprises sur cet objet"));
            body.Children.Add(Hint("Conseil habituel : modèle par position de la ligne (18 155 passes), corrigé en direct par les passes de cet objet "
                + "(par ligne, par rune et par tranche de 5 %, avec l'équivalent de 8 passes du modèle), puis par un décalage propre à l'objet. "
                + "Un échec dont la rune n'est pas reconnue est partagé entre la rune conseillée et la rune de la passe d'avant. Stratégie "
                + "optimisée : formule théorique des guides (poids de la rune, valeur ÷ bonus, qualité de l'objet, over, niveau)."));
            if (session.LastAdvice != null && session.LastAdvice.Rune != null && session.LastAdvice.Line != null)
                body.Children.Add(Cell("Rune conseillée : " + session.LastAdvice.Seen + " passe(s) vue(s) à ce niveau sur cet objet ; incertitude ± "
                    + Chances.Percent(session.LastAdvice.ChanceMargin) + "."));
            List<string> series = new List<string>();
            foreach (KeyValuePair<int, int[]> entry in session.Series)
            {
                ForgeCatalog.Effect effect;
                if (ForgeCatalog.Instance.Effects.TryGetValue(entry.Key, out effect)) series.Add(effect.Name + " : " + entry.Value[1] + " échec(s) de suite à " + entry.Value[0]);
            }
            if (series.Count > 0) body.Children.Add(Hint("Séries d'échecs : " + string.Join(" · ", series.ToArray()) + " (à 3, la ligne est laissée si elle est proche de sa cible)."));

            // Observation (observation.py) : issues par tranche de remplissage ; tes passes affinent les chances par defaut.
            body.Children.Add(Section("Observation : chances d'une passe selon le remplissage de l'objet"));
            Grid obs = Columns(120, 70, 170, 170);
            AddRow(obs, 0, Head("Remplissage"), Head("Passes"), Head("Par défaut"), Head("Affinées (tes passes)"));
            string[] labels = { "sous 65 %", "65 à 80 %", "80 à 90 %", "90 % et plus" };
            for (int i = 0; i < ForgeModel.FillSlices.Length; i++)
            {
                int[] c;
                lock (store) store.ObservedFill.TryGetValue(i, out c);
                int n = c != null ? c[0] + c[1] + c[2] : 0;
                AddRow(obs, i + 1, Cell(labels[i]), Cell(n.ToString()), Cell(Short(ForgeModel.DefaultSlice(i))), Cell(Short(ForgeModel.Slice(i))));
            }
            body.Children.Add(obs);
            body.Children.Add(Hint("Les valeurs par défaut comptent comme " + ForgeModel.ObservationPrior + " passes par tranche."));

            List<string> puits = new List<string>();
            lock (store)
            {
                foreach (KeyValuePair<int, int> loss in store.LossLines.OrderByDescending(k => k.Value).Take(8))
                {
                    ForgeCatalog.Effect effect;
                    if (ForgeCatalog.Instance.Effects.TryGetValue(loss.Key, out effect)) puits.Add(effect.Name + " " + loss.Value);
                }
            }
            if (puits.Count > 0) body.Children.Add(Hint("Lignes qui ont perdu des points (puits) : " + string.Join(" · ", puits.ToArray()) + " ; poids perdu en tout : " + ForgeAdvisor.Number(store.LossWeight) + "."));

            // Bilan d'optimisation (optimisation.py) : reussite par rune, conseils suivis.
            body.Children.Add(Section("Bilan des runes passées (toutes tes sessions)"));
            Grid bilan = Columns(150, 60, 190, 100);
            AddRow(bilan, 0, Head("Rune"), Head("Passes"), Head("SC / SN / EC"), Head("Conseillée"));
            int row = 1, total = 0, followed = 0;
            lock (store)
            {
                foreach (KeyValuePair<int, int[]> entry in store.RuneStats.OrderByDescending(k => k.Value[4]).Take(15))
                {
                    ForgeCatalog.Rune rune = ForgeCatalog.Instance.Runes.Find(r => r.Id == entry.Key);
                    if (rune == null) continue;
                    int[] v = entry.Value;
                    double n = Math.Max(1, v[4]);
                    AddRow(bilan, row++, Cell(ForgeAdvisor.ShortName(rune)), Cell(v[4].ToString()),
                        Cell(Chances.Percent(v[0] / n) + " / " + Chances.Percent(v[1] / n) + " / " + Chances.Percent(v[2] / n)), Cell(Chances.Percent(v[3] / n)));
                }
                foreach (int[] v in store.RuneStats.Values) { total += v[4]; followed += v[3]; }
            }
            if (row == 1) body.Children.Add(Hint("Pas encore de rune passée."));
            else
            {
                body.Children.Add(bilan);
                body.Children.Add(Hint("Conseils suivis : " + Chances.Percent(followed / (double)Math.Max(1, total)) + " des " + total + " runes passées. Registre détaillé : forgemagie-registre.jsonl."));
            }
            body.Children.Add(Section("Icônes de runes"));
            body.Children.Add(Hint(RuneIcons.LearnedSummary()));
        }

        // ---------- Simuler ----------

        private readonly TextBlock simulation = new TextBlock();
        private ForgeCatalog.Item simulated;

        private void BuildSimulate(ForgeSession session)
        {
            ForgeStore store = watcher.Store;
            body.Children.Add(Ui.Text("Simulations", 17, true, Ui.ColText));
            body.Children.Add(Hint("Le conseil est rejoué sur une copie de l'objet : à chaque passe l'issue est tirée avec les chances de la ligne, la loi du "
                + "puits est appliquée et les pertes tombent sur des lignes tirées au hasard (ligne en over bien plus souvent, PA / PM / PO de base "
                + "rarement). Estimations, pas des promesses."));
            simulation.TextWrapping = TextWrapping.Wrap;
            simulation.Foreground = Ui.Paint(Ui.ColText);
            simulation.Margin = new Thickness(0, 8, 0, 8);
            WrapPanel buttons = new WrapPanel();
            if (session != null && session.Panel != null)
            {
                ItemGoal goal;
                lock (store) goal = store.GoalFor(session.Item != null ? session.Item.Id : 0);
                ForgePanel panel = ForgeSimulation.Copy(session.Panel);
                buttons.Children.Add(SimButton("Estimer l'objet en cours", () => ForgeSimulation.Compare(panel, goal, store, session)));
                buttons.Children.Add(SimButton("Coût jusqu'à l'exo", () => ForgeSimulation.CostToExo(panel, goal, store, session)));
            }
            body.Children.Add(buttons);

            body.Children.Add(Section("Objet neuf (catalogue)"));
            body.Children.Add(Hint("Un objet neuf = chaque ligne tirée au hasard entre son min et son max (jet de craft supposé uniforme, non vérifié), reliquat 0."));
            TextBox search = Field("", "nom de l'objet");
            search.Width = 260;
            search.HorizontalAlignment = HorizontalAlignment.Left;
            StackPanel results = new StackPanel();
            search.TextChanged += delegate
            {
                results.Children.Clear();
                string key = ForgeCatalog.LabelKey(search.Text, false);
                if (key.Length < 3) return;
                foreach (ForgeCatalog.Item item in ForgeCatalog.Instance.Items.Where(i => ForgeCatalog.LabelKey(i.Name, false).Contains(key)).Take(8))
                {
                    ForgeCatalog.Item current = item;
                    Button pick = Ui.MakeFlat(item.Name + " (niv. " + item.Level + ", " + item.Type + ")", delegate { simulated = current; Run(() => SimulateNew(current)); });
                    pick.HorizontalAlignment = HorizontalAlignment.Left;
                    results.Children.Add(pick);
                }
            };
            body.Children.Add(search);
            body.Children.Add(results);
            body.Children.Add(simulation);
        }

        private string SimulateNew(ForgeCatalog.Item item)
        {
            ForgeStore store = watcher.Store;
            ItemGoal goal;
            lock (store) goal = store.GoalFor(item.Id);
            return item.Name + " (niv. " + item.Level + ") neuf : " + ForgeSimulation.Text(ForgeSimulation.RunNew(item, goal, store, 40, 300));
        }

        private Button SimButton(string label, Func<string> work)
        {
            Button button = Ui.MakeButton(label, false, delegate { Run(work); });
            button.Margin = new Thickness(0, 0, 8, 6);
            return button;
        }

        // Calcul en tache de fond (quelques secondes au plus) : le panneau reste utilisable.
        private void Run(Func<string> work)
        {
            simulation.Text = "Simulation en cours…";
            System.Threading.Tasks.Task.Run(delegate
            {
                string text;
                try { text = work(); }
                catch (Exception ex) { text = "Simulation impossible : " + ex.Message; }
                Dispatcher.BeginInvoke(new Action(delegate { simulation.Text = text; }));
            });
        }

        // ---------- Elements ----------

        private static string Short(Chances c)
        {
            return Chances.Percent(c.Critical) + " / " + Chances.Percent(c.Neutral) + " / " + Chances.Percent(c.Failure);
        }

        private static string Num(double? value)
        {
            return value.HasValue ? ForgeAdvisor.Number(value.Value) : "?";
        }

        private static string OutcomeName(Outcome outcome)
        {
            return outcome == Outcome.Critical ? "SC" : outcome == Outcome.Neutral ? "SN" : "EC";
        }

        private static Grid Columns(params double[] widths)
        {
            Grid grid = new Grid();
            foreach (double width in widths) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(width) });
            return grid;
        }

        private static void AddRow(Grid grid, int row, params FrameworkElement[] cells)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            for (int c = 0; c < cells.Length; c++)
            {
                Grid.SetRow(cells[c], row);
                Grid.SetColumn(cells[c], c);
                grid.Children.Add(cells[c]);
            }
        }

        private static TextBlock Head(string text)
        {
            TextBlock block = Ui.Text(text, 11, true, Ui.ColMuted);
            block.Margin = new Thickness(2, 0, 2, 4);
            return block;
        }

        private static TextBlock Cell(string text)
        {
            return Colored(text, Ui.ColText);
        }

        private static TextBlock Colored(string text, string color)
        {
            TextBlock block = Ui.Text(text, 13, false, color);
            block.TextWrapping = TextWrapping.Wrap;
            block.VerticalAlignment = VerticalAlignment.Center;
            block.Margin = new Thickness(2, 3, 2, 3);
            return block;
        }

        private static TextBlock Section(string text)
        {
            TextBlock block = Ui.Text(text, 14, true, Ui.ColText);
            block.Margin = new Thickness(0, 14, 0, 6);
            return block;
        }

        private static TextBlock Hint(string text)
        {
            TextBlock block = Ui.Text(text, 12, false, Ui.ColMuted);
            block.TextWrapping = TextWrapping.Wrap;
            block.Margin = new Thickness(0, 2, 0, 2);
            return block;
        }

        private static TextBox Field(string text, string placeholder)
        {
            TextBox box = new TextBox
            {
                Text = text,
                Margin = new Thickness(2),
                Padding = new Thickness(4, 3, 4, 3),
                Background = Ui.Paint(Ui.ColField),
                Foreground = Ui.Paint(Ui.ColText),
                CaretBrush = Ui.Paint(Ui.ColText),
                BorderBrush = Ui.Paint(Ui.ColLine),
            };
            if (placeholder.Length > 0) box.ToolTip = "Vide : " + placeholder;
            return box;
        }

        private static int ParseInt(string text, int fallback)
        {
            int value;
            return int.TryParse((text ?? "").Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value) ? value : fallback;
        }

        private static long ParseLong(string text)
        {
            long value;
            return long.TryParse((text ?? "").Replace(" ", "").Replace(" ", "").Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value) ? value : 0;
        }
    }
}
