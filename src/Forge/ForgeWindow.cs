using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace DofuxyaManager.Forge
{
    // Fenetre de l'assistant de forgemagie, en onglets : Suivi (prochaine rune, lignes et leur etat), Objectif (cible,
    // marge, role de chaque ligne, exo), Stock et couts (stock et prix des runes), Analyse (passes de la session,
    // taux observes et chances apprises). Ouverte depuis l'onglet Options ; reglages enregistres dans forgemagie.json.
    internal sealed class ForgeWindow : Window
    {
        private static readonly string[] Tabs = { "Suivi", "Objectif", "Stock et coûts", "Analyse" };
        private readonly ForgeWatcher watcher;
        private readonly StackPanel body = new StackPanel();
        private readonly List<Button> tabButtons = new List<Button>();
        private int tab;

        public ForgeWindow(ForgeWatcher watcher)
        {
            this.watcher = watcher;
            Title = "Dofuxya - forgemagie";
            Width = 600;
            Height = 700;
            Background = Ui.Paint(Ui.ColGround);
            WindowStartupLocation = WindowStartupLocation.CenterScreen;

            DockPanel root = new DockPanel();
            StackPanel bar = new StackPanel { Orientation = Orientation.Horizontal, Background = Ui.Paint(Ui.ColDeep) };
            for (int i = 0; i < Tabs.Length; i++)
            {
                int index = i;
                Button button = Ui.MakeFlat(Tabs[i], delegate { tab = index; Rebuild(); });
                button.FontSize = 14;
                button.Padding = new Thickness(14, 10, 14, 10);
                tabButtons.Add(button);
                bar.Children.Add(button);
            }
            DockPanel.SetDock(bar, Dock.Top);
            root.Children.Add(bar);
            body.Margin = new Thickness(18, 12, 18, 18);
            root.Children.Add(new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = body });
            Content = root;
            Rebuild();
        }

        // Apres chaque lecture de l'atelier : Suivi et Analyse se mettent a jour ; les onglets de saisie attendent
        // que tu aies fini d'ecrire.
        public void Refresh()
        {
            if (tab == 0 || tab == 3 || !IsKeyboardFocusWithin) Rebuild();
        }

        private void Rebuild()
        {
            for (int i = 0; i < tabButtons.Count; i++)
                tabButtons[i].Foreground = Ui.Paint(i == tab ? Ui.ColAccent : Ui.ColMuted);
            body.Children.Clear();
            ForgeSession session = watcher.Session;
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
                card.Children.Add(Ui.Text("Prochaine rune" + (advice.Rune != null ? (advice.Safe ? " · sûre" : " · risquée") : ""), 12, true, advice.Safe ? Ui.ColAccent : Ui.ColWarning));
                if (advice.Rune != null)
                {
                    card.Children.Add(Ui.Text(advice.Title, 18, true, "#f2c94c"));
                    card.Children.Add(Ui.Text(advice.Chances + " · poids " + ForgeAdvisor.Number(advice.Weight)
                        + (advice.Stock >= 0 ? " · " + advice.Stock + " en stock" : ""), 13, true, Ui.ColText));
                }
                card.Children.Add(Hint(advice.Status));
                if (advice.Reason.Length > 0) card.Children.Add(Hint(advice.Reason));
                foreach (string warning in advice.Warnings) card.Children.Add(Colored("⚠ " + warning, Ui.ColWarning));
                if (advice.Plan.Count > 0)
                    card.Children.Add(Hint("Plan (si tout réussit) : " + string.Join(", ", advice.Plan.ToArray())
                        + (advice.PlanCost > 0 ? " · coût espéré ≈ " + ForgeAdvisor.Kamas(advice.PlanCost) : "")));
                body.Children.Add(new Border
                {
                    Background = Ui.Paint(Ui.ColDeep), BorderBrush = Ui.Paint("#f2c94c"), BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(8), Padding = new Thickness(12, 10, 12, 10), Margin = new Thickness(0, 10, 0, 6), Child = card,
                });
            }

            body.Children.Add(Section("Caractéristiques · reliquat " + (session.Panel.Reliquat.HasValue ? ForgeAdvisor.Number(session.Panel.Reliquat.Value) : "?")));
            Grid grid = Columns(46, 46, 190, 70, 70, 120);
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
                if (lineGoal.Role == LineRole.Sacrifice) { state = "sacrifiable"; color = Ui.ColMuted; }
                else if (lineGoal.Role == LineRole.Ignore) { state = "ignorée"; color = Ui.ColMuted; }
                else if (line.Value >= target - margin) { state = line.Value >= target ? "OK" : "OK (" + (line.Value - target) + ")"; color = Ui.ColAccent; }
                else state = "manque " + (target - line.Value);
                bool advised = advice != null && advice.Line != null && advice.Line.Effect != null && advice.Line.Effect.Id == line.Effect.Id;
                TextBlock name = Colored(line.Effect.Name + (line.Modif.HasValue ? "  (" + (line.Modif.Value > 0 ? "+" : "") + line.Modif.Value + ")" : ""), advised ? "#f2c94c" : Ui.ColText);
                if (advised) name.FontWeight = FontWeights.Bold;
                AddRow(grid, r++, Cell(line.Max == 0 ? "-" : line.Min.ToString()), Cell(line.Max == 0 ? "-" : line.Max.ToString()), name,
                    Cell(line.Value + (line.Percent ? " %" : "")), Cell(target.ToString()), Colored(state, color));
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
            body.Children.Add(Hint("Cible vide : maximum de la ligne (une cible au-dessus du maximum vise un over). Marge : points sous la "
                + "cible acceptés. Sacrifiable : ligne qui peut baisser (source de reliquat), jamais visée. Enregistré pour cet objet."));
            Grid grid = Columns(190, 80, 70, 70, 170);
            AddRow(grid, 0, Head("Ligne"), Head("Actuel"), Head("Cible"), Head("Marge"), Head("Rôle"));
            int r = 1;
            foreach (ForgeLine line in session.Panel.Lines)
            {
                if (line.Effect == null) continue;
                ForgeLine current = line;
                LineGoal lineGoal = ForgeAdvisor.GoalOf(goal, line);
                TextBox target = Field(lineGoal.Target > 0 ? lineGoal.Target.ToString() : "", "max " + line.Max);
                TextBox margin = Field(lineGoal.Margin >= 0 ? lineGoal.Margin.ToString() : "", ForgeAdvisor.MarginOf(lineGoal, line, store).ToString());
                ComboBox role = new ComboBox { Margin = new Thickness(2) };
                role.Items.Add("À monter");
                role.Items.Add("Sacrifiable (reliquat)");
                role.Items.Add("Ignorée");
                role.SelectedIndex = (int)lineGoal.Role;
                Action save = delegate
                {
                    lock (store)
                    {
                        goal.Lines[current.Effect.Id] = new LineGoal { Target = ParseInt(target.Text, 0), Margin = ParseInt(margin.Text, -1), Role = (LineRole)Math.Max(0, role.SelectedIndex) };
                        store.Save();
                    }
                };
                target.LostFocus += delegate { save(); };
                margin.LostFocus += delegate { save(); };
                role.SelectionChanged += delegate { save(); };
                AddRow(grid, r++, Cell(line.Effect.Name + (line.Max == 0 ? " (exo)" : "")), Cell(line.Value + " / " + line.Max), target, margin, role);
            }
            body.Children.Add(grid);

            body.Children.Add(Section("Exo"));
            ComboBox exo = new ComboBox { Width = 220, HorizontalAlignment = HorizontalAlignment.Left };
            exo.Items.Add("Aucune");
            List<int> exoIds = new List<int>();
            foreach (int id in ForgeAdvisor.ExoEffects)
            {
                ForgeCatalog.Effect effect;
                if (!ForgeCatalog.Instance.Effects.TryGetValue(id, out effect)) continue;
                exoIds.Add(id);
                exo.Items.Add(effect.Name);
            }
            exo.SelectedIndex = goal.Exo > 0 ? exoIds.IndexOf(goal.Exo) + 1 : 0;
            exo.SelectionChanged += delegate
            {
                lock (store)
                {
                    goal.Exo = exo.SelectedIndex > 0 ? exoIds[exo.SelectedIndex - 1] : 0;
                    store.Save();
                }
            };
            body.Children.Add(exo);
            body.Children.Add(Hint("Une fois le jet presque parfait, l'assistant propose la rune d'exo (seul un succès critique la donne)."));
            AddDefaultMargin(store);
        }

        private void AddDefaultMargin(ForgeStore store)
        {
            body.Children.Add(Section("Marge par défaut"));
            TextBox field = Field(store.DefaultMargin.ToString(), "");
            field.Width = 60;
            field.HorizontalAlignment = HorizontalAlignment.Left;
            field.LostFocus += delegate
            {
                lock (store)
                {
                    store.DefaultMargin = Math.Max(0, ParseInt(field.Text, 1));
                    store.Save();
                }
            };
            body.Children.Add(field);
            body.Children.Add(Hint("Points sous la cible acceptés pour dire « presque parfait » (plafonnée au quart de la cible)."));
        }

        // ---------- Stock et couts ----------

        private void BuildStock(ForgeSession session)
        {
            ForgeStore store = watcher.Store;
            body.Children.Add(Hint("Stock : saisis ce que tu as ; il se décompte tout seul à chaque passe (rune estimée sur un échec). "
                + "Vide = inconnu. Une rune à 0 n'est plus conseillée. Prix : kamas l'unité, pour les coûts espérés et dépensés."));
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
                        Chances c = ForgeModel.Learned(line.Value, rune.Bonus, line.Max, store, session);
                        if (c.Success > 0) cost = ForgeAdvisor.Kamas((long)(price / c.Success));
                    }
                    AddRow(grid, r++, Cell(ForgeAdvisor.ShortName(rune) + " (+" + rune.Bonus + ")"), stockField, priceField, Cell(cost));
                }
            }
            body.Children.Add(grid);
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

            body.Children.Add(Section("Chances apprises (toutes tes sessions)"));
            body.Children.Add(Hint("Le modèle d'Assistant Forge (18 155 passes) est corrigé par tes passes observées, selon la position de la "
                + "ligne par rapport à son maximum."));
            Grid grid = Columns(170, 80, 160, 160);
            AddRow(grid, 0, Head("Position"), Head("Passes"), Head("Modèle"), Head("Appris"));
            string[] cases = { "f<80", "f80-95", "f>=95", "depasse" };
            string[] names = { "sous 80 % du max", "80 à 95 %", "95 % et plus", "dépasse le max" };
            int[] samples = { 10, 90, 98, 100 };
            for (int i = 0; i < cases.Length; i++)
            {
                int[] counts;
                lock (store) store.Observed.TryGetValue(cases[i], out counts);
                int n = counts != null ? counts[0] + counts[1] + counts[2] : 0;
                Chances model = ForgeModel.For(samples[i], 1, 100), learned;
                lock (store) learned = ForgeModel.Learned(samples[i], 1, 100, store, null);
                AddRow(grid, i + 1, Cell(names[i]), Cell(n.ToString()), Cell(Short(model)), Cell(Short(learned)));
            }
            body.Children.Add(grid);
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
