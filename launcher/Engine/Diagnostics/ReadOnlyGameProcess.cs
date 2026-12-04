using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Dnf90.Launcher.Diagnostics;

// Resident identity and performance monitoring never reads game memory.
internal sealed class ReadOnlyGameProcess : IDisposable
{
    internal const uint Access = 0x1000; // PROCESS_QUERY_LIMITED_INFORMATION
    private readonly SafeProcessHandle handle;
    private int? imageBits, largeAddressAware;
    private nint cachedWindow;
    private long nextWindowLookupTick;
    public ProcessIdentity Identity { get; private set; }
    internal void StartNewLog() => Identity = Identity with { Id = Guid.NewGuid().ToString("N") };
    public string Hash { get; private set; } = "";
    public string PvfHash { get; private set; } = "";
    public string Version { get; private set; } = "unknown";
    public string Window { get; }
    public ReadOnlyGameProcess(int pid, string expectedPath, long? created = null, string? id = null)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        handle = OpenProcess(Access, false, pid);
        try
        {
            if (handle.IsInvalid) throw new Win32Exception();
            var path = new StringBuilder(32768); var length = path.Capacity;
            if (!QueryFullProcessImageName(handle, 0, path, ref length) || !GetProcessTimes(handle, out var start, out _, out _, out _) || !ProcessIdToSessionId(pid, out var session)) throw new Win32Exception();
            if (!ProcessIdToSessionId(Environment.ProcessId, out var selfSession) || session != selfSession || !Path.GetFullPath(path.ToString()).Equals(Path.GetFullPath(expectedPath), StringComparison.OrdinalIgnoreCase) || created is not null && start != created) throw new InvalidDataException("游戏进程身份已变化。");
            Identity = new(pid, start, session, path.ToString(), id ?? Guid.NewGuid().ToString("N"));
            cachedWindow = FindMainWindow(pid);
            var title = ReadWindowTitle(cachedWindow);
            Window = title.Length > 0 ? title[..Math.Min(100, title.Length)] : $"DNF · {DateTime.FromFileTimeUtc(start).ToLocalTime():HH:mm:ss}";
        }
        catch { handle.Dispose(); throw; }
    }
    public void VerifyImage()
    {
        using var file = new FileStream(Identity.Path, FileMode.Open, FileAccess.Read, FileShare.Read);
        Hash = Convert.ToHexString(SHA256.HashData(file)).ToLowerInvariant();
        try {
            file.Position = 60; using var pe = new BinaryReader(file, Encoding.UTF8, true); var offset = pe.ReadUInt32();
            if (offset <= file.Length - 26) {
                file.Position = offset;
                if (pe.ReadUInt32() == 0x4550) {
                    imageBits = pe.ReadUInt16() switch { 0x14c => 32, 0x8664 => 64, _ => null };
                    file.Position = offset + 22; largeAddressAware = (pe.ReadUInt16() & 0x20) != 0 ? 1 : 0;
                }
            }
        } catch (IOException) { }
        Version = imageBits switch { 32 => "pe32", 64 => "pe64", _ => "unknown" };
        var pvf = Path.Combine(Path.GetDirectoryName(Identity.Path)!, "Script.pvf");
        try { using var asset = new FileStream(pvf, FileMode.Open, FileAccess.Read, FileShare.Read); PvfHash = Convert.ToHexString(SHA256.HashData(asset)).ToLowerInvariant(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* Missing digest is explicit in the summary. */ }
    }
    public bool Exited(out int code)
    {
        if (!GetExitCodeProcess(handle, out code)) throw new IOException("process_status_failed");
        if (code != 259) return true;
        if (!GetProcessTimes(handle, out _, out var exited, out _, out _)) throw new IOException("process_status_failed");
        return exited != 0; // A terminated process may itself return STILL_ACTIVE (259).
    }
    public Dictionary<string, DiagnosticField> Performance()
    {
        var result = new Dictionary<string, DiagnosticField>();
        if (GetProcessTimes(handle, out _, out _, out var kernel, out var user)) result["cpu_total_ms"] = new((kernel + user) / 10000d);
        else { result["cpu_total_ms"] = new(null, "read_failed", "GetProcessTimes"); result["process_times_win32"] = new(Marshal.GetLastWin32Error()); }
        var memory = new MemoryCounters { Size = (uint)Marshal.SizeOf<MemoryCounters>() };
        if (GetProcessMemoryInfo(handle, ref memory, memory.Size)) { result["working_set_bytes"] = new(memory.WorkingSet); result["private_bytes"] = new(memory.Private); }
        else { result["working_set_bytes"] = new(null, "read_failed", "GetProcessMemoryInfo"); result["process_memory_win32"] = new(Marshal.GetLastWin32Error()); }
        var vmStatus = NtQueryInformationProcess(handle, 3, out VmCounters vm, Marshal.SizeOf<VmCounters>(), out _);
        if (vmStatus == 0) result["virtual_size_bytes"] = new((double)vm.VirtualSize);
        else { result["virtual_size_bytes"] = new(null, "read_failed", "NtQueryInformationProcess"); result["virtual_size_ntstatus"] = new(vmStatus); }
        var system = new PerformanceInfo { Size = (uint)Marshal.SizeOf<PerformanceInfo>() };
        if (GetPerformanceInfo(ref system, system.Size)) {
            result["system_commit_total_bytes"] = new((double)system.CommitTotal * system.PageSize);
            result["system_commit_limit_bytes"] = new((double)system.CommitLimit * system.PageSize);
        } else {
            result["system_commit_total_bytes"] = new(null, "read_failed", "GetPerformanceInfo");
            result["system_commit_limit_bytes"] = new(null, "read_failed", "GetPerformanceInfo");
            result["system_commit_win32"] = new(Marshal.GetLastWin32Error());
        }
        var window = ResolveMainWindow();
        result["window_responsive"] = window == 0 ? new(null, "not_applicable", "window_not_created") : new(IsHungAppWindow(window) ? 0 : 1);
        return result;
    }
    public Dictionary<string, DiagnosticField> StaticImage()
    {
        var result = new Dictionary<string, DiagnosticField>();
        result["image_pointer_bits"] = imageBits is { } bits ? new(bits) : new(null, "read_failed", "pe_header");
        result["large_address_aware"] = largeAddressAware is { } laa ? new(laa) : new(null, "read_failed", "pe_header");
        return result;
    }
    private nint ResolveMainWindow()
    {
        if (cachedWindow != 0 && IsWindow(cachedWindow) && IsWindowVisible(cachedWindow) &&
            GetWindowThreadProcessId(cachedWindow, out var ownerPid) != 0 && ownerPid == Identity.Pid)
            return cachedWindow;
        cachedWindow = 0;
        var now = Environment.TickCount64;
        if (now < nextWindowLookupTick) return 0;
        nextWindowLookupTick = now + 10000;
        cachedWindow = FindMainWindow(Identity.Pid);
        return cachedWindow;
    }
    private static nint FindMainWindow(int pid)
    {
        nint found = 0;
        EnumWindows((hwnd, _) => {
            if (!IsWindowVisible(hwnd) || GetWindow(hwnd, 4) != 0) return true;
            if (GetWindowThreadProcessId(hwnd, out var ownerPid) == 0 || ownerPid != pid) return true;
            found = hwnd;
            return false;
        }, 0);
        return found;
    }
    private static string ReadWindowTitle(nint hwnd)
    {
        if (hwnd == 0) return "";
        var text = new StringBuilder(128);
        var len = GetWindowTextW(hwnd, text, text.Capacity);
        return len > 0 ? text.ToString(0, len) : "";
    }
    public void Dispose() => handle.Dispose();
    [StructLayout(LayoutKind.Sequential)] private struct VmCounters {
        public nuint PeakVirtualSize, VirtualSize;
        public uint PageFaultCount;
        public nuint PeakWorkingSetSize, WorkingSetSize, QuotaPeakPagedPoolUsage, QuotaPagedPoolUsage, QuotaPeakNonPagedPoolUsage, QuotaNonPagedPoolUsage, PagefileUsage, PeakPagefileUsage;
    }
    [StructLayout(LayoutKind.Sequential)] private struct MemoryCounters { public uint Size, Faults; public nuint PeakWorkingSet, WorkingSet, PeakPaged, Paged, PeakNonPaged, NonPaged, Pagefile, PeakPagefile, Private; }
    [StructLayout(LayoutKind.Sequential)] private struct PerformanceInfo {
        public uint Size;
        public nuint CommitTotal, CommitLimit, CommitPeak, PhysicalTotal, PhysicalAvailable, SystemCache, KernelTotal, KernelPaged, KernelNonPaged, PageSize;
        public uint HandleCount, ProcessCount, ThreadCount;
    }
    private delegate bool EnumWindowsProc(nint hwnd, nint lParam);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, int pid);
    [DllImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", CharSet = CharSet.Unicode, SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool QueryFullProcessImageName(SafeProcessHandle h, uint flags, StringBuilder path, ref int size);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetProcessTimes(SafeProcessHandle h, out long created, out long exited, out long kernel, out long user);
    [DllImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool ProcessIdToSessionId(int pid, out int session);
    [DllImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetExitCodeProcess(SafeProcessHandle h, out int code);
    [DllImport("ntdll.dll")] private static extern int NtQueryInformationProcess(SafeProcessHandle h, int infoClass, out VmCounters info, int size, out int returned);
    [DllImport("psapi.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetProcessMemoryInfo(SafeProcessHandle h, ref MemoryCounters info, uint size);
    [DllImport("psapi.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetPerformanceInfo(ref PerformanceInfo info, uint size);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsHungAppWindow(nint h);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsWindow(nint h);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsWindowVisible(nint h);
    [DllImport("user32.dll")] private static extern nint GetWindow(nint h, uint cmd);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint h, out int pid);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool EnumWindows(EnumWindowsProc callback, nint lParam);
    [DllImport("user32.dll", EntryPoint = "GetWindowTextW", CharSet = CharSet.Unicode)] private static extern int GetWindowTextW(nint h, StringBuilder text, int maxCount);
}
