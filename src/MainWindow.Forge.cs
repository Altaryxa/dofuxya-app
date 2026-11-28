using System;
using DofuxyaManager.Forge;

namespace DofuxyaManager
{
    // Assistant de forgemagie (reserve : lecture_ecran=1 et « Assistant de forgemagie » dans les Options). La lecture
    // de l'atelier se fait dans la lecture continue (MainWindow.Reading) ; ici, l'affichage : fenetre transparente
    // au-dessus du jeu et fenetre de reglages.
    internal partial class MainWindow
    {
        private readonly ForgeWatcher forgeWatcher = new ForgeWatcher();
        private ForgeOverlay forgeOverlay;
        private ForgeWindow forgeWindow;
        private bool forgeVisible;

        // Fil de l'interface, apres chaque lecture de l'atelier.
        private void ShowForge(ForgeState state)
        {
            forgeVisible = state.Visible;
            if (!settings.ForgeAssistant) { HideForge(); return; }
            if (forgeOverlay == null) forgeOverlay = new ForgeOverlay();
            forgeOverlay.Show(state);
            if (state.NewPass != null)
            {
                ForgePass pass = state.NewPass;
                string outcome = pass.Outcome == Outcome.Critical ? "succès critique" : pass.Outcome == Outcome.Neutral ? "succès neutre" : "échec";
                lastMessage = "Forgemagie : " + outcome + (pass.Rune != null ? " (" + ForgeAdvisor.ShortName(pass.Rune) + ")" : "") + " · " + pass.Detail;
                UpdateStatus();
            }
            if (forgeWindow != null && forgeWindow.IsVisible) forgeWindow.Refresh();
        }

        private void HideForge()
        {
            forgeVisible = false;
            if (forgeOverlay != null) forgeOverlay.Hide();
        }

        // Chaque seconde : la fenetre transparente suit le jeu et se cache quand il n'est plus au premier plan.
        private void FollowForge()
        {
            if (forgeOverlay == null) return;
            if (!settings.ForgeAssistant) { HideForge(); return; }
            forgeOverlay.Follow();
        }

        private void ShowForgeWindow()
        {
            if (forgeWindow == null || !forgeWindow.IsLoaded)
            {
                forgeWindow = new ForgeWindow(forgeWatcher);
                forgeWindow.Owner = this;
            }
            forgeWindow.Show();
            forgeWindow.Activate();
        }
    }
}
