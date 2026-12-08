using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualBasic.FileIO;
using Microsoft.Win32;
using AeroClean.Models;

namespace AeroClean.Services
{
    public sealed class BrowserTarget
    {
        public string DisplayName { get; set; } = string.Empty;
        public string ProcessName { get; set; } = string.Empty;
        public List<string> CachePaths { get; set; } = new List<string>();
    }

    public sealed class GpuCacheTarget
    {
        public string VendorName { get; set; } = string.Empty;
        public List<string> CachePaths { get; set; } = new List<string>();
    }

    public sealed class DevToolTarget
    {
        public string Name { get; set; } = string.Empty;
        public string FileName { get; set; } = string.Empty;
        public string Arguments { get; set; } = string.Empty;
    }

    public static class CleanEngine
    {
        private const uint SHERB_NOCONFIRMATION = 0x00000001;
        private const uint SHERB_NOPROGRESSUI = 0x00000002;
        private const uint SHERB_NOSOUND = 0x00000004;

        [StructLayout(LayoutKind.Sequential, Pack = 4)]
        private struct SHQUERYRBINFO
        {
            public int cbSize;
            public long i64Size;
            public long i64NumItems;
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern int SHQueryRecycleBinW(string pszRootPath, ref SHQUERYRBINFO pSHQueryRBInfo);

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern int SHEmptyRecycleBinW(IntPtr hwnd, string pszRootPath, uint dwFlags);

        public static string SystemDriveRoot { get; } =
            Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";

        public static string SystemDriveLetter { get; } =
            SystemDriveRoot.TrimEnd('\\');

        public static string WindowsDir { get; } =
            Environment.GetFolderPath(Environment.SpecialFolder.Windows);

        public static string LocalAppData { get; } =
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        public static string ProgramData { get; } =
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);

        public static string RoamingAppData { get; } =
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);

