using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace RimWise.Integration.Steam;

public enum SteamClientPresence { NotRunning, Running, Unknown }
public enum SteamActivityState { NotRunning, Busy, Idle, Unknown }

public sealed record SteamActivityObservation(SteamActivityState State, string Detail);

/// <summary>Conservative, read-only local check. It never initializes Steamworks or changes Steam state.</summary>
public sealed class SteamActivityMonitor
{
    private const uint ActiveAppStateFlags = 8192 | 256 | 2048 | 4096 | 65536 | 131072 | 262144
        | 524288 | 1048576 | 2097152 | 4194304 | 8388608;
    private const uint UpdatePaused = 512;
    private const uint UpdateStarted = 1024;
    private static readonly TimeSpan RecentDownloadWindow = TimeSpan.FromMinutes(2);
    private const int MaximumTemporaryEntries = 8192;

    public static SteamClientPresence GetClientPresence()
    {
        if (!OperatingSystem.IsWindows()) return SteamClientPresence.Unknown;
        Process[] processes;
        try { processes = Process.GetProcessesByName("steam"); }
        catch (Exception ex) when (IsProbeError(ex)) { return SteamClientPresence.Unknown; }
        try
        {
            foreach (var process in processes)
            {
                try { if (!process.HasExited) return SteamClientPresence.Running; }
                catch (InvalidOperationException) { }
            }
            return SteamClientPresence.NotRunning;
        }
        finally { foreach (var process in processes) process.Dispose(); }
    }

    public SteamActivityObservation Inspect()
    {
        if (!OperatingSystem.IsWindows()) return new(SteamActivityState.Unknown, "当前平台无法安全检查 Steam 活动。");

        Process[] clients;
        try { clients = Process.GetProcessesByName("steam"); }
        catch (Exception ex) when (IsProbeError(ex))
        { return new(SteamActivityState.Unknown, "无法检查 Steam 客户端状态；为避免打扰使用，暂不提交。"); }

        if (clients.Length == 0) return new(SteamActivityState.NotRunning, "Steam 尚未启动；启动后会自动等待其空闲并继续取消订阅。");

        var clientIds = new HashSet<uint>();
        var roots = new List<string>();
        try
        {
            foreach (var client in clients)
            {
                try
                {
                    if (client.HasExited) continue;
                    clientIds.Add((uint)client.Id);
                    var executable = client.MainModule?.FileName;
                    if (string.IsNullOrWhiteSpace(executable))
                        return new(SteamActivityState.Unknown, "无法确认 Steam 安装位置；为避免打扰使用，暂不提交。");
                    var root = Path.GetDirectoryName(Path.GetFullPath(executable));
                    if (root is null) return new(SteamActivityState.Unknown, "无法确认 Steam 安装位置；为避免打扰使用，暂不提交。");
                    AddPath(roots, root);
                }
                catch (Exception ex) when (IsProbeError(ex))
                { return new(SteamActivityState.Unknown, "无法读取 Steam 客户端状态；为避免打扰使用，暂不提交。"); }
            }
        }
        finally { foreach (var client in clients) client.Dispose(); }

        if (clientIds.Count == 0 || roots.Count == 0)
            return new(SteamActivityState.Unknown, "Steam 客户端状态正在变化；稍后会再次检查。");

        var foreground = ForegroundSteamState();
        if (foreground is null) return new(SteamActivityState.Unknown, "无法确认 Steam 是否正在前台使用；暂不提交取消订阅。");
        if (foreground == true) return new(SteamActivityState.Busy, "Steam 正在前台使用；离开 Steam 后会自动继续。");

        if (!TryReadLibraries(roots, out var libraries))
            return new(SteamActivityState.Unknown, "无法完整检查 Steam 游戏库；为避免干扰游戏或下载，暂不提交。");

        if (!TryReadProcessSnapshot(out var processes))
            return new(SteamActivityState.Unknown, "无法完整检查运行中的游戏；为避免干扰，暂不提交。");
        var descendants = DescendantsOf(processes, clientIds);
        foreach (var process in processes)
        {
            if (clientIds.Contains(process.Id)) continue;
            if (IsSteamInfrastructure(process.Executable)) continue;
            var isSteamChild = descendants.Contains(process.Id);
            string? executable = null;
            try
            {
                using var current = Process.GetProcessById((int)process.Id);
                executable = current.MainModule?.FileName;
            }
            catch (ArgumentException) { continue; } // Process exited during the snapshot.
            catch (InvalidOperationException) { continue; }
            catch (Exception ex) when (IsProbeError(ex))
            {
                if (isSteamChild) return new(SteamActivityState.Unknown, "Steam 启动的程序无法核对；为避免影响游戏，暂不提交。");
                continue;
            }

            if (isSteamChild && string.IsNullOrWhiteSpace(executable))
                return new(SteamActivityState.Unknown, "Steam 启动的程序无法核对；为避免影响游戏，暂不提交。");
            if (isSteamChild && !IsWithinAny(executable, roots))
                return new(SteamActivityState.Busy, "检测到 Steam 启动的游戏或程序仍在运行；结束后会自动继续。");
            if (IsWithinSteamGameLibrary(executable, libraries))
                return new(SteamActivityState.Busy, "检测到 Steam 游戏仍在运行；游戏退出后会自动继续。");
            if (process.Executable.StartsWith("rimworld", StringComparison.OrdinalIgnoreCase))
                return new(SteamActivityState.Busy, "检测到环世界仍在运行；退出后会自动继续。");
        }

        if (!TryCheckAppManifests(libraries, out var appActivity))
            return new(SteamActivityState.Unknown, "无法完整核对 Steam 游戏和更新状态；为避免干扰，暂不提交。");
        if (appActivity) return new(SteamActivityState.Busy, "Steam 正在运行游戏或处理游戏更新；结束后会自动继续。");

        var cutoff = DateTime.UtcNow - RecentDownloadWindow;
        foreach (var library in libraries)
        foreach (var relative in new[]
        {
            Path.Combine("steamapps", "downloading"),
            Path.Combine("steamapps", "workshop", "downloads"),
            Path.Combine("steamapps", "workshop", "temp")
        })
        {
            var path = Path.Combine(library, relative);
            if (!TryFindRecentActivity(path, cutoff, out var recent, out var complete))
                return new(SteamActivityState.Unknown, "无法完整核对 Steam 下载状态；为避免干扰，暂不提交。");
            if (recent) return new(SteamActivityState.Busy, "Steam 正在下载或整理文件；完成后会自动继续。");
            if (!complete) return new(SteamActivityState.Unknown, "Steam 下载目录较大，暂时无法确认空闲；稍后会再次检查。");
        }

        foreground = ForegroundSteamState();
        if (foreground is null) return new(SteamActivityState.Unknown, "无法确认 Steam 当前是否空闲；暂不提交取消订阅。");
        return foreground.Value
            ? new(SteamActivityState.Busy, "Steam 正在前台使用；离开 Steam 后会自动继续。")
            : new(SteamActivityState.Idle, "Steam 当前空闲。");
    }

