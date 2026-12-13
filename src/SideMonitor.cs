// SideMonitor - barre latérale de surveillance système, sans pilote noyau.
// Compilé avec le csc.exe intégré à Windows (.NET Framework 4.x, C# 5).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Management;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using Microsoft.Win32;
using WF = System.Windows.Forms;
using SD = System.Drawing;

namespace SideMonitor
{
    // ------------------------------------------------------------------ Réglages
    class Settings
    {
        public bool RightSide = true;
        public bool Topmost = true;
        public bool Reserve = true;
        public bool Gpu = true;
        public double Width = 250;
        public double Opacity = 0; // 0 = fond transparent

        public static readonly string Dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SideMonitor");
        static string FilePath { get { return Path.Combine(Dir, "reglages.ini"); } }

        public static Settings Load()
        {
            var s = new Settings();
            try
            {
                Directory.CreateDirectory(Dir);
                if (File.Exists(FilePath))
                {
                    foreach (var line in File.ReadAllLines(FilePath))
                    {
                        int i = line.IndexOf('=');
                        if (i < 0) continue;
                        string k = line.Substring(0, i).Trim(), v = line.Substring(i + 1).Trim();
                        switch (k)
                        {
                            case "RightSide": s.RightSide = v == "1"; break;
                            case "Topmost": s.Topmost = v == "1"; break;
                            case "Reserve": s.Reserve = v == "1"; break;
                            case "Gpu": s.Gpu = v == "1"; break;
                            case "Width": double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out s.Width); break;
                            case "Opacity": double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out s.Opacity); break;
                        }
                    }
                }
            }
            catch { }
            if (s.Width < 160 || s.Width > 500) s.Width = 250;
            if (s.Opacity < 0 || s.Opacity > 1) s.Opacity = 0;
            return s;
        }

        public void Save()
        {
            try
            {
                Directory.CreateDirectory(Dir);
                File.WriteAllLines(FilePath, new[] {
                    "RightSide=" + (RightSide ? "1" : "0"),
                    "Topmost=" + (Topmost ? "1" : "0"),
                    "Reserve=" + (Reserve ? "1" : "0"),
                    "Gpu=" + (Gpu ? "1" : "0"),
                    "Width=" + Width.ToString(CultureInfo.InvariantCulture),
                    "Opacity=" + Opacity.ToString(CultureInfo.InvariantCulture)
                });
            }
            catch { }
        }
    }

    // ------------------------------------------------------------------ Appels Windows
    static class Native
    {
        [StructLayout(LayoutKind.Sequential)]
        public struct RECT { public int left, top, right, bottom; }

        [StructLayout(LayoutKind.Sequential)]
        public struct APPBARDATA
        {
            public int cbSize; public IntPtr hWnd; public uint uCallbackMessage;
            public uint uEdge; public RECT rc; public IntPtr lParam;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct MEMORYSTATUSEX
        {
            public uint dwLength, dwMemoryLoad;
            public ulong ullTotalPhys, ullAvailPhys, ullTotalPageFile, ullAvailPageFile,
                         ullTotalVirtual, ullAvailVirtual, ullAvailExtendedVirtual;
        }

        public const uint ABM_NEW = 0, ABM_REMOVE = 1, ABM_QUERYPOS = 2, ABM_SETPOS = 3;
        public const uint ABE_LEFT = 0, ABE_RIGHT = 2;
        public const int ABN_POSCHANGED = 1, ABN_FULLSCREENAPP = 2;

        [DllImport("shell32.dll")] public static extern UIntPtr SHAppBarMessage(uint msg, ref APPBARDATA d);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int RegisterWindowMessage(string s);
        [DllImport("user32.dll")] public static extern int GetWindowLong(IntPtr h, int i);
        [DllImport("user32.dll")] public static extern int SetWindowLong(IntPtr h, int i, int v);
        [DllImport("user32.dll")] public static extern bool MoveWindow(IntPtr h, int x, int y, int w, int hh, bool repaint);
        [DllImport("kernel32.dll")] public static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX m);
        [DllImport("kernel32.dll")] public static extern ulong GetTickCount64();
        [DllImport("ntdll.dll")] public static extern int NtQuerySystemInformation(int cls, IntPtr buf, int len, out int ret);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr CreateJobObject(IntPtr a, string name);
        [DllImport("kernel32.dll")] static extern bool SetInformationJobObject(IntPtr job, int cls, IntPtr info, uint len);
        [DllImport("kernel32.dll")] static extern bool AssignProcessToJobObject(IntPtr job, IntPtr proc);
        static IntPtr job;

        // Rattache un processus enfant : il est tué automatiquement si SideMonitor se ferme ou plante.
        public static void KillWithParent(Process p)
        {
            try
            {
                if (job == IntPtr.Zero)
                {
                    job = CreateJobObject(IntPtr.Zero, null);
                    const int size = 144; // JOBOBJECT_EXTENDED_LIMIT_INFORMATION (x64)
                    IntPtr buf = Marshal.AllocHGlobal(size);
                    Marshal.Copy(new byte[size], 0, buf, size);
                    Marshal.WriteInt32(buf, 16, 0x2000); // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
                    SetInformationJobObject(job, 9, buf, size);
                    Marshal.FreeHGlobal(buf);
                }
                AssignProcessToJobObject(job, p.Handle);
            }
            catch { }
        }
    }

    // ------------------------------------------------------------------ Charge processeur (par cœur)
    class CpuSampler
    {
        const int Entry = 48; // SYSTEM_PROCESSOR_PERFORMANCE_INFORMATION
        long[] pIdle, pTotal;

        public double[] Sample() // dernier élément = total
        {
            int n = Environment.ProcessorCount;
            int size = Entry * n, ret;
            IntPtr buf = Marshal.AllocHGlobal(size);
            try
            {
                if (Native.NtQuerySystemInformation(8, buf, size, out ret) != 0) return null;
                n = Math.Max(1, ret / Entry);
                bool first = pIdle == null || pIdle.Length != n;
                if (first) { pIdle = new long[n]; pTotal = new long[n]; }
                var res = new double[n + 1];
                long sIdle = 0, sTotal = 0;
                for (int i = 0; i < n; i++)
                {
                    long idle = Marshal.ReadInt64(buf, i * Entry);
                    long kern = Marshal.ReadInt64(buf, i * Entry + 8);
                    long user = Marshal.ReadInt64(buf, i * Entry + 16);
                    long total = kern + user;
                    long di = idle - pIdle[i], dt = total - pTotal[i];
                    pIdle[i] = idle; pTotal[i] = total;
                    if (first || dt <= 0) continue;
                    res[i] = Math.Max(0, Math.Min(100, (1 - (double)di / dt) * 100));
                    sIdle += di; sTotal += dt;
                }
                res[n] = sTotal > 0 ? Math.Max(0, Math.Min(100, (1 - (double)sIdle / sTotal) * 100)) : 0;
                return first ? null : res;
            }
            finally { Marshal.FreeHGlobal(buf); }
        }
    }

    // ------------------------------------------------------------------ Mesures lentes (WMI, en arrière-plan)
    class SlowSampler
    {
        public volatile float CpuPerf = -1; // % de la fréquence de base
        readonly object gate = new object();
        Dictionary<string, double[]> io = new Dictionary<string, double[]>();
        System.Threading.Timer timer;
        int busy;

        public void Start() { timer = new System.Threading.Timer(Tick, null, 500, 2000); }
        public void Stop() { if (timer != null) timer.Dispose(); }

        public double[] DiskIo(string name)
        {
            lock (gate) { double[] v; return io.TryGetValue(name, out v) ? v : null; }
        }

        void Tick(object _)
        {
            if (Interlocked.Exchange(ref busy, 1) == 1) return;
            try
            {
                var d = new Dictionary<string, double[]>();
                using (var s = new ManagementObjectSearcher("root\\CIMV2",
                    "SELECT Name, DiskReadBytesPersec, DiskWriteBytesPersec FROM Win32_PerfFormattedData_PerfDisk_LogicalDisk"))
                {
                    foreach (ManagementObject o in s.Get())
                    {
                        d[(string)o["Name"]] = new[] {
                            Convert.ToDouble(o["DiskReadBytesPersec"]), Convert.ToDouble(o["DiskWriteBytesPersec"]) };
                        o.Dispose();
                    }
                }
                lock (gate) io = d;
                using (var s = new ManagementObjectSearcher("root\\CIMV2",
                    "SELECT PercentProcessorPerformance FROM Win32_PerfFormattedData_Counters_ProcessorInformation WHERE Name='_Total'"))
                {
                    foreach (ManagementObject o in s.Get())
                    {
                        CpuPerf = Convert.ToSingle(o["PercentProcessorPerformance"]);
                        o.Dispose();
                    }
                }
            }
            catch { }
            finally { Interlocked.Exchange(ref busy, 0); }
        }
    }

    // ------------------------------------------------------------------ Carte graphique
    // NVIDIA : nvidia-smi (donne aussi la consommation). Autres cartes (AMD, Intel) : interfaces de Windows (WinGpu).
    class GpuMonitor
    {
        Process p;
        WinGpu win;
        System.Threading.Timer winTimer;
        int winBusy;
        public volatile bool Has;
        public string Name = "";
        public double Util = -1, Temp = -1, MemUsed, MemTotal, Clock = -1, Power = -1;

        public static string Exe
        {
            get
            {
                string s = Path.Combine(Environment.SystemDirectory, "nvidia-smi.exe");
                return File.Exists(s) ? s : null;
            }
        }

        public void Start()
        {
            if (p != null || win != null) return;
            // SIDEMONITOR_GPU=windows force la lecture par Windows, même avec une carte NVIDIA.
            if (Exe == null || string.Equals(Environment.GetEnvironmentVariable("SIDEMONITOR_GPU"), "windows",
                    StringComparison.OrdinalIgnoreCase)) { StartWindows(); return; }
            try
            {
                var psi = new ProcessStartInfo(Exe,
                    "--query-gpu=name,utilization.gpu,temperature.gpu,memory.used,memory.total,clocks.gr,power.draw " +
                    "--format=csv,noheader,nounits -lms 2000");
                psi.UseShellExecute = false; psi.CreateNoWindow = true;
                psi.RedirectStandardOutput = true; psi.RedirectStandardError = true;
                p = new Process { StartInfo = psi };
                p.OutputDataReceived += (s, e) => Parse(e.Data);
                p.ErrorDataReceived += (s, e) => { };
                p.Start();
                Native.KillWithParent(p);
                try { p.PriorityClass = ProcessPriorityClass.BelowNormal; } catch { }
                p.BeginOutputReadLine(); p.BeginErrorReadLine();
            }
            catch { p = null; StartWindows(); }
        }

        void StartWindows()
        {
            win = WinGpu.Open(0);
            if (win == null) return;
            Name = win.Name; MemTotal = win.MemTotal; Power = -1;
            winTimer = new System.Threading.Timer(WinTick, null, 0, 2000);
        }

        void WinTick(object _)
        {
            if (Interlocked.Exchange(ref winBusy, 1) == 1) return;
            try
            {
                var w = win;
                if (w == null) return;
                w.Sample();
                Util = w.Util; Temp = w.Temp; Clock = w.Clock; Power = w.Power;
                if (w.MemUsed >= 0) MemUsed = w.MemUsed;
                Has = true;
            }
            catch { }
            finally { Interlocked.Exchange(ref winBusy, 0); }
        }

        public void Stop()
        {
            Has = false;
            if (winTimer != null) { winTimer.Dispose(); winTimer = null; }
            if (win != null) { win.Close(); win = null; }
            if (p == null) return;
            try { if (!p.HasExited) p.Kill(); } catch { }
            try { p.Dispose(); } catch { }
            p = null;
        }

        static double Num(string s)
        {
            double v;
            return double.TryParse(s.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out v) ? v : -1;
        }

        void Parse(string line)
        {
            if (string.IsNullOrWhiteSpace(line)) return;
            var f = line.Split(',');
            if (f.Length < 7) return;
            Name = f[0].Trim();
            Util = Num(f[1]); Temp = Num(f[2]); MemUsed = Num(f[3]); MemTotal = Num(f[4]);
            Clock = Num(f[5]); Power = Num(f[6]);
            Has = true;
        }
    }

    // ------------------------------------------------------------------ Éléments d'interface
    static class Theme
    {
        public static readonly Brush Accent = Make(0x4F, 0xC3, 0xF7);
        public static readonly Brush Warn = Make(0xFF, 0xB7, 0x4D);
        public static readonly Brush Hot = Make(0xEF, 0x53, 0x50);
        public static readonly Brush Dim = Make(0x9A, 0xA4, 0xB2);
        public static readonly Brush Text = Make(0xF2, 0xF4, 0xF7);
        public static readonly Brush Track = MakeA(0x26, 0xFF, 0xFF, 0xFF);
        public static readonly Brush Line = MakeA(0x22, 0xFF, 0xFF, 0xFF);

        static Brush Make(byte r, byte g, byte b) { return MakeA(0xFF, r, g, b); }
        static Brush MakeA(byte a, byte r, byte g, byte b)
        {
            var br = new SolidColorBrush(Color.FromArgb(a, r, g, b)); br.Freeze(); return br;
        }
        public static Brush ForLevel(double pct) { return pct >= 90 ? Hot : pct >= 75 ? Warn : Accent; }
    }

    class Bar : Grid
    {
        readonly ColumnDefinition a = new ColumnDefinition(), b = new ColumnDefinition();
        readonly Border fill;

        public Bar(double h)
        {
            Height = h;
            ColumnDefinitions.Add(a); ColumnDefinitions.Add(b);
            var track = new Border { Background = Theme.Track, CornerRadius = new CornerRadius(h / 2) };
            Grid.SetColumnSpan(track, 2);
            Children.Add(track);
            fill = new Border { CornerRadius = new CornerRadius(h / 2) };
            Children.Add(fill);
            Set(0);
        }

        public void Set(double pct) { Set(pct, Theme.ForLevel(pct)); }
        public void Set(double pct, Brush color)
        {
            pct = Math.Max(0, Math.Min(100, pct));
            a.Width = new GridLength(Math.Max(pct, 0.001), GridUnitType.Star);
            b.Width = new GridLength(Math.Max(100 - pct, 0.001), GridUnitType.Star);
            fill.Background = color;
            fill.Visibility = pct < 0.5 ? Visibility.Hidden : Visibility.Visible;
        }
    }

    class Row
    {
        public TextBlock L, V, Sub;
        public Bar B;
        public StackPanel Root;
    }

    // ------------------------------------------------------------------ Fenêtre principale
    class SidebarWindow : Window
    {
        static readonly CultureInfo FR = new CultureInfo("fr-FR");

        readonly Settings S;
        readonly CpuSampler cpu = new CpuSampler();
        readonly SlowSampler slow = new SlowSampler();
        readonly GpuMonitor gpu = new GpuMonitor();
        readonly Stopwatch clock = Stopwatch.StartNew();
        readonly DispatcherTimer timer = new DispatcherTimer();
        readonly double baseMhz;
        readonly string cpuName;

        IntPtr hwnd;
        int cbMsg;
        bool appBar, docking, exiting;
        Native.RECT lastRect;
        int tick;

        WF.NotifyIcon tray;
        WF.ContextMenuStrip menu;
        WF.ToolStripMenuItem miShow, miRight, miLeft, miTop, miReserve, miGpu, miStartup;
        readonly List<WF.ToolStripMenuItem> miWidths = new List<WF.ToolStripMenuItem>();
        readonly List<WF.ToolStripMenuItem> miOpac = new List<WF.ToolStripMenuItem>();

        // Interface
        StackPanel rootPanel;
        TextBlock tTime, tDate, tUptime;
        Row rCpu, rFreq, rRam, rCommit, rGpuLoad, rGpuTemp, rGpuMem, rGpuClock, rGpuPower, rBatt;
        TextBlock tGpuName;
        StackPanel pGpu, pBatt, pDisks, pNet;
        UniformGrid gCores;
        readonly List<Bar> coreBars = new List<Bar>();
        readonly List<TextBlock> coreVals = new List<TextBlock>();
        readonly Dictionary<string, Row> diskRows = new Dictionary<string, Row>();
        readonly Dictionary<string, Row> netRows = new Dictionary<string, Row>();
        readonly Dictionary<string, long[]> netPrev = new Dictionary<string, long[]>();
        string diskSig = "", netSig = "";
        double lastNetT;

        public SidebarWindow()
        {
            S = Settings.Load();

            using (var k = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0"))
            {
                baseMhz = k != null && k.GetValue("~MHz") != null ? Convert.ToDouble(k.GetValue("~MHz")) : 0;
                string raw = k != null ? (k.GetValue("ProcessorNameString") as string ?? "") : "";
                raw = Regex.Replace(raw, @"\(R\)|\(TM\)|CPU|@.*$|\d+-Core Processor", "", RegexOptions.IgnoreCase);
                cpuName = Regex.Replace(raw, @"\s+", " ").Trim();
            }

            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            ResizeMode = ResizeMode.NoResize;
            ShowInTaskbar = false;
            ShowActivated = false;
            Topmost = S.Topmost;
            Title = "SideMonitor";
            Width = S.Width;
            Height = SystemParameters.WorkArea.Height;
            FontFamily = new FontFamily("Segoe UI");
            Foreground = Theme.Text;
            TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);
            ApplyBackground();
            BuildUi();
            ApplyBackground();
            BuildTray();

            SourceInitialized += OnSourceInitialized;
            Closing += (s, e) => { if (!exiting) { e.Cancel = true; Exit(); } };
            MouseRightButtonUp += (s, e) => menu.Show(WF.Cursor.Position);
            SystemEvents.DisplaySettingsChanged += OnDisplayChanged;

            timer.Interval = TimeSpan.FromSeconds(1);
            timer.Tick += (s, e) => Update();
            slow.Start();
            if (S.Gpu) gpu.Start();
        }

        void ApplyBackground()
        {
            // Alpha minimum de 1 : invisible à l'œil, mais la barre reste cliquable (clic droit, molette).
            byte alpha = (byte)Math.Max(1, Math.Round(S.Opacity * 255));
            Background = new SolidColorBrush(Color.FromArgb(alpha, 0x10, 0x13, 0x18));
            // Sur fond transparent, une ombre douce garde le texte lisible quel que soit le fond d'écran.
            if (rootPanel != null)
                rootPanel.Effect = S.Opacity < 0.5
                    ? new DropShadowEffect { Color = Colors.Black, ShadowDepth = 0, BlurRadius = 6, Opacity = 0.95 }
                    : null;
        }

        // ---------------------------------------------------------- Construction de l'interface
        static TextBlock T(string s, double size, Brush b, FontWeight w)
        {
            return new TextBlock { Text = s, FontSize = size, Foreground = b, FontWeight = w, TextTrimming = TextTrimming.CharacterEllipsis };
        }

        static void Header(Panel p, string title)
        {
            var d = new DockPanel { Margin = new Thickness(0, 18, 0, 6), LastChildFill = true };
            var t = T(title, 11, Theme.Accent, FontWeights.SemiBold);
            DockPanel.SetDock(t, Dock.Left);
            d.Children.Add(t);
            d.Children.Add(new Border { Height = 1, Background = Theme.Line, Margin = new Thickness(8, 1, 0, 0), VerticalAlignment = VerticalAlignment.Center });
            p.Children.Add(d);
        }

        static Row AddRow(Panel parent, string label, bool bar, bool sub = false)
        {
            var r = new Row();
            var sp = new StackPanel { Margin = new Thickness(0, 3, 0, 4) };
            var g = new Grid();
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            r.L = T(label, 12, Theme.Dim, FontWeights.Normal);
            r.V = T("—", 12, Theme.Text, FontWeights.SemiBold);
            r.V.Margin = new Thickness(8, 0, 0, 0);
            Grid.SetColumn(r.V, 1);
            g.Children.Add(r.L); g.Children.Add(r.V);
            sp.Children.Add(g);
            if (bar) { r.B = new Bar(5) { Margin = new Thickness(0, 4, 0, 0) }; sp.Children.Add(r.B); }
            if (sub) { r.Sub = T("", 11, Theme.Dim, FontWeights.Normal); r.Sub.Margin = new Thickness(0, 3, 0, 0); sp.Children.Add(r.Sub); }
            r.Root = sp;
            parent.Children.Add(sp);
            return r;
        }

        void BuildUi()
        {
            var root = rootPanel = new StackPanel { Margin = new Thickness(16, 10, 16, 16) };

            // Horloge
            tTime = T("--:--", 38, Theme.Text, FontWeights.Light);
            tDate = T("", 13, Theme.Dim, FontWeights.Normal);
            tUptime = T("", 11, Theme.Dim, FontWeights.Normal);
            tUptime.Margin = new Thickness(0, 3, 0, 0);
            tUptime.TextWrapping = TextWrapping.Wrap;
            root.Children.Add(tTime); root.Children.Add(tDate); root.Children.Add(tUptime);

            // Processeur
            Header(root, "PROCESSEUR");
            var name = T(cpuName, 11, Theme.Dim, FontWeights.Normal);
            name.Margin = new Thickness(0, 0, 0, 2);
            root.Children.Add(name);
            rCpu = AddRow(root, "Charge", true);
            rFreq = AddRow(root, "Fréquence", false);
            gCores = new UniformGrid { Columns = 2, Margin = new Thickness(0, 4, 0, 0) };
            for (int i = 0; i < Environment.ProcessorCount; i++)
            {
                var cell = new Grid { Margin = new Thickness(0, 2, i % 2 == 0 ? 10 : 0, 2) };
                cell.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(24) });
                cell.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                cell.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(32) });
                var l = T("C" + (i + 1), 10, Theme.Dim, FontWeights.Normal);
                var b = new Bar(4) { VerticalAlignment = VerticalAlignment.Center };
                var v = T("0 %", 10, Theme.Text, FontWeights.Normal);
                v.TextAlignment = TextAlignment.Right;
                Grid.SetColumn(b, 1); Grid.SetColumn(v, 2);
                cell.Children.Add(l); cell.Children.Add(b); cell.Children.Add(v);
                gCores.Children.Add(cell);
                coreBars.Add(b); coreVals.Add(v);
            }
            root.Children.Add(gCores);

            // Mémoire
            Header(root, "MÉMOIRE");
            rRam = AddRow(root, "Mémoire vive", true);
            rCommit = AddRow(root, "Mémoire virtuelle", true);

            // Carte graphique
            pGpu = new StackPanel { Visibility = Visibility.Collapsed };
            Header(pGpu, "CARTE GRAPHIQUE");
            tGpuName = T("", 11, Theme.Dim, FontWeights.Normal);
            tGpuName.Margin = new Thickness(0, 0, 0, 2);
            pGpu.Children.Add(tGpuName);
            rGpuLoad = AddRow(pGpu, "Charge", true);
            rGpuTemp = AddRow(pGpu, "Température", true);
            rGpuMem = AddRow(pGpu, "Mémoire vidéo", true);
            rGpuClock = AddRow(pGpu, "Fréquence", false);
            rGpuPower = AddRow(pGpu, "Consommation", false);
            root.Children.Add(pGpu);

            // Batterie
            pBatt = new StackPanel { Visibility = Visibility.Collapsed };
            Header(pBatt, "BATTERIE");
            rBatt = AddRow(pBatt, "Charge", true);
            root.Children.Add(pBatt);

            // Disques
            Header(root, "DISQUES");
            pDisks = new StackPanel();
            root.Children.Add(pDisks);

            // Réseau
            Header(root, "RÉSEAU");
            pNet = new StackPanel();
            root.Children.Add(pNet);

            var hint = T("Clic droit : options", 10, Theme.Line, FontWeights.Normal);
            hint.Margin = new Thickness(0, 18, 0, 0);
            hint.Foreground = Theme.Dim;
            hint.Opacity = 0.6;
            root.Children.Add(hint);

            Content = new ScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Hidden,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = root
            };
        }

        // ---------------------------------------------------------- Icône de notification
        WF.ToolStripMenuItem Item(string text, EventHandler click)
        {
            var mi = new WF.ToolStripMenuItem(text);
            mi.Click += click;
            return mi;
        }

        void BuildTray()
        {
            menu = new WF.ContextMenuStrip();
            miShow = Item("Masquer la barre", (s, e) => SetShown(!IsVisible));
            miRight = Item("Côté droit", (s, e) => { S.RightSide = true; Changed(true); });
            miLeft = Item("Côté gauche", (s, e) => { S.RightSide = false; Changed(true); });
            miTop = Item("Toujours au premier plan", (s, e) => { S.Topmost = !S.Topmost; Topmost = S.Topmost; Changed(false); });
            miReserve = Item("Réserver l'espace à l'écran", (s, e) => { S.Reserve = !S.Reserve; Changed(true); });
            miGpu = Item("Surveiller la carte graphique", (s, e) =>
            {
                S.Gpu = !S.Gpu;
                if (S.Gpu) gpu.Start(); else { gpu.Stop(); pGpu.Visibility = Visibility.Collapsed; }
                Changed(false);
            });

            var width = new WF.ToolStripMenuItem("Largeur");
            foreach (var w in new[] { new KeyValuePair<string, double>("Étroite", 210), new KeyValuePair<string, double>("Normale", 250), new KeyValuePair<string, double>("Large", 300) })
            {
                double val = w.Value;
                var mi = Item(w.Key, (s, e) => { S.Width = val; Width = val; Changed(true); });
                mi.Tag = val; width.DropDownItems.Add(mi); miWidths.Add(mi);
            }
            var opac = new WF.ToolStripMenuItem("Opacité du fond");
            foreach (var o in new[] { 0.0, 0.25, 0.5, 0.75, 0.88, 1.0 })
            {
                double val = o;
                string text = o == 0 ? "Transparent" : ((int)Math.Round(o * 100)) + " %";
                var mi = Item(text, (s, e) => { S.Opacity = val; ApplyBackground(); Changed(false); });
                mi.Tag = val; opac.DropDownItems.Add(mi); miOpac.Add(mi);
            }
            miStartup = Item("Démarrer avec Windows", (s, e) => { SetStartup(!GetStartup()); RefreshMenu(); });

            menu.Items.Add(miShow);
            menu.Items.Add(new WF.ToolStripSeparator());
            menu.Items.Add(miRight); menu.Items.Add(miLeft);
            menu.Items.Add(width); menu.Items.Add(opac);
            menu.Items.Add(new WF.ToolStripSeparator());
            menu.Items.Add(miTop); menu.Items.Add(miReserve); menu.Items.Add(miGpu); menu.Items.Add(miStartup);
            menu.Items.Add(new WF.ToolStripSeparator());
            menu.Items.Add(Item("Diagnostic carte graphique", (s, e) =>
            {
                try
                {
                    string f = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                        "SideMonitor-diagnostic.txt");
                    File.WriteAllText(f, WinGpu.Diagnose(), System.Text.Encoding.UTF8);
                    Process.Start("notepad.exe", "\"" + f + "\"");
                }
                catch (Exception ex) { App.Log(ex); }
            }));
            menu.Items.Add(Item("Quitter", (s, e) => Exit()));
            menu.Opening += (s, e) => RefreshMenu();

            SD.Icon icon;
            try { icon = SD.Icon.ExtractAssociatedIcon(Process.GetCurrentProcess().MainModule.FileName); }
            catch { icon = SD.SystemIcons.Application; }
            tray = new WF.NotifyIcon { Icon = icon, Text = "SideMonitor", ContextMenuStrip = menu, Visible = true };
            tray.MouseClick += (s, e) => { if (e.Button == WF.MouseButtons.Left) SetShown(!IsVisible); };
        }

        void RefreshMenu()
        {
            miShow.Text = IsVisible ? "Masquer la barre" : "Afficher la barre";
            miRight.Checked = S.RightSide; miLeft.Checked = !S.RightSide;
            miTop.Checked = S.Topmost; miReserve.Checked = S.Reserve;
            miGpu.Checked = S.Gpu; miGpu.Enabled = true;
            miStartup.Checked = GetStartup();
            foreach (var mi in miWidths) mi.Checked = Math.Abs((double)mi.Tag - S.Width) < 1;
            foreach (var mi in miOpac) mi.Checked = Math.Abs((double)mi.Tag - S.Opacity) < 0.01;
        }

        void Changed(bool redock)
        {
            S.Save();
            if (redock && IsVisible) { RemoveAppBar(); DockBar(); }
        }

        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        static bool GetStartup()
        {
            using (var k = Registry.CurrentUser.OpenSubKey(RunKey)) return k != null && k.GetValue("SideMonitor") != null;
        }
        static void SetStartup(bool on)
        {
            using (var k = Registry.CurrentUser.CreateSubKey(RunKey))
            {
                if (on) k.SetValue("SideMonitor", "\"" + Process.GetCurrentProcess().MainModule.FileName + "\"");
                else k.DeleteValue("SideMonitor", false);
            }
        }

        void SetShown(bool show)
        {
            if (show) { Show(); DockBar(); timer.Start(); }
            else { timer.Stop(); RemoveAppBar(); Hide(); }
        }

        void Exit()
        {
            exiting = true;
            timer.Stop();
            slow.Stop();
            gpu.Stop();
            RemoveAppBar();
            SystemEvents.DisplaySettingsChanged -= OnDisplayChanged;
            tray.Visible = false;
            tray.Dispose();
            Application.Current.Shutdown();
        }

        // ---------------------------------------------------------- Ancrage au bord de l'écran (AppBar)
        void OnSourceInitialized(object sender, EventArgs e)
        {
            hwnd = new WindowInteropHelper(this).Handle;
            int ex = Native.GetWindowLong(hwnd, -20);
            Native.SetWindowLong(hwnd, -20, ex | 0x80 | 0x08000000); // TOOLWINDOW | NOACTIVATE
            cbMsg = Native.RegisterWindowMessage("SideMonitorAppBarMessage");
            HwndSource.FromHwnd(hwnd).AddHook(WndProc);
            DockBar();
            Update();
            timer.Start();
        }

        void OnDisplayChanged(object sender, EventArgs e)
        {
            Dispatcher.BeginInvoke(new Action(() => { if (IsVisible) { RemoveAppBar(); DockBar(); } }));
        }

        double Scale()
        {
            var src = PresentationSource.FromVisual(this);
            return src != null && src.CompositionTarget != null ? src.CompositionTarget.TransformToDevice.M11 : 1.0;
        }

        Native.APPBARDATA NewAbd()
        {
            var d = new Native.APPBARDATA();
            d.cbSize = Marshal.SizeOf(typeof(Native.APPBARDATA));
            d.hWnd = hwnd;
            d.uCallbackMessage = (uint)cbMsg;
            return d;
        }

        void RemoveAppBar()
        {
            if (!appBar) return;
            var d = NewAbd();
            Native.SHAppBarMessage(Native.ABM_REMOVE, ref d);
            appBar = false;
            lastRect = new Native.RECT();
        }

        void DockBar()
        {
            if (hwnd == IntPtr.Zero || docking) return;
            docking = true;
            try
            {
                double sc = Scale();
                int wpx = (int)Math.Round(S.Width * sc);
                var screen = WF.Screen.PrimaryScreen;
                Native.RECT rc;

                if (S.Reserve)
                {
                    if (!appBar)
                    {
                        var n = NewAbd();
                        Native.SHAppBarMessage(Native.ABM_NEW, ref n);
                        appBar = true;
                    }
                    var b = screen.Bounds;
                    var wa = screen.WorkingArea;
                    var d = NewAbd();
                    d.uEdge = S.RightSide ? Native.ABE_RIGHT : Native.ABE_LEFT;
                    d.rc.top = wa.Top; d.rc.bottom = wa.Bottom;
                    if (S.RightSide) { d.rc.right = b.Right; d.rc.left = b.Right - wpx; }
                    else { d.rc.left = b.Left; d.rc.right = b.Left + wpx; }
                    Native.SHAppBarMessage(Native.ABM_QUERYPOS, ref d);
                    if (S.RightSide) d.rc.left = d.rc.right - wpx; else d.rc.right = d.rc.left + wpx;
                    Native.SHAppBarMessage(Native.ABM_SETPOS, ref d);
                    rc = d.rc;
                }
                else
                {
                    RemoveAppBar();
                    var wa = screen.WorkingArea;
                    rc.top = wa.Top; rc.bottom = wa.Bottom;
                    rc.left = S.RightSide ? wa.Right - wpx : wa.Left;
                    rc.right = rc.left + wpx;
                }

                lastRect = rc;
                Left = rc.left / sc; Top = rc.top / sc;
                Width = (rc.right - rc.left) / sc; Height = (rc.bottom - rc.top) / sc;
                Native.MoveWindow(hwnd, rc.left, rc.top, rc.right - rc.left, rc.bottom - rc.top, true);
            }
            finally { docking = false; }
        }

        IntPtr WndProc(IntPtr h, int msg, IntPtr w, IntPtr l, ref bool handled)
        {
            if (cbMsg != 0 && msg == cbMsg)
            {
                int code = w.ToInt32();
                if (code == Native.ABN_POSCHANGED && appBar)
                    Dispatcher.BeginInvoke(new Action(DockBar));
                else if (code == Native.ABN_FULLSCREENAPP)
                    Topmost = l == IntPtr.Zero && S.Topmost; // un jeu plein écran passe devant la barre
                handled = true;
            }
            return IntPtr.Zero;
        }

        // ---------------------------------------------------------- Mise à jour des valeurs
        static string Pct(double v) { return Math.Round(v).ToString("0", FR) + " %"; }
        static string Go(double bytes) { return (bytes / 1073741824.0).ToString(bytes >= 100 * 1073741824.0 ? "0" : "0.0", FR); }
        static string Speed(double bps)
        {
            if (bps < 1024) return bps.ToString("0", FR) + " o/s";
            if (bps < 1048576) return (bps / 1024).ToString("0", FR) + " Ko/s";
            return (bps / 1048576).ToString("0.0", FR) + " Mo/s";
        }

        void Update()
        {
            try
            {
                tick++;
                UpdateClock();
                UpdateCpu();
                UpdateMemory();
                UpdateGpu();
                UpdateNetwork();
                if (tick % 3 == 1) UpdateDisks();
                if (tick % 10 == 1) UpdateBattery();
            }
            catch (Exception ex) { App.Log(ex); }
        }

        void UpdateClock()
        {
            var now = DateTime.Now;
            tTime.Text = now.ToString("HH:mm", FR);
            string date = now.ToString("dddd d MMMM yyyy", FR);
            tDate.Text = char.ToUpper(date[0], FR) + date.Substring(1);

            var up = TimeSpan.FromMilliseconds(Native.GetTickCount64());
            string s = up.TotalDays >= 1
                ? string.Format(FR, "Allumé depuis {0} j {1} h", (int)up.TotalDays, up.Hours)
                : string.Format(FR, "Allumé depuis {0} h {1:00} min", up.Hours, up.Minutes);
            if (up.TotalDays >= 7) { s += " · pensez à redémarrer"; tUptime.Foreground = Theme.Warn; }
            else tUptime.Foreground = Theme.Dim;
            tUptime.Text = s;
        }

        void UpdateCpu()
        {
            var v = cpu.Sample();
            if (v != null)
            {
                double total = v[v.Length - 1];
                rCpu.V.Text = Pct(total);
                rCpu.B.Set(total);
                for (int i = 0; i < coreBars.Count && i < v.Length - 1; i++)
                {
                    coreBars[i].Set(v[i]);
                    coreVals[i].Text = Pct(v[i]);
                }
            }
            float perf = slow.CpuPerf;
            rFreq.V.Text = perf > 0 && baseMhz > 0 ? (baseMhz * perf / 100 / 1000).ToString("0.00", FR) + " GHz" : "—";
        }

        void UpdateMemory()
        {
            var m = new Native.MEMORYSTATUSEX();
            m.dwLength = (uint)Marshal.SizeOf(typeof(Native.MEMORYSTATUSEX));
            if (!Native.GlobalMemoryStatusEx(ref m)) return;
            double used = m.ullTotalPhys - m.ullAvailPhys;
            rRam.V.Text = Go(used) + " / " + Go(m.ullTotalPhys) + " Go";
            rRam.B.Set(used * 100 / m.ullTotalPhys);
            double cUsed = m.ullTotalPageFile - m.ullAvailPageFile;
            rCommit.V.Text = Go(cUsed) + " / " + Go(m.ullTotalPageFile) + " Go";
            rCommit.B.Set(cUsed * 100 / m.ullTotalPageFile);
        }

        void UpdateGpu()
        {
            if (!S.Gpu || !gpu.Has) { pGpu.Visibility = Visibility.Collapsed; return; }
            pGpu.Visibility = Visibility.Visible;
            tGpuName.Text = gpu.Name.Replace("NVIDIA ", "").Replace("AMD ", "").Replace("(TM)", "").Replace("(R)", "");
            if (gpu.Util >= 0) { rGpuLoad.V.Text = Pct(gpu.Util); rGpuLoad.B.Set(gpu.Util); }
            rGpuTemp.Root.Visibility = gpu.Temp >= 0 ? Visibility.Visible : Visibility.Collapsed;
            if (gpu.Temp >= 0)
            {
                rGpuTemp.V.Text = gpu.Temp.ToString("0", FR) + " °C";
                rGpuTemp.B.Set(gpu.Temp, gpu.Temp >= 85 ? Theme.Hot : gpu.Temp >= 75 ? Theme.Warn : Theme.Accent);
            }
            if (gpu.MemTotal > 0)
            {
                rGpuMem.V.Text = (gpu.MemUsed / 1024).ToString("0.0", FR) + " / " + (gpu.MemTotal / 1024).ToString("0", FR) + " Go";
                rGpuMem.B.Set(gpu.MemUsed * 100 / gpu.MemTotal);
            }
            rGpuClock.V.Text = gpu.Clock >= 0 ? gpu.Clock.ToString("0", FR) + " MHz" : "—";
            rGpuPower.Root.Visibility = gpu.Power >= 0 ? Visibility.Visible : Visibility.Collapsed;
            if (gpu.Power >= 0) rGpuPower.V.Text = gpu.Power.ToString("0", FR) + " W";
        }

        void UpdateBattery()
        {
            var ps = WF.SystemInformation.PowerStatus;
            if ((ps.BatteryChargeStatus & WF.BatteryChargeStatus.NoSystemBattery) != 0 || ps.BatteryLifePercent > 1)
            {
                pBatt.Visibility = Visibility.Collapsed;
                return;
            }
            pBatt.Visibility = Visibility.Visible;
            double pct = ps.BatteryLifePercent * 100;
            bool plugged = ps.PowerLineStatus == WF.PowerLineStatus.Online;
            rBatt.L.Text = plugged ? "Sur secteur" : "Sur batterie";
            rBatt.V.Text = Pct(pct);
            rBatt.B.Set(pct, pct <= 15 ? Theme.Hot : pct <= 30 ? Theme.Warn : Theme.Accent);
        }

        void UpdateDisks()
        {
            var drives = DriveInfo.GetDrives()
                .Where(d => (d.DriveType == DriveType.Fixed || d.DriveType == DriveType.Removable) && d.IsReady)
                .ToList();
            string sig = string.Join("|", drives.Select(d => d.Name));
            if (sig != diskSig)
            {
                diskSig = sig;
                pDisks.Children.Clear();
                diskRows.Clear();
                foreach (var d in drives)
                {
                    string label = d.Name.TrimEnd('\\');
                    try { if (!string.IsNullOrEmpty(d.VolumeLabel)) label += "  " + d.VolumeLabel; } catch { }
                    diskRows[d.Name] = AddRow(pDisks, label, true, true);
                }
            }
            foreach (var d in drives)
            {
                Row r;
                if (!diskRows.TryGetValue(d.Name, out r)) continue;
                double total = d.TotalSize, free = d.TotalFreeSpace;
                r.V.Text = Go(free) + " Go libres";
                r.B.Set((total - free) * 100 / total);
                string sub = "sur " + Go(total) + " Go";
                var io = slow.DiskIo(d.Name.TrimEnd('\\'));
                if (io != null) sub += "  ·  L " + Speed(io[0]) + "  ·  É " + Speed(io[1]);
                r.Sub.Text = sub;
            }
        }

        void UpdateNetwork()
        {
            double now = clock.Elapsed.TotalSeconds;
            double dt = now - lastNetT;
            lastNetT = now;

            var list = new List<KeyValuePair<NetworkInterface, string>>();
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback || ni.NetworkInterfaceType == NetworkInterfaceType.Tunnel) continue;
                string desc = ni.Description ?? "";
                if (desc.Contains("Hyper-V") || desc.Contains("VirtualBox") || desc.Contains("VMware") || desc.Contains("Loopback")) continue;
                string ip = null;
                foreach (var a in ni.GetIPProperties().UnicastAddresses)
                    if (a.Address.AddressFamily == AddressFamily.InterNetwork) { ip = a.Address.ToString(); break; }
                if (ip == null || ip.StartsWith("169.254.")) continue;
                list.Add(new KeyValuePair<NetworkInterface, string>(ni, ip));
            }

            string sig = string.Join("|", list.Select(p => p.Key.Id));
            if (sig != netSig)
            {
                netSig = sig;
                pNet.Children.Clear();
                netRows.Clear();
                foreach (var p in list) netRows[p.Key.Id] = AddRow(pNet, p.Key.Name, false, true);
                if (list.Count == 0) pNet.Children.Add(T("Aucune connexion", 12, Theme.Dim, FontWeights.Normal));
            }

            foreach (var p in list)
            {
                var ni = p.Key;
                Row r;
                if (!netRows.TryGetValue(ni.Id, out r)) continue;
                long rx, tx;
                try { var st = ni.GetIPStatistics(); rx = st.BytesReceived; tx = st.BytesSent; }
                catch { continue; }
                long[] prev;
                if (netPrev.TryGetValue(ni.Id, out prev) && dt > 0.2)
                {
                    double down = Math.Max(0, (rx - prev[0]) / dt), upl = Math.Max(0, (tx - prev[1]) / dt);
                    r.V.Text = "↓ " + Speed(down) + "   ↑ " + Speed(upl);
                }
                netPrev[ni.Id] = new[] { rx, tx };
                r.Sub.Text = p.Value;
            }
        }
    }

    // ------------------------------------------------------------------ Démarrage
    class App : Application
    {
        public static void Log(Exception ex)
        {
            try
            {
                Directory.CreateDirectory(Settings.Dir);
                File.AppendAllText(Path.Combine(Settings.Dir, "erreurs.log"), DateTime.Now + "  " + ex + "\r\n\r\n");
            }
            catch { }
        }

        [STAThread]
        public static void Main()
        {
            bool created;
            var mutex = new Mutex(true, @"Local\SideMonitor_Instance_Unique", out created);
            if (!created) return; // déjà lancé

            var app = new App { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            app.DispatcherUnhandledException += (s, e) => { Log(e.Exception); e.Handled = true; };
            AppDomain.CurrentDomain.UnhandledException += (s, e) => Log(e.ExceptionObject as Exception);
            var w = new SidebarWindow();
            w.Show();
            app.Run();
            GC.KeepAlive(mutex);
        }
    }
}