        public static string MyDocuments { get; } =
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);

        public static bool IsAdministrator()
        {
            using (var identity = WindowsIdentity.GetCurrent())
            {
                var principal = new WindowsPrincipal(identity);
                return principal.IsInRole(WindowsBuiltInRole.Administrator);
            }
        }

        public static (long FreeBytes, long TotalBytes) GetSystemDriveSpace()
        {
            var drive = new DriveInfo(SystemDriveRoot);
            return (drive.AvailableFreeSpace, drive.TotalSize);
        }

        public static string FormatBytes(long bytes)
        {
            if (bytes < 0) bytes = 0;
            if (bytes < 1024) return $"{bytes} B";
            double kb = bytes / 1024.0;
            if (kb < 1024) return $"{kb:F1} KB";
            double mb = kb / 1024.0;
            if (mb < 1024) return $"{mb:F1} MB";
            double gb = mb / 1024.0;
            return $"{gb:F2} GB";
        }

        public static long GetSystemRecycleBinSize()
        {
            var info = new SHQUERYRBINFO { cbSize = Marshal.SizeOf(typeof(SHQUERYRBINFO)) };
            int hr = SHQueryRecycleBinW(SystemDriveRoot, ref info);
            return hr == 0 ? Math.Max(0, info.i64Size) : 0;
        }

        public static long EmptySystemRecycleBin()
        {
            long before = GetSystemRecycleBinSize();
            SHEmptyRecycleBinW(IntPtr.Zero, SystemDriveRoot, SHERB_NOCONFIRMATION | SHERB_NOPROGRESSUI | SHERB_NOSOUND);
            if (before == 0) return 0;
            long after = GetSystemRecycleBinSize();
            return Math.Max(0, before - after);
        }

        public static long GetDirectorySize(string rootPath, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(rootPath) || !Directory.Exists(rootPath))
                return 0;

            long total = 0;
            var stack = new Stack<string>();
            stack.Push(rootPath);

            while (stack.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                string current = stack.Pop();
                try
                {
                    var dirInfo = new DirectoryInfo(current);
                    if (dirInfo.Attributes.HasFlag(FileAttributes.ReparsePoint))
                        continue;

                    foreach (var file in dirInfo.EnumerateFiles())
                    {
                        ct.ThrowIfCancellationRequested();
                        try
                        {
                            if (!file.Attributes.HasFlag(FileAttributes.ReparsePoint))
                                total += file.Length;
                        }
                        catch { }
                    }

                    foreach (var sub in dirInfo.EnumerateDirectories())
                    {
                        try
                        {
                            if (!sub.Attributes.HasFlag(FileAttributes.ReparsePoint))
                                stack.Push(sub.FullName);
                        }
                        catch { }
                    }
                }
                catch { }
            }

            return total;
        }

        public static long ClearDirectoryContents(string rootPath, CancellationToken ct, TimeSpan? minFileAge = null)
        {
            if (string.IsNullOrWhiteSpace(rootPath) || !Directory.Exists(rootPath))
                return 0;

            long before = GetDirectorySize(rootPath, ct);
            DateTime? cutoffUtc = minFileAge.HasValue ? DateTime.UtcNow - minFileAge.Value : (DateTime?)null;
            DeleteChildrenSafe(rootPath, ct, cutoffUtc);
            long after = GetDirectorySize(rootPath, ct);
            return Math.Max(0, before - after);
        }

        private static void DeleteChildrenSafe(string rootPath, CancellationToken ct, DateTime? cutoffUtc)
        {
            DirectoryInfo root;
            try
            {
                root = new DirectoryInfo(rootPath);
                if (!root.Exists || root.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    return;
            }
            catch { return; }

            try
            {
                foreach (var file in root.EnumerateFiles())
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        if (file.Attributes.HasFlag(FileAttributes.ReparsePoint))
                            continue;
                        if (cutoffUtc.HasValue && file.LastWriteTimeUtc > cutoffUtc.Value)
                            continue;
                        if (file.IsReadOnly)
                            file.IsReadOnly = false;
                        file.Delete();
                    }
                    catch { }
                }
            }
            catch { }

            try
            {
                foreach (var dir in root.EnumerateDirectories())
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        if (dir.Attributes.HasFlag(FileAttributes.ReparsePoint))
                            continue;
                        DeleteChildrenSafe(dir.FullName, ct, cutoffUtc);
                        if (!Directory.EnumerateFileSystemEntries(dir.FullName).Any())
                        {
                            dir.Attributes = FileAttributes.Normal;
                            dir.Delete(false);
                        }
                    }
                    catch { }
                }
            }
            catch { }
        }

        public static long GetPatternFilesSize(string dirPath, string searchPattern, CancellationToken ct)
        {
            if (!Directory.Exists(dirPath)) return 0;
            long sum = 0;
            try
            {
                foreach (var file in new DirectoryInfo(dirPath).EnumerateFiles(searchPattern))
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        if (!file.Attributes.HasFlag(FileAttributes.ReparsePoint))
                            sum += file.Length;
                    }
                    catch { }
                }
            }
            catch { }
            return sum;
        }

        public static long ClearPatternFiles(string dirPath, string searchPattern, CancellationToken ct)
        {
            if (!Directory.Exists(dirPath)) return 0;
            long before = GetPatternFilesSize(dirPath, searchPattern, ct);
            try
            {
                foreach (var file in new DirectoryInfo(dirPath).EnumerateFiles(searchPattern))
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        if (file.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                        if (file.IsReadOnly) file.IsReadOnly = false;
                        file.Delete();
                    }
                    catch { }
                }
            }
            catch { }
            long after = GetPatternFilesSize(dirPath, searchPattern, ct);
            return Math.Max(0, before - after);
        }

        public static List<BrowserTarget> DetectBrowsers()
        {
            var result = new List<BrowserTarget>();

            // Chromium-based browsers
            var chromiumDefs = new[]
            {
                ("Microsoft Edge", "msedge", Path.Combine(LocalAppData, "Microsoft", "Edge", "User Data")),
                ("Google Chrome", "chrome", Path.Combine(LocalAppData, "Google", "Chrome", "User Data")),
                ("Brave", "brave", Path.Combine(LocalAppData, "BraveSoftware", "Brave-Browser", "User Data"))
            };

            foreach (var (displayName, procName, userData) in chromiumDefs)
            {
                if (!Directory.Exists(userData)) continue;
                var paths = new List<string>();
                try
                {
                    foreach (var dir in Directory.EnumerateDirectories(userData))
                    {
                        string name = Path.GetFileName(dir);
                        if (name.Equals("Default", StringComparison.OrdinalIgnoreCase) ||
                            name.StartsWith("Profile ", StringComparison.OrdinalIgnoreCase))
                        {
                            foreach (var sub in new[] { "Cache", "Code Cache", "GPUCache" })
                            {
                                string p = Path.Combine(dir, sub);
                                if (Directory.Exists(p)) paths.Add(p);
                            }
                        }
                    }
                }
                catch { }

                if (paths.Count > 0)
                {
                    result.Add(new BrowserTarget
                    {
                        DisplayName = displayName,
                        ProcessName = procName,
                        CachePaths = paths
                    });
                }
            }

            // Mozilla Firefox
            string ffProfiles = Path.Combine(LocalAppData, "Mozilla", "Firefox", "Profiles");
            if (Directory.Exists(ffProfiles))
            {
                var paths = new List<string>();
                try
                {
                    foreach (var dir in Directory.EnumerateDirectories(ffProfiles))
                    {
                        string cache2 = Path.Combine(dir, "cache2");
                        if (Directory.Exists(cache2)) paths.Add(cache2);
                    }
                }
                catch { }

                if (paths.Count > 0)
                {
                    result.Add(new BrowserTarget
                    {
                        DisplayName = "Firefox",
                        ProcessName = "firefox",
                        CachePaths = paths
                    });
                }
            }

            return result;
        }

        public static List<BrowserTarget> GetRunningBrowsers(IEnumerable<BrowserTarget> browsers)
        {
            var running = new List<BrowserTarget>();
            foreach (var b in browsers)
            {
                try
                {
                    if (Process.GetProcessesByName(b.ProcessName).Length > 0)
                        running.Add(b);
                }
                catch { }
            }
            return running;
        }

        public static void CloseBrowserProcesses(IEnumerable<BrowserTarget> browsers)
        {
            foreach (var b in browsers)
            {
                try
                {
                    foreach (var p in Process.GetProcessesByName(b.ProcessName))
                    {
                        try { p.Kill(); }
                        catch { }
                        finally { p.Dispose(); }
                    }
                }
                catch { }
            }
            Thread.Sleep(800);
        }

        public static List<GpuCacheTarget> DetectGpuCaches()
        {
            var result = new List<GpuCacheTarget>();
            string localLow = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "AppData", "LocalLow");

            var defs = new[]
            {
                ("NVIDIA", new[]
                {
                    Path.Combine(LocalAppData, "NVIDIA", "DXCache"),
                    Path.Combine(LocalAppData, "NVIDIA", "GLCache"),
                    Path.Combine(localLow, "NVIDIA", "PerDriverVersion", "DXCache"),
                    Path.Combine(ProgramData, "NVIDIA Corporation", "NV_Cache")
                }),
                ("AMD", new[]
                {
                    Path.Combine(LocalAppData, "AMD", "DxCache"),
                    Path.Combine(LocalAppData, "AMD", "GLCache")
                }),
                ("Intel", new[]
                {
                    Path.Combine(LocalAppData, "Intel", "ShaderCache"),
                    Path.Combine(localLow, "Intel", "ShaderCache")
                })
            };

            foreach (var (vendor, candidates) in defs)
            {
                var existing = candidates.Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                if (existing.Count > 0)
                {
                    result.Add(new GpuCacheTarget
                    {
                        VendorName = vendor,
                        CachePaths = existing
                    });
                }
            }

            return result;
        }

        public static string? FindExecutableInPath(string command)
        {
            string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
            string[] exts = { ".exe", ".cmd", ".bat" };
            foreach (var dir in pathEnv.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string trimmed = dir.Trim().Trim('"');
                if (string.IsNullOrEmpty(trimmed)) continue;
                foreach (var ext in exts)
                {
                    string candidate = Path.Combine(trimmed, command + ext);
                    if (File.Exists(candidate)) return candidate;
                }
            }
            return null;
        }

        public static List<DevToolTarget> DetectInstalledDevTools()
        {
            var list = new List<DevToolTarget>();
            var defs = new[]
            {
                ("uv", "cache clean"),
                ("pnpm", "store prune"),
                ("npm", "cache clean --force"),
                ("yarn", "cache clean"),
                ("pip", "cache purge")
            };

            foreach (var (cmd, args) in defs)
            {
                string? exe = FindExecutableInPath(cmd);
                if (!string.IsNullOrEmpty(exe))
                {
                    list.Add(new DevToolTarget { Name = cmd, FileName = exe!, Arguments = args });
                }
            }
            return list;
        }

        private static Task WaitForProcessExitAsync(Process proc, CancellationToken ct)
        {
            var tcs = new TaskCompletionSource<bool>();
            proc.EnableRaisingEvents = true;
            proc.Exited += (_, __) => tcs.TrySetResult(true);

            if (proc.HasExited)
            {
                tcs.TrySetResult(true);
                return tcs.Task;
            }

            var reg = ct.Register(() =>
            {
                try { if (!proc.HasExited) proc.Kill(); }
                catch { }
                tcs.TrySetCanceled();
            });

            return tcs.Task.ContinueWith(t =>
            {
                reg.Dispose();
                if (t.IsCanceled) throw new OperationCanceledException(ct);
            }, TaskScheduler.Default);
        }

        public static async Task<int> RunHiddenCommandAsync(
            string fileName,
            string arguments,
            Action<string>? onOutput,
            CancellationToken ct)
        {
            bool isBatch = fileName.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) ||
                           fileName.EndsWith(".bat", StringComparison.OrdinalIgnoreCase);

            var psi = new ProcessStartInfo
            {
                FileName = isBatch ? "cmd.exe" : fileName,
                Arguments = isBatch ? $"/c \"\"{fileName}\" {arguments}\"" : arguments,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };

            using (var proc = new Process { StartInfo = psi })
            {
                proc.OutputDataReceived += (_, e) =>
                {
                    if (!string.IsNullOrWhiteSpace(e.Data)) onOutput?.Invoke(e.Data.Trim());
                };
                proc.ErrorDataReceived += (_, e) =>
                {
                    if (!string.IsNullOrWhiteSpace(e.Data)) onOutput?.Invoke(e.Data.Trim());
                };

                proc.Start();
                proc.BeginOutputReadLine();
                proc.BeginErrorReadLine();

                await WaitForProcessExitAsync(proc, ct);
                return proc.ExitCode;
            }
        }

        public static async Task<bool> IsServiceRunningAsync(string serviceName, CancellationToken ct)
        {
            bool running = false;
            await RunHiddenCommandAsync("sc.exe", $"query {serviceName}", line =>
            {
                if (line.IndexOf("RUNNING", StringComparison.OrdinalIgnoreCase) >= 0)
                    running = true;
            }, ct);
            return running;
        }

        public static async Task<long> CleanWindowsUpdateCacheAsync(Action<string> log, CancellationToken ct)
        {
            string wuPath = Path.Combine(WindowsDir, "SoftwareDistribution", "Download");
            if (!Directory.Exists(wuPath)) return 0;

            var servicesToRestore = new List<string>();
            foreach (var svc in new[] { "wuauserv", "bits" })
            {
                if (await IsServiceRunningAsync(svc, ct))
                {
                    log($"暂停服务 {svc}...");
                    await RunHiddenCommandAsync("sc.exe", $"stop {svc}", null, ct);
                    servicesToRestore.Add(svc);
                }
            }

            if (servicesToRestore.Count > 0)
                await Task.Delay(1200, ct);

            try
            {
                return ClearDirectoryContents(wuPath, ct);
            }
            finally
            {
                foreach (var svc in servicesToRestore)
                {
                    log($"恢复服务 {svc}...");
                    try { await RunHiddenCommandAsync("sc.exe", $"start {svc}", null, CancellationToken.None); }
                    catch { }
                }
            }
        }

        public static async Task<long> CleanDeliveryOptimizationAsync(Action<string> log, CancellationToken ct)
        {
            var (beforeFree, _) = GetSystemDriveSpace();
            await RunHiddenCommandAsync(
                "powershell.exe",
                "-NoProfile -Command \"Delete-DeliveryOptimizationCache -Force -ErrorAction SilentlyContinue\"",
                line => log($"[DO] {line}"),
                ct);
            var (afterFree, _) = GetSystemDriveSpace();
            return Math.Max(0, afterFree - beforeFree);
        }

        // --- 1. CBS Logs (Windows\Logs\CBS) ---
        public static string CbsLogsPath => Path.Combine(WindowsDir, "Logs", "CBS");

        public static async Task<long> CleanCbsLogsAsync(Action<string> log, CancellationToken ct)
        {
            if (!Directory.Exists(CbsLogsPath)) return 0;

            bool tiWasRunning = await IsServiceRunningAsync("TrustedInstaller", ct);
            if (tiWasRunning)
            {
                log("暂停服务 TrustedInstaller...");
                await RunHiddenCommandAsync("sc.exe", "stop TrustedInstaller", null, ct);
                await Task.Delay(1000, ct);
            }

            try
            {
                return ClearDirectoryContents(CbsLogsPath, ct);
            }
            finally
            {
                if (tiWasRunning)
                {
                    log("恢复服务 TrustedInstaller...");
                    try { await RunHiddenCommandAsync("sc.exe", "start TrustedInstaller", null, CancellationToken.None); }
                    catch { }
                }
            }
        }

        // --- 2. Old Driver Installers (unpacked folders + pnputil older duplicate OEM drivers) ---
        public static List<string> GetUnpackedDriverDirs()
        {
            var candidates = new[]
            {
                Path.Combine(SystemDriveRoot, "NVIDIA"),
                Path.Combine(SystemDriveRoot, "AMD"),
                Path.Combine(SystemDriveRoot, "Intel", "ExtremeGraphics")
            };
            return candidates.Where(Directory.Exists).ToList();
        }

        public static async Task<long> CleanOldDriversAsync(Action<string> log, CancellationToken ct)
        {
            var (beforeFree, _) = GetSystemDriveSpace();
            long freedDirs = 0;

            foreach (var dir in GetUnpackedDriverDirs())
            {
                ct.ThrowIfCancellationRequested();
                log($"清理驱动解压残留：{dir}");
                freedDirs += ClearDirectoryContents(dir, ct);
            }

            // Enumerate third-party OEM drivers and safely remove older duplicate versions (without /force)
            var lines = new List<string>();
            await RunHiddenCommandAsync("pnputil.exe", "/enum-drivers", line => lines.Add(line), ct);

            var driverEntries = ParsePnpUtilDrivers(lines);
            var duplicateGroups = driverEntries
                .GroupBy(d => d.OriginalName, StringComparer.OrdinalIgnoreCase)
                .Where(g => g.Count() > 1);

            int removedCount = 0;
            foreach (var grp in duplicateGroups)
            {
                var ordered = grp.OrderByDescending(d => d.Date).ThenByDescending(d => d.Version).ToList();
                // Keep the newest (index 0), try removing older duplicates without /force
                for (int i = 1; i < ordered.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    string oem = ordered[i].PublishedName;
                    log($"尝试移除旧版驱动包：{oem} ({ordered[i].OriginalName})");
                    int code = await RunHiddenCommandAsync("pnputil.exe", $"/delete-driver {oem}", null, ct);
                    if (code == 0) removedCount++;
                }
            }

            if (removedCount > 0)
                log($"已安全移除 {removedCount} 个闲置旧版驱动包。");

            var (afterFree, _) = GetSystemDriveSpace();
            return Math.Max(freedDirs, Math.Max(0, afterFree - beforeFree));
        }

        private sealed class OemDriverEntry
        {
            public string PublishedName { get; set; } = string.Empty;
            public string OriginalName { get; set; } = string.Empty;
            public DateTime Date { get; set; } = DateTime.MinValue;
            public Version Version { get; set; } = new Version(0, 0);
        }

        private static List<OemDriverEntry> ParsePnpUtilDrivers(List<string> lines)
        {
            var list = new List<OemDriverEntry>();
            OemDriverEntry? current = null;
            var oemRegex = new Regex(@"\b(oem\d+\.inf)\b", RegexOptions.IgnoreCase);
            var infRegex = new Regex(@"([^\s:\\/]+\.inf)\s*$", RegexOptions.IgnoreCase);
            var verRegex = new Regex(@"(\d{2}/\d{2}/\d{4})\s+(\d+(?:\.\d+){1,3})");

            foreach (var raw in lines)
            {
                var oemMatch = oemRegex.Match(raw);
                if (oemMatch.Success)
                {
                    if (current != null && !string.IsNullOrEmpty(current.PublishedName) && !string.IsNullOrEmpty(current.OriginalName))
                        list.Add(current);
                    current = new OemDriverEntry { PublishedName = oemMatch.Groups[1].Value };
                    continue;
                }

                if (current == null) continue;

                if (string.IsNullOrEmpty(current.OriginalName))
                {
                    var infMatch = infRegex.Match(raw);
                    if (infMatch.Success && !infMatch.Groups[1].Value.Equals(current.PublishedName, StringComparison.OrdinalIgnoreCase))
                    {
                        current.OriginalName = infMatch.Groups[1].Value;
                        continue;
                    }
                }

                var vm = verRegex.Match(raw);
                if (vm.Success)
                {
                    if (DateTime.TryParseExact(vm.Groups[1].Value, "MM/dd/yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt))
                        current.Date = dt;
                    if (Version.TryParse(vm.Groups[2].Value, out var ver))
                        current.Version = ver;
                }
            }

            if (current != null && !string.IsNullOrEmpty(current.PublishedName) && !string.IsNullOrEmpty(current.OriginalName))
                list.Add(current);

            return list;
        }

        // --- 3. WeChat & QQ Pure Cache (strictly caches on system drive, NEVER chat logs/media/files) ---
        public static (List<string> AppNames, List<string> CachePaths) DetectWeChatQqCaches()
        {
            var appNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            bool IsOnSystemDrive(string p) =>
                !string.IsNullOrEmpty(p) &&
                p.StartsWith(SystemDriveRoot, StringComparison.OrdinalIgnoreCase) &&
                Directory.Exists(p);

            // WeChat roots
            var wechatRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                Path.Combine(MyDocuments, "WeChat Files"),
                Path.Combine(MyDocuments, "xwechat_files")
            };

            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(@"Software\Tencent\WeChat"))
                {
                    string? custom = key?.GetValue("FileSavePath") as string;
                    if (!string.IsNullOrWhiteSpace(custom) && !custom!.Equals("MyDocument:", StringComparison.OrdinalIgnoreCase))
                    {
                        wechatRoots.Add(Path.Combine(custom, "WeChat Files"));
                        wechatRoots.Add(Path.Combine(custom, "xwechat_files"));
                    }
                }
            }
            catch { }

            foreach (var root in wechatRoots)
            {
                if (!IsOnSystemDrive(root)) continue;
                try
                {
                    foreach (var accountDir in Directory.EnumerateDirectories(root))
                    {
                        foreach (var rel in new[]
                        {
                            Path.Combine("FileStorage", "Cache"),
                            "Cache",
                            "Temp",
                            "CefCache"
                        })
                        {
                            string candidate = Path.Combine(accountDir, rel);
                            if (IsOnSystemDrive(candidate))
                            {
                                paths.Add(candidate);
                                appNames.Add("微信");
                            }
                        }
                    }
                }
                catch { }
            }

            // WeChat Roaming webview/plugin cache
            foreach (var wcRoaming in new[]
            {
                Path.Combine(RoamingAppData, "Tencent", "WeChat", "XPlugin", "Plugins", "RadiumWMPF"),
                Path.Combine(RoamingAppData, "Tencent", "xwechat", "radium", "web")
            })
            {
                if (IsOnSystemDrive(wcRoaming))
                {
                    paths.Add(wcRoaming);
                    appNames.Add("微信");
                }
            }

            // QQ / QQNT pure caches (never touch Msg / Image / Video / FileRecv)
            var qqRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                Path.Combine(MyDocuments, "Tencent Files")
            };

            foreach (var root in qqRoots)
            {
                if (!IsOnSystemDrive(root)) continue;
                try
                {
                    foreach (var accountDir in Directory.EnumerateDirectories(root))
                    {
                        foreach (var rel in new[] { "nt_temp", "Temp", "Cache" })
                        {
                            string candidate = Path.Combine(accountDir, rel);
                            if (IsOnSystemDrive(candidate))
                            {
                                paths.Add(candidate);
                                appNames.Add("QQ");
                            }
                        }
                    }
                }
                catch { }
            }

            foreach (var qqCache in new[]
            {
                Path.Combine(RoamingAppData, "QQ", "Cache"),
                Path.Combine(RoamingAppData, "QQ", "Code Cache"),
                Path.Combine(RoamingAppData, "QQ", "GPUCache"),
                Path.Combine(LocalAppData, "Tencent", "QQ", "Cache")
            })
            {
                if (IsOnSystemDrive(qqCache))
                {
                    paths.Add(qqCache);
                    appNames.Add("QQ");
                }
            }

            return (appNames.ToList(), paths.ToList());
        }

        // --- 4. Windows.old (via official Disk Cleanup Previous Installations handler) ---
        public static string WindowsOldPath => Path.Combine(SystemDriveRoot, "Windows.old");

        public static bool HasWindowsOld() => Directory.Exists(WindowsOldPath);

        public static async Task<long> CleanWindowsOldAsync(Action<string> log, CancellationToken ct)
        {
            if (!HasWindowsOld()) return 0;
            var (beforeFree, _) = GetSystemDriveSpace();
            const string regPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\VolumeCaches\Previous Installations";
            const string flagName = "StateFlags0099";

            try
            {
                using (var key = Registry.LocalMachine.OpenSubKey(regPath, true))
                {
                    if (key == null)
                    {
                        log("未找到系统磁盘清理 Previous Installations 注册项。");
                        return 0;
                    }
                    key.SetValue(flagName, 2, RegistryValueKind.DWord);
                }

                log("正在调用 Windows 磁盘清理引擎安全移除 Windows.old，请耐心等待...");
                await RunHiddenCommandAsync("cleanmgr.exe", "/sagerun:99", null, ct);
            }
            finally
            {
                try
                {
                    using (var key = Registry.LocalMachine.OpenSubKey(regPath, true))
                        key?.DeleteValue(flagName, false);
                }
                catch { }
            }

            var (afterFree, _) = GetSystemDriveSpace();
            return Math.Max(0, afterFree - beforeFree);
        }

        // --- 5. Old Restore Points (keep newest 1, delete older shadow copies) ---
        public static async Task<long> CleanOldRestorePointsAsync(Action<string> log, CancellationToken ct)
        {
            var (beforeFree, _) = GetSystemDriveSpace();
            var ids = new List<string>();

            // Query shadow copies sorted oldest -> newest
            string psCmd =
                "-NoProfile -Command \"Get-CimInstance Win32_ShadowCopy | Sort-Object InstallDate | ForEach-Object { $_.ID }\"";

            await RunHiddenCommandAsync("powershell.exe", psCmd, line =>
            {
                string trimmed = line.Trim();
                if (trimmed.StartsWith("{") && trimmed.EndsWith("}"))
                    ids.Add(trimmed);
            }, ct);

            if (ids.Count <= 1)
            {
                log($"当前共有 {ids.Count} 个系统还原点，已保留最新还原点，无需清理。");
                return 0;
            }

            int toDelete = ids.Count - 1;
            log($"检测到 {ids.Count} 个还原点，保留最新 1 个，正在删除更早的 {toDelete} 个...");

            for (int i = 0; i < toDelete; i++)
            {
                ct.ThrowIfCancellationRequested();
                string shadowId = ids[i];
                log($"删除旧还原点：{shadowId}");
                await RunHiddenCommandAsync("vssadmin.exe", $"delete shadows /shadow={shadowId} /quiet", null, ct);
            }

            var (afterFree, _) = GetSystemDriveSpace();
            return Math.Max(0, afterFree - beforeFree);
        }

        // --- 6. Hibernation File (hiberfil.sys) ---
        public static string HiberfilPath => Path.Combine(SystemDriveRoot, "hiberfil.sys");

        public static long GetHiberfilSize()
        {
            try
            {
                if (!File.Exists(HiberfilPath)) return 0;
                return new FileInfo(HiberfilPath).Length;
            }
            catch { return 0; }
        }

        public static async Task<long> DisableHibernationAsync(Action<string> log, CancellationToken ct)
        {
            long before = GetHiberfilSize();
            if (before == 0) return 0;

            log("正在执行 powercfg /h off 关闭休眠并移除 hiberfil.sys...");
            await RunHiddenCommandAsync("powercfg.exe", "/h off", line => log($"[powercfg] {line}"), ct);
            long after = GetHiberfilSize();
            return Math.Max(0, before - after);
        }

        // --- 7. Large File Analyzer (safe scan skipping core OS dirs + send to Recycle Bin) ---
        public static List<LargeFileItem> ScanLargeFiles(long minSizeBytes, int maxResults, bool includeSystemDirs, Action<string>? onProgress, CancellationToken ct)
        {
            var results = new List<LargeFileItem>();
            var stack = new Stack<string>();
            stack.Push(SystemDriveRoot);

            var skippedTopDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "$Recycle.Bin",
                "System Volume Information",
                "Recovery",
                "Config.Msi"
            };

            if (!includeSystemDirs)
            {
                skippedTopDirs.Add("Windows");
                skippedTopDirs.Add("Program Files");
                skippedTopDirs.Add("Program Files (x86)");
                skippedTopDirs.Add("PerfLogs");
            }

            int dirsScanned = 0;

            while (stack.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                string current = stack.Pop();
                dirsScanned++;
                if (dirsScanned % 150 == 0)
                    onProgress?.Invoke($"已扫描 {dirsScanned} 个目录，发现 {results.Count} 个大文件...");

                try
                {
                    var dirInfo = new DirectoryInfo(current);
                    if (dirInfo.Attributes.HasFlag(FileAttributes.ReparsePoint))
                        continue;

                    foreach (var file in dirInfo.EnumerateFiles())
                    {
                        ct.ThrowIfCancellationRequested();
                        try
                        {
                            if (file.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                            if (file.Length >= minSizeBytes)
                            {
                                results.Add(new LargeFileItem
                                {
                                    FullPath = file.FullName,
                                    FileName = file.Name,
                                    DirectoryPath = file.DirectoryName ?? string.Empty,
                                    SizeBytes = file.Length,
                                    SizeText = FormatBytes(file.Length),
                                    ModifiedText = file.LastWriteTime.ToString("yyyy-MM-dd")
                                });
                            }
                        }
                        catch { }
                    }

                    bool isRoot = current.Equals(SystemDriveRoot, StringComparison.OrdinalIgnoreCase);
                    foreach (var sub in dirInfo.EnumerateDirectories())
                    {
                        try
                        {
                            if (sub.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                            if (isRoot && skippedTopDirs.Contains(sub.Name)) continue;
                            stack.Push(sub.FullName);
                        }
                        catch { }
                    }
                }
                catch { }
            }

            return results
                .OrderByDescending(f => f.SizeBytes)
                .Take(maxResults)
                .ToList();
        }

        public static void MoveFileToRecycleBin(string filePath)
        {
            if (File.Exists(filePath))
            {
                FileSystem.DeleteFile(filePath, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin);
            }
        }

        public static void OpenFileLocation(string filePath)
        {
            if (File.Exists(filePath))
            {
                Process.Start("explorer.exe", $"/select,\"{filePath}\"");
            }
            else
            {
                string? dir = Path.GetDirectoryName(filePath);
                if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                    Process.Start("explorer.exe", $"\"{dir}\"");
            }
        }
    }
}