    internal static SteamActivityObservation Classify(bool clientRunning, bool inspectionSucceeded,
        bool steamForeground, bool gameRunning, bool downloading)
    {
        if (!clientRunning) return new(SteamActivityState.NotRunning, "Steam 尚未启动。");
        if (!inspectionSucceeded) return new(SteamActivityState.Unknown, "Steam 活动状态无法确认。");
        if (steamForeground) return new(SteamActivityState.Busy, "Steam 正在前台使用。");
        if (gameRunning) return new(SteamActivityState.Busy, "Steam 游戏仍在运行。");
        if (downloading) return new(SteamActivityState.Busy, "Steam 正在下载。");
        return new(SteamActivityState.Idle, "Steam 当前空闲。");
    }

    internal static bool HasActiveAppState(uint flags) => (flags & ActiveAppStateFlags) != 0
        || (flags & UpdateStarted) != 0 && (flags & UpdatePaused) == 0;

    private static bool TryReadLibraries(IEnumerable<string> roots, out string[] libraries)
    {
        var result = new List<string>();
        try
        {
            foreach (var root in roots)
            {
                AddPath(result, root);
                var metadata = Path.Combine(root, "steamapps", "libraryfolders.vdf");
                if (!File.Exists(metadata)) continue;
                using var stream = new FileStream(metadata, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (stream.Length > 4 * 1024 * 1024) { libraries = []; return false; }
                using var reader = new StreamReader(stream, new UTF8Encoding(false, true), true);
                var block = KeyValueText.Parse(reader.ReadToEnd()).Block("libraryfolders");
                if (block is null) { libraries = []; return false; }
                foreach (var candidate in block.LibraryPaths())
                {
                    if (string.IsNullOrWhiteSpace(candidate) || candidate.StartsWith(@"\\", StringComparison.Ordinal)
                        || !Path.IsPathFullyQualified(candidate)) { libraries = []; return false; }
                    AddPath(result, candidate);
                }
            }
            libraries = result.Where(Directory.Exists).ToArray();
            return result.Count > 0 && libraries.Length == result.Count;
        }
        catch (Exception ex) when (IsProbeError(ex) || ex is DecoderFallbackException)
        { libraries = []; return false; }
    }

    private static bool TryCheckAppManifests(IEnumerable<string> libraries, out bool active)
    {
        active = false;
        try
        {
            foreach (var library in libraries)
            {
                var steamapps = Path.Combine(library, "steamapps");
                if (!Directory.Exists(steamapps)) continue;
                var count = 0;
                foreach (var manifest in Directory.EnumerateFiles(steamapps, "appmanifest_*.acf", SearchOption.TopDirectoryOnly))
                {
                    if (++count > 10000) return false;
                    using var stream = new FileStream(manifest, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    if (stream.Length > 4 * 1024 * 1024) return false;
                    using var reader = new StreamReader(stream, new UTF8Encoding(false, true), true);
                    var state = KeyValueText.Parse(reader.ReadToEnd()).Block("AppState");
                    if (!uint.TryParse(state?.Value("StateFlags"), out var flags)) return false;
                    if (HasActiveAppState(flags)) active = true;
                }
            }
            return true;
        }
        catch (Exception ex) when (IsProbeError(ex) || ex is DecoderFallbackException)
        { return false; }
    }

    private static bool TryFindRecentActivity(string root, DateTime cutoff, out bool recent, out bool complete)
    {
        recent = false;
        complete = true;
        if (!Directory.Exists(root)) return true;
        var pending = new Stack<string>();
        pending.Push(root);
        var visited = 0;
        try
        {
            while (pending.TryPop(out var directory))
            {
                foreach (var path in Directory.EnumerateFileSystemEntries(directory))
                {
                    if (++visited > MaximumTemporaryEntries) { complete = false; return true; }
                    var attributes = File.GetAttributes(path);
                    if ((attributes & FileAttributes.ReparsePoint) != 0) { complete = false; continue; }
                    var timestamp = (attributes & FileAttributes.Directory) != 0
                        ? Directory.GetLastWriteTimeUtc(path) : File.GetLastWriteTimeUtc(path);
                    if (timestamp >= cutoff) { recent = true; return true; }
                    if ((attributes & FileAttributes.Directory) != 0) pending.Push(path);
                }
            }
            return true;
        }
        catch (Exception ex) when (IsProbeError(ex)) { return false; }
    }

    private static bool TryReadProcessSnapshot(out ProcessEntry[] entries)
    {
        entries = [];
        var snapshot = CreateToolhelp32Snapshot(2, 0);
        if (snapshot == new IntPtr(-1)) return false;
        try
        {
            var current = new NativeProcessEntry { Size = (uint)Marshal.SizeOf<NativeProcessEntry>() };
            if (!Process32First(snapshot, ref current)) return false;
            var result = new List<ProcessEntry>();
            do
            {
                result.Add(new(current.ProcessId, current.ParentProcessId, current.Executable ?? ""));
                if (result.Count > 100000) return false;
                current.Size = (uint)Marshal.SizeOf<NativeProcessEntry>();
            } while (Process32Next(snapshot, ref current));
            entries = result.ToArray();
            return true;
        }
        catch (Exception ex) when (IsProbeError(ex)) { return false; }
        finally { CloseHandle(snapshot); }
    }

    private static HashSet<uint> DescendantsOf(ProcessEntry[] processes, HashSet<uint> roots)
    {
        var children = processes.ToLookup(process => process.ParentId, process => process.Id);
        var result = new HashSet<uint>();
        var pending = new Queue<uint>(roots);
        while (pending.TryDequeue(out var parent))
            foreach (var child in children[parent])
                if (result.Add(child)) pending.Enqueue(child);
        return result;
    }

    private static bool? ForegroundSteamState()
    {
        try
        {
            var window = GetForegroundWindow();
            if (window == IntPtr.Zero) return false;
            GetWindowThreadProcessId(window, out var processId);
            if (processId == 0) return null;
            using var process = Process.GetProcessById((int)processId);
            var name = process.ProcessName;
            return name.Equals("steam", StringComparison.OrdinalIgnoreCase)
                || name.Equals("steamwebhelper", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (IsProbeError(ex) || ex is ArgumentException) { return null; }
    }

    private static bool IsSteamInfrastructure(string executable) => executable.Equals("steam.exe", StringComparison.OrdinalIgnoreCase)
        || executable.Equals("steamwebhelper.exe", StringComparison.OrdinalIgnoreCase)
        || executable.Equals("steamservice.exe", StringComparison.OrdinalIgnoreCase)
        || executable.Equals("steamerrorreporter.exe", StringComparison.OrdinalIgnoreCase)
        || executable.Equals("steamerrorreporter64.exe", StringComparison.OrdinalIgnoreCase)
        || executable.Equals("gameoverlayui.exe", StringComparison.OrdinalIgnoreCase)
        || executable.Equals("crashhandler.exe", StringComparison.OrdinalIgnoreCase)
        || executable.Equals("crashhandler64.exe", StringComparison.OrdinalIgnoreCase);

    private static bool IsSteamGameLibrary(string? executable, IEnumerable<string> libraries) => executable is not null
        && libraries.Any(library => IsWithin(executable, Path.Combine(library, "steamapps", "common")));

    private static bool IsWithinSteamGameLibrary(string? executable, IEnumerable<string> libraries) =>
        IsSteamGameLibrary(executable, libraries);

    private static bool IsWithinAny(string? executable, IEnumerable<string> roots) => executable is not null
        && roots.Any(root => IsWithin(executable, root));

    private static bool IsWithin(string path, string directory)
    {
        try
        {
            var normalized = Path.GetFullPath(path);
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)) + Path.DirectorySeparatorChar;
            return normalized.StartsWith(root, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException) { return false; }
    }

    private static void AddPath(List<string> paths, string path)
    {
        var normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (!paths.Contains(normalized, StringComparer.OrdinalIgnoreCase)) paths.Add(normalized);
    }

    private static bool IsProbeError(Exception ex) => ex is IOException or UnauthorizedAccessException or Win32Exception
        or InvalidOperationException or ArgumentException or NotSupportedException or System.Security.SecurityException;

    private sealed record ProcessEntry(uint Id, uint ParentId, string Executable);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NativeProcessEntry
    {
        public uint Size;
        public uint Usage;
        public uint ProcessId;
        public UIntPtr DefaultHeapId;
        public uint ModuleId;
        public uint Threads;
        public uint ParentProcessId;
        public int BasePriority;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string Executable;
    }

    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);
    [DllImport("kernel32.dll", EntryPoint = "Process32FirstW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool Process32First(IntPtr snapshot, ref NativeProcessEntry entry);
    [DllImport("kernel32.dll", EntryPoint = "Process32NextW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool Process32Next(IntPtr snapshot, ref NativeProcessEntry entry);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CloseHandle(IntPtr handle);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
}

/// <summary>Waits without starting Steamworks; closes safely when the owning window cancels.</summary>
public static class SteamIdleCoordinator
{
    public static async Task WaitUntilIdleAsync(Func<CancellationToken, Task<SteamActivityObservation>> inspect,
        IProgress<string>? progress, CancellationToken token, TimeSpan? pollInterval = null,
        TimeSpan? requiredIdle = null)
    {
        ArgumentNullException.ThrowIfNull(inspect);
        var interval = pollInterval ?? TimeSpan.FromSeconds(3);
        var stableFor = requiredIdle ?? TimeSpan.FromSeconds(10);
        if (interval <= TimeSpan.Zero || stableFor < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(pollInterval));

        SteamActivityState? previous = null;
        Stopwatch? idle = null;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var observation = await inspect(token).WaitAsync(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (observation.State == SteamActivityState.Idle)
            {
                if (idle is null)
                {
                    idle = Stopwatch.StartNew();
                    progress?.Report("Steam 暂无活动，正在确认空闲；确认后才会一次性提交取消订阅。");
                }
                if (idle.Elapsed >= stableFor) return;
            }
            else
            {
                idle?.Stop();
                idle = null;
                if (previous != observation.State || observation.State == SteamActivityState.Unknown)
                    progress?.Report(observation.Detail);
            }
            previous = observation.State;
            await Task.Delay(interval, token).ConfigureAwait(false);
        }
    }
}
