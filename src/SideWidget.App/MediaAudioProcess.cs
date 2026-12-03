using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using static SideWidget.App.CoreAudioInterop;

namespace SideWidget.App;

internal enum MusicBrowser { Chrome, Edge, Vivaldi }

internal static class MediaAudioProcess
{
    internal const string YandexDesktopSource = "ru.yandex.desktop.music";

    internal static Process? Find(string source)
    {
        var matches = new HashSet<int>();
        EnumWindows((window, _) =>
        {
            if (string.Equals(WindowAppId(window), source, StringComparison.OrdinalIgnoreCase))
            {
                GetWindowThreadProcessId(window, out var processId);
                if (processId != 0) matches.Add((int)processId);
            }
            return true;
        }, 0);

        if (matches.Count == 0 && source.Contains('!'))
        {
            foreach (var process in Process.GetProcesses())
            {
                using (process)
                {
                    if (string.Equals(PackagedAppId(process.Id), source, StringComparison.OrdinalIgnoreCase) && InCurrentSession(process))
                        matches.Add(process.Id);
                }
            }
        }
        else if (matches.Count == 0)
        {
            var registeredPath = RegisteredApp(source).Executable;
            var executable = registeredPath ?? (source == Path.GetFileName(source) ? source : null);
            if (executable?.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) != true) return null;
            foreach (var process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(executable)))
            {
                using (process)
                {
                    if (InCurrentSession(process) && (registeredPath is null ||
                        string.Equals(ProcessImage(process.Id), registeredPath, StringComparison.OrdinalIgnoreCase)))
                        matches.Add(process.Id);
                }
            }
        }

        var root = FindSingleRoot(matches);
        if (root is null) return null;
        try
        {
            var process = Process.GetProcessById(root.Value);
            if (InCurrentSession(process)) return process;
            process.Dispose();
        }
        catch (ArgumentException) { }
        return null;
    }

    private static int? FindSingleRoot(HashSet<int> matches)
    {
        if (matches.Count <= 1) return matches.Count == 1 ? matches.Single() : null;
        using var snapshot = CreateToolhelp32Snapshot(2, 0); // TH32CS_SNAPPROCESS
        if (snapshot.IsInvalid) return null;
        var entry = new ProcessEntry { Size = (uint)Marshal.SizeOf<ProcessEntry>() };
        if (!Process32FirstW(snapshot, ref entry)) return null;
        int? root = null;
        do
        {
            if (!matches.Contains(entry.Id) || matches.Contains(entry.ParentId)) continue;
            if (root is not null) return null;
            root = entry.Id;
        } while (Process32NextW(snapshot, ref entry));
        return root;
    }

    internal static string? GetDisplayName(string source)
    {
        if (string.IsNullOrWhiteSpace(source)) return null;
        if (source.Equals(YandexDesktopSource, StringComparison.OrdinalIgnoreCase)) return DesktopLanguage.Text("Яндекс Музыка");
        var browserName = BrowserForSource(source) switch
        {
            MusicBrowser.Chrome => "Google Chrome",
            MusicBrowser.Edge => "Microsoft Edge",
            MusicBrowser.Vivaldi => "Vivaldi",
            _ => null
        };
        try
        {
            var name = RegisteredApp(source).Name;
            if (!string.IsNullOrWhiteSpace(name)) return name;
            if (browserName is not null) return browserName;

            using var process = Find(source);
            if (process is null) return null;
            var path = ProcessImage(process.Id);
            if (path is not null && !path.StartsWith(@"\\", StringComparison.Ordinal))
            {
                var description = FileVersionInfo.GetVersionInfo(path).FileDescription;
                if (!string.IsNullOrWhiteSpace(description)) return description;
            }
            return process.ProcessName;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException)
        {
            return browserName;
        }
    }

    internal static HashSet<int> Tree(int root)
    {
        var result = new HashSet<int> { root };
        using var snapshot = CreateToolhelp32Snapshot(2, 0);
        if (snapshot.IsInvalid) return result;
        var entry = new ProcessEntry { Size = (uint)Marshal.SizeOf<ProcessEntry>() };
        if (!Process32FirstW(snapshot, ref entry)) return result;
        var children = new Dictionary<int, List<int>>();
        do
        {
            if (!children.TryGetValue(entry.ParentId, out var group)) children[entry.ParentId] = group = [];
            group.Add(entry.Id);
        } while (Process32NextW(snapshot, ref entry));
        var pending = new Queue<int>();
        pending.Enqueue(root);
        while (pending.TryDequeue(out var parent))
            if (children.TryGetValue(parent, out var group))
                foreach (var child in group)
                    if (result.Add(child)) pending.Enqueue(child);
        return result;
    }

    internal static MusicBrowser? BrowserForSource(string? source)
    {
        var application = source?.Split('.', ':')[0];
        if (string.Equals(application, "Chrome", StringComparison.OrdinalIgnoreCase)) return MusicBrowser.Chrome;
        if (string.Equals(application, "Vivaldi", StringComparison.OrdinalIgnoreCase)) return MusicBrowser.Vivaldi;
        if (string.Equals(application, "MSEdge", StringComparison.OrdinalIgnoreCase) ||
            source?.StartsWith("Microsoft.MicrosoftEdge", StringComparison.OrdinalIgnoreCase) == true) return MusicBrowser.Edge;
        return null;
    }

    internal static MusicBrowser NativeBrowser()
    {
        using var snapshot = CreateToolhelp32Snapshot(2, 0);
        if (snapshot.IsInvalid) return MusicBrowser.Chrome;
        var entry = new ProcessEntry { Size = (uint)Marshal.SizeOf<ProcessEntry>() };
        if (!Process32FirstW(snapshot, ref entry)) return MusicBrowser.Chrome;
        var processes = new Dictionary<int, ProcessEntry>();
        do { processes[entry.Id] = entry; } while (Process32NextW(snapshot, ref entry));
        var pid = Environment.ProcessId;
        for (int depth = 0; depth < 5 && processes.TryGetValue(pid, out var process); depth++, pid = process.ParentId)
            if (BrowserForSource(process.Executable) is { } browser) return browser;
        return MusicBrowser.Chrome;
    }

    private static (string? Name, string? Executable) RegisteredApp(string source)
    {
        // AppsFolder binds the exact media AppUserModelID to its installed shortcut.
        object? shell = null, folder = null, item = null;
        try
        {
            var type = Type.GetTypeFromProgID("Shell.Application");
            if (type is null) return default;
            shell = Activator.CreateInstance(type);
            if (shell is null) return default;
            folder = ((dynamic)shell).NameSpace("shell:AppsFolder");
            if (folder is null) return default;
            item = ((dynamic)folder).ParseName(source);
            if (item is null) return default;
            dynamic entry = item;
            if (!string.Equals(entry.ExtendedProperty("System.AppUserModel.ID") as string, source, StringComparison.OrdinalIgnoreCase)) return default;
            var name = entry.Name as string;
            var path = entry.ExtendedProperty("System.Link.TargetParsingPath") as string;
            var executable = path is not null && Path.IsPathFullyQualified(path) && !path.StartsWith(@"\\", StringComparison.Ordinal) ? path : null;
            return (name, executable);
        }
        catch (COMException) { return default; }
        finally { Release(item); Release(folder); Release(shell); }
    }

    private static string? ProcessImage(int id)
    {
        using var process = OpenProcess(0x1000, false, id);
        if (process.IsInvalid) return null;
        uint length = 32768;
        var value = new StringBuilder((int)length);
        return QueryFullProcessImageNameW(process, 0, value, ref length) ? value.ToString() : null;
    }

    private static bool InCurrentSession(Process process)
    {
        try { return !process.HasExited && process.SessionId == CurrentSession; }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException) { return false; }
    }

    private static readonly int CurrentSession = ReadCurrentSession();

    private static int ReadCurrentSession()
    {
        using var current = Process.GetCurrentProcess();
        return current.SessionId;
    }

    private static string? WindowAppId(nint window)
    {
        var iid = typeof(IPropertyStore).GUID;
        if (SHGetPropertyStoreForWindow(window, ref iid, out var store) < 0) return null;
        try
        {
            var key = new PropertyKey { Format = new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"), Id = 5 };
            if (store.GetValue(ref key, out var value) < 0) return null;
            try { return value.Type == 31 ? Marshal.PtrToStringUni(value.Pointer) : null; }
            finally { PropVariantClear(ref value); }
        }
        finally { Release(store); }
    }

    private static string? PackagedAppId(int id)
    {
        using var process = OpenProcess(0x1000, false, id); // PROCESS_QUERY_LIMITED_INFORMATION
        if (process.IsInvalid) return null;
        uint length = 0;
        if (GetApplicationUserModelId(process, ref length, null) != 122 || length is 0 or > 512) return null;
        var value = new StringBuilder((int)length);
        return GetApplicationUserModelId(process, ref length, value) == 0 ? value.ToString() : null;
    }

    private delegate bool WindowCallback(nint window, nint state);
    [DllImport("user32.dll")] private static extern bool EnumWindows(WindowCallback callback, nint state);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out uint id);
    [DllImport("shell32.dll")] private static extern int SHGetPropertyStoreForWindow(nint window, ref Guid iid, out IPropertyStore store);
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry
    {
        public uint Size, Usage;
        public int Id;
        public nuint DefaultHeap;
        public uint ModuleId, Threads;
        public int ParentId, Priority;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string Executable;
    }

    [DllImport("kernel32.dll")] private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int id);
    [DllImport("kernel32.dll")] private static extern SafeFileHandle CreateToolhelp32Snapshot(uint flags, uint id);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern bool Process32FirstW(SafeFileHandle snapshot, ref ProcessEntry entry);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern bool Process32NextW(SafeFileHandle snapshot, ref ProcessEntry entry);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern bool QueryFullProcessImageNameW(SafeProcessHandle process, uint flags, StringBuilder value, ref uint length);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetApplicationUserModelId(SafeProcessHandle process, ref uint length, StringBuilder? value);
}
