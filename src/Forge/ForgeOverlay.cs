using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;

namespace DofuxyaManager.Forge
{
    // Fenetre transparente posee au-dessus de la fenetre du jeu quand l'atelier de forgemagie est ouvert : elle encadre
    // seulement la ligne a travailler et la case de la rune conseillee (le detail est dans le panneau de l'assistant).
    // Elle laisse passer les clics (rien n'est envoye au jeu, rien n'est dessine dans le jeu).
    internal sealed class ForgeOverlay : Window
    {
        private const int GWL_EXSTYLE = -20;
        private const int WS_EX_TRANSPARENT = 0x20, WS_EX_TOOLWINDOW = 0x80, WS_EX_LAYERED = 0x80000, WS_EX_NOACTIVATE = 0x08000000;
        private static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
        private const uint SWP_NOACTIVATE = 0x0010;

        [DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);

        [DllImport("user32.dll")]
        private static extern bool GetClientRect(IntPtr hWnd, out Native.RECT rect);

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT { public int X, Y; }

        [DllImport("user32.dll")]
        private static extern bool ClientToScreen(IntPtr hWnd, ref POINT point);

        private readonly Canvas canvas = new Canvas();
        private IntPtr handle;
        private IntPtr game;
        private ForgeState state;

        private static readonly Brush Gold = Ui.Paint("#f2c94c");
        private static readonly Brush Cyan = Ui.Paint("#3fe0ff");
        private static readonly Brush Warning = Ui.Paint(Ui.ColWarning);

        public ForgeOverlay()
        {
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            Topmost = true;
            ShowInTaskbar = false;
            ShowActivated = false;
            Focusable = false;
            IsHitTestVisible = false;
            Title = "Dofuxya - forgemagie";
            Content = canvas;
            // Suit le jeu de pres : cachee des que le jeu n'est plus au premier plan, deplacee avec lui.
            System.Windows.Threading.DispatcherTimer follow = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
            follow.Tick += delegate { Follow(); };
            follow.Start();
            SourceInitialized += delegate
            {
                handle = new WindowInteropHelper(this).Handle;
                int style = Native.GetWindowLong(handle, GWL_EXSTYLE);
                Native.SetWindowLong(handle, GWL_EXSTYLE, style | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_LAYERED | WS_EX_NOACTIVATE);
            };
        }

        // Nouvel etat lu (fil de l'interface).
        public void Show(ForgeState newState)
        {
            state = newState;
            game = newState.Window;
            if (!newState.Visible) { Hide(); return; }
            if (!IsVisible) Show();
            Follow();
            // Passe en cours de lecture : l'ancien conseil s'estompe jusqu'au suivant (quelques dixiemes de seconde).
            canvas.Opacity = newState.Busy ? 0.3 : 1;
            if (!newState.Busy) Draw();
        }

        // Assistant arrete (option decochee, lecture d'ecran coupee) : oublie l'atelier, sinon le suivi regulier
        // remontrerait l'encadrement du dernier etat connu.
        public void Clear()
        {
            state = null;
            game = IntPtr.Zero;
            canvas.Children.Clear();
            Hide();
        }

        // Suit la fenetre du jeu ; cachee si le jeu n'est plus au premier plan (appele regulierement).
        public void Follow()
        {
            if (state == null || !state.Visible || game == IntPtr.Zero) return;
            IntPtr foreground = Native.GetForegroundWindow();
            if (foreground != game || Native.IsIconic(game)) { if (IsVisible) Hide(); return; }
            if (!IsVisible) { Show(); Draw(); }
            Native.RECT client;
            if (!GetClientRect(game, out client)) return;
            POINT origin = new POINT();
            ClientToScreen(game, ref origin);
            if (handle != IntPtr.Zero)
                SetWindowPos(handle, HWND_TOPMOST, origin.X, origin.Y, client.Right - client.Left, client.Bottom - client.Top, SWP_NOACTIVATE);
        }

        private void Draw()
        {
            canvas.Children.Clear();
            Advice advice = state != null ? state.Advice : null;
            if (advice == null) return;
            // Coordonnees lues en points de la fenetre du jeu ; la toile est en unites WPF.
            double scale = VisualTreeHelper.GetDpi(this).DpiScaleX;
            Func<double, double> u = delegate(double px) { return px / scale; };

            ForgePanel panel = state.Session != null ? state.Session.Panel : null;
            double bubbleX = 0, bubbleY = 0;
            if (advice.Line != null)
            {
                System.Drawing.Rectangle row = advice.Line.Row;
                AddFrame(u(row.X), u(row.Y), u(row.Width), u(row.Height), Gold, 2, 6);
                bubbleX = u(row.Right) + 12;
                bubbleY = u(row.Y);
                if (advice.Cell >= 0 && advice.Cell < advice.Line.Cells.Length)
                {
                    System.Drawing.Rectangle cell = advice.Line.Cells[advice.Cell];
                    AddFrame(u(cell.X) - 3, u(cell.Y) - 3, u(cell.Width) + 6, u(cell.Height) + 6, advice.Safe ? Cyan : Warning, 3, 4);
                }
            }
            else if (panel != null)
            {
                bubbleX = u(panel.Table.Right) + 12;
                bubbleY = u(panel.Table.Y);
            }
        }

