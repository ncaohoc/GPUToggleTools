// Background sampler of the OSD: runs every 100 ms and publishes a snapshot every 0.5 s for the game
// in front. The calls that reach a GPU driver (NVML, perf counters, DXGI, PnP) are spread over different
// ticks and kept slow, so opening the OSD never fires them all at once at an eGPU behind Thunderbolt / USB4.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Windows.Forms;

namespace GpuToggle
{
    class OsdSampler
    {
        public volatile List<GpuInfo> Gpus = new List<GpuInfo>();
        public volatile string GpuChoice = "auto";      // "auto" = the GPU the game in front runs on, else an InstanceId
        readonly object snapLock = new object();
        OsdSnapshot latest;
        Thread thread;
        volatile bool running;

        public OsdSnapshot Latest { get { lock (snapLock) return latest; } }

        // sampler-thread state
        Dictionary<string, CounterSample> enginePrev = new Dictionary<string, CounterSample>();
        Dictionary<string, float> luidLoad = new Dictionary<string, float>();
        Dictionary<int, Dictionary<string, float>> pidLoad = new Dictionary<int, Dictionary<string, float>>();
        Dictionary<string, long> vramUsed = new Dictionary<string, long>();
        List<DxgiAdapter> adapters = new List<DxgiAdapter>();
        DateTime adaptersAt = DateTime.MinValue;
        Dictionary<string, IntPtr> nvml = new Dictionary<string, IntPtr>();
        int nvmlGen = -1;
        DateTime nvmlRetryAt = DateTime.MinValue;
        List<GpuInfo> adaptersFor;
        DateTime chainAt = DateTime.MinValue;
        public volatile bool UseNvml = true;     // off: no NVIDIA driver calls at all (load / VRAM from Windows counters)
        string pcieFor;
        double pcieTheo, pcieMeasRx, pcieMeasTx;
        DateTime pcieAt = DateTime.MinValue;
        double sumRx, sumTx;
        int nPcie;
        float cpuTemp = -1, lhmGpuTemp = -1;
        string cpuTempSrc = "";
        IntPtr hzWnd;
        int hz;
        DateTime hzAt = DateTime.MinValue;
        IntPtr gameWnd;
        uint gamePid, namePid;
        string appName = "";
        GpuInfo autoGpu, lastGpu;
        public const int PcieGraphPoints = 20;
        readonly float[] pcieRxHist = NewHist(), pcieTxHist = NewHist();
        readonly float[] gpuHist = NewHist(), vramHist = NewHist(), cpuHist = NewHist(), cpuMaxHist = NewHist(), ramHist = NewHist();
        readonly BottleneckJudge judge = new BottleneckJudge();
        readonly uint selfPid = (uint)Process.GetCurrentProcess().Id;

        public void Start()
        {
            if (running) return;
            running = true;
            thread = new Thread(Loop);
            thread.IsBackground = true;
            thread.Name = "OSD sampler";
            thread.Start();
        }

        public void Stop()
        {
            running = false;
            if (thread != null) { thread.Join(1500); thread = null; }
            lock (snapLock) latest = null;
            judge.Clear();
            ClearGpuHist();
            ClearHist(cpuHist); ClearHist(cpuMaxHist); ClearHist(ramHist);
        }

        void ClearGpuHist() { ClearHist(pcieRxHist); ClearHist(pcieTxHist); ClearHist(gpuHist); ClearHist(vramHist); }

        static float[] NewHist() { var a = new float[PcieGraphPoints]; ClearHist(a); return a; }
        static void ClearHist(float[] a) { for (int i = 0; i < a.Length; i++) a[i] = -1; }
        static float[] Push(float[] a, double v)
        {
            Array.Copy(a, 1, a, 0, a.Length - 1);
            a[a.Length - 1] = (float)v;
            return (float[])a.Clone();
        }

        void Loop()
        {
            int tick = 0;
            while (running)
            {
                var t0 = DateTime.Now;
                try { Step(tick++); } catch { }
                int wait = 100 - (int)(DateTime.Now - t0).TotalMilliseconds;
                if (wait > 0) Thread.Sleep(wait);
            }
        }

        GpuInfo CurrentGpu()
        {
            var list = Gpus;
            string choice = GpuChoice;
            if (choice != "auto")
                foreach (var g in list) if (g.InstanceId == choice) return g;
            if (autoGpu != null) foreach (var g in list) if (g.InstanceId == autoGpu.InstanceId) return g;
            foreach (var g in list) if (g.IsNvidia) return g;
            return list.Count > 0 ? list[0] : null;
        }

