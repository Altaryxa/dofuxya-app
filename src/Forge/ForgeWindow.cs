using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace DofuxyaManager.Forge
{
    // Reglages de l'assistant de forgemagie pour l'objet en cours : objectif de chaque ligne (cible, marge, role),
    // exo, prix des runes ; bilan de la session (passes, issues, kamas) et plan. Ouverte depuis l'onglet Options.
    internal sealed class ForgeWindow : Window
    {
        private readonly ForgeWatcher watcher;
        private readonly StackPanel body = new StackPanel();

        public ForgeWindow(ForgeWatcher watcher)
        {
            this.watcher = watcher;
            Title = "Dofuxya - forgemagie";
            Width = 560;
            Height = 640;
            Background = Ui.Paint(Ui.ColGround);
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            ScrollViewer scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = body };
            body.Margin = new Thickness(18);
            Content = scroll;
            Rebuild();
        }

        // Appele apres chaque lecture de l'atelier (fil de l'interface) : bilan et conseil a jour.
        public void Refresh()
        {
            if (!IsKeyboardFocusWithin) Rebuild();
        }

        private void Rebuild()
        {
            body.Children.Clear();
            ForgeSession session = watcher.Session;
            ForgeStore store = watcher.Store;
            body.Children.Add(Ui.Text("Assistant de forgemagie", 18, true, Ui.ColText));
            body.Children.Add(Hint("Ouvre l'atelier dans le jeu : l'objet est reconnu, et une fenêtre transparente encadre la ligne et la "
                + "rune conseillées. Réglages enregistrés par objet dans forgemagie.json ; journal des passes dans forgemagie.txt."));
            if (session == null || session.Panel == null)
            {
                body.Children.Add(Section("Aucun atelier lu pour l'instant."));
                AddDefaultMargin(store);
                return;
            }

            body.Children.Add(Section(session.ItemLabel));
            int itemId = session.Item != null ? session.Item.Id : 0;
            ItemGoal goal;
            lock (store) goal = store.GoalFor(itemId);

            // Objectif par ligne.
            Grid grid = new Grid();
            foreach (double width in new double[] { 170, 70, 70, 60, 150 }) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(width) });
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
                        LineGoal edited = new LineGoal { Target = ParseInt(target.Text, 0), Margin = ParseInt(margin.Text, -1), Role = (LineRole)Math.Max(0, role.SelectedIndex) };
                        goal.Lines[current.Effect.Id] = edited;
                        store.Save();
                    }
                };
                target.LostFocus += delegate { save(); };
                margin.LostFocus += delegate { save(); };
                role.SelectionChanged += delegate { save(); };
                AddRow(grid, r++, Cell(line.Effect.Name + (line.Max == 0 ? " (exo)" : "")), Cell(line.Value + " / " + line.Max), target, margin, role);
            }
            body.Children.Add(grid);

            // Exo.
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

            // Prix des runes de l'objet (et de l'exo).
            body.Children.Add(Section("Prix des runes (kamas l'unité)"));
            List<int> effects = new List<int>();
            foreach (ForgeLine line in session.Panel.Lines) if (line.Effect != null) effects.Add(line.Effect.Id);
            foreach (int id in exoIds) if (!effects.Contains(id)) effects.Add(id);
            WrapPanel prices = new WrapPanel();
            foreach (int effect in effects)
            {
                foreach (ForgeCatalog.Rune rune in ForgeCatalog.Instance.RunesFor(effect))
                {
                    ForgeCatalog.Rune current = rune;
                    StackPanel item = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 14, 2) };
                    TextBlock name = Ui.Text(ForgeAdvisor.ShortName(rune), 12, false, Ui.ColText);
                    name.Width = 90;
                    name.VerticalAlignment = VerticalAlignment.Center;
                    long price;
                    lock (store) price = store.Price(rune.Id);
                    TextBox field = Field(price > 0 ? price.ToString() : "", "");
                    field.Width = 80;
                    field.LostFocus += delegate
                    {
                        lock (store)
                        {
                            long value = ParseLong(field.Text);
                            if (value > 0) store.Prices[current.Id] = value; else store.Prices.Remove(current.Id);
                            store.Save();
                        }
                    };
                    item.Children.Add(name);
                    item.Children.Add(field);
                    prices.Children.Add(item);
                }
            }
            body.Children.Add(prices);

            // Bilan et conseil.
            body.Children.Add(Section("Session"));
            body.Children.Add(Cell(session.Passes.Count + " passe(s) : " + session.Count(Outcome.Critical) + " succès critique(s), "
                + session.Count(Outcome.Neutral) + " neutre(s), " + session.Count(Outcome.Failure) + " échec(s). Dépensé : "
                + ForgeAdvisor.Kamas(session.Spent(store)) + " (runes sans prix non comptées)."));
            for (int i = Math.Max(0, session.Passes.Count - 8); i < session.Passes.Count; i++)
            {
                ForgePass pass = session.Passes[i];
                string outcome = pass.Outcome == Outcome.Critical ? "SC" : pass.Outcome == Outcome.Neutral ? "SN" : "EC";
                body.Children.Add(Hint(pass.At.ToString("HH:mm:ss") + " · " + outcome + " · " + (pass.Rune != null ? ForgeAdvisor.ShortName(pass.Rune) : "?")
                    + (pass.Estimated ? " (estimée)" : "") + " · " + pass.Detail));
            }
            Advice advice = session.LastAdvice;
            if (advice != null)
            {
                body.Children.Add(Section("Conseil"));
                body.Children.Add(Cell(advice.Status));
                if (advice.Rune != null) body.Children.Add(Cell(advice.Title + " · " + advice.Chances));
                if (advice.Reason.Length > 0) body.Children.Add(Hint(advice.Reason));
                if (advice.Plan.Count > 0)
                    body.Children.Add(Hint("Plan (si tout réussit) : " + string.Join(", ", advice.Plan.ToArray())
                        + (advice.PlanCost > 0 ? " · coût espéré ≈ " + ForgeAdvisor.Kamas(advice.PlanCost) : "")));
            }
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
            TextBlock block = Ui.Text(text, 13, false, Ui.ColText);
            block.TextWrapping = TextWrapping.Wrap;
            block.VerticalAlignment = VerticalAlignment.Center;
            block.Margin = new Thickness(2, 3, 2, 3);
            return block;
        }

        private static TextBlock Section(string text)
        {
            TextBlock block = Ui.Text(text, 14, true, Ui.ColText);
            block.Margin = new Thickness(0, 16, 0, 6);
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