        private void AddFrame(double x, double y, double w, double h, Brush color, double thickness, double radius)
        {
            Rectangle frame = new Rectangle { Width = w, Height = h, Stroke = color, StrokeThickness = thickness, RadiusX = radius, RadiusY = radius };
            frame.Effect = new System.Windows.Media.Effects.DropShadowEffect { Color = Colors.Black, BlurRadius = 6, ShadowDepth = 0, Opacity = 0.8 };
            Canvas.SetLeft(frame, x);
            Canvas.SetTop(frame, y);
            canvas.Children.Add(frame);
        }

        private void AddBubble(Advice advice, double x, double y)
        {
            StackPanel content = new StackPanel();
            if (advice.Rune != null)
            {
                content.Children.Add(Ui.Text(advice.Title, 15, true, "#f2c94c"));
                content.Children.Add(Ui.Text(advice.Chances.ToString() + (advice.Stock >= 0 ? " · stock " + advice.Stock : ""), 13, true, Ui.ColText));
            }
            TextBlock status = Ui.Text(advice.Status, 12, false, Ui.ColMuted);
            content.Children.Add(status);
            if (advice.Reason.Length > 0) content.Children.Add(Wrap(advice.Reason, Ui.ColText));
            foreach (string warning in advice.Warnings) content.Children.Add(Wrap("⚠ " + warning, Ui.ColWarning));
            if (advice.Plan.Count > 1)
            {
                string plan = "Plan : " + string.Join(", ", advice.Plan.GetRange(0, Math.Min(8, advice.Plan.Count)).ToArray())
                    + (advice.Plan.Count > 8 ? "…" : "") + " · ≈ " + Math.Ceiling(advice.PlanPasses) + " passes"
                    + (advice.PlanCost > 0 ? " · ≈ " + ForgeAdvisor.Kamas(advice.PlanCost) : "");
                content.Children.Add(Wrap(plan, Ui.ColMuted));
            }
            if (state.Session != null && state.Session.Passes.Count > 0)
            {
                ForgeSession s = state.Session;
                content.Children.Add(Wrap(s.Passes.Count + " passe(s) : " + s.Count(Outcome.Critical) + " SC, " + s.Count(Outcome.Neutral)
                    + " SN, " + s.Count(Outcome.Failure) + " EC", Ui.ColMuted));
            }
            Border bubble = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(235, 0x1d, 0x20, 0x25)),
                BorderBrush = Gold,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(10, 8, 10, 8),
                Width = 280,
                Child = content,
            };
            // La bulle reste dans la fenetre du jeu.
            double width = ActualWidth > 0 ? ActualWidth : SystemParameters.PrimaryScreenWidth;
            if (x + 290 > width) x = Math.Max(0, width - 290);
            Canvas.SetLeft(bubble, x);
            Canvas.SetTop(bubble, Math.Max(0, y));
            canvas.Children.Add(bubble);
        }

        // Essai hors jeu : « Dofuxya.exe --essai-surcouche sortie.png capture.png ». La capture est affichee a sa
        // taille reelle a la place du jeu, la fenetre transparente est posee dessus, puis l'ecran est photographie.
        public static void Test(string[] args)
        {
            ForgePanel panel;
            int width, height;
            using (System.Drawing.Bitmap source = new System.Drawing.Bitmap(args[2]))
            using (System.Drawing.Bitmap image = source.Clone(new System.Drawing.Rectangle(0, 0, source.Width, source.Height), System.Drawing.Imaging.PixelFormat.Format32bppArgb))
            {
                width = source.Width;
                height = source.Height;
                panel = ForgeReader.Read(image);
            }
            ForgeSession session = new ForgeSession { ItemLabel = "essai" };
            session.Update(panel);
            session.Update(panel);
            Advice advice = ForgeAdvisor.Advise(session.Panel, new ItemGoal(), new ForgeStore());
            session.LastAdvice = advice;

            Window viewer = new Window { WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize, Left = 0, Top = 0, Topmost = false };
            System.Windows.Controls.Image picture = new System.Windows.Controls.Image { Source = new System.Windows.Media.Imaging.BitmapImage(new Uri(System.IO.Path.GetFullPath(args[2]))), Stretch = Stretch.Fill };
            viewer.Content = picture;
            ForgeOverlay overlay = new ForgeOverlay();
            viewer.SourceInitialized += delegate
            {
                double scale = VisualTreeHelper.GetDpi(viewer).DpiScaleX;
                viewer.Width = width / scale;
                viewer.Height = height / scale;
            };
            viewer.ContentRendered += delegate
            {
                viewer.Activate();
                IntPtr game = new WindowInteropHelper(viewer).Handle;
                overlay.Show(new ForgeState { Window = game, Visible = true, Session = session, Advice = advice });
                System.Windows.Threading.DispatcherTimer timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
                timer.Tick += delegate
                {
                    timer.Stop();
                    overlay.Follow();
                    using (System.Drawing.Bitmap shot = new System.Drawing.Bitmap(width, height))
                    {
                        using (System.Drawing.Graphics g = System.Drawing.Graphics.FromImage(shot))
                        {
                            POINT origin = new POINT();
                            ClientToScreen(game, ref origin);
                            g.CopyFromScreen(origin.X, origin.Y, 0, 0, new System.Drawing.Size(width, height));
                        }
                        shot.Save(args[1], System.Drawing.Imaging.ImageFormat.Png);
                    }
                    overlay.Close();
                    viewer.Close();
                };
                timer.Start();
            };
            viewer.ShowDialog();
        }

        private static TextBlock Wrap(string text, string color)
        {
            TextBlock block = Ui.Text(text, 12, false, color);
            block.TextWrapping = TextWrapping.Wrap;
            block.Margin = new Thickness(0, 3, 0, 0);
            return block;
        }
    }
}
