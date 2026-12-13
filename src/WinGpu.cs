// Carte graphique de toute marque (AMD, Intel, NVIDIA) par les interfaces de Windows,
// les mêmes que le Gestionnaire des tâches : DXGI, compteurs « GPU Engine » et D3DKMT (WDDM 2.4+).
// Aucun pilote noyau, aucun outil du fabricant.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace SideMonitor
{
    class WinGpu
    {
        public string Name = "";
        public uint VendorId;
        public double Util = -1, Temp = -1, MemUsed = -1, MemTotal = -1, Clock = -1;

        string tag;            // « luid_0x00000000_0x0000ABCD », comme dans les noms des compteurs
        uint luidLow; int luidHigh;
        uint hAdapter;
        int node3D = 0;        // numéro du moteur 3D (pour la fréquence)
        bool kmtOk = true, pcOk = true;
        Dictionary<string, CounterSample> prev = new Dictionary<string, CounterSample>();

        // ---------------------------------------------------------------- Choix de la carte (DXGI)
        [ComImport, Guid("770aae78-f26f-4dba-a829-253c83d1b387"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IDXGIFactory1
        {
            void SetPrivateData(); void SetPrivateDataInterface(); void GetPrivateData(); void GetParent();
            void EnumAdapters(); void MakeWindowAssociation(); void GetWindowAssociation();
            void CreateSwapChain(); void CreateSoftwareAdapter();
            [PreserveSig] int EnumAdapters1(uint i, out IDXGIAdapter1 a);
        }

        [ComImport, Guid("29038f61-3839-4626-91fd-086879011a05"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IDXGIAdapter1
        {
            void SetPrivateData(); void SetPrivateDataInterface(); void GetPrivateData(); void GetParent();
            void EnumOutputs(); void GetDesc(); void CheckInterfaceSupport();
            [PreserveSig] int GetDesc1(out DESC1 d);
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct DESC1
        {
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Description;
            public uint VendorId, DeviceId, SubSysId, Revision;
            public UIntPtr DedicatedVideoMemory, DedicatedSystemMemory, SharedSystemMemory;
            public uint LuidLow; public int LuidHigh;
            public uint Flags;
        }

        [DllImport("dxgi.dll")] static extern int CreateDXGIFactory1(ref Guid riid, out IntPtr f);

        // Carte avec le plus de mémoire vidéo dédiée (la carte dédiée plutôt que la puce intégrée).
        // except : identifiant de fabricant à ignorer (0 = aucun).
        public static WinGpu Open(uint except)
        {
            WinGpu best = null;
            try
            {
                Guid iid = typeof(IDXGIFactory1).GUID;
                IntPtr pf;
                if (CreateDXGIFactory1(ref iid, out pf) != 0) return null;
                var f = (IDXGIFactory1)Marshal.GetObjectForIUnknown(pf);
                Marshal.Release(pf);
                ulong bestMem = 0;
                for (uint i = 0; i < 16; i++)
                {
                    IDXGIAdapter1 a;
                    if (f.EnumAdapters1(i, out a) != 0) break;
                    DESC1 d;
                    if (a.GetDesc1(out d) == 0 && (d.Flags & 2) == 0 && d.VendorId != 0x1414 && d.VendorId != except)
                    {
                        ulong mem = d.DedicatedVideoMemory.ToUInt64();
                        if (best == null || mem > bestMem)
                        {
                            bestMem = mem;
                            best = new WinGpu
                            {
                                Name = d.Description.Trim(), VendorId = d.VendorId,
                                luidLow = d.LuidLow, luidHigh = d.LuidHigh,
                                MemTotal = mem / 1048576.0,
                                tag = string.Format("luid_0x{0:X8}_0x{1:X8}", d.LuidHigh, d.LuidLow)
                            };
                        }
                    }
                    Marshal.ReleaseComObject(a);
                }
                Marshal.ReleaseComObject(f);
            }
            catch { }
            if (best != null) best.OpenKmt();
            return best;
        }

        // ---------------------------------------------------------------- Température et fréquence (D3DKMT)
        [StructLayout(LayoutKind.Sequential)] struct OPENLUID { public uint Low; public int High; public uint hAdapter; }
        [StructLayout(LayoutKind.Sequential)] struct QAI { public uint hAdapter; public int Type; public IntPtr pData; public uint Size; }
        [StructLayout(LayoutKind.Sequential)] struct CLOSE { public uint hAdapter; }

        [DllImport("gdi32.dll")] static extern int D3DKMTOpenAdapterFromLuid(ref OPENLUID p);
        [DllImport("gdi32.dll")] static extern int D3DKMTQueryAdapterInfo(ref QAI q);
        [DllImport("gdi32.dll")] static extern int D3DKMTCloseAdapter(ref CLOSE c);

        const int KMTQAITYPE_NODEPERFDATA = 61, KMTQAITYPE_ADAPTERPERFDATA = 62;

        void OpenKmt()
        {
            try
            {
                var o = new OPENLUID { Low = luidLow, High = luidHigh };
                if (D3DKMTOpenAdapterFromLuid(ref o) == 0) hAdapter = o.hAdapter; else kmtOk = false;
            }
            catch { kmtOk = false; }
        }

        public void Close()
        {
            if (hAdapter == 0) return;
            try { var c = new CLOSE { hAdapter = hAdapter }; D3DKMTCloseAdapter(ref c); } catch { }
            hAdapter = 0;
        }

        bool Query(int type, IntPtr buf, int size)
        {
            var q = new QAI { hAdapter = hAdapter, Type = type, pData = buf, Size = (uint)size };
            return D3DKMTQueryAdapterInfo(ref q) == 0;
        }

        void SampleKmt()
        {
            if (!kmtOk || hAdapter == 0) return;
            IntPtr buf = Marshal.AllocHGlobal(128);
            try
            {
                // D3DKMT_ADAPTER_PERFDATA : température en dixièmes de °C à l'octet 56.
                Marshal.Copy(new byte[128], 0, buf, 128);
                if (Query(KMTQAITYPE_ADAPTERPERFDATA, buf, 64) || Query(KMTQAITYPE_ADAPTERPERFDATA, buf, 72))
                {
                    long t = Marshal.ReadInt64(buf, 56);
                    Temp = t > 0 && t < 1500 ? t / 10.0          // dixièmes de °C (norme)
                         : t >= 1500 && t < 150000 ? t / 1000.0  // millièmes, au cas où
                         : -1;
                }
                else Temp = -1;

                // D3DKMT_NODE_PERFDATA : fréquence du moteur 3D en Hz à l'octet 8.
                Marshal.Copy(new byte[128], 0, buf, 128);
                Marshal.WriteInt32(buf, 0, node3D);
                if (Query(KMTQAITYPE_NODEPERFDATA, buf, 56))
                {
                    long hz = Marshal.ReadInt64(buf, 8);
                    Clock = hz > 0 ? hz / 1e6 : -1;
                }
                else Clock = -1;

                if (Temp < 0 && Clock < 0) kmtOk = false; // pilote trop ancien : inutile d'insister
            }
            catch { kmtOk = false; }
            finally { Marshal.FreeHGlobal(buf); }
        }

        // ---------------------------------------------------------------- Charge et mémoire (compteurs de performance)
        void SamplePerf()
        {
            if (!pcOk) return;
            try
            {
                var eng = new PerformanceCounterCategory("GPU Engine").ReadCategory()["Utilization Percentage"];
                var cur = new Dictionary<string, CounterSample>();
                var byEngine = new Dictionary<string, double>();
                if (eng != null)
                {
                    foreach (InstanceData d in eng.Values)
                    {
                        string n = d.InstanceName;
                        if (n.IndexOf(tag, StringComparison.OrdinalIgnoreCase) < 0) continue;
                        cur[n] = d.Sample;
                        int e = n.IndexOf("_eng_", StringComparison.Ordinal);
                        if (e < 0) continue;
                        string key = n.Substring(e + 1); // « eng_0_engtype_3D »
                        if (key.EndsWith("engtype_3D", StringComparison.OrdinalIgnoreCase))
                        {
                            int k; var parts = key.Split('_');
                            if (parts.Length > 1 && int.TryParse(parts[1], out k)) node3D = k;
                        }
                        CounterSample p;
                        if (!prev.TryGetValue(n, out p)) continue;
                        double v = CounterSample.Calculate(p, d.Sample);
                        double s; byEngine.TryGetValue(key, out s);
                        byEngine[key] = s + v;
                    }
                }
                bool first = prev.Count == 0;
                prev = cur;
                double max = 0;
                foreach (double v in byEngine.Values) if (v > max) max = v;
                if (!first) Util = Math.Min(100, max);

                var mem = new PerformanceCounterCategory("GPU Adapter Memory").ReadCategory()["Dedicated Usage"];
                if (mem != null)
                {
                    foreach (InstanceData d in mem.Values)
                        if (d.InstanceName.StartsWith(tag, StringComparison.OrdinalIgnoreCase))
                        { MemUsed = d.RawValue / 1048576.0; break; }
                }
            }
            catch { pcOk = false; }
        }

        AmdAdl adl;
        bool adlTried;

        public void Sample()
        {
            SamplePerf();
            SampleKmt();
            if (VendorId != 0x1002) return;

            // Carte AMD : la bibliothèque du pilote AMD (ADL) donne la température et la consommation
            // quand l'interface générique de Windows ne les donne pas.
            if (!adlTried) { adlTried = true; adl = AmdAdl.Open(Name); }
            if (adl == null) return;
            double t, w, mhz;
            if (!adl.Read(out t, out w, out mhz)) return;
            if (Temp < 0 && t > 0) Temp = t;
            if (w > 0) Power = w;
            if (Clock < 0 && mhz > 0) Clock = mhz;
        }

        public double Power = -1;

        // ---------------------------------------------------------------- Diagnostic (menu clic droit)
        public static string Diagnose()
        {
            var sb = new System.Text.StringBuilder();
            sb.AppendLine("SideMonitor - diagnostic carte graphique - " + DateTime.Now);
            try
            {
                using (var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion"))
                    sb.AppendLine("Windows : " + k.GetValue("ProductName") + " " + k.GetValue("DisplayVersion") + " build " + k.GetValue("CurrentBuild"));
            }
            catch { }
            try
            {
                using (var s = new System.Management.ManagementObjectSearcher("SELECT Name, DriverVersion, DriverDate FROM Win32_VideoController"))
                    foreach (System.Management.ManagementObject o in s.Get())
                        sb.AppendLine("Pilote : " + o["Name"] + " | version " + o["DriverVersion"] + " | " + o["DriverDate"]);
            }
            catch (Exception ex) { sb.AppendLine("WMI : " + ex.Message); }

            sb.AppendLine();
            WinGpu g = null;
            try { g = Open(0); } catch (Exception ex) { sb.AppendLine("DXGI : " + ex.Message); }
            if (g == null) { sb.AppendLine("Aucune carte graphique trouvée par DXGI."); return sb.ToString(); }
            sb.AppendLine(string.Format("Carte choisie : {0} | fabricant 0x{1:X4} | {2:0} Mo | {3}", g.Name, g.VendorId, g.MemTotal, g.tag));
            sb.AppendLine("D3DKMT ouverture : " + (g.hAdapter != 0 ? "ok" : "échec"));
            if (g.hAdapter != 0)
            {
                IntPtr buf = Marshal.AllocHGlobal(128);
                try
                {
                    foreach (int size in new[] { 64, 72 })
                    {
                        Marshal.Copy(new byte[128], 0, buf, 128);
                        var q = new QAI { hAdapter = g.hAdapter, Type = KMTQAITYPE_ADAPTERPERFDATA, pData = buf, Size = (uint)size };
                        int r = D3DKMTQueryAdapterInfo(ref q);
                        sb.AppendLine(string.Format("  ADAPTERPERFDATA taille {0} : code 0x{1:X8} | temp brute {2} | ventilateur {3} tr/min | puissance {4}",
                            size, r, Marshal.ReadInt64(buf, 56), Marshal.ReadInt32(buf, 48), Marshal.ReadInt32(buf, 52)));
                    }
                }
                finally { Marshal.FreeHGlobal(buf); }
            }
            for (int i = 0; i < 3; i++)
            {
                g.Sample();
                sb.AppendLine(string.Format("Mesure {0} : charge {1:0.0} % | temp {2:0.0} °C | mémoire {3:0} Mo | fréquence {4:0} MHz | conso {5:0} W",
                    i + 1, g.Util, g.Temp, g.MemUsed, g.Clock, g.Power));
                System.Threading.Thread.Sleep(1000);
            }
            sb.AppendLine("Compteurs de performance : " + (g.pcOk ? "ok" : "échec") + " | D3DKMT : " + (g.kmtOk ? "ok" : "échec")
                + " | AMD ADL : " + (g.adl != null ? "ok (mode " + g.adl.mode + ")" : g.VendorId == 0x1002 ? "échec" : "non utilisé"));
            g.Close();

            sb.AppendLine();
            AmdAdl.Diagnose(sb);
            return sb.ToString();
        }
    }

    // ------------------------------------------------------------------ AMD Display Library (atiadlxx.dll, installée avec le pilote AMD)
    // Bibliothèque en mode utilisateur, celle qu'utilise le logiciel AMD : pas de pilote noyau ajouté.
    class AmdAdl
    {
        delegate IntPtr AllocCb(int size);
        static readonly AllocCb alloc = size => Marshal.AllocCoTaskMem(size); // gardé en vie : appelé par ADL

        [DllImport("atiadlxx.dll")] static extern int ADL2_Main_Control_Create(AllocCb cb, int connected, out IntPtr ctx);
        [DllImport("atiadlxx.dll")] static extern int ADL2_Adapter_NumberOfAdapters_Get(IntPtr ctx, out int n);
        [DllImport("atiadlxx.dll")] static extern int ADL2_Adapter_AdapterInfo_Get(IntPtr ctx, IntPtr info, int size);
        [DllImport("atiadlxx.dll")] static extern int ADL2_New_QueryPMLogData_Get(IntPtr ctx, int adapter, IntPtr output);
        [DllImport("atiadlxx.dll")] static extern int ADL2_OverdriveN_Temperature_Get(IntPtr ctx, int adapter, int type, out int milli);
        [DllImport("atiadlxx.dll")] static extern int ADL2_Overdrive5_Temperature_Get(IntPtr ctx, int adapter, int ctl, ref ADLTemperature t);

        [StructLayout(LayoutKind.Sequential)] struct ADLTemperature { public int iSize, iTemperature; }

        const int InfoSize = 1572;                 // AdapterInfo (Windows)
        const int LogSize = 4 + 256 * 8;           // ADLPMLogDataOutput
        const int GFXCLK = 1, TEMP_EDGE = 8, ASIC_POWER = 23, TEMP_GFX = 28, TEMP_HOTSPOT = 27;

        IntPtr ctx; int index = -1;
        internal int mode;                         // 1 = PMLog (RX 5000 et plus), 2 = OverdriveN, 3 = Overdrive5

        public static void Diagnose(System.Text.StringBuilder sb)
        {
            string dll = System.IO.Path.Combine(Environment.SystemDirectory, "atiadlxx.dll");
            sb.AppendLine("AMD ADL : atiadlxx.dll " + (System.IO.File.Exists(dll) ? "présente" : "absente"));
            if (!System.IO.File.Exists(dll)) return;
            try
            {
                IntPtr ctx; int n;
                int r = ADL2_Main_Control_Create(alloc, 1, out ctx);
                sb.AppendLine("  Main_Control_Create : " + r);
                if (r != 0) return;
                r = ADL2_Adapter_NumberOfAdapters_Get(ctx, out n);
                sb.AppendLine("  NumberOfAdapters : " + r + " | " + n);
                if (r != 0 || n <= 0 || n > 64) return;
                IntPtr buf = Marshal.AllocHGlobal(InfoSize * n);
                try
                {
                    Marshal.Copy(new byte[InfoSize * n], 0, buf, InfoSize * n);
                    for (int i = 0; i < n; i++) Marshal.WriteInt32(buf, i * InfoSize, InfoSize);
                    r = ADL2_Adapter_AdapterInfo_Get(ctx, buf, InfoSize * n);
                    sb.AppendLine("  AdapterInfo_Get : " + r);
                    var done = new HashSet<int>();
                    for (int i = 0; i < n; i++)
                    {
                        IntPtr e = buf + i * InfoSize;
                        int idx = Marshal.ReadInt32(e, 4), bus = Marshal.ReadInt32(e, 264), vendor = Marshal.ReadInt32(e, 276);
                        string name = Marshal.PtrToStringAnsi(e + 280) ?? "";
                        sb.AppendLine(string.Format("  [{0}] bus {1} | fabricant {2} | {3}", idx, bus, vendor, name));
                        if (!done.Add(bus)) continue;

                        IntPtr o = Marshal.AllocHGlobal(LogSize);
                        try
                        {
                            Marshal.Copy(new byte[LogSize], 0, o, LogSize);
                            Marshal.WriteInt32(o, 0, LogSize);
                            int rr = ADL2_New_QueryPMLogData_Get(ctx, idx, o);
                            var s = new System.Text.StringBuilder();
                            if (rr == 0)
                                for (int k = 1; k < 64; k++)
                                    if (Marshal.ReadInt32(o, 4 + k * 8) != 0) s.Append(" " + k + "=" + Marshal.ReadInt32(o, 8 + k * 8));
                            sb.AppendLine("      PMLog : " + rr + " |" + s);
                        }
                        finally { Marshal.FreeHGlobal(o); }
                        int milli;
                        try { sb.AppendLine("      OverdriveN temp : " + ADL2_OverdriveN_Temperature_Get(ctx, idx, 1, out milli) + " | " + milli); }
                        catch (Exception ex) { sb.AppendLine("      OverdriveN : " + ex.GetType().Name); }
                        var t = new ADLTemperature { iSize = 8 };
                        try { sb.AppendLine("      Overdrive5 temp : " + ADL2_Overdrive5_Temperature_Get(ctx, idx, 0, ref t) + " | " + t.iTemperature); }
                        catch (Exception ex) { sb.AppendLine("      Overdrive5 : " + ex.GetType().Name); }
                    }
                }
                finally { Marshal.FreeHGlobal(buf); }
            }
            catch (Exception ex) { sb.AppendLine("  Erreur : " + ex.GetType().Name + " " + ex.Message); }
        }

        public static AmdAdl Open(string dxgiName)
        {
            try
            {
                var a = new AmdAdl();
                if (ADL2_Main_Control_Create(alloc, 1, out a.ctx) != 0 || a.ctx == IntPtr.Zero) return null;
                int n;
                if (ADL2_Adapter_NumberOfAdapters_Get(a.ctx, out n) != 0 || n <= 0 || n > 64) return null;
                IntPtr buf = Marshal.AllocHGlobal(InfoSize * n);
                var candidates = new List<int>();
                try
                {
                    Marshal.Copy(new byte[InfoSize * n], 0, buf, InfoSize * n);
                    for (int i = 0; i < n; i++) Marshal.WriteInt32(buf, i * InfoSize, InfoSize);
                    if (ADL2_Adapter_AdapterInfo_Get(a.ctx, buf, InfoSize * n) != 0) return null;
                    var seenBus = new HashSet<int>();
                    for (int pass = 0; pass < 2; pass++)            // d'abord le nom identique à celui de Windows
                        for (int i = 0; i < n; i++)
                        {
                            IntPtr e = buf + i * InfoSize;
                            int idx = Marshal.ReadInt32(e, 4);
                            int bus = Marshal.ReadInt32(e, 4 + 4 + 256);
                            int vendor = Marshal.ReadInt32(e, 4 + 4 + 256 + 12);
                            string name = Marshal.PtrToStringAnsi(e + 4 + 4 + 256 + 16) ?? "";
                            if (vendor != 0x1002 && vendor != 1002) continue; // ADL écrit parfois 1002 en décimal
                            bool same = name.Trim().Equals(dxgiName.Trim(), StringComparison.OrdinalIgnoreCase);
                            if ((pass == 0) != same) continue;
                            if (seenBus.Add(bus * 1000 + pass)) candidates.Add(idx);
                        }
                }
                finally { Marshal.FreeHGlobal(buf); }

                foreach (int idx in candidates)
                {
                    a.index = idx;
                    foreach (int m in new[] { 1, 2, 3 })
                    {
                        a.mode = m;
                        double t, w, c;
                        if (a.Read(out t, out w, out c) && t > 0) return a;
                    }
                }
            }
            catch { } // pas de pilote AMD (DllNotFoundException) ou fonction absente
            return null;
        }

        public bool Read(out double temp, out double watts, out double mhz)
        {
            temp = watts = mhz = -1;
            try
            {
                if (mode == 1)
                {
                    IntPtr o = Marshal.AllocHGlobal(LogSize);
                    try
                    {
                        Marshal.Copy(new byte[LogSize], 0, o, LogSize);
                        Marshal.WriteInt32(o, 0, LogSize);
                        if (ADL2_New_QueryPMLogData_Get(ctx, index, o) != 0) return false;
                        Func<int, int> get = s => Marshal.ReadInt32(o, 4 + s * 8) != 0 ? Marshal.ReadInt32(o, 8 + s * 8) : -1;
                        int t = get(TEMP_EDGE);
                        if (t <= 0) t = get(TEMP_GFX);
                        if (t <= 0) t = get(TEMP_HOTSPOT);
                        temp = t > 0 && t < 150 ? t : -1;
                        int w = get(ASIC_POWER);
                        watts = w > 0 && w < 1000 ? w : -1;
                        int c = get(GFXCLK);
                        mhz = c > 0 ? c : -1;
                        return temp > 0 || watts > 0;
                    }
                    finally { Marshal.FreeHGlobal(o); }
                }
                if (mode == 2)
                {
                    int milli;
                    if (ADL2_OverdriveN_Temperature_Get(ctx, index, 1, out milli) != 0) return false;
                    temp = milli > 1000 ? milli / 1000.0 : milli > 0 ? milli : -1;
                    return temp > 0;
                }
                if (mode == 3)
                {
                    var t = new ADLTemperature { iSize = 8 };
                    if (ADL2_Overdrive5_Temperature_Get(ctx, index, 0, ref t) != 0) return false;
                    temp = t.iTemperature > 1000 ? t.iTemperature / 1000.0 : -1;
                    return temp > 0;
                }
            }
            catch { mode = 0; }
            return false;
        }
    }
}
