using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32;
using SwitchGuard.Domain;
namespace SwitchGuard.Infrastructure;

// Read only, current machine only. No service, subprocess, elevation or network access.
public static class LocalInventory {
    private static readonly object sync = new();
    private static HostInventory? cached;
    public static HostInventory Read(bool force = false) {
        lock (sync) {
            if (!force && cached is not null && DateTimeOffset.UtcNow - cached.At < TimeSpan.FromMinutes(1)) return cached;
            var notes = new List<string>();
            var processors = new List<string>(); long? total = null, available = null;
            if (OperatingSystem.IsWindows()) {
                try {
                    using var cpu = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0", false);
                    if (cpu?.GetValue("ProcessorNameString") is string model && model.Trim() != "") processors.Add(model.Trim());
                } catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException) { notes.Add("Название процессора недоступно текущей учётной записи."); }
                var memory = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
                if (GlobalMemoryStatusEx(ref memory)) { total = (long)memory.TotalPhysical; available = (long)memory.AvailablePhysical; }
                else notes.Add("Windows не вернула сведения о памяти.");
            } else if (OperatingSystem.IsLinux()) {
                try {
                    var model = File.ReadLines("/proc/cpuinfo").FirstOrDefault(l => l.StartsWith("model name"))?.Split(':', 2).Last().Trim();
                    if (!string.IsNullOrEmpty(model)) processors.Add(model);
                    var memory = File.ReadAllLines("/proc/meminfo");
                    long? Kb(string key) => long.TryParse(memory.FirstOrDefault(l => l.StartsWith(key + ":"))?.Split(':', 2).Last().Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault(), out var kb) ? kb * 1024L : null;
                    total = Kb("MemTotal"); available = Kb("MemAvailable");
                } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { notes.Add("Часть системных сведений недоступна."); }
            }
            if (processors.Count == 0) notes.Add("Модель процессора не определена; доступно число логических процессоров.");
            var disks = new List<DiskInfo>();
            try {
                var drives = OperatingSystem.IsWindows() ? DriveInfo.GetDrives() : [new DriveInfo("/")];
                foreach (var drive in drives) {
                    try {
                        // Do not touch removable media or mapped network drives.
                        if (drive.DriveType != DriveType.Fixed || !drive.IsReady) continue;
                        disks.Add(new(drive.Name, drive.TotalSize, drive.TotalSize - drive.TotalFreeSpace));
                    } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { notes.Add("Один из локальных дисков недоступен."); }
                }
            } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { notes.Add("Список дисков недоступен."); }
            return cached = new() {
                Source = "local", At = DateTimeOffset.UtcNow, SysName = Environment.MachineName,
                Description = RuntimeInformation.OSDescription, UptimeSeconds = Environment.TickCount64 / 1000,
                MemoryBytes = total, AvailableMemoryBytes = available, Processors = processors,
                LogicalProcessors = Environment.ProcessorCount, Disks = disks, Notes = notes
            };
        }
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus {
        public uint Length, Load;
        public ulong TotalPhysical, AvailablePhysical, TotalPageFile, AvailablePageFile, TotalVirtual, AvailableVirtual, AvailableExtendedVirtual;
    }
    [SupportedOSPlatform("windows")]
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);
}
