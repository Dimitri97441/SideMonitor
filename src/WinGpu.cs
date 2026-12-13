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
                    Temp = t > 0 && t < 1500 ? t / 10.0 : -1;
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

        public void Sample()
        {
            SamplePerf();
            SampleKmt();
        }
    }
}
