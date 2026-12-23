using System.Diagnostics;
using System.Runtime.InteropServices;

namespace WithDirector;

// Direct access to fm.exe's memory: read anything, write only after checking the bytes are still what was expected.
internal static class Mem
{
    const uint PROCESS_VM_READ = 0x10, PROCESS_VM_WRITE = 0x20, PROCESS_VM_OPERATION = 0x08, PROCESS_QUERY_INFORMATION = 0x400;
    const uint MEM_COMMIT = 0x1000, PAGE_READWRITE = 0x04;

    [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool ReadProcessMemory(IntPtr h, IntPtr addr, byte[] buf, IntPtr size, out IntPtr read);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool WriteProcessMemory(IntPtr h, IntPtr addr, byte[] buf, IntPtr size, out IntPtr written);
    [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr VirtualQueryEx(IntPtr h, IntPtr addr, out MBI info, IntPtr len);

    [StructLayout(LayoutKind.Sequential)]
    struct MBI { public IntPtr BaseAddress, AllocationBase; public uint AllocationProtect; public ushort PartitionId; public IntPtr RegionSize; public uint State, Protect, Type; }

    static IntPtr s_h = IntPtr.Zero;
    static int s_pid;

    internal static bool Attach()
    {
        var p = Process.GetProcessesByName("fm").FirstOrDefault();
        if (p == null) { Detach(); return false; }
        if (s_h != IntPtr.Zero && s_pid == p.Id) return true;
        Detach();
        s_h = OpenProcess(PROCESS_VM_READ | PROCESS_VM_WRITE | PROCESS_VM_OPERATION | PROCESS_QUERY_INFORMATION, false, p.Id);
        s_pid = p.Id;
        return s_h != IntPtr.Zero;
    }

    static void Detach() { if (s_h != IntPtr.Zero) CloseHandle(s_h); s_h = IntPtr.Zero; s_pid = 0; }

    internal static byte[] Read(ulong addr, int len)
    {
        if (s_h == IntPtr.Zero || addr == 0) return null;
        var buf = new byte[len];
        return ReadProcessMemory(s_h, (IntPtr)(long)addr, buf, (IntPtr)len, out var n) && (long)n == len ? buf : null;
    }

    internal static ulong? U64(ulong addr) => Read(addr, 8) is byte[] b ? BitConverter.ToUInt64(b) : null;
    internal static uint? U32(ulong addr) => Read(addr, 4) is byte[] b ? BitConverter.ToUInt32(b) : null;

    // Writes `now` only if the memory still holds `expect`. Returns false (and writes nothing) otherwise.
    internal static bool WriteChecked(ulong addr, byte[] expect, byte[] now, string what)
    {
        if (Game.ReadOnly) { Log.Add($"見るだけモード：{what} は書かなかった"); return false; }
        var cur = Read(addr, expect.Length);
        if (cur == null || !cur.AsSpan().SequenceEqual(expect)) return false;
        return WriteProcessMemory(s_h, (IntPtr)(long)addr, now, (IntPtr)now.Length, out var n) && (long)n == now.Length;
    }

    internal delegate void Chunk(ulong at, ReadOnlySpan<byte> bytes);

    // Hands out committed memory between two addresses in pieces, each running `overlap` bytes into the next, so that
    // something that long + 1 is always whole in exactly one place. writable: the game's own data only; else whatever can be read
    internal static void Scan(ulong from, ulong to, bool writable, int overlap, Func<bool> enough, Chunk read)
    {
        const uint NoAccess = 0x01, Guard = 0x100;
        const int Size = 16 << 20;
        if (s_h == IntPtr.Zero) return;
        var buf = new byte[Size + overlap];
        for (ulong addr = from; addr < to && !enough();)
        {
            if (VirtualQueryEx(s_h, (IntPtr)(long)addr, out var m, (IntPtr)Marshal.SizeOf<MBI>()) == IntPtr.Zero) break;
            ulong start = Math.Max(addr, (ulong)(long)m.BaseAddress), end = (ulong)(long)m.BaseAddress + (ulong)(long)m.RegionSize;
            ulong size = Math.Min(end, to) - start;
            if (m.State == MEM_COMMIT && (writable ? m.Protect == PAGE_READWRITE : (m.Protect & (NoAccess | Guard)) == 0))
                for (ulong off = 0; off < size && !enough(); off += Size)
                {
                    int len = (int)Math.Min((ulong)buf.Length, size - off);
                    if (ReadProcessMemory(s_h, (IntPtr)(long)(start + off), buf, (IntPtr)len, out var got)) read(start + off, buf.AsSpan(0, (int)got));
                }
            addr = Math.Max(end, addr + 0x1000);
        }
    }

    const ulong Lowest = 0x10000, Highest = 0x7fff_ffff_0000UL;

    // Every place in committed read-write memory holding `pattern` (at most `limit`).
    internal static List<ulong> Find(byte[] pattern, int limit = 200) => Find(pattern, Lowest, Highest, writable: true, limit);

    internal static List<ulong> Find(byte[] pattern, ulong from, ulong to, bool writable, int limit)
    {
        var hits = new List<ulong>();
        Scan(from, to, writable, pattern.Length - 1, () => hits.Count >= limit, (at, bytes) =>
        {
            for (int i = 0; hits.Count < limit;)
            {
                int j = bytes[i..].IndexOf(pattern);
                if (j < 0) break;
                hits.Add(at + (ulong)(i + j));
                i += j + 1;
            }
        });
        return hits;
    }

    static readonly byte[] FocusMark = { 2, 2 };

    // Every place where one of these u16 ids is followed by any two bytes and then 02 02 (a recruitment focus header,
    // FocusMem): one pass over memory for all of them. The two bytes after the id were taken to be 0–2; FE and others
    // were found too (15 of 23 focuses not found).
    internal static List<(ulong At, int Id)> FindFocusHeaders(ICollection<int> ids, int limitPerId = 60)
    {
        var hits = new List<(ulong, int)>();
        if (ids.Count == 0) return hits;
        var want = new HashSet<int>(ids);
        var count = new Dictionary<int, int>();
        Scan(Lowest, Highest, true, 5, () => false, (start, bytes) =>
        {
            int i = 4;
            while (i + 2 <= bytes.Length)
            {
                int j = bytes[i..].IndexOf(FocusMark);
                if (j < 0) break;
                int at = i + j - 4; // the header starts four bytes before the 02 02
                int id = bytes[at] | bytes[at + 1] << 8;
                if (want.Contains(id) && count.GetValueOrDefault(id) < limitPerId)
                {
                    hits.Add((start + (ulong)at, id));
                    count[id] = count.GetValueOrDefault(id) + 1;
                }
                i += j + 1;
            }
        });
        return hits;
    }
}
