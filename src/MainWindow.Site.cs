using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace DofuxyaManager
{
    // Liaison avec le compte dofuxya.com (F-50), pour tous les joueurs et facultative : l'outil marche
    // pareil sans. Une fois lie, il lit les persos du compte (nom en vert, lien vers la fiche) et
    // peut rappeler chaque jour l'Almanax aux persos qui ne l'ont pas fait (option, desactivee par defaut).
    internal partial class MainWindow
    {
        // Persos du compte lie (Dofus et Retro). Plusieurs peuvent porter le meme nom (serveurs differents).
        private List<SiteCharacter> siteCharacters = new List<SiteCharacter>();
        // Choix « Ne pas relier » entre homonymes (GameWindow.SiteChoice, pour la connexion en cours).
        private const string NoLink = "aucun";
        private readonly DispatcherTimer siteTimer = new DispatcherTimer();
        private bool siteBusy;
        // Vrai quand la derniere lecture des persos n'a pas joint le site (reseau coupe, site arrete…).
        private bool siteUnreachable;
        private bool linking;
        private Button linkButton;
        private TextBlock linkText;
        // Action du prochain clic sur une bulle de la zone de notification (null : ouvrir l'outil).
        private Action balloonAction;

        private void StartSite()
        {
            if (tray != null)
            {
                tray.BalloonTipClicked += delegate
                {
                    Action action = balloonAction;
                    balloonAction = null;
                    if (action != null) action();
                };
                tray.BalloonTipClosed += delegate { balloonAction = null; };
            }
            // Toutes les 10 minutes : persos du site et, au premier passage du jour, l'Almanax.
            siteTimer.Interval = TimeSpan.FromMinutes(10);
            siteTimer.Tick += delegate { RefreshSite(true); };
            siteTimer.Start();
            DispatcherTimer first = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
            first.Tick += delegate
            {
                first.Stop();
                RefreshSite(true);
            };
            first.Start();
        }

        // Relit les persos du compte lie et, si besoin, l'Almanax du jour. Sans effet si l'outil n'est
        // pas lie ou qu'une lecture est en cours. Si le site ne repond pas, la pastille le signale
        // (prochain essai dans 10 minutes).
        private void RefreshSite(bool almanax)
        {
            if (siteBusy || linking || !SiteLink.IsLinkedTo(settings.SiteUrl)) return;
            string today = DateTime.Now.ToString("yyyy-MM-dd");
            bool wantAlmanax = almanax && settings.AlmanaxReminder && settings.AlmanaxSeen != today;
            siteBusy = true;
            string site = settings.SiteUrl;
            ThreadPool.QueueUserWorkItem(delegate
            {
                List<SiteCharacter> characters = null;
                AlmanaxDay day = null;
                bool revoked = false;
                bool unreachable = false;
                try
                {
                    characters = SiteLink.Characters(site);
                    if (wantAlmanax) day = SiteLink.Almanax(site);
                }
                catch (SiteLink.SiteError error)
                {
                    revoked = error.Status == 401;
                    // Pas de reponse, ou erreur du serveur : le site n'est pas joignable pour l'instant.
                    unreachable = characters == null && (error.Status == 0 || error.Status >= 500);
                }
                catch (Exception)
                {
                }
                Dispatcher.BeginInvoke(new Action(delegate
                {
                    siteBusy = false;
                    if (characters != null) siteUnreachable = false;
                    else if (unreachable || revoked) siteUnreachable = unreachable;
                    if (revoked)
                    {
                        siteCharacters.Clear();
                        lastMessage = "Le site refuse la liaison de l'outil : relie-le depuis l'onglet Options.";
                        UpdateSiteUi();
                        RebuildRows();
                        UpdateStatus();
                        return;
                    }
                    UpdateSiteUi();
                    UpdateStatus();
                    if (characters != null) UseSiteCharacters(characters);
                    if (day != null) RemindAlmanax(day);
                }));
            });
        }

        private void UseSiteCharacters(List<SiteCharacter> characters)
        {
            bool changed = characters.Count != siteCharacters.Count;
            for (int i = 0; !changed && i < characters.Count; i++)
            {
                if (characters[i].Signature != siteCharacters[i].Signature) changed = true;
            }
            siteCharacters = characters;
            if (changed) RebuildRows();
        }

        // Perso du site relie a la fenetre, ou null.
        private SiteCharacter SiteCharacterOf(GameWindow window)
        {
            return MatchSite(window).Character;
        }

        // Relie une fenetre a un perso du site. Parmi les persos du meme jeu et du meme nom :
        // la classe lue dans le titre, puis le niveau et l'omega lus a l'ecran (ils ne baissent jamais : un perso du
        // site plus haut que ce qui est lu n'est pas celui-la), puis le choix fait a la main pour cette connexion.
        // Rien n'est devine : si plusieurs restent, la fenetre attend un choix.
        private SiteMatch MatchSite(GameWindow window)
        {
            SiteMatch match = new SiteMatch();
            if (!window.IsNamed) return match;
            foreach (SiteCharacter character in siteCharacters)
            {
                if (character.Game == window.Game
                    && string.Equals(character.Name, window.Name, StringComparison.OrdinalIgnoreCase))
                {
                    match.Candidates.Add(character);
                }
            }
            if (match.Candidates.Count == 0) { match.Reason = "absent"; return match; }
            if (match.Candidates.Count == 1) { match.Character = match.Candidates[0]; match.Reason = "nom"; return match; }

            List<SiteCharacter> left = match.Candidates;
            string reason = "";
            if (window.ClassName.Length > 0)
            {
                string wanted = Plain(window.ClassName);
                List<SiteCharacter> sameClass = left.FindAll(c => Plain(c.ClassName) == wanted);
                if (sameClass.Count > 0 && sameClass.Count < left.Count) { left = sameClass; reason = "classe"; }
            }
            int level = window.LastReading != null ? window.LastReading.Level : 0;
            int xpOmega = window.LastReading != null ? window.LastReading.XpOmega : 0;
            // Pastille d'omega de la barre d'XP : le perso est niveau 200.
            if (level == 0 && xpOmega > 0) level = 200;
            if (left.Count > 1 && level > 0)
            {
                List<SiteCharacter> possible = left.FindAll(c => c.Level <= level);
                List<SiteCharacter> exact = possible.FindAll(c => c.Level == level);
                if (exact.Count == 1) possible = exact;
                if (possible.Count > 0 && possible.Count < left.Count) { left = possible; reason = "niveau"; }
            }
            int omega = window.LastReading != null ? window.LastReading.Omega : 0;
            if (omega == 0) omega = xpOmega;
            if (left.Count > 1 && omega > 0)
            {
                List<SiteCharacter> possible = left.FindAll(c => c.Omega <= omega);
                List<SiteCharacter> exact = possible.FindAll(c => c.Omega == omega);
                if (exact.Count == 1) possible = exact;
                if (possible.Count > 0 && possible.Count < left.Count) { left = possible; reason = "niveau"; }
            }
            if (left.Count == 1) { match.Character = left[0]; match.Reason = reason; return match; }

            // Plusieurs restent : seul un choix fait a la main les departage.
            match.Candidates = left;
            string choice = window.SiteChoice;
            if (choice != null)
            {
                if (choice == NoLink) { match.Reason = "aucun"; return match; }
                SiteCharacter chosen = left.Find(c => c.Id == choice);
                if (chosen != null) { match.Character = chosen; match.Reason = "choix"; return match; }
                // Le perso choisi ne correspond plus (niveau lu, classe) : le choix est oublie.
                SetSiteChoice(window, null);
            }
            match.Reason = "ambigu";
            return match;
        }

        // Nom de classe sans accents ni majuscules (« Crâ » = « cra »).
        private static string Plain(string text)
        {
            string decomposed = (text ?? "").Trim().Normalize(System.Text.NormalizationForm.FormD);
            System.Text.StringBuilder plain = new System.Text.StringBuilder();
            foreach (char c in decomposed)
            {
                if (System.Globalization.CharUnicodeInfo.GetUnicodeCategory(c)
                    != System.Globalization.UnicodeCategory.NonSpacingMark) plain.Append(char.ToLowerInvariant(c));
            }
            return plain.ToString();
        }

        // Retient (ou oublie, avec null) le perso du site choisi a la main, pour la connexion en cours seulement :
        // un homonyme de meme classe peut se connecter ensuite dans la meme fenetre.
        private static void SetSiteChoice(GameWindow window, string choice)
        {
            window.SiteChoice = choice;
        }

        // Vrai si la fenetre se relie a la main (homonymes que ni la classe ni le niveau ne departagent).
        private static bool NeedsSiteChoice(SiteMatch match)
        {
            return match.Ambiguous || match.Reason == "choix" || match.Reason == "aucun";
        }

        // Menu de choix entre homonymes, ouvert sous le nom de la carte. Les persos ecartes par la classe ou le
        // niveau lu y sont grises.
        private void OpenSiteChoiceMenu(GameWindow window, FrameworkElement anchor)
        {
            SiteMatch match = MatchSite(window);
            if (!NeedsSiteChoice(match)) return;
            List<SiteCharacter> all = siteCharacters.FindAll(c => c.Game == window.Game
                && string.Equals(c.Name, window.Name, StringComparison.OrdinalIgnoreCase));
            if (all.Count < 2) return;
            ContextMenu menu = Ui.MakeMenu();
            foreach (SiteCharacter character in all)
            {
                SiteCharacter target = character;
                MenuItem item = new MenuItem();
                item.Header = SiteCharacterLabel(character);
                item.IsCheckable = true;
                item.IsChecked = match.Character != null && match.Character.Id == character.Id;
                item.IsEnabled = match.Candidates.Contains(character);
                item.Click += delegate
                {
                    SetSiteChoice(window, target.Id);
                    RebuildRows();
                };
                menu.Items.Add(item);
            }
            menu.Items.Add(new Separator());
            MenuItem none = new MenuItem();
            none.Header = "Ne pas relier cette fenêtre";
            none.IsCheckable = true;
            none.IsChecked = match.Reason == "aucun";
            none.Click += delegate
            {
                SetSiteChoice(window, NoLink);
                RebuildRows();
            };
            menu.Items.Add(none);
            menu.PlacementTarget = anchor;
            menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
            menu.IsOpen = true;
        }

        // « Klyh · Crâ niv. 200 · Imagiro »
        private static string SiteCharacterLabel(SiteCharacter character)
        {
            string text = character.Name;
            string detail = character.ClassName;
            if (character.Level > 0) detail = (detail.Length > 0 ? detail + " " : "") + "niv. " + character.Level;
            if (detail.Length > 0) text += " · " + detail;
            return text + " · " + (character.Server.Length > 0 ? character.Server : "serveur non renseigné");
        }

        private void OpenCharacterSheet(SiteCharacter character)
        {
            string game = character.Game == Scanner.Retro ? "retro" : "dofus";
            OpenSite("/" + game + "/personnages?personnage=" + Uri.EscapeDataString(character.Id));
        }

        private void OpenSite(string path)
        {
            try
            {
                Process.Start(new ProcessStartInfo(settings.SiteUrl + path) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                lastMessage = "Impossible d'ouvrir le navigateur : " + ex.Message;
                UpdateStatus();
            }
        }

        // ---------- Almanax ----------

        // Une bulle par jour, seulement s'il reste des persos qui n'ont pas fait l'Almanax.
        private void RemindAlmanax(AlmanaxDay day)
        {
            settings.AlmanaxSeen = DateTime.Now.ToString("yyyy-MM-dd");
            settings.Save();
            if (day.Missing.Count == 0 || tray == null || day.Item.Length == 0) return;
            string offering = (day.Quantity > 1 ? day.Quantity + " × " : "") + day.Item;
            if (day.Bonus.Length > 0) offering += " · " + day.Bonus;
            int shown = Math.Min(3, day.Missing.Count);
            string names = string.Join(", ", day.Missing.GetRange(0, shown).ToArray());
            if (day.Missing.Count > shown) names += " et " + (day.Missing.Count - shown) + " autre(s)";
            try
            {
                balloonAction = delegate { OpenSite("/dofus/almanax"); };
                tray.ShowBalloonTip(10000, "Almanax du jour", offering + "\nÀ faire : " + names + ".",
                    System.Windows.Forms.ToolTipIcon.Info);
            }
            catch (Exception)
            {
                balloonAction = null;
            }
        }

        // ---------- Onglet Options ----------

        private void AddSiteOptions(StackPanel page)
        {
            page.Children.Add(MakeSectionTitle("Site dofuxya.com",
                "Facultatif. Une fois l'outil lié à ton compte du site, chaque fenêtre est reliée à ton "
                + "personnage du même nom : son nom s'affiche en vert dans l'onglet Équipe et un clic dessus "
                + "ouvre sa fiche. L'outil ne lit que la liste de tes personnages et l'Almanax du jour."));
            DockPanel row = new DockPanel();
            row.Margin = new Thickness(0, 0, 0, 12);
            linkButton = Ui.MakeButton("", false, OnLinkButton);
            linkButton.Width = 160;
            DockPanel.SetDock(linkButton, Dock.Right);
            row.Children.Add(linkButton);
            linkText = Ui.Text("", 14, false, Ui.ColText);
            linkText.VerticalAlignment = VerticalAlignment.Center;
            linkText.TextWrapping = TextWrapping.Wrap;
            row.Children.Add(linkText);
            page.Children.Add(row);
            page.Children.Add(MakeOption("Rappeler l'Almanax du jour (une bulle par jour)",
                settings.AlmanaxReminder, delegate(bool value)
                {
                    settings.AlmanaxReminder = value;
                    settings.Save();
                    if (value) RefreshSite(true);
                }, "Au premier lancement de la journée, une bulle donne l'offrande et le bonus du jour, et les "
                    + "personnages Dofus de ton compte qui n'ont pas encore fait l'Almanax. Un clic sur la bulle "
                    + "ouvre la page Almanax du site. Rien ne s'affiche si tout est fait."));
            UpdateSiteUi();
        }

        private void UpdateSiteUi()
        {
            if (linkButton == null) return;
            bool linked = SiteLink.IsLinkedTo(settings.SiteUrl);
            bool refused = linked && SiteLink.Refused;
            linkButton.IsEnabled = !linking;
            linkButton.Content = linking ? "En attente…" : refused ? "Relier" : linked ? "Délier" : "Lier au site";
            linkText.Text = linking
                ? "Autorise l'outil dans la page ouverte dans ton navigateur."
                : refused ? "Le site refuse la liaison (appareil retiré de ton profil ?)."
                : linked ? "Lié à ton compte du site." : "Non lié.";
        }

        private void OnLinkButton()
        {
            if (linking) return;
            // Liaison refusee par le site : on relie (la nouvelle cle remplace l'ancienne).
            if (SiteLink.IsLinkedTo(settings.SiteUrl) && !SiteLink.Refused)
            {
                SiteLink.Unlink();
                siteCharacters.Clear();
                siteUnreachable = false;
                lastMessage = "Outil délié du site. Tu peux aussi retirer l'accès depuis ton profil sur le site.";
                UpdateSiteUi();
                RebuildRows();
                UpdateStatus();
                return;
            }
            linking = true;
            UpdateSiteUi();
            string site = settings.SiteUrl;
            ThreadPool.QueueUserWorkItem(delegate
            {
                string result;
                bool linked = false;
                try
                {
                    linked = SiteLink.Link(site, delegate { return quitting; });
                    result = linked
                        ? "Outil lié à ton compte du site."
                        : "Liaison abandonnée : rien n'a été autorisé dans les 10 minutes.";
                }
                catch (Exception ex)
                {
                    result = "Liaison impossible : " + ex.Message;
                }
                Dispatcher.BeginInvoke(new Action(delegate
                {
                    linking = false;
                    lastMessage = result;
                    UpdateSiteUi();
                    UpdateStatus();
                    if (linked) RefreshSite(true);
                }));
            });
        }
    }
}