        // NVML handle of the GPU. Handles die when NVML is reset (a GPU was switched): look them up again
        // then, and retry a GPU NVML did not find at most every 10 s.
        IntPtr NvmlHandle(GpuInfo g, bool mayLookUp)
        {
            if (!UseNvml || g == null || !g.IsNvidia) return IntPtr.Zero;
            int gen = Nvml.Generation;
            if (gen != nvmlGen) { nvml.Clear(); nvmlGen = gen; }
            IntPtr h;
            if (nvml.TryGetValue(g.InstanceId, out h) && (h != IntPtr.Zero || DateTime.Now < nvmlRetryAt)) return h;
            if (!mayLookUp) return IntPtr.Zero;
            try { h = Nvml.Find(g.VenId, g.DevId); } catch { h = IntPtr.Zero; }
            if (h == IntPtr.Zero) nvmlRetryAt = DateTime.Now.AddSeconds(10);
            nvmlGen = Nvml.Generation;
            nvml[g.InstanceId] = h;
            return h;
        }

        DxgiAdapter Adapter(GpuInfo g)
        {
            if (g == null) return null;
            foreach (var a in adapters) if (a.Ven == g.VenId && a.Dev == g.DevId) return a;
            return null;
        }

        // Tick plan (100 ms each, 10 per second). Snapshot on tick % 5 == 0; the driver calls land elsewhere:
        //   % 5 == 2  NVML PCIe throughput (2 per second; each call blocks ~20 ms in the driver)
        //   % 10 == 3 GPU engine perf counters      % 10 == 8 GPU memory perf counters
        //   % 20 == 6 NVML handle lookup / retry    % 20 == 15 NVML link gen / width
        //   % 20 == 12 CPU temperature (WMI / ACPI)
        //   DXGI adapter list and PCIe chain: only when the GPU list changes, else once a minute.
        void Step(int tick)
        {
            GpuInfo gpu = CurrentGpu();
            IntPtr h = NvmlHandle(gpu, tick % 20 == 6);

            if (tick % 5 == 2)
            {
                double rx, tx;
                if (h != IntPtr.Zero && Nvml.Throughput(h, out rx, out tx)) { sumRx += rx; sumTx += tx; nPcie++; }
                return;
            }
            if (tick % 10 == 3)
            {
                try { luidLoad = PerfGpu.Load(ref enginePrev, out pidLoad); } catch { }
                PickAutoGpu(gamePid);
                return;
            }
            if (tick % 10 == 8) { try { vramUsed = PerfGpu.DedicatedUsage(); } catch { } return; }
            if (tick % 20 == 12) { cpuTemp = HwSensors.Read(out cpuTempSrc, out lhmGpuTemp); return; }
            if (tick % 20 == 15)
            {
                if (h != IntPtr.Zero)
                {
                    int gen, width;
                    try { Nvml.Link(h, out gen, out width); pcieTheo = Math.Max(pcieTheo, PcieLink.LaneGBs(gen) * width * 1e9); } catch { }
                }
                return;
            }
            if (tick % 5 != 0)
            {
                var list = Gpus;
                if (list != adaptersFor || (DateTime.Now - adaptersAt).TotalSeconds > 60)
                {
                    try { adapters = Dxgi.List(); } catch { }
                    adaptersFor = list;
                    adaptersAt = DateTime.Now;
                }
                return;
            }

            var s = new OsdSnapshot();
            ForegroundGame(s);

            float ct, cm;
            if (CpuRam.Cpu(out ct, out cm)) { s.CpuLoad = ct; s.CpuMaxCore = cm; }
            CpuRam.Ram(out s.RamUsed, out s.RamTotal);
            s.CpuTemp = cpuTemp;
            s.CpuTempSource = cpuTempSrc;

            if (gpu != lastGpu) { sumRx = sumTx = 0; nPcie = 0; lastGpu = gpu; ClearGpuHist(); }
            if (gpu != null)
            {
                s.GpuName = gpu.Name;
                s.GpuNvidia = gpu.IsNvidia;
                var ad = Adapter(gpu);
                float l;
                long used;
                if (ad != null && luidLoad.TryGetValue(ad.Luid, out l)) s.GpuLoad = l;
                if (ad != null && ad.DedicatedTotal > 0 && vramUsed.TryGetValue(ad.Luid, out used)) { s.VramUsed = used; s.VramTotal = ad.DedicatedTotal; }
                if (h != IntPtr.Zero)
                {
                    float load, temp, watts, limit;
                    double vu, vt;
                    try
                    {
                        Nvml.Basic(h, out load, out temp, out watts, out limit, out vu, out vt);
                        if (load >= 0) s.GpuLoad = load;
                        if (temp > 0) s.GpuTemp = temp;
                        s.GpuPower = watts; s.GpuPowerLimit = limit;
                        if (vt > 0) { s.VramUsed = vu; s.VramTotal = vt; }
                    }
                    catch { }
                }
                else if (gpu.VenId != PciVendor.Intel) s.GpuTemp = lhmGpuTemp;   // AMD (or NVML off): only if LibreHardwareMonitor runs
                PcieRefs(gpu, s);
            }
            if (nPcie > 0) { s.PcieRx = sumRx / nPcie; s.PcieTx = sumTx / nPcie; }
            s.PcieRxGraph = Push(pcieRxHist, s.PcieRx);
            s.PcieTxGraph = Push(pcieTxHist, s.PcieTx);
            s.GpuGraph = Push(gpuHist, s.GpuLoad);
            s.VramGraph = Push(vramHist, s.VramPct);
            s.CpuGraph = Push(cpuHist, s.CpuLoad);
            s.CpuMaxGraph = Push(cpuMaxHist, s.CpuMaxCore);
            s.RamGraph = Push(ramHist, s.RamPct);
            sumRx = sumTx = 0;
            nPcie = 0;

            s.Frames = FrameCounter.Running ? FrameCounter.Get(s.Pid) : null;
            s.FpsError = OsdSettings.UseEtw ? FrameCounter.Error : "FPS is switched off (Measure with).";
            s.RefreshHz = RefreshHz(s.Hwnd);
            s.Verdict = judge.Judge(s);
            lock (snapLock) latest = s;
        }

