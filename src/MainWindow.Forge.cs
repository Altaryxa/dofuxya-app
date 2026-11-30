using System;
using DofuxyaManager.Forge;

namespace DofuxyaManager
{
    // Assistant de forgemagie (reserve : lecture_ecran=1 et « Assistant de forgemagie » dans les Options). L'atelier
    // est lu par ForgeWatcher sur son propre fil ; ici, l'affichage : fenetre transparente au-dessus du jeu et
    // fenetre de reglages.
    internal partial class MainWindow
    {
        private readonly ForgeWatcher forgeWatcher = new ForgeWatcher();
        private ForgeOverlay forgeOverlay;
        private ForgeWindow forgeWindow;
        private bool forgeHooked;

        // Chaque seconde (lecture continue) : indique a l'assistant la fenetre Dofus au premier plan, le demarre ou
        // l'arrete selon le reglage, et fait suivre la fenetre transparente.
        private void TickForge(GameWindow window)
        {
            if (!settings.ForgeAssistant || !settings.ScreenReading)
            {
                forgeWatcher.Stop();
                forgeWatcher.Target = IntPtr.Zero;
                HideForge();
                return;
            }
            if (!forgeHooked)
            {
                forgeHooked = true;
                forgeWatcher.Changed += delegate(ForgeState state) { Dispatcher.BeginInvoke(new Action(delegate { ShowForge(state); })); };
            }
            forgeWatcher.Target = window != null ? window.Handle : IntPtr.Zero;
            forgeWatcher.Start();
            if (forgeOverlay != null) forgeOverlay.Follow();
        }

        // Fil de l'interface, apres chaque lecture de l'atelier.
        private void ShowForge(ForgeState state)
        {
            if (!settings.ForgeAssistant || !settings.ScreenReading) { HideForge(); return; }
            if (forgeOverlay == null) forgeOverlay = new ForgeOverlay();
            forgeOverlay.Show(state);
            if (state.NewPass != null)
            {
                ForgePass pass = state.NewPass;
                string outcome = pass.Outcome == Outcome.Critical ? "succès critique" : pass.Outcome == Outcome.Neutral ? "succès neutre" : "échec";
                lastMessage = "Forgemagie : " + outcome + (pass.Rune != null ? " (" + ForgeAdvisor.ShortName(pass.Rune) + ")" : "") + " · " + pass.Detail;
                UpdateStatus();
            }
            // Panneau de l'assistant : ouvert avec l'atelier, ferme avec lui.
            if (!state.Busy)
            {
                if (forgeWindow == null && state.Visible) forgeWindow = new ForgeWindow(forgeWatcher);
                if (forgeWindow != null)
                {
                    forgeWindow.Atelier(state.Visible, state.Window);
                    if (forgeWindow.IsVisible) forgeWindow.Refresh();
                }
            }
        }

        private void HideForge()
        {
            if (forgeOverlay != null) forgeOverlay.Clear();
            if (forgeWindow != null) forgeWindow.Atelier(false, IntPtr.Zero);
        }

        private void ShowForgeWindow()
        {
            if (forgeWindow == null) forgeWindow = new ForgeWindow(forgeWatcher);
            forgeWindow.ShowNow();
        }
    }
}
