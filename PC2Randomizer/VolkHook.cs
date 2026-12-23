using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace PC2Randomizer
{
    /// <summary>
    /// Installs a code cave inside fastfood2.exe's city-generation routine
    /// (fill_or_get_city_pop_stats) that overwrites the 8 "VOLK" population-
    /// distribution values from a trainer-controlled scratch region, so we can
    /// randomize the population distribution of a freshly generated city live.
    ///
    /// Why a code cave: the distribution is parsed from the city's .ini (packed
    /// in Resources\main.pak) into the transient pop-stats object at +0x4C and
    /// consumed to spawn residents *inside* the generation call. A plain memory
    /// write after generation is inert (residents already spawned). The cave
    /// runs right after the parse-copy and before the residents are spawned.
    ///
    /// Everything is in-memory: Uninstall() (or the game closing) fully reverts
    /// the patch. Nothing is written to disk.
    ///
    /// Hook site 0x004D45A0 (RVA 0xD45A0): the instruction right after the
    /// parse-buffer is copied into the pop-stats object. There EBP = the object
    /// and the 8 VOLK dwords sit at [EBP+0x4C]. We steal the 6-byte
    /// "mov [ebp+0x10ac], ebx", run it in the cave, then rep-movsd 8 dwords from
    /// our scratch region into [EBP+0x4C].
    /// Group order: Kids, Teens, Students, Workers, Clerks, Rich, Seniors, Tourists.
    /// </summary>
    internal sealed class VolkHook
    {
        private const uint HOOK_RVA = 0xD45A0;
        private const int STOLEN_LEN = 6;                     // mov [ebp+0x10ac],ebx
        private static readonly byte[] STOLEN = { 0x89, 0x9D, 0xAC, 0x10, 0x00, 0x00 };

        #region P/Invoke
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr h);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr VirtualAllocEx(IntPtr h, IntPtr addr, uint size, uint type, uint protect);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool VirtualFreeEx(IntPtr h, IntPtr addr, uint size, uint type);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool VirtualProtectEx(IntPtr h, IntPtr addr, uint size, uint newProtect, out uint oldProtect);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool WriteProcessMemory(IntPtr h, IntPtr addr, byte[] buf, uint size, out IntPtr written);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool ReadProcessMemory(IntPtr h, IntPtr addr, byte[] buf, uint size, out IntPtr read);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool FlushInstructionCache(IntPtr h, IntPtr addr, uint size);

        private const uint PROCESS_ALL_ACCESS = 0x1F0FFF;
        private const uint MEM_COMMIT = 0x1000, MEM_RESERVE = 0x2000, MEM_RELEASE = 0x8000;
        private const uint PAGE_EXECUTE_READWRITE = 0x40;
        #endregion

        private readonly int pid;
        private IntPtr hProc = IntPtr.Zero;
        private IntPtr moduleBase = IntPtr.Zero;
        private IntPtr region = IntPtr.Zero;     // [0..32) scratch volkdata, [0x40..) cave code
        private IntPtr volkData = IntPtr.Zero;
        private IntPtr caveAddr = IntPtr.Zero;
        private byte[] savedOrig;

        public bool Installed { get; private set; }

        public VolkHook(int pid) { this.pid = pid; }

        /// <summary>Allocate the cave + scratch region and patch the generation routine.</summary>
        public void Install()
        {
            if (Installed) return;

            using (Process p = Process.GetProcessById(pid))
                moduleBase = p.MainModule.BaseAddress;

            IntPtr hookAddr = PtrAdd(moduleBase, HOOK_RVA);
            IntPtr retAddr = PtrAdd(hookAddr, STOLEN_LEN);

            hProc = OpenProcess(PROCESS_ALL_ACCESS, false, pid);
            if (hProc == IntPtr.Zero) throw new Exception("OpenProcess failed (" + Marshal.GetLastWin32Error() + ")");

            region = VirtualAllocEx(hProc, IntPtr.Zero, 0x100, MEM_COMMIT | MEM_RESERVE, PAGE_EXECUTE_READWRITE);
            if (region == IntPtr.Zero) throw new Exception("VirtualAllocEx failed (" + Marshal.GetLastWin32Error() + ")");
            volkData = region;
            caveAddr = PtrAdd(region, 0x40);

            // seed the scratch region with an even distribution so it is valid before the first randomize
            SetDistribution(new[] { 12, 13, 13, 13, 13, 12, 12, 12 });

            WriteBytes(caveAddr, BuildCave(caveAddr, volkData, retAddr));

            // verify we are patching the expected instruction, then install the jmp
            savedOrig = ReadBytes(hookAddr, STOLEN_LEN);
            for (int i = 0; i < STOLEN_LEN; i++)
                if (savedOrig[i] != STOLEN[i])
                    throw new Exception("Unexpected bytes at hook site (patched already, or wrong game version?)");

            byte[] patch = new byte[STOLEN_LEN];
            int rel = (int)(ToLong(caveAddr) - (ToLong(hookAddr) + 5));
            patch[0] = 0xE9;
            patch[1] = (byte)rel; patch[2] = (byte)(rel >> 8); patch[3] = (byte)(rel >> 16); patch[4] = (byte)(rel >> 24);
            patch[5] = 0x90; // nop pad (6-byte stolen region)
            WriteProtected(hookAddr, patch);
            FlushInstructionCache(hProc, hookAddr, STOLEN_LEN);

            Installed = true;
        }

        private byte[] BuildCave(IntPtr cave, IntPtr vdata, IntPtr ret)
        {
            var b = new List<byte>();
            b.AddRange(STOLEN);                                   // mov [ebp+0x10ac],ebx   (stolen)
            b.Add(0x9C);                                         // pushfd
            b.Add(0x56); b.Add(0x57); b.Add(0x51);              // push esi / edi / ecx
            b.Add(0xFC);                                        // cld
            b.Add(0xBE); b.AddRange(BitConverter.GetBytes((uint)ToLong(vdata))); // mov esi, volkdata
            b.AddRange(new byte[] { 0x8D, 0x7D, 0x4C });        // lea edi,[ebp+0x4C]
            b.AddRange(new byte[] { 0xB9, 0x08, 0x00, 0x00, 0x00 }); // mov ecx, 8
            b.Add(0xF3); b.Add(0xA5);                           // rep movsd
            b.Add(0x59); b.Add(0x5F); b.Add(0x5E);             // pop ecx / edi / esi
            b.Add(0x9D);                                        // popfd
            int jmpPos = b.Count;
            int rel = (int)(ToLong(ret) - (ToLong(cave) + jmpPos + 5));
            b.Add(0xE9); b.AddRange(BitConverter.GetBytes(rel)); // jmp ret
            return b.ToArray();
        }

        /// <summary>Write the 8 distribution values (any ints; the game treats them as relative weights) to the scratch region.</summary>
        public void SetDistribution(int[] shares8)
        {
            if (hProc == IntPtr.Zero || volkData == IntPtr.Zero) return;
            byte[] buf = new byte[32];
            for (int i = 0; i < 8; i++)
            {
                int v = (shares8 != null && i < shares8.Length) ? shares8[i] : 0;
                Buffer.BlockCopy(BitConverter.GetBytes(v), 0, buf, i * 4, 4);
            }
            WriteBytes(volkData, buf);
        }

        /// <summary>Revert the patch and free the cave. Safe to call multiple times / after the game exits.</summary>
        public void Uninstall()
        {
            if (hProc != IntPtr.Zero)
            {
                try
                {
                    if (Installed && savedOrig != null)
                    {
                        IntPtr hookAddr = PtrAdd(moduleBase, HOOK_RVA);
                        WriteProtected(hookAddr, savedOrig);
                        FlushInstructionCache(hProc, hookAddr, STOLEN_LEN);
                    }
                    if (region != IntPtr.Zero) VirtualFreeEx(hProc, region, 0, MEM_RELEASE);
                }
                catch { /* game may already be gone */ }
                CloseHandle(hProc);
            }
            hProc = IntPtr.Zero;
            region = IntPtr.Zero;
            Installed = false;
        }

        #region helpers
        private void WriteBytes(IntPtr addr, byte[] data)
            => WriteProcessMemory(hProc, addr, data, (uint)data.Length, out _);

        private byte[] ReadBytes(IntPtr addr, int n)
        {
            var b = new byte[n];
            ReadProcessMemory(hProc, addr, b, (uint)n, out _);
            return b;
        }

        private void WriteProtected(IntPtr addr, byte[] data)
        {
            uint old;
            VirtualProtectEx(hProc, addr, (uint)data.Length, PAGE_EXECUTE_READWRITE, out old);
            WriteProcessMemory(hProc, addr, data, (uint)data.Length, out _);
            VirtualProtectEx(hProc, addr, (uint)data.Length, old, out old);
        }

        private static long ToLong(IntPtr p) => p.ToInt64();
        private static IntPtr PtrAdd(IntPtr p, long off) => new IntPtr(p.ToInt64() + off);
        #endregion

        /// <summary>8 random shares summing to 100 (largest-remainder), for the 8 population
        /// groups. Every group is guaranteed at least 1 (never 0): we reserve 1 per group and
        /// randomly distribute the remaining 100-N by weight.</summary>
        public static int[] RandomDistribution(Random rng)
        {
            const int N = 8;
            const int Total = 100;
            const int MinPerGroup = 1;            // keep every group non-empty

            double[] w = new double[N];
            double sum = 0;
            for (int i = 0; i < N; i++) { w[i] = rng.NextDouble() + 0.05; sum += w[i]; }

            int remaining = Total - N * MinPerGroup;   // shares to hand out by weight
            int[] res = new int[N];
            double[] frac = new double[N];
            int acc = 0;
            for (int i = 0; i < N; i++)
            {
                double exact = w[i] / sum * remaining;
                res[i] = (int)Math.Floor(exact);
                frac[i] = exact - res[i];
                acc += res[i];
            }
            var idx = new List<int>();
            for (int i = 0; i < N; i++) idx.Add(i);
            idx.Sort((a, b) => frac[b].CompareTo(frac[a]));
            for (int k = 0; k < remaining - acc; k++) res[idx[k % N]]++;

            for (int i = 0; i < N; i++) res[i] += MinPerGroup;   // add back the reserved minimum
            return res;
        }
    }
}