        // The window in front is the game. When it is this app (looking at the OSD page), keep the last game.
        void ForegroundGame(OsdSnapshot s)
        {
            uint pid;
            IntPtr w = Foreground.Window(out pid);
            if (pid != 0 && pid != selfPid) { gameWnd = w; gamePid = pid; }
            s.Hwnd = gameWnd;
            s.Pid = gamePid;
            if (gamePid != namePid)
            {
                namePid = gamePid;
                try { using (var p = Process.GetProcessById((int)gamePid)) appName = p.ProcessName; } catch { appName = ""; }
            }
            s.App = appName;
        }

        // Auto mode: the GPU the game in front renders on (its busiest GPU in the per-process engine counters).
        void PickAutoGpu(uint pid)
        {
            Dictionary<string, float> per;
            string best = null;
            float bestValue = 0.5f;
            if (pidLoad.TryGetValue((int)pid, out per))
                foreach (var kv in per) if (kv.Value > bestValue) { best = kv.Key; bestValue = kv.Value; }
            if (best == null) return;     // game idle or not on a GPU: keep the previous pick
            foreach (var a in adapters)
                if (a.Luid == best)
                    foreach (var g in Gpus)
                        if (g.VenId == a.Ven && g.DevId == a.Dev) { autoGpu = g; return; }
        }

        // 100 % = what the bandwidth test measured, else the theoretical link (the faster of the link Windows
        // reports and the one NVML sees under load, because idle links drop to a lower PCIe gen).
        // 100 % = what the bandwidth test measured, else the theoretical link (the faster of the link Windows
        // reports and the one NVML sees under load, because idle links drop to a lower PCIe gen).
        void PcieRefs(GpuInfo g, OsdSnapshot s)
        {
            bool newGpu = pcieFor != g.InstanceId;
            if (newGpu || (DateTime.Now - pcieAt).TotalSeconds > 10)
            {
                if (newGpu) pcieTheo = 0;
                pcieFor = g.InstanceId;
                pcieAt = DateTime.Now;
                pcieMeasRx = pcieMeasTx = 0;
                try
                {
                    BandwidthResult r;
                    if (BandwidthHistory.TryGetMeasured(g.InstanceId, out r))
                    { pcieMeasRx = r.UploadGBs * 1e9; pcieMeasTx = r.DownloadGBs * 1e9; }
                    if (newGpu || (DateTime.Now - chainAt).TotalSeconds > 60)
                    {
                        chainAt = DateTime.Now;
                        var chain = Pcie.Chain(g.InstanceId);
                        if (chain.Count > 0 && chain[0] != null) pcieTheo = Math.Max(pcieTheo, chain[0].CurGBs * 1e9);
                    }
                }
                catch { }
            }
            s.PcieMeasured = pcieMeasRx > 0;
            s.PcieRefRx = s.PcieMeasured ? pcieMeasRx : pcieTheo;
            s.PcieRefTx = s.PcieMeasured ? pcieMeasTx : pcieTheo;
        }

        int RefreshHz(IntPtr wnd)
        {
            if (wnd != hzWnd || (DateTime.Now - hzAt).TotalSeconds > 5)
            {
                hzWnd = wnd;
                hzAt = DateTime.Now;
                try { hz = Displays.RefreshHz((wnd != IntPtr.Zero ? Screen.FromHandle(wnd) : Screen.PrimaryScreen).DeviceName); } catch { hz = 0; }
            }
            return hz;
        }
    }
}
