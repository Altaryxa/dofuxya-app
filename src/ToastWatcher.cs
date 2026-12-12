using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace DofuxyaManager
{
    // Notifications « SUCCÈS DÉVERROUILLÉ ! » de toutes les fenetres Dofus, au premier plan ou cachees (F-50).
    // Chaque fenetre affiche celles de son propre perso, deux a la fois, pendant quelques secondes. Le chat, partage
    // par le groupe, ne garde pas toutes les lignes d'une salve : la notification est la seule trace sure.
    // - un fil de capture par fenetre, en permanence (deux fois par seconde, plus souvent quand une notification
    //   apparait). Il n'attend ni une lecture de texte, ni une autre fenetre (une fenetre qui charge une carte repond
    //   tard). Attendre un premier succes lu pour commencer fait rater les premieres notifications ;
    // - un seul fil pour la lecture du texte des coins mis de cote, a son rythme et en priorite basse.
    internal sealed class ToastWatcher
    {
        private const int PeriodMs = 500;
        private const int SettleMs = 200;     // notification en train d'apparaitre
        private const int MaxQueue = 200;
        private static readonly TimeSpan ActiveFor = TimeSpan.FromSeconds(15);
        private static readonly TimeSpan RetryEmpty = TimeSpan.FromSeconds(5);

        // Part de jaune d'un coin a partir de laquelle il est lu (une notification : 0,20 ; deux : 0,46 ; bandeau
        // « VICTOIRE » : 0,03).
        private const double MinYellow = 0.1;

        internal sealed class Target
        {
            public IntPtr Handle;
            public string Name;
        }

        private sealed class Corner
        {
            public byte[] Pending;        // empreinte en attente de stabilite (apparition animee)
            public int Tries;
            public byte[] Queued;         // empreinte mise de cote en dernier ; null : pas de notification
            // Coin jaune sans notification (decor) : pas relu avant RetryEmpty, sauf si le jaune augmente nettement.
            // Ecrits par le fil de lecture.
            public long EmptyUntil;
            public double EmptyYellow;
        }

        // Une fenetre surveillee. La fenetre est dessinee dans une image gardee d'un passage a l'autre, dont seuls les
        // coins sont copies : trois fois moins de processeur qu'une capture complete (ScreenReader.CaptureWindow).
        private sealed class View : IDisposable
        {
            public volatile Target Target;
            public volatile bool Closed;
            public readonly Corner[] Corners = { new Corner(), new Corner(), new Corner(), new Corner() };
            private IntPtr dc, bitmap, previous;
            private Size size;

            // Les quatre coins (a liberer par l'appelant), ou null.
            public Bitmap[] Capture(IntPtr hWnd)
            {
                Size client = ScreenReader.ClientSize(hWnd);
                if (client.Width < 100 || client.Height < 100 || Native.IsIconic(hWnd)) return null;
                if (client != size || dc == IntPtr.Zero)
                {
                    Dispose();
                    IntPtr screen = GetDC(IntPtr.Zero);
                    dc = CreateCompatibleDC(screen);
                    bitmap = CreateCompatibleBitmap(screen, client.Width, client.Height);
                    ReleaseDC(IntPtr.Zero, screen);
                    previous = SelectObject(dc, bitmap);
                    size = client;
                }
                if (!ScreenReader.Draw(hWnd, dc)) return null;
                Rectangle[] areas = ScreenReader.Corners(size.Width, size.Height);
                Bitmap[] parts = new Bitmap[areas.Length];
                for (int i = 0; i < areas.Length; i++)
                {
                    parts[i] = new Bitmap(areas[i].Width, areas[i].Height, PixelFormat.Format32bppArgb);
                    using (Graphics graphics = Graphics.FromImage(parts[i]))
                    {
                        IntPtr target = graphics.GetHdc();
                        BitBlt(target, 0, 0, areas[i].Width, areas[i].Height, dc, areas[i].X, areas[i].Y, 0x00CC0020);
                        graphics.ReleaseHdc(target);
                    }
                }
                return parts;
            }

            public void Dispose()
            {
                if (dc == IntPtr.Zero) return;
                SelectObject(dc, previous);
                DeleteObject(bitmap);
                DeleteDC(dc);
                dc = IntPtr.Zero;
            }

            [DllImport("user32.dll")]
            private static extern IntPtr GetDC(IntPtr hWnd);
            [DllImport("user32.dll")]
            private static extern int ReleaseDC(IntPtr hWnd, IntPtr dc);
            [DllImport("gdi32.dll")]
            public static extern IntPtr CreateCompatibleDC(IntPtr dc);
            [DllImport("gdi32.dll")]
            private static extern IntPtr CreateCompatibleBitmap(IntPtr dc, int width, int height);
            [DllImport("gdi32.dll")]
            public static extern IntPtr SelectObject(IntPtr dc, IntPtr item);
            [DllImport("gdi32.dll")]
            private static extern bool DeleteObject(IntPtr item);
            [DllImport("gdi32.dll")]
            private static extern bool DeleteDC(IntPtr dc);
            [DllImport("gdi32.dll")]
            public static extern bool BitBlt(IntPtr to, int x, int y, int width, int height, IntPtr from, int fromX, int fromY, uint mode);
        }

        private sealed class Frame
        {
            public Target Target;
            public Corner Corner;
            public Bitmap Image;
            public double Yellow;
            public DateTime At;
        }

        private readonly Action<Target, Reading> found;
        private readonly Dictionary<IntPtr, View> views = new Dictionary<IntPtr, View>();
        private readonly BlockingCollection<Frame> queue = new BlockingCollection<Frame>(MaxQueue);
        private long activeUntil;
        private bool started;

        // "found" est appele depuis le fil de lecture.
        public ToastWatcher(Action<Target, Reading> found)
        {
            this.found = found;
            RemoveOldTraces();
        }

        // Une notification a ete vue il y a moins de 15 s.
        public bool Active
        {
            get { return DateTime.UtcNow.Ticks < Interlocked.Read(ref activeUntil); }
        }

        // Fenetres a surveiller (tableau vide : pause). Appele depuis le fil de l'interface.
        public void Watch(List<Target> list)
        {
            HashSet<IntPtr> open = new HashSet<IntPtr>();
            foreach (Target target in list)
            {
                open.Add(target.Handle);
                View view;
                if (views.TryGetValue(target.Handle, out view))
                {
                    if (view.Target.Name != target.Name) view.Target = target;
                    continue;
                }
                view = new View { Target = target };
                views[target.Handle] = view;
                View mine = view;
                new Thread(delegate() { CaptureLoop(mine); }) { IsBackground = true, Name = "Notifications : capture" }.Start();
            }
            foreach (IntPtr gone in new List<IntPtr>(views.Keys))
            {
                if (open.Contains(gone)) continue;
                views[gone].Closed = true;
                views.Remove(gone);
            }
            if (started || list.Count == 0) return;
            started = true;
            new Thread(ReadLoop) { IsBackground = true, Name = "Notifications : lecture", Priority = ThreadPriority.BelowNormal }.Start();
        }

        private void CaptureLoop(View view)
        {
            while (!view.Closed)
            {
                Stopwatch clock = Stopwatch.StartNew();
                bool settling = false;
                try
                {
                    Target target = view.Target;
                    Bitmap[] parts = view.Capture(target.Handle);
                    if (parts != null) settling = Look(target, view.Corners, parts);
                }
                catch (Exception)
                {
                }
                int period = settling ? SettleMs : PeriodMs;
                Thread.Sleep((int)Math.Max(50, period - clock.ElapsedMilliseconds));
            }
            view.Dispose();
        }

        // Met de cote les coins qui montrent une nouvelle notification. Vrai si l'un d'eux bouge encore.
        private bool Look(Target target, Corner[] states, Bitmap[] parts)
        {
            bool settling = false;
            for (int i = 0; i < parts.Length; i++)
            {
                Corner state = states[i];
                Bitmap part = parts[i];
                try
                {
                    double yellow = ScreenReader.YellowShare(part);
                    if (yellow <= MinYellow)
                    {
                        state.Pending = state.Queued = null;
                        continue;
                    }
                    byte[] signature = ScreenReader.Signature(part);
                    if (state.Queued != null && !ScreenReader.Differs(signature, state.Queued)) { state.Pending = null; continue; }
                    if (DateTime.UtcNow.Ticks < Interlocked.Read(ref state.EmptyUntil) && yellow < state.EmptyYellow + 0.07) continue;
                    // Lue une fois immobile : en pleine apparition, son texte est coupe par le bord de la fenetre.
                    if (state.Pending == null) state.Tries = 0;
                    if ((state.Pending == null || ScreenReader.Differs(signature, state.Pending)) && state.Tries++ < 3)
                    {
                        state.Pending = signature;
                        settling = true;
                        continue;
                    }
                    Frame frame = new Frame { Target = target, Corner = state, Image = part, Yellow = yellow, At = DateTime.Now };
                    if (!queue.TryAdd(frame)) continue;
                    part = null;   // libere par la lecture
                    state.Pending = null;
                    state.Queued = signature;
                }
                finally
                {
                    if (part != null) part.Dispose();
                }
            }
            return settling;
        }

        private void ReadLoop()
        {
            foreach (Frame frame in queue.GetConsumingEnumerable())
            {
                try
                {
                    Reading reading = new Reading { At = frame.At };
                    ScreenReader.ReadZone(reading, frame.Image, frame.Target.Name, "notification");
                    if (reading.Unlocked.Count > 0)
                    {
                        Interlocked.Exchange(ref activeUntil, (DateTime.UtcNow + ActiveFor).Ticks);
                        found(frame.Target, reading);
                    }
                    else
                    {
                        frame.Corner.EmptyYellow = frame.Yellow;
                        Interlocked.Exchange(ref frame.Corner.EmptyUntil, (DateTime.UtcNow + RetryEmpty).Ticks);
                    }
                    Note(frame, reading);
                }
                catch (Exception)
                {
                }
                finally
                {
                    frame.Image.Dispose();
                }
            }
        }

        // Une ligne par coin lu dans salves.txt (texte seul, aucune image), pour comprendre un succes manquant.
        private static void Note(Frame frame, Reading reading)
        {
            DataLog.Append(LogFile, frame.At.ToString("yyyy-MM-dd HH:mm:ss.f") + " " + frame.Target.Name + " jaune "
                + frame.Yellow.ToString("0.00") + " lu " + (DateTime.Now - frame.At).TotalSeconds.ToString("0.0") + " s après : "
                + string.Join(" | ", reading.Unlocked.ToArray()) + Environment.NewLine);
        }

        private const string LogFile = "salves.txt";

        // La version 1.5.10 gardait des images des fenetres dans le dossier « salves » : effacees. Le journal repart de
        // zero au-dela de 1 Mo.
        private static void RemoveOldTraces()
        {
            try
            {
                string folder = Path.Combine(AppPaths.DataFolder, "salves");
                if (Directory.Exists(folder)) Directory.Delete(folder, true);
                FileInfo log = new FileInfo(Path.Combine(AppPaths.DataFolder, LogFile));
                if (log.Exists && log.Length > 1048576) log.Delete();
            }
            catch (Exception)
            {
            }
        }

        // Fausse fenetre de l'essai : dessinee par copie directe, pour repondre a la capture aussi vite que le jeu.
        private sealed class TestForm : System.Windows.Forms.Form
        {
            private readonly IntPtr[] sources;
            public int Index;

            public TestForm(List<Bitmap> images)
            {
                SetStyle(System.Windows.Forms.ControlStyles.Opaque | System.Windows.Forms.ControlStyles.AllPaintingInWmPaint
                    | System.Windows.Forms.ControlStyles.UserPaint, true);
                sources = images.ConvertAll(delegate(Bitmap image)
                {
                    IntPtr dc = View.CreateCompatibleDC(IntPtr.Zero);
                    View.SelectObject(dc, image.GetHbitmap());
                    return dc;
                }).ToArray();
            }

            protected override void OnPaint(System.Windows.Forms.PaintEventArgs e)
            {
                IntPtr dc = e.Graphics.GetHdc();
                View.BitBlt(dc, 0, 0, ClientSize.Width, ClientSize.Height, sources[Index], 0, 0, 0x00CC0020);
                e.Graphics.ReleaseHdc(dc);
            }
        }

        // Essai : 8 fausses fenetres hors de l'ecran rejouent des captures (demi-taille), chacune pendant "ms".
        // Dofuxya.exe --essai-notifications resultat.txt ms image1 image2...
        public static void Test(string[] args)
        {
            System.Text.StringBuilder report = new System.Text.StringBuilder();
            int ms = int.Parse(args[2]);
            List<Bitmap> images = new List<Bitmap>();
            for (int i = 3; i < args.Length; i++)
            {
                using (Image half = Image.FromFile(args[i])) {
                    Bitmap full = new Bitmap(half.Width * 2, half.Height * 2, PixelFormat.Format32bppPArgb);
                    using (Graphics graphics = Graphics.FromImage(full)) graphics.DrawImage(half, 0, 0, full.Width, full.Height);
                    images.Add(full);
                }
            }
            List<Target> list = new List<Target>();
            Size size = images[0].Size;
            List<TestForm> forms = new List<TestForm>();
            for (int n = 0; n < 8; n++)
            {
                ManualResetEvent ready = new ManualResetEvent(false);
                new Thread(delegate()
                {
                    TestForm form = new TestForm(images)
                    {
                        FormBorderStyle = System.Windows.Forms.FormBorderStyle.None, ShowInTaskbar = false,
                        StartPosition = System.Windows.Forms.FormStartPosition.Manual, Location = new Point(-20000, 0),
                    };
                    form.Shown += delegate { form.Size = size; forms.Add(form); ready.Set(); };
                    System.Windows.Forms.Application.Run(form);
                }) { IsBackground = true }.Start();
                ready.WaitOne();
                list.Add(new Target { Handle = (IntPtr)forms[n].Invoke(new Func<IntPtr>(delegate { return forms[n].Handle; })), Name = "Essai" + (n + 1) });
            }
            report.AppendLine("fenetres " + forms[0].ClientSize);
            Stopwatch clock = Stopwatch.StartNew();
            ToastWatcher watcher = new ToastWatcher(delegate(Target target, Reading reading)
            {
                lock (report) report.AppendLine(clock.Elapsed.TotalSeconds.ToString("0.0") + " s " + target.Name + " : "
                    + string.Join(" | ", reading.Unlocked.ToArray()));
            });
            watcher.Watch(list);
            TimeSpan cpu = Process.GetCurrentProcess().TotalProcessorTime;
            for (int i = 0; i < images.Count; i++)
            {
                lock (report) report.AppendLine(clock.Elapsed.TotalSeconds.ToString("0.0") + " s image " + (i + 1));
                foreach (TestForm form in forms)
                {
                    int index = i;
                    form.BeginInvoke(new Action(delegate { form.Index = index; form.Refresh(); }));
                }
                long end = clock.ElapsedMilliseconds + ms;
                while (clock.ElapsedMilliseconds < end) Thread.Sleep(10);
            }
            long last = clock.ElapsedMilliseconds + 15000;
            while (clock.ElapsedMilliseconds < last) Thread.Sleep(10);
            lock (report)
            {
                report.AppendLine("processeur : " + ((Process.GetCurrentProcess().TotalProcessorTime - cpu).TotalMilliseconds
                    / clock.ElapsedMilliseconds).ToString("0.00") + " coeur");
                report.AppendLine("memoire : " + Process.GetCurrentProcess().PrivateMemorySize64 / 1048576 + " Mo, au plus "
                    + Process.GetCurrentProcess().PeakPagedMemorySize64 / 1048576 + " Mo");
                ScreenReader.ReleaseEngine();
                Process.GetCurrentProcess().Refresh();
                report.AppendLine("moteur retire : " + Process.GetCurrentProcess().PrivateMemorySize64 / 1048576 + " Mo");
                File.WriteAllText(args[1], report.ToString());
            }
        }
    }
}
