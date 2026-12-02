// NVML (nvml.dll from the NVIDIA driver): live PCIe traffic counters, link, load, temperature, power, VRAM.
//
// Every call goes down to the NVIDIA kernel driver, and the eGPU this app toggles can be disabled or
// unplugged at any moment. So:
// - all calls are serialized by one lock (the OSD, the PCIe monitor and the bandwidth test share NVML);
// - a handle is only used while the NVML session that handed it out is still open: Reset() (before a
//   GPU is disabled, after the GPU list changes, or when NVML reports a lost GPU) shuts NVML down and
//   makes every old handle a no-op instead of a call into the driver with a dead device;
// - a failed init is retried, but at most every 10 s.

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace GpuToggle
{
    static class Nvml
    {
        [DllImport("nvml.dll")] static extern int nvmlInit_v2();
        [DllImport("nvml.dll")] static extern int nvmlShutdown();
        [DllImport("nvml.dll")] static extern int nvmlDeviceGetCount_v2(out uint count);
        [DllImport("nvml.dll")] static extern int nvmlDeviceGetHandleByIndex_v2(uint index, out IntPtr device);
        [DllImport("nvml.dll")] static extern int nvmlDeviceGetPciInfo_v3(IntPtr device, IntPtr pci);
        [DllImport("nvml.dll")] static extern int nvmlDeviceGetPcieThroughput(IntPtr device, int counter, out uint kbPerSec);
        [DllImport("nvml.dll")] static extern int nvmlDeviceGetCurrPcieLinkGeneration(IntPtr device, out uint gen);
        [DllImport("nvml.dll")] static extern int nvmlDeviceGetCurrPcieLinkWidth(IntPtr device, out uint width);

        const int ErrUninitialized = 1, ErrGpuIsLost = 15, ErrUnknown = 999;
        const int RetrySeconds = 10;

        static readonly object Lock = new object();
        static bool ok;
        static DateTime retryAt = DateTime.MinValue;
        static readonly HashSet<IntPtr> valid = new HashSet<IntPtr>();   // handles of the open session
        static int generation;

        // Changes every time NVML is shut down; callers that cache handles re-Find() when it changes.
        public static int Generation { get { lock (Lock) return generation; } }

        static bool Init()
        {
            if (ok) return true;
            if (DateTime.Now < retryAt) return false;
            try { ok = nvmlInit_v2() == 0; } catch { ok = false; }
            if (!ok) retryAt = DateTime.Now.AddSeconds(RetrySeconds);
            return ok;
        }

        // Closes NVML and invalidates every handle. Call before disabling a GPU and after the GPU list changes.
        public static void Reset()
        {
            lock (Lock) ResetLocked(false);
        }

        static void ResetLocked(bool backoff)
        {
            valid.Clear();
            generation++;
            if (ok) { try { nvmlShutdown(); } catch { } }
            ok = false;
            retryAt = backoff ? DateTime.Now.AddSeconds(RetrySeconds) : DateTime.MinValue;
        }

        // A lost GPU or a driver that went away: drop the session and wait before touching the driver again.
        static void Check(int r)
        {
            if (r == ErrGpuIsLost || r == ErrUninitialized || r == ErrUnknown) ResetLocked(true);
        }

        static bool Usable(IntPtr h) { return ok && h != IntPtr.Zero && valid.Contains(h); }

        // Handle of the NVIDIA GPU with this PCI vendor/device id, or IntPtr.Zero.
        public static IntPtr Find(uint ven, uint dev)
        {
            lock (Lock)
            {
                if (!Init()) return IntPtr.Zero;
                uint n;
                int r = nvmlDeviceGetCount_v2(out n);
                if (r != 0) { Check(r); return IntPtr.Zero; }
                IntPtr buf = Marshal.AllocHGlobal(256);
                try
                {
                    for (uint i = 0; i < n; i++)
                    {
                        IntPtr h;
                        if (nvmlDeviceGetHandleByIndex_v2(i, out h) != 0) continue;
                        for (int k = 0; k < 256; k++) Marshal.WriteByte(buf, k, 0);
                        if (nvmlDeviceGetPciInfo_v3(h, buf) != 0) continue;
                        uint id = (uint)Marshal.ReadInt32(buf, 28);   // pciDeviceId = device << 16 | vendor
                        if (id == ((dev << 16) | ven)) { valid.Add(h); return h; }
                    }
                }
                finally { Marshal.FreeHGlobal(buf); }
                return IntPtr.Zero;
            }
        }

        // Bytes per second over the last ~20 ms. rx = host -> GPU, tx = GPU -> host. False if unsupported
        // or the handle is no longer valid. Each call blocks ~20 ms inside the driver: do not poll it fast.
        public static bool Throughput(IntPtr h, out double rx, out double tx)
        {
            uint r, t;
            rx = tx = 0;
            lock (Lock)
            {
                if (!Usable(h)) return false;
                int e = nvmlDeviceGetPcieThroughput(h, 1, out r);
                if (e == 0) e = nvmlDeviceGetPcieThroughput(h, 0, out t); else t = 0;
                if (e != 0) { Check(e); return false; }
            }
            rx = r * 1024.0;
            tx = t * 1024.0;
            return true;
        }

        [StructLayout(LayoutKind.Sequential)] struct NvmlUtil { public uint Gpu, Memory; }
        [StructLayout(LayoutKind.Sequential)] struct NvmlMem { public ulong Total, Free, Used; }
        [DllImport("nvml.dll")] static extern int nvmlDeviceGetUtilizationRates(IntPtr device, out NvmlUtil util);
        [DllImport("nvml.dll")] static extern int nvmlDeviceGetTemperature(IntPtr device, int sensor, out uint temp);
        [DllImport("nvml.dll")] static extern int nvmlDeviceGetPowerUsage(IntPtr device, out uint milliwatts);
        [DllImport("nvml.dll")] static extern int nvmlDeviceGetEnforcedPowerLimit(IntPtr device, out uint milliwatts);
        [DllImport("nvml.dll")] static extern int nvmlDeviceGetMemoryInfo(IntPtr device, out NvmlMem mem);

        // Load %, temperature C, power W, power limit W, VRAM used / total bytes. -1 where unsupported.
        public static void Basic(IntPtr h, out float load, out float temp, out float watts, out float limit, out double used, out double total)
        {
            load = temp = watts = limit = -1;
            used = total = -1;
            lock (Lock)
            {
                if (!Usable(h)) return;
                NvmlUtil u; uint t, p; NvmlMem m;
                int e = nvmlDeviceGetUtilizationRates(h, out u);
                if (e == 0) load = u.Gpu; else { Check(e); if (!ok) return; }
                if (nvmlDeviceGetTemperature(h, 0, out t) == 0) temp = t;
                if (nvmlDeviceGetPowerUsage(h, out p) == 0) watts = p / 1000f;
                if (nvmlDeviceGetEnforcedPowerLimit(h, out p) == 0) limit = p / 1000f;
                if (nvmlDeviceGetMemoryInfo(h, out m) == 0 && m.Total > 0) { used = m.Used; total = m.Total; }
            }
        }

        public static string Link(IntPtr h, out int gen, out int width)
        {
            uint g = 0, w = 0;
            gen = width = 0;
            lock (Lock)
            {
                if (!Usable(h)) return Txt.NA;
                int e = nvmlDeviceGetCurrPcieLinkGeneration(h, out g);
                if (e == 0) e = nvmlDeviceGetCurrPcieLinkWidth(h, out w);
                if (e != 0) { Check(e); return Txt.NA; }
            }
            gen = (int)g; width = (int)w;
            return "Gen" + g + " x" + w;
        }
    }
}
